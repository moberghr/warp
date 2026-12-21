import { describe, it, expect, beforeAll, afterEach } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { TooltipProvider } from '@/components/ui/tooltip';
import { getDashboardStats } from '@/demo/data';
import { useDashboardStore } from '@/stores/dashboard';
import JobListPage from './JobListPage';

// Completed and Deleted rows expire, so the list's "N total" runs below the sidebar's all-time badge. An info icon
// beside the total says why; no other state gets one.
beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

afterEach(() => {
  useDashboardStore.setState({ stats: null });
});

const dashboardStats = getDashboardStats();

function renderList(state: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <TooltipProvider delay={0}>
        <MemoryRouter initialEntries={[`/jobs/${state}`]}>
          <Routes>
            <Route path="/jobs/:state" element={<JobListPage />} />
          </Routes>
        </MemoryRouter>
      </TooltipProvider>
    </QueryClientProvider>,
  );
}

const ICON = 'Why this total is smaller than the sidebar count';

describe('job list retention hint', () => {
  it.each([
    ['completed', 'completed jobs still stored'],
    ['deleted', 'deleted jobs still stored'],
  ])('puts an info icon beside the %s total, and its tooltip says why', async (state, text) => {
    renderList(state);

    expect(await screen.findByText(/^\d+ total$/)).toBeTruthy();
    const icon = screen.getByRole('button', { name: ICON });

    fireEvent.focus(icon);

    expect((await screen.findByText(new RegExp(text))).textContent).toContain('JobExpirationTimeout');
  });

  it.each(['failed', 'enqueued', 'scheduled'])('gives the %s list no icon', async (state) => {
    renderList(state);

    expect(await screen.findByText(/^\d+ total$/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: ICON })).toBeNull();
  });

  it('puts an info icon beside the processing total saying why it can exceed the worker count', async () => {
    renderList('processing');

    expect(await screen.findByText(/^\d+ total$/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: ICON })).toBeNull();
    const icon = screen.getByRole('button', { name: 'Why this total can be higher than the number of workers' });

    fireEvent.focus(icon);

    expect((await screen.findByText(/stays Processing until its worker group writes/)).textContent).toContain('CompletionFlushInterval');
  });

  // #560: beside the Processing total, the servers' own count of running handlers, which cannot pass the workers.
  it('shows the running jobs the servers reported beside the processing total', async () => {
    useDashboardStore.setState({ stats: { ...dashboardStats, processing: 12, runningJobs: 3 } });
    renderList('processing');

    expect(await screen.findByText('· 3 running')).toBeTruthy();
    const icon = screen.getByRole('button', { name: 'Why this total can be higher than the number of workers' });

    fireEvent.focus(icon);

    expect((await screen.findByText(/stays Processing until its worker group writes/)).textContent).toContain('HealthCheckInterval');
  });

  it.each([null, undefined])('shows no running count while no server reports one (%s)', async (runningJobs) => {
    useDashboardStore.setState({ stats: { ...dashboardStats, runningJobs } });
    renderList('processing');

    expect(await screen.findByText(/^\d+ total$/)).toBeTruthy();
    expect(screen.queryByText(/running$/)).toBeNull();
  });

  it('shows no running count beside another state', async () => {
    useDashboardStore.setState({ stats: { ...dashboardStats, runningJobs: 3 } });
    renderList('failed');

    expect(await screen.findByText(/^\d+ total$/)).toBeTruthy();
    expect(screen.queryByText(/running$/)).toBeNull();
  });
});
