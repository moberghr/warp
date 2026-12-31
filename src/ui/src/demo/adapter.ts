import type { InternalAxiosRequestConfig, AxiosResponse } from 'axios';
import * as data from './data';
import { demoClientSetup } from './data/clientFrontends';
import { decodeUrlSafeId } from '@/lib/urlSafeId';
import { matchesJobType } from '@/pages/jobs/jobTypeMatch';
import { demoAdapters, demoAdapterDetails, demoAdapterCalls } from './data/adapters';
import { demoEndpoints, demoEndpointDetails, demoEndpointCalls } from './data/endpoints';
import { aggregateHistory } from './data/history';
import { demoEndpointHealth, demoWebhooks, demoWebhookDetails, demoWebhookSummary } from './data/webhooks';
import {
  demoApplications,
  demoApplicationDetails,
  demoApplicationJobStats,
  demoInstanceDetails,
  demoJobMetrics,
  decodeAppId,
  filterDemoDeploys,
  demoDeployVerdict,
} from './data/applications';
import { demoSlos, demoSloDetail } from './data/slo';
import { DEMO_DEFAULT_BOARD, demoBoards, demoBoardTiles, demoMetricBoard } from './data/metricBoard';
import { demoAnnotationList } from './data/annotations';
import { demoTopology } from './data/topology';
import { WebhookDeliveryStatus, type WebhookGroupModel } from '@/types/webhooks';
import type { AuthStatus, ConcurrencyLimitInfo, JobModel, RateLimitInfo, SagaDetail, SagaStats, WarpAddonsInfo } from '@/types';
import type { BackgroundServiceLeaseDto } from '@/types/backgroundServices';

/** Set on the response to a GET no demo route answers. */
export const DEMO_UNHANDLED_HEADER = 'x-warp-demo-unhandled';

const UNHANDLED = Symbol('unhandled demo route');

// Mutable copy so demo upsert/delete feel real across the session.
const concurrencyLimits: ConcurrencyLimitInfo[] = [...data.demoConcurrencyLimits];
const rateLimits: RateLimitInfo[] = [...data.demoRateLimits];

export function createDemoAdapter(isLoginMode: boolean) {
  let loginActive = isLoginMode;

  return (config: InternalAxiosRequestConfig): Promise<AxiosResponse> => {
    const rawUrl = config.url ?? '';
    // Axios resolves baseURL before calling the adapter, so strip the prefix
    const base = (config.baseURL ?? '').replace(/\/$/, '');
    const url = rawUrl.startsWith(base) ? rawUrl.slice(base.length) : rawUrl;
    const params: Record<string, unknown> = config.params ?? {};
    const method = (config.method ?? 'get').toLowerCase();

    // Login mode: reject with 401 until POST /auth/login succeeds
    if (loginActive) {
      if (method === 'post' && url.includes('/auth/login')) {
        loginActive = false;

        return resolve({}, config);
      }

      return Promise.reject({
        response: { status: 401, statusText: 'Unauthorized', data: {}, headers: {}, config },
      });
    }

    // Background services
    const bgServicesResult = routeBackgroundServices(method, url, config);
    if (bgServicesResult !== undefined) {
      return bgServicesResult;
    }

    // Concurrency limits: handle CRUD against the local mutable list.
    const concurrencyResult = routeConcurrency(method, url, config);
    if (concurrencyResult !== undefined) {
      return concurrencyResult;
    }

    const rateLimitResult = routeRateLimits(method, url, config);
    if (rateLimitResult !== undefined) {
      return rateLimitResult;
    }

    // Sagas: /addons reports sagas:false in demo mode (see routeGet), so the nav hides them; the page still
    // renders from these routes by direct URL.
    const sagaResult = routeSagas(method, url, config);
    if (sagaResult !== undefined) {
      return sagaResult;
    }

    // Adapters: /addons reports adapters:true in demo mode (see routeGet), so the nav is visible
    // and these routes serve the static fixtures for the screenshots.
    const adapterResult = routeAdapters(method, url, config);
    if (adapterResult !== undefined) {
      return adapterResult;
    }

    // Endpoints: the inbound counterpart of adapters. /addons reports endpoints:true in demo mode,
    // so without these the nav offered a page whose history query fell through to the `{}` fallback
    // and threw inside the chart.
    const endpointResult = routeEndpoints(method, url, config);
    if (endpointResult !== undefined) {
      return endpointResult;
    }

    // Topology (§8.35): one fixed graph, cut by the application filter, with a previous window for compare.
    if (method === 'get' && (url === '/topology' || url.startsWith('/topology?'))) {
      return resolve(demoTopology(params), config);
    }

    // Webhooks: /addons reports webhooks:true in demo mode (see routeGet), so the nav is visible
    // and these routes serve the static fixtures for the screenshots.
    const webhookResult = routeWebhooks(method, url, config);
    if (webhookResult !== undefined) {
      return webhookResult;
    }

    // Applications: the renamed Servers surface (§8.19). /addons reports applications:true in demo
    // mode (see routeGet); these routes serve the static roster/detail/instance/jobstats fixtures.
    const applicationResult = routeApplications(method, url, config);
    if (applicationResult !== undefined) {
      return applicationResult;
    }

    // Setup of browser frontends (§8.27).
    if (url === '/client/setup') {
      return resolve(demoClientSetup, config);
    }

    // Issues: error grouping (§8.29) — always-on Core feature. The detail route (and its status
    // POST) is matched before the list route since both start with /issues.
    const issuesResult = routeIssues(method, url, config);
    if (issuesResult !== undefined) {
      return issuesResult;
    }

    // SLOs: /addons reports slo:true in demo mode (see routeGet), so the nav is visible
    // and these routes serve the static objective fixtures for the screenshots.
    const sloResult = routeSlo(method, url, config);
    if (sloResult !== undefined) {
      return sloResult;
    }

    // Annotations (#333): GET lists the demo notes of one target; POST (upsert) and DELETE succeed without persisting.
    if (url === '/annotations' || url.startsWith('/annotations?') || /^\/annotations\/[^/?]+$/.test(url)) {
      if (method === 'get') {
        return resolve(demoAnnotationList(config.params ?? {}), config);
      }

      return resolve(method === 'post' ? { id: 0 } : {}, config);
    }

    // Metrics: /addons reports metrics:true in demo mode (see routeGet), so the nav is visible and
    // these routes serve the generated instrument registry and series.
    const metricsResult = routeMetrics(method, url, config);
    if (metricsResult !== undefined) {
      return metricsResult;
    }

    // All POST/DELETE routes return success
    if (method === 'post') {
      // The bulk calls and requeueing every failed job of a type answer with what they did (BulkResult).
      if (url.includes('/bulk/') || url.startsWith('/jobs/failed/requeue-by-type')) {
        return resolve({ succeeded: 5, skipped: 0 }, config);
      }

      return resolve({}, config);
    }
    if (method === 'delete') {
      return resolve({}, config);
    }
    if (method === 'put') {
      return resolve({}, config);
    }

    // GET routes — return mock data. An unknown route answers `{}` (a page then shows its empty state) and is
    // marked, so adapter.test.ts can fail on every API function that reaches it.
    const got = routeGet(url, params);

    return got === UNHANDLED ? resolve({}, config, { [DEMO_UNHANDLED_HEADER]: 'true' }) : resolve(got, config);
  };
}

