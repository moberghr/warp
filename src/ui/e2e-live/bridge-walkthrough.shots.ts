import { test, expect, type APIRequestContext, type Locator, type Page } from '@playwright/test';

/**
 * Screenshots of the bridge UI for a walkthrough, taken from the live Aspire stack with real traffic through Floci.
 * Not an assertion run: playwright.aspire-shots.config.ts runs it (`*.shots.ts`), the e2e-live config never does.
 *
 * Story: the orders app (warp-app) sends OrderPlacedEvent to the `orders` queue and fulfilment (warp-worker) receives it;
 * it also publishes OrderPaidEvent to the `order-events` SNS topic, which feeds `fulfilment-order-events`; a supplier system writes to `supplier-stock`; the orders
 * app also notifies a shipping partner on `partner-shipments`, which nothing in Warp listens on.
 * Several minutes of traffic, a few duplicates, three unmappable messages, and one period in which the fulfilment
 * listener's receives are held back (the demo's DemoIntakeGate), so a backlog and a wait spike show.
 *
 * WARP_SHOTS_DIR: where the PNGs go (required). WARP_SHOTS_SKIP_TRAFFIC=1 retakes the shots against a stack this
 * script already seeded (with WARP_REUSE_STACK=1).
 */

const PREFIX = '/warp/api';
const OUT = process.env.WARP_SHOTS_DIR ?? '';
const SKIP_TRAFFIC = process.env.WARP_SHOTS_SKIP_TRAFFIC === '1';

interface SeededJob {
  id: string;
  type: string;
  state: string;
  traceId: string | null;
}

interface BridgeQueue {
  id: string;
  address: string;
  stats: { received: number; waitP95Ms: number | null };
  depth?: { messages: number } | null;
}

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

async function login(request: APIRequestContext): Promise<void> {
  const response = await request.post(`${PREFIX}/auth/login`, { form: { username: 'admin', password: 'admin' } });
  expect(response.ok(), `login failed with ${response.status()}`).toBeTruthy();
}

async function seed<T>(request: APIRequestContext, path: string): Promise<T> {
  const response = await request.post(path);
  expect(response.ok(), `POST ${path} failed with ${response.status()}`).toBeTruthy();

  return (await response.json()) as T;
}

async function jobsFor(request: APIRequestContext, reference: string): Promise<SeededJob[]> {
  return (await (await request.get(`/seed/bridge/jobs?reference=${reference}`)).json()) as SeededJob[];
}

async function completed(request: APIRequestContext, reference: string, count: number): Promise<SeededJob[]> {
  let jobs: SeededJob[] = [];
  await expect.poll(async () => {
    jobs = await jobsFor(request, reference);
    return jobs.filter((x) => x.state === 'Completed').length;
  }, { timeout: 120_000 }).toBe(count);

  return jobs;
}

async function queues(request: APIRequestContext): Promise<BridgeQueue[]> {
  return (await (await request.get(`${PREFIX}/bridges/queues?hours=1`)).json()) as BridgeQueue[];
}

async function queue(request: APIRequestContext, name: string): Promise<BridgeQueue> {
  return (await queues(request)).find((x) => x.address.endsWith(`/${name}`))!;
}

function shortType(type: string): string {
  return type.split(',')[0].split('.').pop() ?? type;
}

async function shot(page: Page, name: string, options: { fullPage?: boolean; target?: Locator } = {}): Promise<void> {
  // Let lazy routes, charts and the relative times settle, and keep no hover tooltip in the picture.
  await page.waitForLoadState('networkidle');
  await page.mouse.move(0, 0);
  await sleep(1_500);
  const path = `${OUT}/${name}.png`;
  if (options.target) {
    await options.target.screenshot({ path });
  } else {
    await page.screenshot({ path, fullPage: options.fullPage ?? false });
  }
}

/** One round of normal traffic: orders, an order-events publication or two, a supplier message. */
async function round(request: APIRequestContext, orders: number): Promise<void> {
  await seed(request, `/seed/bridge/send?count=${orders}`);
  await seed(request, '/seed/bridge/sns');
  await seed(request, '/seed/bridge/sns');
  await seed(request, '/seed/bridge/foreign?count=2');
  await seed(request, '/seed/bridge/partner?count=2');
}

