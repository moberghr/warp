import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { Link, MemoryRouter, Routes, Route } from 'react-router-dom';
import type { AxiosResponse, InternalAxiosRequestConfig } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import * as data from '@/demo/data';
import { queryScopes } from '@/lib/queryClient';
import { useDashboardStore } from '@/stores/dashboard';
import type { DashboardStatistics } from '@/types';
import JobListPage from './JobListPage';

// #475: the Jobs lists used to replace the whole page with a "Loading..." line on every page change, page-size
// change and state switch. The page shell now stays; the table body shows skeleton rows while a list has no rows
// yet, and keeps the previous page (dimmed, inert) while another page of the same list loads.
//
// The demo adapter answers at once, so these tests hold the list responses back and release them by hand.
const PAGE_SIZE = 10;

let held: (() => void)[] = [];
// The requests held back, in order, to see whether one was cancelled.
let heldRequests: InternalAxiosRequestConfig[] = [];
let holding = false;

function isJobList(config: InternalAxiosRequestConfig) {
  return /\/jobs\/(enqueued|completed|failed|failed\/by-type)$/.test(config.url ?? '');
}

function hold() {
  holding = true;
}

async function release() {
  holding = false;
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
  holding = false;
  localStorage.setItem('warp:pageSize', String(PAGE_SIZE));
  api.defaults.adapter = (config) =>
    holding && isJobList(config)
      ? new Promise<AxiosResponse>((resolve, reject) => {
        heldRequests.push(config);
        held.push(() => demo(config).then(resolve, reject));
      })
      : demo(config);
});

afterEach(() => {
  localStorage.removeItem('warp:pageSize');
  useDashboardStore.setState({ stats: null });
});

function renderAt(path: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const view = render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[path]}>
        <Link to="/jobs/failed">to failed</Link>
        <Link to="/jobs/enqueued">to enqueued</Link>
        <Routes>
          <Route path="/jobs/:state" element={<JobListPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );

  return { ...view, qc };
}

const tbody = () => document.querySelector('tbody') as HTMLElement;
const skeletonRows = () => document.querySelectorAll('[data-slot="table-skeleton-row"]');
const rowIds = () =>
  [...tbody().querySelectorAll('a[href^="/detail/"]')].map((x) => x.getAttribute('href')!.slice('/detail/'.length));
const idsOfPage = (jobs: { id: string }[], page: number) =>
  jobs.slice(page * PAGE_SIZE, (page + 1) * PAGE_SIZE).map((x) => x.id);
const selectAll = () => screen.getByRole('checkbox', { name: 'Select all jobs on this page' }) as HTMLInputElement;

async function loaded(jobs: { id: string }[], page: number) {
  await waitFor(() => expect(rowIds()).toEqual(idsOfPage(jobs, page)));
}

describe('jobs list: first load', () => {
  it('renders the page shell and a page of skeleton rows instead of a loading line', async () => {
    hold();
    renderAt('/jobs/enqueued');

    expect(screen.getByRole('heading', { name: 'Enqueued Jobs' })).toBeTruthy();
    expect(screen.getAllByRole('columnheader').map((x) => x.textContent)).toContain('Type');
    expect(skeletonRows()).toHaveLength(PAGE_SIZE);
    expect(screen.getByRole('table').getAttribute('aria-busy')).toBe('true');
    expect(screen.queryByText('Loading...')).toBeNull();
    expect(screen.queryByText(/ total$/)).toBeNull();
    expect(selectAll().disabled).toBe(true);
    // The page-size choice is part of the shell.
    expect(screen.getByRole('combobox')).toBeTruthy();

    await release();
    await loaded(data.enqueuedJobs, 0);

    expect(skeletonRows()).toHaveLength(0);
    expect(screen.getByText(`${data.enqueuedJobs.length} total`)).toBeTruthy();
    expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false);
    expect(selectAll().disabled).toBe(false);
  });

  it('sizes the skeleton from the dashboard count of the state when it has one', () => {
    useDashboardStore.setState({ stats: { created: 3 } as DashboardStatistics });
    hold();
    renderAt('/jobs/enqueued');

    expect(skeletonRows()).toHaveLength(3);
  });

  it('shows an empty table, not a skeleton, for a state it has no list for', () => {
    renderAt('/jobs/bogus');

    expect(screen.getByRole('heading', { name: 'Bogus Jobs' })).toBeTruthy();
    expect(skeletonRows()).toHaveLength(0);
    expect(screen.getByText('No jobs found')).toBeTruthy();
    expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false);
  });

  it('sizes the skeleton of a later page from what is left of that count', () => {
    useDashboardStore.setState({ stats: { created: 23 } as DashboardStatistics });
    hold();
    renderAt('/jobs/enqueued?page=2');

    expect(skeletonRows()).toHaveLength(3);
  });
});

