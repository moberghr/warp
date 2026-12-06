import { describe, it, expect, beforeAll, beforeEach, afterEach } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { AxiosError, type AxiosAdapter, type AxiosResponse } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { NAV_GROUPS } from '@/layouts/navModel';
import BridgeQueuesPage from './BridgeQueuesPage';
import BridgeQueueDetailPage from './BridgeQueueDetailPage';

const demo = createDemoAdapter(false);
const requested: { url?: string; hours?: unknown; before?: unknown }[] = [];

// A queue the application both receives from and sends to: the demo fixtures have one of each direction only, so
// this id serves the send-only queue's detail with a listener added, and both directions' lists.
const BOTH = 'd4e5f60718293041';

beforeAll(() => {
  const recording: AxiosAdapter = async (config) => {
    const params = config.params as { hours?: unknown; before?: unknown } | undefined;
    requested.push({ url: config.url, hours: params?.hours, before: params?.before });
    if (config.url?.startsWith(`/bridges/queues/${BOTH}`)) {
      const rest = config.url.slice(`/bridges/queues/${BOTH}`.length);
      const source = rest === '/messages' ? 'a1b2c3d4e5f60718' : 'c3d4e5f607182930';
      const response = await demo({ ...config, url: `/bridges/queues/${source}${rest}` });
      if (rest === '') {
        const detail = response.data as { queue: { id: string; listeners: unknown[] } };
        const listener = { name: 'sqs:purchases', kind: 'sqs', address: 'q', queue: null, state: 'running', instances: 1, lastReceiveAt: null, lastErrorAt: null };
        return { ...response, data: { ...detail, queue: { ...detail.queue, id: BOTH, listeners: [listener] } } };
      }
      return response;
    }
    return demo(config);
  };
  recordingAdapter = recording;
  api.defaults.adapter = recording;
});

// Each test reads only the requests it caused.
beforeEach(() => {
  requested.length = 0;
});

afterEach(() => {
  api.defaults.adapter = recordingAdapter;
});

let recordingAdapter: AxiosAdapter;