function routeSagas(
  method: string,
  url: string,
  config: InternalAxiosRequestConfig,
): Promise<AxiosResponse> | undefined {
  if (!url.startsWith('/sagas')) {
    return undefined;
  }

  // Reserved sub-routes that the detailMatch regex must NOT swallow.
  const RESERVED = new Set(['types', 'stats']);

  if (method === 'get' && (url === '/sagas' || url.startsWith('/sagas?'))) {
    return resolve(
      {
        items: data.demoSagas,
        totalCount: data.demoSagas.length,
        page: 0,
        pageSize: 20,
      },
      config,
    );
  }
  if (method === 'get' && url === '/sagas/types') {
    return resolve([...new Set(data.demoSagas.map((s) => s.type))].sort(), config);
  }
  if (method === 'get' && url === '/sagas/stats') {
    return resolve(
      { liveSagas: data.demoSagas.length, startedToday: 5, completedToday: 0 } as SagaStats,
      config,
    );
  }
  const activityMatch = url.match(/^\/sagas\/([^/]+)\/activity$/);
  if (method === 'get' && activityMatch && !RESERVED.has(activityMatch[1])) {
    return resolve(
      {
        entries: data.demoSagaActivity,
        totalInvocations: data.demoSagaActivity.length,
        isTruncated: false,
      },
      config,
    );
  }
  const detailMatch = url.match(/^\/sagas\/([^/?]+)$/);
  if (method === 'get' && detailMatch && !RESERVED.has(detailMatch[1])) {
    const id = detailMatch[1];
    const found = data.demoSagas.find((s) => s.id === id);
    if (!found) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }
    const detail: SagaDetail = {
      ...found,
      stateJson: JSON.stringify({ OrderId: found.correlationKey, PaymentCaptured: true, InventoryReserved: false }, null, 2),
      version: '00000000-0000-0000-0000-000000000001',
    };

    return resolve(detail, config);
  }
  if (method === 'delete' && detailMatch && !RESERVED.has(detailMatch[1])) {
    return resolve({}, config);
  }

  return undefined;
}

function routeAdapters(
  method: string,
  url: string,
  config: InternalAxiosRequestConfig,
): Promise<AxiosResponse> | undefined {
  if (!url.startsWith('/adapters')) {
    return undefined;
  }

  // GET /adapters — list
  if (method === 'get' && (url === '/adapters' || url.startsWith('/adapters?'))) {
    return resolve(demoAdapters, config);
  }

  // GET /adapters/history — global overview, aggregated across every demo adapter's per-hour history.
  if (method === 'get' && url.startsWith('/adapters/history')) {
return resolve(aggregateHistory(Object.values(demoAdapterDetails).map((x) => x.history)), config);
  }

  // GET /adapters/{name}/calls/{id} — call detail (checked before the {name} detail route)
  const callMatch = url.match(/^\/adapters\/([^/?]+)\/calls\/([^/?]+)$/);
  if (method === 'get' && callMatch) {
    const id = decodeURIComponent(callMatch[2]);
    const call = demoAdapterCalls[id];
    if (!call) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }

    return resolve(call, config);
  }

  // GET /adapters/{name} — detail
  const detailMatch = url.match(/^\/adapters\/([^/?]+)$/);
  if (method === 'get' && detailMatch) {
    const name = decodeURIComponent(detailMatch[1]);
    const detail = demoAdapterDetails[name];
    if (!detail) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }

    return resolve(detail, config);
  }

  return undefined;
}

function routeEndpoints(
  method: string,
  url: string,
  config: InternalAxiosRequestConfig,
): Promise<AxiosResponse> | undefined {
  if (method !== 'get' || !url.startsWith('/endpoints')) {
    return undefined;
  }

  // GET /endpoints — list
  if (url === '/endpoints' || url.startsWith('/endpoints?')) {
    return resolve(demoEndpoints, config);
  }

  // GET /endpoints/history — overview series, aggregated across every demo endpoint (checked before
  // the {id} detail route, which would otherwise swallow "history" as an id).
  if (url.startsWith('/endpoints/history')) {
return resolve(aggregateHistory(Object.values(demoEndpointDetails).map((x) => x.history)), config);
  }

  // GET /endpoints/{id}/calls/{callId} — call detail (checked before the {id} detail route)
  const callMatch = url.match(/^\/endpoints\/([^/?]+)\/calls\/([^/?]+)$/);
  if (callMatch) {
    const call = demoEndpointCalls[decodeURIComponent(callMatch[2])];
    if (!call) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }

    return resolve(call, config);
  }

  // GET /endpoints/{id} — detail
  const detailMatch = url.match(/^\/endpoints\/([^/?]+)$/);
  if (detailMatch) {
    const detail = demoEndpointDetails[decodeURIComponent(detailMatch[1])];
    if (!detail) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }

    return resolve(detail, config);
  }

  return undefined;
}