describe('jobs list: page changes', () => {
  it('keeps the previous page, dimmed and inert, until the next one arrives', async () => {
    renderAt('/jobs/enqueued');
    await loaded(data.enqueuedJobs, 0);

    hold();
    fireEvent.click(screen.getByRole('button', { name: 'Next page' }));

    await waitFor(() => expect(tbody().hasAttribute('inert')).toBe(true));
    expect(rowIds()).toEqual(idsOfPage(data.enqueuedJobs, 0));
    expect(skeletonRows()).toHaveLength(0);
    expect(tbody().className).toContain('opacity-50');
    expect(screen.getByRole('table').getAttribute('aria-busy')).toBe('true');
    expect(screen.getByRole('heading', { name: 'Enqueued Jobs' })).toBeTruthy();
    expect(screen.getByText('Page 2 of 3')).toBeTruthy();
    // Selecting "all" would pick the rows of the page that is leaving.
    expect(selectAll().disabled).toBe(true);

    await release();
    await loaded(data.enqueuedJobs, 1);

    expect(tbody().hasAttribute('inert')).toBe(false);
    expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false);
    expect(selectAll().disabled).toBe(false);
  });

  it('keeps a selection across the page change, as before', async () => {
    renderAt('/jobs/enqueued');
    await loaded(data.enqueuedJobs, 0);

    fireEvent.click(tbody().querySelectorAll('input[type="checkbox"]')[0]);
    expect(screen.getByText('1 selected')).toBeTruthy();

    hold();
    fireEvent.click(screen.getByRole('button', { name: 'Next page' }));
    await waitFor(() => expect(tbody().hasAttribute('inert')).toBe(true));
    expect(screen.getByText('1 selected')).toBeTruthy();

    await release();
    await loaded(data.enqueuedJobs, 1);

    expect(screen.getByText('1 selected')).toBeTruthy();
    // None of this page's rows is the selected one.
    expect(tbody().querySelectorAll('input[type="checkbox"]:checked')).toHaveLength(0);
  });

  it('keeps the previous rows through a page-size change and clears the selection, as before', async () => {
    renderAt('/jobs/enqueued');
    await loaded(data.enqueuedJobs, 0);

    fireEvent.click(tbody().querySelectorAll('input[type="checkbox"]')[0]);
    expect(screen.getByText('1 selected')).toBeTruthy();

    hold();
    fireEvent.change(screen.getByRole('combobox'), { target: { value: '20' } });

    await waitFor(() => expect(tbody().hasAttribute('inert')).toBe(true));
    expect(rowIds()).toEqual(idsOfPage(data.enqueuedJobs, 0));
    expect(skeletonRows()).toHaveLength(0);
    expect(screen.queryByText('1 selected')).toBeNull();

    await release();
    await waitFor(() => expect(rowIds()).toEqual(data.enqueuedJobs.slice(0, 20).map((x) => x.id)));
    expect(tbody().hasAttribute('inert')).toBe(false);
  });

  it('drops a page left during its background refresh, and shows it dimmed when the table comes back to it', async () => {
    const { qc } = renderAt('/jobs/enqueued');
    await loaded(data.enqueuedJobs, 0);
    fireEvent.click(screen.getByRole('button', { name: 'Next page' }));
    await loaded(data.enqueuedJobs, 1);

    hold();
    act(() => {
      void qc.invalidateQueries({ queryKey: queryScopes.jobs });
    });
    await waitFor(() => expect(held.length).toBe(1));
    const refresh = heldRequests[0];

    fireEvent.click(screen.getByRole('button', { name: 'Previous page' }));
    await waitFor(() => expect(tbody().hasAttribute('inert')).toBe(true));
    fireEvent.click(screen.getByRole('button', { name: 'Next page' }));

    await waitFor(() => expect(screen.getByText('Page 2 of 3')).toBeTruthy());
    // Its refresh was cancelled, so nothing kept the page cached: it loads like any page, its old rows not current.
    expect(tbody().hasAttribute('inert')).toBe(true);
    expect(selectAll().disabled).toBe(true);
    expect(refresh.signal?.aborted).toBe(true);

    await release();
    await loaded(data.enqueuedJobs, 1);
    expect(tbody().hasAttribute('inert')).toBe(false);
    expect(selectAll().disabled).toBe(false);
    // The cancelled request is no failure of the list.
    expect(screen.queryByText('Unable to load jobs')).toBeNull();
  });

  it('does not show skeletons or dim the rows for a background refresh of the page on screen', async () => {
    const { qc } = renderAt('/jobs/enqueued');
    await loaded(data.enqueuedJobs, 0);

    hold();
    // What a realtime event, a mutation or the countdown poll does.
    act(() => {
      void qc.invalidateQueries({ queryKey: queryScopes.jobs });
    });
    await waitFor(() => expect(held.length).toBe(1));

    expect(skeletonRows()).toHaveLength(0);
    expect(rowIds()).toEqual(idsOfPage(data.enqueuedJobs, 0));
    expect(tbody().hasAttribute('inert')).toBe(false);
    expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false);
    expect(selectAll().disabled).toBe(false);

    await release();
  });
});

