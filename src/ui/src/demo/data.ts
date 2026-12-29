import { State, CancellationMode } from '@/types';
import { STATE_META, STATE_ORDER } from '@/utils/format';
import type { ClientApplicationOverview, ClientIssueEvent } from '@/types/client';
import type {
  DashboardStatistics,
  JobModel,
  JobGroupModel,
  RecurringJobModel,
  RecurringJobDetailModel,
  RecurringJobHistoryModel,
  ServerModel,
  ServerTaskSummary,
  ServerLogModel,
  WorkerDetailModel,
  WorkerJobLogModel,
  UnifiedJobDetailModel,
  JobLogModel,
  TraceJobModel,
  StatsHistoryPoint,
  TypeCountModel,
  PagedList,
  ConcurrencyLimitInfo,
  RateLimitInfo,
} from '@/types';
import type { RealtimePoint } from '@/stores/dashboard';
import type {
  BackgroundServiceListItem,
  BackgroundServiceDetail,
  BackgroundServiceLeaseDto,
  BackgroundServiceLogDto,
} from '@/types/backgroundServices';
import { ServiceScope, BackgroundServiceStatus, BackgroundServiceLogSource, LogLevel } from '@/types/backgroundServices';

// ============================================================
// Helpers
// ============================================================

const NOW = Date.now();

function ago(seconds: number): string {
  return new Date(NOW - seconds * 1000).toISOString();
}

function future(seconds: number): string {
  return new Date(NOW + seconds * 1000).toISOString();
}

/** Deterministic pseudo-random [0,1) from integer seed */
function seeded(n: number): number {
  const x = Math.sin(n * 127.1 + 311.7) * 43758.5453;
  return x - Math.floor(x);
}

/** Deterministic UUID-looking string from a numeric seed */
function uid(n: number): string {
  const h = (v: number) =>
    ((v * 2654435761 + 1013904223) >>> 0).toString(16).padStart(8, '0');
  const a = h(n);
  const b = h(n + 7919);
  const c = h(n + 104729);
  return `${a}-${b.slice(0, 4)}-4${b.slice(5, 8)}-a${c.slice(1, 4)}-${c}${a.slice(0, 4)}`;
}

export function paginate<T>(
  items: T[],
  page = 0,
  pageSize = 20,
  totalOverride?: number,
): PagedList<T> {
  const total = totalOverride ?? items.length;
  return {
    totalCount: total,
    pageCount: Math.ceil(total / pageSize),
    items: items.slice(page * pageSize, (page + 1) * pageSize),
  };
}

// ============================================================
// Stable IDs (cross-referenced across endpoints)
// ============================================================

export const IDS = {
  server1: 'c7e3a1b4-5d8f-4e2a-9b6c-1d3e5f7a9b0d',
  server2: 'd8f4b2c5-6e9a-5f3b-0c7d-2e4f6a8b0c1e',
  worker1: 'a1b2c3d4-0001-4000-a000-000000000001',
  traceId: '4bf92f35-77b3-4da6-a3ce-929d0e0e4736',
  failedJob: 'e5f6a7b8-c9d0-4e1f-2a3b-4c5d6e7f8a9b',
  completedJobWithTrace: 'b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e',
  processingJob: 'f1e2d3c4-b5a6-4978-8a9b-c0d1e2f3a4b5',
  batch1: 'a9b8c7d6-e5f4-4321-0fed-cba987654321',
  message1: '12345678-abcd-4ef0-1234-567890abcdef',
  // Trace tree nodes
  trProcessOrder: 'a1b2c3d4-e5f6-4789-abcd-111111111111',
  trShipmentBatch: 'b2c3d4e5-f6a7-4890-bcde-222222222222',
  trShipItem1: 'c3d4e5f6-a7b8-4901-cdef-333333333301',
  trShipItem2: 'c3d4e5f6-a7b8-4901-cdef-333333333302',
  trShipItem3: 'c3d4e5f6-a7b8-4901-cdef-333333333303',
  trShipItem4: 'c3d4e5f6-a7b8-4901-cdef-333333333304',
  trShipItem5: 'c3d4e5f6-a7b8-4901-cdef-333333333305',
  trPublishInvoice: 'd4e5f6a7-b8c9-4012-defa-444444444444',
  trNotification: 'e5f6a7b8-c9d0-4123-efab-555555555555',
  trSendEmail: 'f6a7b8c9-d0e1-4234-fabc-666666666601',
  trNotifyCustomer: 'f6a7b8c9-d0e1-4234-fabc-666666666602',
  trCalculateTax: 'a7b8c9d0-e1f2-4345-abcd-777777777777',
  workerGroup1: 'wg-001-default',
  workerGroup2: 'wg-002-priority',
};

// ============================================================
// Job type pool
// ============================================================

const TYPES = [
  { type: 'Acme.Orders.ProcessOrderRequest', handler: 'Acme.Orders.ProcessOrderHandler' },
  { type: 'Acme.Shipping.ShipItemRequest', handler: 'Acme.Shipping.ShipItemHandler' },
  { type: 'Acme.Billing.PublishInvoiceRequest', handler: 'Acme.Billing.PublishInvoiceHandler' },
  { type: 'Acme.Notifications.SendEmailRequest', handler: 'Acme.Notifications.SendEmailCommand' },
  { type: 'Acme.Reports.GenerateReportRequest', handler: 'Acme.Reports.GenerateReportHandler' },
  { type: 'Acme.Inventory.SyncInventoryRequest', handler: 'Acme.Inventory.SyncInventoryHandler' },
  { type: 'Acme.Payments.ProcessPaymentRequest', handler: 'Acme.Payments.ProcessPaymentHandler' },
  { type: 'Acme.Notifications.NotifyCustomerRequest', handler: 'Acme.Notifications.NotifyCustomerHandler' },
  { type: 'Acme.Products.ImportProductsRequest', handler: 'Acme.Products.ImportProductsHandler' },
  { type: 'Acme.Billing.CalculateTaxRequest', handler: 'Acme.Billing.CalculateTaxHandler' },
];

function jobType(i: number) {
  return TYPES[i % TYPES.length];
}

// ============================================================
// Factory helpers
// ============================================================

function makeJob(seed: number, state: number, timeOffset: number, scheduled = false): JobModel {
  const t = jobType(seed);
  return {
    id: uid(seed + state * 1000 + (scheduled ? 7000 : 0)),
    type: t.type,
    message: JSON.stringify({ orderId: seed + 1000, customerId: `cust-${seed % 50}` }),
    createTime: ago(timeOffset),
    scheduleTime: scheduled ? future(seed * 600 + 300) : ago(timeOffset),
    processedTime:
      state === State.Completed || state === State.Failed || state === State.Deleted
        ? ago(timeOffset - 2)
        : null,
    currentState: state as typeof State.Enqueued,
    cancellationMode: CancellationMode.None,
    handlerType: t.handler,
    queue: seed % 4 === 3 ? 'high-priority' : 'default',
  };
}

function makeJobs(count: number, state: number, baseOffset: number): JobModel[] {
  return Array.from({ length: count }, (_, i) =>
    makeJob(i, state, baseOffset + i * 30),
  );
}

function makeLog(
  id: string,
  eventType: string,
  secondsAgo: number,
  message: string | null,
  durationMs: number | null,
  exception: string | null = null,
  level = 'Information',
  workerId: string | null = null,
): JobLogModel {
  return {
    id,
    eventType,
    timestamp: ago(secondsAgo),
    level,
    message: message ?? '',
    exception,
    durationMs,
    workerId,
    name: null,
    value: null,
  };
}

function makeProgress(
  id: string,
  secondsAgo: number,
  name: string,
  value: number,
  workerId: string | null = null,
): JobLogModel {
  return {
    id,
    eventType: 'Progress',
    timestamp: ago(secondsAgo),
    level: 'Information',
    message: '',
    exception: null,
    durationMs: null,
    workerId,
    name,
    value,
  };
}

// ============================================================
// Dashboard statistics (incrementing counters for realtime chart)
// ============================================================

// Every field is fixed so the demo reads as a stable point-in-time snapshot. The
// realtime chart is pre-seeded with a static 60s window and the live feed is disabled
// in demo (see startRealtimeFeed / isDemoMode), so totalSucceeded/totalFailed never need
// to advance — keeping them constant stops the chart's Current/Avg/Peak from drifting.
export function getDashboardStats(): DashboardStatistics {
  // The state counts are counted from the demo's own rows, so each sidebar count is the number of rows its list
  // pages through; only the all-time counters below run ahead of them, as they do on a real deployment.
  const messagesIn = (state: number) => messagesAll.filter((m) => m.currentState === state).length;
  const batchesIn = (state: number) => batchesAll.filter((b) => b.currentState === state).length;
  const total = enqueuedJobs.length + scheduledJobs.length + completedJobs.length + failedJobs.length
    + processingJobs.length + awaitingJobs.length + deletedJobs.length;

  return {
    total,
    pending: enqueuedJobs.length,
    scheduled: scheduledJobs.length,
    created: enqueuedJobs.length,
    completed: completedJobs.length,
    failed: failedJobs.length,
    processing: processingJobs.length,
    servers: 2,
    runningJobs: processingJobs.length,
    awaiting: awaitingJobs.length,
    deleted: deletedJobs.length,
    batchesProcessing: batchesIn(State.Processing),
    batchesAwaiting: batchesIn(State.Awaiting),
    batchesDeleted: batchesIn(State.Deleted),
    batchesCompleted: batchesIn(State.Completed),
    batchesFailed: batchesIn(State.Failed),
    messagesEnqueued: messagesIn(State.Enqueued),
    messagesProcessing: messagesIn(State.Processing),
    messagesCompleted: messagesIn(State.Completed),
    messagesFailed: messagesIn(State.Failed),
    messages: messagesAll.length,
    // The all-time outcome counters run well ahead of the retained state counts above (completed/deleted rows
    // expire after JobExpirationTimeout; the counters never go down), as on any deployment older than its
    // retention period, so the Completed/Deleted sidebar badges (all time) and the lists' "N total" (retained) read
    // as two different numbers in the demo too. Nine digits on purpose: the screenshots prove the badge still fits.
    totalSucceeded: 390270688,
    totalFailed: 1362,
    totalDeleted: 4817,
    totalCreated: 15847,
    adapterRecordsDropped: 0,
    endpointRecordsDropped: 0,
    clientRecordsDropped: 0,
    bridgeRecordsDropped: 0,
    batches: batchesAll.length,
    // Mirrors the exact shape DashboardStatsService.GetSafeDatabaseConnection builds
    // ("{provider}: Host: {host}, DB: {db}") rather than a bare provider name, so the
    // footer in demo mode reads like a real deployment's does.
    databaseConnection: 'PostgreSQL Server: Host: warp-db-prod-1.internal, DB: orders',
  };
}

// ============================================================
// Stats history (24h / 7d)
// ============================================================

export function getStatsHistoryPoints(hours: number): StatsHistoryPoint[] {
  const now = new Date(NOW);
  now.setMinutes(0, 0, 0);

  return Array.from({ length: hours }, (_, i) => {
    const hourDate = new Date(now.getTime() - (hours - 1 - i) * 3600000);
    const h = hourDate.getHours();

    let base: number;
    if (h >= 9 && h <= 17) {
      base = 800 + seeded(i + 10) * 500;
    } else if (h >= 6 && h <= 8) {
      base = 200 + seeded(i + 20) * 400;
    } else if (h >= 18 && h <= 21) {
      base = 300 + seeded(i + 30) * 400;
    } else {
      base = 50 + seeded(i + 40) * 150;
    }

    return {
      hour: hourDate.toISOString(),
      succeeded: Math.round(base),
      failed: Math.round(base * (0.01 + seeded(i + 50) * 0.04)),
    };
  });
}

// Deliberately internally consistent, because the Counters page derives and cross-checks these rather than
// just listing them: the umbrella renders as failed + deleted (109), and every state total is set slightly
// ABOVE the sum of its reasons so the "unattributed" remainder row appears — that row is a real state of the
// data (a plain handler throw carries no reason), and a demo where every total added up exactly would hide
// it. retried-jobs (61) is below requeued-retry (138) because it counts distinct jobs, not retry events.
export function getCountersDemo() {
  return [
    // Keys the page does not recognise, so the "Other" tab has something to show. This is the shape
    // an addon writing its own counters produces — it needs no per-key wiring to appear.
    { key: 'acme:invoices:exported', value: 1284 },
    { key: 'acme:invoices:export-failed', value: 7 },
    { key: 'acme:ledger:reconciled', value: 903 },

    { key: 'stats:succeeded', value: 15847 },

    // failed: 29 + 6 + 2 attributed, 10 unattributed
    { key: 'stats:failed', value: 47 },
    { key: 'stats:failed-retry-exhausted', value: 29 },
    { key: 'stats:failed-saga', value: 6 },
    { key: 'stats:failed-recovery-limit', value: 2 },

    // deleted: 24 + 18 + 11 + 4 attributed, 5 unattributed
    { key: 'stats:deleted', value: 62 },
    { key: 'stats:deleted-timeout', value: 24 },
    { key: 'stats:deleted-concurrency', value: 18 },
    { key: 'stats:deleted-ratelimit', value: 11 },
    { key: 'stats:deleted-saga', value: 4 },

    // requeued: 138 + 31 + 22 + 9 + 5 + 3 attributed, 6 unattributed
    { key: 'stats:requeued', value: 214 },
    { key: 'stats:requeued-retry', value: 138 },
    { key: 'stats:requeued-ratelimit', value: 31 },
    { key: 'stats:requeued-concurrency', value: 22 },
    { key: 'stats:requeued-circuitbreaker', value: 4 },
    { key: 'stats:requeued-manual', value: 9 },
    { key: 'stats:requeued-recovery', value: 5 },
    { key: 'stats:requeued-saga', value: 3 },

    { key: 'stats:retried-jobs', value: 61 },

    ...perDimensionCounters(),
  ];
}

// Job.Type / Job.HandlerType are ASSEMBLY-QUALIFIED, so that is what lands in the key. Demo data uses the real
// shape rather than a bare name, because rendering it readably is half of what the Counters page has to do —
// a demo with short names would hide whether that works.
function qualified(type: string): string {
  const assembly = type.split('.').slice(0, 2).join('.');

  return `${type}, ${assembly}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null`;
}

// The demo's job workloads, declared once. The lifetime counters and the hourly history series
// both read this, so a handler cannot exist in the table with a flat-zero chart (or the reverse)
// because its name drifted between two copies. A published type maps to one handler — except a
// routed IMessage, which fans out: Warp spawns one child job per subscribed handler, so the TYPE
// row is the sum of its handlers' rows and the Job types and Handlers tabs genuinely differ.
interface WorkloadHandler {
  name: string;
  /** Typical execution time, for the history series. */
  perRunMs: number;
  succeeded: number;
  failed: number;
  durMs: number;
  buckets: Record<string, number>;
}

interface Workload {
  type: string;
  handlers: WorkloadHandler[];
}

