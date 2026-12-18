---
sidebar_position: 18
---

import Screenshot from '@site/src/components/Screenshot';

# Client (frontend) observability

Client observability is the **browser-side** complement to Warp's server-side observability. Where [adapters](./adapters.md) observe the calls your app makes to other services and [endpoint observability](./endpoint-observability.md) observes requests made to your Warp HTTP endpoints, client observability observes what happens **in the browser**: unhandled errors, Core Web Vitals, explicit logs, and custom events — reported through a public ingest endpoint, attributed to an [application](./applications.md).

It's Sentry-lite for the front end, built on the same pipeline as the rest of Warp: a lossy ingest channel → flusher → rows + durable `Counter` aggregates → dashboard, with age+count retention and the DB/OTel/Both [sink model](./observability-sinks.md).

<Screenshot light="/img/screenshots/26-client.png" dark="/img/screenshots/26-client-dark.png" alt="Client page showing error rate, Core Web Vitals p75 tiles, top errors and a recent event stream" />

## What it captures

One primitive — a `ClientEvent` — with five types:

- **Error** — unhandled errors and promise rejections (message, stack, breadcrumb trail).
- **Vital** — Core Web Vitals (LCP, CLS, INP, FCP, TTFB).
- **Log** — explicit `warp.log(level, message, props)`.
- **Event** — custom `warp.track(name, props)`.
- **Request** — an API call the page made with `fetch` (method, path, status, duration), with the trace id it was sent with.

`log()` and `track()` are thin sugar over the same row; auto-captured errors and vitals are the same row with a reserved type. There is no second subsystem to learn.

Each event on the stream opens to a full detail view — message, stack, redacted properties, breadcrumb trail, and the caller/session/trace context — with the trace id linking straight into the [unified trace view](./tracing.md):

<Screenshot light="/img/screenshots/27-client-event.png" dark="/img/screenshots/27-client-event-dark.png" alt="Client event detail showing an error's message, stack trace, redacted properties, and breadcrumbs" />

> **Not** in scope: this is observability ("is the frontend broken/slow?"), not a product-analytics suite — no funnels, cohorts, retention curves, or session replay. For those, point a dedicated analytics SDK at your own backend.

## Setup

1. Map the endpoint in the app that serves your pages. It must call `AddWarp` or `AddWarpServer`:

   ```csharp
   app.MapWarpClientObservability();
   ```

   Inside `MapGroup("/api")` the path starts with the group's prefix (`/api/warp/ingest/client.js`); the Applications page gives the tag with it.

2. Add the script tag to your pages. `data-app` names the application:

   ```html
   <script src="/warp/ingest/client.js" data-app="shop-web"></script>
   ```

That is all. The script captures errors and web vitals by itself, keeps a breadcrumb trail, and gives you `window.warp.log(...)` and `window.warp.track(...)`. It sends events in batches, on an interval and when the page is hidden. They appear on the dashboard's **Client** page.

### Pages on another origin

If your pages are on `https://shop.example.com` and the endpoint is on `https://api.example.com`, use the full URL in the script tag (`src="https://api.example.com/warp/ingest/client.js"`) and allow the site in the app that has the endpoint:

```csharp
opt.AddClientObservability(o => o.AllowOrigin("https://shop.example.com"));
```

If you call `AddClientObservability` already, add `o.AllowOrigin(...)` inside it; a second call adds to the first. The same host with another scheme or port is another origin: a page on `http://shop.example.com` needs the line too when the endpoint is on `https://shop.example.com`.

The origin check stops other websites from sending events through their visitors' browsers. It does not stop a script, which can claim any origin and any name. The check runs before the request body is read, and the [limits](#limits) further down (per caller, per application, on sizes and on names) bound what a script can do. Treat the events as what visitors say, not as fact.

## Advanced

### Script tag attributes

