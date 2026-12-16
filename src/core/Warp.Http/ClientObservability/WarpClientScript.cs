using System.Text.Json;
using Warp.Core.ClientObservability;

namespace Warp.Http.ClientObservability;

/// <summary>
/// The self-contained browser client shipped by Warp (§8.27), served at <c>GET {IngestPath}/client.js</c>.
/// Include it with a script tag carrying <c>data-key</c> (the DSN) and optional <c>data-endpoint</c> /
/// <c>data-release</c> / <c>data-sample-rate</c>; it auto-captures unhandled errors + Core Web Vitals, keeps a
/// breadcrumb trail, and exposes <c>window.warp.log(level, message, props)</c> / <c>window.warp.track(name,
/// props)</c>. Events batch and flush via <c>fetch(keepalive)</c> (or <c>sendBeacon</c>) on an interval and on
/// page hide. Sampling is per-session and consistent (a sampled-out session sends nothing). The served copy
/// carries the server's URL patterns and capture switches; <c>data-capture-requests</c>,
/// <c>data-capture-breadcrumbs</c> and <c>data-persist-session</c> set to <c>false</c> turn a feature off for one
/// page. <c>window.warp.beforeSend = function (event) { ... }</c> changes or drops an event.
/// </summary>
public static class WarpClientScript
{
    // Replaced by the server's options when the script is served.
    private const string ConfigPlaceholder = "/*warp-config*/{}";