const WORKLOADS: Workload[] = [
  {
    type: 'Acme.Orders.ProcessOrderRequest',
    handlers: [
      { name: 'Acme.Orders.ProcessOrderHandler', perRunMs: 175, succeeded: 8214, failed: 21, durMs: 1_437_450, buckets: { 100: 5100, 250: 2600, 500: 420, 2500: 110, 10000: 5 } },
    ],
  },
  {
    type: 'Acme.Reports.GenerateReportRequest',
    handlers: [
      { name: 'Acme.Reports.GenerateReportHandler', perRunMs: 6900, succeeded: 412, failed: 9, durMs: 2_884_300, buckets: { 2500: 90, 5000: 210, 10000: 96, 30000: 25 } },
    ],
  },
  {
    type: 'Acme.Notifications.SendEmailRequest',
    handlers: [
      { name: 'Acme.Notifications.SendEmailCommand', perRunMs: 69, succeeded: 6103, failed: 14, durMs: 421_760, buckets: { 25: 3400, 50: 2100, 100: 560, 250: 57 } },
    ],
  },
  {
    type: 'Acme.Payments.ProcessPaymentRequest',
    handlers: [
      { name: 'Acme.Payments.ProcessPaymentHandler', perRunMs: 540, succeeded: 1118, failed: 3, durMs: 604_920, buckets: { 250: 300, 500: 610, 1000: 190, 2500: 21 } },
    ],
  },
  {
    // The routed message: one publish, three subscribers. On Job types this is a single row that
    // looks mildly unhealthy; on Handlers you can see it is ReserveStock specifically — it calls the
    // inventory adapter, which is the dependency whose breaker opens mid-window.
    type: 'Acme.Orders.OrderPlacedEvent',
    handlers: [
      { name: 'Acme.Inventory.ReserveStockHandler', perRunMs: 640, succeeded: 2960, failed: 184, durMs: 1_894_400, buckets: { 250: 900, 500: 1100, 2500: 780, 10000: 364 } },
      { name: 'Acme.Notifications.SendConfirmationHandler', perRunMs: 70, succeeded: 3140, failed: 4, durMs: 219_800, buckets: { 25: 1800, 50: 1000, 100: 344 } },
      { name: 'Acme.Analytics.RecordOrderHandler', perRunMs: 30, succeeded: 3144, failed: 0, durMs: 94_320, buckets: { 10: 2100, 25: 900, 50: 144 } },
    ],
  },
];

// Per-dimension execution stats (§8.23), queue-wait + backlog (§8.26), deadline attainment (§8.31), and the
// adapter / endpoint / client folds. Every duration is a SUM in ms and every pct entry is a histogram bucket
// count, so the page's derived Avg and p95 columns have something real to be derived from.
function perDimensionCounters() {
  // A published type maps to one handler — except a routed IMessage, which fans out: Warp spawns one
  // child job per subscribed handler, so the TYPE row is the sum of its handlers' rows and the two
  // tabs genuinely differ. Modelling everything 1:1 made Handlers a verbatim copy of Job types, which
  // is also the one thing the Handlers page is there to disprove.
  const counters: { key: string; value: number }[] = [];

  const push = (prefix: string, succeeded: number, failed: number, durMs: number, buckets: Record<string, number>) => {
    counters.push({ key: `${prefix}:succeeded`, value: succeeded });
    counters.push({ key: `${prefix}:failed`, value: failed });
    counters.push({ key: `${prefix}:dur`, value: durMs });

    for (const [bound, count] of Object.entries(buckets)) {
      counters.push({ key: `${prefix}:pct:${bound}`, value: count });
    }
  };

  for (const row of WORKLOADS) {
    for (const handler of row.handlers) {
      push(`jobstat:handler:${qualified(handler.name)}`, handler.succeeded, handler.failed, handler.durMs, handler.buckets);
    }

    // The type is what the handlers add up to.
    const buckets: Record<string, number> = {};
    for (const handler of row.handlers) {
      for (const [bound, count] of Object.entries(handler.buckets)) {
        buckets[bound] = (buckets[bound] ?? 0) + count;
      }
    }

    push(
      `jobstat:type:${qualified(row.type)}`,
      row.handlers.reduce((sum, x) => sum + x.succeeded, 0),
      row.handlers.reduce((sum, x) => sum + x.failed, 0),
      row.handlers.reduce((sum, x) => sum + x.durMs, 0),
      buckets,
    );
  }

  return [
    ...counters,

    // Queue-wait fold + the backlog gauge, which share the queue subject and land on one row per queue.
    { key: 'qwait:default:count', value: 15294 },
    { key: 'qwait:default:dur', value: 1_071_580 },
    { key: 'qwait:default:pct:50', value: 9800 },
    { key: 'qwait:default:pct:100', value: 4300 },
    { key: 'qwait:default:pct:250', value: 1100 },
    { key: 'qwait:default:pct:1000', value: 94 },
    { key: 'qbacklog:default:depth', value: 12 },
    { key: 'qbacklog:default:oldest_age_seconds', value: 34 },
    { key: 'qwait:reports:count', value: 421 },
    { key: 'qwait:reports:dur', value: 1_852_400 },
    { key: 'qwait:reports:pct:2500', value: 120 },
    { key: 'qwait:reports:pct:5000', value: 240 },
    { key: 'qwait:reports:pct:30000', value: 61 },
    { key: 'qbacklog:reports:depth', value: 3 },
    { key: 'qbacklog:reports:oldest_age_seconds', value: 412 },
    { key: 'qwait:warp-webhooks:count', value: 2841 },
    { key: 'qwait:warp-webhooks:dur', value: 198_870 },
    { key: 'qbacklog:warp-webhooks:depth', value: 0 },

    // Total-scope timeout attainment: 9 misses in 431 terminations.
    { key: `deadline:${qualified('Acme.Reports.GenerateReportRequest')}:count`, value: 421 },
    { key: `deadline:${qualified('Acme.Reports.GenerateReportRequest')}:miss`, value: 9 },
    { key: `deadline:${qualified('Acme.Payments.ProcessPaymentRequest')}:count`, value: 1118 },
    { key: `deadline:${qualified('Acme.Payments.ProcessPaymentRequest')}:miss`, value: 4 },
    // The breaching one: a nightly export whose deadline is plainly too tight.
    { key: `deadline:${qualified('Acme.Ledger.NightlyExportRequest')}:count`, value: 96 },
    { key: `deadline:${qualified('Acme.Ledger.NightlyExportRequest')}:miss`, value: 31 },

    { key: 'adapter:payments:success', value: 4820 },
    { key: 'adapter:payments:failed', value: 37 },
    { key: 'adapter:payments:throttled', value: 12 },
    { key: 'adapter:payments:dur', value: 1_264_400 },
    { key: 'adapter:payments:pct:250', value: 3900 },
    { key: 'adapter:payments:pct:500', value: 820 },
    { key: 'adapter:payments:pct:2500', value: 149 },
    { key: 'adapter:payments:op:Charge:success', value: 3110 },
    { key: 'adapter:payments:op:Refund:success', value: 1710 },
    { key: 'adapter:shipping:success', value: 2044 },
    { key: 'adapter:shipping:failed', value: 96 },
    { key: 'adapter:shipping:dur', value: 918_000 },
    { key: 'adapter:shipping:pct:250', value: 1400 },
    { key: 'adapter:shipping:pct:1000', value: 620 },
    { key: 'adapter:shipping:pct:5000', value: 120 },
    { key: 'adapter:shipping:grp:eu-west:success', value: 1502 },
    { key: 'adapter:shipping:grp:us-east:success', value: 542 },
    // The dependency that fell over: the breaker opened and most calls never left the process.
    { key: 'adapter:inventory:success', value: 611 },
    { key: 'adapter:inventory:failed', value: 148 },
    { key: 'adapter:inventory:circuitopen', value: 906 },
    { key: 'adapter:inventory:dur', value: 447_060 },
    { key: 'adapter:inventory:pct:500', value: 380 },
    { key: 'adapter:inventory:pct:2500', value: 190 },
    { key: 'adapter:inventory:pct:10000', value: 41 },

    { key: 'endpoint:POST /orders:success', value: 9210 },
    { key: 'endpoint:POST /orders:failed', value: 18 },
    { key: 'endpoint:POST /orders:dur', value: 645_700 },
    { key: 'endpoint:POST /orders:pct:50', value: 6400 },
    { key: 'endpoint:POST /orders:pct:100', value: 2500 },
    { key: 'endpoint:POST /orders:pct:500', value: 328 },
    { key: 'endpoint:GET /orders/{id}:success', value: 24188 },
    { key: 'endpoint:GET /orders/{id}:failed', value: 41 },
    { key: 'endpoint:GET /orders/{id}:dur', value: 483_760 },
    { key: 'endpoint:GET /orders/{id}:pct:10', value: 18400 },
    { key: 'endpoint:GET /orders/{id}:pct:25', value: 5100 },
    { key: 'endpoint:GET /orders/{id}:pct:100', value: 729 },
    // Inbound webhooks from two vendors — noisy, as receivers usually are.
    { key: 'endpoint:POST /webhooks/receive:success', value: 2456 },
    { key: 'endpoint:POST /webhooks/receive:failed', value: 73 },
    { key: 'endpoint:POST /webhooks/receive:dur', value: 161_216 },
    { key: 'endpoint:POST /webhooks/receive:pct:25', value: 1600 },
    { key: 'endpoint:POST /webhooks/receive:pct:50', value: 700 },
    { key: 'endpoint:POST /webhooks/receive:pct:250', value: 229 },
    // The slow one: a synchronous report download that sometimes times out at the gateway.
    { key: 'endpoint:GET /reports/{id}/download:success', value: 778 },
    { key: 'endpoint:GET /reports/{id}/download:failed', value: 47 },
    { key: 'endpoint:GET /reports/{id}/download:dur', value: 763_575 },
    { key: 'endpoint:GET /reports/{id}/download:pct:1000', value: 520 },
    { key: 'endpoint:GET /reports/{id}/download:pct:2500', value: 210 },
    { key: 'endpoint:GET /reports/{id}/download:pct:10000', value: 95 },

    { key: 'clientevent:total:error:count', value: 184 },
    { key: 'clientevent:total:log:count', value: 2910 },
    { key: 'clientevent:total:vital:count', value: 6042 },
    { key: 'clientevent:name:error:TypeError:count', value: 121 },
    { key: 'clientevent:name:error:NetworkError:count', value: 63 },
    { key: 'clientevent:vital:LCP:count', value: 2014 },
    { key: 'clientevent:vital:LCP:dur', value: 4_631_000 },
    { key: 'clientevent:vital:LCP:pct:2000', value: 1180 },
    { key: 'clientevent:vital:LCP:pct:2500', value: 610 },
    { key: 'clientevent:vital:LCP:pct:4000', value: 224 },
    { key: 'clientevent:vital:INP:count', value: 2014 },
    { key: 'clientevent:vital:INP:dur', value: 289_000 },
    { key: 'clientevent:vital:INP:pct:100', value: 1290 },
    { key: 'clientevent:vital:INP:pct:250', value: 560 },
    { key: 'clientevent:vital:INP:pct:500', value: 164 },
    { key: 'clientevent:vital:FCP:count', value: 2014 },
    { key: 'clientevent:vital:FCP:dur', value: 3_222_400 },
    { key: 'clientevent:vital:FCP:pct:1000', value: 1100 },
    { key: 'clientevent:vital:FCP:pct:2500', value: 780 },
    { key: 'clientevent:vital:FCP:pct:4000', value: 134 },
    { key: 'clientevent:vital:TTFB:count', value: 2014 },
    { key: 'clientevent:vital:TTFB:dur', value: 926_440 },
    { key: 'clientevent:vital:TTFB:pct:250', value: 1240 },
    { key: 'clientevent:vital:TTFB:pct:500', value: 620 },
    { key: 'clientevent:vital:TTFB:pct:1000', value: 154 },
    // CLS is unitless, so it is folded x1000 into the shared integer histogram and unscaled on read:
    // these buckets are thousandths, and the page renders 0.10 rather than 100.
    { key: 'clientevent:vital:CLS:count', value: 2014 },
    { key: 'clientevent:vital:CLS:dur', value: 141_000 },
    { key: 'clientevent:vital:CLS:pct:50', value: 1420 },
    { key: 'clientevent:vital:CLS:pct:100', value: 470 },
    { key: 'clientevent:vital:CLS:pct:250', value: 124 },
    { key: 'clientevent:name:error:ChunkLoadError:count', value: 34 },
    { key: 'clientevent:name:event:checkout_started:count', value: 1840 },
    { key: 'clientevent:name:event:checkout_completed:count', value: 1655 },
  ];
}

// Every family used to chart `base * factor`, so all eleven tabs drew the same curve at different
// heights. Real workloads do not share a rhythm: batch jobs run at night, consumers browse in the
// evening, and a vendor calling your webhook endpoint has never heard of your office hours. These
// shapes are what make each tab's chart worth looking at. `h` is the UTC hour, `i` the index back
// from now — both deterministic, so screenshots are reproducible.

/** Internal work: ramps from 08, peaks early afternoon, gone by 19. */
function officeHours(h: number): number {
  if (h < 7 || h > 19) {
    return 0.05;
  }

  return Math.max(0.12, 1 - Math.abs(h - 13) / 7);
}

/** Consumer traffic: quiet through the working day, peaks mid-evening. */
function eveningPeak(h: number): number {
  const distance = Math.min(Math.abs(h - 21), 24 - Math.abs(h - 21));

  return Math.max(0.08, 1 - distance / 7);
}

/** A nightly batch window — nothing, then everything, then nothing. */
function nightlyBatch(h: number): number {
  if (h >= 2 && h <= 4) {
    return 1;
  }

  return h === 1 || h === 5 ? 0.3 : 0;
}

/** External callers keep their own schedule, not yours. */
function steadyFlow(i: number): number {
  return 0.75 + seeded(i + 210) * 0.5;
}