describe('jobs list: another list', () => {
  it('shows skeleton rows, never the other state\'s rows, on a state switch', async () => {
    renderAt('/jobs/enqueued');
    await loaded(data.enqueuedJobs, 0);

    hold();
    fireEvent.click(screen.getByRole('link', { name: 'to failed' }));

    expect(await screen.findByRole('heading', { name: 'Failed Jobs' })).toBeTruthy();
    expect(rowIds()).toEqual([]);
    expect(skeletonRows()).toHaveLength(PAGE_SIZE);
    expect(tbody().hasAttribute('inert')).toBe(false);
    expect(screen.queryByText(/ total$/)).toBeNull();

    await release();
    await loaded(data.failedJobs, 0);
    expect(skeletonRows()).toHaveLength(0);
  });

  it('drops the selection on a state switch, as before', async () => {
    renderAt('/jobs/enqueued');
    await loaded(data.enqueuedJobs, 0);

    fireEvent.click(tbody().querySelectorAll('input[type="checkbox"]')[0]);
    expect(screen.getByText('1 selected')).toBeTruthy();

    fireEvent.click(screen.getByRole('link', { name: 'to failed' }));
    await loaded(data.failedJobs, 0);

    expect(screen.queryByText('1 selected')).toBeNull();
  });

  it('shows skeleton rows, not the rows it held, when switching back to a state loaded a moment ago', async () => {
    renderAt('/jobs/enqueued');
    await loaded(data.enqueuedJobs, 0);
    fireEvent.click(screen.getByRole('link', { name: 'to failed' }));
    await loaded(data.failedJobs, 0);

    hold();
    fireEvent.click(screen.getByRole('link', { name: 'to enqueued' }));

    await screen.findByRole('heading', { name: 'Enqueued Jobs' });
    expect(rowIds()).toEqual([]);
    expect(skeletonRows()).toHaveLength(PAGE_SIZE);
    expect(selectAll().disabled).toBe(true);

    await release();
    await loaded(data.enqueuedJobs, 0);
  });

  it('shows skeleton rows on the failed list\'s type filter, as many as the type has jobs', async () => {
    const small = data.failedJobTypes.find((x) => x.count < PAGE_SIZE)!;
    renderAt('/jobs/failed');
    await loaded(data.failedJobs, 0);

    hold();
    fireEvent.click(await screen.findByRole('button', { name: new RegExp(`\\(${small.count}\\)$`) }));

    await waitFor(() => expect(skeletonRows()).toHaveLength(small.count));
    expect(rowIds()).toEqual([]);

    await release();
    await waitFor(() => expect(skeletonRows()).toHaveLength(0));
    expect(rowIds()).toEqual(data.failedJobs.filter((x) => x.type === small.type).slice(0, PAGE_SIZE).map((x) => x.id));
  });

  it('shows skeleton rows, not a page it held before, when the type filter is cleared', async () => {
    const { qc } = renderAt('/jobs/failed');
    await loaded(data.failedJobs, 0);

    fireEvent.click(await screen.findByRole('button', { name: /\(27\)$/ }));
    await waitFor(() => expect(screen.getByText(/^Filtered: /)).toBeTruthy());
    await waitFor(() => expect(screen.getByRole('table').hasAttribute('aria-busy')).toBe(false));

    // The unfiltered list is no longer cached, as after a requeue or a delete under the filter.
    qc.removeQueries({ queryKey: ['jobs', 'failed', 0, PAGE_SIZE], exact: true });
    hold();
    fireEvent.click(screen.getByRole('button', { name: 'All' }));

    await waitFor(() => expect(skeletonRows().length).toBeGreaterThan(0));
    expect(rowIds()).toEqual([]);

    await release();
    await loaded(data.failedJobs, 0);
  });
});

