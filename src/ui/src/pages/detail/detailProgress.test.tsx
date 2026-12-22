import { describe, it, expect, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import type { AxiosAdapter, AxiosResponse } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import * as data from '@/demo/data';
import DetailPage from './DetailPage';

// A deleted child is settled, as the Orchestrator counts it, so the progress card of a batch or message counts it as
// done: a batch whose children all completed except one that was deleted has ended, and reads 100%.
const demo = createDemoAdapter(false);

afterEach(() => {
  api.defaults.adapter = demo;
});

function renderWithChildCounts(path: string, id: string, counts: Record<string, number>) {
  const adapter: AxiosAdapter = (config) => {
    if (new RegExp(`/(batches|messages)/${id}/jobs/counts$`).test(config.url ?? '')) {
      return Promise.resolve({ data: counts, status: 200, statusText: 'OK', headers: { 'x-warp-api': '1' }, config } as AxiosResponse);
    }

    return demo(config);
  };
  api.defaults.adapter = adapter;

  return render(
    <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/batches/detail/:id" element={<DetailPage />} />
          <Route path="/messages/detail/:id" element={<DetailPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('job detail progress', () => {
  it('counts a deleted batch child as done, so an ended batch reads 100%', async () => {
    const id = data.IDS.batch1;
    renderWithChildCounts(`/batches/detail/${id}`, id, { completed: 5, deleted: 1 });

    // No 'failed' key: the endpoint lists only states with children, so it is 0 here, not the detail's own count.
    const label = await screen.findByText('6/6 (100%)', {}, { timeout: 4000 });
    const bar = label.parentElement!.querySelector('div')!;
    expect(bar.querySelector('[data-segment="completed"]')).not.toBeNull();
    expect(bar.querySelector('[data-segment="deleted"]')).not.toBeNull();
  });

  // An empty answer is the endpoint's "no child jobs" (cleanup removed the last ones after the detail was read): the
  // card must follow it, not fall back to the detail's older counts while the table below shows none.
  it('drops the progress card when the counts answer that no children are left', async () => {
    const id = data.IDS.batch1;
    renderWithChildCounts(`/batches/detail/${id}`, id, {});

    await screen.findByText('History');
    await waitFor(() => expect(screen.queryByText('Progress')).toBeNull(), { timeout: 4000 });
  });

  it('counts a deleted message child as done beside a running one', async () => {
    const id = data.IDS.message1;
    renderWithChildCounts(`/messages/detail/${id}`, id, { completed: 1, deleted: 1, processing: 1, scheduled: 1 });

    expect(await screen.findByText('2/4 (50%)', {}, { timeout: 4000 })).toBeTruthy();
  });
});