function routeWebhooks(
  method: string,
  url: string,
  config: InternalAxiosRequestConfig,
): Promise<AxiosResponse> | undefined {
  if (!url.startsWith('/webhooks')) {
    return undefined;
  }

  const params: Record<string, unknown> = config.params ?? {};

  // GET /webhooks/summary — tile counts (checked before the {id} detail route).
  if (method === 'get' && url === '/webhooks/summary') {
    return resolve(demoWebhookSummary, config);
  }

  // POST /webhooks/groups/cancel|retry?group= — endpoint actions (8.1). The demo is read-only: both succeed
  // without changing the fixtures (cancel reports what would be cancelled).
  if (method === 'post' && url.startsWith('/webhooks/groups/cancel')) {
    const group = String(params.group ?? '');
    const cancelled = demoWebhooks.filter(
      (x) => (x.groupName ?? x.url) === group && (x.status === WebhookDeliveryStatus.Pending || x.status === WebhookDeliveryStatus.Parked),
    ).length;

    return resolve({ cancelled }, config);
  }
  if (method === 'post' && url.startsWith('/webhooks/groups/retry')) {
    return resolve({}, config);
  }

  // GET /webhooks/groups?by=type|endpoint — grouped counts (checked before the list + {id} routes). The endpoint
  // grouping carries the 8.1 health record and the 24-hour success rate / p95 like the server.
  if (method === 'get' && url.startsWith('/webhooks/groups')) {
    const by = String(params.by ?? 'type');
    const keyOf = (x: (typeof demoWebhooks)[number]) => (by === 'endpoint' ? (x.groupName ?? x.url) : x.eventType);
    const map = new Map<string, WebhookGroupModel & { durations: number[]; settled: number }>();
    for (const x of demoWebhooks) {
      const key = keyOf(x);
      const g = map.get(key) ?? {
        key, total: 0, pending: 0, delivered: 0, exhausted: 0, parked: 0, cancelled: 0, lastActivityAt: x.createdAt, durations: [], settled: 0,
      };
      g.total += 1;
      if (x.status === WebhookDeliveryStatus.Pending) g.pending += 1;
      if (x.status === WebhookDeliveryStatus.Delivered) g.delivered += 1;
      if (x.status === WebhookDeliveryStatus.Exhausted) g.exhausted += 1;
      if (x.status === WebhookDeliveryStatus.Parked) g.parked += 1;
      if (x.status === WebhookDeliveryStatus.Cancelled) g.cancelled += 1;
      if (x.status === WebhookDeliveryStatus.Delivered || x.status === WebhookDeliveryStatus.Exhausted || x.status === WebhookDeliveryStatus.Parked) g.settled += 1;
      if (x.status === WebhookDeliveryStatus.Delivered && x.lastAttemptAt) {
        g.durations.push(Date.parse(x.lastAttemptAt) - Date.parse(x.createdAt));
      }
      if (x.createdAt > g.lastActivityAt) g.lastActivityAt = x.createdAt;
      map.set(key, g);
    }
    const groups: WebhookGroupModel[] = [...map.values()]
      .sort((a, b) => (a.lastActivityAt < b.lastActivityAt ? 1 : -1))
      .map(({ durations, settled, ...g }) => {
        if (by !== 'endpoint') {
          return g;
        }
        const sorted = [...durations].sort((a, b) => a - b);
        const health = demoEndpointHealth[g.key];

        return {
          ...g,
          health: health?.health ?? null,
          failingSince: health?.failingSince ?? null,
          nextProbeAt: health?.nextProbeAt ?? null,
          lastSuccessAt: health?.lastSuccessAt ?? null,
          lastFailureAt: health?.lastFailureAt ?? null,
          successRate: settled === 0 ? null : g.delivered / settled,
          p95DeliveryMs: sorted.length === 0 ? null : sorted[Math.max(0, Math.ceil(0.95 * sorted.length) - 1)],
        };
      });

    return resolve(groups, config);
  }

  // GET /webhooks/history?eventType=&group= — hourly delivery stats by status (global or scoped).
  if (method === 'get' && url.startsWith('/webhooks/history')) {
    const eventType = params.eventType ? String(params.eventType) : undefined;
    const group = params.group ? String(params.group) : undefined;
    const scoped = demoWebhooks.filter((x) => {
      if (eventType && x.eventType !== eventType) return false;
      if (group && (x.groupName ?? x.url) !== group) return false;

      return true;
    });
    const map = new Map<string, { hour: string; delivered: number; exhausted: number; pending: number; parked: number; cancelled: number; total: number }>();
    for (const x of scoped) {
      const hour = `${x.createdAt.slice(0, 13)}:00:00.000Z`;
      const g = map.get(hour) ?? { hour, delivered: 0, exhausted: 0, pending: 0, parked: 0, cancelled: 0, total: 0 };
      g.total += 1;
      if (x.status === WebhookDeliveryStatus.Delivered) g.delivered += 1;
      if (x.status === WebhookDeliveryStatus.Exhausted) g.exhausted += 1;
      if (x.status === WebhookDeliveryStatus.Pending) g.pending += 1;
      if (x.status === WebhookDeliveryStatus.Parked) g.parked += 1;
      if (x.status === WebhookDeliveryStatus.Cancelled) g.cancelled += 1;
      map.set(hour, g);
    }
    const points = [...map.values()].sort((a, b) => (a.hour < b.hour ? -1 : 1));

    return resolve(points, config);
  }

  // GET /webhooks — filtered, paged list. Server does the real filtering; mirror
  // status/event/endpoint/reference + paging here so the demo filters feel live.
  if (method === 'get' && (url === '/webhooks' || url.startsWith('/webhooks?'))) {
    const status = params.status !== undefined ? Number(params.status) : undefined;
    const eventType = params.eventType ? String(params.eventType).toLowerCase() : undefined;
    const group = params.group ? String(params.group) : undefined;
    const reference = params.reference ? String(params.reference).toLowerCase() : undefined;
    const page = params.page !== undefined ? Number(params.page) : 0;
    const pageSize = params.pageSize !== undefined ? Number(params.pageSize) : 20;
    const filtered = demoWebhooks.filter((x) => {
      if (status !== undefined && x.status !== (status as WebhookDeliveryStatus)) {
        return false;
      }
      if (eventType && !x.eventType.toLowerCase().includes(eventType)) {
        return false;
      }
      if (group && (x.groupName ?? x.url) !== group) {
        return false;
      }
      if (reference && !(x.reference ?? '').toLowerCase().includes(reference)) {
        return false;
      }

      return true;
    });

    const pageCount = Math.max(1, Math.ceil(filtered.length / pageSize));
    const items = filtered.slice(page * pageSize, page * pageSize + pageSize);

    return resolve({ totalCount: filtered.length, pageCount, items }, config);
  }

  // POST /webhooks/{id}/redeliver — mirrors the real endpoint's status codes (checked before the {id}
  // detail route). A settled delivery redelivers (200); a Pending one already owns a live executor job,
  // so the server rejects it with 409 (Rejected). Unknown id is 404. Deterministic off the fixed fixture
  // status. Unavailable (no worker) can't occur in the single-process demo, so it is not modelled.
  const redeliverMatch = url.match(/^\/webhooks\/([^/?]+)\/redeliver$/);
  if (method === 'post' && redeliverMatch) {
    const id = decodeURIComponent(redeliverMatch[1]);
    const detail = demoWebhookDetails[id];
    if (!detail) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }
    if (detail.status === WebhookDeliveryStatus.Pending) {
      return Promise.reject({
        response: {
          status: 409,
          statusText: 'Conflict',
          data: { message: 'Delivery is already pending — it already has a live executor job.' },
          headers: {},
          config,
        },
      });
    }

    return resolve({}, config);
  }

  // POST /webhooks/{id}/cancel — 200 for a pending/parked delivery, 409 once settled, 404 unknown (8.1). The
  // fixtures stay as they are (the demo is read-only).
  const cancelMatch = url.match(/^\/webhooks\/([^/?]+)\/cancel$/);
  if (method === 'post' && cancelMatch) {
    const detail = demoWebhookDetails[decodeURIComponent(cancelMatch[1])];
    if (!detail) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }
    if (detail.status !== WebhookDeliveryStatus.Pending && detail.status !== WebhookDeliveryStatus.Parked) {
      return Promise.reject({
        response: { status: 409, statusText: 'Conflict', data: { message: 'Delivery is already settled.' }, headers: {}, config },
      });
    }

    return resolve({}, config);
  }

  // GET /webhooks/{id} — detail.
  const detailMatch = url.match(/^\/webhooks\/([^/?]+)$/);
  if (method === 'get' && detailMatch) {
    const id = decodeURIComponent(detailMatch[1]);
    const detail = demoWebhookDetails[id];
    if (!detail) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }

    return resolve(detail, config);
  }

  return undefined;
}

