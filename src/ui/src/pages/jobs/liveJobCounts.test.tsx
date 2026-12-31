import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { Profiler } from 'react';
import { Link, MemoryRouter, Routes, Route } from 'react-router-dom';
import type { AxiosResponse, InternalAxiosRequestConfig } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { setTabVisibility } from '@/lib/visibility.testUtils';
import { getDashboardStats } from '@/demo/data';
import { useDashboardStore } from '@/stores/dashboard';
import { resetJobCountsForTests, useJobCountsStore } from '@/stores/jobCounts';
import MainLayout from '@/layouts/MainLayout';
import JobListPage from './JobListPage';

// One shared live count per job state (stores/jobCounts): the status response and every unfiltered list response
// write it, the newest request wins, and the header badge, the Jobs sidebar and the list's "N total" all show it.
// Before, the sidebar showed the status response's count beside the list's own total (e.g. 2471 next to 1305).
//
// The clock is frozen (Date only): every request in these tests is sent in the same millisecond, so the order they
// were sent in, which decides, comes from the version each takes when sent (lib/countVersion), never from the clock.

let statusCreated = 2471;
let enqueuedTotal = 1305;
let enqueuedRequests = 0;
let failedRequests = 0;
let holdStatus = false;
let heldStatus: (() => void)[] = [];
let holdEnqueued = false;
let heldEnqueued: (() => void)[] = [];
let failNextEnqueued = false;
let failStatus = false;

function pathOf(config: InternalAxiosRequestConfig) {
  const raw = config.url ?? '';
  const base = (config.baseURL ?? '').replace(/\/$/, '');

  return raw.startsWith(base) ? raw.slice(base.length) : raw;
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] });
  vi.setSystemTime(1_000);
  statusCreated = 2471;
  enqueuedTotal = 1305;
  enqueuedRequests = 0;
  failedRequests = 0;
  holdStatus = false;
  heldStatus = [];
  holdEnqueued = false;
  heldEnqueued = [];
  failNextEnqueued = false;
  failStatus = false;
  resetJobCountsForTests();
  useDashboardStore.setState({ stats: null });

  const demo = createDemoAdapter(false);
  api.defaults.adapter = (config) => {
    const path = pathOf(config);
    if (path === '/status') {
      if (failStatus) {
        return Promise.reject({ response: { status: 500, statusText: 'Error', data: {}, headers: {}, config } });
      }

      // What the server counted when the request reached it, not when the test releases the answer.
      const body = { ...getDashboardStats(), created: statusCreated };
      const answer = () => Promise.resolve({ data: body, status: 200, statusText: 'OK', headers: {}, config } as AxiosResponse);

      return holdStatus ? new Promise<AxiosResponse>((resolve) => heldStatus.push(() => void answer().then(resolve))) : answer();
    }

    if (path === '/jobs/enqueued') {
      enqueuedRequests++;
      if (failNextEnqueued) {
        failNextEnqueued = false;

        return Promise.reject({ response: { status: 500, statusText: 'Error', data: {}, headers: {}, config } });
      }

      const total = enqueuedTotal;
      const answer = () => demo(config).then((x) => ({ ...x, data: { ...x.data, totalCount: total } }));

      return holdEnqueued ? new Promise<AxiosResponse>((resolve) => heldEnqueued.push(() => void answer().then(resolve))) : answer();
    }

    if (path === '/jobs/failed') {
      failedRequests++;
    }

    return demo(config);
  };
});

afterEach(() => {
  vi.useRealTimers();
  setTabVisibility('visible');
  useDashboardStore.setState({ stats: null });
  resetJobCountsForTests();
});

function renderAt(path: string, withLayout: boolean) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const routes = withLayout ? (
    <Route path="/" element={<MainLayout />}>
      <Route path="jobs/:state" element={<JobListPage />} />
    </Route>
  ) : (
    <Route path="/jobs/:state" element={<JobListPage />} />
  );

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>{routes}</Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

function sidebarBadge(label: string) {
  const link = within(screen.getByRole('complementary'))
    .getAllByRole('link')
    .find((x) => x.getAttribute('href') === `/jobs/${label.toLowerCase()}`);
  if (!link) {
    throw new Error(`no sidebar link for ${label}`);
  }

  return within(link).getByText((_, el) => el?.tagName === 'SPAN' && el.className.includes('rounded-full'));
}

async function release(pending: (() => void)[]) {
  await act(async () => {
    pending.forEach((x) => x());
    await Promise.resolve();
  });
}