// A page visited before used to come back from the query cache as if it were current, and be replaced a moment
// later: on a draining list, rows of jobs that had already run, undimmed and selectable, and (filtered by type) the
// count the list had then. A page of these lists is not kept once the table leaves it, so a page visited before
// loads like any other: the rows on screen stay, dimmed and inert, until its own answer arrives.
describe('jobs list: a page visited before', () => {
  // The list as the server holds it after `drained` of its jobs have run.
  let drained = 0;

  beforeEach(() => {
    drained = 0;
    const answer = api.defaults.adapter as (config: InternalAxiosRequestConfig) => Promise<AxiosResponse>;
    api.defaults.adapter = (config) => {
      const url = config.url ?? '';
      const params = (config.params ?? {}) as { page?: number; pageSize?: number; type?: string };
      const pool = /\/jobs\/enqueued$/.test(url)
        ? data.enqueuedJobs
        : /\/jobs\/failed\/by-type$/.test(url)
          ? data.failedJobs.filter((x) => x.type === params.type)
          : null;
      if (!pool) {
        return answer(config);
      }

      const list = data.paginate(pool.slice(drained), Number(params.page ?? 0), Number(params.pageSize ?? PAGE_SIZE));

      return answer(config).then((x) => ({ ...x, data: list }));
    };
  });

  it('shows the rows on screen dimmed and inert, never its cached rows as current, until it is fetched again', async () => {
    const before = data.enqueuedJobs;
    renderAt('/jobs/enqueued');
    await loaded(before, 0);

    drained = PAGE_SIZE;
    const after = before.slice(drained);
    fireEvent.click(screen.getByRole('button', { name: 'Next page' }));
    await loaded(after, 1);

    hold();
    fireEvent.click(screen.getByRole('button', { name: 'Previous page' }));

    await waitFor(() => expect(tbody().hasAttribute('inert')).toBe(true));
    // The page it left, not the jobs the cache held for this one, which have run since.
    expect(rowIds()).toEqual(idsOfPage(after, 1));
    expect(tbody().className).toContain('opacity-50');
    expect(selectAll().disabled).toBe(true);
    expect(screen.getByText(`Page 1 of ${Math.ceil(after.length / PAGE_SIZE)}`)).toBeTruthy();
    expect(screen.getByText(`${after.length} total`)).toBeTruthy();

    await release();
    await loaded(after, 0);
    expect(tbody().hasAttribute('inert')).toBe(false);
    expect(selectAll().disabled).toBe(false);
  });

  it('never shows the count a cached page of the failed list filtered by type held', async () => {
    const type = data.failedJobTypes.find((x) => x.count > PAGE_SIZE * 2)!.type;
    const before = data.failedJobs.filter((x) => x.type === type);
    renderAt(`/jobs/failed?type=${encodeURIComponent(type)}`);
    await loaded(before, 0);
    expect(screen.getByText(`${before.length} total`)).toBeTruthy();

    drained = PAGE_SIZE;
    const after = before.slice(drained);
    fireEvent.click(screen.getByRole('button', { name: 'Next page' }));
    await loaded(after, 1);

    hold();
    fireEvent.click(screen.getByRole('button', { name: 'Previous page' }));

    await waitFor(() => expect(tbody().hasAttribute('inert')).toBe(true));
    expect(rowIds()).toEqual(idsOfPage(after, 1));
    expect(screen.queryByText(`${before.length} total`)).toBeNull();
    expect(screen.getByText(`${after.length} total`)).toBeTruthy();
    expect(screen.getByText(`Page 1 of ${Math.ceil(after.length / PAGE_SIZE)}`)).toBeTruthy();

    await release();
    await loaded(after, 0);
    expect(tbody().hasAttribute('inert')).toBe(false);
  });
});
