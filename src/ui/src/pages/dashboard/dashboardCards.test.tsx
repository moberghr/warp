import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Outlet, Route, Routes, matchRoutes } from 'react-router-dom';
import { appRoutes } from '@/appRoutes';
import { resetLivenessForTests } from '@/lib/liveness';
import { queryKeys } from '@/lib/queryClient';
import type { ServerModel, WarpAddonsInfo } from '@/types';
import type { ApplicationSummaryModel } from '@/types/applications';
import { ErrorGroupKind, ErrorGroupStatus, ErrorSource, type ErrorGroupSummary } from '@/types/issues';
import { SloKind, SloState, type SloObjective } from '@/types/slo';
import { HealthCard } from './HealthCard';
import { OpenIssuesCard } from './OpenIssuesCard';
import DashboardPage from './DashboardPage';

// The dashboard's two "what is wrong right now" cards, against a mocked API: what each shows when
// there is something to say, the calm line when there is not, and that a failed read stays inside
// the card that made it.
const getIssues = vi.hoisted(() => vi.fn());
const getSlos = vi.hoisted(() => vi.fn());
const getApplications = vi.hoisted(() => vi.fn());
const getServers = vi.hoisted(() => vi.fn());
vi.mock('@/api', () => ({
  getIssues: (params: unknown) => getIssues(params),
  getSlos: () => getSlos(),
  getApplications: () => getApplications(),
  getServers: () => getServers(),
  getStatsHistory: () => new Promise(() => {}),
}));

function issue(fingerprint: string, patch: Partial<ErrorGroupSummary> = {}): ErrorGroupSummary {
  return {
    fingerprint,
    source: ErrorSource.Job,
    kind: ErrorGroupKind.Exception,
    exceptionType: 'System.InvalidOperationException',
    title: `title of ${fingerprint}`,
    culprit: 'Handler.HandleAsync',
    statusCode: null,
    application: 'orders-api',
    firstSeenAt: '2026-12-01T00:00:00Z',
    lastSeenAt: new Date(Date.now() - 90_000).toISOString(),
    count: 4212,
    status: ErrorGroupStatus.Unresolved,
    isNew: false,
    isRegressed: false,
    ...patch,
  };
}

function slo(id: number, name: string, state: SloState, patch: Partial<SloObjective> = {}): SloObjective {
  return {
    id,
    name,
    kind: SloKind.SuccessRate,
    dimension: '*',
    application: null,
    targetValue: 0.99,
    percentile: null,
    windowSeconds: 3600,
    enabled: true,
    evaluated: true,
    attainment: 0.9,
    budgetRemaining: -0.4,
    burnRateShort: 3,
    burnRateLong: 2,
    state,
    acknowledgedUntil: null,
    lastEvaluatedAt: '2026-12-03T12:00:00Z',
    ...patch,
  };
}

function app(name: string, live: number, total: number): ApplicationSummaryModel {
  return {
    name,
    instanceCount: total,
    liveInstanceCount: live,
    totalCpuUsagePercent: null,
    totalMemoryWorkingSetBytes: null,
    versions: [],
    environments: [],
  };
}

/** A frontend only: client events under the name, no process reporting it (§8.27). */
function frontend(name: string): ApplicationSummaryModel {
  return {
    ...app(name, 0, 0),
    client: {
      name,
      lastEventAt: '2026-12-01T00:00:00Z',
      isLive: false,
      liveWindowSeconds: 300,
      countWindowSeconds: 3600,
      eventCount: 0,
      errorCount: 0,
      countsAreCapped: false,
      releases: [],
    },
  };
}

function server(serverName: string, silentForMs: number, pausedAt: string | null = null, application: string | null = null): ServerModel {
  return {
    id: `id-${serverName}`,
    serverName,
    application,
    startedTime: '2026-12-01T00:00:00Z',
    lastHeartbeatTime: new Date(Date.now() - silentForMs).toISOString(),
    serviceCount: 0,
    cpuUsagePercent: null,
    memoryWorkingSetBytes: null,
    pausedAt,
    workers: [],
  };
}