async function releaseStatus() {
  const pending = heldStatus;
  heldStatus = [];
  await release(pending);
}

async function releaseEnqueued() {
  const pending = heldEnqueued;
  heldEnqueued = [];
  await release(pending);
}

/** Lets any fetch the last change set off go out (and the page settle), so "nothing more was asked" means something. */
async function settle() {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, 50));
  });
}

describe('shared live job counts', () => {
  it('a list response updates the sidebar and the header badge', async () => {
    // The status answered earlier with 2471; the layout's own mount fetch of /status never answers.
    useDashboardStore.setState({ stats: { ...getDashboardStats(), created: 2471 } });
    holdStatus = true;

    renderAt('/jobs/enqueued', true);

    expect(await screen.findByText('1305 total')).toBeTruthy();
    expect(sidebarBadge('Enqueued').textContent).toBe('1305');
    const banner = screen.getByRole('banner');
    expect(within(banner).getAllByText('1305').length).toBeGreaterThan(0);
    expect(within(banner).queryByText('2471')).toBeNull();
  });

  it('a newer status response updates the list total and fetches the page again, once', async () => {
    renderAt('/jobs/enqueued', false);
    expect(await screen.findByText('1305 total')).toBeTruthy();
    expect(enqueuedRequests).toBe(1);

    statusCreated = 1310;
    enqueuedTotal = 1310;
    await act(() => useDashboardStore.getState().fetchStats());

    expect(await screen.findByText('1310 total')).toBeTruthy();
    await waitFor(() => expect(enqueuedRequests).toBe(2));
    // The refetch's own answer carries the same count, versioned newer: nothing sets off another one.
    await settle();
    expect(enqueuedRequests).toBe(2);
    expect(useJobCountsStore.getState().counts.enqueued?.count).toBe(1310);
  });

  it('an older status response does not overwrite a newer list count', async () => {
    holdStatus = true;
    // Sent first (in the same millisecond as the list), answered last.
    void useDashboardStore.getState().fetchStats();

    renderAt('/jobs/enqueued', false);
    expect(await screen.findByText('1305 total')).toBeTruthy();

    await releaseStatus();
    await waitFor(() => expect(useDashboardStore.getState().stats?.created).toBe(2471));

    expect(useJobCountsStore.getState().counts.enqueued?.count).toBe(1305);
    expect(screen.getByText('1305 total')).toBeTruthy();
    expect(enqueuedRequests).toBe(1);
  });

  it('a list filtered by type does not write the shared count', async () => {
    renderAt('/jobs/failed?type=Acme.Orders.ProcessOrder', false);
    await screen.findByText(/ total$/);

    expect(useJobCountsStore.getState().counts.failed).toBeUndefined();
  });

  it('a list filtered by queue does not write the shared count', async () => {
    renderAt('/jobs/enqueued?queue=io', false);
    await screen.findByText(/ total$/);

    expect(useJobCountsStore.getState().counts.enqueued).toBeUndefined();
  });

  it('the unfiltered failed list does write it', async () => {
    renderAt('/jobs/failed', false);
    const total = await screen.findByText(/ total$/);

    expect(`${useJobCountsStore.getState().counts.failed?.count} total`).toBe(total.textContent);
  });

  it('with rows on screen, a status update that moves only another state does not re-render the list page', async () => {
    let commits = 0;
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={qc}>
        <MemoryRouter initialEntries={['/jobs/enqueued']}>
          <Routes>
            <Route
              path="/jobs/:state"
              element={(
                <Profiler id="list" onRender={() => { commits++; }}>
                  <JobListPage />
                </Profiler>
              )}
            />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>,
    );
    expect(await screen.findByText('1305 total')).toBeTruthy();
    await waitFor(() => expect(screen.getAllByRole('link').length).toBeGreaterThan(0));
    const before = commits;

    // Newer than the rows, same Enqueued count, another Failed count: every entry is versioned anew, only Failed moves.
    const rowsVersion = useJobCountsStore.getState().counts.enqueued!.version;
    act(() => {
      useDashboardStore.setState({ stats: { ...getDashboardStats(), created: 1305, failed: 999 } });
    });

    expect(useJobCountsStore.getState().counts.failed?.count).toBe(999);
    expect(useJobCountsStore.getState().counts.enqueued?.count).toBe(1305);
    expect(useJobCountsStore.getState().counts.enqueued!.version).toBeGreaterThan(rowsVersion);
    expect(commits).toBe(before);
    expect(enqueuedRequests).toBe(1);
  });

  it('requests sent in the same millisecond resolve in favour of the one sent later, whichever answers last', async () => {
    // The list is sent first and answers last (with the 1305 it counted); the status sent after it wins. (The other
    // order, a status sent first and answered last, is the test above.)
    holdEnqueued = true;
    renderAt('/jobs/enqueued', false);
    await waitFor(() => expect(enqueuedRequests).toBe(1));
    statusCreated = 1310;
    enqueuedTotal = 1310;
    await act(() => useDashboardStore.getState().fetchStats());
    holdEnqueued = false;
    await releaseEnqueued();

    expect(await screen.findByText('1310 total')).toBeTruthy();
    expect(useJobCountsStore.getState().counts.enqueued?.count).toBe(1310);
    // The rows came from the older request, so the page is fetched again, once.
    await waitFor(() => expect(enqueuedRequests).toBe(2));
    await settle();
    expect(enqueuedRequests).toBe(2);
    expect(screen.getByText('1310 total')).toBeTruthy();
  });

  it('a count-triggered refetch that failed is tried again at the next count change', async () => {
    renderAt('/jobs/enqueued', false);
    expect(await screen.findByText('1305 total')).toBeTruthy();

    failNextEnqueued = true;
    statusCreated = 1310;
    await act(() => useDashboardStore.getState().fetchStats());
    await waitFor(() => expect(enqueuedRequests).toBe(2));
    await settle();
    expect(enqueuedRequests).toBe(2);

    statusCreated = 1311;
    enqueuedTotal = 1311;
    await act(() => useDashboardStore.getState().fetchStats());

    await waitFor(() => expect(enqueuedRequests).toBe(3));
    expect(await screen.findByText('1311 total')).toBeTruthy();
  });

  it('switching to a cached page of another state behind the same status answer fetches it again', async () => {
    // Nothing goes stale by time here, so only the count can make the cached Failed page fetch again.
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } });
    render(
      <QueryClientProvider client={qc}>
        <MemoryRouter initialEntries={['/jobs/failed']}>
          <Link to="/jobs/failed">to failed</Link>
          <Link to="/jobs/enqueued">to enqueued</Link>
          <Routes>
            <Route path="/jobs/:state" element={<JobListPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>,
    );
    await screen.findByText(/ total$/);
    expect(failedRequests).toBe(1);
    const failedTotal = useJobCountsStore.getState().counts.failed!.count;

    act(() => screen.getByText('to enqueued').click());
    expect(await screen.findByText('1305 total')).toBeTruthy();

    // One status answer moves both states: Enqueued, on screen, is fetched again for it.
    enqueuedTotal = 1310;
    const status = { ...getDashboardStats(), created: 1310, failed: failedTotal + 1 };
    act(() => {
      useDashboardStore.setState({ stats: status });
    });
    await waitFor(() => expect(enqueuedRequests).toBe(2));

    // The cached Failed page is behind that same answer: it is fetched again too.
    act(() => screen.getByText('to failed').click());
    await waitFor(() => expect(failedRequests).toBe(2));
  });

  it('a hidden tab fetches nothing for a count change, and the page once when it is shown again', async () => {
    renderAt('/jobs/enqueued', false);
    expect(await screen.findByText('1305 total')).toBeTruthy();

    act(() => setTabVisibility('hidden'));
    statusCreated = 1310;
    enqueuedTotal = 1310;
    await act(() => useDashboardStore.getState().fetchStats());
    await settle();
    expect(enqueuedRequests).toBe(1);

    act(() => setTabVisibility('visible'));
    await waitFor(() => expect(enqueuedRequests).toBe(2));
    await settle();
    expect(enqueuedRequests).toBe(2);
  });

  it.each([
    ['still pending', () => { holdStatus = true; }],
    ['failed', () => { failStatus = true; }],
  ])('a list that answers while the status is %s sets the sidebar and the header badge', async (_, status) => {
    status();
    renderAt('/jobs/enqueued', true);

    expect(await screen.findByText('1305 total')).toBeTruthy();
    expect(useDashboardStore.getState().stats).toBeNull();
    await waitFor(() => expect(sidebarBadge('Enqueued').textContent).toBe('1305'));
    expect(within(screen.getByRole('banner')).getAllByText('1305').length).toBeGreaterThan(0);
  });
});
