import { describe, it, expect, beforeAll, afterAll } from 'vitest';
import { render, screen, fireEvent } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import IssuesPage from './IssuesPage';
import IssueDetailPage from './IssueDetailPage';
import JobsByTypePage from '@/pages/jobs/JobsByTypePage';
import DetailPage from '@/pages/detail/DetailPage';
import { ErrorGroupKind } from '@/types/issues';

// Navigation coverage for the Issues (error-grouping §8.29) dashboard pages, driven against the demo
// mock adapter. Proves the list LOADS across all four sources, each row is a CLICKABLE link into the
// detail, and the detail renders its sample + resolution workflow.
beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

function renderAt(path: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/issues" element={<IssuesPage />} />
          <Route path="/issues/:fingerprint" element={<IssueDetailPage />} />
          <Route path="/jobs/by-type/:type" element={<JobsByTypePage />} />
          <Route path="/trace/:traceId" element={<div>trace-stub</div>} />
          <Route path="/jobs/detail/:id" element={<DetailPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('issues dashboard navigation', () => {
  it('lists issues across all four sources with clickable rows', async () => {
    renderAt('/issues');

    // Issues is a top-level nav item, so the heading carries no group prefix.
    expect(await screen.findByRole('heading', { name: 'Issues' })).toBeTruthy();

    // The 4xx (StatusCode) endpoint group is hidden by default — reveal it so every source is visible.
    fireEvent.click(screen.getByRole('checkbox'));

    expect(await screen.findByText('System.NullReferenceException')).toBeTruthy(); // job
    expect(await screen.findByText('HTTP 422')).toBeTruthy();                      // endpoint (4xx)
    expect(await screen.findByText('HttpRequestException')).toBeTruthy();          // adapter
    expect(await screen.findByText('TypeError')).toBeTruthy();                     // client

    const links = await screen.findAllByRole('link');
    expect(links.some((a) => a.getAttribute('href')?.includes('/issues/'))).toBe(true);
  });

  it('restores the filters from the URL', async () => {
    renderAt('/issues?show4xx=1&application=shop-api');

    // The 4xx toggle is on from the link alone, so the StatusCode group is listed without a click.
    expect(await screen.findByText('HTTP 422')).toBeTruthy();
    expect((screen.getByRole('checkbox') as HTMLInputElement).checked).toBe(true);
    expect((screen.getByRole('combobox', { name: 'Application' }) as HTMLSelectElement).value).toBe('shop-api');
  });

  it('keeps the filtered application in the link of a browser issue, also after the filter changes', async () => {
    renderAt('/issues?source=client&application=warp-demo-spa');
    const href = async () => (await screen.findByText('TypeError')).closest('a')!.getAttribute('href');

    expect(await href()).toMatch(/\?application=warp-demo-spa$/);
    fireEvent.change(screen.getByRole('combobox', { name: 'Application' }), { target: { value: '' } });
    await screen.findByText('TypeError');
    expect(await href()).not.toContain('?');
  });

  it('asks the server for exception groups only while 4xx is hidden, as the nav badge counts them', async () => {
    const sent: unknown[] = [];
    const id = api.interceptors.request.use((config) => {
      if (config.url === '/issues') {
        sent.push(config.params);
      }

      return config;
    });

    try {
      renderAt('/issues');
      await screen.findByText('System.NullReferenceException');
      expect(sent.at(-1)).toMatchObject({ kind: ErrorGroupKind.Exception });

      fireEvent.click(screen.getByRole('checkbox'));
      await screen.findByText('HTTP 422');
      expect((sent.at(-1) as { kind?: number }).kind).toBeUndefined();
    } finally {
      api.interceptors.request.eject(id);
    }
  });

  it('issue detail loads with the sample stack and a Resolve button', async () => {
    renderAt('/issues/job-nullref-processorder');

    expect(await screen.findByRole('heading', { name: 'Latest sample' })).toBeTruthy();
    expect((await screen.findAllByText(/Object reference not set/)).length).toBeGreaterThan(0);
    expect(await screen.findByRole('button', { name: 'Resolve' })).toBeTruthy();
  });

  it('issue detail shows the recent-occurrences timeline with trace links and build/environment', async () => {
    renderAt('/issues/job-nullref-processorder');

    // The recent-occurrences timeline turns one sample into a walkable list of concrete failures.
    expect(await screen.findByRole('heading', { name: 'Recent occurrences' })).toBeTruthy();
    expect((await screen.findAllByText(/did not respond for order/)).length).toBeGreaterThan(0);

    // At least one occurrence links to the unified trace view.
    const traceLinks = (await screen.findAllByRole('link')).filter((a) => a.getAttribute('href')?.includes('/trace/'));
    expect(traceLinks.length).toBeGreaterThan(0);

    // Deploy-provenance signals surface in the metadata grid.
    expect(await screen.findByText('production')).toBeTruthy();
    expect((await screen.findAllByText(/1\.5\.0/)).length).toBeGreaterThan(0);

    // Job-source issues expose a jump to the jobs of that type.
    expect(await screen.findByRole('link', { name: /View jobs of this type/ })).toBeTruthy();
  });

  // #478: the link carried a name the job list could not match, so it always opened an empty list.
  it('"View jobs of this type" opens the list of the culprit type, with its jobs and its metrics', async () => {
    renderAt('/issues/job-nullref-processorder');

    fireEvent.click(await screen.findByRole('link', { name: /View jobs of this type/ }));

    expect(await screen.findByRole('heading', { name: 'Jobs · ProcessOrderRequest' })).toBeTruthy();
    expect((await screen.findAllByRole('link')).some((a) => a.getAttribute('href')?.startsWith('/detail/'))).toBe(true);
    expect(screen.queryByText('No jobs found for this type')).toBeNull();
    expect(screen.queryByText('0 total')).toBeNull();
    expect(await screen.findByText('Executed')).toBeTruthy();
  });

  // Each recent occurrence of a job issue links to the job that hit it; the oldest demo sample was stored before
  // 10.1 (no job id) and links to none.
  it('each recent occurrence of a job issue links to its job, and a sample without a job id to none', async () => {
    renderAt('/issues/job-nullref-processorder');

    const jobLinks = await screen.findAllByRole('link', { name: 'job →' });
    expect(jobLinks).toHaveLength(4);
    expect(screen.getAllByText(/did not respond for order/)).toHaveLength(5);
  });

  // The job a sample links to is a failed job of the issue's own type, failing with the issue's exception and message.
  it.each([
    ['job-nullref-processorder', 'ProcessOrderRequest', 'System.NullReferenceException: Object reference not set to an instance of an object'],
    ['job-timeout-report', 'GenerateReportRequest', 'System.TimeoutException: The operation has timed out'],
    ['job-postgres-deadlock', 'SyncInventoryRequest', 'Npgsql.PostgresException: 40P01: deadlock detected'],
  ])('a recent occurrence of %s opens a failed %s job with the issue\'s failure', async (fingerprint, type, failure) => {
    renderAt(`/issues/${fingerprint}`);

    fireEvent.click((await screen.findAllByRole('link', { name: 'job →' }))[0]);

    expect((await screen.findAllByText(new RegExp(type))).length).toBeGreaterThan(0);
    expect((await screen.findAllByText((_, el) => el?.textContent === failure)).length).toBeGreaterThan(0);
    expect(screen.queryByText(/SendEmailRequest/)).toBeNull();
  });

  it('occurrences of an issue from another source link to no job', async () => {
    renderAt('/issues/adapter-payments-502');

    expect((await screen.findAllByText(/did not respond for order/)).length).toBeGreaterThan(0);
    expect(screen.queryByRole('link', { name: 'job →' })).toBeNull();
  });

  // An endpoint's culprit is a route, an adapter's an operation, a client's a script location: none is a job type.
  it.each(['client-typeerror-checkout', 'adapter-payments-502', 'endpoint-422-orders'])('issue %s offers no jobs-of-this-type link', async (fingerprint) => {
    renderAt(`/issues/${fingerprint}`);

    expect(await screen.findByRole('button', { name: 'Resolve' })).toBeTruthy();
    expect(screen.queryByRole('link', { name: /View jobs of this type/ })).toBeNull();
  });
});

// The culprit travels as a path segment and comes back as the `type` the list is asked for: a nested type has a
// `+`, a generic one a backtick and brackets (its culprit is cut inside the first argument).
describe('issue to affected jobs, the type the list is asked for', () => {
  const requestedTypes: unknown[] = [];
  let culprit = '';

  beforeAll(() => {
    const demo = createDemoAdapter(false);
    api.defaults.adapter = async (config) => {
      const url = config.url ?? '';
      if (url.endsWith('/jobs/by-type')) {
        requestedTypes.push((config.params as { type?: unknown }).type);
      }

      const response = await demo(config);

      return /\/issues\/[^/]+$/.test(url) ? { ...response, data: { ...response.data, culprit } } : response;
    };
  });

  afterAll(() => {
    api.defaults.adapter = createDemoAdapter(false);
  });

  it.each(['Acme.Orders+Ship', 'Acme.Wrap`1[[Acme.Order', 'Acme.Jobs.Send Mail', 'Acme.Tenant_1.Send'])('asks for exactly %s', async (name) => {
    culprit = name;
    requestedTypes.length = 0;
    renderAt('/issues/job-nullref-processorder');

    fireEvent.click(await screen.findByRole('link', { name: /View jobs of this type/ }));

    expect(await screen.findByText('No jobs found for this type')).toBeTruthy();
    expect(requestedTypes).toEqual([name]);
  });
});
