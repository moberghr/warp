import { test, expect, type APIRequestContext, type Page } from '@playwright/test';

/**
 * Live verification of the SQS bridge against the real Aspire stack: Postgres, a Floci container (an AWS emulator
 * speaking SQS + SNS), warp-app (dashboard, sends) and warp-worker (listens, executes). Messages really go through
 * SQS and SNS; every assertion is on what the dashboard shows or serves.
 *
 * Topology (created by the migrator, see src/demo/Warp.Test.Shared/Bridge/DemoBridge.cs):
 *   orders                   warp-app sends OrderPlacedEvent (type attribute OrderPlacedEvent); warp-worker's
 *                            sqs:fulfilment listener receives it as FulfilOrder
 *   order-events (SNS topic) warp-app publishes OrderPaidEvent to it (ToTopic); send-only, so no listener
 *   fulfilment-order-events  subscribed to order-events (raw delivery off, so the SNS envelope is unwrapped); warp-worker's
 *                            sqs:order-events listener receives OrderPaidEvent as RecordOrderPayment
 *   partner-shipments        warp-app sends PartnerShipmentNotice; nobody in Warp listens (send-only)
 *   supplier-stock           messages no Warp produced; unmappable ones go to supplier-stock-dlq after two receives
 *
 * Seed endpoints (/seed/bridge/*, src/demo/Warp.TestApp/BridgeSeedEndpoints.cs) give every payload a fresh
 * reference, and GET /seed/bridge/jobs?reference= finds the jobs a message turned into.
 *
 * Counts are window counts (hours=1) and the whole run shares one database, so every count assertion is a delta
 * around its own action, as in outcome-stats.spec.ts.
 *
 * NOT COVERED: stopping the listener's host and restarting it. The harness starts the AppHost with `dotnet run` and
 * has no handle on a single resource (no Aspire CLI, and the Aspire dashboard needs a browser login token), and the
 * listener's host is also the demo's only job executor. See the README.
 */

const PREFIX = '/warp/api';
const ORDERS = 'orders';
const ORDER_EVENTS = 'fulfilment-order-events';
const SUPPLIER = 'supplier-stock';
const TOPIC = 'order-events';
// Sent to by warp-app, listened on by nobody: a send-only queue.
const PARTNER_SHIPMENTS = 'partner-shipments';

interface SeededJob {
  id: string;
  type: string;
  state: string;
  traceId: string | null;
}

interface BridgeStats {
  received: number;
  duplicates: number;
  unmapped: number;
  sent: number;
  waitP50Ms: number | null;
  waitP95Ms: number | null;
}

interface BridgeQueue {
  id: string;
  kind: string;
  address: string;
  sentTo: boolean;
  listeners: { name: string; state: string; instances: number }[];
  stats: BridgeStats;
  depth?: { messages: number; measuredAt: string } | null;
}

interface TraceSpan {
  source: string;
  id: string;
  name: string;
  parentId: string | null;
  brokerKind?: string | null;
  brokerViaKind?: string | null;
  brokerViaAddress?: string | null;
}

interface TopologyGraph {
  nodes: { id: string; kind: string; name: string; fullName: string }[];
  edges: { source: string; target: string; kind: string }[];
}

async function login(request: APIRequestContext): Promise<void> {
  const response = await request.post(`${PREFIX}/auth/login`, {
    form: { username: 'admin', password: 'admin' },
  });

  expect(response.ok(), `login failed with ${response.status()}`).toBeTruthy();
}

async function seed<T>(request: APIRequestContext, path: string): Promise<T> {
  const response = await request.post(path);
  expect(response.ok(), `POST ${path} failed with ${response.status()}: ${(await response.text()).slice(0, 400)}`).toBeTruthy();

  return (await response.json()) as T;
}

async function jobsFor(request: APIRequestContext, reference: string): Promise<SeededJob[]> {
  const response = await request.get(`/seed/bridge/jobs?reference=${reference}`);
  expect(response.ok(), `GET /seed/bridge/jobs failed with ${response.status()}`).toBeTruthy();

  return (await response.json()) as SeededJob[];
}