function routeIssues(
  method: string,
  url: string,
  config: InternalAxiosRequestConfig,
): Promise<AxiosResponse> | undefined {
  if (!url.startsWith('/issues')) {
    return undefined;
  }

  // POST /issues/{fp}/status — resolve/ignore/reopen; the real endpoint returns 204.
  const statusMatch = url.match(/^\/issues\/([^/?]+)\/status$/);
  if (method === 'post' && statusMatch) {
    return resolve({}, config);
  }

  // GET /issues/{fingerprint} — detail (matched before the list; both start with /issues).
  const detailMatch = url.match(/^\/issues\/([^/?]+)$/);
  if (method === 'get' && detailMatch) {
    return resolve(data.getIssueDetailDemo(decodeURIComponent(detailMatch[1])), config);
  }

  // GET /issues — list.
  if (method === 'get' && (url === '/issues' || url.startsWith('/issues?'))) {
    return resolve(data.getIssuesDemo((config.params ?? {}) as data.IssuesDemoParams), config);
  }

  return undefined;
}

function routeSlo(
  method: string,
  url: string,
  config: InternalAxiosRequestConfig,
): Promise<AxiosResponse> | undefined {
  if (!url.startsWith('/slo')) {
    return undefined;
  }

  // POST /slo/{id}/ack — acknowledge a breach; the real endpoint returns 204.
  if (method === 'post' && /^\/slo\/[^/?]+\/ack$/.test(url)) {
    return resolve({}, config);
  }

  // GET /slo/{id} — detail (matched before the list; both start with /slo).
  const detailMatch = url.match(/^\/slo\/([^/?]+)$/);
  if (method === 'get' && detailMatch) {
    const found = demoSloDetail(Number(detailMatch[1]));
    if (found) {
      return resolve(found, config);
    }

    return Promise.reject({
      response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config },
    });
  }

  // GET /slo — list.
  if (method === 'get' && (url === '/slo' || url.startsWith('/slo?'))) {
    return resolve(demoSlos(), config);
  }

  // POST /slo (upsert) and DELETE /slo/{id} — mutations succeed without persisting in demo mode.
  if (method === 'post' || method === 'delete') {
    return resolve({}, config);
  }

  return undefined;
}

