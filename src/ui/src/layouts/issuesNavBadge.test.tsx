import { describe, it, expect, beforeEach, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { getDashboardStats } from '@/demo/data';
import { useDashboardStore } from '@/stores/dashboard';
import MainLayout from './MainLayout';

// Issues sits on the bar beside Dashboard and Jobs and carries the open-issue count, so a new failure
// is visible from every page. Renders the real layout: a badge wired to the wrong prop, or an item
// left in its old group as well, is invisible to a test of the nav model alone.
const getStatus = vi.hoisted(() => vi.fn());
vi.mock('@/api', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/api')>()), getStatus: () => getStatus() }));

type IssuesAnswer = { status: number; data: unknown } | null;

// The demo backend, with the issues list optionally answered by the test and every request for it recorded.
function mockBackend(issues: IssuesAnswer = null) {
  const demo = createDemoAdapter(false);
  const listRequests: Record<string, unknown>[] = [];

  api.defaults.adapter = (config) => {
    if (config.url !== '/issues') {
      return demo(config);
    }

    listRequests.push({ ...(config.params as Record<string, unknown>) });
    if (issues === null) {
      return demo(config);
    }
    if (issues.status >= 400) {
      return Promise.reject(Object.assign(new Error('failed'), { response: { status: issues.status }, config }));
    }

    return Promise.resolve({ data: issues.data, status: 200, statusText: 'OK', headers: {}, config });
  };

  return listRequests;
}

beforeEach(() => {
  getStatus.mockReset();
  getStatus.mockImplementation(() => Promise.resolve(getDashboardStats()));
  useDashboardStore.setState({ stats: getDashboardStats() });
});

function renderLayout() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={['/recurring']}>
        <Routes>
          <Route path="/" element={<MainLayout />}>
            <Route path="recurring" element={<div>page-stub</div>} />
          </Route>
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

function issuesLinks() {
  return within(screen.getByRole('banner')).getAllByRole('link').filter((x) => x.getAttribute('href') === '/issues');
}

function badgeOf(link: HTMLElement) {
  return within(link).queryByText((_, el) => el?.tagName === 'SPAN' && (el.className ?? '').includes('rounded-full'));
}

describe('Issues nav item', () => {
  it('is a link on the bar itself, next to Dashboard and Jobs', async () => {
    mockBackend();
    renderLayout();
    await screen.findByText('page-stub');

    // Bar items are links; grouped pages sit behind a menu button until it is opened.
    const barLinks = within(screen.getByRole('banner')).getAllByRole('link').map((x) => x.getAttribute('href'));
    expect(barLinks).toContain('/issues');
    expect(barLinks.indexOf('/issues')).toBeGreaterThan(barLinks.indexOf('/jobs/enqueued'));
    expect(barLinks).not.toContain('/slo');
  });

  it('shows how many issues are open', async () => {
    mockBackend();
    renderLayout();

    // The demo has four unresolved exception groups; the resolved one and the 4xx group do not count.
    await waitFor(() => expect(issuesLinks().some((x) => badgeOf(x)?.textContent === '4')).toBe(true));
  });

  it('counts from the total the list endpoint returns, not from the rows it sent', async () => {
    mockBackend({ status: 200, data: { items: [], total: 1234 } });
    renderLayout();

    await waitFor(() => expect(issuesLinks().some((x) => badgeOf(x)?.textContent === '1234')).toBe(true));
  });

  it('asks once, for five rows of unresolved exception groups', async () => {
    const requests = mockBackend();
    renderLayout();

    await waitFor(() => expect(requests.length).toBeGreaterThan(0));
    await screen.findByText('page-stub');

    expect(requests).toEqual([{ status: 1, kind: 1, pageSize: 5 }]);
  });

  it('shows no badge when nothing is open', async () => {
    const requests = mockBackend({ status: 200, data: { items: [], total: 0 } });
    renderLayout();

    await waitFor(() => expect(requests.length).toBe(1));
    await screen.findByText('page-stub');

    expect(issuesLinks().length).toBeGreaterThan(0);
    expect(issuesLinks().every((x) => badgeOf(x) === null)).toBe(true);
  });

  it('shows no badge, and still renders the nav, when the count cannot be read', async () => {
    const requests = mockBackend({ status: 500, data: null });
    renderLayout();

    await waitFor(() => expect(requests.length).toBe(1));
    await screen.findByText('page-stub');

    expect(issuesLinks().length).toBeGreaterThan(0);
    expect(issuesLinks().every((x) => badgeOf(x) === null)).toBe(true);
  });
});