/** Waits until the jobs carrying `reference` are exactly `types` (short names), all Completed. */
async function completedJobs(request: APIRequestContext, reference: string, types: string[]): Promise<SeededJob[]> {
  let jobs: SeededJob[] = [];
  await expect
    .poll(async () => {
      jobs = await jobsFor(request, reference);
      return jobs.map((x) => `${shortType(x.type)}:${x.state}`).sort();
    }, { message: `jobs for ${reference}` })
    .toEqual(types.map((x) => `${x}:Completed`).sort());

  return jobs;
}

function shortType(type: string): string {
  return type.split(',')[0].split('.').pop() ?? type;
}

async function queues(request: APIRequestContext): Promise<BridgeQueue[]> {
  const response = await request.get(`${PREFIX}/bridges/queues?hours=1`);
  expect(response.ok(), `GET ${PREFIX}/bridges/queues failed with ${response.status()}`).toBeTruthy();

  return (await response.json()) as BridgeQueue[];
}

/** The last segment of a queue URL (`/name`) or a topic ARN (`:name`). */
function endpointName(address: string): string {
  return address.split(/[/:]/).pop() ?? address;
}

function queueNamed(all: BridgeQueue[], name: string): BridgeQueue {
  const queue = all.find((x) => endpointName(x.address) === name);
  expect(queue, `queue ${name} on the Bridges page; got ${all.map((x) => x.address).join(', ')}`).toBeDefined();

  return queue!;
}

async function stats(request: APIRequestContext, name: string): Promise<BridgeStats> {
  return queueNamed(await queues(request), name).stats;
}

async function trace(request: APIRequestContext, traceId: string): Promise<TraceSpan[]> {
  const response = await request.get(`${PREFIX}/traces/${traceId}`);
  expect(response.ok(), `GET ${PREFIX}/traces/${traceId} failed with ${response.status()}`).toBeTruthy();

  return ((await response.json()) as { spans: TraceSpan[] }).spans;
}

async function openDetail(page: Page, jobId: string): Promise<void> {
  await page.goto(`/warp/detail/${jobId}`);
}

