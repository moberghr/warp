import { beforeEach, describe, expect, it } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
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

function renderAt(path: string, qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })) {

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
/** The Releases table's cells, row by row, without the release column. */
const releaseCells = () => within(screen.getByText('New issues').closest('table')!)
  .getAllByRole('row')
  .slice(1)
  .map((x) => within(x).getAllByRole('cell').slice(1, 4).map((y) => y.textContent));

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

  it('draws every hour of an issue inside its sparkline', async () => {
    const { issues, hours } = getClientOverviewDemo(APP);
    renderAt(detail);

    const chart = await screen.findByRole('img', { name: `${issues[0].recentCount} in the last 24 hours` });
    const bars = [...chart.querySelectorAll('rect')];
    expect(bars).toHaveLength(hours.length);
    const end = Math.max(...bars.map((x) => Number(x.getAttribute('x')) + Number(x.getAttribute('width'))));
    expect(end).toBeLessThanOrEqual(Number(chart.getAttribute('viewBox')!.split(' ')[2]));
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
    serve({ serverFailures: [{ source: 1, name: 'ShipOrder', application: null, timestamp: new Date().toISOString(), traceId: 't1', jobId: 'j1', isRetrying: false, issueFingerprint: 'f1', sessionId: 's1' }] });
    renderAt(detail);
    await screen.findByText('ShipOrder');
    expect(screen.queryByText('retrying')).toBeNull();

    expect(hrefs()).toEqual(expect.arrayContaining(['/jobs/detail/j1', '/trace/t1', '/issues/f1', '/client/sessions/s1']));
  });

  it('marks a job that is retrying', async () => {
    serve({ serverFailures: [{ source: 1, name: 'ShipOrder', application: null, timestamp: new Date().toISOString(), traceId: 't1', jobId: 'j1', isRetrying: true, issueFingerprint: null, sessionId: null }] });
    renderAt(detail);

    expect(await screen.findByText('retrying')).toBeTruthy();
  });

  it('says the overview is the last read when a refresh fails', async () => {
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    renderAt(detail, qc);
    await screen.findByText('Error-free sessions');
    expect(screen.queryByText('Unable to refresh: showing the last read')).toBeNull();

    api.defaults.adapter = async (config) => {
      if (config.url === '/client/overview') throw new Error('boom');

      return demo(config);
    };
    await act(() => qc.refetchQueries({ queryKey: ['client', 'overview', APP] }));

    expect((await screen.findByRole('alert')).textContent).toBe('Unable to refresh: showing the last read');
    expect(screen.getByText('Error-free sessions')).toBeTruthy();
  });

  it('says there is nothing to compare with instead of showing a change', async () => {
    serve({ previous: null });
    renderAt(detail);

    expect(await screen.findByText(/No comparison/)).toBeTruthy();
    expect(screen.queryByText(/vs the 24 h before/)).toBeNull();
  });
});

