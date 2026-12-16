import { describe, it, expect } from 'vitest';
import cases from '../../tests/Warp.Tests/ClientObservability/client-url-cases.json';
import source from '../../core/Warp.Http/ClientObservability/WarpClientScript.cs?raw';

// The browser script Warp serves at {IngestPath}/client.js. It has no build step of its own: the C# constant is the
// source, so these tests take it from there and run it against a small fake page. The URL cases are the ones the
// server's ClientUrlRedactorTests run.

const script = /public const string Content = """\n([\s\S]*?)\n""";/.exec(source)![1];
const SECRET_PAGE = '/success/SECRET';

interface SentEvent {
  type: string;
  name?: string;
  url: string;
  message?: string;
  stack?: string;
  breadcrumbs?: { type: string; data?: string }[];
  props?: Record<string, unknown>;
}
interface SentBatch { key: string; session: string; events: SentEvent[] }
interface Warp {
  log(level: string, message: string, props?: object): void;
  track(name: string, props?: object): void;
  beforeSend?: unknown;
}
type Handler = (event: unknown) => void;

function openPage({ config = {}, attributes = {}, pathname = SECRET_PAGE, warp }: {
  config?: object; attributes?: Record<string, string>; pathname?: string; warp?: object;
} = {}) {
  const posts: { body: string; batch: SentBatch }[] = [];
  const pageCalls: { url: string; headers: Headers }[] = [];
  const storage = new Map<string, string>();
  const handlers: Record<string, Handler> = {};
  const timers: (() => void)[] = [];
  const origin = 'https://shop.example';
  const location = { href: origin + pathname, origin, pathname };
  const endpoint = `${origin}/warp/ingest`;
  const attrs: Record<string, string> = { 'data-key': 'pk', 'data-endpoint': endpoint, ...attributes };
  const on = (type: string, handler: Handler) => { handlers[type] = handler; };

  const nativeFetch = (url: string, init: RequestInit) => {
    if (url === endpoint) {
      posts.push({ body: init.body as string, batch: JSON.parse(init.body as string) });
    } else {
      pageCalls.push({ url, headers: new Headers(init?.headers) });
    }
    return Promise.resolve({ status: 200 });
  };
  const window: { warp?: object; fetch: typeof nativeFetch; addEventListener: typeof on } =
    { warp, fetch: nativeFetch, addEventListener: on };
  const history = { pushState: (...args: unknown[]) => { void args; } };

  new Function(
    'window', 'document', 'location', 'history', 'sessionStorage', 'fetch', 'addEventListener', 'setTimeout',
    script.replace('/*warp-config*/{}', JSON.stringify(config)),
  )(
    window,
    { currentScript: { getAttribute: (name: string) => attrs[name] ?? null, src: '' }, addEventListener: on, baseURI: location.href },
    location,
    history,
    { getItem: (key: string) => storage.get(key) ?? null, setItem: (key: string, value: string) => storage.set(key, value) },
    nativeFetch,
    on,
    (callback: () => void) => timers.push(callback),
  );

  return {
    warp: window.warp as Warp,
    posts, pageCalls, storage, handlers, history,
    fetch: (url: string) => window.fetch(url, {}),
    fail: (message: string, stack?: string) => handlers.error({ message, error: { name: 'TypeError', message, stack } }),
    send: () => {
      timers.splice(0).forEach(run => run());
      return posts.at(-1)?.batch.events ?? [];
    },
  };
}

const patterns = { urls: cases.rules };

describe('URL patterns', () => {
  it.each(cases.urlInputs)('URL: $name', ({ input, expected }) => {
    const page = openPage({ config: patterns, warp: { beforeSend: (event: SentEvent) => ({ ...event, url: input }) } });
    page.warp.track('x');
    expect(page.send()[0].url).toBe(expected);
  });

  it.each(cases.textInputs)('text: $name', ({ input, expected }) => {
    const page = openPage({ config: patterns });
    page.warp.log('info', input);
    expect(page.send()[0].message).toBe(expected);
  });

  it('keep a secret out of everything a page sends', async () => {
    const page = openPage({ config: patterns });

    await page.fetch('/api/orders/public/SECRET?x=SECRET');
    page.history.pushState(null, '', '/success/SECRET?step=2#SECRET');
    page.history.pushState(null, '', 'SECRET?step=3');
    page.fail(`cannot load ${SECRET_PAGE}`, `TypeError\n    at pay (https://shop.example${SECRET_PAGE}:12:34)`);
    page.warp.track('opened', { link: `https://shop.example${SECRET_PAGE}` });
    const events = page.send();

    expect(events.map(x => x.type)).toEqual(['request', 'error', 'event']);
    expect(page.posts.map(x => x.body).join()).not.toContain('SECRET');
    expect(events[0].url).toBe('/api/orders/public/{key}/{**rest}');
    expect(events[1].stack).toBe('TypeError\n    at pay (https://shop.example/success/{key}');
    expect(events[1].breadcrumbs!.map(x => x.data)).toEqual([
      'GET /api/orders/public/{key}/{**rest} -> 200', '/success/{key}', '/success/{key}',
    ]);
  });
});