function routeMetrics(
  method: string,
  url: string,
  config: InternalAxiosRequestConfig,
): Promise<AxiosResponse> | undefined {
  if (!url.startsWith('/metrics')) {
    return undefined;
  }

  // Health board (#326) — literal segments, matched before /metrics/{id}/series as on the server.
  if (url === '/metrics/board' || url.startsWith('/metrics/board?')) {
    if (method !== 'get') {
      return undefined;
    }

    const params: Record<string, string | number | undefined> = config.params ?? {};
    const board = params.board === undefined ? DEMO_DEFAULT_BOARD : Number(params.board);
    const read = demoMetricBoard(params.from as string | undefined, params.to as string | undefined, undefined, board);
    if (read === null) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: { error: 'The metric board no longer exists.' }, headers: {}, config } });
    }

    return resolve(read, config);
  }

  // Named boards (§8.34): GET lists the three demo boards; POST (create / rename) and DELETE succeed without persisting,
  // except that the Default board cannot be deleted, as on the server.
  if (url === '/metrics/boards' || /^\/metrics\/boards\/[^/?]+$/.test(url)) {
    if (method === 'get') {
      return resolve(demoBoards, config);
    }

    if (method === 'delete' && url === `/metrics/boards/${DEMO_DEFAULT_BOARD}`) {
      return Promise.reject({ response: { status: 400, statusText: 'Bad Request', data: { error: 'The Default board cannot be deleted.' }, headers: {}, config } });
    }

    return resolve(method === 'post' ? { id: 0 } : {}, config);
  }

  if (url === '/metrics/board/tiles' || /^\/metrics\/board\/tiles\/[^/?]+$/.test(url)) {
    // GET lists the demo tiles; POST (upsert) and DELETE succeed without persisting in demo mode.
    if (method === 'get') {
      return resolve(demoBoardTiles, config);
    }

    return resolve(method === 'post' ? { id: 0 } : {}, config);
  }

  if (method !== 'get') {
    return undefined;
  }

  // GET /metrics/{id}/series?... — the id is the URL-safe base64 of the instrument name.
  const seriesMatch = url.match(/^\/metrics\/([^/?]+)\/series(?:\?(.*))?$/);
  if (seriesMatch) {
    let name: string;
    try {
      name = decodeUrlSafeId(seriesMatch[1]);
    } catch {
      name = '';
    }

    const found = data.demoMetricSeries(name, seriesMatch[2] ?? '');
    if (found) {
      return resolve(found, config);
    }

    return Promise.reject({
      response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config },
    });
  }

  // GET /metrics — the instrument registry.
  if (url === '/metrics' || url.startsWith('/metrics?')) {
    return resolve(data.demoMetrics, config);
  }

  return undefined;
}

function routeApplications(
  method: string,
  url: string,
  config: InternalAxiosRequestConfig,
): Promise<AxiosResponse> | undefined {
  if (!url.startsWith('/applications')) {
    return undefined;
  }

  // GET /applications — roster
  if (method === 'get' && (url === '/applications' || url.startsWith('/applications?'))) {
    return resolve(demoApplications, config);
  }

  // GET /applications/deploys?application=&from=&to= — deploys across applications (a literal segment, so it is
  // matched before the {id} route, as on the server).
  if (method === 'get' && (url === '/applications/deploys' || url.startsWith('/applications/deploys?'))) {
    const params: Record<string, string | undefined> = config.params ?? {};

    return resolve(filterDemoDeploys(params.application, params.from, params.to), config);
  }

  // GET /applications/verdict?application=&version=&environment=&minCoverage=&board= — post-deploy verdict (a literal
  // segment, like deploys). A board name narrows the tile checks; an unknown one is a 404, as on the server.
  if (method === 'get' && (url === '/applications/verdict' || url.startsWith('/applications/verdict?'))) {
    const params: Record<string, string | undefined> = config.params ?? {};
    const verdict = demoDeployVerdict(params.application, params.version, params.environment, Number(params.minCoverage ?? 0) || 0, undefined, params.board);
    if (!verdict) {
      const data = params.board && !demoBoards.some((x) => x.name.toLowerCase() === params.board!.trim().toLowerCase())
        ? { error: `No metric board is named '${params.board}'.` }
        : { error: 'No recorded deploy of that application matches the version and environment.' };

      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data, headers: {}, config } });
    }

    return resolve(verdict, config);
  }

  // GET /applications/{id}/deploys — one application's deploys.
  const deploysMatch = url.match(/^\/applications\/([^/?]+)\/deploys$/);
  if (method === 'get' && deploysMatch) {
    return resolve(filterDemoDeploys(decodeAppId(decodeURIComponent(deploysMatch[1]))), config);
  }

  // GET /applications/{id}/instances/{instanceId} — single-instance detail (checked before the {id} route).
  const instanceMatch = url.match(/^\/applications\/([^/?]+)\/instances\/([^/?]+)$/);
  if (method === 'get' && instanceMatch) {
    const instanceId = decodeURIComponent(instanceMatch[2]);
    const detail = demoInstanceDetails[instanceId];
    if (!detail) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }

    return resolve(detail, config);
  }

  // GET /applications/{id}/jobstats — per-application execution metrics (checked before the {id} route).
  const jobStatsMatch = url.match(/^\/applications\/([^/?]+)\/jobstats$/);
  if (method === 'get' && jobStatsMatch) {
    const name = decodeAppId(decodeURIComponent(jobStatsMatch[1]));

    return resolve(demoApplicationJobStats[name] ?? { byType: [], byHandler: [] }, config);
  }

  // GET /applications/{id} — application detail (id is the URL-safe base64 of the name).
  const detailMatch = url.match(/^\/applications\/([^/?]+)$/);
  if (method === 'get' && detailMatch) {
    const name = decodeAppId(decodeURIComponent(detailMatch[1]));
    const detail = demoApplicationDetails[name];
    if (!detail) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }

    return resolve(detail, config);
  }

  return undefined;
}

function routeBackgroundServices(
  method: string,
  url: string,
  config: InternalAxiosRequestConfig,
): Promise<AxiosResponse> | undefined {
  if (!url.startsWith('/services')) {
    return undefined;
  }

  const params: Record<string, unknown> = config.params ?? {};

  // GET /services — list
  if (method === 'get' && (url === '/services' || url.startsWith('/services?'))) {
    return resolve(data.demoBackgroundServices, config);
  }

  // GET /services/{name}/lease
  const leaseMatch = url.match(/^\/services\/([^/?]+)\/lease$/);
  if (method === 'get' && leaseMatch) {
    const name = decodeURIComponent(leaseMatch[1]);
    const lease: BackgroundServiceLeaseDto | undefined = data.demoBackgroundServiceLeases[name];
    if (!lease) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }

    return resolve(lease, config);
  }

  // GET /services/{name}/logs
  const logsMatch = url.match(/^\/services\/([^/?]+)\/logs$/);
  if (method === 'get' && logsMatch) {
    const name = decodeURIComponent(logsMatch[1]);
    const source = params.source !== undefined ? Number(params.source) : undefined;
    const level = params.level !== undefined ? Number(params.level) : undefined;
    const fromId = params.fromId !== undefined ? Number(params.fromId) : undefined;
    const logs = data.getBackgroundServiceLogs(name, source, level, fromId);

    return resolve(logs, config);
  }

  // GET /services/{name} — detail
  const detailMatch = url.match(/^\/services\/([^/?]+)$/);
  if (method === 'get' && detailMatch) {
    const name = decodeURIComponent(detailMatch[1]);
    const detail = data.demoBackgroundServiceDetails[name];
    if (!detail) {
      return Promise.reject({ response: { status: 404, statusText: 'Not Found', data: {}, headers: {}, config } });
    }

    return resolve(detail, config);
  }

  return undefined;
}

