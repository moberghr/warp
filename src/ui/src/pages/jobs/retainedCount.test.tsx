import { describe, it, expect, beforeAll, beforeEach } from 'vitest';
import { act, render, screen, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { getDashboardStats } from '@/demo/data';
import { useDashboardStore } from '@/stores/dashboard';
import MainLayout from '@/layouts/MainLayout';
import JobListPage from './JobListPage';

// The Completed and Deleted lists count rows still retained; their rows expire after JobExpirationTimeout, so the
// header puts the all-time outcome counter beside the count and the sidebar badges say what they count.
beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

beforeEach(() => {
  useDashboardStore.setState({ stats: getDashboardStats() });
});

function renderList(path: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/jobs/:state" element={<JobListPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('job list count', () => {
  it('shows the completed list as retained beside the succeeded counter', async () => {
    renderList('/jobs/completed');

    const summary = await screen.findByTestId('retained-summary');
    expect(summary.textContent).toBe('15,692 retained · 1,248,305 succeeded all time');
    expect(summary.getAttribute('title')).toContain('JobExpirationTimeout');
    expect(within(summary).getByRole('link').getAttribute('href')).toBe('/counters/job-outcomes');
  });

  it('shows the deleted list as retained beside the deleted counter', async () => {
    renderList('/jobs/deleted');

    const summary = await screen.findByTestId('retained-summary');
    expect(summary.textContent).toMatch(/^[\d,]+ retained · 4,817 deleted all time$/);
  });

  it('follows a new status snapshot without refetching the list', async () => {
    renderList('/jobs/completed');
    await screen.findByTestId('retained-summary');

    act(() => {
      useDashboardStore.setState({ stats: { ...getDashboardStats(), totalSucceeded: 1248306 } });
    });

    expect(screen.getByTestId('retained-summary').textContent).toContain('1,248,306 succeeded all time');
  });

  it('keeps the failed list on its plain total, since failed jobs never expire', async () => {
    renderList('/jobs/failed');

    expect(await screen.findByText(/^\d+ total$/)).toBeTruthy();
    expect(screen.queryByTestId('retained-summary')).toBeNull();
  });
});

describe('jobs sidebar badges', () => {
  it('say that Completed and Deleted count retained jobs, and leave the others alone', async () => {
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={qc}>
        <MemoryRouter initialEntries={['/jobs/enqueued']}>
          <Routes>
            <Route path="/" element={<MainLayout />}>
              <Route path="jobs/:state" element={<div>jobs-stub</div>} />
            </Route>
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>,
    );

    const badge = (name: RegExp) => within(screen.getByRole('link', { name })).getByText(/^\d+$/);

    expect((await screen.findAllByRole('link', { name: /^Completed/ })).length).toBeGreaterThan(0);
    expect(badge(/^Completed/).getAttribute('title')).toBe(
      'Completed jobs still retained. Completed and deleted jobs are removed once their retention period (JobExpirationTimeout) ends.',
    );
    expect(badge(/^Deleted/).getAttribute('title')).toContain('Deleted jobs still retained.');
    expect(badge(/^Failed/).getAttribute('title')).toBeNull();
  });
});