function notFound() {
  return Object.assign(new Error('Request failed with status code 404'), { response: { status: 404 } });
}

function newQueryClient() {
  return new QueryClient({ defaultOptions: { queries: { retry: false } } });
}

/** One poll of a key, as its refetchInterval would run it; a failure stays in the query, as it does live. */
async function poll(qc: QueryClient, queryKey: readonly unknown[]) {
  await act(() => qc.refetchQueries({ queryKey }));
}

// The cards sit under the layout's Outlet, which is where the addons probe result comes from.
function renderCard(card: React.ReactNode, addons: Partial<WarpAddonsInfo> | null = null, qc = newQueryClient()) {
  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={['/']}>
        <Routes>
          <Route element={<Outlet context={{ addons }} />}>
            <Route path="/" element={card} />
          </Route>
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

function hrefs(): string[] {
  return screen.getAllByRole('link').map((x) => x.getAttribute('href') ?? '');
}

beforeEach(() => {
  getIssues.mockReset();
  getSlos.mockReset();
  getApplications.mockReset();
  getServers.mockReset();
  // A cluster whose servers all name an application, unless a test says otherwise.
  getServers.mockResolvedValue([]);
});

afterEach(() => resetLivenessForTests());

describe('OpenIssuesCard', () => {
  it('lists the open issues with their type, title, count and marks, each linking to its detail page', async () => {
    getIssues.mockResolvedValue({
      items: [
        issue('job-nullref', { exceptionType: 'System.NullReferenceException', title: 'Object reference not set' }),
        issue('adapter-502', { isRegressed: true, source: ErrorSource.Adapter, count: 318 }),
        issue('client-typeerror', { isNew: true, source: ErrorSource.Client }),
      ],
      total: 12,
    });

    renderCard(<OpenIssuesCard />);

    const row = (await screen.findByText('System.NullReferenceException')).closest('a')!;
    expect(row.getAttribute('href')).toBe('/issues/job-nullref');
    expect(row.textContent).toContain('Object reference not set');
    expect(row.textContent).toContain('4,212 events');
    expect(row.textContent).toContain('orders-api');
    expect(within(row).getByText('job')).toBeTruthy();

    expect(screen.getByText('regressed')).toBeTruthy();
    expect(screen.getByText('new')).toBeTruthy();
    // The header counts every open issue, not just the rows that fit.
    expect(screen.getByText('12')).toBeTruthy();
  });

  it('counts a single occurrence as one event', async () => {
    getIssues.mockResolvedValue({ items: [issue('once', { count: 1 })], total: 1 });

    renderCard(<OpenIssuesCard />);

    const row = (await screen.findByText('title of once')).closest('a')!;
    expect(row.textContent).toContain('1 event');
    expect(row.textContent).not.toContain('1 events');
  });

  it('asks for the newest five unresolved exception groups, once', async () => {
    getIssues.mockResolvedValue({ items: [], total: 0 });

    renderCard(<OpenIssuesCard />);
    await screen.findByText('No open issues');

    expect(getIssues).toHaveBeenCalledTimes(1);
    expect(getIssues).toHaveBeenCalledWith({ status: ErrorGroupStatus.Unresolved, kind: ErrorGroupKind.Exception, pageSize: 5 });
  });

  it('links every row and the card itself to routes the app has', async () => {
    getIssues.mockResolvedValue({ items: [issue('a/b c')], total: 1 });

    renderCard(<OpenIssuesCard />);
    await screen.findByText('title of a/b c');

    expect(hrefs()).toEqual(['/issues', '/issues/a%2Fb%20c']);
    expect(matchRoutes(appRoutes, '/issues')?.[0].route.path).toBe('/issues');
    expect(matchRoutes(appRoutes, '/issues/a%2Fb%20c')?.[0].route.path).toBe('/issues/:fingerprint');
  });

  it('says so calmly when nothing is open, and shows no count', async () => {
    getIssues.mockResolvedValue({ items: [], total: 0 });

    renderCard(<OpenIssuesCard />);

    expect(await screen.findByText('No open issues')).toBeTruthy();
    expect(screen.queryByText('0')).toBeNull();
    expect(screen.getByRole('link', { name: 'View all issues' }).getAttribute('href')).toBe('/issues');
  });

  it('holds its place while loading', () => {
    getIssues.mockReturnValue(new Promise(() => {}));

    renderCard(<OpenIssuesCard />);

    expect(screen.getByText('Loading...')).toBeTruthy();
    expect(screen.queryByText('No open issues')).toBeNull();
  });

  it('keeps a failed read inside the card, and does not call it "no open issues"', async () => {
    getIssues.mockRejectedValue(new Error('boom'));

    renderCard(<OpenIssuesCard />);

    expect(await screen.findByText('Unable to load issues')).toBeTruthy();
    expect(screen.queryByText('No open issues')).toBeNull();
    expect(screen.getByRole('link', { name: 'View all issues' })).toBeTruthy();
  });

  it('withdraws "no open issues" when a later poll fails', async () => {
    const qc = newQueryClient();
    getIssues.mockResolvedValueOnce({ items: [], total: 0 }).mockRejectedValue(new Error('boom'));

    renderCard(<OpenIssuesCard />, null, qc);
    await screen.findByText('No open issues');

    await poll(qc, queryKeys.openIssues);

    expect(await screen.findByText('Unable to load issues')).toBeTruthy();
    expect(screen.queryByText('No open issues')).toBeNull();
  });

  it('keeps the rows of the last read when a later poll fails, marked as the last read', async () => {
    const qc = newQueryClient();
    getIssues.mockResolvedValueOnce({ items: [issue('job-nullref', { title: 'Object reference not set' })], total: 1 }).mockRejectedValue(new Error('boom'));

    renderCard(<OpenIssuesCard />, null, qc);
    await screen.findByText('Object reference not set');
    expect(screen.queryByText('Unable to refresh: showing the last read')).toBeNull();

    await poll(qc, queryKeys.openIssues);

    expect(await screen.findByText('Unable to refresh: showing the last read')).toBeTruthy();
    expect(screen.getByText('Object reference not set')).toBeTruthy();
  });
});

describe('HealthCard', () => {
  it('is two calm lines when every instance is live and nothing is burning', async () => {
    getApplications.mockResolvedValue([app('orders-api', 2, 2), app('checkout-worker', 3, 3)]);
    getSlos.mockResolvedValue({ items: [slo(1, 'Order success', SloState.Healthy), slo(2, 'Acked', SloState.Acknowledged)] });

    renderCard(<HealthCard />, { slo: true });

    expect(await screen.findByText('All instances live')).toBeTruthy();
    expect(screen.getByText('2 applications')).toBeTruthy();
    expect(await screen.findByText('Nothing burning or breached')).toBeTruthy();
    expect(screen.getByText('2 objectives')).toBeTruthy();
    expect(hrefs()).toEqual(['/applications', '/slo']);
  });

  it('names an application that has stopped checking in and links to it', async () => {
    getApplications.mockResolvedValue([app('checkout-worker', 3, 3), app('orders-api', 1, 2)]);

    renderCard(<HealthCard />);

    const row = (await screen.findByText('orders-api')).closest('a')!;
    expect(row.textContent).toContain('1/2 live');
    // URL-safe base64 of the name, as the Applications roster links it.
    expect(row.getAttribute('href')).toBe('/applications/b3JkZXJzLWFwaQ');
    expect(matchRoutes(appRoutes, row.getAttribute('href')!)?.[0].route.path).toBe('/applications/:id');
    expect(screen.queryByText('checkout-worker')).toBeNull();
    expect(screen.queryByText('All instances live')).toBeNull();
  });

  it('names burning and breached objectives, breached first, and links to each', async () => {
    getApplications.mockResolvedValue([app('orders-api', 1, 1)]);
    getSlos.mockResolvedValue({
      items: [
        slo(1, 'Healthy one', SloState.Healthy),
        slo(2, 'Burning one', SloState.Warning, { budgetRemaining: 0.2 }),
        slo(3, 'Breached one', SloState.Breaching, { budgetRemaining: -0.4 }),
        slo(4, 'Disabled one', SloState.Breaching, { enabled: false }),
      ],
    });

    renderCard(<HealthCard />, { slo: true });

    const breached = (await screen.findByText('Breached one')).closest('a')!;
    expect(breached.getAttribute('href')).toBe('/slo/3');
    expect(breached.textContent).toContain('Breaching');
    expect(breached.textContent).toContain('budget -40%');
    expect(screen.getByText('Burning one').closest('a')!.textContent).toContain('Warning');
    expect(hrefs().filter((x) => x.startsWith('/slo/'))).toEqual(['/slo/3', '/slo/2']);
    expect(screen.queryByText('Healthy one')).toBeNull();
    expect(screen.queryByText('Disabled one')).toBeNull();
    expect(matchRoutes(appRoutes, '/slo/3')?.[0].route.path).toBe('/slo/:id');
  });

  it('says how many objectives are measuring nothing instead of calling them healthy', async () => {
    getApplications.mockResolvedValue([app('orders-api', 1, 1)]);
    getSlos.mockResolvedValue({ items: [slo(1, 'Fine', SloState.Healthy), slo(2, 'Typo queue', SloState.NoData)] });

    renderCard(<HealthCard />, { slo: true });

    expect(await screen.findByText('2 objectives, 1 with no data')).toBeTruthy();
  });

  it('folds the rest into a link when more are unhealthy than the card lists', async () => {
    getApplications.mockResolvedValue(Array.from({ length: 6 }, (_, i) => app(`app-${i}`, 0, 1)));

    renderCard(<HealthCard />);

    await screen.findByText('app-0');
    expect(screen.queryByText('app-4')).toBeNull();
    expect(screen.getByRole('link', { name: '+2 more' }).getAttribute('href')).toBe('/applications');
  });

  it('shows no SLO section and makes no SLO request when the addon is off or not known yet', async () => {
    getApplications.mockResolvedValue([app('orders-api', 1, 1)]);

    const off = renderCard(<HealthCard />, { slo: false });
    await screen.findByText('All instances live');
    expect(screen.queryByText('SLOs')).toBeNull();
    off.unmount();

    renderCard(<HealthCard />, null);
    await screen.findByText('All instances live');
    expect(screen.queryByText('SLOs')).toBeNull();
    expect(getSlos).not.toHaveBeenCalled();
  });

  it('hides the SLO section when the endpoint answers 404, like the nav item', async () => {
    getApplications.mockResolvedValue([app('orders-api', 1, 1)]);
    getSlos.mockRejectedValue(notFound());

    renderCard(<HealthCard />, { slo: true });

    await screen.findByText('All instances live');
    await waitFor(() => expect(screen.queryByText('SLOs')).toBeNull());
  });

  it('says an SLO read failed rather than implying nothing is burning', async () => {
    getApplications.mockResolvedValue([app('orders-api', 1, 1)]);
    getSlos.mockRejectedValue(new Error('boom'));

    renderCard(<HealthCard />, { slo: true });

    expect(await screen.findByText('Unable to load SLOs')).toBeTruthy();
    expect(screen.queryByText('Nothing burning or breached')).toBeNull();
    // The other section is unaffected.
    expect(await screen.findByText('All instances live')).toBeTruthy();
  });

  it('says an applications read failed rather than "all instances live"', async () => {
    getApplications.mockRejectedValue(new Error('boom'));

    renderCard(<HealthCard />);

    expect(await screen.findByText('Unable to load applications')).toBeTruthy();
    expect(screen.queryByText('All instances live')).toBeNull();
    expect(getServers).not.toHaveBeenCalled();
  });

  it('falls back to the flat server list when no application is named', async () => {
    getApplications.mockResolvedValue([]);
    getServers.mockResolvedValue([server('web-1', 1_000), server('web-2', 2_000)]);

    renderCard(<HealthCard />);

    expect(await screen.findByText('All servers checking in')).toBeTruthy();
    expect(screen.getByText('2 servers')).toBeTruthy();
    expect(screen.queryByText('Applications')).toBeNull();
  });

  it('does not count a frontend as an application, and still says no server is connected', async () => {
    getApplications.mockResolvedValue([frontend('admin-web')]);
    getServers.mockResolvedValue([]);

    renderCard(<HealthCard />);

    expect(await screen.findByText('No servers connected')).toBeTruthy();
    expect(screen.queryByText('admin-web')).toBeNull();
    expect(screen.queryByText('All instances live')).toBeNull();
  });

  it('counts only the server applications beside a frontend', async () => {
    getApplications.mockResolvedValue([frontend('admin-web'), app('orders-api', 2, 2)]);

    renderCard(<HealthCard />);

    expect(await screen.findByText('All instances live')).toBeTruthy();
    expect(screen.getByText('1 application')).toBeTruthy();
    expect(screen.queryByText('admin-web')).toBeNull();
  });

  it('names a server that has gone silent, and leaves a paused one alone', async () => {
    getApplications.mockResolvedValue([]);
    getServers.mockResolvedValue([
      server('web-1', 1_000),
      server('web-2', 10 * 60_000),
      server('web-3', 10 * 60_000, '2026-12-03T11:00:00Z'),
    ]);

    renderCard(<HealthCard />);

    const row = (await screen.findByText('web-2')).closest('a')!;
    expect(row.getAttribute('href')).toBe('/servers/id-web-2');
    expect(row.textContent).toContain('last seen');
    expect(matchRoutes(appRoutes, '/servers/id-web-2')?.[0].route.path).toBe('/servers/:id');
    expect(screen.queryByText('web-1')).toBeNull();
    expect(screen.queryByText('web-3')).toBeNull();
  });

  it('does not call an empty cluster healthy', async () => {
    getApplications.mockResolvedValue([]);
    getServers.mockResolvedValue([]);

    renderCard(<HealthCard />);

    expect(await screen.findByText('No servers connected')).toBeTruthy();
    expect(screen.queryByText('All servers checking in')).toBeNull();
  });

  it('keeps judging the servers when a poll fails after an empty roster, never "all instances live"', async () => {
    const qc = newQueryClient();
    getApplications.mockResolvedValueOnce([]).mockRejectedValue(new Error('boom'));
    getServers.mockResolvedValueOnce([server('web-1', 1_000), server('web-2', 10 * 60_000)])
      .mockResolvedValue([server('web-1', 1_000), server('web-2', 10 * 60_000), server('web-3', 10 * 60_000)]);

    renderCard(<HealthCard />, null, qc);
    await screen.findByText('web-2');

    await poll(qc, queryKeys.applications);
    expect(qc.getQueryState(queryKeys.applications)?.status).toBe('error');
    // The next server poll lands after the failed one, so seeing it proves the failure has rendered
    // and the servers section is still the one being judged.
    await poll(qc, queryKeys.serverList);

    expect(await screen.findByText('web-3')).toBeTruthy();
    expect(screen.queryByText('All instances live')).toBeNull();
    expect(screen.queryByText('0 applications')).toBeNull();
  });

  it('withdraws "all instances live" when a later poll fails', async () => {
    const qc = newQueryClient();
    getApplications.mockResolvedValueOnce([app('orders-api', 2, 2)]).mockRejectedValue(new Error('boom'));

    renderCard(<HealthCard />, null, qc);
    await screen.findByText('All instances live');

    await poll(qc, queryKeys.applications);

    expect(await screen.findByText('Unable to load applications')).toBeTruthy();
    expect(screen.queryByText('All instances live')).toBeNull();
  });

  it('keeps the rows of the last read when a later poll fails, marked as the last read', async () => {
    const qc = newQueryClient();
    getApplications.mockResolvedValueOnce([app('orders-api', 1, 2)]).mockRejectedValue(new Error('boom'));

    renderCard(<HealthCard />, null, qc);
    await screen.findByText('orders-api');
    expect(screen.queryByText('Unable to refresh: showing the last read')).toBeNull();

    await poll(qc, queryKeys.applications);

    expect(await screen.findByText('Unable to refresh: showing the last read')).toBeTruthy();
    expect(screen.getByText('orders-api').closest('a')!.textContent).toContain('1/2 live');
  });

  it('withdraws "nothing burning" when a later SLO poll fails', async () => {
    const qc = newQueryClient();
    getApplications.mockResolvedValue([app('orders-api', 1, 1)]);
    getSlos.mockResolvedValueOnce({ items: [slo(1, 'Fine', SloState.Healthy)] }).mockRejectedValue(new Error('boom'));

    renderCard(<HealthCard />, { slo: true }, qc);
    await screen.findByText('Nothing burning or breached');

    await poll(qc, queryKeys.slos);

    expect(await screen.findByText('Unable to load SLOs')).toBeTruthy();
    expect(screen.queryByText('Nothing burning or breached')).toBeNull();
  });

  it('also judges the servers that name no application when applications are named', async () => {
    getApplications.mockResolvedValue([app('orders-api', 2, 2)]);
    getServers.mockResolvedValue([
      server('orders-1', 10 * 60_000, null, 'orders-api'),
      server('batch-1', 1_000),
      server('batch-2', 10 * 60_000),
    ]);

    renderCard(<HealthCard />);

    const row = (await screen.findByText('batch-2')).closest('a')!;
    expect(row.getAttribute('href')).toBe('/servers/id-batch-2');
    expect(screen.getByText('Servers without an application')).toBeTruthy();
    expect(screen.getByText('All instances live')).toBeTruthy();
    // A named server is the roster's to judge, not this section's.
    expect(screen.queryByText('orders-1')).toBeNull();
    expect(screen.queryByText('batch-1')).toBeNull();
  });

  it('says the servers outside every application check in, and shows no such section when there are none', async () => {
    getApplications.mockResolvedValue([app('orders-api', 2, 2)]);
    getServers.mockResolvedValue([server('batch-1', 1_000), server('orders-1', 1_000, null, 'orders-api')]);

    const mixed = renderCard(<HealthCard />);
    expect(await screen.findByText('All servers checking in')).toBeTruthy();
    expect(screen.getByText('1 server')).toBeTruthy();
    mixed.unmount();

    getServers.mockResolvedValue([server('orders-1', 1_000, null, 'orders-api')]);

    const qc = newQueryClient();
    renderCard(<HealthCard />, null, qc);
    await screen.findByText('All instances live');
    await waitFor(() => expect(qc.getQueryState(queryKeys.serverList)?.status).toBe('success'));
    expect(screen.queryByText('Servers without an application')).toBeNull();
  });

  it('says the server list failed when applications are named, since it cannot say none is silent', async () => {
    getApplications.mockResolvedValue([app('orders-api', 2, 2)]);
    getServers.mockRejectedValue(new Error('boom'));

    renderCard(<HealthCard />);

    expect(await screen.findByText('Unable to load servers')).toBeTruthy();
    expect(screen.getByText('Servers without an application')).toBeTruthy();
  });
});

describe('DashboardPage', () => {
  it('shows both cards before the statistics feed has ever answered', async () => {
    getIssues.mockResolvedValue({ items: [], total: 0 });
    getApplications.mockResolvedValue([app('orders-api', 1, 1)]);

    renderCard(<DashboardPage />);

    expect(screen.getByText('Connecting to Warp...')).toBeTruthy();
    expect(await screen.findByText('No open issues')).toBeTruthy();
    expect(await screen.findByText('All instances live')).toBeTruthy();
  });
});