function renderAt(path: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/bridges" element={<BridgeQueuesPage />} />
          <Route path="/bridges/:id" element={<BridgeQueueDetailPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('bridge queues page', () => {
  it('lists queues of both directions with their state and numbers', async () => {
    renderAt('/bridges');

    expect(await screen.findByText('order-events')).toBeTruthy();
    expect(screen.getAllByText('SQS · in')).toHaveLength(2);
    expect(screen.getByText('SQS · out')).toBeTruthy();
    expect(screen.getAllByTestId('listener-state').map((x) => x.textContent)).toEqual(['running', 'failing']);
    expect(screen.getByText('18,342')).toBeTruthy();
    expect(screen.getByText('9,120')).toBeTruthy();
    expect(screen.getByText('1s / 1m')).toBeTruthy();
    // Depth where a listener read it; a dash where the broker gave none.
    expect(screen.getAllByTestId('queue-depth').map((x) => x.textContent)).toEqual(['1,284', '—', '—']);
  });

  it('is headed Bridges, like its nav entry', async () => {
    renderAt('/bridges');

    expect((await screen.findByRole('heading', { level: 1 })).textContent).toContain('Bridges');
  });

  it('titles a queue with its name, kind and direction', async () => {
    renderAt('/bridges/a1b2c3d4e5f60718?hours=1');

    const title = await screen.findByTestId('queue-title');
    expect(title.querySelector('h1')?.textContent).toContain('order-events');
    expect(title.textContent).toContain('SQS · in');
  });

  it('opens a queue in the window chosen on the list', async () => {
    renderAt('/bridges');
    await screen.findByText('order-events');
    fireEvent.click(screen.getByRole('button', { name: '7 d' }));
    await waitFor(() => expect(requested.some((x) => x.url === '/bridges/queues' && x.hours === 168)).toBe(true));

    fireEvent.click(await screen.findByText('order-events'));

    expect(await screen.findByTestId('queue-title')).toBeTruthy();
    expect(requested.some((x) => x.url === '/bridges/queues/a1b2c3d4e5f60718' && x.hours === 168)).toBe(true);
  });

  it('asks the server again when the window is changed on a queue', async () => {
    renderAt('/bridges/a1b2c3d4e5f60718');
    await screen.findByTestId('queue-title');
    expect(requested.some((x) => x.url === '/bridges/queues/a1b2c3d4e5f60718' && x.hours === 24)).toBe(true);

    fireEvent.click(screen.getByRole('button', { name: '6 h' }));

    await waitFor(() => expect(requested.some((x) => x.url === '/bridges/queues/a1b2c3d4e5f60718' && x.hours === 6)).toBe(true));
  });

  it('opens a queue with its listeners, its wait and the Warp queue it feeds', async () => {
    renderAt('/bridges/b2c3d4e5f6071829?hours=6');

    expect(await screen.findByText('partner-payments.fifo')).toBeTruthy();
    expect(screen.getByTestId('queue-wait').textContent).toBe('1s / 1m');
    expect(screen.queryByTestId('queue-depth-line')).toBeNull();
    expect(screen.getByText('sqs:partner-payments')).toBeTruthy();
    expect(screen.getByTestId('warp-queue-wait').textContent).toContain('partner-payments');
    expect(requested.some((x) => x.url === '/bridges/queues/b2c3d4e5f6071829' && x.hours === 6)).toBe(true);
  });

  it('lists the recent received messages, linked to their jobs, and loads older ones', async () => {
    renderAt('/bridges/a1b2c3d4e5f60718?hours=1');

    const table = await screen.findByTestId('recent-messages');
    const rows = () => table.querySelectorAll('tbody tr');
    expect(rows()).toHaveLength(25);
    expect(screen.getByText('Received messages')).toBeTruthy();
    expect(screen.queryByRole('tablist')).toBeNull();
    const firstJob = rows()[0].querySelector('a');
    expect(firstJob?.getAttribute('href')).toBe('/detail/0193a7c2-0000-7000-8000-000000001000');
    expect(rows()[0].textContent).toContain('Processing');
    expect(rows()[0].textContent).toContain('OrderPlaced');
    expect(firstJob?.textContent).toBe('FulfilOrder');
    expect(screen.getByRole('link', { name: 'Issues' }).getAttribute('href')).toBe('/issues?source=bridge');

    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));

    await waitFor(() => expect(rows()).toHaveLength(50));
    const pages = requested.filter((x) => x.url === '/bridges/queues/a1b2c3d4e5f60718/messages');
    expect(pages.map((x) => x.before)).toEqual([undefined, '25']);
  });

  it('shows a send-only queue its sent messages, linked to the jobs that sent them', async () => {
    renderAt('/bridges/c3d4e5f607182930?hours=1');

    const table = await screen.findByTestId('sent-messages');
    const rows = () => table.querySelectorAll('tbody tr');
    expect(rows()).toHaveLength(25);
    expect(screen.getByText('Sent messages')).toBeTruthy();
    expect(screen.queryByRole('tablist')).toBeNull();
    expect(screen.queryByTestId('recent-messages')).toBeNull();
    const job = rows()[0].querySelector('a');
    expect(job?.getAttribute('href')).toBe('/detail/0193a7c2-1111-7000-8000-000000002000');
    expect(job?.textContent).toBe('CardPurchased');
    expect(screen.getByTestId('sent-messages-note').textContent).toContain('Best effort');
    expect(screen.getByTestId('queue-send-only')).toBeTruthy();
    expect(screen.queryByTestId('queue-wait')).toBeNull();
    expect(screen.queryByText('Received', { selector: 'div' })).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));

    await waitFor(() => expect(rows()).toHaveLength(40));
    expect(requested.some((x) => x.url === '/bridges/queues/c3d4e5f607182930/messages')).toBe(false);
  });

  it('gives a queue used in both directions a tab per direction', async () => {
    renderAt(`/bridges/${BOTH}?hours=1`);

    expect(await screen.findByTestId('recent-messages')).toBeTruthy();
    expect(screen.getByText('Recent messages')).toBeTruthy();
    expect(screen.getByRole('tab', { name: 'Received' }).getAttribute('aria-selected')).toBe('true');

    fireEvent.click(screen.getByRole('tab', { name: 'Sent' }));

    expect(await screen.findByTestId('sent-messages')).toBeTruthy();
    expect(screen.queryByTestId('recent-messages')).toBeNull();
  });

  it('is gated on the bridges addon flag in the nav', () => {
    const item = NAV_GROUPS.flatMap((x) => x.items).find((x) => x.to === '/bridges');

    expect(item?.addon).toBe('bridges');
    expect(item?.page).toBe('bridges');
  });
});

describe('bridge queue pages, empty and failing', () => {
  const respond = (data: unknown): AxiosAdapter => (config) => Promise.resolve({ status: 200, statusText: 'OK', headers: {}, config, data } as AxiosResponse);
  const fail = (status: number): AxiosAdapter => (config) =>
    Promise.reject(new AxiosError('failed', 'ERR_BAD_RESPONSE', config, null, { status, data: null, statusText: '', headers: {}, config } as AxiosResponse));

  it('says so when no queue is known', async () => {
    api.defaults.adapter = respond([]);
    renderAt('/bridges');

    expect(await screen.findByText('No bridge queues')).toBeTruthy();
  });

  it('shows an error when the list cannot be loaded', async () => {
    api.defaults.adapter = fail(500);
    renderAt('/bridges');

    expect(await screen.findByText('Unable to load bridge queues')).toBeTruthy();
  });

  it('shows an error for an unknown or stale queue id', async () => {
    api.defaults.adapter = fail(404);
    renderAt('/bridges/0000000000000000');

    expect(await screen.findByText('Unable to load the queue')).toBeTruthy();
  });

  it('keeps the queue page on screen while another window loads', async () => {
    renderAt('/bridges/a1b2c3d4e5f60718?hours=1');
    await screen.findByTestId('queue-title');
    let release: () => void = () => {};
    api.defaults.adapter = (config) => new Promise((resolve) => { release = () => resolve(demo(config)); });

    fireEvent.click(screen.getByRole('button', { name: '6 h' }));

    expect(screen.getByTestId('queue-title')).toBeTruthy();
    release();
  });
});
