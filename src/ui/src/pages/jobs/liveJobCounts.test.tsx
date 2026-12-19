import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { Profiler } from 'react';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import type { AxiosResponse, InternalAxiosRequestConfig } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { getDashboardStats } from '@/demo/data';
import { useDashboardStore } from '@/stores/dashboard';
import { resetJobCountsForTests, useJobCountsStore } from '@/stores/jobCounts';
import MainLayout from '@/layouts/MainLayout';
import JobListPage from './JobListPage';

// One shared live count per job state (stores/jobCounts): the status response and every unfiltered list response
// write it, the newest request wins, and the header badge, the Jobs sidebar and the list's "N total" all show it.
// Before, the sidebar showed the status response's count beside the list's own total (e.g. 2471 next to 1305).
//
// The clock is faked (Date only) so which request was sent first is set by the test, not by the machine's speed.

let statusCreated = 2471;
let enqueuedTotal = 1305;
let enqueuedRequests = 0;
let holdStatus = false;
let heldStatus: (() => void)[] = [];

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
  holdStatus = false;
  heldStatus = [];
  resetJobCountsForTests();
  useDashboardStore.setState({ stats: null, statsSentAt: null });

  const demo = createDemoAdapter(false);
  api.defaults.adapter = (config) => {
    const path = pathOf(config);
    if (path === '/status') {
      // What the server counted when the request reached it, not when the test releases the answer.
      const body = { ...getDashboardStats(), created: statusCreated };
      const answer = () => Promise.resolve({ data: body, status: 200, statusText: 'OK', headers: {}, config } as AxiosResponse);

      return holdStatus ? new Promise<AxiosResponse>((resolve) => heldStatus.push(() => void answer().then(resolve))) : answer();
    }

    if (path === '/jobs/enqueued') {
      enqueuedRequests++;
      const total = enqueuedTotal;

      return demo(config).then((x) => ({ ...x, data: { ...x.data, totalCount: total } }));
    }

    return demo(config);
  };
});

afterEach(() => {
  vi.useRealTimers();
  useDashboardStore.setState({ stats: null, statsSentAt: null });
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

async function releaseStatus() {
  const pending = heldStatus;
  heldStatus = [];
  await act(async () => {
    pending.forEach((x) => x());
    await Promise.resolve();
  });
}

describe('shared live job counts', () => {
  it('a list response updates the sidebar and the header badge', async () => {
    // The status answered earlier (sent at 500) with 2471; the page's own mount fetch of /status never answers.
    vi.setSystemTime(500);
    useDashboardStore.setState({ stats: { ...getDashboardStats(), created: 2471 } });
    holdStatus = true;
    vi.setSystemTime(1_000);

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

    vi.setSystemTime(2_000);
    statusCreated = 1310;
    enqueuedTotal = 1310;
    await act(() => useDashboardStore.getState().fetchStats());

    expect(await screen.findByText('1310 total')).toBeTruthy();
    await waitFor(() => expect(enqueuedRequests).toBe(2));
    // The refetch's own answer carries the same count, stamped newer: nothing sets off another one.
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 50));
    });
    expect(enqueuedRequests).toBe(2);
    expect(useJobCountsStore.getState().counts.enqueued?.count).toBe(1310);
  });

  it('an older status response does not overwrite a newer list count', async () => {
    holdStatus = true;
    // Sent at 1000, answered last.
    void useDashboardStore.getState().fetchStats();

    vi.setSystemTime(2_000);
    renderAt('/jobs/enqueued', false);
    expect(await screen.findByText('1305 total')).toBeTruthy();

    await releaseStatus();
    await waitFor(() => expect(useDashboardStore.getState().stats?.created).toBe(2471));

    expect(useJobCountsStore.getState().counts.enqueued).toEqual({ count: 1305, sentAt: 2_000 });
    expect(screen.getByText('1305 total')).toBeTruthy();
    expect(enqueuedRequests).toBe(1);
  });

  it('a list filtered by type does not write the shared count', async () => {
    renderAt('/jobs/failed?type=Acme.Orders.ProcessOrder', false);
    await screen.findByText(/ total$/);

    expect(useJobCountsStore.getState().counts.failed).toBeUndefined();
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

    // Newer than the rows, same Enqueued count, another Failed count: every entry is restamped, only Failed moves.
    vi.setSystemTime(2_000);
    act(() => {
      useDashboardStore.setState({ stats: { ...getDashboardStats(), created: 1305, failed: 999 } });
    });

    expect(useJobCountsStore.getState().counts.failed?.count).toBe(999);
    expect(useJobCountsStore.getState().counts.enqueued).toEqual({ count: 1305, sentAt: 2_000 });
    expect(commits).toBe(before);
    expect(enqueuedRequests).toBe(1);
  });
});
