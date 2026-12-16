---
sidebar_position: 18
---

import Screenshot from '@site/src/components/Screenshot';

# Client (frontend) observability

Client observability is the **browser-side** complement to Warp's server-side observability. Where [adapters](./adapters.md) observe the calls your app makes to other services and [endpoint observability](./endpoint-observability.md) observes requests made to your Warp HTTP endpoints, client observability observes what happens **in the browser**: unhandled errors, Core Web Vitals, explicit logs, and custom events — reported through a public ingest endpoint, attributed to an [application](./applications.md).

It's Sentry-lite for the front end, built on the same pipeline as the rest of Warp: a lossy ingest channel → flusher → rows + durable `Counter` aggregates → dashboard, with age+count retention and the DB/OTel/Both [sink model](./observability-sinks.md).

<Screenshot light="/img/screenshots/26-client.png" dark="/img/screenshots/26-client-dark.png" alt="Client page showing error rate, Core Web Vitals p75 tiles, top errors and a recent event stream" />

## What it captures

One primitive — a `ClientEvent` — with four types:

- **Error** — unhandled errors and promise rejections (message, stack, breadcrumb trail).
- **Vital** — Core Web Vitals (LCP, CLS, INP, FCP, TTFB).
- **Log** — explicit `warp.log(level, message, props)`.
- **Event** — custom `warp.track(name, props)`.

`log()` and `track()` are thin sugar over the same row; auto-captured errors and vitals are the same row with a reserved type. There is no second subsystem to learn.

Each event on the stream opens to a full detail view — message, stack, redacted properties, breadcrumb trail, and the caller/session/trace context — with the trace id linking straight into the [unified trace view](./tracing.md):

<Screenshot light="/img/screenshots/27-client-event.png" dark="/img/screenshots/27-client-event-dark.png" alt="Client event detail showing an error's message, stack trace, redacted properties, and breadcrumbs" />

> **Not** in scope: this is observability ("is the frontend broken/slow?"), not a product-analytics suite — no funnels, cohorts, retention curves, or session replay. For those, point a dedicated analytics SDK at your own backend.

## Setup

1. Map the endpoint in the app that serves your pages. It must call `AddWarp` or `AddWarpServer`:

   ```csharp
   app.MapWarpClientObservability();
   ```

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

The origin check stops other websites from sending events through their visitors' browsers. It does not stop a script, which can claim any origin and any name. The check runs before the request body is read, and a rate limit per IP address, size limits and a limit on the number of names bound what a script can do. Treat the events as what visitors say, not as fact.

## Advanced

### Script tag attributes

| Attribute | What it does |
|---|---|
| `data-app` | The application name: 1 to 100 letters (a-z), digits, spaces, dots, underscores and hyphens, with a letter or digit at both ends. Without it the dashboard shows the page's host, marked **Unnamed**. |
| `data-release` | Your version, to compare releases. |
| `data-sample-rate` | The share of sessions that send events, from `0.0` to `1.0` (default `1.0`). |

A name you add later applies to new events. Events already stored stay under the host until they age out (`ClientEventLogRetention`, 7 days by default).

### When nothing arrives

The **Applications** page shows the requests refused in the last 24 hours, by origin and reason. The meter `warp.client.requests.rejected` counts them by reason.

| Reason | Answer | What to do |
|---|---|---|
| The origin is not allowed | 403, or no CORS grant at the preflight | `AllowOrigin`, if it is your site |
| No origin was sent | 403 | Browsers send one; another client must set the `Origin` header |
| The name in `data-app` is not valid | 400 | See the attribute table |
| Too many different names | 403 | Raise `MaxFrontendNames` (50). Each process counts the names since it started |
| Rate limit, size, invalid JSON | 429, 413, 400 | `RateLimitPerMinute`, `MaxIngestBytes` |
| Unknown ingest key | 401 | Remove `data-key` |

A full buffer in the server drops events without refusing the request, and counts them in `warp.client.events.dropped`.

### Ingest keys (obsolete)