describe('a capped read', () => {
  it('says the vitals, the requests and the server failures cover the latest events only', async () => {
    serve({ latestEventsAreCapped: true });
    renderAt(detail);

    expect(await screen.findAllByText('From the latest stored events only.')).toHaveLength(3);
  });

  it('says so too when no server failure was found', async () => {
    serve({ latestEventsAreCapped: true, serverFailures: [] });
    renderAt(detail);

    const failures = (await screen.findByText('Server failures behind its requests')).closest<HTMLElement>('[data-slot="card"]')!;
    expect(within(failures).getByText('None behind the latest requests.')).toBeTruthy();
    expect(within(failures).getByText('From the latest stored events only.')).toBeTruthy();
  });

  it.each([
    ['API requests, last 24 h', { requests: [] }, 'None among the latest events.', 'From the latest stored events only.'],
    ['Core Web Vitals (p75), last 24 h', { vitals: [] }, 'None among the latest events.', 'From the latest stored events only.'],
    ['Recent sessions with errors', { errorSessions: [] }, 'None among the latest errors.', 'Sessions cover the latest stored errors only.'],
  ])('keeps an empty section and its note: %s', async (title, empty, none, note) => {
    serve({ latestEventsAreCapped: true, errorsAreCapped: true, ...empty });
    renderAt(detail);

    const section = (await screen.findByText(title)).closest<HTMLElement>('section, [data-slot="card"]')!;
    expect(within(section).getByText(none)).toBeTruthy();
    expect(within(section).getByText(note)).toBeTruthy();
  });

  it('leaves the empty sections out when the reads were exact', async () => {
    serve({ requests: [], vitals: [], errorSessions: [] });
    renderAt(detail);
    await screen.findByText('Error-free sessions');

    expect(screen.queryByText(/API requests|Core Web Vitals|Recent sessions with errors/)).toBeNull();
  });

  it('rounds a capped error rate down, so it stays a lower bound', async () => {
    const current = { errorCount: 10_000, eventCount: 40_000, errorRate: 0.02096, sessionCount: 10_000, sessionsWithErrors: 4 };
    serve({ errorCountsAreCapped: true, previous: null, current });
    renderAt(detail);
    expect(await screen.findByText('2.0%+')).toBeTruthy();
    expect(screen.getByText('99.9%')).toBeTruthy();
  });

  it('rounds an exact error rate to the nearest', async () => {
    serve({ current: { errorCount: 1, eventCount: 40_000, errorRate: 0.02096, sessionCount: 10, sessionsWithErrors: 4 } });
    renderAt(detail);

    expect(await screen.findByText('2.1%')).toBeTruthy();
  });

  it('leaves the server failures out when an exact read found none', async () => {
    serve({ serverFailures: [] });
    renderAt(detail);
    await screen.findByText('Error-free sessions');

    expect(screen.queryByText('Server failures behind its requests')).toBeNull();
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
    expect(screen.getByText('25.0%+')).toBeTruthy();
    // Sessions are counted in full, not from the capped read.
    expect(screen.getByText('90.0%')).toBeTruthy();
    expect(screen.getByText('10 of 100')).toBeTruthy();
    expect(screen.getByText(/Errors are counted from the latest ones only/)).toBeTruthy();
  });

  it('shows capped release error and session counts as bounds, a zero included', async () => {
    const [current] = getClientOverviewDemo(APP).releases;
    serve({ errorCountsAreCapped: true, releases: [{ ...current, errorCount: 71, sessionsWithErrors: 0 }] });
    renderAt(detail);
    await screen.findByText('New issues');

    expect(releaseCells()).toEqual([['1', '71+', '0+']]);
    expect(screen.getByText('Errors and sessions cover the latest stored errors only.')).toBeTruthy();
  });

  it('shows new issues per release as bounds when more issues are unresolved than listed', async () => {
    serve({ issueCount: 60 });
    renderAt(detail);
    await screen.findByText('New issues');

    expect(releaseCells().map((x) => x[0])).toEqual(['1+', '0+']);
    expect(screen.getByText('New issues').getAttribute('title')).toBe('Among the 2 latest unresolved issues');
    expect(screen.getByText('New issues are counted among the 2 latest unresolved issues only.')).toBeTruthy();
  });

  it('counts new issues per release exactly when every unresolved issue is listed', async () => {
    renderAt(detail);
    await screen.findByText('New issues');

    expect(releaseCells()).toEqual([['1', '71', '41'], ['0', '96', '48']]);
    expect(screen.queryByText(/latest unresolved issues only/)).toBeNull();
  });

  it('says the error sessions cover the latest stored errors only', async () => {
    serve({ errorsAreCapped: true });
    renderAt(detail);
    await screen.findByText('Recent sessions with errors');

    const sessions = screen.getByText('Recent sessions with errors').closest<HTMLElement>('[data-slot="card"]')!;
    expect(within(sessions).getByText('Sessions cover the latest stored errors only.')).toBeTruthy();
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

  it('renders without releases from an older server', async () => {
    api.defaults.adapter = async (config) => {
      const response = await demo(config);
      if (config.url === '/issues/client-typeerror-checkout') {
        const data = { ...(response.data as { releases?: unknown }) };
        delete data.releases;

        return { ...response, data };
      }

      return response;
    };
    renderAt('/issues/client-typeerror-checkout?application=admin-web');

    expect(await screen.findByText('Browser events in admin-web')).toBeTruthy();
    expect(screen.queryByText('First seen per release')).toBeNull();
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
