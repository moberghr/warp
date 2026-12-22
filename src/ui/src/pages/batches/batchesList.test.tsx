import { describe, it, expect, beforeAll, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import api from '@/api/client';
import type { AxiosResponse, InternalAxiosRequestConfig } from 'axios';
import { createDemoAdapter } from '@/demo/adapter';
import { State } from '@/types';
import * as data from '@/demo/data';
import BatchesPage from './BatchesPage';

// #323: the batch list showed only id + progress, so with several batches running nobody could tell
// which was which. The name (stored in Type) and the queue are now on every row.
beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

function renderList() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={['/batches']}>
        <Routes>
          <Route path="/batches" element={<BatchesPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

function rowById(id: string) {
  const link = screen.getAllByRole('link').find((x) => x.getAttribute('href') === `/detail/${id}`);

  return link?.closest('tr') as HTMLTableRowElement;
}

describe('batch list', () => {
  it('shows each batch name and queue in its row', async () => {
    renderList();

    await screen.findAllByText('Departure seat sync');
    const named = data.getBatches().find((x) => x.type === 'Departure seat sync' && x.queue === 'bulk');
    expect(named).toBeDefined();

    const row = rowById(named!.id);
    expect(row.textContent).toContain('Departure seat sync');
    expect(row.textContent).toContain('bulk');
  });

  it('shows a dash for a batch published without a name', async () => {
    renderList();

    await screen.findAllByText('Departure seat sync');
    const unnamed = data.getBatches().find((x) => x.type == null);
    expect(unnamed).toBeDefined();

    const row = rowById(unnamed!.id);
    const nameCell = row.querySelectorAll('td')[1] as HTMLElement;
    expect(nameCell.textContent).toBe('—');
  });
});

// A deleted child is settled, as the Orchestrator counts it (a cancelled batch child, a deleted message child), so a
// batch that has ended reads 100% and its bar fills: completed, failed and deleted segments side by side.
describe('batch list progress', () => {
  afterEach(() => {
    api.defaults.adapter = createDemoAdapter(false);
  });

  it('counts a deleted child as done, so an ended batch reads 100%', async () => {
    const batch = {
      ...data.getBatches()[0],
      currentState: State.Completed,
      totalJobs: 6,
      completedJobs: 4,
      failedJobs: 1,
      deletedJobs: 1,
    };
    api.defaults.adapter = (config: InternalAxiosRequestConfig) => Promise.resolve({
      data: { items: [batch], totalCount: 1, page: 0, pageSize: 20, pageCount: 1 },
      status: 200,
      statusText: 'OK',
      headers: { 'x-warp-api': '1' },
      config,
    } as AxiosResponse);
    renderList();

    const row = await screen.findByText('6/6 (100%)');
    const bar = row.closest('div')!.querySelector('div')!;
    expect(bar.querySelector('[data-segment="deleted"]')).not.toBeNull();
    expect(bar.querySelectorAll('[data-segment]')).toHaveLength(3);
  });
});