describe('breadcrumb URLs with patterns set', () => {
  it.each([
    ['/success/./SECRET?x=1', '/success/{key}'],
    ['/x/../success/SECRET', '/success/{key}'],
    ['\\success\\SECRET', '/success/{key}'],
    ['https://shop.example/./success/SECRET', 'https://shop.example/success/{key}'],
    ['//cdn.example/lib.js?v=1', 'https://cdn.example/lib.js'],
    ['/orders', '/orders'],
  ])('are read as the browser reads them: %s', (url, expected) => {
    const page = openPage({ config: patterns });
    page.history.pushState(null, '', url);
    page.fail('x');
    expect(page.send()[0].breadcrumbs![0].data).toBe(expected);
  });
});

describe('without options', () => {
  it('sends page and request URLs as they are, and breadcrumbs without query or fragment', async () => {
    const page = openPage();

    await page.fetch('/api/orders/5?x=1');
    page.history.pushState(null, '', '/orders?token=abc#tab');
    page.history.pushState(null, '', undefined);
    page.fail('GET /orders?x=1');
    const [request, error] = page.send();

    expect(request).toMatchObject({ type: 'request', name: 'GET', url: '/api/orders/5', props: { status: 200 } });
    expect(error).toMatchObject({ url: SECRET_PAGE, message: 'GET /orders?x=1' });
    expect(error.breadcrumbs!.map(x => x.data)).toEqual(['GET /api/orders/5 -> 200', '/orders', undefined]);
    expect(page.pageCalls[0].headers.has('traceparent')).toBe(true);
    expect(page.storage.get('warp.session')).toBe(page.posts[0].batch.session);
  });
});

describe('beforeSend', () => {
  it('changes an event', () => {
    const page = openPage();
    page.warp.beforeSend = (event: SentEvent) => { event.message = 'changed'; return event; };
    page.warp.log('info', 'original');
    expect(page.send()[0].message).toBe('changed');
  });

  it.each([
    ['null', () => null],
    ['nothing', () => undefined],
    ['an error', () => { throw new Error('hook failed'); }],
  ])('drops the event on %s, and posts nothing when none is left', (_, hook) => {
    const page = openPage({ warp: { beforeSend: hook } });
    page.warp.log('info', 'x');
    page.send();
    expect(page.posts).toHaveLength(0);
  });

  it('cannot put back a URL that a pattern covers', () => {
    const page = openPage({ config: patterns, warp: { beforeSend: (event: SentEvent) => ({ ...event, message: SECRET_PAGE }) } });
    page.warp.log('info', 'x');
    expect(page.send()[0].message).toBe('/success/{key}');
  });
});

// Each switch works from the server's options and from the page's script tag.
describe.each([
  ['server options', { config: { requests: false, breadcrumbs: false, persistSession: false } }],
  ['script tag', { attributes: { 'data-capture-requests': 'false', 'data-capture-breadcrumbs': 'false', 'data-persist-session': 'false' } }],
])('captures switched off by the %s', (_, options) => {
  it('leaves fetch alone, keeps no breadcrumbs and stores nothing', async () => {
    const page = openPage(options);

    await page.fetch('/api/orders');
    page.history.pushState(null, '', '/orders');
    page.fail('x');
    const events = page.send();

    expect(events.map(x => x.type)).toEqual(['error']);
    expect(events[0].breadcrumbs).toBeUndefined();
    expect(page.pageCalls[0].headers.has('traceparent')).toBe(false);
    expect(page.storage.size).toBe(0);
    expect(page.posts[0].batch.session).toBeTruthy();
  });
});
