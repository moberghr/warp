import { describe, it, expect, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import type { AxiosResponse } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import * as data from '@/demo/data';
import { State } from '@/types';
import type { JobBridgeSourceModel, TraceJobModel } from '@/types';
import TracePage from './TracePage';

// The job graph's bridge wiring (#441): a queue node between the job that sent a message and the job it became, named
// with the topic it came through; skipped when the received job is drawn inside a container box.
const demo = createDemoAdapter(false);
const TOPIC = 'arn:aws:sns:us-east-1:000000000000:order-events';
const QUEUE = 'http://localhost:4576/000000000000/fulfilment-order-events';

afterEach(() => {
  api.defaults.adapter = demo;
});

const job = (id: string, over: Partial<TraceJobModel> = {}): TraceJobModel => ({
  id,
  kind: 1,
  type: 'Shop.OrderPaidEvent, Shop',
  handlerType: null,
  currentState: State.Completed,
  parentJobId: null,
  spawnedByJobId: null,
  createTime: '2026-12-04T12:00:00Z',
  ...over,
});

const source = (senderJobId: string): JobBridgeSourceModel => ({
  kind: 'sqs',
  address: QUEUE,
  messageId: 'm-1',
  sentAt: '2026-12-04T12:00:00Z',
  waitMs: 2,
  attempt: 1,
  senderJobId,
  senderJob: null,
  viaKind: 'sns',
  viaAddress: TOPIC,
  viaMessageId: 'n-1',
});

function renderTrace(jobs: TraceJobModel[]) {
  api.defaults.adapter = (config) => {
    const response = demo(config);
    if (!/^\/trace\//.test(config.url ?? '')) {
      return response;
    }

    return response.then((r): AxiosResponse => ({ ...r, data: { jobs, isTruncated: false } }));
  };
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[`/trace/${data.IDS.traceId}`]}>
        <Routes>
          <Route path="/trace/:traceId" element={<TracePage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('trace job graph bridge nodes', () => {
  it('draws the queue between the sender and the received job, with the topic it came through', async () => {
    renderTrace([
      job('s', { bridgeTarget: { kind: 'sns', address: TOPIC, messageId: 'n-1' } }),
      job('r', { type: 'Shop.RecordOrderPayment, Shop', bridgeSource: source('s') }),
    ]);

    expect(await screen.findByText('fulfilment-order-events')).toBeTruthy();
    expect(screen.getByTestId('broker-node-via').textContent).toBe('via SNS order-events');
    expect(screen.getByText('Through an external queue')).toBeTruthy();
  });

  it('draws no queue next to a job inside a container box', async () => {
    renderTrace([
      job('s', { bridgeTarget: { kind: 'sns', address: TOPIC, messageId: 'n-1' } }),
      job('batch', { kind: 3, type: 'Batch' }),
      job('r', { type: 'Shop.RecordOrderPayment, Shop', parentJobId: 'batch', bridgeSource: source('s') }),
      job('r2', { type: 'Shop.RecordOrderPayment, Shop', parentJobId: 'batch' }),
    ]);

    expect((await screen.findAllByText('RecordOrderPayment')).length).toBeGreaterThan(0);
    expect(screen.queryByText('fulfilment-order-events')).toBeNull();
  });
});
