import { beforeEach, describe, expect, it } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { InternalAxiosRequestConfig } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { encodeAppId, type ApplicationDetailModel, type ApplicationSummaryModel, type ClientApplicationModel } from '@/types/applications';
import ApplicationsPage from './ApplicationsPage';
import ApplicationDetailPage from './ApplicationDetailPage';
import ClientPage from '../client/ClientPage';
import { activityLabel, isReceiving } from './clientApplicationModel';

const demo = createDemoAdapter(false);
let requests: InternalAxiosRequestConfig[] = [];

// Serves the given responses and everything else from the demo data; records every request.
function serve(overrides: Record<string, unknown> = {}) {
  requests = [];
  api.defaults.adapter = async (config) => {
    requests.push(config);
    const url = config.url ?? '';

    return url in overrides
      ? { data: overrides[url], status: 200, statusText: 'OK', headers: {}, config }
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
          <Route path="/client" element={<ClientPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

function client(overrides: Partial<ClientApplicationModel> = {}): ClientApplicationModel {
  return {
    name: 'shop-web',
    lastEventAt: new Date(Date.now() - 60_000).toISOString(),
    isLive: true,
    liveWindowSeconds: 900,
    countWindowSeconds: 3600,
    eventCount: 1204,
    errorCount: 12,
    countsAreCapped: false,
    releases: ['1.4.2', '1.4.1'],
    ...overrides,
  };
}

function summary(name: string, overrides: Partial<ApplicationSummaryModel> = {}): ApplicationSummaryModel {
  return {
    name,
    instanceCount: 0,
    liveInstanceCount: 0,
    totalCpuUsagePercent: null,
    totalMemoryWorkingSetBytes: null,
    versions: [],
    environments: [],
    ...overrides,
  };
}

const cardOf = (name: string) => within(screen.getByRole('link', { name }).closest('[data-slot="card"]') as HTMLElement);

describe('a frontend on the Applications page', () => {
  it('is a Client card with its event facts, and no instance facts', async () => {
    serve({ '/applications': [summary('shop-web', { client: client() }), summary('orders', { instanceCount: 1, liveInstanceCount: 1 })] });
    renderAt('/applications');

    await screen.findByRole('link', { name: 'shop-web' });
    const card = cardOf('shop-web');

    expect(card.getByText('Client')).toBeTruthy();
    expect(card.getByText('Receiving events')).toBeTruthy();
    expect(card.getByText('1,204 events, 12 errors in the last hour')).toBeTruthy();
    expect(card.getByText('1.4.2, 1.4.1')).toBeTruthy();
    expect(card.getByRole('link', { name: /Client events/ }).getAttribute('href')).toBe('/client?application=shop-web');
    expect(card.queryByText(/live|CPU|Mem|No instances/)).toBeNull();
    expect(requests.some((x) => x.url === `/applications/${encodeAppId('shop-web')}`)).toBe(false);
  });

  it('goes quiet, not red, without recent events', async () => {
    serve({ '/applications': [summary('shop-web', { client: client({ lastEventAt: new Date(Date.now() - 3_600_000).toISOString() }) })], '/servers': [] });
    const { container } = renderAt('/applications');

    expect(await screen.findByText('Quiet')).toBeTruthy();
    expect(container.querySelector('.bg-red-500')).toBeNull();
  });

  it('keeps the flat server list when no process has an application name', async () => {
    serve({ '/applications': [summary('shop-web', { client: client() })] });
    renderAt('/applications');

    expect(await screen.findByText('Connected Warp servers.')).toBeTruthy();
    expect(await screen.findByText('warp-prod-server-1')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'shop-web' })).toBeTruthy();
  });

  it('is a separate labelled row in the card of a backend with the same name', async () => {
    const name = 'orders-api';
    serve({ '/applications': [summary(name, { instanceCount: 2, liveInstanceCount: 1, client: client() })] });
    renderAt('/applications');

    expect(await screen.findByText('orders-api-7c9f')).toBeTruthy();
    const card = cardOf(name);
    expect(card.getByText('1/2 live')).toBeTruthy();
    expect(card.getByText('Client')).toBeTruthy();
    expect(card.getByText('Receiving events')).toBeTruthy();
    expect(screen.getAllByRole('link', { name })).toHaveLength(1);
  });
});

describe('a frontend on the application detail page', () => {
  it('shows its Client card and no instances, deploys or verdict', async () => {
    renderAt(`/applications/${encodeAppId('warp-demo-spa')}`);

    expect(await screen.findByText('1,264 events, 9 errors in the last hour')).toBeTruthy();
    await waitFor(() => expect(requests.some((x) => x.url?.endsWith('/deploys'))).toBe(true));
    expect(screen.queryByText(/live instances/)).toBeNull();
    expect(screen.queryByText('Instances')).toBeNull();
    expect(screen.queryByText('Deploys')).toBeNull();
    expect(screen.queryByText('Latest deploy verdict')).toBeNull();
    expect(requests.some((x) => x.url === '/applications/verdict')).toBe(false);
  });

  it('is added to the page of a backend with the same name', async () => {
    const id = encodeAppId('orders-api');
    const { data } = await demo({ url: `/applications/${id}`, method: 'get' } as InternalAxiosRequestConfig);
    serve({ [`/applications/${id}`]: { ...(data as ApplicationDetailModel), client: client() } });
    renderAt(`/applications/${id}`);

    expect(await screen.findByText('Receiving events')).toBeTruthy();
    expect(screen.getByText('Instances')).toBeTruthy();
    expect(screen.getByText('Deploys')).toBeTruthy();
    expect(screen.getByText(/\/2 live instances/)).toBeTruthy();
  });

  it('asks for and links to the stored name when the backend spells it in another case', async () => {
    const id = encodeAppId('orders-api');
    const { data } = await demo({ url: `/applications/${id}`, method: 'get' } as InternalAxiosRequestConfig);
    serve({ [`/applications/${id}`]: { ...(data as ApplicationDetailModel), name: 'Orders-Api', client: client({ name: 'orders-api' }) } });
    renderAt(`/applications/${id}`);

    expect((await screen.findByRole('link', { name: /Client events/ })).getAttribute('href')).toBe('/client?application=orders-api');
    await waitFor(() => expect(requests.find((x) => x.url === '/client/overview')?.params.application).toBe('orders-api'));
  });

  it("reads and links everything by the application's own name when opened by the frontend's spelling", async () => {
    const linked = encodeAppId('orders-api');
    const own = encodeAppId('Orders-Api');
    const { data } = await demo({ url: `/applications/${linked}`, method: 'get' } as InternalAxiosRequestConfig);
    serve({ [`/applications/${linked}`]: { ...(data as ApplicationDetailModel), name: 'Orders-Api', client: client({ name: 'orders-api' }) } });
    renderAt(`/applications/${linked}`);

    await screen.findByText('Instances');
    await waitFor(() => expect(requests.map((x) => x.url)).toEqual(expect.arrayContaining([`/applications/${own}/jobstats`, `/applications/${own}/deploys`])));
    expect(requests.filter((x) => x.url?.startsWith(`/applications/${linked}/`))).toEqual([]);
    const instances = screen.getAllByRole('link').map((x) => x.getAttribute('href')).filter((x) => x?.includes('/instances/'));
    expect(instances.length).toBeGreaterThan(0);
    expect(instances.every((x) => x!.startsWith(`/applications/${encodeURIComponent(own)}/`))).toBe(true);
  });
});

describe('the Client page opened from an application', () => {
  it('asks for that application only, and says what still covers every application', async () => {
    renderAt('/client?application=shop-web');

    expect(await screen.findByText('shop-web')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Show all' }).getAttribute('href')).toBe('/client');
    expect(screen.getByText(/Top errors · all applications/)).toBeTruthy();
    await waitFor(() => expect(requests.find((x) => x.url === '/client/events')?.params.application).toBe('shop-web'));
    expect(requests.find((x) => x.url === '/client/summary')?.params.application).toBe('shop-web');
  });
});

describe('client application labels', () => {
  it('reads capped counts as lower bounds', () => {
    expect(activityLabel(client({ eventCount: 10_000, errorCount: 1, countsAreCapped: true }))).toBe('10,000+ events, 1+ errors in the last hour');
    expect(activityLabel(client({ eventCount: 1, errorCount: 0 }))).toBe('1 event, 0 errors in the last hour');
  });

  it('stops receiving when the window passes', () => {
    const last = Date.parse('2026-01-01T00:00:00Z');
    const value = { lastEventAt: new Date(last).toISOString(), liveWindowSeconds: 900 };
    expect(isReceiving(value, last + 899_000)).toBe(true);
    expect(isReceiving(value, last + 900_000)).toBe(false);
  });
});
