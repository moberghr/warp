import { describe, it, expect, beforeAll, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { AxiosError, type AxiosAdapter, type AxiosResponse } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import TraceWaterfall from './TraceWaterfall';

// An adapter that rejects every request with a real AxiosError carrying the given HTTP status — exercising the
// component's actual error branch (isAxiosError + response.status), which distinguishes 404 from a real error.
const statusAdapter =
  (status: number): AxiosAdapter =>
  (config) =>
    Promise.reject(
      new AxiosError('failed', 'ERR_BAD_RESPONSE', config, null, { status, data: null, statusText: '', headers: {}, config } as AxiosResponse),
    );

// The unified trace waterfall renders every span source for a trace (§8.28), from the demo mock. Proves the
// "single screen for a trace" shows client + server + jobs + outbound and links spans to their detail.
beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

function renderWaterfall() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter>
        <TraceWaterfall traceId="4bf92f3577b34da6a3ce929d0e0e4736" />
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('trace waterfall', () => {
  it('renders every span source for the trace', async () => {
    renderWaterfall();

    // Client + server request (same name → two rows), a job (short name), and the outbound call — one screen.
    expect((await screen.findAllByText('POST /api/checkout')).length).toBeGreaterThanOrEqual(2);
    expect(await screen.findByText('ProcessOrderRequest')).toBeTruthy();      // job (short-named)
    expect(await screen.findByText('payments.Charge')).toBeTruthy();          // outbound adapter call
  });

  it('links a job span to its detail', async () => {
    renderWaterfall();

    const jobLink = await screen.findByText('ProcessOrderRequest');
    expect(jobLink.closest('a')?.getAttribute('href')).toContain('/detail/');
  });

  it('draws the external queue a bridged message waited in, by kind and short name, without a link', async () => {
    renderWaterfall();

    const queue = await screen.findByText('SQS order-events');
    expect(queue.closest('a')).toBeNull();
    expect(screen.getByText('queue')).toBeTruthy();
    expect(screen.getByText(/1 queue/)).toBeTruthy();
  });
});

describe('trace waterfall across a topic', () => {
  afterEach(() => {
    api.defaults.adapter = createDemoAdapter(false);
  });

  it('names a queue span reached through a topic by both, topic first', async () => {
    const now = new Date().toISOString();
    api.defaults.adapter = (config) =>
      Promise.resolve({
        status: 200,
        statusText: 'OK',
        headers: {},
        config,
        data: {
          traceId: '4bf92f3577b34da6a3ce929d0e0e4736',
          spans: [
            {
              source: 'broker',
              id: 'b0000000-0000-0000-0000-000000000001',
              name: 'http://localhost:4576/000000000000/fulfilment-order-events',
              brokerKind: 'sqs',
              brokerViaKind: 'sns',
              brokerViaAddress: 'arn:aws:sns:us-east-1:000000000000:order-events',
              startTime: now,
              durationMs: 120,
              status: 'Received',
              isError: false,
              parentId: null,
            },
          ],
          jobCount: 0,
          endpointCount: 0,
          adapterCount: 0,
          clientCount: 0,
          brokerCount: 1,
          errorCount: 0,
          isTruncated: false,
        },
      } as AxiosResponse);
    renderWaterfall();

    expect(await screen.findByText('SNS order-events → SQS fulfilment-order-events')).toBeTruthy();
  });
});

describe('trace waterfall failure states', () => {
  afterEach(() => {
    api.defaults.adapter = createDemoAdapter(false);
  });

  it('surfaces a non-404 fetch failure instead of rendering blank', async () => {
    api.defaults.adapter = statusAdapter(500);
    renderWaterfall();

    expect(await screen.findByText(/couldn't load the trace waterfall/i)).toBeTruthy();
  });

  it('renders nothing (not an error) for a 404 — the expected empty-trace case', async () => {
    api.defaults.adapter = statusAdapter(404);
    const { container } = renderWaterfall();

    // The waterfall yields to the job graph below; no error strip.
    await new Promise((r) => setTimeout(r, 0));
    expect(screen.queryByText(/couldn't load/i)).toBeNull();
    expect(container.querySelector('.text-destructive')).toBeNull();
  });
});
