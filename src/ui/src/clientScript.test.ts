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
interface SentBatch { key?: string; app?: string; session: string; release?: string; events: SentEvent[] }
interface Warp {
  log(level: string, message: string, props?: object): void;
  track(name: string, props?: object): void;
  beforeSend?: unknown;
}
type Handler = (event: unknown) => void;

function openPage({ config = {}, attributes = {}, pathname = SECRET_PAGE, warp, baseURI, hasFetch = true, refused = false }: {
  config?: object; attributes?: Record<string, string>; pathname?: string; warp?: object; baseURI?: string; hasFetch?: boolean; refused?: boolean;
} = {}) {
  const posts: { body: string; batch: SentBatch; headers: Headers }[] = [];
  const pageCalls: { url: string | URL | Request; headers: Headers }[] = [];
  const beacons: string[] = [];
  let caught = 0;
  const storage = new Map<string, string>();
  const handlers: Record<string, Handler> = {};
  const timers: (() => void)[] = [];
  const origin = 'https://shop.example';
  const location = { href: origin + pathname, origin, pathname };
  const endpoint = `${origin}/warp/ingest`;
  const attrs: Record<string, string> = { 'data-endpoint': endpoint, ...attributes };
  const on = (type: string, handler: Handler) => { handlers[type] = handler; };

  const nativeFetch = (url: string | URL | Request, init: RequestInit) => {
    if (url === endpoint) {
      posts.push({ body: init.body as string, batch: JSON.parse(init.body as string), headers: new Headers(init.headers) });
      // What fetch does when a preflight is refused. The page hears of it only if nobody catches it.
      if (refused) {
        const failed = new Promise<{ status: number }>(() => undefined);
        failed.catch = () => { caught++; return failed as Promise<never>; };
        return failed;
      }
    } else {
      pageCalls.push({ url, headers: new Headers(init?.headers) });
    }
    return Promise.resolve({ status: 200 });
  };
  const window: { warp?: object; fetch: typeof nativeFetch; addEventListener: typeof on } =
    { warp, fetch: nativeFetch, addEventListener: on };
  const navigate = (_state: unknown, _title: string, url?: string) => {
    if (url === undefined) { return; }
    const { href, pathname: path } = new URL(url, baseURI ?? location.href);
    location.href = href;
    location.pathname = path;
  };
  const history = { pushState: navigate, replaceState: navigate };

  new Function(
    'window', 'document', 'location', 'history', 'sessionStorage', 'fetch', 'addEventListener', 'setTimeout', 'navigator',
    script.replace('/*warp-config*/{}', JSON.stringify(config)),
  )(
    window,
    { currentScript: { getAttribute: (name: string) => attrs[name] ?? null, src: '' }, addEventListener: on, get baseURI() { return baseURI ?? location.href; } },
    location,
    history,
    { getItem: (key: string) => storage.get(key) ?? null, setItem: (key: string, value: string) => storage.set(key, value) },
    hasFetch ? nativeFetch : undefined,
    on,
    (callback: () => void) => timers.push(callback),
    { sendBeacon: (url: string) => beacons.push(url) },
  );

  return {
    warp: window.warp as Warp,
    caught: () => caught,
    posts, pageCalls, beacons, storage, location, handlers, history,
    fetch: (url: string | URL | Request, init: RequestInit = {}) => window.fetch(url, init),
    fail: (message: string, stack?: string) => handlers.error({ message, error: { name: 'TypeError', message, stack } }),
    send: () => {
      timers.splice(0).forEach(run => run());
      return posts.at(-1)?.batch.events ?? [];
    },
  };
}

