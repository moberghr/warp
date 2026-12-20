import { describe, it, expect, afterEach, vi } from 'vitest';
import { render, act } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import type { AxiosAdapter } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import WebhooksPage from './WebhooksPage';
import WebhookGroupDetailPage from './WebhookGroupDetailPage';

// The summary, history and group figures sit outside the ['webhooks'] scope the countdown signal invalidates
// (they are whole-table GROUP BYs), so they must refresh on a timer of their own while the page is open.
const demo = createDemoAdapter(false);

afterEach(() => {
  api.defaults.adapter = demo;
  vi.useRealTimers();
});

function countingAggregates() {
  const counts = { summary: 0, history: 0, groups: 0 };
  const adapter: AxiosAdapter = (config) => {
    const url = config.url ?? '';
    if (url.endsWith('/webhooks/summary')) counts.summary++;
    if (url.includes('/webhooks/history')) counts.history++;
    if (url.endsWith('/webhooks/groups')) counts.groups++;

    return demo(config);
  };

  return { counts, adapter };
}

function renderAt(path: string, adapter: AxiosAdapter) {
  api.defaults.adapter = adapter;
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/webhooks" element={<WebhooksPage />} />
          <Route path="/webhooks/group/:dim/:key" element={<WebhookGroupDetailPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('webhook aggregates', () => {
  it('refresh every 30 s on the webhooks page', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const { counts, adapter } = countingAggregates();
    renderAt('/webhooks', adapter);
    await act(async () => { await vi.advanceTimersByTimeAsync(1_000); });
    const before = { ...counts };
    expect(before.summary).toBeGreaterThan(0);

    await act(async () => { await vi.advanceTimersByTimeAsync(30_000); });

    expect(counts.summary).toBe(before.summary + 1);
    expect(counts.history).toBe(before.history + 1);
    expect(counts.groups).toBe(before.groups + 2);
  });

  it('refresh every 30 s on a group page', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const { counts, adapter } = countingAggregates();
    renderAt('/webhooks/group/type/order.created', adapter);
    await act(async () => { await vi.advanceTimersByTimeAsync(1_000); });
    const before = { ...counts };
    expect(before.groups).toBeGreaterThan(0);

    await act(async () => { await vi.advanceTimersByTimeAsync(30_000); });

    expect(counts.groups).toBe(before.groups + 1);
    expect(counts.history).toBe(before.history + 1);
  });
});
