import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import { AxiosError, type AxiosResponse, type InternalAxiosRequestConfig } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import * as data from '@/demo/data';
import JobsByTypePage from './JobsByTypePage';

// #475: the by-type page used to wait for its list behind a "Loading..." line. Now the page renders at once, so
// the metrics header and the list each show their own loading state until their own request answers.
//
// The demo adapter answers at once, so these tests hold the chosen responses back and release them by hand.
const PAGE_SIZE = 10;
const TYPE = 'Acme.Orders.ProcessOrderRequest';

let held: (() => void)[] = [];
// The requests held back, in order, to see whether one was cancelled.
let heldRequests: InternalAxiosRequestConfig[] = [];
let holding: RegExp | null = null;
let failing: RegExp | null = null;

function hold(urls: RegExp) {
  holding = urls;
}

async function release() {
  holding = null;
  const pending = held;
  held = [];
  await act(async () => {
    pending.forEach((x) => x());
    await Promise.resolve();
  });
}

beforeEach(() => {
  const demo = createDemoAdapter(false);
  held = [];
  heldRequests = [];
  holding = null;
  failing = null;
  localStorage.setItem('warp:pageSize', String(PAGE_SIZE));
  api.defaults.adapter = (config: InternalAxiosRequestConfig) => {
    const url = config.url ?? '';
    if (failing?.test(url)) {
      return Promise.reject(new AxiosError('boom', 'ERR_BAD_RESPONSE', config));
    }

    return holding?.test(url)
      ? new Promise<AxiosResponse>((resolve, reject) => {
        heldRequests.push(config);
        held.push(() => demo(config).then(resolve, reject));
      })
      : demo(config);
  };
});

afterEach(() => {
  localStorage.removeItem('warp:pageSize');
});