    /// <summary>The script with default options. The endpoint serves it with the server's own.</summary>
    public const string Content = """
(function () {
  var s = document.currentScript;
  if (!s) { return; }
  var key = s.getAttribute('data-key');
  var endpoint = s.getAttribute('data-endpoint') || (s.src ? s.src.replace(/\/client\.js.*$/, '') : '');
  var release = s.getAttribute('data-release') || undefined;
  var sampleRate = parseFloat(s.getAttribute('data-sample-rate') || '1');
  if (!key || !endpoint) { return; }

  var config = /*warp-config*/{};
  // Each switch is on unless the server's options or this page's script tag turn it off.
  function enabled(name, attribute) { return config[name] !== false && s.getAttribute(attribute) !== 'false'; }
  var captureRequests = enabled('requests', 'data-capture-requests');
  var captureBreadcrumbs = enabled('breadcrumbs', 'data-capture-breadcrumbs');
  var persistSession = enabled('persistSession', 'data-persist-session');

  // URL patterns: a matching URL is replaced by its pattern before anything leaves the browser. The server applies
  // the same expressions again (ClientUrlRedactor, which this mirrors).
  var urlRules = (config.urls || []).map(function (r) { return { find: new RegExp(r.expression, 'i'), all: new RegExp(r.expression, 'gi'), template: r.template }; });
  // /success/./SECRET is /success/SECRET to the server that answers it.
  function resolveDots(url) {
    var kept = [];
    url.split('/').forEach(function (segment) {
      var name = segment.replace(/%2e/gi, '.').replace(/\\+$/, '');
      if (name === '..' && kept.length > 1) { kept.pop(); }
      if (name !== '.' && name !== '..') { kept.push(segment); }
    });
    return kept.join('/');
  }
  function applyRules(url) {
    var matched = false;
    urlRules.forEach(function (rule) {
      var at = url.search(rule.find);
      if (at < 0) { return; }
      matched = true;
      var query = url.slice(at).search(/[?#]/);
      if (query >= 0) { url = url.slice(0, at + query); }
      url = url.replace(rule.all, function () { return rule.template; });
    });
    return matched ? url : null;
  }
  function redactToken(token, isUrl) {
    var relative = isUrl && token.charAt(0) !== '/';
    var url = (relative ? '/' : '') + token;
    var redacted = applyRules(resolveDots(url)) || applyRules(url);
    return redacted === null ? token : (relative ? redacted.slice(1) : redacted);
  }
  function redactText(text, hasRelativeUrls) { return text.replace(/[^\x00-\x20"<>`]+/g, function (token) { return /[\/%\\]/.test(token) ? redactToken(token, hasRelativeUrls) : token; }); }
  function redactUrl(url) {
    var escaped = url.replace(/[\x00-\x20"<>`]/g, '%20');
    var redacted = redactToken(escaped, true);
    return redacted === escaped ? url : redacted;
  }

  function rand() { return Math.random().toString(36).slice(2) + Date.now().toString(36); }
  var session;
  if (persistSession) {
    try {
      session = sessionStorage.getItem('warp.session') || rand();
      sessionStorage.setItem('warp.session', session);
    } catch (e) { session = rand(); }
  } else {
    session = rand();
  }

  // Consistent per-session sampling: hash the session to a stable [0,1) and compare once.
  function hash(str) { var h = 2166136261; for (var i = 0; i < str.length; i++) { h ^= str.charCodeAt(i); h = Math.imul(h, 16777619); } return ((h >>> 0) % 10000) / 10000; }
  var sampled = hash(session) < sampleRate;

  var crumbs = [];
  function crumb(type, data) { if (!captureBreadcrumbs) { return; } crumbs.push({ t: Date.now(), type: type, data: data }); if (crumbs.length > 20) { crumbs.shift(); } }
  function trail() { return captureBreadcrumbs ? crumbs.slice() : undefined; }
  // A breadcrumb keeps the path only: query strings and fragments carry tokens and search terms.
  function crumbUrl(url) {
    if (url === undefined || url === null) { return url; }
    var path = String(url).split(/[?#]/)[0];
    // A pattern can only match the path the browser really asks for, so read the URL as the browser does.
    if (urlRules.length) {
      try {
        var resolved = new URL(path || location.pathname, document.baseURI || location.href);
        if (/^https?:$/.test(resolved.protocol)) {
          var written = /^([a-z][a-z\d+.\-]*:|[\/\\]{2})/i.test(path);
          path = (written || resolved.origin !== location.origin ? resolved.origin : '') + resolved.pathname;
        }
      } catch (e) { }
    }
    return path || location.pathname;
  }

  var queue = [];
  var timer = null;
  function enqueue(evt) {
    if (!sampled) { return; }
    evt.ts = Date.now();
    if (!evt.url) { evt.url = location.pathname; }
    queue.push(evt);
    if (!timer) { timer = setTimeout(flush, 3000); }
  }

  function flush() {
    timer = null;
    if (!queue.length) { return; }
    var events = queue.splice(0, 100).map(beforeSend).filter(function (evt) { return evt && typeof evt === 'object'; });
    if (!events.length) { return; }
    var batch = { key: key, session: session, release: release, events: events };
    try {
      // After beforeSend, so a URL the page's own hook puts back is redacted too.
      var body = JSON.stringify(batch, function (name, value) {
        if (typeof value !== 'string' || this === batch || !urlRules.length) { return value; }
        return name === 'url' ? redactUrl(value) : redactText(value, name === 'data');
      });
      if (typeof fetch === 'function') {
        fetch(endpoint, { method: 'POST', headers: { 'content-type': 'application/json', 'x-warp-key': key }, body: body, keepalive: true, mode: 'cors', referrerPolicy: 'origin' });
      } else if (navigator.sendBeacon) {
        navigator.sendBeacon(endpoint, new Blob([body], { type: 'application/json' }));
      }
    } catch (e) { /* lossy by design */ }
  }

  // The page's hook: return the event (changed or not) to send it, anything else drops it. A hook that throws
  // drops the event: it is often there to keep something private.
  function beforeSend(evt) {
    if (typeof warp.beforeSend !== 'function') { return evt; }
    try { return warp.beforeSend(evt); } catch (e) { return null; }
  }

  var warp = {
    beforeSend: window.warp && window.warp.beforeSend,
    log: function (level, message, props) { enqueue({ type: 'log', level: level || 'info', message: String(message), props: props }); },
    track: function (name, props) { enqueue({ type: 'event', name: String(name), props: props }); }
  };
  window.warp = warp;

  window.addEventListener('error', function (e) {
    enqueue({ type: 'error', name: (e.error && e.error.name) || 'Error', message: (e.message || (e.error && e.error.message)), stack: e.error && e.error.stack, breadcrumbs: trail() });
  });
  window.addEventListener('unhandledrejection', function (e) {
    var r = e.reason || {};
    enqueue({ type: 'error', name: r.name || 'UnhandledRejection', message: String(r.message || r), stack: r.stack, breadcrumbs: trail() });
  });

  if (captureBreadcrumbs) {
    document.addEventListener('click', function (e) { var t = e.target; crumb('click', t && t.tagName ? (t.tagName + (t.id ? '#' + t.id : '')) : 'node'); }, true);
    var pushState = history.pushState;
    history.pushState = function () { crumb('navigation', crumbUrl(arguments[2])); return pushState.apply(this, arguments); };
  }

  // Distributed tracing: on same-origin API calls, inject a W3C traceparent and emit a 'request' event carrying
  // the trace id. The server adopts that trace id (its endpoint/job telemetry keys on it), so a session's
  // client requests stitch to the server work they triggered — the unified client<->server timeline.
  function hex(n) { var s = ''; for (var i = 0; i < n; i++) { s += Math.floor(Math.random() * 16).toString(16); } return s; }
  function sameOrigin(u) { try { return new URL(u, location.href).origin === location.origin; } catch (e) { return false; } }
  if (captureRequests && typeof fetch === 'function') {
    var nativeFetch = fetch;
    window.fetch = function (input, init) {
      init = init || {};
      var reqUrl = typeof input === 'string' ? input : (input && input.url) || '';
      var method = (init.method || (typeof input !== 'string' && input.method) || 'GET').toUpperCase();
      var traceId = null;
      if (sameOrigin(reqUrl)) {
        traceId = hex(32);
        try {
          var headers = new Headers(init.headers || (typeof input !== 'string' && input.headers) || undefined);
          if (!headers.has('traceparent')) { headers.set('traceparent', '00-' + traceId + '-' + hex(16) + '-01'); }
          // Propagate the session id as W3C baggage (OTel session.id) so the server stamps it on the request
          // and on every job it spawns — the session threads all the way down.
          if (!headers.has('baggage')) { headers.set('baggage', 'session.id=' + encodeURIComponent(session)); }
          init.headers = headers;
        } catch (e) { traceId = null; }
      }
      var start = (window.performance && performance.now) ? performance.now() : Date.now();
      function done(status) {
        var dur = ((window.performance && performance.now) ? performance.now() : Date.now()) - start;
        crumb('fetch', method + ' ' + crumbUrl(reqUrl) + ' -> ' + status);
        // Never record posts to the ingest endpoint itself (feedback loop).
        if (reqUrl.indexOf(endpoint) === -1) {
          var pathOnly = reqUrl; try { pathOnly = new URL(reqUrl, location.href).pathname; } catch (e) { }
          enqueue({ type: 'request', name: method, value: Math.round(dur), url: pathOnly, traceId: traceId || undefined, props: { status: status } });
        }
      }
      return nativeFetch.call(this, input, init).then(function (resp) { done(resp.status); return resp; }, function (err) { done(0); throw err; });
    };
  }

  // Core Web Vitals via PerformanceObserver; reported once on page hide.
  var vitals = {};
  function observe(type, cb) { try { var po = new PerformanceObserver(cb); po.observe({ type: type, buffered: true }); return po; } catch (e) { return null; } }
  observe('largest-contentful-paint', function (l) { var es = l.getEntries(); vitals.LCP = es[es.length - 1].startTime; });
  observe('paint', function (l) { l.getEntries().forEach(function (en) { if (en.name === 'first-contentful-paint') { vitals.FCP = en.startTime; } }); });
  var cls = 0;
  observe('layout-shift', function (l) { l.getEntries().forEach(function (en) { if (!en.hadRecentInput) { cls += en.value; } }); vitals.CLS = cls; });
  var inp = 0;
  observe('event', function (l) { l.getEntries().forEach(function (en) { if (en.duration > inp) { inp = en.duration; } }); vitals.INP = inp; });
  try { var nav = performance.getEntriesByType('navigation')[0]; if (nav) { vitals.TTFB = nav.responseStart; } } catch (e) { }

  var reported = false;
  function reportVitals() {
    if (reported) { return; }
    reported = true;
    Object.keys(vitals).forEach(function (name) { if (typeof vitals[name] === 'number') { enqueue({ type: 'vital', name: name, value: vitals[name] }); } });
    flush();
  }

  addEventListener('visibilitychange', function () { if (document.visibilityState === 'hidden') { reportVitals(); flush(); } });
  addEventListener('pagehide', function () { reportVitals(); flush(); });
})();
""";

    internal static string Render(WarpClientObservabilityOptions options)
    {
        // The default encoder escapes '<' and the line separators, so the JSON is safe as script text.
        var config = JsonSerializer.Serialize(new
        {
            urls = options.UrlRedactor.Rules.Select(x =>
                new
                {
                    template = x.Template,
                    expression = x.Expression,
                }),
            requests = options.CaptureRequests,
            breadcrumbs = options.CaptureBreadcrumbs,
            persistSession = options.PersistSessionId,
        });

        return Content.Replace(ConfigPlaceholder, config, StringComparison.Ordinal);
    }
}
