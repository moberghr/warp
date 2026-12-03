import { describe, it, expect, beforeAll } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { AxiosAdapter } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { NAV_GROUPS } from '@/layouts/navModel';
import BridgeQueuesPage from './BridgeQueuesPage';
import BridgeQueueDetailPage from './BridgeQueueDetailPage';

const demo = createDemoAdapter(false);
const requested: { url?: string; hours?: unknown }[] = [];

beforeAll(() => {
  const recording: AxiosAdapter = (config) => {
    requested.push({ url: config.url, hours: (config.params as { hours?: unknown } | undefined)?.hours });
    return demo(config);
  };
  api.defaults.adapter = recording;
});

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
    expect(screen.getByText('1 s / 1 min')).toBeTruthy();
    // Depth where a listener read it; a dash where the broker gave none.
    expect(screen.getAllByTestId('queue-depth').map((x) => x.textContent)).toEqual(['1,284', '—', '—']);
  });

  it('asks the server for the chosen window', async () => {
    renderAt('/bridges');
    await screen.findByText('order-events');

    fireEvent.click(screen.getByRole('button', { name: '7 d' }));

    await waitFor(() => expect(requested.some((x) => x.url === '/bridges/queues' && x.hours === 168)).toBe(true));
  });

  it('opens a queue with its listeners, its wait and the Warp queue it feeds', async () => {
    renderAt('/bridges/b2c3d4e5f6071829?hours=6');

    expect(await screen.findByText('partner-payments.fifo')).toBeTruthy();
    expect(screen.getByTestId('queue-wait').textContent).toBe('1 s / 1 min');
    expect(screen.queryByTestId('queue-depth-line')).toBeNull();
    expect(screen.getByText('sqs:partner-payments')).toBeTruthy();
    expect(screen.getByTestId('warp-queue-wait').textContent).toContain('partner-payments');
    expect(requested.some((x) => x.url === '/bridges/queues/b2c3d4e5f6071829' && x.hours === 6)).toBe(true);
  });

  it('is gated on the bridges addon flag in the nav', () => {
    const item = NAV_GROUPS.flatMap((x) => x.items).find((x) => x.to === '/bridges');

    expect(item?.addon).toBe('bridges');
    expect(item?.page).toBe('queues');
  });
});