function routeConcurrency(
  method: string,
  url: string,
  config: InternalAxiosRequestConfig,
): Promise<AxiosResponse> | undefined {
  if (!url.startsWith('/concurrency')) {
    return undefined;
  }

  const nameMatch = url.match(/^\/concurrency\/([^/?]+)/);
  const name = nameMatch ? decodeURIComponent(nameMatch[1]) : null;

  if (method === 'get' && name === null) {
    return resolve([...concurrencyLimits].sort((a, b) => a.name.localeCompare(b.name)), config);
  }
  if (method === 'get' && name !== null) {
    const found = concurrencyLimits.find((x) => x.name === name);

    return resolve(found ?? null, config);
  }
  if ((method === 'put' || method === 'post') && name !== null) {
    const body = parseBody(config.data) as { limit?: number } | null;
    const limit = Number(body?.limit ?? 1);
    const now = new Date().toISOString();
    const existing = concurrencyLimits.find((x) => x.name === name);
    if (existing) {
      existing.limit = limit;
      existing.updatedAt = now;

      return resolve({ ...existing }, config);
    }
    const created: ConcurrencyLimitInfo = { name, limit, updatedAt: now };
    concurrencyLimits.push(created);

    return resolve({ ...created }, config);
  }
  if (method === 'post' && name === null) {
    const body = parseBody(config.data) as { name?: string; limit?: number } | null;
    const newName = String(body?.name ?? '');
    const limit = Number(body?.limit ?? 1);
    const now = new Date().toISOString();
    const existing = concurrencyLimits.find((x) => x.name === newName);
    if (existing) {
      existing.limit = limit;
      existing.updatedAt = now;

      return resolve({ ...existing }, config);
    }
    const created: ConcurrencyLimitInfo = { name: newName, limit, updatedAt: now };
    concurrencyLimits.push(created);

    return resolve({ ...created }, config);
  }
  if (method === 'delete' && name !== null) {
    const idx = concurrencyLimits.findIndex((x) => x.name === name);
    if (idx >= 0) {
      concurrencyLimits.splice(idx, 1);
    }

    return resolve({}, config);
  }

  return undefined;
}

function routeRateLimits(
  method: string,
  url: string,
  config: InternalAxiosRequestConfig,
): Promise<AxiosResponse> | undefined {
  if (!url.startsWith('/ratelimits')) {
    return undefined;
  }

  const nameMatch = url.match(/^\/ratelimits\/([^/?]+)/);
  const name = nameMatch ? decodeURIComponent(nameMatch[1]) : null;

  if (method === 'get' && name === null) {
    return resolve([...rateLimits].sort((a, b) => a.name.localeCompare(b.name)), config);
  }
  if (method === 'get' && name !== null) {
    const found = rateLimits.find((x) => x.name === name);

    return resolve(found ?? null, config);
  }
  if ((method === 'put' || method === 'post') && name !== null) {
    const body = parseBody(config.data) as { count?: number; windowSeconds?: number } | null;
    const count = Number(body?.count ?? 1);
    const windowSeconds = Number(body?.windowSeconds ?? 60);
    const now = new Date().toISOString();
    const existing = rateLimits.find((x) => x.name === name);
    if (existing) {
      existing.count = count;
      existing.windowSeconds = windowSeconds;
      existing.updatedAt = now;

      return resolve({ ...existing }, config);
    }
    const created: RateLimitInfo = { name, count, windowSeconds, updatedAt: now };
    rateLimits.push(created);

    return resolve({ ...created }, config);
  }
  if (method === 'post' && name === null) {
    const body = parseBody(config.data) as { name?: string; count?: number; windowSeconds?: number } | null;
    const newName = String(body?.name ?? '');
    const count = Number(body?.count ?? 1);
    const windowSeconds = Number(body?.windowSeconds ?? 60);
    const now = new Date().toISOString();
    const existing = rateLimits.find((x) => x.name === newName);
    if (existing) {
      existing.count = count;
      existing.windowSeconds = windowSeconds;
      existing.updatedAt = now;

      return resolve({ ...existing }, config);
    }
    const created: RateLimitInfo = { name: newName, count, windowSeconds, updatedAt: now };
    rateLimits.push(created);

    return resolve({ ...created }, config);
  }
  if (method === 'delete' && name !== null) {
    const idx = rateLimits.findIndex((x) => x.name === name);
    if (idx >= 0) {
      rateLimits.splice(idx, 1);
    }

    return resolve({}, config);
  }

  return undefined;
}

function parseBody(raw: unknown): unknown {
  if (raw == null) {
    return null;
  }
  if (typeof raw === 'string') {
    try {
      return JSON.parse(raw);
    } catch {
      return null;
    }
  }

  return raw;
}

function resolve(
  responseData: unknown,
  config: InternalAxiosRequestConfig,
  headers: Record<string, string> = {},
): Promise<AxiosResponse> {
  return Promise.resolve({
    data: responseData,
    status: 200,
    statusText: 'OK',
    headers,
    config,
  } as AxiosResponse);
}