test('bridge walkthrough screenshots', async ({ request, page }) => {
  expect(OUT, 'set WARP_SHOTS_DIR to a folder outside the repo').not.toBe('');
  await login(request);
  await login(page.request);
  await page.addInitScript(() => localStorage.setItem('warp:theme', 'light'));

  // === Traffic ===
  if (!SKIP_TRAFFIC) {
    // About six minutes of steady traffic (the throughput chart's points are 5-minute buckets, so the whole run spans
    // several), with the duplicates and unmappable messages spread through it.
    for (let i = 0; i < 36; i++) {
      await round(request, 6);
      if (i % 7 === 0) {
        await seed(request, '/seed/bridge/duplicate');
      }

      if (i === 8 || i === 18 || i === 28) {
        await seed(request, '/seed/bridge/unmappable');
      }

      await sleep(10_000);
    }

    // The fulfilment listener stops taking messages for two and a half minutes while orders keep coming.
    await seed(request, '/seed/bridge/pause-fulfilment?seconds=150');
    const pausedAt = Date.now();
    let backlogShot = false;
    while (Date.now() - pausedAt < 150_000) {
      await round(request, 6);
      await sleep(10_000);

      // The depth is read from SQS about once a minute; once it shows the pile-up, capture the Bridges page.
      if (!backlogShot && ((await queue(request, 'orders')).depth?.messages ?? 0) > 30) {
        await page.goto('/warp/bridges');
        await page.getByRole('button', { name: '1 h' }).click();
        await shot(page, '13-bridges-backlog-building', { fullPage: true });
        backlogShot = true;
      }
    }

    // Back to normal for a while, so the charts show the recovery.
    for (let i = 0; i < 24; i++) {
      await round(request, 6);
      await sleep(10_000);
    }
  }

  // The examples the job pages show: fresh ones, so they are near the top of every list.
  const sent = await seed<{ reference: string }>(request, '/seed/bridge/send?count=1');
  const pair = await completed(request, sent.reference, 2);
  const sentJob = pair.find((x) => shortType(x.type) === 'OrderPlacedEvent')!;
  const receivedJob = pair.find((x) => shortType(x.type) === 'FulfilOrder')!;
  const sns = await seed<{ reference: string }>(request, '/seed/bridge/sns');
  const snsPair = await completed(request, sns.reference, 2);
  const snsSentJob = snsPair.find((x) => shortType(x.type) === 'OrderPaidEvent')!;
  const snsJob = snsPair.find((x) => shortType(x.type) === 'RecordOrderPayment')!;
  const foreign = await seed<{ reference: string }>(request, '/seed/bridge/foreign');
  const [foreignJob] = await completed(request, foreign.reference, 1);

  // Let the depth reading and the counters catch up with the last round.
  await expect.poll(async () => (await queue(request, 'orders')).depth?.messages ?? -1, { timeout: 120_000 }).toBe(0);

  // === 01 Bridges page ===
  await page.goto('/warp/bridges');
  await page.getByRole('button', { name: '1 h' }).click();
  await expect(page.locator('tr', { hasText: 'supplier-stock' })).toBeVisible();
  await shot(page, '01-bridges', { fullPage: true });

  // === 02 Queue detail ===
  const orders = await queue(request, 'orders');
  await page.goto(`/warp/bridges/${orders.id}?hours=1`);
  await expect(page.getByTestId('queue-wait')).toBeVisible();
  await expect(page.getByTestId('recent-messages')).toBeVisible();

  // Everything above the Recent messages card (which gets its own shot): the page is long with it.
  const recent = page.locator('div', { has: page.getByText('Recent messages', { exact: true }) }).filter({ has: page.getByTestId('recent-messages') }).last();
  await page.waitForLoadState('networkidle');
  await page.mouse.move(0, 0);
  await sleep(1_500);
  const recentTop = (await recent.boundingBox())!.y + (await page.evaluate<number>('window.scrollY'));
  await page.screenshot({ path: `${OUT}/02-queue-detail-orders.png`, fullPage: true, clip: { x: 0, y: 0, width: 1440, height: Math.round(recentTop - 8) } });
  await shot(page, '14-queue-recent-messages', { target: recent });

  // === 15 A send-only queue: the shipping partner's, which nothing in Warp listens on ===
  const partner = await queue(request, 'partner-shipments');
  await page.goto(`/warp/bridges/${partner.id}?hours=1`);
  await expect(page.getByTestId('sent-messages')).toBeVisible();
  await shot(page, '15-queue-send-only', { fullPage: true });

  // === 03–06 Job detail pages ===
  await page.goto(`/warp/detail/${sentJob.id}`);
  await expect(page.getByTestId('bridge-sent-badge')).toBeVisible();
  await shot(page, '03-job-sent', { fullPage: true });

  await page.goto(`/warp/detail/${receivedJob.id}`);
  await expect(page.getByTestId('bridge-sender')).toBeVisible();
  await shot(page, '04-job-received', { fullPage: true });

  await page.goto(`/warp/detail/${snsJob.id}`);
  await expect(page.getByText('Via:')).toBeVisible();
  await expect(page.getByTestId('bridge-sender')).toBeVisible();
  await shot(page, '05-job-received-via-sns', { fullPage: true });

  await page.goto(`/warp/detail/${snsSentJob.id}`);
  await expect(page.getByTestId('bridge-sent-badge')).toHaveText('Sent to SNS order-events');
  await shot(page, '16-job-sent-to-topic', { fullPage: true });

  await page.goto(`/warp/detail/${foreignJob.id}`);
  await expect(page.getByTestId('bridge-received-badge')).toBeVisible();
  await shot(page, '06-job-received-foreign', { fullPage: true });

  // === 07–08 Trace: waterfall and job graph ===
  await page.goto(`/warp/trace/${sentJob.traceId}`);
  const waterfall = page.locator('div', { has: page.getByText(`SQS orders`, { exact: true }) })
    .filter({ has: page.getByText('queue', { exact: true }) })
    .last();
  await expect(waterfall).toBeVisible();
  await shot(page, '07-trace-waterfall', { fullPage: true });
  await expect(page.getByText('SQS queue').first()).toBeVisible();
  await shot(page, '08-trace-job-graph', { target: page.locator('.react-flow').first() });

  // The topic fan-out's trace: the publishing job, the queue it reached through the topic, the received job.
  await page.goto(`/warp/trace/${snsSentJob.traceId}`);
  await expect(page.getByText('SNS order-events → SQS fulfilment-order-events', { exact: true }).first()).toBeVisible();
  await shot(page, '17-trace-topic-waterfall', { fullPage: true });

  // === 09–10 Issues ===
  await page.goto('/warp/issues');
  await page.getByRole('button', { name: 'Bridge', exact: true }).click();
  // One issue per queue for every unknown type name (#531): the row names the queue, the type name is in its samples.
  const issue = page.locator('tr', { hasText: 'UnmappableMessage' }).filter({ hasText: '/supplier-stock' });
  await expect(issue).toBeVisible();
  await shot(page, '09-issues-bridge');
  await issue.getByRole('link').first().click();
  await expect(page).toHaveURL(/\/issues\//);
  await shot(page, '10-issue-unmappable', { fullPage: true });

  // === 11 Topology ===
  await page.goto('/warp/topology?range=1h');
  await expect(page.getByText('sqs:fulfilment', { exact: true }).first()).toBeVisible({ timeout: 60_000 });
  await shot(page, '11-topology');

  // The same graph zoomed on the bridge part: queue entries on the left, the send target on the right.
  const entry = (await page.getByText('sqs:fulfilment', { exact: true }).first().boundingBox())!;
  const target = (await page.getByText('sqs:supplier-stock', { exact: true }).first().boundingBox())!;
  await page.mouse.move(entry.x + 220, (entry.y + target.y) / 2);
  await page.mouse.wheel(0, -120);
  await sleep(500);

  await shot(page, '11b-topology-bridge-detail');

  // === 12 Where Bridges sits in the nav ===
  await page.goto('/warp/bridges');
  await page.getByRole('button', { name: '1 h' }).click();
  await page.getByRole('navigation').getByRole('button', { name: /Traffic/ }).click();
  await expect(page.getByRole('menuitem', { name: /Bridges/ })).toBeVisible();
  await shot(page, '12-nav-bridges');
});
