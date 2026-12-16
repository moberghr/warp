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

**Once, in code:** register the pipeline inside the `AddWarp` lambda and map the ingest endpoint.

```csharp
builder.Services.AddWarp<AppDbContext>(opt =>
{
    opt.UsePostgreSql();

    opt.AddClientObservability(o =>
    {
        o.PublicIngestUrl = "https://api.example.com/warp/ingest";   // optional: how browsers reach the endpoint
    });
});

var app = builder.Build();
app.UseRouting();
app.MapWarpClientObservability();   // POST /warp/ingest  +  GET /warp/ingest/client.js
```

**Then, per frontend, in the dashboard:** open **Health → Applications** and choose **New frontend app**. Give it a name and the origins its pages are served from. Its page then shows a generated key and the script tag to paste:

```html
<script src="https://api.example.com/warp/ingest/client.js"
        data-key="warp_pk_c27e4d81b05f49a3962e1fd8307ab54c"></script>
```

Add `data-release="1.4.2"` to compare releases, and `data-sample-rate="0.1"` to send a tenth of the sessions. No deploy on the Warp side is needed, now or when you change a key.

That's it — the script auto-captures errors and web vitals, keeps a breadcrumb trail, and exposes `window.warp.log(...)` / `window.warp.track(...)`. It batches events and flushes via `fetch(keepalive)` / `sendBeacon` on an interval and on page hide.

### Managing keys

The **Frontend setup** section on the application's page lists its ingest keys with who created them, when they were last used, and whether they are enabled.

- **A key is public, not a secret.** It ships in your page, where every visitor can read it. It can only send events for its application and cannot read anything, so Warp stores it readable and shows it again whenever you need it. Use the origins and the rate limit against abuse, not secrecy.
- **To replace a key,** add a second one, update your pages, and disable the old one once **Last used** stops moving. Both work in the meantime.
- **A disabled or deleted key** is refused exactly like one that never existed (401). A disabled key can be enabled again; a deleted one cannot come back.
- **Deleting an application** deletes its keys. The events already stored stay until their retention ends.
- **The name cannot be changed,** because events are stored under it.
- **Limits:** 200 applications and 20 keys per application.

Changes are for anyone who can open the dashboard, like its other admin actions: [gate it](../operations/dashboard-auth.md). Each change writes an Information log line with the user, the application and only the start of the key.

**When a change applies.** The endpoint answers from memory and never reads the database for a request, so an unknown key costs one dictionary lookup. The keys are loaded at startup and then refreshed:

| Where | How soon |
|---|---|
| The process whose dashboard made the change | At once |
| Other processes, with [`UseDatabasePush()`](./db-push.md) in both | About a second |
| Other processes, without it | Up to `o.KeyRefreshInterval` (15 seconds by default) |

If the database cannot be reached, the last loaded keys and the ones in code stay in use. A process that starts without it accepts only the keys in code until a load succeeds.

### The ingest URL

The endpoint can be in another process than the dashboard, or behind another address, so Warp does not guess its URL. It uses the one you set on the application, else `o.PublicIngestUrl` of the dashboard's process, and otherwise asks. When the dashboard's own process has `AddClientObservability`, the form suggests a URL from the address you are at; check it before you save. The URL only goes into the script tag and does not change what the endpoint accepts.

### Keys in code

`AddIngestKey` works as before, and suits a key that should come with the deployment:

```csharp
opt.AddClientObservability(o =>
{
    o.AddIngestKey("shop-web", "pk_live_abc123");
    o.AllowedOrigins.Add("https://shop.example.com");
    o.CaptureRemoteIp = false;                       // IP is PII — opt in explicitly
});
```

Both kinds work side by side, also under one application name. If the same key string exists in both, the one in code wins. The dashboard shows keys from code read-only, and only when its own process registers them.

Origins from the dashboard are **added** to `o.AllowedOrigins`: the ones in code are accepted for every key, an application's own only for its keys. Redaction, what is captured, and the size and rate limits stay in code. The script is one file for all applications, and what it sends must be redacted before it leaves the browser, so a setting the dashboard could weaken or fail to load would leak data.

## The public endpoint (a hostile client)

The ingest endpoint is browser-facing, so it's guarded accordingly:

- **Auth is a public DSN key.** You can't hide a secret in a bundle, so the key is *write-only*: it identifies the app and authorizes writes, never reads. The endpoint maps the key to a **trusted** application name server-side — the browser can't spoof another app's identity. Unknown key → 401.
- **CORS allowlist** — only configured origins may post; others get 403. An origin of one application does not open another: it is checked again once the key is known.
- **In-memory rate limit** per caller **IP** (the DSN key is public, so IP is the meaningful abuse dimension), checked before the body is read; never DB-backed — a browser beacon must not touch the database on the request path — plus hard payload-size and batch-size caps. Over-limit is dropped, never queued.
- **Lossy** — a full ingest buffer drops the event (and increments `warp.client.events.dropped`); the browser is never blocked or failed.

## Storage: bounded rows, durable trends

Two tiers, so the database never grows unbounded:

- **Raw `ClientEventLog` rows** are diagnostics, trimmed on **both** an age cap (`ClientEventLogRetention`, default 7d) and a row-count cap (`ClientEventLogRetentionCount`, default 100 000 per app), whichever hits first.
- **Aggregate trends** fold into `Counter → Statistic` (event counts by type, error rate, top error/event names, log counts by level, and web-vital **p75** via a duration-sum + histogram) so the numbers on the dashboard **survive raw-row cleanup**. Because the endpoint is public, *no* client-sent name is trusted to be bounded: error/event names and log levels collapse to `{other}` beyond a per-type cap, and vital names are matched against a fixed allowlist (the 5 Core Web Vitals) — so a hostile client can't explode the metric key space or the meter-tag cardinality. The raw row always keeps the real name.

## PII

Browser payloads are PII-dense, so capture is tiered and host-owned (§1.2): caller IP is off by default; property maps are redacted through a denylist (`authorization`/`cookie`/`password`/`token`/`secret`/…) and truncated; nothing is logged at Info+. **Consent/GDPR for behavioral data is the host's responsibility** — Warp stores only what your script sends.

## Sinks

`o.Sink` selects where events go ([observability sinks](./observability-sinks.md)): `Database` (default) / `Both` write rows + the dashboard works; `Otel` skips the DB entirely and the always-on meters (`warp.client.events`, `warp.client.vitals`, `warp.client.events.dropped`) carry the data to your collector.

## Multi-application

Each ingest key maps to an application name, so a frontend app appears on the [Applications](./applications.md) roster like any server process. Per-type event counts are sliced per app; vital percentiles and top-error lists are global in v1.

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

- `GET {prefix}/api/client/apps` (`?name=`) — the frontend apps managed in the dashboard, with their keys, and the keys from code in this process.
- `POST {prefix}/api/client/apps` (`{ name, allowedOrigins, ingestUrl }`), `PUT` / `DELETE {prefix}/api/client/apps/{id}`: create with a first key, replace the settings, delete.
- `POST {prefix}/api/client/apps/{id}/keys` (`{ label }`), `POST {prefix}/api/client/keys/{keyId}/enable` and `/disable`, `DELETE {prefix}/api/client/keys/{keyId}`.

All resolve in any `AddWarp` process (dashboard-only / publisher-only included). In code, the same operations are `IClientAppQueryService` and `IClientAppCommandService`.