export function getCountersHistoryDemo(hours: number) {
  const now = new Date(NOW);
  now.setMinutes(0, 0, 0);
  const points: { hour: string; key: string; value: number }[] = [];

  for (let i = hours - 1; i >= 0; i--) {
    const hourDate = new Date(now.getTime() - i * 3600000);
    const hour = hourDate.toISOString();
    const h = hourDate.getUTCHours();
    const at = (key: string, value: number) => points.push({ hour, key, value: Math.max(0, Math.round(value)) });

    const office = officeHours(h);
    const evening = eveningPeak(h);
    const batch = nightlyBatch(h);
    const jitter = 0.85 + seeded(i + 11) * 0.3;

    // The inventory dependency degrades for a stretch mid-window and the breaker takes over. Everything
    // downstream of that — its failures, the retries they cause, the issue trend — moves with it.
    const incident = i >= 5 && i <= 11;

    // --- Job outcomes -------------------------------------------------------
    const succeeded = 1400 * office * jitter + 30;
    const failed = succeeded * (0.008 + seeded(i + 50) * 0.015) + (incident ? 55 * jitter : 0);
    const deleted = succeeded * 0.004 + (h >= 2 && h <= 4 ? 6 : 0);
    const requeued = succeeded * 0.02 + (incident ? 90 * jitter : 0);

    at('stats:succeeded', succeeded);
    at('stats:failed', failed);
    at('stats:deleted', deleted);
    at('stats:requeued', requeued);
    at('stats:failed-retry-exhausted', failed * 0.6);
    at('stats:deleted-timeout', deleted * 0.4);
    at('stats:requeued-retry', requeued * 0.65);
    at('stats:requeued-ratelimit', requeued * 0.15);
    at('stats:retried-jobs', requeued * 0.3);

    // --- Job types and handlers ---------------------------------------------
    // One profile per workload: orders track the office day, reports only run in the batch window,
    // the email blast goes out at 09:00, payments trail orders by an hour or two, and OrderPlaced is
    // a routed message whose three subscribers each run once per publish.
    const workloadRuns = [
      1400 * office * jitter,
      420 * batch,
      h === 9 ? 2600 * jitter : 340 * office * jitter,
      900 * officeHours(Math.max(0, h - 2)) * jitter,
      520 * office * jitter,
    ];

    WORKLOADS.forEach((workload, w) => {
      const runs = workloadRuns[w];

      workload.handlers.forEach((handler) => {
        // ReserveStock slows to a crawl while the inventory breaker is flapping.
        const perRunMs = handler.name.includes('ReserveStock') && incident ? handler.perRunMs * 6 : handler.perRunMs;
        at(`jobstat:handler:${qualified(handler.name)}:hist:succeeded`, runs);
        at(`jobstat:handler:${qualified(handler.name)}:hist:dur`, runs * perRunMs);
      });

      // Every subscriber runs once per publish, so the type totals its handlers.
      const typeRuns = runs * workload.handlers.length;
      const typeMs = workload.handlers.reduce((sum, x) => sum + x.perRunMs, 0) / workload.handlers.length;
      at(`jobstat:type:${qualified(workload.type)}:hist:succeeded`, typeRuns);
      at(`jobstat:type:${qualified(workload.type)}:hist:dur`, typeRuns * typeMs);
    });

    // --- Queues -------------------------------------------------------------
    // Three different rhythms on purpose: the default queue follows the office day, reports is a
    // batch window, and the webhook queue is driven by vendors who call whenever they like.
    at('qwait:default:hist:count', 1500 * office * jitter);
    at('qwait:default:hist:dur', 1500 * office * jitter * (incident ? 340 : 70));
    at('qwait:reports:hist:count', 380 * batch);
    at('qwait:reports:hist:dur', 380 * batch * 4400);
    at('qwait:warp-webhooks:hist:count', 120 * steadyFlow(i));
    at('qwait:warp-webhooks:hist:dur', 120 * steadyFlow(i) * 70);

    // --- Deadlines ----------------------------------------------------------
    at(`deadline:${qualified('Acme.Reports.GenerateReportRequest')}:hist:count`, 240 * batch);
    at(`deadline:${qualified('Acme.Ledger.NightlyExportRequest')}:hist:count`, 120 * batch);
    // The export only misses when it runs, and it runs only at night.
    at(`deadline:${qualified('Acme.Ledger.NightlyExportRequest')}:hist:miss`, batch > 0 ? 38 * batch * jitter : 0);

    // --- Adapters -----------------------------------------------------------
    at('adapter:payments:hist:success', 700 * office * jitter);
    at('adapter:payments:hist:failed', 700 * office * jitter * 0.008);
    // Shipping is booked in one afternoon push rather than spread across the day.
    at('adapter:shipping:hist:success', h >= 14 && h <= 17 ? 620 * jitter : 90 * office * jitter);
    at('adapter:shipping:hist:failed', h >= 14 && h <= 17 ? 28 * jitter : 3);
    at('adapter:inventory:hist:success', incident ? 40 * jitter : 300 * office * jitter);
    at('adapter:inventory:hist:failed', incident ? 120 * jitter : 4 * office);
    at('adapter:inventory:hist:circuitopen', incident ? 260 * jitter : 0);

    // --- Endpoints ----------------------------------------------------------
    // A mobile app polls the read endpoint around the clock; the write endpoint is office-hours;
    // the webhook receiver is vendor-driven with retry bursts; the report download is batch-adjacent.
    at('endpoint:GET /orders/{id}:hist:success', 900 * steadyFlow(i) + 1500 * office * jitter);
    at('endpoint:POST /orders:hist:success', 800 * office * jitter);
    at('endpoint:POST /orders:hist:failed', 800 * office * jitter * 0.004);
    at('endpoint:POST /webhooks/receive:hist:success', 190 * steadyFlow(i));
    at('endpoint:POST /webhooks/receive:hist:failed', i % 6 === 0 ? 34 * jitter : 2);
    at('endpoint:GET /reports/{id}/download:hist:success', h >= 5 && h <= 11 ? 70 * jitter : 6);
    at('endpoint:GET /reports/{id}/download:hist:failed', h >= 5 && h <= 11 ? 7 * jitter : 0);

    // --- Client -------------------------------------------------------------
    // Browsers are busiest when the office is closed.
    at('clientevent:total:vital:hist', 480 * evening * jitter);
    at('clientevent:total:log:hist', 300 * evening * jitter);
    at('clientevent:total:error:hist', 26 * evening * jitter + (incident ? 40 * jitter : 0));

    // --- Issues -------------------------------------------------------------
    // A regression that appears at a deploy and keeps going, beside a long-standing low-level one.
    at('errorgroup:job-nullref-processorder', i <= 14 ? 18 * jitter : 1);
    at('errorgroup:client-typeerror-checkout', 4 + seeded(i + 71) * 3);
    at('errorgroup:adapter-timeout-inventory', incident ? 46 * jitter : 0);

    // --- System -------------------------------------------------------------
    // Drops happen when a pipeline is saturated, which is exactly during the busiest hours.
    at('warpsys:records-dropped:adapter', incident ? 210 * jitter : 0);
    at('warpsys:records-dropped:client', evening > 0.8 && i % 3 === 0 ? 120 * jitter : 0);
  }

  return points;
}


// ============================================================
// Concurrency limits
// ============================================================

export const demoConcurrencyLimits: ConcurrencyLimitInfo[] = [
  { name: 'payment-api', limit: 5, updatedAt: ago(60 * 30) },
  { name: 'report-generation', limit: 3, updatedAt: ago(60 * 60 * 6) },
  { name: 'email-throttle', limit: 10, updatedAt: ago(60 * 60 * 24 * 2) },
];

// ============================================================
// Rate limits
// ============================================================

export const demoRateLimits: RateLimitInfo[] = [
  { name: 'external-api', count: 100, windowSeconds: 60, updatedAt: ago(60 * 15) },
  { name: 'newsletter-send', count: 500, windowSeconds: 3600, updatedAt: ago(60 * 60 * 4) },
];

// ============================================================
// Realtime chart seed (60 seconds of pre-populated data)
// ============================================================

export function generateRealtimeHistory(): RealtimePoint[] {
  const nowSec = Math.floor(NOW / 1000);
  // The chart's frozen-clock window spans [now-62s, now-2s] (RealtimeChart). With the
  // demo clock pinned, no live points scroll in to fill it, so the seed must cover the
  // whole window itself. Generate 66 points ending at `now` (oldest = now-65s) so the
  // line reaches past both edges — otherwise a 60-point [now-59s, now] seed leaves a
  // ~3s gap on the left of the window.
  const points = 66;
  return Array.from({ length: points }, (_, i) => ({
    ts: nowSec - (points - 1 - i),
    succeeded: Math.round(15 + seeded(i) * 10 + Math.sin(i * 0.4) * 3),
    failed: seeded(i + 200) > 0.85 ? Math.round(1 + seeded(i + 300) * 2) : 0,
  }));
}

// ============================================================
// Job lists by state
// ============================================================

export const enqueuedJobs = makeJobs(23, State.Enqueued, 120);

export const processingJobs: JobModel[] = [
  {
    ...makeJob(0, State.Processing, 15),
    id: IDS.processingJob,
    type: 'Acme.Reports.GenerateQuarterlyReport',
    handlerType: 'Acme.Reports.GenerateQuarterlyReportHandler',
  },
  ...makeJobs(7, State.Processing, 30).map((j, i) => ({ ...j, id: uid(i + 100) })),
];


export const scheduledJobs = Array.from({ length: 12 }, (_, i) =>
  makeJob(i, State.Scheduled, 120 + i * 30, true),
);

// Retrying is a filter over Scheduled + Enqueued, so these are deliberately drawn from the same
// pool as scheduledJobs — in the real dashboard the identical rows appear on both tabs.
export const retryingJobs: JobModel[] = Array.from({ length: 7 }, (_, i) => {
  const retryCount = (i % 3) + 1;

  return {
    ...makeJob(i + 40, State.Scheduled, 45 + i * 30, true),
    retryCount,
    // Next attempt follows the default retry schedule [15, 60, 300] seconds — makeJob's
    // scheduled-job offset is hours out, which would read as a delayed publish, not a backoff.
    scheduleTime: future([15, 60, 300][retryCount - 1] + i * 7),
  };
});

export const completedJobs: JobModel[] = [
  {
    ...makeJob(0, State.Completed, 180),
    id: IDS.completedJobWithTrace,
    type: 'Acme.Orders.ProcessOrderRequest',
    handlerType: 'Acme.Orders.ProcessOrderHandler',
  },
  ...makeJobs(19, State.Completed, 60),
];

export const failedJobs: JobModel[] = [
  {
    ...makeJob(0, State.Failed, 300),
    id: IDS.failedJob,
    type: 'Acme.Notifications.SendEmailRequest',
    handlerType: 'Acme.Notifications.SendEmailCommand',
  },
  ...Array.from({ length: 26 }, (_, i) => ({
    ...makeJob(i + 1, State.Failed, 300 + i * 30),
    type: 'Acme.Notifications.SendEmailRequest',
    handlerType: 'Acme.Notifications.SendEmailCommand',
  })),
  ...Array.from({ length: 12 }, (_, i) => ({
    ...makeJob(i + 30, State.Failed, 400 + i * 30),
    type: 'Acme.Payments.ProcessPaymentRequest',
    handlerType: 'Acme.Payments.ProcessPaymentHandler',
  })),
  ...Array.from({ length: 8 }, (_, i) => ({
    ...makeJob(i + 50, State.Failed, 500 + i * 30),
    type: 'Acme.Inventory.SyncInventoryRequest',
    handlerType: 'Acme.Inventory.SyncInventoryHandler',
  })),
];

export const awaitingJobs = makeJobs(3, State.Awaiting, 90);

export const deletedJobs = makeJobs(20, State.Deleted, 600);

// ============================================================
// Failed job type breakdown
// ============================================================

export const failedJobTypes: TypeCountModel[] = [
  { type: 'Acme.Notifications.SendEmailRequest', count: 27 },
  { type: 'Acme.Payments.ProcessPaymentRequest', count: 12 },
  { type: 'Acme.Inventory.SyncInventoryRequest', count: 8 },
];

// ============================================================
// Messages
// ============================================================

function makeMessage(
  seed: number,
  state: number,
  totalJobs: number,
  completed: number,
  failed: number,
): JobGroupModel {
  return {
    id: uid(seed + 5000),
    kind: 2,
    currentState: state as typeof State.Enqueued,
    jobCount: totalJobs,
    createTime: ago(300 + seed * 60),
    type: TYPES[seed % TYPES.length].type,
    payload: null,
    queue: seed % 3 === 0 ? 'high-priority' : 'default',
    totalJobs,
    completedJobs: completed,
    failedJobs: failed,
    deletedJobs: 0,
    continuationOptions: null,
  };
}

const messagesAll: JobGroupModel[] = [
  { ...makeMessage(0, State.Enqueued, 4, 0, 0), id: IDS.message1 },
  makeMessage(1, State.Enqueued, 3, 0, 0),
  makeMessage(2, State.Enqueued, 6, 0, 0),
  makeMessage(3, State.Enqueued, 2, 0, 0),
  makeMessage(4, State.Enqueued, 5, 0, 0),
  makeMessage(5, State.Processing, 8, 3, 0),
  makeMessage(6, State.Processing, 6, 2, 1),
  makeMessage(7, State.Processing, 10, 5, 0),
  ...Array.from({ length: 10 }, (_, i) =>
    makeMessage(10 + i, State.Completed, 4 + (i % 5), 4 + (i % 5), 0),
  ),
  ...Array.from({ length: 5 }, (_, i) =>
    makeMessage(30 + i, State.Failed, 5, 3, 2),
  ),
];

export function getMessages(state?: string): JobGroupModel[] {
  if (!state) {
    return messagesAll;
  }
  const stateMap: Record<string, number> = {
    enqueued: State.Enqueued,
    processing: State.Processing,
    completed: State.Completed,
    failed: State.Failed,
  };
  const s = stateMap[state];
  return s != null ? messagesAll.filter((m) => m.currentState === s) : messagesAll;
}

// ============================================================
// Batches
// ============================================================

const batchNames = ['Nightly invoice run', 'Departure seat sync', 'Catalog reindex', 'Shipment labels', 'Price export'];

function makeBatch(
  seed: number,
  state: number,
  totalJobs: number,
  completed: number,
  failed: number,
): JobGroupModel {
  return {
    id: uid(seed + 6000),
    kind: 3,
    currentState: state as typeof State.Enqueued,
    jobCount: totalJobs,
    createTime: ago(200 + seed * 45),
    // A batch's name is optional (IBatchPublisher.StartNew's `name`); every fifth one is left unnamed
    // so the list's empty-name rendering stays exercised.
    type: seed % 5 === 2 ? null : batchNames[seed % batchNames.length],
    payload: null,
    queue: seed % 3 === 1 ? 'bulk' : 'default',
    totalJobs,
    completedJobs: completed,
    failedJobs: failed,
    deletedJobs: 0,
    continuationOptions: seed % 4 === 0 ? 1 : null,
  };
}

const batchesAll: JobGroupModel[] = [
  { ...makeBatch(0, State.Processing, 25, 18, 1), id: IDS.batch1 },
  makeBatch(1, State.Processing, 50, 35, 2),
  makeBatch(2, State.Processing, 10, 3, 0),
  makeBatch(3, State.Processing, 100, 72, 5),
  makeBatch(4, State.Processing, 8, 6, 0),
  makeBatch(5, State.Awaiting, 15, 0, 0),
  makeBatch(6, State.Awaiting, 20, 0, 0),
  ...Array.from({ length: 10 }, (_, i) =>
    makeBatch(10 + i, State.Completed, 20 + i * 5, 20 + i * 5, 0),
  ),
  ...Array.from({ length: 3 }, (_, i) =>
    makeBatch(25 + i, State.Failed, 30, 25, 5),
  ),
  makeBatch(30, State.Deleted, 10, 8, 2),
];

export function getBatches(state?: string): JobGroupModel[] {
  if (!state) {
    return batchesAll;
  }
  const stateMap: Record<string, number> = {
    processing: State.Processing,
    awaiting: State.Awaiting,
    completed: State.Completed,
    failed: State.Failed,
    deleted: State.Deleted,
  };
  const s = stateMap[state];
  return s != null ? batchesAll.filter((b) => b.currentState === s) : batchesAll;
}

// ============================================================
// Recurring jobs
// ============================================================

// A definition registered without options: UTC, no end.
const scheduleDefaults = { timeZone: null, endAt: null, maxRuns: null, runCount: 0 } as const;