| Attribute | What it does |
|---|---|
| `data-app` | The application name: 1 to 100 letters (a-z), digits, spaces, dots, underscores and hyphens, with a letter or digit at both ends. Case does not matter: names are stored and shown in lowercase. Without it the dashboard shows the page's host, marked **Unnamed**. |
| `data-release` | Your version, to compare releases. |
| `data-sample-rate` | The share of sessions that send events, from `0.0` to `1.0` (default `1.0`). |

The attributes that switch a capture off are under [Record less on a public site](#record-less-on-a-public-site).

The script is served with `Cache-Control: no-cache` and an `ETag`, so a browser checks for a newer copy on each page load and downloads it only when it changed. It carries this server's URL patterns and capture switches (both below), so a change to them reaches browsers with the next page load after your deploy.

A name you add later applies to new events. Events already stored stay under the host until they age out (`ClientEventLogRetention`, 7 days by default).

### When nothing arrives

The **Applications** page shows the requests refused in the last 24 hours, by origin and reason. Counts are kept by the hour, so the window starts at the beginning of the hour 24 hours ago. On SQL Server without `READ_COMMITTED_SNAPSHOT`, a count read while it is being folded into the totals can briefly show twice. The page says an origin is "allowed since" only when the process that serves the dashboard also maps the endpoint; elsewhere it cannot know, and it shows the line to add where the endpoint is mapped. The meter `warp.client.requests.rejected` counts them by reason.

| Reason | Answer | What to do |
|---|---|---|
| The origin is not allowed | 403, or no CORS grant at the preflight | `AllowOrigin`, if it is your site |
| No origin was sent | 403 | Browsers send one; another client must set the `Origin` header |
| The name in `data-app` is not valid | 400 | See the attribute table |
| Too many different names | 403 | Raise `MaxFrontendNames` (50). Each process counts the names it saw in the last hour |
| Rate limit, size, invalid JSON | 429, 413, 400 | `RateLimitPerMinute`, `MaxIngestBytes` |
| Unknown ingest key | 401 | Remove `data-key` |

A full buffer in the server drops events without refusing the request, and counts them in `warp.client.events.dropped`. So do events past an application's `MaxEventsPerApplicationPerMinute` (see [Limits](#limits)). Both are also on the **System** counters page (`warpsys:records-dropped:client`).

### Limits

Every limit holds with no configuration. Each is in memory and per process.

| Limit | Default | Option | What happens past it |
|---|---|---|---|
| Requests per caller and minute | 6,000 | `RateLimitPerMinute` | 429, counted as a refusal |
| Events per application and minute | 60,000 | `MaxEventsPerApplicationPerMinute` | Dropped and counted; the request still gets 204 |
| Events per request | 100 | `MaxEventsPerBatch` | Dropped and counted |
| Body size | 64 KB | `MaxIngestBytes` | 413 |
| Application names | 50 | `MaxFrontendNames` | 403 for a new name; a name silent for an hour gives its place up |

**A caller is its IP address.** An IPv4 address counts whole, an IPv6 address by its `/64` (what one subscriber is usually given), and an IPv4 address written as IPv6 (`::ffff:203.0.113.7`) as the IPv4 address. Up to 100,000 callers are tracked; when that many are, the ones seen least recently are forgotten (their count starts again), so a new caller is never refused because the table is full.

**Behind a reverse proxy or load balancer**, the address Warp reads is `HttpContext.Connection.RemoteIpAddress`. Warp never reads `X-Forwarded-For` itself: call ASP.NET Core's `UseForwardedHeaders()` (with `ForwardedHeaders.XForwardedFor`, and your proxy's addresses as the known proxies) before `MapWarpClientObservability()`. Without it every visitor has the proxy's address and all of them share one budget of `RateLimitPerMinute`.

**Rows stored per minute are bounded per application:** at most `MaxEventsPerApplicationPerMinute` per process that maps the endpoint, whoever sends them. The applications one process stores events for are at most `MaxFrontendNames`, plus one unnamed entry per allowed origin and one per ingest key. Raw rows are then trimmed to `ClientEventLogRetentionCount` per application (below). Browser errors become [issues](./error-grouping.md), which are capped per application too.