Earlier versions required a key: `o.AddIngestKey(name, key)` and `data-key` on the script tag. `AddIngestKey` and `IngestKeys` are obsolete and will be removed in a later major version. Until then they work as before: a configured key decides the name, whatever `data-app` says, and an unknown key is refused.

To move, replace `data-key="…"` with `data-app="<the same name>"`, allow the origin if the pages are on another one, and then remove `AddIngestKey`. The name stays the same, so the history does too.

## Storage: bounded rows, durable trends

Two tiers, so the database never grows unbounded:

- **Raw `ClientEventLog` rows** are diagnostics, trimmed on **both** an age cap (`ClientEventLogRetention`, default 7d) and a row-count cap (`ClientEventLogRetentionCount`, default 100 000 per app), whichever hits first.
- **Aggregate trends** fold into `Counter → Statistic` (event counts by type, error rate, top error/event names, log counts by level, and web-vital **p75** via a duration-sum + histogram) so the numbers on the dashboard **survive raw-row cleanup**. Because the endpoint is public, *no* client-sent name is trusted to be bounded: error/event names and log levels collapse to `{other}` beyond a per-type cap, and vital names are matched against a fixed allowlist (the 5 Core Web Vitals) — so a hostile client can't explode the metric key space or the meter-tag cardinality. The raw row always keeps the real name.

## PII

Browser payloads are PII-dense, so capture is tiered and host-owned (§1.2): caller IP is off by default; property maps are redacted through a denylist (`authorization`/`cookie`/`password`/`token`/`secret`/…) and truncated; nothing is logged at Info+. **Consent/GDPR for behavioral data is the host's responsibility** — Warp stores only what your script sends.

## Sinks

`o.Sink` selects where events go ([observability sinks](./observability-sinks.md)): `Database` (default) / `Both` write rows + the dashboard works; `Otel` skips the DB entirely and the always-on meters (`warp.client.events`, `warp.client.vitals`, `warp.client.events.dropped`, `warp.client.requests.rejected`) carry the data to your collector.

## Multi-application

A frontend has an application name of its own (`data-app`). Per-type event counts are sliced per app; vital percentiles and top-error lists are global in v1.

## Session correlation (client ↔ server)

The shipped script propagates two W3C headers on same-origin API calls, so a frontend session threads through the whole system:

- **`traceparent`** — a per-request **trace id**. The server adopts it into its request/job telemetry (`EndpointCallLog.TraceId`, `Job.TraceId`), so a single action's client request → endpoint → jobs share one trace and drill into the [job trace waterfall](./tracing.md).
- **`baggage: session.id=…`** — the [OTel `session.id`](https://opentelemetry.io/docs/specs/semconv/general/session/) for the whole browser session. The API stamps it onto `EndpointCallLog.Session` and sets it as the `session.id` span attribute on the request span, so any OTel backend can slice by session. Jobs aren't stamped with the session — a job already carries the trace id, which ties it back to the request that carries the session, so session stays a request-level dimension and the trace id is the job↔request join.

The **Client → session timeline** page uses this: it merges the session's client events (errors, logs, vitals, custom events, and the API **requests** it made) with the **server endpoint calls** stamped with that session id, in one chronological view — then each request/server row links into the [unified trace view](./tracing.md). One session, client and server, on one page. A long session (a tab left open all day) shows its most recent 500 client events and 500 server calls, and says so.

A trace id identifies *one action* end-to-end; a session id groups *all the actions* in a visit — they're complementary, and Warp propagates both.

## API

- `GET {prefix}/api/client/summary` (`?application=`) — counts, error rate, vital p75s, top errors/events, hourly history.
- `GET {prefix}/api/client/events` — recent event stream (filter by `application`/`type`/`session`, paged).
- `GET {prefix}/api/client/events/{id}` — a single event (stack, properties, breadcrumbs, redacted).
- `GET {prefix}/api/client/applications` — the apps reporting client events.

All resolve in any `AddWarp` process (dashboard-only / publisher-only included).