export const recurringJobs: RecurringJobModel[] = [
  {
    id: 1, name: 'Daily Report', cron: '0 8 * * *',
    type: 'Acme.Reports.GenerateReportRequest',
    nextExecution: future(3600), lastExecution: ago(82800), createdAt: ago(86400 * 30),
    disabledAt: null,
    hasLastRun: true, lastRunAt: ago(82800),
    lastJobId: uid(901), lastState: State.Completed, lastRunCleanedUp: false,
    ...scheduleDefaults,
  },
  {
    id: 2, name: 'Inventory Sync', cron: '*/15 * * * *',
    type: 'Acme.Inventory.SyncInventoryRequest',
    nextExecution: future(600), lastExecution: ago(300), createdAt: ago(86400 * 60),
    disabledAt: null,
    hasLastRun: true, lastRunAt: ago(300),
    lastJobId: uid(902), lastState: State.Processing, lastRunCleanedUp: false,
    ...scheduleDefaults,
  },
  {
    id: 3, name: 'Email Digest', cron: '0 18 * * 1-5',
    type: 'Acme.Notifications.SendEmailRequest',
    nextExecution: future(86400), lastExecution: ago(86400), createdAt: ago(86400 * 90),
    disabledAt: ago(3600),
    hasLastRun: true, lastRunAt: ago(86400),
    lastJobId: uid(903), lastState: State.Failed, lastRunCleanedUp: false,
    ...scheduleDefaults,
  },
  {
    id: 4, name: 'Tax Calculation', cron: '0 0 1 * *',
    type: 'Acme.Billing.CalculateTaxRequest',
    nextExecution: future(86400 * 15), lastExecution: ago(86400 * 15), createdAt: ago(86400 * 180),
    disabledAt: null,
    hasLastRun: true, lastRunAt: ago(86400 * 15),
    lastJobId: null, lastState: State.Completed, lastRunCleanedUp: true,
    ...scheduleDefaults,
  },
  {
    // A deliberately verbose schedule: its plain-English reading is far longer than the fixed
    // Schedule column, so this row is what exercises the truncate-plus-full-text-in-the-hint path.
    id: 6, name: 'Business Hours Sync', cron: '5 9-17 * * 1-5',
    type: 'Acme.Inventory.SyncInventoryRequest',
    // The schedule fired an hour ago, then someone triggered it by hand: the last run is the manual
    // one, while lastExecution still names the scheduled occurrence.
    nextExecution: future(1800), lastExecution: ago(3600), createdAt: ago(86400 * 12),
    disabledAt: null,
    hasLastRun: true, lastRunAt: ago(1200),
    lastJobId: uid(906), lastState: State.Completed, lastRunCleanedUp: false,
    ...scheduleDefaults,
  },
  {
    // Only ever started with Trigger (issue #472): the scheduler never fired it, so lastExecution is
    // null, yet it has a last run with a time and a result.
    id: 7, name: 'Nightly Summary', cron: '0 2 * * *',
    type: 'Acme.Reports.NightlySummaryJob',
    nextExecution: future(43200), lastExecution: null, createdAt: ago(86400 * 2),
    disabledAt: ago(86400),
    hasLastRun: true, lastRunAt: ago(900),
    lastJobId: uid(907), lastState: State.Completed, lastRunCleanedUp: false,
    ...scheduleDefaults,
  },
  {
    id: 5, name: 'Order Cleanup', cron: '0 3 * * *',
    type: 'Acme.Orders.ProcessOrderRequest',
    nextExecution: future(28800), lastExecution: ago(57600), createdAt: ago(86400 * 7),
    disabledAt: null,
    hasLastRun: true, lastRunAt: ago(57600),
    lastJobId: null, lastState: null, lastRunCleanedUp: true,
    ...scheduleDefaults,
  },
  {
    // Read in a time zone and stops at the end of June: the schedule reading names the zone, and the
    // hint and detail page show the end.
    id: 8, name: 'Morning Briefing', cron: '0 9 * * 1-5',
    type: 'Acme.Reports.MorningBriefingRequest',
    nextExecution: future(7200), lastExecution: ago(79200), createdAt: ago(86400 * 20),
    disabledAt: null,
    hasLastRun: true, lastRunAt: ago(79200),
    lastJobId: uid(908), lastState: State.Completed, lastRunCleanedUp: false,
    timeZone: 'Europe/Zagreb',
    endAt: '2027-06-30T22:00:00Z', maxRuns: null, runCount: 14,
  },
  {
    // Made its three runs and stopped by itself: no next execution, and the pages say why.
    id: 9, name: 'Migration Backfill', cron: '0 1 * * *',
    type: 'Acme.Orders.BackfillOrdersRequest',
    nextExecution: null, lastExecution: ago(86400), createdAt: ago(86400 * 4),
    disabledAt: null,
    hasLastRun: true, lastRunAt: ago(86400),
    lastJobId: uid(909), lastState: State.Completed, lastRunCleanedUp: false,
    timeZone: null,
    endAt: null, maxRuns: 3, runCount: 3,
  },
];

// Definitions are addressed by NAME (the identity the real API keys on), so the demo router looks
// them up the same way. The surrogate id survives only as the fixtures' history seed.
export function getRecurringDetail(name: string): RecurringJobDetailModel {
  const rj = recurringJobs.find((r) => r.name === name) ?? recurringJobs[0];
  return {
    ...rj,
    message: JSON.stringify({ filter: 'stale', maxAge: '30d' }),
    updatedAt: ago(86400 * 2),
  };
}

export function getRecurringHistory(name: string): RecurringJobHistoryModel[] {
  const rj = recurringJobs.find((r) => r.name === name);
  const seed = rj?.id ?? 1;
  // When the definition's last run was a manual trigger, the newest row IS that run — the same job at
  // the same instant the list and the Details card report. Only a manual run leaves lastRunAt apart
  // from the scheduler's lastExecution in these fixtures.
  const lastRunAt = rj && rj.lastRunAt !== rj.lastExecution ? rj.lastRunAt : null;
  const rows = Array.from({ length: 15 }, (_, i): RecurringJobHistoryModel => ({
    jobId: i === 0 && lastRunAt ? (rj?.lastJobId ?? null) : i < 12 ? uid(8000 + seed * 100 + i) : null,
    createdAt: i === 0 && lastRunAt ? lastRunAt : ago(i * 86400 + seed * 3600),
    jobExists: i < 12,
    type: rj?.type ?? null,
    // i < 12: live job row. i 12-13: skipped (nothing ran). i 14: the job row was swept but
    // ExpirationCleanup stamped FinalState, so the outcome outlived it.
    currentState: i < 12 ? (i === 3 ? State.Failed : State.Completed) : i === 14 ? State.Completed : null,
    skipped: i >= 12 && i < 14,
  }));

  // A definition the scheduler never fired (lastExecution is null) has only its few manual runs.
  return rj && rj.lastExecution === null ? rows.slice(0, 2) : rows;
}

// ============================================================
// Servers & workers
// ============================================================

function makeWorkers(serverId: string, count: number, startSeed: number): import('@/types').WorkerModel[] {
  return Array.from({ length: count }, (_, i) => ({
    workerId:
      i === 0 && serverId === IDS.server1
        ? IDS.worker1
        : uid(startSeed + i),
    startedTime: ago(7200 + i * 60),
    lastHeartbeatTime: ago(Math.round(seeded(startSeed + i) * 15)),
    currentJobId: i < 3 ? uid(9000 + startSeed + i) : null,
    currentJobType: i < 3 ? TYPES[i % TYPES.length].type : null,
    queues: i < 5 ? 'default' : 'default,high-priority',
    pollingIntervalMs: 1000,
    workerGroupId: i < 5 ? IDS.workerGroup1 : IDS.workerGroup2,
    workerGroupPausedAt: null,
  }));
}

export const servers: ServerModel[] = [
  {
    id: IDS.server1,
    serverName: 'warp-prod-server-1',
    // The demo applications roster lists both servers as checkout-worker instances.
    application: 'checkout-worker',
    startedTime: ago(7200),
    lastHeartbeatTime: ago(3),
    serviceCount: 10,
    cpuUsagePercent: 12.4,
    memoryWorkingSetBytes: 287000000,
    pausedAt: null,
    workers: makeWorkers(IDS.server1, 10, 200),
  },
  {
    id: IDS.server2,
    serverName: 'warp-prod-server-2',
    application: 'checkout-worker',
    startedTime: ago(3600),
    lastHeartbeatTime: ago(5),
    serviceCount: 5,
    cpuUsagePercent: 4.8,
    memoryWorkingSetBytes: 142000000,
    pausedAt: null,
    workers: makeWorkers(IDS.server2, 5, 300),
  },
];

// ============================================================
// Server tasks & logs
// ============================================================

export const serverTasks: ServerTaskSummary[] = [
  { taskName: 'HeartbeatTask', lastStatus: 'Completed', lastMessage: 'Heartbeat sent', lastRun: ago(10), lastDurationMs: 12, intervalSeconds: 15 },
  { taskName: 'CounterAggregatorTask', lastStatus: 'Completed', lastMessage: 'Aggregated 847 counters', lastRun: ago(28), lastDurationMs: 145, intervalSeconds: 60 },
  { taskName: 'MessageRoutingTask', lastStatus: 'Completed', lastMessage: 'Routed 3 messages', lastRun: ago(2), lastDurationMs: 34, intervalSeconds: 1 },
  { taskName: 'OrchestrationTask', lastStatus: 'Completed', lastMessage: 'Finalized 2 batches', lastRun: ago(5), lastDurationMs: 67, intervalSeconds: 10 },
  { taskName: 'StaleJobRecoveryTask', lastStatus: 'Completed', lastMessage: 'No stale jobs', lastRun: ago(120), lastDurationMs: 8, intervalSeconds: 300 },
  { taskName: 'ExpirationCleanupTask', lastStatus: 'Completed', lastMessage: 'Deleted 156 expired jobs', lastRun: ago(60), lastDurationMs: 892, intervalSeconds: 300 },
  { taskName: 'RecurringJobSchedulerTask', lastStatus: 'Completed', lastMessage: 'Scheduled 1 job', lastRun: ago(45), lastDurationMs: 23, intervalSeconds: 60 },
  { taskName: 'ServerCleanupTask', lastStatus: 'Completed', lastMessage: 'No stale servers', lastRun: ago(300), lastDurationMs: 5, intervalSeconds: 600 },
];

export function getServerLogs(taskName?: string, serverId?: string): ServerLogModel[] {
  // The idle collection records only a run that collected: one row, on one demo server.
  if (taskName === 'IdleCollection') {
    return serverId === IDS.server1
      ? [{
          id: 9001,
          taskName,
          status: 'Completed',
          message: 'Heap 580 MB -> 150 MB, committed 600 MB -> 210 MB',
          timestamp: ago(1800),
          durationMs: 140,
        }]
      : [];
  }

  const tasks = taskName ? [taskName] : serverTasks.map((t) => t.taskName);
  const logs: ServerLogModel[] = [];
  let logId = 1;
  for (const task of tasks) {
    for (let i = 0; i < 10; i++) {
      const isWarning = i === 4 && task === 'ExpirationCleanupTask';
      logs.push({
        id: logId++,
        taskName: task,
        status: isWarning ? 'Warning' : 'Completed',
        message: isWarning
          ? 'Lock contention on warp.jobs, retrying...'
          : `${task} executed successfully`,
        timestamp: ago(i * 60 + tasks.indexOf(task) * 10),
        durationMs: Math.round(10 + seeded(logId) * 200),
      });
    }
  }

  return logs.sort((a, b) => b.timestamp.localeCompare(a.timestamp));
}

// ============================================================
// Worker detail & logs
// ============================================================

export function getWorkerDetail(workerId: string): WorkerDetailModel {
  for (const server of servers) {
    const worker = server.workers.find((w) => w.workerId === workerId);
    if (worker) {
      return {
        workerId: worker.workerId,
        startedTime: worker.startedTime,
        lastHeartbeatTime: worker.lastHeartbeatTime,
        currentJobId: worker.currentJobId,
        currentJobType: worker.currentJobType,
        serverId: server.id,
        serverName: server.serverName,
        queues: worker.queues,
        pollingIntervalMs: worker.pollingIntervalMs,
        serverPausedAt: server.pausedAt,
        workerGroupId: worker.workerGroupId,
        workerGroupPausedAt: worker.workerGroupPausedAt,
      };
    }
  }

  return {
    workerId,
    startedTime: ago(7200),
    lastHeartbeatTime: ago(5),
    currentJobId: null,
    currentJobType: null,
    serverId: IDS.server1,
    serverName: 'warp-prod-server-1',
    queues: 'default',
    pollingIntervalMs: 1000,
    serverPausedAt: null,
    workerGroupId: null,
    workerGroupPausedAt: null,
  };
}

export function getWorkerLogs(): WorkerJobLogModel[] {
  return Array.from({ length: 25 }, (_, i) => {
    const eventType =
      i % 5 === 4 ? 'Failed' : i % 2 === 0 ? 'Processing' : 'Completed';
    const t = TYPES[i % TYPES.length];
    const dur = Math.round(50 + seeded(i) * 500);
    return {
      id: uid(7000 + i),
      jobId: uid(7500 + i),
      jobType: t.type,
      eventType,
      timestamp: ago(i * 45 + 10),
      level: eventType === 'Failed' ? 'Error' : 'Information',
      message:
        eventType === 'Failed'
          ? 'System.TimeoutException: The operation has timed out.'
          : eventType === 'Processing'
            ? 'Job started'
            : `Completed in ${dur}ms`,
      exception:
        eventType === 'Failed'
          ? [
              'System.TimeoutException: The operation has timed out.',
              '   at Acme.Notifications.SmtpEmailClient.SendAsync(EmailMessage msg, CancellationToken ct)',
              '   at Acme.Notifications.SendEmailCommand.HandleAsync(SendEmailRequest request, CancellationToken ct)',
              '   at Warp.Worker.WarpWorkerService.ExecuteJobAsync(Job job, CancellationToken ct)',
            ].join('\n')
          : null,
      durationMs: eventType === 'Completed' ? dur : null,
    };
  });
}

// ============================================================
// Job detail — failed job
// ============================================================