test.describe.serial('SQS bridge — live Aspire stack with Floci', () => {
  test.beforeEach(async ({ request, page }) => {
    await login(request);

    // The page has its own cookie jar; the SPA's own requests inherit it.
    await login(page.request);
  });

  test('every listener is running and the Bridges page lists the queues and the topic', async ({ request, page }) => {
    // The dashboard (warp-app) runs no listener: it lists them from the identity rows warp-worker wrote.
    await expect
      .poll(async () => (await queues(request)).map((x) => `${endpointName(x.address)}:${x.listeners.map((y) => y.state).join(',')}`).sort())
      .toEqual([`${ORDERS}:running`, `${SUPPLIER}:running`, `${ORDER_EVENTS}:running`, `${PARTNER_SHIPMENTS}:`, `${TOPIC}:`].sort());

    const all = await queues(request);
    expect(queueNamed(all, ORDERS).sentTo, 'warp-app sends to the orders queue').toBe(true);
    expect(queueNamed(all, PARTNER_SHIPMENTS).sentTo, 'warp-app sends to the partner queue').toBe(true);
    const topic = queueNamed(all, TOPIC);
    expect(topic.kind, 'the topic is a send target of kind sns').toBe('sns');
    expect(topic.sentTo, 'warp-app publishes to the topic').toBe(true);
    expect(topic.depth ?? null, 'a topic has no depth').toBeNull();
    for (const name of [ORDERS, ORDER_EVENTS, SUPPLIER]) {
      expect(queueNamed(all, name).listeners[0].instances, `${name} runs on warp-worker`).toBe(1);
    }

    await page.goto('/warp/bridges');
    // The nav shows Bridges (in the Traffic group) only once the API reports a bridge.
    await expect(page.getByRole('navigation').getByRole('button', { name: /Bridges/ })).toBeVisible();
    for (const name of [ORDERS, ORDER_EVENTS, SUPPLIER]) {
      const row = page.locator('tr', { hasText: name });
      await expect(row.getByTestId('listener-state')).toHaveText('running');
    }

    // The topic's row: SNS, out only, no listener and no depth. (`order-events` is also part of
    // `fulfilment-order-events`, so match the row by its kind line.)
    const topicRow = page.locator('tr', { hasText: 'SNS · out' });
    await expect(topicRow).toHaveCount(1);
    await expect(topicRow).toContainText(TOPIC);
    await expect(topicRow.getByTestId('listener-state')).toHaveCount(0);
    await expect(topicRow.getByTestId('queue-depth')).toHaveText('—');
  });

  test('a job sent through the bridge is received back, and each job page says where it went', async ({ request, page }) => {
    const before = await stats(request, ORDERS);

    const seeded = await seed<{ reference: string; jobIds: string[] }>(request, '/seed/bridge/send?count=1');
    const jobs = await completedJobs(request, seeded.reference, ['OrderPlacedEvent', 'FulfilOrder']);
    const sent = jobs.find((x) => shortType(x.type) === 'OrderPlacedEvent')!;
    const received = jobs.find((x) => shortType(x.type) === 'FulfilOrder')!;
    expect(sent.id).toBe(seeded.jobIds[0]);

    // The send is recorded in memory and flushed in batches; the receive in the job-creating save.
    await expect.poll(async () => {
      const now = await stats(request, ORDERS);
      return { received: now.received - before.received, sent: now.sent - before.sent };
    }).toEqual({ received: 1, sent: 1 });

    await openDetail(page, sent.id);
    await expect(page.getByTestId('bridge-sent-badge')).toHaveText(`Sent to SQS ${ORDERS}`);

    await openDetail(page, received.id);
    await expect(page.getByTestId('bridge-received-badge')).toHaveText(`Received from SQS ${ORDERS}`);
    await expect(page.getByTestId('bridge-wait')).toBeVisible();
    const sender = page.getByTestId('bridge-sender').getByRole('link');
    await expect(sender).toHaveAttribute('href', `/warp/detail/${sent.id}`);

    await sender.click();
    await expect(page).toHaveURL(new RegExp(`/warp/detail/${sent.id}$`));
    await expect(page.getByTestId('bridge-sent-badge')).toBeVisible();

    // The queue page lists the message, linked to the job it became (newest first, so it is on the first page).
    await page.goto(`/warp/bridges/${queueNamed(await queues(request), ORDERS).id}?hours=1`);
    const recent = page.getByTestId('recent-messages');
    await expect(recent.locator(`a[href="/warp/detail/${received.id}"]`)).toBeVisible();
    await expect(recent.locator('tr', { has: page.locator(`a[href="/warp/detail/${received.id}"]`) })).toContainText('OrderPlacedEvent');

    // The same queue is sent to, so the card has a Sent tab, listing the send job. Its row is written in batches off
    // the send job, so reload until the batch is in.
    await expect(async () => {
      await page.reload();
      await page.getByRole('tab', { name: 'Sent' }).click();
      await expect(page.getByTestId('sent-messages').locator(`a[href="/warp/detail/${sent.id}"]`)).toBeVisible({ timeout: 3_000 });
    }).toPass();
  });

  test('the trace of a sent and received pair shows the queue between the two jobs', async ({ request, page }) => {
    const seeded = await seed<{ reference: string }>(request, '/seed/bridge/send?count=1');
    const jobs = await completedJobs(request, seeded.reference, ['OrderPlacedEvent', 'FulfilOrder']);
    const sent = jobs.find((x) => shortType(x.type) === 'OrderPlacedEvent')!;
    const received = jobs.find((x) => shortType(x.type) === 'FulfilOrder')!;
    expect(received.traceId, 'the received job continues the sender\'s trace').toBe(sent.traceId);

    const spans = await trace(request, sent.traceId!);
    const broker = spans.find((x) => x.source === 'broker');
    expect(broker, `a broker span in ${JSON.stringify(spans)}`).toBeDefined();
    expect(broker!.name).toMatch(new RegExp(`/${ORDERS}$`));
    expect(broker!.parentId, 'the queue hangs off the sending job').toBe(sent.id);
    expect(spans.find((x) => x.id === received.id)?.parentId, 'the received job hangs off the queue').toBe(broker!.id);

    await page.goto(`/warp/trace/${sent.traceId}`);
    const queueRow = page.locator('div.flex.items-center', { has: page.getByText(`SQS ${ORDERS}`, { exact: true }) }).first();
    await expect(queueRow).toBeVisible();
    await expect(queueRow.getByText('queue', { exact: true })).toBeVisible();

    // The job graph draws the queue as its own node between the two jobs.
    await expect(page.getByText('SQS queue').first()).toBeVisible();
  });

  test('a message no Warp produced starts its trace at the queue', async ({ request, page }) => {
    const before = await stats(request, SUPPLIER);

    const seeded = await seed<{ reference: string }>(request, '/seed/bridge/foreign');
    const [job] = await completedJobs(request, seeded.reference, ['StockLevelChanged']);

    const spans = await trace(request, job.traceId!);
    const broker = spans.find((x) => x.source === 'broker');
    expect(broker, `a broker span in ${JSON.stringify(spans)}`).toBeDefined();
    expect(broker!.parentId, 'nothing in Warp sent it, so the queue is the root').toBeNull();
    expect(spans.find((x) => x.id === job.id)?.parentId).toBe(broker!.id);

    await expect.poll(async () => (await stats(request, SUPPLIER)).received - before.received).toBe(1);

    await openDetail(page, job.id);
    await expect(page.getByTestId('bridge-received-badge')).toHaveText(`Received from SQS ${SUPPLIER}`);
    await expect(page.getByTestId('bridge-sender')).toHaveCount(0);

    await page.goto(`/warp/trace/${job.traceId}`);
    await expect(page.getByText(`SQS ${SUPPLIER}`, { exact: true }).first()).toBeVisible();
  });

  test('a job published to an SNS topic is received from a subscribed queue, in one trace', async ({ request, page }) => {
    const before = await stats(request, TOPIC);

    const seeded = await seed<{ reference: string; jobId: string }>(request, '/seed/bridge/sns');
    const jobs = await completedJobs(request, seeded.reference, ['OrderPaidEvent', 'RecordOrderPayment']);
    const sent = jobs.find((x) => shortType(x.type) === 'OrderPaidEvent')!;
    const received = jobs.find((x) => shortType(x.type) === 'RecordOrderPayment')!;
    expect(sent.id).toBe(seeded.jobId);
    expect(received.traceId, 'one trace across the topic and the queue').toBe(sent.traceId);

    // Counted on the topic's row (sent) once the send-stats flusher has run.
    await expect.poll(async () => (await stats(request, TOPIC)).sent - before.sent).toBe(1);

    await openDetail(page, sent.id);
    await expect(page.getByTestId('bridge-sent-badge')).toHaveText(`Sent to SNS ${TOPIC}`);

    await openDetail(page, received.id);
    await expect(page.getByTestId('bridge-received-badge')).toHaveText(`Received from SQS ${ORDER_EVENTS}`);
    const via = page.locator('div', { has: page.getByText('Via:', { exact: true }) }).last();
    await expect(via).toContainText(`SNS ${TOPIC}`);
    const sender = page.getByTestId('bridge-sender').getByRole('link');
    await expect(sender).toHaveAttribute('href', `/warp/detail/${sent.id}`);
    await sender.click();
    await expect(page).toHaveURL(new RegExp(`/warp/detail/${sent.id}$`));
    await expect(page.getByTestId('bridge-sent-badge')).toHaveText(`Sent to SNS ${TOPIC}`);

    // One broker span between the two jobs: the queue, named with the topic it came through.
    const spans = await trace(request, sent.traceId!);
    const brokers = spans.filter((x) => x.source === 'broker');
    expect(brokers, `one broker span in ${JSON.stringify(spans)}`).toHaveLength(1);
    expect(brokers[0].name).toMatch(new RegExp(`/${ORDER_EVENTS}$`));
    expect(brokers[0].brokerViaKind).toBe('sns');
    expect(brokers[0].brokerViaAddress).toMatch(new RegExp(`:${TOPIC}$`));
    expect(brokers[0].parentId, 'the queue hangs off the publishing job').toBe(sent.id);
    expect(spans.find((x) => x.id === received.id)?.parentId, 'the received job hangs off the queue').toBe(brokers[0].id);

    await page.goto(`/warp/trace/${sent.traceId}`);
    await expect(page.getByText(`SNS ${TOPIC} → SQS ${ORDER_EVENTS}`, { exact: true }).first()).toBeVisible();
    // The job graph's queue node names the topic too.
    await expect(page.getByTestId('broker-node-via').first()).toHaveText(`via SNS ${TOPIC}`);

    // The topic's own page reads as a send target: no depth, the publish in its sent list.
    await page.goto(`/warp/bridges/${queueNamed(await queues(request), TOPIC).id}?hours=1`);
    await expect(page.getByTestId('queue-title')).toContainText('SNS · out');
    await expect(page.getByTestId('queue-send-only')).toBeVisible();
    await expect(page.getByTestId('queue-wait')).toHaveCount(0);
    await expect(async () => {
      await page.reload();
      await expect(page.getByTestId('sent-messages').locator(`a[href="/warp/detail/${sent.id}"]`)).toBeVisible({ timeout: 3_000 });
    }).toPass();
  });

  test('the same message id delivered twice is processed once and counted as one duplicate', async ({ request }) => {
    const before = await stats(request, SUPPLIER);

    const seeded = await seed<{ reference: string }>(request, '/seed/bridge/duplicate');

    // The duplicate is counted when the second delivery is turned away, which is after both were received.
    await expect.poll(async () => (await stats(request, SUPPLIER)).duplicates - before.duplicates).toBeGreaterThanOrEqual(1);

    const after = await stats(request, SUPPLIER);
    expect(after.duplicates - before.duplicates, 'one duplicate').toBe(1);
    expect(after.received - before.received, 'one received message').toBe(1);
    await completedJobs(request, seeded.reference, ['StockLevelChanged']);
  });

  test('an unmappable message adds an occurrence to its queue\'s bridge issue and creates no job', async ({ request, page }) => {
    const before = await stats(request, SUPPLIER);
    // One issue per queue for every unknown type (the type name a sender chose is not part of its identity): the
    // queue's address is the culprit, and the name is in each occurrence's message, so in the latest sample.
    interface IssueSummary { fingerprint: string; source: number; exceptionType: string; culprit: string; count: number }
    const queueIssue = async (): Promise<IssueSummary | undefined> => {
      const response = await request.get(`${PREFIX}/issues`);
      expect(response.ok()).toBeTruthy();
      const body = (await response.json()) as { items: IssueSummary[] };
      return body.items.find((x) => x.source === 5 && x.exceptionType === 'UnmappableMessage' && x.culprit.endsWith(`/${SUPPLIER}`));
    };
    const countBefore = (await queueIssue())?.count ?? 0;

    const seeded = await seed<{ reference: string; typeName: string }>(request, '/seed/bridge/unmappable');

    await expect.poll(async () => (await stats(request, SUPPLIER)).unmapped - before.unmapped).toBeGreaterThanOrEqual(1);

    // The occurrence is folded into the issue by the ErrorGroupAggregator server task, on its own cadence.
    await expect.poll(async () => (await queueIssue())?.count ?? 0).toBeGreaterThan(countBefore);

    expect(await jobsFor(request, seeded.reference), 'no job for an unmappable message').toEqual([]);
    expect((await stats(request, SUPPLIER)).received - before.received, 'nothing received into Warp').toBe(0);

    const issue = (await queueIssue())!;
    const detail = await request.get(`${PREFIX}/issues/${encodeURIComponent(issue.fingerprint)}`);
    expect(detail.ok()).toBeTruthy();
    expect(((await detail.json()) as { lastSample: string | null }).lastSample).toContain(`unknown type '${seeded.typeName}'`);

    await page.goto('/warp/issues');
    await page.getByRole('button', { name: 'Bridge', exact: true }).click();
    const row = page.locator('tr', { hasText: 'UnmappableMessage' }).filter({ hasText: `/${SUPPLIER}` });
    await expect(row).toContainText('unknown type');
    await expect(row.getByText('bridge', { exact: true })).toBeVisible();
    await row.getByRole('link').first().click();
    await expect(page.getByText(`unknown type '${seeded.typeName}'`).first()).toBeVisible();
  });

  test('the queue page shows throughput, wait in the queue, the wait for a worker and the backlog', async ({ request, page }) => {
    const orders = queueNamed(await queues(request), ORDERS);
    expect(orders.stats.received, 'earlier tests received on the orders queue').toBeGreaterThan(0);
    expect(orders.stats.waitP50Ms, 'wait in the queue p50').not.toBeNull();

    // Depth is read from SQS when the listener starts and then about once a minute.
    await expect.poll(async () => queueNamed(await queues(request), ORDERS).depth?.measuredAt ?? null).not.toBeNull();

    await page.goto('/warp/bridges?hours=1');
    await page.getByRole('button', { name: '1 h' }).click();
    const row = page.locator('tr', { hasText: ORDERS });
    await expect(row.getByTestId('queue-depth')).toHaveText(/^\d+$/);

    await page.goto(`/warp/bridges/${orders.id}?hours=1`);
    await expect(page.getByTestId('queue-wait')).not.toHaveText(/—/);
    await expect(page.getByTestId('queue-depth-line')).toContainText('waiting in the queue');
    await expect(page.getByTestId('warp-queue-wait').filter({ hasText: 'bridge-in' })).toContainText('claimed');
    await expect(page.getByText('Nothing received or sent in this window.')).toHaveCount(0);
  });

  test('topology draws every listener queue, the SNS-fed one included, and the send targets, the topic included', async ({ request, page }) => {
    // An explicit window ending in the future: a preset ends at "now" rounded down to 30 s.
    const from = new Date(Date.now() - 60 * 60_000).toISOString();
    const to = new Date(Date.now() + 60_000).toISOString();
    const response = await request.get(`${PREFIX}/topology?from=${from}&to=${to}`);
    expect(response.ok(), `GET ${PREFIX}/topology failed with ${response.status()}`).toBeTruthy();
    const graph = (await response.json()) as TopologyGraph;

    const broker = (kind: string, name: string) => graph.nodes.find((x) => x.kind === kind && endpointName(x.fullName) === name);
    const edgeTo = (target: string | undefined, kind: string) => graph.edges.find((x) => x.target === target && x.kind === kind);
    const edgeFrom = (source: string | undefined, kind: string) => graph.edges.find((x) => x.source === source && x.kind === kind);

    for (const name of [ORDERS, ORDER_EVENTS, SUPPLIER]) {
      const node = broker('broker-source', name);
      expect(node, `a broker-source node for ${name}; nodes ${graph.nodes.map((x) => x.id).join(', ')}`).toBeDefined();
      expect(edgeFrom(node!.id, 'received'), `a received edge from ${name}`).toBeDefined();
    }

    const target = broker('broker-target', ORDERS);
    expect(target, 'the orders queue as a send target').toBeDefined();
    expect(edgeTo(target!.id, 'sent')?.source).toMatch(/OrderPlacedEvent/);
    const topic = broker('broker-target', TOPIC);
    expect(topic, 'the order-events topic as a send target').toBeDefined();
    expect(edgeTo(topic!.id, 'sent')?.source).toMatch(/OrderPaidEvent/);

    // The page uses the 1 h preset, cached for 30 s per window, so reload until it has caught up with the API.
    await expect(async () => {
      await page.goto('/warp/topology?range=1h');
      for (const name of ['sqs:fulfilment', 'sqs:order-events', 'sqs:supplier-stock']) {
        await expect(page.getByText(name, { exact: true }).first()).toBeVisible({ timeout: 5_000 });
      }
    }).toPass({ timeout: 70_000 });
  });
});
