import { describe, it, expect, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { AxiosError, type AxiosAdapter, type AxiosResponse } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import type { BridgeQueue } from '@/types/bridges';
import { RecentMessagesCard } from './RecentMessagesCard';

// The message tables' cell rules, against a stub server: the job link's label (its type, or its short id when the type
// is unknown), a job whose row is gone, a message with no job, the formatted wait, and the empty and error states.
const queue = (over: Partial<BridgeQueue>): BridgeQueue => ({
  id: 'q1',
  kind: 'sqs',
  address: 'https://queue.example/000000000000/orders',
  listeners: [],
  sentTo: false,
  stats: { received: 0, duplicates: 0, unmapped: 0, receiveFailures: 0, sent: 0, sendFailures: 0, waitP50Ms: null, waitP95Ms: null, sendP50Ms: null, sendP95Ms: null },
  ...over,
});

const listener = { name: 'sqs:orders', kind: 'sqs', address: 'q', queue: null, state: 'running' as const, instances: 1, lastReceiveAt: null, lastErrorAt: null };

const respond = (data: unknown): AxiosAdapter => (config) => Promise.resolve({ status: 200, statusText: 'OK', headers: {}, config, data } as AxiosResponse);

function renderCard(q: BridgeQueue) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter>
        <RecentMessagesCard queue={q} />
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('recent messages card', () => {
  afterEach(() => {
    api.defaults.adapter = createDemoAdapter(false);
  });

  it('labels a sent job by its short id when its type is unknown, and marks a job whose row is gone', async () => {
    api.defaults.adapter = respond({
      items: [
        { sentAt: new Date().toISOString(), typeName: 'OrderPlaced', jobId: '0193a7c2-0000-7000-8000-00000000abcd', jobState: null, jobType: null, sendMs: 119_500, messageId: 'm-1' },
      ],
      next: null,
    });

    renderCard(queue({ sentTo: true }));

    const row = (await screen.findByTestId('sent-messages')).querySelector('tbody tr')!;
    expect(row.querySelector('a')?.textContent).toBe('0000abcd');
    expect(row.textContent).toContain('cleaned up');
    expect(row.textContent).toContain('2m 0s');
  });

  it('shows a dash for a received message with no job', async () => {
    api.defaults.adapter = respond({
      items: [{ receivedAt: new Date().toISOString(), typeName: null, jobId: null, jobState: null, jobType: null, waitMs: null, messageId: 'm-2' }],
      next: null,
    });

    renderCard(queue({ listeners: [listener] }));

    const cells = (await screen.findByTestId('recent-messages')).querySelectorAll('tbody tr td');
    expect([...cells].map((x) => x.textContent).slice(1)).toEqual(['—', '—', '—', 'm-2']);
  });

  it('says so when nothing was received', async () => {
    api.defaults.adapter = respond({ items: [], next: null });

    renderCard(queue({ listeners: [listener] }));

    expect(await screen.findByText('No message received within the inbox retention.')).toBeTruthy();
  });

  it('says so when the messages cannot be loaded', async () => {
    api.defaults.adapter = (config) =>
      Promise.reject(new AxiosError('failed', 'ERR_BAD_RESPONSE', config, null, { status: 500, data: null, statusText: '', headers: {}, config } as AxiosResponse));

    renderCard(queue({ sentTo: true }));

    expect(await screen.findByText('Unable to load the messages.')).toBeTruthy();
  });
});