### Ingest keys (obsolete)

Earlier versions required a key: `o.AddIngestKey(name, key)` and `data-key` on the script tag. `AddIngestKey` and `IngestKeys` are obsolete and will be removed in a later major version. Until then they work as before: a configured key decides the name, whatever `data-app` says, and an unknown key is refused.

A key's name may not start with `~`, which marks a frontend without a name, and two keys' names may not differ only in case: the app fails at startup with a message naming them.

To move, replace `data-key="…"` with `data-app="<the same name>"`. A `data-app` that matches a configured key's name in any case is stored with the key's spelling, so the history stays together., allow the origin if the pages are on another one, and then remove `AddIngestKey`. The name stays the same, so the history does too.

## Secrets in URLs

Some public pages carry a secret in the path: `/success/{key}`, where the key opens a person's order without signing in. The script records the page's path, the paths of its API calls and whatever URLs an error message or stack holds. Without more configuration the key is stored, and shown to everyone who can open the dashboard. `RedactedKeys` does not help here: it covers property names, not URLs.

Register the paths that carry a secret:

```csharp
opt.AddClientObservability(o =>
{
    o.RedactUrl("/success/{key}");
    o.RedactUrl("/api/orders/public/{key}/{**rest}");
});
```

A matching URL is replaced by the pattern: `/success/Zk3x9` is stored as `/success/{key}`. This happens twice:

- **In the browser**, before the event is sent, so the script does not send the secret.
- **At ingest**, before anything is counted, metered or stored, under every [sink](./observability-sinks.md). An old cached script or a hand-made request does not get past it.

At ingest it covers every text the browser sends: the URL, the message and stack, breadcrumbs, event and error names (which become counter keys), log levels, the session id, the name in `data-app` and the release. The name and the release are the application's own: one that repeats a secret is left out (the page is then shown by its host, and its events have no release), never stored redacted, so a release is never listed under two spellings, and property names and values at any depth. [Issues](./error-grouping.md) are built from the redacted event.

### The value is removed, not only the URL

When a URL of an event matches, Warp also takes the secret out of it and replaces that exact value everywhere else: `order Zk3x9abc not found` is stored as `order {key} not found`. The URLs it reads are the page's address, the event's `url`, and the URL in a navigation or fetch breadcrumb. The value is found as written, decoded and percent-encoded, and a number in a property is replaced when it is the whole value.

The browser reads every URL the page shows, also one that had no event, and remembers the values for the page view. They stay in the page's memory: they are not written to browser storage, and not sent. The server looks at the events of one request. Both take at most 8 values from one URL and keep the 200 they saw last.

**A value is replaced outside its URL only if it looks like a key and not like a word: at least 6 characters, with a digit in it or at least 20 characters long.** Otherwise a visit to `/orders/request` would turn `request failed` into `{id} failed`. This is what the rule leaves visible in other text:

| Stays visible | Example |
|---|---|
| A value shorter than 6 characters | `4711` from `/verify/{code}`, in the message `code 4711 is wrong`. |
| A value of 6 to 19 characters without a digit | `QwErTyUiOp` from `/success/{key}`, in the message `order QwErTyUiOp not found`. |
| A value in another case | `ZK3X9ABC` when the URL has `Zk3x9abc`. |
| A value that is also part of a pattern's own text | `oauth2` from `/oauth2/{token}`. |