export const jobDetailFailed: UnifiedJobDetailModel = {
  id: IDS.failedJob,
  kind: 1,
  type: 'Acme.Notifications.SendEmailRequest',
  currentState: State.Failed,
  createTime: ago(300),
  cancellationMode: CancellationMode.None,
  message: JSON.stringify({
    to: 'customer@example.com',
    subject: 'Order Confirmation #1042',
    template: 'order-confirmation',
    orderId: 1042,
  }),
  handlerType: 'Acme.Notifications.SendEmailCommand',
  scheduleTime: ago(300),
  retriedTimes: 3,
  maxRetries: 3,
  totalJobs: 0,
  completedJobs: 0,
  failedJobs: 0,
  deletedJobs: 0,
  continuationOptions: null,
  queue: 'default',
  traceId: null,
  parentJob: null,
  spawnedByJob: null,
  continuations: [],
  continuationCount: 0,
  spawnedJobs: [],
  spawnedJobCount: 0,
  origin: null,
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  metadata: { correlationId: 'order-1042', source: 'OrderService', MaxRetries: 3, RetriedTimes: 3, RetryDelays: [15, 60, 300] } as any,
  logs: [
    makeLog('log-f1', 'Created', 300, null, null),
    makeLog('log-f2', 'Processing', 299, null, null, null, 'Information', IDS.worker1),
    makeLog(
      'log-f3', 'Failed', 297,
      'System.Net.Sockets.SocketException: Connection refused',
      1850,
      [
        'System.Net.Sockets.SocketException: Connection refused',
        '   at System.Net.Sockets.Socket.AwaitableSocketAsyncEventArgs.ThrowException(SocketError error)',
        '   at System.Net.Sockets.Socket.ConnectAsync(EndPoint remoteEP, CancellationToken ct)',
        '   at Acme.Notifications.SmtpEmailClient.SendAsync(EmailMessage msg, CancellationToken ct)',
        '   at Acme.Notifications.SendEmailCommand.HandleAsync(SendEmailRequest request, CancellationToken ct)',
      ].join('\n'),
      'Error', IDS.worker1,
    ),
    makeLog('log-f4', 'Requeued', 250, 'Retry 1/3', null),
    makeLog('log-f5', 'Processing', 249, null, null, null, 'Information', IDS.worker1),
    makeLog('log-f6', 'Failed', 247, 'System.Net.Sockets.SocketException: Connection refused', 1720, null, 'Error', IDS.worker1),
    makeLog('log-f7', 'Requeued', 200, 'Retry 2/3', null),
    makeLog('log-f8', 'Processing', 199, null, null, null, 'Information', IDS.worker1),
    makeLog('log-f9', 'Failed', 197, 'System.Net.Sockets.SocketException: Connection refused', 1650, null, 'Error', IDS.worker1),
    makeLog('log-f10', 'Requeued', 150, 'Retry 3/3', null),
    makeLog('log-f11', 'Processing', 149, null, null, null, 'Information', IDS.worker1),
    makeLog('log-f12', 'Failed', 147, 'System.Net.Sockets.SocketException: Connection refused', 1580, null, 'Error', IDS.worker1),
  ],
};

// ============================================================
// Job detail — completed job with trace
// ============================================================

export const jobDetailCompleted: UnifiedJobDetailModel = {
  id: IDS.completedJobWithTrace,
  kind: 1,
  type: 'Acme.Orders.ProcessOrderRequest',
  currentState: State.Completed,
  createTime: ago(600),
  cancellationMode: CancellationMode.None,
  message: JSON.stringify({
    orderId: 2847,
    items: [
      { sku: 'WIDGET-001', qty: 3, price: 29.99 },
      { sku: 'GADGET-002', qty: 1, price: 149.99 },
    ],
    customerId: 'cust-42',
    shippingMethod: 'express',
  }),
  handlerType: 'Acme.Orders.ProcessOrderHandler',
  scheduleTime: ago(600),
  retriedTimes: 0,
  maxRetries: 3,
  totalJobs: 0,
  completedJobs: 0,
  failedJobs: 0,
  deletedJobs: 0,
  continuationOptions: null,
  queue: 'default',
  traceId: IDS.traceId,
  parentJob: null,
  spawnedByJob: null,
  continuations: [
    { id: IDS.trShipmentBatch, kind: 3, currentState: State.Completed, type: null, handlerType: null },
  ],
  continuationCount: 1,
  spawnedJobs: [
    { id: IDS.trCalculateTax, kind: 1, currentState: State.Completed, type: 'Acme.Billing.CalculateTaxRequest', handlerType: 'Acme.Billing.CalculateTaxHandler' },
  ],
  spawnedJobCount: 1,
  origin: { method: 'POST', routeTemplate: '/orders', user: 'alice', callId: '00000000-0000-0000-0000-0000000000aa', endpointId: 'UE9TVCAvb3JkZXJz' },
  metadata: { correlationId: 'order-2847', source: 'WebApp', priority: 'high' },
  logs: [
    makeLog('log-c1', 'Created', 600, null, null),
    makeLog('log-c2', 'Processing', 599, null, null, null, 'Information', IDS.worker1),
    makeLog('log-c3', 'Log', 598, 'Validating order #2847...', null, null, 'Information', IDS.worker1),
    makeLog('log-c4', 'Log', 597, 'Order validated successfully. Processing payment...', null, null, 'Information', IDS.worker1),
    makeLog('log-c5', 'Log', 596, 'Payment of $239.96 processed via Stripe.', null, null, 'Information', IDS.worker1),
    makeLog('log-c6', 'Log', 595, 'Creating shipment batch for 2 items...', null, null, 'Information', IDS.worker1),
    makeLog('log-c7', 'Log', 594, 'Spawning tax calculation job.', null, null, 'Information', IDS.worker1),
    makeLog('log-c8', 'Completed', 593, null, 4250, null, 'Information', IDS.worker1),
  ],
};

// ============================================================
// Processing-job detail with reported progress bars
// ============================================================

export const jobDetailProcessing: UnifiedJobDetailModel = {
  id: IDS.processingJob,
  kind: 1,
  type: 'Acme.Reports.GenerateQuarterlyReport',
  currentState: State.Processing,
  createTime: ago(120),
  cancellationMode: CancellationMode.None,
  message: '{ "quarter": "Q1-2026", "tenantId": "acme-corp" }',
  handlerType: 'Acme.Reports.GenerateQuarterlyReportHandler',
  scheduleTime: null,
  retriedTimes: 0,
  maxRetries: 0,
  totalJobs: 0,
  completedJobs: 0,
  failedJobs: 0,
  deletedJobs: 0,
  continuationOptions: 1,
  queue: 'reports',
  traceId: IDS.traceId,
  parentJob: null,
  spawnedByJob: null,
  continuations: [],
  continuationCount: 0,
  spawnedJobs: [],
  spawnedJobCount: 0,
  origin: null,
  metadata: { tenantId: 'acme-corp', priority: 'normal' },
  logs: [
    makeLog('log-p1', 'Created', 120, null, null),
    makeLog('log-p2', 'Processing', 119, null, null, null, 'Information', IDS.worker1),
    makeLog('log-p3', 'Log', 118, 'Connecting to data warehouse...', null, null, 'Information', IDS.worker1),
    makeLog('log-p4', 'Log', 110, 'Streaming source rows (42M)...', null, null, 'Information', IDS.worker1),
    makeProgress('log-p-d1', 110, 'download', 10, IDS.worker1),
    makeProgress('log-p-d2', 95, 'download', 35, IDS.worker1),
    makeProgress('log-p-d3', 80, 'download', 72, IDS.worker1),
    makeProgress('log-p-d4', 60, 'download', 100, IDS.worker1),
    // A chatty stretch so the Handler Output card has more than one page to show.
    ...Array.from({ length: 300 }, (_, i) =>
      makeLog(`log-p-s${i}`, 'Log', 105 - i * 0.15, `Streamed batch ${i + 1}/300 (140,000 rows)`, null, null, i % 50 === 49 ? 'Warning' : 'Information', IDS.worker1)),
    makeLog('log-p5', 'Log', 55, 'Aggregating by region...', null, null, 'Information', IDS.worker1),
    makeProgress('log-p-a1', 55, 'aggregate', 15, IDS.worker1),
    makeProgress('log-p-a2', 40, 'aggregate', 48, IDS.worker1),
    makeProgress('log-p-a3', 20, 'aggregate', 67, IDS.worker1),
    makeLog('log-p6', 'Log', 10, 'Rendering PDF...', null, null, 'Information', IDS.worker1),
    makeProgress('log-p-r1', 10, 'render', 8, IDS.worker1),
    makeProgress('log-p-r2', 5, 'render', 22, IDS.worker1),
  ],
};

// ============================================================
// Batch detail (unified format for /detail/{id})
// ============================================================

export const batchDetailUnified: UnifiedJobDetailModel = {
  id: IDS.batch1,
  kind: 3,
  type: null,
  currentState: State.Processing,
  createTime: ago(590),
  cancellationMode: CancellationMode.None,
  message: null,
  handlerType: null,
  scheduleTime: null,
  retriedTimes: 0,
  maxRetries: 0,
  totalJobs: 25,
  completedJobs: 18,
  failedJobs: 1,
  deletedJobs: 0,
  continuationOptions: 1,
  queue: 'default',
  traceId: IDS.traceId,
  parentJob: {
    id: IDS.completedJobWithTrace,
    kind: 1,
    currentState: State.Completed,
    type: 'Acme.Orders.ProcessOrderRequest',
    handlerType: 'Acme.Orders.ProcessOrderHandler',
  },
  spawnedByJob: null,
  continuations: [
    { id: IDS.trPublishInvoice, kind: 1, currentState: State.Awaiting, type: 'Acme.Billing.PublishInvoiceRequest', handlerType: 'Acme.Billing.PublishInvoiceHandler' },
  ],
  continuationCount: 1,
  spawnedJobs: [],
  spawnedJobCount: 0,
  origin: null,
  metadata: null,
  logs: [
    makeLog('log-b1', 'Created', 590, null, null),
    makeLog('log-b2', 'Processing', 589, '25 child jobs created', null),
  ],
};

const batchChildJobs: JobModel[] = Array.from({ length: 25 }, (_, i) => ({
  id: uid(4000 + i),
  type: 'Acme.Shipping.ShipItemRequest',
  message: JSON.stringify({ itemId: `ITEM-${1000 + i}`, destination: 'Warehouse B' }),
  createTime: ago(580 - i * 2),
  scheduleTime: ago(580 - i * 2),
  processedTime:
    i < 18
      ? ago(570 - i * 2)
      : i === 23
        ? ago(550)
        : null,
  currentState:
    i < 18
      ? State.Completed
      : i === 23
        ? State.Failed
        : i < 21
          ? State.Processing
          : State.Enqueued,
  cancellationMode: CancellationMode.None,
  handlerType: 'Acme.Shipping.ShipItemHandler',
}));

// Counted from the rows, so the state tabs' counts are the rows each tab pages through.
export const batchJobCounts: Record<string, number> = countChildrenByState(batchChildJobs);

// Children in one state, by its slug as the sidebar sends it (the server takes any declared state name). An
// unknown state answers nothing, as the server refuses it, rather than every child.
export function childrenInState(children: JobModel[], state: string): JobModel[] {
  const s = STATE_ORDER.find((x) => STATE_META[x].slug === state.toLowerCase());

  return s == null ? [] : children.filter((j) => j.currentState === s);
}

function countChildrenByState(children: JobModel[]): Record<string, number> {
  const slugs = ['enqueued', 'processing', 'completed', 'failed', 'awaiting', 'deleted', 'scheduled'];

  return Object.fromEntries(slugs.map((slug) => [slug, childrenInState(children, slug).length]));
}

export function getBatchChildren(state?: string): JobModel[] {
  if (!state) {
    return batchChildJobs;
  }
  return childrenInState(batchChildJobs, state);
}

// ============================================================
// Message detail (unified format for /detail/{id})
// ============================================================

export const messageDetailUnified: UnifiedJobDetailModel = {
  id: IDS.message1,
  kind: 2,
  type: 'Acme.Notifications.SendEmailRequest',
  currentState: State.Processing,
  createTime: ago(410),
  cancellationMode: CancellationMode.None,
  message: JSON.stringify({ subject: 'Weekly Digest', campaign: 'weekly-2026-w15' }),
  handlerType: null,
  scheduleTime: null,
  retriedTimes: 0,
  maxRetries: 0,
  totalJobs: 4,
  completedJobs: 3,
  failedJobs: 0,
  deletedJobs: 0,
  continuationOptions: null,
  queue: 'default',
  traceId: null,
  parentJob: null,
  spawnedByJob: null,
  continuations: [],
  continuationCount: 0,
  spawnedJobs: [],
  spawnedJobCount: 0,
  origin: null,
  metadata: null,
  logs: [
    makeLog('log-m1', 'Created', 410, null, null),
    makeLog('log-m2', 'Processing', 409, '4 handler jobs created', null),
  ],
};

const messageChildJobs: JobModel[] = Array.from({ length: 4 }, (_, i) => ({
  id: uid(4500 + i),
  type:
    i < 2
      ? 'Acme.Notifications.SendEmailRequest'
      : 'Acme.Notifications.NotifyCustomerRequest',
  message: JSON.stringify({ recipientId: `user-${100 + i}` }),
  createTime: ago(400 - i * 5),
  scheduleTime: ago(400 - i * 5),
  processedTime: i < 3 ? ago(395 - i * 5) : null,
  currentState: i < 3 ? State.Completed : State.Processing,
  cancellationMode: CancellationMode.None,
  handlerType:
    i < 2
      ? 'Acme.Notifications.SendEmailCommand'
      : 'Acme.Notifications.NotifyCustomerHandler',
}));

export const messageJobCounts: Record<string, number> = countChildrenByState(messageChildJobs);

export function getMessageChildren(state?: string): JobModel[] {
  if (!state) {
    return messageChildJobs;
  }
  return childrenInState(messageChildJobs, state);
}

// ============================================================
// Trace tree
// ============================================================

export const traceJobs: TraceJobModel[] = [
  { id: IDS.trProcessOrder, kind: 1, type: 'Acme.Orders.ProcessOrderRequest', handlerType: 'Acme.Orders.ProcessOrderHandler', currentState: State.Completed, parentJobId: null, spawnedByJobId: null, createTime: ago(600) },
  { id: IDS.trShipmentBatch, kind: 3, type: null, handlerType: null, currentState: State.Completed, parentJobId: IDS.trProcessOrder, spawnedByJobId: null, createTime: ago(595) },
  { id: IDS.trShipItem1, kind: 1, type: 'Acme.Shipping.ShipItemRequest', handlerType: 'Acme.Shipping.ShipItemHandler', currentState: State.Completed, parentJobId: IDS.trShipmentBatch, spawnedByJobId: null, createTime: ago(594) },
  { id: IDS.trShipItem2, kind: 1, type: 'Acme.Shipping.ShipItemRequest', handlerType: 'Acme.Shipping.ShipItemHandler', currentState: State.Completed, parentJobId: IDS.trShipmentBatch, spawnedByJobId: null, createTime: ago(593) },
  { id: IDS.trShipItem3, kind: 1, type: 'Acme.Shipping.ShipItemRequest', handlerType: 'Acme.Shipping.ShipItemHandler', currentState: State.Completed, parentJobId: IDS.trShipmentBatch, spawnedByJobId: null, createTime: ago(592) },
  { id: IDS.trShipItem4, kind: 1, type: 'Acme.Shipping.ShipItemRequest', handlerType: 'Acme.Shipping.ShipItemHandler', currentState: State.Completed, parentJobId: IDS.trShipmentBatch, spawnedByJobId: null, createTime: ago(591) },
  { id: IDS.trShipItem5, kind: 1, type: 'Acme.Shipping.ShipItemRequest', handlerType: 'Acme.Shipping.ShipItemHandler', currentState: State.Completed, parentJobId: IDS.trShipmentBatch, spawnedByJobId: null, createTime: ago(590) },
  { id: IDS.trPublishInvoice, kind: 1, type: 'Acme.Billing.PublishInvoiceRequest', handlerType: 'Acme.Billing.PublishInvoiceHandler', currentState: State.Completed, parentJobId: null, spawnedByJobId: IDS.trShipItem1, createTime: ago(585) },
  { id: IDS.trNotification, kind: 2, type: 'Acme.Notifications.InvoiceNotification', handlerType: null, currentState: State.Completed, parentJobId: null, spawnedByJobId: IDS.trPublishInvoice, createTime: ago(580) },
  { id: IDS.trSendEmail, kind: 1, type: 'Acme.Notifications.SendEmailRequest', handlerType: 'Acme.Notifications.SendEmailCommand', currentState: State.Completed, parentJobId: IDS.trNotification, spawnedByJobId: null, createTime: ago(579) },
  { id: IDS.trNotifyCustomer, kind: 1, type: 'Acme.Notifications.NotifyCustomerRequest', handlerType: 'Acme.Notifications.NotifyCustomerHandler', currentState: State.Completed, parentJobId: IDS.trNotification, spawnedByJobId: null, createTime: ago(578) },
  { id: IDS.trCalculateTax, kind: 1, type: 'Acme.Billing.CalculateTaxRequest', handlerType: 'Acme.Billing.CalculateTaxHandler', currentState: State.Completed, parentJobId: null, spawnedByJobId: IDS.trProcessOrder, createTime: ago(598) },
];