function routeGet(url: string, params: Record<string, unknown>): unknown {
  const page = Number(params.page ?? 0);
  const pageSize = Number(params.pageSize ?? 20);
  const state = params.state as string | undefined;

  // Past the login gate above, the demo session is signed in.
  if (url === '/auth/status') {
    return { authenticated: true } satisfies AuthStatus;
  }

  // Extensions
  if (url === '/extensions') {
    return [{ name: 'retry', scriptUrl: '/_ext/retry/index.js', pages: [] }];
  }

  // Addons discovery — demo mode reports the addon-conditional nav items (Concurrency,
  // Rate Limits, Sagas, Bridges) as OFF so the top nav stays compact in marketing screenshots.
  // The dedicated pages still render fine via direct URL — this flag only controls
  // whether they appear in the top nav (hide-on-404 pattern). push:false keeps SignalR
  // off in demo (no backend hub).
  if (url === '/addons') {
    return { retry: true, concurrency: false, rateLimits: false, push: false, sagas: false, bridges: false, adapters: true, endpoints: true, client: true, webhooks: true, applications: true, slo: true, metrics: true, version: '10.0.0' } satisfies WarpAddonsInfo;
  }

  // Bridge queues (#441): off in the nav like the other addon pages, served by direct URL.
  if (url === '/bridges/queues') {
    return data.getBridgeQueuesDemo();
  }
  if (url.startsWith('/bridges/queues/') && url.endsWith('/sent')) {
    const id = decodeURIComponent(url.slice('/bridges/queues/'.length, -'/sent'.length));
    return data.getBridgeSentMessagesDemo(id, (params.before as string | undefined) ?? null, Number(params.limit ?? 25));
  }
  if (url.startsWith('/bridges/queues/') && url.endsWith('/messages')) {
    const id = decodeURIComponent(url.slice('/bridges/queues/'.length, -'/messages'.length));
    return data.getBridgeReceivedMessagesDemo(id, (params.before as string | undefined) ?? null, Number(params.limit ?? 25));
  }
  if (url.startsWith('/bridges/queues/')) {
    return data.getBridgeQueueDetailDemo(decodeURIComponent(url.slice('/bridges/queues/'.length)));
  }

  // Client (browser) observability (§8.27).
  if (url === '/client/summary') {
    return data.getClientSummaryDemo();
  }
  if (url === '/client/applications') {
    return ['warp-demo-spa'];
  }
  if (url === '/client/overview') {
    return data.getClientOverviewDemo(String(params.application ?? ''));
  }
  const clientIssueMatch = url.match(/^\/client\/issues\/([^/?]+)\/events$/);
  if (clientIssueMatch) {
    return data.getClientIssueEventsDemo();
  }
  // Detail must be matched before the list — both start with /client/events.
  const clientEventMatch = url.match(/^\/client\/events\/([^/?]+)$/);
  if (clientEventMatch) {
    return data.getClientEventDetailDemo(decodeURIComponent(clientEventMatch[1]));
  }
  if (url.startsWith('/client/events')) {
    return data.getClientEventsDemo();
  }
  const clientSessionMatch = url.match(/^\/client\/sessions\/([^/?]+)$/);
  if (clientSessionMatch) {
    return data.getClientSessionDemo(decodeURIComponent(clientSessionMatch[1]));
  }

  // Dashboard
  if (url === '/status') {
    return data.getDashboardStats();
  }
  if (url === '/stats/history') {
    return data.getStatsHistoryPoints(Number(params.hours ?? 24));
  }
  if (url === '/stats/counters') {
    return data.getCountersDemo();
  }
  if (url === '/stats/counters/history') {
    return data.getCountersHistoryDemo(Number(params.hours ?? 24));
  }

  // Jobs by state
  if (url === '/jobs/enqueued') {
    return data.paginate(inQueues(data.enqueuedJobs, params), page, pageSize);
  }
  if (url === '/jobs/processing') {
    return data.paginate(inQueues(data.processingJobs, params), page, pageSize);
  }
  if (url === '/jobs/scheduled') {
    return data.paginate(inQueues(data.scheduledJobs, params), page, pageSize);
  }
  if (url === '/jobs/retrying') {
    return data.paginate(data.retryingJobs, page, pageSize);
  }
  if (url === '/jobs/retrying/count') {
    return data.retryingJobs.length;
  }
  if (url === '/jobs/completed') {
    return data.paginate(data.completedJobs, page, pageSize);
  }
  if (url === '/jobs/failed') {
    return data.paginate(inQueues(data.failedJobs, params), page, pageSize);
  }
  if (url === '/jobs/queues') {
    return demoQueueCounts(state);
  }
  if (url === '/jobs/failed/types') {
    return data.failedJobTypes;
  }
  if (url === '/jobs/failed/by-type') {
    const type = params.type as string;

    return data.paginate(
      inQueues(data.failedJobs, params).filter((j) => j.type === type),
      page,
      pageSize,
    );
  }
  // Every job of a given type across all states — the JobsByTypePage list (below its metrics header).
  if (url === '/jobs/by-type') {
    const type = params.type as string;
    const pool = [
      ...data.completedJobs,
      ...data.failedJobs,
      ...data.processingJobs,
      ...data.enqueuedJobs,
    ];

    return data.paginate(
      pool.filter((j) => matchesJobType(j.type, type)),
      page,
      pageSize,
    );
  }
  // Durable per-type / per-handler execution metrics (JobsByTypePage header; app detail composes
  // its own per-application slice via /applications/{id}/jobstats).
  if (url === '/jobs/metrics') {
    return demoJobMetrics;
  }
  if (url === '/jobs/awaiting') {
    return data.paginate(inQueues(data.awaitingJobs, params), page, pageSize);
  }
  if (url === '/jobs/deleted') {
    return data.paginate(data.deletedJobs, page, pageSize);
  }

  // Messages
  if (url === '/messages') {
    return data.paginate(data.getMessages(state), page, pageSize);
  }
  if (/^\/messages\/[^/]+\/jobs\/counts$/.test(url)) {
    return data.messageJobCounts;
  }
  if (/^\/messages\/[^/]+\/jobs$/.test(url)) {
    return data.paginate(data.getMessageChildren(state), page, pageSize);
  }
  if (/^\/messages\/[^/]+$/.test(url)) {
    return data.messageDetailUnified;
  }

  // Batches
  if (url === '/batches') {
    return data.paginate(data.getBatches(state), page, pageSize);
  }
  if (/^\/batches\/[^/]+\/jobs\/counts$/.test(url)) {
    return data.batchJobCounts;
  }
  if (/^\/batches\/[^/]+\/jobs$/.test(url)) {
    return data.paginate(data.getBatchChildren(state), page, pageSize);
  }
  if (/^\/batches\/[^/]+$/.test(url)) {
    return data.batchDetailUnified;
  }

  // Recurring jobs
  if (url === '/recurring') {
    return data.paginate(data.recurringJobs, page, pageSize);
  }
  // {id} is the URL-safe base64 of the definition's NAME (mirrors UrlSafeId / lib/urlSafeId).
  if (/^\/recurring\/[^/]+\/jobs$/.test(url)) {
    const name = decodeUrlSafeId(url.split('/')[2]);

    return data.paginate(data.getRecurringHistory(name), page, pageSize);
  }
  if (/^\/recurring\/[^/]+$/.test(url)) {
    const name = decodeUrlSafeId(url.split('/').pop()!);

    return data.getRecurringDetail(name);
  }

  // Servers
  if (url === '/servers') {
    return data.servers;
  }
  if (/^\/servers\/[^/]+\/tasks$/.test(url)) {
    return data.serverTasks;
  }
  if (/^\/servers\/[^/]+\/logs$/.test(url)) {
    return data.paginate(
      data.getServerLogs(params.taskName as string | undefined, url.split('/')[2]),
      page,
      pageSize,
    );
  }
  if (/^\/servers\/[^/]+$/.test(url)) {
    const id = url.split('/').pop()!;

    return data.servers.find((s) => s.id === id) ?? data.servers[0];
  }

  // Workers
  if (/^\/workers\/[^/]+\/logs$/.test(url)) {
    const logs = data.getWorkerLogs();
    const start = page * pageSize;

    return { items: logs.slice(start, start + pageSize), hasMore: logs.length > start + pageSize, page, pageSize };
  }
  if (/^\/workers\/[^/]+$/.test(url)) {
    const id = url.split('/').pop()!;

    return data.getWorkerDetail(id);
  }

  // Unified detail. Handler output ('Log' rows) is served by /jobs/{id}/logs, as on the real API.
  if (/^\/detail\/[^/]+$/.test(url)) {
    const detail = demoJobDetail(url.split('/').pop()!);

    return { ...detail, logs: detail.logs.filter((l) => l.eventType !== 'Log' && l.eventType !== 'Progress') };
  }
  if (/^\/jobs\/[^/]+\/progress$/.test(url)) {
    const latest = new Map<string, { name: string; value: number; updatedAt: string }>();
    for (const log of demoJobDetail(url.split('/')[2]).logs) {
      if (log.eventType !== 'Progress' || log.value == null) continue;
      const name = log.name ?? '';
      const current = latest.get(name);
      if (!current || log.timestamp >= current.updatedAt) {
        latest.set(name, { name, value: log.value, updatedAt: log.timestamp });
      }
    }

    return [...latest.values()].sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0));
  }
  if (/^\/jobs\/[^/]+\/logs$/.test(url)) {
    const detail = demoJobDetail(url.split('/')[2]);

    const lines = detail.logs
      .filter((l) => l.eventType === 'Log')
      .sort((a, b) => b.timestamp.localeCompare(a.timestamp));
    const start = page * pageSize;

    return { items: lines.slice(start, start + pageSize), hasMore: lines.length > start + pageSize, page, pageSize };
  }

  // Unified trace overview (waterfall) — matched before /trace/ (distinct path).
  if (/^\/traces\/[^/]+$/.test(url)) {
    return data.getTraceOverviewDemo();
  }

  // Trace (job DAG)
  if (/^\/trace\/[^/]+$/.test(url)) {
    return { jobs: data.traceJobs, isTruncated: false };
  }

  // Job relations (siblings, children, trace)
  if (/^\/jobs\/[^/]+\/(siblings|children|trace)$/.test(url)) {
    return data.paginate(data.completedJobs.slice(0, 5), page, pageSize);
  }

  // Fallback
  console.warn('[Demo] Unhandled GET route:', url);

  return UNHANDLED;
}