const patterns = { urls: cases.patterns };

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

  it.each(cases.valueInputs)('values of the URLs: $name', ({ urls, input, expected }) => {
    const page = openPage({ config: patterns, pathname: '/orders', warp: { beforeSend: (event: SentEvent) => ({ ...event, breadcrumbs: urls.map(data => ({ type: 'navigation', data })) }) } });
    page.warp.log('info', input);
    // A breadcrumb keeps no query, so a URL inside one is only seen in the page's own address.
    if (urls[0].includes('?')) { page.location.href = `https://shop.example${urls[0]}`; page.warp.log('info', input); }
    expect(page.send().at(-1)!.message).toBe(expected);
  });

  it('remember the key of a page after the page has moved on', () => {
    const page = openPage({ config: patterns, pathname: '/success/SECRET1' });
    page.location.href = 'https://shop.example/orders';
    page.location.pathname = '/orders';
    page.warp.track('late SECRET1', { SECRET1: { href: 'success/SECRET1' } });
    const [event] = page.send();
    expect(event).toMatchObject({ name: 'late {key}', url: '/orders', props: { '{key}': { href: 'success/{key}' } } });
  });

  it('keep the remembered keys in memory: not stored in the browser, and not sent', () => {
    const page = openPage({ config: patterns, pathname: '/success/SECRET1' });
    page.history.pushState({}, '', '/files/OTHER-SECRET2');
    page.fail('SECRET1 and OTHER-SECRET2');
    page.send();
    expect([...page.storage.keys()]).toEqual(['warp.session']);
    expect(JSON.stringify([...page.storage])).not.toContain('SECRET');
    expect(page.posts).toHaveLength(1);
    expect(page.posts[0].body).not.toContain('SECRET');
    expect(Object.keys(page.posts[0].batch).filter(name => name !== 'release').sort()).toEqual(['events', 'session']);
    // The other places a browser offers.
    expect(script).not.toMatch(/localStorage|indexedDB|document\.cookie|caches\b|window\.name/);
  });

  it('take the key of a request, also one the pattern sees only once the URL is resolved', async () => {
    const page = openPage({ config: patterns, pathname: '/orders', baseURI: 'https://shop.example/api/orders/' });
    await page.fetch('public/SECRET1?x=1');
    page.fail('SECRET1 failed');
    expect(page.send()[1].message).toBe('{key} failed');
  });

  it('leave the fields alone that the server reads as one of a few words, or measures with', async () => {
    const traceId = '0123456789abcdef0123456789abcdef';
    const page = openPage({
      config: { urls: ['/orders/{id}'] }, pathname: '/orders/456789abcdef',
      warp: { beforeSend: (event: SentEvent) => ({ ...event, traceId, value: 456789, level: 'information' }) },
    });
    for (const word of ['request', 'navigation', 'information', '456789']) { page.history.pushState(null, '', `/orders/${word}`); }
    await page.fetch('/api/x');
    page.fail('456789');
    const events = page.send();
    expect(events.map(x => x.type)).toEqual(['request', 'error']);
    expect(events[1]).toMatchObject({ level: 'information', traceId, value: 456789, message: '{id}' });
    expect(events[1].breadcrumbs!.map(x => x.type)).toEqual(['navigation', 'navigation', 'navigation', 'navigation', 'fetch']);
  });

  it('clean those fields when they hold something else', () => {
    const page = openPage({ config: patterns, warp: { beforeSend: (event: SentEvent) => ({ ...event, type: SECRET_PAGE, level: SECRET_PAGE, traceId: SECRET_PAGE, value: SECRET_PAGE, breadcrumbs: [{ type: SECRET_PAGE }] }) } });
    page.warp.log('info', 'x');
    page.send();
    expect(page.posts[0].body).not.toContain('SECRET');
  });

  it('replace a number that a URL holds, as a whole', () => {
    const page = openPage({ config: { urls: ['/orders/{id}'] }, pathname: '/orders/12345678' });
    page.warp.track('paid', { orderId: 12345678, arr: [12345678], other: 123456789, n: 5 });
    expect(page.send()[0].props).toEqual({ orderId: '{id}', arr: ['{id}'], other: 123456789, n: 5 });
  });

  it('keep every value when property names become the same', () => {
    const page = openPage({ config: { urls: ['/success/{key}'] }, pathname: '/success/SECRET1' });
    page.warp.track('x', { SECRET1: 1, '{key}': 2, '{key} (2)': 3, '/success/a': 4, '/success/b': 5 });
    expect(page.send()[0].props).toEqual({ '{key}': 1, '{key} (2)': 2, '{key} (2) (2)': 3, '/success/{key}': 4, '/success/{key} (2)': 5 });
  });

  describe.each([
    ['on', {}],
    ['off', { requests: false, breadcrumbs: false }],
  ])('take the key of a page that had no event, with captures %s', (_, captures) => {
    it.each(['pushState', 'replaceState'] as const)('%s', method => {
      const page = openPage({ config: { ...patterns, ...captures }, pathname: '/cart' });
      page.history[method](null, '', '/success/Zk3x9abc');
      page.history[method](null, '', '/home');
      page.fail('order Zk3x9abc failed');
      expect(page.send()[0].message).toBe('order {key} failed');
    });

    it.each(['popstate', 'hashchange'])('%s', type => {
      const page = openPage({ config: { ...patterns, ...captures }, pathname: '/cart' });
      page.location.href = 'https://shop.example/#/success/Zk3x9abc';
      page.handlers[type]({});
      page.location.href = 'https://shop.example/home';
      page.fail('order Zk3x9abc failed');
      expect(page.send()[0].message).toBe('order {key} failed');
    });
  });

  it('never throw into the page, and keep working, on a URL that is not valid text', () => {
    const page = openPage({ config: patterns, warp: { beforeSend: (event: SentEvent) => ({ ...event, url: '/success/SECRET1\ud83d' }) } });
    page.warp.log('info', 'first');
    expect(page.send()).toHaveLength(1);
    page.location.href = 'https://shop.example/success/SECRET2\ud83d';
    page.warp.log('info', 'second');
    page.history.pushState(null, '', '/success/SECRET3');
    page.warp.log('info', 'third SECRET3');
    expect(page.send().map(x => x.message)).toEqual(['second', 'third {key}']);
    expect(() => page.warp.log('info', Object.create(null))).not.toThrow();
    expect(() => page.warp.track(Object.create(null))).not.toThrow();
  });

  it('take one pass over a text, however many values are known', () => {
    const page = openPage({ config: patterns, pathname: '/orders' });
    for (let i = 0; i < 200; i++) { page.history.pushState(null, '', `/success/${i.toString(36)}-SECRET-${i}`); }
    for (let i = 0; i < 100; i++) { page.warp.log('info', 'the quick brown fox 12 '.repeat(2800)); }
    const started = performance.now();
    page.send();
    const took = performance.now() - started;
    expect(page.posts).toHaveLength(1);
    expect(took).toBeLessThan(1000);
  });

  it.each([
    ['navigation', '/success/SEC RET', '/success/{key}'],
    ['navigation', '/orders?token=x -> SECRET', '/orders'],
    ['navigation', '/orders?token=x -> 200', '/orders'],
    ['fetch', 'GET /success/SEC RET -> 200', 'GET /success/{key} -> 200'],
    ['fetch', 'GET /orders?token=x -> SECRET', 'GET /orders'],
    ['click', 'A#x -> y', 'A#x -> y'],
  ])('read the data of a %s breadcrumb as the URL it is: %s', (type, data, expected) => {
    const page = openPage({ config: patterns, warp: { beforeSend: (event: SentEvent) => ({ ...event, breadcrumbs: [{ type, data }] }) } });
    page.fail('x');
    expect(page.send()[0].breadcrumbs![0].data).toBe(expected);
  });

  // The browser's own thread runs this, so a crafted path must not be able to hold it up.
  it.each(cases.longInputs)('take linear time: $name', ({ start, repeat }) => {
    const page = openPage({ config: patterns });
    page.warp.log('info', start + repeat.repeat(64 * 1024 / repeat.length));
    const started = performance.now();
    page.send();
    expect(performance.now() - started).toBeLessThan(1000);
  });

  it('cover property names and the session, leave out a release that repeats a secret, and leave the ingest key alone', () => {
    const page = openPage({ config: patterns, attributes: { 'data-release': SECRET_PAGE, 'data-key': '/success/pk' } });
    page.storage.set('warp.session', SECRET_PAGE);
    page.warp.track('x', { [SECRET_PAGE]: { [SECRET_PAGE]: [SECRET_PAGE] }, ['__proto__']: 1, at: new Date(0), left: undefined });
    page.send();

    expect(page.posts[0].body).not.toContain('SECRET');
    expect(page.posts[0].batch).toMatchObject({ key: '/success/pk' });
    expect(page.posts[0].batch).not.toHaveProperty('release');
    expect(page.posts[0].batch.events[0].props).toMatchObject({
      '/success/{key}': { '/success/{key}': ['/success/{key}'] }, at: '1970-01-01T00:00:00.000Z',
    });
    expect(page.posts[0].batch.events[0].props).not.toHaveProperty('left');
  });

  it.each([
    [SECRET_PAGE, 0],
    ['/orders', 1],
  ])('keep the referrer of a beacon from carrying the page URL: %s', (pathname, sent) => {
    const page = openPage({ config: patterns, pathname, hasFetch: false });
    page.warp.log('info', 'x');
    page.send();
    expect(page.beacons).toHaveLength(sent);
  });

  it('match a request the page makes relative to its <base>', async () => {
    const page = openPage({ config: patterns, pathname: '/page/index', baseURI: 'https://shop.example/api/orders/' });
    await page.fetch('public/SECRET');
    page.fail('x');
    const [request, error] = page.send();
    expect(request.url).toBe('/api/orders/public/{key}/{**rest}');
    expect(error.breadcrumbs![0].data).toBe('GET /api/orders/public/{key}/{**rest} -> 200');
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

describe('the name of the frontend', () => {
  it.each([{}, patterns])('is data-app, with no key, with options %j', (config) => {
    const page = openPage({ config, attributes: { 'data-app': 'shop-web' } });
    page.warp.track('x');
    page.send();
    expect(page.posts[0].batch.app).toBe('shop-web');
    expect(page.posts[0].batch).not.toHaveProperty('key');
    expect(page.posts[0].headers.has('x-warp-key')).toBe(false);
  });

  it('is left out when it repeats a secret of the URL, so the events are not refused', () => {
    const page = openPage({ config: patterns, attributes: { 'data-app': 'SECRET1' }, pathname: '/success/SECRET1' });
    page.warp.track('x');
    expect(page.send()).toHaveLength(1);
    expect(page.posts[0].batch).not.toHaveProperty('app');
    expect(page.posts[0].body).not.toContain('SECRET1');
  });

  it('can still come from an obsolete key', () => {
    const page = openPage({ attributes: { 'data-key': 'pk' } });
    page.warp.track('x');
    page.send();
    expect(page.posts[0].batch.key).toBe('pk');
    expect(page.posts[0].headers.get('x-warp-key')).toBe('pk');
  });
});

it('a refused post is caught, so it is not reported as an error of the page', () => {
  const page = openPage({ refused: true });
  page.warp.track('x');
  page.send();
  expect(page.caught()).toBe(1);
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
    expect(error).toMatchObject({ url: '/orders', message: 'GET /orders?x=1' });
    expect(error.breadcrumbs!.map(x => x.data)).toEqual(['GET /api/orders/5 -> 200', '/orders', undefined]);
    expect(page.pageCalls[0].headers.has('traceparent')).toBe(true);
    expect(page.storage.get('warp.session')).toBe(page.posts[0].batch.session);
  });
});