const sagaMin = (m: number) => new Date(Date.now() - m * 60 * 1000).toISOString();

export const demoSagas = [
  { id: '11111111-1111-1111-1111-111111111111', type: 'Acme.Orders.OrderSaga', correlationKey: 'O-1042', createdAt: sagaMin(8), updatedAt: sagaMin(2) },
  { id: '22222222-2222-2222-2222-222222222222', type: 'Acme.Orders.OrderSaga', correlationKey: 'O-1041', createdAt: sagaMin(15), updatedAt: sagaMin(4) },
  { id: '33333333-3333-3333-3333-333333333333', type: 'Acme.Billing.InvoiceSaga', correlationKey: 'inv-2026-05-1147', createdAt: sagaMin(35), updatedAt: sagaMin(10) },
  { id: '44444444-4444-4444-4444-444444444444', type: 'Acme.Approvals.ApprovalSaga', correlationKey: 'doc-9923', createdAt: sagaMin(120), updatedAt: sagaMin(45) },
  { id: '55555555-5555-5555-5555-555555555555', type: 'Acme.Orders.OrderSaga', correlationKey: 'O-1038', createdAt: sagaMin(720), updatedAt: sagaMin(700) },
];

// ============================================================
// Background Services fixtures
// ============================================================

// Stable server IDs for the demo — distinct from dashboard server IDs so logs
// look like they come from a different (worker) host pool.
const BS_SERVER1_ID = uid(90001);
const BS_SERVER2_ID = uid(90002);
const BS_SERVER1_NAME = 'warp-demo-server';
const BS_SERVER2_NAME = 'warp-demo-worker-2';

export const demoBackgroundServices: BackgroundServiceListItem[] = [
  {
    name: 'JobStatsLoggerService',
    scope: ServiceScope.Singleton,
    runningCount: 1,
    waitingCount: 1,
    faultedCount: 0,
    configurationMismatchCount: 0,
    totalInstances: 2,
    totalRestartCount: 1,
    lastErrorType: null,
  },
  {
    name: 'OutboxDrainerService',
    scope: ServiceScope.Singleton,
    runningCount: 1,
    waitingCount: 0,
    faultedCount: 0,
    configurationMismatchCount: 0,
    totalInstances: 1,
    totalRestartCount: 0,
    lastErrorType: null,
  },
  {
    name: 'TickCounterService',
    scope: ServiceScope.PerServer,
    runningCount: 2,
    waitingCount: 0,
    faultedCount: 0,
    configurationMismatchCount: 0,
    totalInstances: 2,
    totalRestartCount: 0,
    lastErrorType: null,
  },
];

export const demoBackgroundServiceDetails: Record<string, BackgroundServiceDetail> = {
  TickCounterService: {
    name: 'TickCounterService',
    declaredScope: ServiceScope.PerServer,
    firstSeenAt: ago(60 * 30),
    lastSeenAt: ago(4),
    instances: [
      {
        serverId: BS_SERVER1_ID,
        serverName: BS_SERVER1_NAME,
        serviceName: 'TickCounterService',
        declaredScope: ServiceScope.PerServer,
        status: BackgroundServiceStatus.Running,
        startedAt: ago(60 * 30),
        lastHeartbeatAt: ago(4),
        lastError: null,
        lastErrorAt: null,
        restartCount: 0,
      },
      {
        serverId: BS_SERVER2_ID,
        serverName: BS_SERVER2_NAME,
        serviceName: 'TickCounterService',
        declaredScope: ServiceScope.PerServer,
        status: BackgroundServiceStatus.Running,
        startedAt: ago(60 * 25),
        lastHeartbeatAt: ago(6),
        lastError: null,
        lastErrorAt: null,
        restartCount: 0,
      },
    ],
  },
  JobStatsLoggerService: {
    name: 'JobStatsLoggerService',
    declaredScope: ServiceScope.Singleton,
    firstSeenAt: ago(60 * 45),
    lastSeenAt: ago(2),
    instances: [
      {
        serverId: BS_SERVER1_ID,
        serverName: BS_SERVER1_NAME,
        serviceName: 'JobStatsLoggerService',
        declaredScope: ServiceScope.Singleton,
        status: BackgroundServiceStatus.Running,
        startedAt: ago(60 * 45),
        lastHeartbeatAt: ago(2),
        lastError: null,
        lastErrorAt: null,
        restartCount: 0,
      },
      {
        serverId: BS_SERVER2_ID,
        serverName: BS_SERVER2_NAME,
        serviceName: 'JobStatsLoggerService',
        declaredScope: ServiceScope.Singleton,
        status: BackgroundServiceStatus.Waiting,
        startedAt: ago(60 * 40),
        lastHeartbeatAt: ago(7),
        lastError: 'System.InvalidOperationException: Stats DB context returned null for aggregation window 2026-05-18T03:00:00Z.\n   at Acme.BackgroundServices.JobStatsLoggerService.LogAsync(CancellationToken ct)\n   at Warp.Core.BackgroundServices.WarpBackgroundService.ExecuteAsync(CancellationToken ct)',
        lastErrorAt: ago(60 * 38),
        restartCount: 1,
      },
    ],
  },
  OutboxDrainerService: {
    name: 'OutboxDrainerService',
    declaredScope: ServiceScope.Singleton,
    firstSeenAt: ago(60 * 120),
    lastSeenAt: ago(3),
    instances: [
      {
        serverId: BS_SERVER1_ID,
        serverName: BS_SERVER1_NAME,
        serviceName: 'OutboxDrainerService',
        declaredScope: ServiceScope.Singleton,
        status: BackgroundServiceStatus.Running,
        startedAt: ago(60 * 120),
        lastHeartbeatAt: ago(3),
        lastError: null,
        lastErrorAt: null,
        restartCount: 0,
      },
    ],
  },
};

export const demoBackgroundServiceLeases: Record<string, BackgroundServiceLeaseDto> = {
  JobStatsLoggerService: {
    serviceName: 'JobStatsLoggerService',
    holderServerId: BS_SERVER1_ID,
    holderServerName: BS_SERVER1_NAME,
    leaseExpiresAt: future(25),
  },
  OutboxDrainerService: {
    serviceName: 'OutboxDrainerService',
    holderServerId: BS_SERVER1_ID,
    holderServerName: BS_SERVER1_NAME,
    leaseExpiresAt: future(18),
  },
};