In the URL itself the value is always replaced. For the rest, use [`beforeSend`](#change-or-drop-an-event) or keep the value out of the message. If you make the keys yourself, make them long or put a digit in them.

The patterns are matched against other text as a second net, which is **best effort**. It finds the usual ways to write a URL in a message or stack, not every deliberate disguise of one.

### Pattern syntax

Patterns look like route templates:

| Segment | Matches |
|---|---|
| `success` | That text. Case is ignored, and a percent-encoded spelling (`%73uccess`) matches too. |
| `{key}` | One whole, non-empty segment, encoded characters included (`a%2Fb` is one segment). |
| `{**rest}` | All that follows, or nothing after a `{parameter}`. Only as the last segment. |

How they match:

- **Anywhere in the path.** `https://shop.example.com/success/Zk3x9` and `/shop/success/Zk3x9` (an app under a path base) both match, and so does a URL inside another URL's query string, encoded or not.
- **A longer path matches too**, with its extra segments kept: `/success/Zk3x9/print` becomes `/success/{key}/print`. If what follows is also secret, or the value can hold a `/` of its own, add `{**rest}`.
- **The query string and fragment of a match are dropped.** They often repeat the secret.
- **In a message or stack a secret runs to the next `/`, whitespace, double quote, backtick or angle bracket.** Punctuation right after it goes too, and so do the line and column of a stack frame that ends in a redacted segment: `(https://shop.example.com/success/Zk3x9:12:34)` becomes `(https://shop.example.com/success/{key}`. They cannot be told from the end of the secret. A frame in a script file keeps its position.
- **`.` and `..` segments are resolved first**: `/success/./Zk3x9` is stored as `/success/{key}`. If only the unresolved spelling matches (`/success/Zk3x9/../../orders`), the whole URL is stored as `[redacted]`.
- **Other spellings match too**: a backslash for the slash, percent-encoding, and the `\u002f` style escapes of JSON text inside a message.
- **Every match of every pattern applies**, also where two overlap: `/success/success/Zk3x9` becomes `/success/{key}/{key}`. The order you register them in does not matter.
- When in doubt more is removed, not less: `/blog/success/stories` also becomes `/blog/success/{key}`.

A pattern is checked when you register it, and an invalid one throws at startup. It must start with `/` and a literal segment, and have at least one parameter, in at most 256 characters. A parameter name has at most 32 letters, digits, `_` or `-`. Not supported: `/{key}` (it would match every path), constraints (`{id:guid}`), optional parameters (`{key?}`), default values, a single-star `{*rest}`, a parameter inside a segment (`order-{key}`), and a scheme, host or query string.

The patterns are part of the public script, so write the parameter's name, never a real value.

The limits: a URL that no pattern covers is stored as it is, and a secret that is in no URL of the same events is not recognised. That includes a path without a leading slash in a property (`success/Zk3x9`), which looks like any other text with a slash. Use [`beforeSend`](#change-or-drop-an-event) for those.

A script cached from before the upgrade can also send a breadcrumb with a relative path, such as `GET public/Zk3x9 -> 200` for a call made from `/api/orders/`. The server does not know the page it was relative to, so `/api/orders/public/{key}` does not match it. If your pages call relative URLs, also register the end of the path (`o.RedactUrl("/public/{key}")`), which does match, or set `CaptureRequests` or `CaptureBreadcrumbs` to `false`: both are enforced at ingest. The current script sends the full path.

Warp also controls only what it records itself: your web server's access log has the same URLs.

### Query strings

Request events and breadcrumbs keep the path only: the script never sends their query strings and fragments, and the server also removes them from breadcrumbs, whether or not a pattern is set. URLs in a message or stack keep their query string unless a pattern matches.

### Rows stored before you added a pattern

Patterns apply to new events. What was stored earlier keeps the raw URLs until it expires:

- **`ClientEventLog`**: up to `ClientEventLogRetention` (7 days by default).
- **`ErrorGroup`** rows with source Client (the Issues page): title, location and samples, up to `ErrorGroupRetention` (30 days by default) after the issue was last seen, so longer for one that keeps happening.
- **`ErrorOccurrence`** rows with source Client: errors that are waiting to be added to an issue, normally for seconds. Left in place, they bring a deleted issue back.

If they hold secrets, delete them once every server runs with the patterns and the processes of the old version have stopped. Ingest can stay on: from then on every new row is redacted. Run the statements in this order, so that an error still waiting is gone before its issue is. Nothing else refers to these rows; the counts and trends are kept in `Statistic` and stay.

```sql
-- PostgreSQL (snake_case names); source 4 = Client
DELETE FROM warp.client_event_log;
DELETE FROM warp.error_occurrence WHERE source = 4;
DELETE FROM warp.error_group WHERE source = 4;

-- SQL Server
DELETE FROM [warp].[ClientEventLog];
DELETE FROM [warp].[ErrorOccurrence] WHERE [Source] = 4;
DELETE FROM [warp].[ErrorGroup] WHERE [Source] = 4;

-- SQLite
DELETE FROM "ClientEventLog";
DELETE FROM "ErrorOccurrence" WHERE "Source" = 4;
DELETE FROM "ErrorGroup" WHERE "Source" = 4;
```

The statements use the default schema; adapt them to your own schema and naming convention. This also removes the triage state (resolved, ignored) of the client issues. On a large table delete in batches, or narrow it by application. If your own `warp.track()` names or error names held a URL, look for it in the `Statistic` keys that start with `clientevent:name:` as well. Backups, and an OpenTelemetry backend you export to, are yours to clean.

## Change or drop an event

`window.warp.beforeSend` sees every event before it is sent. Return the event, changed or not, to send it. Anything else (`null`, or no return value) drops it, and so does a hook that throws.

```html
<script src="/warp/ingest/client.js" data-app="shop-web"></script>
<script>
  window.warp.beforeSend = function (event) {
    if (event.type === 'error' && /ResizeObserver/.test(event.message)) { return null; }
    if (event.message) { event.message = event.message.replace(/order \w+/, 'order [removed]'); }
    return event;
  };
</script>
```

An event has `type` (`error`, `vital`, `log`, `event` or `request`), `url`, `ts` and, depending on the type, `name`, `level`, `message`, `stack`, `value`, `traceId`, `props` and `breadcrumbs`. The hook runs when a batch is sent, up to 3 seconds after the event. If you load the script with `async`, set the hook before it: `window.warp = { beforeSend: ... }`. The URL patterns are applied after the hook, so it sees the raw URL and cannot put one back.

`beforeSend` runs in the browser only. For a secret that must never be stored, use `RedactUrl`, which the server enforces.

## Record less on a public site

| Option | Script tag | Off means |
|---|---|---|
| `CaptureRequests` | `data-capture-requests="false"` | The script does not touch `fetch`: no request events, no fetch breadcrumbs, and no `traceparent` or `baggage` header, so the [session timeline](#session-correlation-client--server) has no server half. |
| `CaptureBreadcrumbs` | `data-capture-breadcrumbs="false"` | No click, navigation or fetch trail on errors. |
| `PersistSessionId` | `data-persist-session="false"` | The session id stays in memory instead of `sessionStorage`. The script stores nothing in the browser, and each page load is a new session (also for `data-sample-rate`). |

All three are on by default. The option applies to every page the server serves the script to. With the first two off, the ingest endpoint also ignores request events and breadcrumbs, so an older cached script cannot add them. The attribute turns a feature off for one site when several share the endpoint; it cannot turn on what the server turned off.

## Storage: bounded rows, durable trends

Two tiers, so the database never grows unbounded:

- **Raw `ClientEventLog` rows** are diagnostics, trimmed on **both** an age cap (`ClientEventLogRetention`, default 7d) and a row-count cap (`ClientEventLogRetentionCount`, default 100 000 per app), whichever hits first.
- **Aggregate trends** fold into `Counter → Statistic` (event counts by type, error rate, top error/event names, log counts by level, and web-vital **p75** via a duration-sum + histogram) so the numbers on the dashboard **survive raw-row cleanup**. Because the endpoint is public, *no* client-sent name is trusted to be bounded: error/event names and log levels collapse to `{other}` beyond a per-type cap, and vital names are matched against a fixed allowlist (the 5 Core Web Vitals) — so a hostile client can't explode the metric key space or the meter-tag cardinality. The raw row always keeps the real name.

## PII

Browser payloads are PII-dense, so capture is tiered and host-owned (§1.2): caller IP is off by default; property maps are redacted through a denylist (`authorization`/`cookie`/`password`/`token`/`secret`/…) and truncated; [URL patterns](#secrets-in-urls) take secrets out of paths; nothing is logged at Info+. **Consent/GDPR for behavioral data is the host's responsibility** — Warp stores only what your script sends.

## Sinks

`o.Sink` selects where events go ([observability sinks](./observability-sinks.md)): `Database` (default) / `Both` write rows + the dashboard works; `Otel` skips the DB entirely and the always-on meters (`warp.client.events`, `warp.client.vitals`, `warp.client.events.dropped`, `warp.client.requests.rejected`) carry the data to your collector.

## Multi-application

A page names its application with `data-app`, and the frontend appears on the [Applications](./applications.md#frontend-applications) page under that name once an event of it is stored. Without a name it is listed by the host it is served from, marked **Unnamed**. It is marked **Client** and shows when the last event was received, events and errors in the last hour and the latest releases (`data-release`), not instances, CPU or memory, which a browser does not have. It stays listed while it has stored `ClientEventLog` rows (`ClientEventLogRetention`, 7 days by default). A frontend that never sent an event is not listed, and with `o.Sink = Otel` no frontend is, because nothing is stored. Clicking it opens the [frontend's own page](./applications.md#a-frontends-page) with its issues, releases, vitals and requests. On the **Client** page the per-type event counts can be narrowed to one app; its vital percentiles and top-error lists cover every app, because those lifetime counters are not kept per app.

## Session correlation (client ↔ server)

The shipped script propagates two W3C headers on same-origin API calls, so a frontend session threads through the whole system:

- **`traceparent`** — a per-request **trace id**. The server adopts it into its request/job telemetry (`EndpointCallLog.TraceId`, `Job.TraceId`), so a single action's client request → endpoint → jobs share one trace and drill into the [job trace waterfall](./tracing.md). A `traceparent` your page sets itself is kept, and its trace id is the one reported when the header is a complete, valid W3C `traceparent` (otherwise the request reports no trace id).
- **`baggage: session.id=…`** — the [OTel `session.id`](https://opentelemetry.io/docs/specs/semconv/general/session/) for the whole browser session. The API stamps it onto `EndpointCallLog.Session` and sets it as the `session.id` span attribute on the request span, so any OTel backend can slice by session. Jobs aren't stamped with the session — a job already carries the trace id, which ties it back to the request that carries the session, so session stays a request-level dimension and the trace id is the job↔request join.

The **Client → session timeline** page uses this: it merges the session's client events (errors, logs, vitals, custom events, and the API **requests** it made) with the **server endpoint calls** stamped with that session id, in one chronological view — then each request/server row links into the [unified trace view](./tracing.md). One session, client and server, on one page. A long session (a tab left open all day) shows its most recent 500 client events and 500 server calls, and says so.

An error event carries the trace id of the last same-origin request that failed (no response or a 5xx) in the 30 seconds before it. The dashboard links it as **possibly related**: the two are close in time, which does not prove that one caused the other, so the error is not drawn as a part of that trace.

A trace id identifies *one action* end-to-end; a session id groups *all the actions* in a visit — they're complementary, and Warp propagates both.

## API

- `GET {prefix}/api/client/summary` (`?application=`) — counts, error rate, vital p75s, top errors/events, hourly history.
- `GET {prefix}/api/client/events` — recent event stream (filter by `application`/`type`/`session`, paged).
- `GET {prefix}/api/client/events/{id}` — a single event (stack, properties, breadcrumbs, redacted).
- `GET {prefix}/api/client/applications` — the apps reporting client events.
- `GET {prefix}/api/client/overview?application=` — one frontend's health, issues, releases, vitals, requests, server failures and recent error sessions. 404 when no event of it is stored.
- `GET {prefix}/api/client/issues/{fingerprint}/events?application=` — the latest stored browser errors of an issue, at most 20.

All resolve in any `AddWarp` process (dashboard-only / publisher-only included).
