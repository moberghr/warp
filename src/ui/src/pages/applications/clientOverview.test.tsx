import { beforeEach, describe, expect, it } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { InternalAxiosRequestConfig } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { getClientOverviewDemo } from '@/demo/data';
import { encodeAppId } from '@/types/applications';
import type { ClientApplicationOverview, ClientPeriod } from '@/types/client';
import IssueDetailPage from '../issues/IssueDetailPage';
import ApplicationDetailPage from './ApplicationDetailPage';
import ApplicationsPage from './ApplicationsPage';
import { countChange, errorFreeSessions, floorPercent, shareChange } from './clientOverviewModel';

const APP = 'warp-demo-spa';
const demo = createDemoAdapter(false);
let requests: InternalAxiosRequestConfig[] = [];

function serve(overview?: Partial<ClientApplicationOverview>) {
  requests = [];
  api.defaults.adapter = async (config) => {
    requests.push(config);

    return overview && config.url === '/client/overview'
      ? { data: { ...getClientOverviewDemo(APP), ...overview }, status: 200, statusText: 'OK', headers: {}, config }
      : demo(config);
  };
}

beforeEach(() => serve());

function renderAt(path: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/applications" element={<ApplicationsPage />} />
          <Route path="/applications/:id" element={<ApplicationDetailPage />} />
          <Route path="/issues/:fingerprint" element={<IssueDetailPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

const detail = `/applications/${encodeAppId(APP)}`;
const hrefs = () => screen.getAllByRole('link').map((x) => x.getAttribute('href'));

describe("a frontend's page", () => {
  it('opens from its card and asks for that application', async () => {
    renderAt('/applications');
    fireEvent.click(await screen.findByRole('link', { name: APP }));

    expect(await screen.findByText('Error-free sessions')).toBeTruthy();
    expect(requests.find((x) => x.url === '/client/overview')?.params.application).toBe(APP);
  });

  it('puts health first, then issues, releases, vitals, requests, server failures and sessions', async () => {
    renderAt(detail);
    await screen.findByText('Error-free sessions');

    const text = document.body.textContent ?? '';
    const order = ['Last 24 hours', 'All issues', 'New issues', 'Core Web Vitals', 'API requests', 'Server failures behind', 'Recent sessions with errors'].map((x) => text.indexOf(x));
    expect(order).not.toContain(-1);
    expect(order).toEqual([...order].sort((a, b) => a - b));
  });

  it('links an issue to its detail, latest event and session', async () => {
    renderAt(detail);
    await screen.findByText('since 1.4.2');

    expect(hrefs()).toEqual(expect.arrayContaining([
      `/issues/client-typeerror-checkout?application=${APP}`,
      '/client/events/ce-1',
      '/client/sessions/sess-8f3a2b1c',
      `/issues?source=client&application=${APP}`,
    ]));
  });

  it('sorts the issues by frequency', async () => {
    const [first, second] = getClientOverviewDemo(APP).issues;
    serve({ issues: [{ ...first, recentCount: 1 }, { ...second, recentCount: 99 }] });
    renderAt(detail);
    const names = () => within(screen.getAllByRole('table')[0]).getAllByText(/TypeError|ChunkLoadError/).map((x) => x.textContent);

    await screen.findByText('since 1.4.2');
    expect(names()).toEqual(['TypeError', 'ChunkLoadError']);
    fireEvent.click(screen.getByRole('button', { name: 'Most frequent' }));
    expect(names()).toEqual(['ChunkLoadError', 'TypeError']);
  });

  it('links a failed job to the job, not to a job state', async () => {
    serve({ serverFailures: [{ source: 1, name: 'ShipOrder', application: null, timestamp: new Date().toISOString(), traceId: 't1', jobId: 'j1', issueFingerprint: 'f1', sessionId: 's1' }] });
    renderAt(detail);
    await screen.findByText('ShipOrder');

    expect(hrefs()).toEqual(expect.arrayContaining(['/jobs/detail/j1', '/trace/t1', '/issues/f1', '/client/sessions/s1']));
  });

  it('says there is nothing to compare with instead of showing a change', async () => {
    serve({ previous: null });
    renderAt(detail);

    expect(await screen.findByText(/No comparison/)).toBeTruthy();
    expect(screen.queryByText(/vs the 24 h before/)).toBeNull();
  });
});

describe('a capped read', () => {
  it('says the vitals and the requests cover the latest events only', async () => {
    serve({ latestEventsAreCapped: true });
    renderAt(detail);

    expect(await screen.findAllByText('From the latest stored events only.')).toHaveLength(2);
  });

  it('says nothing when it is not capped', async () => {
    renderAt(detail);
    await screen.findByText('Error-free sessions');

    expect(screen.queryByText('From the latest stored events only.')).toBeNull();
  });

  it('shows capped error counts as bounds', async () => {
    serve({ errorCountsAreCapped: true, previous: null, current: { errorCount: 10_000, eventCount: 40_000, errorRate: 0.25, sessionCount: 100, sessionsWithErrors: 10 } });
    renderAt(detail);

    expect(await screen.findByText('10,000+')).toBeTruthy();
    expect(screen.getByText('≤ 90.0%')).toBeTruthy();
    expect(screen.getByText('10+ of 100')).toBeTruthy();
    expect(screen.getByText(/Counted from the latest errors only/)).toBeTruthy();
  });
});

describe('a browser issue', () => {
  it('lists its events for the application the reader came from', async () => {
    renderAt('/issues/client-typeerror-checkout?application=admin-web');

    expect(await screen.findByText('Browser events in admin-web')).toBeTruthy();
    await waitFor(() => expect(hrefs()).toContain('/client/events/ce-7'));
    expect(requests.find((x) => x.url?.startsWith('/client/issues/'))?.params.application).toBe('admin-web');
    expect(screen.getByText('First seen per release').parentElement?.textContent).toMatch(/1\.5\.0.*1\.4\.2/);
    expect(screen.getAllByRole('link', { name: 'possibly related trace →' })[0].getAttribute('href')).toBe('/trace/4bf92f3577b34da6a3ce929d0e0e4736');
  });

  it('is not asked for on an issue from another source', async () => {
    renderAt('/issues/job-nullref-processorder');
    await screen.findByText('System.NullReferenceException');

    expect(requests.some((x) => x.url?.startsWith('/client/issues/'))).toBe(false);
  });
});

describe('client overview numbers', () => {
  const period = (sessionCount: number, sessionsWithErrors: number): ClientPeriod => ({ errorCount: 0, eventCount: 0, errorRate: 0, sessionCount, sessionsWithErrors });

  it('never rounds sessions with errors up to 100%', () => {
    expect(floorPercent(errorFreeSessions(period(10_000, 1))!)).toBe('99.9%');
    expect(floorPercent(errorFreeSessions(period(10, 0))!)).toBe('100.0%');
    expect(errorFreeSessions(period(0, 0))).toBeNull();
  });

  it('knows which way is worse', () => {
    expect(countChange(15, 10)).toEqual({ text: '+50% vs the 24 h before', worse: true });
    expect(countChange(5, 10)?.worse).toBe(false);
    expect(countChange(5, 0)).toEqual({ text: 'none in the 24 h before', worse: true });
    expect(countChange(5, undefined)).toBeNull();
    expect(shareChange(0.9, 0.95, false)).toEqual({ text: '−5.0 points vs the 24 h before', worse: true });
    expect(shareChange(0.02, 0.01, true)?.worse).toBe(true);
  });
});
