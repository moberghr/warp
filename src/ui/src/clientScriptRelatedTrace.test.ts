import { describe, it, expect } from 'vitest';
import source from '../../core/Warp.Http/ClientObservability/WarpClientScript.cs?raw';

// The browser script Warp serves at {IngestPath}/client.js, taken from the C# constant and run against a small fake page.
const script = /public const string Content = """\n([\s\S]*?)\n""";/.exec(source)![1];
const ORIGIN = 'https://shop.example';
const ENDPOINT = `${ORIGIN}/warp/ingest`;

interface SentEvent { type: string; traceId?: string }
type Answer = number | Error;

function openPage() {
  const sent: SentEvent[] = [];
  const handlers: Record<string, (event: unknown) => void> = {};
  const timers: (() => void)[] = [];
  const answers: Record<string, Answer> = {};
  const on = (type: string, handler: (event: unknown) => void) => { handlers[type] = handler; };
  const clock = { now: 1_000_000 };
  const page = {
    addEventListener: on,
    fetch: (input: string | URL, init: RequestInit) => {
      const url = String(input);
      if (url === ENDPOINT) sent.push(...(JSON.parse(init.body as string) as { events: SentEvent[] }).events);
      const answer = answers[url] ?? 200;
      return answer instanceof Error ? Promise.reject(answer) : Promise.resolve({ status: answer });
    },
  };
  const attributes: Record<string, string> = { 'data-key': 'pk', 'data-endpoint': ENDPOINT };
  const FakeDate = class extends Date { static now() { return clock.now; } };

  // `with`: a bare fetch in the script is window.fetch, so its own posts go through the wrapper as in a browser.
  new Function('window', 'document', 'location', 'history', 'sessionStorage', 'addEventListener', 'setTimeout', 'Date', `with (window) {${script}}`)(
    page,
    { currentScript: { getAttribute: (name: string) => attributes[name] ?? null, src: '' }, addEventListener: on, baseURI: ORIGIN },
    { href: `${ORIGIN}/cart`, origin: ORIGIN, pathname: '/cart' },
    { pushState: () => undefined },
    { getItem: () => null, setItem: () => undefined },
    on,
    (callback: () => void) => timers.push(callback),
    FakeDate,
  );

  const flush = async () => {
    timers.splice(0).forEach((run) => run());
    await Promise.resolve();
    await Promise.resolve();
  };

  return {
    clock,
    flush,
    call: async (url: string | URL, answer: Answer, headers?: Record<string, string>) => {
      answers[String(url)] = answer;
      await page.fetch(url, { headers }).catch(() => undefined);
    },
    /** Throws an error in the page and returns the two events the server gets: the last request and the error. */
    fail: async () => {
      handlers.error({ message: 'boom', error: { name: 'TypeError', message: 'boom' } });
      await flush();
      return { request: sent.filter((x) => x.type === 'request').at(-1), error: sent.filter((x) => x.type === 'error').at(-1)! };
    },
    reject: async () => {
      handlers.unhandledrejection({ reason: new Error('boom') });
      await flush();
      return sent.filter((x) => x.type === 'error').at(-1)!;
    },
    failIngest: (status: number) => { answers[ENDPOINT] = status; },
  };
}

describe('the trace id of a request whose page set its own traceparent', () => {
  it('is the one in that header, for the request and the error after it', async () => {
    const page = openPage();
    const own = '4bf92f3577b34da6a3ce929d0e0e4736';
    await page.call('/api/checkout', 500, { traceparent: `00-${own}-00f067aa0ba902b7-01` });

    const { request, error } = await page.fail();
    expect(request!.traceId).toBe(own);
    expect(error.traceId).toBe(own);
  });

  it.each([
    'not-a-trace',
    `00-${'0'.repeat(32)}-00f067aa0ba902b7-01`,
    'ff-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01',
    `00-4bf92f3577b34da6a3ce929d0e0e4736-${'0'.repeat(16)}-01`,
    '00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7',
    '00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-1',
    '00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01-extra',
    '00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b-01',
    '01-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01x',
  ])('is not reported when the header is invalid: %s', async (traceparent) => {
    const page = openPage();
    await page.call('/api/checkout', 500, { traceparent });

    const { request, error } = await page.fail();
    expect(request).toBeDefined();
    expect(request!.traceId).toBeUndefined();
    expect(error.traceId).toBeUndefined();
  });
});

describe('the trace id of a request whose page set a header of a later version', () => {
  it('is the one in that header, whatever follows the flags', async () => {
    const page = openPage();
    const own = '4bf92f3577b34da6a3ce929d0e0e4736';
    await page.call('/api/checkout', 500, { traceparent: `01-${own}-00f067aa0ba902b7-01-more` });

    expect((await page.fail()).error.traceId).toBe(own);
  });
});

describe('the trace an error is possibly related to', () => {
  it('is not that of a failed call to another origin, given as a URL object', async () => {
    const page = openPage();
    await page.call(new URL('https://other.example/api/pay'), 500);

    const { request, error } = await page.fail();
    expect(request!.traceId).toBeUndefined();
    expect(error.traceId).toBeUndefined();
  });

  it('is missing when a later failure had no usable trace', async () => {
    const page = openPage();
    await page.call('/api/checkout', 500);
    await page.call('/api/cart', 503, { traceparent: 'not-a-trace' });

    expect((await page.fail()).error.traceId).toBeUndefined();
  });

  it('is the one of the request that just failed', async () => {
    const page = openPage();
    await page.call('/api/checkout', 500);

    const { request, error } = await page.fail();
    expect(error.traceId).toMatch(/^[0-9a-f]{32}$/);
    expect(error.traceId).toBe(request!.traceId);
    expect((await page.reject()).traceId).toBe(request!.traceId);
  });

  it('is also given for a request without an answer', async () => {
    const page = openPage();
    await page.call('/api/checkout', new TypeError('Failed to fetch'));

    const { request, error } = await page.fail();
    expect(error.traceId).toBe(request!.traceId);
  });

  it('is missing when no request failed, or the page aborted it', async () => {
    const page = openPage();
    await page.call('/api/cart', 200);
    await page.call('/api/search', 404);
    await page.call('/api/search', Object.assign(new Error('aborted'), { name: 'AbortError' }));

    expect((await page.fail()).error.traceId).toBeUndefined();
  });

  it('is missing once the failure is more than 30 seconds old', async () => {
    const page = openPage();
    await page.call('/api/checkout', 503);
    page.clock.now += 30_000;

    expect((await page.fail()).error.traceId).toBeUndefined();
  });

  it('is never the one of the script\'s own post', async () => {
    const page = openPage();
    page.failIngest(503);
    await page.fail();

    expect((await page.fail()).error.traceId).toBeUndefined();
  });

  it('is never the one of another site, which gets no trace header', async () => {
    const page = openPage();
    await page.call('https://other.example/api', 500);

    expect((await page.fail()).error.traceId).toBeUndefined();
  });
});