describe('a <base> on another origin', () => {
  it('gets no trace or session headers on a relative call', async () => {
    const page = openPage({ baseURI: 'https://cdn.example/' });
    await page.fetch('lib.js');
    expect(page.pageCalls[0].headers.has('traceparent')).toBe(false);
    expect(page.pageCalls[0].headers.has('baggage')).toBe(false);
  });
});

describe('the trace and session headers of a request', () => {
  const OTHER = 'https://other.example/api/pay';
  const OWN = 'https://shop.example/api/cart';

  it.each([
    ['a string', OTHER],
    ['a URL object', new URL(OTHER)],
    ['a Request', new Request(OTHER)],
    ['a protocol-relative string', '//other.example/api/pay'],
    ['an object whose text is the URL', { toString: () => OTHER } as unknown as string],
  ])('are not added for another origin given as %s', async (_shape, input) => {
    const page = openPage();
    await page.fetch(input);

    const [call] = page.pageCalls;
    expect(call.url).toBe(input);
    expect([...call.headers.keys()]).toEqual([]);
    expect(page.send()[0]).toMatchObject({ type: 'request', url: '/api/pay' });
    expect(page.send()[0]).not.toHaveProperty('traceId');
  });

  it('leave the own headers of a cross-origin call as they are', async () => {
    const page = openPage();
    await page.fetch(new URL(OTHER), { headers: { accept: 'text/plain' } });
    expect([...page.pageCalls[0].headers]).toEqual([['accept', 'text/plain']]);
  });

  it.each([
    ['a relative string', '/api/cart'],
    ['an absolute string', OWN],
    ['a URL object', new URL(OWN)],
    ['a Request', new Request(OWN, { headers: { accept: 'text/plain' } })],
  ])('are added for the own origin given as %s', async (_shape, input) => {
    const page = openPage();
    await page.fetch(input);

    const { headers } = page.pageCalls[0];
    expect(headers.get('traceparent')).toMatch(/^00-[0-9a-f]{32}-[0-9a-f]{16}-01$/);
    expect(headers.get('baggage')).toMatch(/^session\.id=/);
    if (input instanceof Request) { expect(headers.get('accept')).toBe('text/plain'); }
    expect(page.send()[0]).toMatchObject({ type: 'request', url: '/api/cart' });
  });

  it('leave an input to fetch itself that has no text', async () => {
    const page = openPage();
    const input = Object.create(null) as string;
    await page.fetch(input);
    expect(page.pageCalls[0].url).toBe(input);
    expect([...page.pageCalls[0].headers.keys()]).toEqual([]);
  });

  it('are never added to an XMLHttpRequest: the script does not touch it', () => {
    expect(script).not.toMatch(/XMLHttpRequest|\bXHR\b/i);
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