// Logs per service — IDs are sequential integers, newest-first (highest id = most recent).
// TickCounterService logs
const tickLogs: BackgroundServiceLogDto[] = [
  { id: 1030, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'TickCounterService', timestamp: ago(8), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Tick #18421 — enqueued: 4, processing: 2', exceptionType: null, exceptionMessage: null },
  { id: 1029, serverId: BS_SERVER2_ID, serverName: BS_SERVER2_NAME, serviceName: 'TickCounterService', timestamp: ago(12), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Tick #18421 — enqueued: 3, processing: 1', exceptionType: null, exceptionMessage: null },
  { id: 1028, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'TickCounterService', timestamp: ago(18), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Tick #18420 — enqueued: 6, processing: 3', exceptionType: null, exceptionMessage: null },
  { id: 1027, serverId: BS_SERVER2_ID, serverName: BS_SERVER2_NAME, serviceName: 'TickCounterService', timestamp: ago(22), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Tick #18420 — enqueued: 5, processing: 2', exceptionType: null, exceptionMessage: null },
  { id: 1026, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'TickCounterService', timestamp: ago(38), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Tick #18419 — enqueued: 2, processing: 0', exceptionType: null, exceptionMessage: null },
  { id: 1025, serverId: BS_SERVER2_ID, serverName: BS_SERVER2_NAME, serviceName: 'TickCounterService', timestamp: ago(42), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Tick #18419 — enqueued: 1, processing: 0', exceptionType: null, exceptionMessage: null },
  { id: 1002, serverId: BS_SERVER2_ID, serverName: BS_SERVER2_NAME, serviceName: 'TickCounterService', timestamp: ago(60 * 25 + 2), level: LogLevel.Information, source: BackgroundServiceLogSource.Lifecycle, message: 'Service started', exceptionType: null, exceptionMessage: null },
  { id: 1001, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'TickCounterService', timestamp: ago(60 * 30 + 1), level: LogLevel.Information, source: BackgroundServiceLogSource.Lifecycle, message: 'Service started', exceptionType: null, exceptionMessage: null },
];

// JobStatsLoggerService logs
const statsLogs: BackgroundServiceLogDto[] = [
  { id: 2040, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'JobStatsLoggerService', timestamp: ago(5), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Stats snapshot — succeeded: 847, failed: 3, avg_duration_ms: 312', exceptionType: null, exceptionMessage: null },
  { id: 2039, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'JobStatsLoggerService', timestamp: ago(35), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Stats snapshot — succeeded: 821, failed: 2, avg_duration_ms: 298', exceptionType: null, exceptionMessage: null },
  { id: 2038, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'JobStatsLoggerService', timestamp: ago(65), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Stats snapshot — succeeded: 794, failed: 2, avg_duration_ms: 304', exceptionType: null, exceptionMessage: null },
  { id: 2037, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'JobStatsLoggerService', timestamp: ago(60 * 3), level: LogLevel.Information, source: BackgroundServiceLogSource.Lifecycle, message: 'Lease acquired — holder: warp-demo-server, expires in 30s', exceptionType: null, exceptionMessage: null },
  { id: 2036, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'JobStatsLoggerService', timestamp: ago(60 * 3 + 2), level: LogLevel.Information, source: BackgroundServiceLogSource.Lifecycle, message: 'Service started', exceptionType: null, exceptionMessage: null },
  { id: 2035, serverId: BS_SERVER2_ID, serverName: BS_SERVER2_NAME, serviceName: 'JobStatsLoggerService', timestamp: ago(60 * 38 + 5), level: LogLevel.Warning, source: BackgroundServiceLogSource.Lifecycle, message: 'Service restarting after fault (attempt 1)', exceptionType: null, exceptionMessage: null },
  { id: 2034, serverId: BS_SERVER2_ID, serverName: BS_SERVER2_NAME, serviceName: 'JobStatsLoggerService', timestamp: ago(60 * 38), level: LogLevel.Error, source: BackgroundServiceLogSource.Lifecycle, message: 'Unhandled exception — service will restart', exceptionType: 'System.InvalidOperationException', exceptionMessage: 'System.InvalidOperationException: Stats DB context returned null for aggregation window 2026-05-18T03:00:00Z.\n   at Acme.BackgroundServices.JobStatsLoggerService.LogAsync(CancellationToken ct)\n   at Warp.Core.BackgroundServices.WarpBackgroundService.ExecuteAsync(CancellationToken ct)' },
  { id: 2033, serverId: BS_SERVER2_ID, serverName: BS_SERVER2_NAME, serviceName: 'JobStatsLoggerService', timestamp: ago(60 * 40 + 3), level: LogLevel.Information, source: BackgroundServiceLogSource.Lifecycle, message: 'Service started (waiting for lease)', exceptionType: null, exceptionMessage: null },
  { id: 2032, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'JobStatsLoggerService', timestamp: ago(60 * 45 + 2), level: LogLevel.Information, source: BackgroundServiceLogSource.Lifecycle, message: 'Service started', exceptionType: null, exceptionMessage: null },
  { id: 2031, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'JobStatsLoggerService', timestamp: ago(60 * 45 + 1), level: LogLevel.Information, source: BackgroundServiceLogSource.Lifecycle, message: 'Lease acquired — holder: warp-demo-server, expires in 30s', exceptionType: null, exceptionMessage: null },
];

// OutboxDrainerService logs
const outboxLogs: BackgroundServiceLogDto[] = [
  { id: 3020, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'OutboxDrainerService', timestamp: ago(10), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Drained 3 outbox messages', exceptionType: null, exceptionMessage: null },
  { id: 3019, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'OutboxDrainerService', timestamp: ago(20), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'No outbox messages to drain', exceptionType: null, exceptionMessage: null },
  { id: 3018, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'OutboxDrainerService', timestamp: ago(30), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Drained 1 outbox message', exceptionType: null, exceptionMessage: null },
  { id: 3017, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'OutboxDrainerService', timestamp: ago(40), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'No outbox messages to drain', exceptionType: null, exceptionMessage: null },
  { id: 3016, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'OutboxDrainerService', timestamp: ago(50), level: LogLevel.Information, source: BackgroundServiceLogSource.User, message: 'Drained 7 outbox messages', exceptionType: null, exceptionMessage: null },
  { id: 3015, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'OutboxDrainerService', timestamp: ago(65), level: LogLevel.Warning, source: BackgroundServiceLogSource.User, message: 'Drain latency exceeded 200ms (observed 347ms) — consider increasing drain frequency', exceptionType: null, exceptionMessage: null },
  { id: 3002, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'OutboxDrainerService', timestamp: ago(60 * 120 + 2), level: LogLevel.Information, source: BackgroundServiceLogSource.Lifecycle, message: 'Lease acquired — holder: warp-demo-server, expires in 30s', exceptionType: null, exceptionMessage: null },
  { id: 3001, serverId: BS_SERVER1_ID, serverName: BS_SERVER1_NAME, serviceName: 'OutboxDrainerService', timestamp: ago(60 * 120 + 1), level: LogLevel.Information, source: BackgroundServiceLogSource.Lifecycle, message: 'Service started', exceptionType: null, exceptionMessage: null },
];

const ALL_BS_LOGS: Record<string, BackgroundServiceLogDto[]> = {
  TickCounterService: tickLogs,
  JobStatsLoggerService: statsLogs,
  OutboxDrainerService: outboxLogs,
};

export function getBackgroundServiceLogs(
  name: string,
  source?: number,
  level?: number,
  fromId?: number,
): BackgroundServiceLogDto[] {
  const all = ALL_BS_LOGS[name] ?? [];
  let filtered = all;
  if (source !== undefined && source !== 0) {
    filtered = filtered.filter((l) => l.source === source);
  }
  if (level !== undefined && level !== -1) {
    filtered = filtered.filter((l) => l.level >= level);
  }
  if (fromId !== undefined && fromId > 0) {
    filtered = filtered.filter((l) => l.id > fromId);
  }

  return filtered;
}

export const demoSagaActivity = [
  {
    jobId: 'a0000000-0000-0000-0000-000000000001',
    messageType: 'OrderPlaced',
    jobState: 'Completed',
    createTime: sagaMin(8),
    logs: [
      { id: 'l1', eventType: 'Created', timestamp: sagaMin(8), level: 'Information', message: 'Job created', exception: null, durationMs: null, workerId: null },
      { id: 'l2', eventType: 'Completed', timestamp: sagaMin(8), level: 'Information', message: 'Job completed', exception: null, durationMs: 142, workerId: null },
    ],
  },
  {
    jobId: 'a0000000-0000-0000-0000-000000000002',
    messageType: 'PaymentCaptured',
    jobState: 'Completed',
    createTime: sagaMin(2),
    logs: [
      { id: 'l3', eventType: 'Created', timestamp: sagaMin(2), level: 'Information', message: 'Job created', exception: null, durationMs: null, workerId: null },
      { id: 'l4', eventType: 'Completed', timestamp: sagaMin(2), level: 'Information', message: 'Job completed', exception: null, durationMs: 67, workerId: null },
    ],
  },
];

// === Client (browser) observability (§8.27) ===
export function getClientSummaryDemo() {
  const now = Date.now();
  const hours = Array.from({ length: 12 }, (_, i) => {
    const d = new Date(now - (11 - i) * 3600_000);
    const hour = d.toISOString().slice(0, 13).replace('T', '-');

    return { hour, errors: Math.round(3 + Math.random() * 12), logs: Math.round(20 + Math.random() * 40), events: Math.round(10 + Math.random() * 30), vitals: Math.round(40 + Math.random() * 60) };
  });

  return {
    application: null,
    errorCount: 1284,
    logCount: 8213,
    eventCount: 4021,
    vitalCount: 15903,
    requestCount: 48210,
    errorRate: 0.043,
    topErrors: [
      { name: 'TypeError', count: 612 },
      { name: 'ChunkLoadError', count: 288 },
      { name: 'NetworkError', count: 201 },
      { name: 'UnhandledRejection', count: 122 },
      { name: '{other}', count: 61 },
    ],
    topEvents: [
      { name: 'checkout_started', count: 1893 },
      { name: 'add_to_cart', count: 1204 },
      { name: 'search', count: 924 },
    ],
    vitals: [
      { name: 'LCP', sampleCount: 4210, avgValue: 2100, p75Value: 2450 },
      { name: 'INP', sampleCount: 4210, avgValue: 160, p75Value: 190 },
      { name: 'CLS', sampleCount: 4210, avgValue: 0.06, p75Value: 0.09 },
      { name: 'FCP', sampleCount: 4210, avgValue: 1400, p75Value: 1750 },
      { name: 'TTFB', sampleCount: 4210, avgValue: 520, p75Value: 780 },
    ],
    history: hours,
  };
}

export function getClientEventsDemo() {
  const now = Date.now();
  const iso = (offset: number) => new Date(now - offset).toISOString();
  const items = [
    { id: 'ce-1', application: 'warp-demo-spa', type: 1, name: 'TypeError', level: null, message: "Cannot read properties of undefined (reading 'total')", value: null, url: '/checkout', traceId: '0af7651916cd43dd8448eb211c80319c', sessionId: 'sess-8f3a2b1c', timestamp: iso(4000) },
    { id: 'ce-2', application: 'warp-demo-spa', type: 5, name: 'POST', level: null, message: null, value: 240, url: '/api/checkout', traceId: '0af7651916cd43dd8448eb211c80319c', sessionId: 'sess-8f3a2b1c', timestamp: iso(9000) },
    { id: 'ce-3', application: 'warp-demo-spa', type: 2, name: 'LCP', level: null, message: null, value: 2380, url: '/', traceId: null, sessionId: 'sess-8f3a2b1c', timestamp: iso(15000) },
    { id: 'ce-4', application: 'warp-demo-spa', type: 4, name: 'add_to_cart', level: null, message: null, value: null, url: '/product/42', traceId: null, sessionId: 'sess-1a2b3c4d', timestamp: iso(22000) },
    { id: 'ce-5', application: 'warp-demo-spa', type: 3, name: 'warn', level: 'warn', message: 'Retrying image load (attempt 2)', value: null, url: '/product/42', traceId: null, sessionId: 'sess-1a2b3c4d', timestamp: iso(30000) },
  ];

  return { items, total: items.length };
}

export function getClientSessionDemo(sessionId: string) {
  const now = Date.now();
  const iso = (offset: number) => new Date(now - offset).toISOString();
  const trace = '0af7651916cd43dd8448eb211c80319c';

  return {
    sessionId,
    application: 'warp-demo-spa',
    isTruncated: false,
    entries: [
      { kind: 'client', timestamp: iso(32000), traceId: null, eventId: 'e1', type: 4, name: 'page_view', level: null, message: null, value: null, url: '/checkout', method: null, route: null, statusCode: null, durationMs: null, outcome: null },
      { kind: 'client', timestamp: iso(30000), traceId: trace, eventId: 'e2', type: 5, name: 'POST', level: null, message: null, value: 240, url: '/api/checkout', method: null, route: null, statusCode: null, durationMs: null, outcome: null },
      { kind: 'endpoint', timestamp: iso(29800), traceId: trace, eventId: null, type: null, name: null, level: null, message: null, value: null, url: null, method: 'POST', route: '/api/checkout', statusCode: 500, durationMs: 212, outcome: 'Failed' },
      { kind: 'client', timestamp: iso(29500), traceId: trace, eventId: 'e3', type: 1, name: 'TypeError', level: null, message: "Cannot read properties of undefined (reading 'total')", value: null, url: '/checkout', method: null, route: null, statusCode: null, durationMs: null, outcome: null },
    ],
  };
}

export function getClientEventDetailDemo(id: string) {
  const now = Date.now();
  const iso = (offset: number) => new Date(now - offset).toISOString();

  return {
    id,
    application: 'warp-demo-spa',
    type: 1,
    name: 'TypeError',
    level: null,
    message: "Cannot read properties of undefined (reading 'total')",
    stack: "TypeError: Cannot read properties of undefined (reading 'total')\n    at Checkout.tsx:42:18\n    at onClick (Button.tsx:11:5)",
    value: null,
    url: '/checkout',
    traceId: '0af7651916cd43dd8448eb211c80319c',
    sessionId: 'sess-8f3a2b1c',
    release: '1.4.2',
    userAgent: 'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36',
    remoteIp: null,
    properties: '{"cartId":"c-9931","items":3}',
    breadcrumbs: '[{"type":"navigation","data":"/cart"},{"type":"click","data":"BUTTON#pay"}]',
    timestamp: iso(4000),
    receivedAt: iso(3800),
  };
}

// ============================================================
// Issues — error grouping (§8.29)
// ============================================================

// ErrorSource { Job=1, Endpoint=2, Adapter=3, Client=4, Bridge=5 }; ErrorGroupKind { Exception=1, StatusCode=2 };
// ErrorGroupStatus { Unresolved=1, Resolved=2, Ignored=3 } — numeric on the wire (§8.11).
const demoIssues = [
  {
    fingerprint: 'job-nullref-processorder',
    source: 1, kind: 1,
    exceptionType: 'System.NullReferenceException',
    title: 'Object reference not set to an instance of an object',
    culprit: 'Acme.Orders.ProcessOrderRequest',
    statusCode: null, application: 'orders-api',
    firstSeenAt: ago(60 * 60 * 26), lastSeenAt: ago(90), count: 4212,
    status: 1, isNew: false, isRegressed: false,
  },
  {
    fingerprint: 'client-typeerror-checkout',
    source: 4, kind: 1,
    exceptionType: 'TypeError',
    title: "Cannot read properties of undefined (reading 'total')",
    culprit: 'Checkout.tsx:42',
    statusCode: null, application: 'warp-demo-spa',
    firstSeenAt: ago(60 * 40), lastSeenAt: ago(120), count: 63,
    status: 1, isNew: true, isRegressed: false,
  },
  {
    fingerprint: 'adapter-payments-502',
    source: 3, kind: 1,
    exceptionType: 'HttpRequestException',
    title: 'Response status code 502 (Bad Gateway) from payments.Charge',
    culprit: 'payments.Charge',
    statusCode: 502, application: 'orders-api',
    firstSeenAt: ago(60 * 60 * 6), lastSeenAt: ago(45), count: 318,
    status: 1, isNew: false, isRegressed: true,
  },
  {
    fingerprint: 'job-timeout-report',
    source: 1, kind: 1,
    exceptionType: 'System.TimeoutException',
    title: 'The operation has timed out',
    culprit: 'Acme.Reports.GenerateReportRequest',
    statusCode: null, application: 'reports-worker',
    firstSeenAt: ago(60 * 60 * 48), lastSeenAt: ago(60 * 60 * 5), count: 91,
    status: 2, isNew: false, isRegressed: false,
  },
  {
    fingerprint: 'endpoint-422-orders',
    source: 2, kind: 2,
    exceptionType: 'HTTP 422',
    title: 'POST /orders returned 422 Unprocessable Entity',
    culprit: 'POST /orders',
    statusCode: 422, application: 'orders-api',
    firstSeenAt: ago(60 * 60 * 12), lastSeenAt: ago(300), count: 1507,
    status: 1, isNew: false, isRegressed: false,
  },
  {
    fingerprint: 'job-postgres-deadlock',
    source: 1, kind: 1,
    exceptionType: 'Npgsql.PostgresException',
    title: '40P01: deadlock detected',
    culprit: 'Acme.Inventory.SyncInventoryRequest',
    statusCode: null, application: 'inventory-worker',
    firstSeenAt: ago(60 * 60 * 18), lastSeenAt: ago(600), count: 204,
    status: 1, isNew: false, isRegressed: false,
  },
];

// Only reached from the demo frontend's own page, so the Issues list stays a short sample of every source.
const demoChunkIssue = {
  fingerprint: 'client-chunkload',
  source: 4, kind: 1,
  exceptionType: 'ChunkLoadError',
  title: 'Loading chunk <num> failed',
  culprit: '/product/42',
  statusCode: null, application: 'warp-demo-spa',
  firstSeenAt: ago(60 * 60 * 24 * 12), lastSeenAt: ago(60 * 35), count: 288,
  status: 1, isNew: false, isRegressed: false,
};

// The demo frontend's overview. Its checkout issue is the one in the list above, so both pages tell the same story.
export function getClientOverviewDemo(application: string): ClientApplicationOverview {
  const hour = new Date(NOW);
  hour.setMinutes(0, 0, 0);
  const trace = '0af7651916cd43dd8448eb211c80319c';
  const session = 'sess-8f3a2b1c';
  const checkout = demoIssues.find((x) => x.fingerprint === 'client-typeerror-checkout')!;
  const checkoutTrend = [...Array.from({ length: 23 }, () => 0), 24, 39];
  const chunkTrend = Array.from({ length: 25 }, (_, i) => Math.round(seeded(i + 4) * 4));
  const sum = (values: number[]) => values.reduce((total, x) => total + x, 0);
  // 24 hours touch 25 clock hours, as in the API.
  const hours = checkoutTrend.map((x, i) => ({
    hour: new Date(hour.getTime() - (24 - i) * 3600_000).toISOString(),
    errors: x + chunkTrend[i],
    events: 900 + Math.round(seeded(i + 40) * 500) + x + chunkTrend[i],
  }));
  const errorCount = sum(hours.map((x) => x.errors));
  const eventCount = sum(hours.map((x) => x.events));

  return {
    application,
    current: { errorCount, eventCount, errorRate: errorCount / eventCount, sessionCount: 1840, sessionsWithErrors: 58 },
    previous: { errorCount: 52, eventCount: 27_310, errorRate: 52 / 27_310, sessionCount: 1795, sessionsWithErrors: 31 },
    hours,
    issues: [
      {
        fingerprint: checkout.fingerprint, exceptionType: checkout.exceptionType, title: checkout.title, culprit: checkout.culprit,
        firstSeenAt: checkout.firstSeenAt, lastSeenAt: checkout.lastSeenAt, count: checkout.count, recentCount: sum(checkoutTrend), trend: checkoutTrend,
        isNew: true, isRegressed: false, sessionsAffected: 37, firstRelease: '1.4.2', isNewInCurrentRelease: true, lastEventId: 'ce-1', lastSessionId: session,
      },
      {
        fingerprint: demoChunkIssue.fingerprint, exceptionType: demoChunkIssue.exceptionType, title: demoChunkIssue.title, culprit: demoChunkIssue.culprit,
        firstSeenAt: demoChunkIssue.firstSeenAt, lastSeenAt: demoChunkIssue.lastSeenAt, count: demoChunkIssue.count, recentCount: sum(chunkTrend), trend: chunkTrend,
        isNew: false, isRegressed: false, sessionsAffected: 21, firstRelease: null, isNewInCurrentRelease: false, lastEventId: 'ce-6', lastSessionId: 'sess-1a2b3c4d',
      },
    ],
    issueCount: 2,
    releases: [
      { release: '1.4.2', isCurrent: true, lastSeenAt: ago(4), errorCount: 71, sessionsWithErrors: 41, newIssueCount: 1 },
      { release: '1.4.1', isCurrent: false, lastSeenAt: ago(60 * 35), errorCount: 96, sessionsWithErrors: 48, newIssueCount: 0 },
    ],
    vitals: getClientSummaryDemo().vitals.map((x) => (x.name === 'INP' ? { ...x, avgValue: 240, p75Value: 310 } : x)),
    requests: [
      { method: 'POST', path: '/api/checkout', count: 428, failedCount: 39, p75Ms: 610, lastFailedTraceId: trace },
      { method: 'GET', path: '/api/products/<num>', count: 6210, failedCount: 0, p75Ms: 184, lastFailedTraceId: null },
      { method: 'GET', path: '/api/cart', count: 3904, failedCount: 0, p75Ms: 96, lastFailedTraceId: null },
    ],
    serverFailures: [
      { source: 2, name: 'POST /api/checkout', application: 'orders-api', timestamp: ago(120), traceId: trace, jobId: null, isRetrying: false, issueFingerprint: null, sessionId: session },
    ],
    errorSessions: [
      { sessionId: session, errorCount: 2, lastErrorAt: ago(120), lastError: 'TypeError', release: '1.4.2' },
      { sessionId: 'sess-1a2b3c4d', errorCount: 1, lastErrorAt: ago(60 * 35), lastError: 'ChunkLoadError', release: '1.4.1' },
    ],
    errorsAreCapped: false,
    errorCountsAreCapped: false,
    latestEventsAreCapped: false,
  };
}

export function getClientIssueEventsDemo(): ClientIssueEvent[] {
  const message = "Cannot read properties of undefined (reading 'total')";

  return [
    { id: 'ce-1', timestamp: ago(120), message, url: '/checkout', release: '1.4.2', sessionId: 'sess-8f3a2b1c', relatedTraceId: '4bf92f3577b34da6a3ce929d0e0e4736' },
    { id: 'ce-7', timestamp: ago(60 * 9), message, url: '/checkout', release: '1.4.2', sessionId: 'sess-77d0e2aa', relatedTraceId: null },
  ];
}

export interface IssuesDemoParams {
  status?: number;
  kind?: number;
  pageSize?: number;
}

// Mirrors the real list endpoint for status and kind: each applies only when it is sent, the order is
// last seen first, `total` counts the filtered set and `pageSize` only bounds the rows. The nav badge
// and the dashboard's Open issues card read that total, so a demo that ignored the status would count
// the resolved group as open. The source and application filters stay unapplied, as they always were
// here: the demo's applications are not the ones a shared link names.
export function getIssuesDemo(params: IssuesDemoParams = {}) {
  const matching = demoIssues
    .filter((x) => params.status == null || x.status === Number(params.status))
    .filter((x) => params.kind == null || x.kind === Number(params.kind))
    .sort((a, b) => new Date(b.lastSeenAt).getTime() - new Date(a.lastSeenAt).getTime());

  return {
    items: params.pageSize == null ? matching : matching.slice(0, Number(params.pageSize)),
    total: matching.length,
  };
}

const demoIssueSamples: Record<string, string> = {
  'job-nullref-processorder': [
    'System.NullReferenceException: Object reference not set to an instance of an object.',
    '   at Acme.Orders.ProcessOrderHandler.HandleAsync(ProcessOrderRequest request, CancellationToken ct) in ProcessOrderHandler.cs:line 88',
    '   at Warp.Worker.WarpWorkerService.ExecuteJobAsync(Job job, CancellationToken ct)',
  ].join('\n'),
  'client-typeerror-checkout': [
    "TypeError: Cannot read properties of undefined (reading 'total')",
    '    at Checkout.tsx:42:18',
    '    at onClick (Button.tsx:11:5)',
  ].join('\n'),
  'adapter-payments-502': [
    'System.Net.Http.HttpRequestException: Response status code does not indicate success: 502 (Bad Gateway).',
    '   at Acme.Payments.PaymentsClient.ChargeAsync(ChargeRequest request, CancellationToken ct)',
  ].join('\n'),
  'job-postgres-deadlock': [
    'Npgsql.PostgresException (0x80004005): 40P01: deadlock detected',
    '   at Npgsql.Internal.NpgsqlConnector.<ReadMessage>',
    '   at Acme.Inventory.SyncInventoryHandler.HandleAsync(SyncInventoryRequest request, CancellationToken ct)',
  ].join('\n'),
};

// The job behind a job issue's recent sample: the issue's position among the demo issues and the sample's index in one
// fixed-shape id, so the job detail can be built back from the issue it belongs to.
function issueJobId(fingerprint: string, sample: number): string {
  const issue = demoIssues.findIndex((x) => x.fingerprint === fingerprint);

  return `d3e0c0de-0000-4000-8000-${String(issue).padStart(8, '0')}${String(sample).padStart(4, '0')}`;
}

/** A failed job of the issue's own type, failing with the issue's exception and message; null for any other id. */
export function getIssueJobDetailDemo(id: string): UnifiedJobDetailModel | null {
  const match = /^d3e0c0de-0000-4000-8000-(\d{8})(\d{4})$/.exec(id);
  if (!match) return null;
  const issue = demoIssues[Number(match[1])];
  if (!issue || issue.source !== 1) return null;

  const sample = Number(match[2]);
  const failure = `${issue.exceptionType}: ${issue.title}`;
  const stack = demoIssueSamples[issue.fingerprint] ?? `${failure}\n   at ${issue.culprit}Handler.HandleAsync(CancellationToken ct)`;
  const at = 90 + sample * 150;

  return {
    ...jobDetailFailed,
    id,
    type: issue.culprit,
    handlerType: `${issue.culprit}Handler`,
    message: '{}',
    createTime: ago(at + 3),
    scheduleTime: ago(at + 3),
    retriedTimes: 0,
    maxRetries: 0,
    metadata: {},
    logs: [
      makeLog(`${id}-1`, 'Created', at + 3, null, null),
      makeLog(`${id}-2`, 'Processing', at + 2, null, null, null, 'Information', IDS.worker1),
      makeLog(`${id}-3`, 'Failed', at, failure, 420, stack, 'Error', IDS.worker1),
    ],
  };
}

export function getIssueDetailDemo(fingerprint: string) {
  const summary = [...demoIssues, demoChunkIssue].find((x) => x.fingerprint === fingerprint) ?? demoIssues[0];
  const isJob = summary.source === 1;
  const now = new Date(NOW);
  now.setMinutes(0, 0, 0);
  const trend = Array.from({ length: 24 }, (_, i) => {
    const hourDate = new Date(now.getTime() - (23 - i) * 3600000);
    const h = hourDate.getHours();
    const base = h >= 9 && h <= 17 ? 8 + seeded(i + 3) * 30 : 1 + seeded(i + 9) * 6;

    return { hour: hourDate.toISOString(), count: Math.round(base) };
  });

  return {
    ...summary,
    lastSample: demoIssueSamples[summary.fingerprint] ?? `${summary.exceptionType}: ${summary.title}`,
    sampleTraceId: '4bf92f3577b34da6a3ce929d0e0e4736',
    trend,
    firstSeenVersion: '1.4.2',
    lastSeenVersion: '1.5.0',
    releases: [
      { application: summary.application, release: '1.5.0', firstSeenAt: ago(430) },
      { application: summary.application, release: '1.4.2', firstSeenAt: summary.firstSeenAt },
    ],
    environment: 'production',
    // A job issue's samples name the job that hit them (a failed job of the issue's own type, built by
    // getIssueJobDetailDemo); the oldest was stored before 10.1 and has none.
    recentSamples: [
      { traceId: '4bf92f3577b34da6a3ce929d0e0e4736', timestamp: ago(90), message: 'Payment gateway did not respond for order 1017 within 30s', version: '1.5.0', jobId: isJob ? issueJobId(summary.fingerprint, 0) : null },
      { traceId: null, timestamp: ago(240), message: 'Payment gateway did not respond for order 1014 within 30s', version: '1.5.0', jobId: isJob ? issueJobId(summary.fingerprint, 1) : null },
      { traceId: 'a1b2c3d4e5f60718293a4b5c6d7e8f90', timestamp: ago(430), message: 'Payment gateway did not respond for order 1009 within 30s', version: '1.5.0', jobId: isJob ? issueJobId(summary.fingerprint, 2) : null },
      { traceId: null, timestamp: ago(620), message: 'Payment gateway did not respond for order 1003 within 30s', version: '1.4.2', jobId: isJob ? issueJobId(summary.fingerprint, 3) : null },
      { traceId: null, timestamp: ago(910), message: 'Payment gateway did not respond for order 998 within 30s', version: '1.4.2', jobId: null },
    ],
  };
}

export function getTraceOverviewDemo() {
  const base = Date.parse('2026-05-25T12:59:30.000Z');
  const iso = (offsetMs: number) => new Date(base + offsetMs).toISOString();

  return {
    traceId: '4bf92f3577b34da6a3ce929d0e0e4736',
    clientCount: 1,
    endpointCount: 1,
    jobCount: 5,
    adapterCount: 1,
    brokerCount: 1,
    errorCount: 0,
    isTruncated: false,
    spans: [
      { source: 'client', id: 'a1b2c3d4-0000-0000-0000-000000000001', name: 'POST /api/checkout', startTime: iso(0), durationMs: 240, status: 'Request', isError: false, parentId: null },
      { source: 'endpoint', id: 'a1b2c3d4-0000-0000-0000-000000000002', name: 'POST /api/checkout', startTime: iso(5), durationMs: 212, status: 'Success', isError: false, parentId: null },
      { source: 'job', id: 'a1b2c3d4-0000-0000-0000-000000000010', name: 'Acme.Orders.ProcessOrderRequest', startTime: iso(60), durationMs: 130, status: 'Completed', isError: false, parentId: null },
      { source: 'adapter', id: 'a1b2c3d4-0000-0000-0000-000000000020', name: 'payments.Charge', startTime: iso(80), durationMs: 90, status: 'Success', isError: false, parentId: null },
      { source: 'job', id: 'a1b2c3d4-0000-0000-0000-000000000011', name: 'Acme.Orders.SendConfirmationRequest', startTime: iso(200), durationMs: 40, status: 'Completed', isError: false, parentId: 'a1b2c3d4-0000-0000-0000-000000000010' },
      // A bridge send (#441): the job sent OrderPlaced to an external queue, waited there, and was received here.
      { source: 'job', id: 'a1b2c3d4-0000-0000-0000-000000000012', name: 'Acme.Orders.OrderPlaced', startTime: iso(210), durationMs: 25, status: 'Completed', isError: false, parentId: 'a1b2c3d4-0000-0000-0000-000000000010' },
      { source: 'broker', id: 'a1b2c3d4-0000-0000-0000-000000000030', name: 'https://sqs.eu-west-1.amazonaws.com/000000000000/order-events', brokerKind: 'sqs', startTime: iso(235), durationMs: 180, status: 'Received', isError: false, parentId: 'a1b2c3d4-0000-0000-0000-000000000012' },
      { source: 'job', id: 'a1b2c3d4-0000-0000-0000-000000000013', name: 'Acme.Billing.OrderPlaced', startTime: iso(425), durationMs: 35, status: 'Completed', isError: false, parentId: 'a1b2c3d4-0000-0000-0000-000000000030' },
    ],
  };
}

// Bridge queues (#441): a queue received from (healthy), a FIFO queue received from (failing, unmappable messages),
// and a queue only sent to.
const demoStats = (s: Partial<Record<string, number | null>>) => ({
  received: 0, duplicates: 0, unmapped: 0, receiveFailures: 0, sent: 0, sendFailures: 0,
  waitP50Ms: null, waitP95Ms: null, sendP50Ms: null, sendP95Ms: null, ...s,
});

export function getBridgeQueuesDemo() {
  return [
    {
      id: 'a1b2c3d4e5f60718', kind: 'sqs', address: 'https://sqs.eu-west-1.amazonaws.com/000000000000/order-events', sentTo: false,
      listeners: [{ name: 'sqs:order-events', kind: 'sqs', address: 'https://sqs.eu-west-1.amazonaws.com/000000000000/order-events', queue: 'order-events', state: 'running', instances: 2, lastSeenAt: ago(600), lastReceiveAt: ago(12), lastErrorAt: null }],
      stats: demoStats({ received: 18342, duplicates: 12, waitP50Ms: 250, waitP95Ms: 2500 }),
      depth: { messages: 1284, inFlight: 20, oldestMessageAgeMs: null, measuredAt: ago(30) },
    },
    {
      id: 'b2c3d4e5f6071829', kind: 'sqs', address: 'https://sqs.eu-west-1.amazonaws.com/000000000000/partner-payments.fifo', sentTo: false,
      listeners: [{ name: 'sqs:partner-payments', kind: 'sqs', address: 'https://sqs.eu-west-1.amazonaws.com/000000000000/partner-payments.fifo', queue: 'partner-payments', state: 'failing', instances: 2, lastSeenAt: ago(900), lastReceiveAt: ago(840), lastErrorAt: ago(60) }],
      stats: demoStats({ received: 2210, duplicates: 3, unmapped: 7, receiveFailures: 4, waitP50Ms: 1000, waitP95Ms: 60000 }),
    },
    {
      id: 'c3d4e5f607182930', kind: 'sqs', address: 'https://sqs.eu-west-1.amazonaws.com/000000000000/purchases', sentTo: true, listeners: [],
      stats: demoStats({ sent: 9120, sendFailures: 2, sendP50Ms: 25, sendP95Ms: 100 }),
    },
  ];
}

export function getBridgeQueueDetailDemo(id: string) {
  const queue = getBridgeQueuesDemo().find((x) => x.id === id);
  if (!queue) return null;
  const now = Date.now();
  const points = Array.from({ length: 72 }, (_, i) => {
    const start = new Date(now - (72 - i) * 5 * 60_000);
    const wave = 1 + Math.sin(i / 6) * 0.4;
    return {
      start: start.toISOString(), minutes: 5,
      received: queue.listeners.length > 0 ? Math.round(320 * wave) : 0,
      duplicates: queue.listeners.length > 0 && i % 9 === 0 ? 1 : 0,
      unmapped: queue.stats.unmapped > 0 && i % 11 === 0 ? 1 : 0,
      receiveFailures: queue.stats.receiveFailures > 0 && i === 70 ? 2 : 0,
      sent: queue.sentTo ? Math.round(150 * wave) : 0,
      sendFailures: queue.sentTo && i % 30 === 0 ? 1 : 0,
    };
  });
  return {
    queue, from: new Date(now - 6 * 3_600_000).toISOString(), to: new Date(now).toISOString(), points,
    warpQueues: queue.listeners.map((x) => ({ queue: x.queue ?? 'default', claimed: queue.stats.received, waitP50Ms: 50, waitP95Ms: 500 })),
  };
}

// A queue's received messages, 60 of them for a queue with a listener, none for a send-only queue; `before` is the
// index to continue from (the demo's cursor).
export function getBridgeReceivedMessagesDemo(id: string, before: string | null, limit: number) {
  const queue = getBridgeQueuesDemo().find((x) => x.id === id);
  if (!queue || queue.listeners.length === 0) return { items: [], next: null };
  const start = before ? Number(before) : 0;
  const total = 60;
  const items = Array.from({ length: Math.max(0, Math.min(limit, total - start)) }, (_, i) => {
    const n = start + i;
    return {
      receivedAt: ago(15 + n * 40),
      typeName: n % 4 === 3 ? 'OrderCancelled' : 'OrderPlaced',
      jobId: `0193a7c2-0000-7000-8000-${String(1000 + n).padStart(12, '0')}`,
      jobState: n === 0 ? State.Processing : n === 5 ? State.Failed : n > 50 ? null : State.Completed,
      jobType: n > 50 ? null : n % 4 === 3 ? 'Shop.Fulfilment.CancelOrder, Shop' : 'Shop.Fulfilment.FulfilOrder, Shop',
      waitMs: n === 2 ? 64_000 : 120 + (n % 7) * 40,
      messageId: `7c9e6679-7425-40de-944b-${String(n).padStart(12, '0')}`,
    };
  });
  const next = start + items.length < total ? String(start + items.length) : null;
  return { items, next };
}

// A queue's sent messages, 40 of them for a queue the application sends to, none otherwise; `before` is the index.
export function getBridgeSentMessagesDemo(id: string, before: string | null, limit: number) {
  const queue = getBridgeQueuesDemo().find((x) => x.id === id);
  if (!queue || !queue.sentTo) return { items: [], next: null };
  const start = before ? Number(before) : 0;
  const total = 40;
  const items = Array.from({ length: Math.max(0, Math.min(limit, total - start)) }, (_, i) => {
    const n = start + i;
    return {
      sentAt: ago(20 + n * 55),
      typeName: 'CardPurchased',
      jobId: `0193a7c2-1111-7000-8000-${String(2000 + n).padStart(12, '0')}`,
      jobState: n > 35 ? null : State.Completed,
      jobType: n > 35 ? null : 'Shop.Billing.CardPurchased, Shop',
      sendMs: 18 + (n % 5) * 6,
      messageId: `5f0c1a2b-9d3e-4c4f-8a6b-${String(n).padStart(12, '0')}`,
    };
  });
  const next = start + items.length < total ? String(start + items.length) : null;
  return { items, next };
}

// Custom application metrics fixtures (Metrics page); served by routeMetrics in adapter.ts.
export { demoMetrics, demoMetricSeries } from './data/metrics';