function renderAt(path: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/jobs/by-type/:type" element={<JobsByTypePage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

const pathFor = (type: string) => `/jobs/by-type/${encodeURIComponent(type)}`;
const tbody = () => document.querySelector('tbody') as HTMLElement;
const skeletonRows = () => document.querySelectorAll('[data-slot="table-skeleton-row"]');
const metricsSkeleton = () => document.querySelector('[data-slot="metrics-skeleton"]');
const noMetrics = () => screen.queryByText(/execution metrics recorded for this type yet/);
const rowIds = () =>
  [...tbody().querySelectorAll('a[href^="/detail/"]')].map((x) => x.getAttribute('href')!.slice('/detail/'.length));
// The demo adapter's by-type pool, in its order.
const byTypePool = () => [...data.completedJobs, ...data.failedJobs, ...data.processingJobs, ...data.enqueuedJobs];
const jobsOf = (type: string) => byTypePool().filter((x) => x.type === type);

describe('jobs by type: metrics header', () => {
  it('shows placeholder tiles, not "no metrics recorded", until the metrics answer', async () => {
    hold(/\/jobs\/metrics$/);
    renderAt(pathFor(TYPE));

    expect(metricsSkeleton()).not.toBeNull();
    expect(noMetrics()).toBeNull();

    await release();

    // p99 of the type in the demo metrics: 1140 ms.
    expect(await screen.findByText('1.14s')).toBeTruthy();
    expect(metricsSkeleton()).toBeNull();
    expect(noMetrics()).toBeNull();
  });

  it('says no metrics are recorded once the metrics answered without the type', async () => {
    renderAt(pathFor('Acme.Unknown.NeverRunRequest'));

    expect(await screen.findByText('No type-level execution metrics recorded for this type yet.')).toBeTruthy();
    expect(metricsSkeleton()).toBeNull();
  });

  it('says the metrics could not be loaded, not that none are recorded, when the request fails', async () => {
    failing = /\/jobs\/metrics$/;
    renderAt(pathFor(TYPE));

    expect(await screen.findByText('Unable to load execution metrics.')).toBeTruthy();
    expect(metricsSkeleton()).toBeNull();
    expect(noMetrics()).toBeNull();
  });
});

describe('jobs by type: list', () => {
  it('renders the page with skeleton rows until the list answers', async () => {
    const jobs = jobsOf(TYPE);
    hold(/\/jobs\/by-type$/);
    renderAt(pathFor(TYPE));

    expect(screen.getByRole('heading', { name: /^Jobs · / })).toBeTruthy();
    expect(skeletonRows().length).toBeGreaterThan(0);
    expect(screen.getByRole('table').getAttribute('aria-busy')).toBe('true');
    expect(screen.queryByText('Loading...')).toBeNull();
    expect(screen.queryByText(/ total$/)).toBeNull();

    await release();

    await waitFor(() => expect(rowIds()).toEqual(jobs.slice(0, PAGE_SIZE).map((x) => x.id)));
    expect(skeletonRows()).toHaveLength(0);
    expect(screen.getByText(`${jobs.length} total`)).toBeTruthy();
    expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false);
  });

  it('keeps the previous page, dimmed and inert, until the next one arrives', async () => {
    // The type with the most demo jobs: it needs a second page for this test to mean anything.
    const type = [...new Set(byTypePool().map((x) => x.type))]
      .sort((a, b) => jobsOf(b).length - jobsOf(a).length)[0];
    const jobs = jobsOf(type);
    expect(jobs.length).toBeGreaterThan(PAGE_SIZE);
    renderAt(pathFor(type));
    await waitFor(() => expect(rowIds()).toEqual(jobs.slice(0, PAGE_SIZE).map((x) => x.id)));

    hold(/\/jobs\/by-type$/);
    fireEvent.click(screen.getByRole('button', { name: 'Next page' }));

    await waitFor(() => expect(tbody().hasAttribute('inert')).toBe(true));
    expect(rowIds()).toEqual(jobs.slice(0, PAGE_SIZE).map((x) => x.id));
    expect(skeletonRows()).toHaveLength(0);
    expect(screen.getByRole('table').getAttribute('aria-busy')).toBe('true');

    await release();

    await waitFor(() => expect(rowIds()).toEqual(jobs.slice(PAGE_SIZE, PAGE_SIZE * 2).map((x) => x.id)));
    expect(tbody().hasAttribute('inert')).toBe(false);
    expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false);
  });

  it('shows a page visited before dimmed and inert, never its cached rows and total, until it is fetched again', async () => {
    const type = [...new Set(byTypePool().map((x) => x.type))]
      .sort((a, b) => jobsOf(b).length - jobsOf(a).length)[0];
    const before = jobsOf(type);
    expect(before.length).toBeGreaterThan(PAGE_SIZE * 2);
    // The list as the server holds it once `drained` of its jobs have gone.
    let drained = 0;
    const answer = api.defaults.adapter as (config: InternalAxiosRequestConfig) => Promise<AxiosResponse>;
    api.defaults.adapter = (config) => {
      if (!/\/jobs\/by-type$/.test(config.url ?? '')) {
        return answer(config);
      }

      const params = (config.params ?? {}) as { page?: number; pageSize?: number };
      const list = data.paginate(before.slice(drained), Number(params.page ?? 0), Number(params.pageSize ?? PAGE_SIZE));

      return answer(config).then((x) => ({ ...x, data: list }));
    };
    const page = (jobs: { id: string }[], index: number) => jobs.slice(index * PAGE_SIZE, (index + 1) * PAGE_SIZE).map((x) => x.id);
    renderAt(pathFor(type));
    await waitFor(() => expect(rowIds()).toEqual(page(before, 0)));

    drained = PAGE_SIZE;
    const after = before.slice(drained);
    fireEvent.click(screen.getByRole('button', { name: 'Next page' }));
    await waitFor(() => expect(rowIds()).toEqual(page(after, 1)));

    hold(/\/jobs\/by-type$/);
    fireEvent.click(screen.getByRole('button', { name: 'Previous page' }));

    await waitFor(() => expect(tbody().hasAttribute('inert')).toBe(true));
    expect(rowIds()).toEqual(page(after, 1));
    expect(screen.queryByText(`${before.length} total`)).toBeNull();
    expect(screen.getByText(`${after.length} total`)).toBeTruthy();
    expect(screen.getByText(`Page 1 of ${Math.ceil(after.length / PAGE_SIZE)}`)).toBeTruthy();

    await release();
    await waitFor(() => expect(rowIds()).toEqual(page(after, 0)));
    expect(tbody().hasAttribute('inert')).toBe(false);
  });

  it('drops a page left during its background refresh, and shows it dimmed when the table comes back to it', async () => {
    const type = [...new Set(byTypePool().map((x) => x.type))]
      .sort((a, b) => jobsOf(b).length - jobsOf(a).length)[0];
    const jobs = jobsOf(type);
    const page = (index: number) => jobs.slice(index * PAGE_SIZE, (index + 1) * PAGE_SIZE).map((x) => x.id);
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={qc}>
        <MemoryRouter initialEntries={[pathFor(type)]}>
          <Routes>
            <Route path="/jobs/by-type/:type" element={<JobsByTypePage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>,
    );
    await waitFor(() => expect(rowIds()).toEqual(page(0)));
    fireEvent.click(screen.getByRole('button', { name: 'Next page' }));
    await waitFor(() => expect(rowIds()).toEqual(page(1)));

    hold(/\/jobs\/by-type$/);
    act(() => {
      void qc.invalidateQueries({ queryKey: ['jobsByType'] });
    });
    await waitFor(() => expect(held.length).toBe(1));
    const refresh = heldRequests[0];

    fireEvent.click(screen.getByRole('button', { name: 'Previous page' }));
    await waitFor(() => expect(tbody().hasAttribute('inert')).toBe(true));
    fireEvent.click(screen.getByRole('button', { name: 'Next page' }));

    await waitFor(() => expect(screen.getByText(/^Page 2/)).toBeTruthy());
    expect(tbody().hasAttribute('inert')).toBe(true);
    expect(refresh.signal?.aborted).toBe(true);

    await release();
    await waitFor(() => expect(rowIds()).toEqual(page(1)));
    expect(tbody().hasAttribute('inert')).toBe(false);
    expect(screen.queryByText('Unable to load jobs')).toBeNull();
  });
});