function demoJobDetail(id: string) {
  const issueJob = data.getIssueJobDetailDemo(id);
  if (issueJob) {
    return issueJob;
  }
  if (id === data.IDS.failedJob) {
    return data.jobDetailFailed;
  }
  if (id === data.IDS.completedJobWithTrace) {
    return data.jobDetailCompleted;
  }
  if (id === data.IDS.batch1) {
    return data.batchDetailUnified;
  }
  if (id === data.IDS.message1) {
    return data.messageDetailUnified;
  }
  if (id === data.IDS.processingJob) {
    return data.jobDetailProcessing;
  }

  return { ...data.jobDetailCompleted, id };
}

// The queue filter's `queue` parameter (one value or several), applied to a demo list.
function inQueues(jobs: JobModel[], params: Record<string, unknown>): JobModel[] {
  const queues = ([] as unknown[]).concat(params.queue ?? []).map(String);

  return queues.length === 0 ? jobs : jobs.filter((x) => queues.includes(x.queue ?? 'default'));
}

function demoQueueCounts(state: string | undefined): { queue: string; count: number }[] {
  const lists: Record<string, JobModel[]> = {
    enqueued: data.enqueuedJobs,
    scheduled: data.scheduledJobs,
    processing: data.processingJobs,
    awaiting: data.awaitingJobs,
    failed: data.failedJobs,
  };
  const counts = new Map<string, number>();
  for (const job of lists[state ?? ''] ?? []) {
    const queue = job.queue ?? 'default';
    counts.set(queue, (counts.get(queue) ?? 0) + 1);
  }

  return [...counts].sort(([a], [b]) => (a < b ? -1 : 1)).map(([queue, count]) => ({ queue, count }));
}
