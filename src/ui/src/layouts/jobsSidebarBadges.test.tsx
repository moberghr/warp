import { describe, it, expect, beforeAll, beforeEach, vi } from 'vitest';
import { act, render, screen, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { getDashboardStats } from '@/demo/data';
import { useDashboardStore } from '@/stores/dashboard';
import type { DashboardStatistics } from '@/types';
import MainLayout from './MainLayout';

// The Completed and Deleted rows expire after JobExpirationTimeout, so their sidebar badges show the all-time
// outcome counter instead, with the exact number and the retained count in the tooltip.
const getStatus = vi.hoisted(() => vi.fn());
vi.mock('@/api', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/api')>()), getStatus: () => getStatus() }));

beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

beforeEach(() => {
  // The layout fetches /status on mount; answer it with the demo snapshot.
  getStatus.mockReset();
  getStatus.mockImplementation(() => Promise.resolve(getDashboardStats()));
  useDashboardStore.setState({ stats: getDashboardStats() });
});

function renderLayout() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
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
}

// The Jobs sidebar's own links (inside its aside), not the top nav's links to the same pages.
function sidebarBadge(label: string) {
  const link = within(screen.getByRole('complementary'))
    .getAllByRole('link')
    .find((x) => x.getAttribute('href') === `/jobs/${label.toLowerCase()}`);
  if (!link) {
    throw new Error(`no sidebar link for ${label}`);
  }

  return within(link).getByText((_, el) => el?.tagName === 'SPAN' && el.className.includes('rounded-full'));
}

describe('jobs sidebar badges', () => {
  it('show the all-time counters on Completed and Deleted, and row counts everywhere else', async () => {
    renderLayout();
    await screen.findAllByRole('link', { name: /^Completed/ });

    expect(sidebarBadge('Completed').textContent).toBe('1.2M');
    expect(sidebarBadge('Completed').getAttribute('title')).toContain('All time: 1,248,305 successful runs');
    expect(sidebarBadge('Completed').getAttribute('title')).toContain('Still retained: 15,692 completed jobs.');
    expect(sidebarBadge('Deleted').textContent).toBe('4.8K');
    expect(sidebarBadge('Deleted').getAttribute('title')).toContain('All time: 4,817 deletions. Still retained: 62 deleted jobs.');

    expect(sidebarBadge('Failed').textContent).toBe('47');
    expect(sidebarBadge('Failed').getAttribute('title')).toBeNull();
    expect(sidebarBadge('Enqueued').textContent).toBe('23');
  });

  it('leave the top nav Jobs badges on enqueued and failed', async () => {
    renderLayout();
    await screen.findAllByRole('link', { name: /^Completed/ });

    const banner = screen.getByRole('banner');
    expect(within(banner).queryByText('1.2M')).toBeNull();
    expect(within(banner).getAllByText('23').length).toBeGreaterThan(0);
    expect(within(banner).getAllByText('47').length).toBeGreaterThan(0);
  });

  it('follow a status snapshot pushed over SignalR (written straight to the store)', async () => {
    renderLayout();
    await screen.findAllByRole('link', { name: /^Completed/ });

    act(() => {
      useDashboardStore.setState({ stats: { ...getDashboardStats(), totalSucceeded: 2_500_000 } });
    });

    expect(sidebarBadge('Completed').textContent).toBe('2.5M');
  });

  it('follow the /status poll', async () => {
    renderLayout();
    await screen.findAllByRole('link', { name: /^Completed/ });
    getStatus.mockResolvedValueOnce({ ...getDashboardStats(), totalDeleted: 12_345 } satisfies DashboardStatistics);

    await act(() => useDashboardStore.getState().fetchStats());

    expect(sidebarBadge('Deleted').textContent).toBe('12.3K');
  });
});
