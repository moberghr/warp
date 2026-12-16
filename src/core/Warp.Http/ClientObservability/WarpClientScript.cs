using System.Text.Json;
using Warp.Core.ClientObservability;

namespace Warp.Http.ClientObservability;

/// <summary>
/// The self-contained browser client shipped by Warp (§8.27), served at <c>GET {IngestPath}/client.js</c>.
/// A bare script tag is enough; <c>data-app</c> names the application, and <c>data-endpoint</c> /
/// <c>data-release</c> / <c>data-sample-rate</c> are optional. It auto-captures unhandled errors + Core Web Vitals, keeps a
/// breadcrumb trail, and exposes <c>window.warp.log(level, message, props)</c> / <c>window.warp.track(name,
/// props)</c>. Events batch and flush via <c>fetch(keepalive)</c> (or <c>sendBeacon</c>) on an interval and on
/// page hide. Sampling is per-session and consistent (a sampled-out session sends nothing). The served copy
/// carries the server's URL patterns and capture switches; <c>data-capture-requests</c>,
/// <c>data-capture-breadcrumbs</c> and <c>data-persist-session</c> set to <c>false</c> turn a feature off for one
/// page. <c>window.warp.beforeSend = function (event) { ... }</c> changes or drops an event.
/// </summary>
internal static class WarpClientScript
{
    // Replaced by the server's options when the script is served.
    private const string ConfigPlaceholder = "/*warp-config*/{}";

    /// <summary>The script with default options. The endpoint serves it with the server's own.</summary>
    public const string Content = """
(function () {
  var s = document.currentScript;
  if (!s) { return; }
  var app = s.getAttribute('data-app') || undefined;
  var key = s.getAttribute('data-key') || undefined; // obsolete
  var endpoint = s.getAttribute('data-endpoint') || (s.src ? s.src.replace(/\/client\.js.*$/, '') : '');
  var release = s.getAttribute('data-release') || undefined;
  var sampleRate = parseFloat(s.getAttribute('data-sample-rate') || '1');
  if (!endpoint) { return; }

  var config = /*warp-config*/{};
  // Each switch is on unless the server's options or this page's script tag turn it off.
  function enabled(name, attribute) { return config[name] !== false && s.getAttribute(attribute) !== 'false'; }
  var captureRequests = enabled('requests', 'data-capture-requests');
  var captureBreadcrumbs = enabled('breadcrumbs', 'data-capture-breadcrumbs');
  var persistSession = enabled('persistSession', 'data-persist-session');

  // URL patterns: a matching URL is replaced by its pattern before anything leaves the browser. The server does the
  // same again; from here to redactUrl this mirrors its ClientUrlPath and ClientUrlRedactor.
  var urlRules = (config.urls || []).map(function (template) {
    return template.split('/').slice(1).map(function (text) {
      var kind = text.charAt(0) !== '{' ? 'literal' : (text.indexOf('{**') === 0 ? 'rest' : 'parameter');
      return { kind: kind, text: text, literal: kind === 'literal' ? unescapeText(text).toLowerCase() : '' };
    });
  });
  function unescapeText(text) {
    return text.replace(/(?:%[\da-f]{2})+/gi, function (bytes) { try { return decodeURIComponent(bytes); } catch (e) { return bytes; } });
  }
  function isHex(text, at, length) {
    for (var i = at; i < at + length; i++) { if ('0123456789abcdefABCDEF'.indexOf(text.charAt(i) || '-') < 0) { return false; } }
    return true;
  }
  // Splits a path at every spelling of a separator: / and \, plain, percent-encoded at any depth, or as \uXXXX.
  function parsePath(text) {
    var segments = [], decoded = '', escaped = false, plain = false, separator = 0, start = 0, at = 0;
    function add(end) {
      if (end <= start) { return; }
      segments.push({ separator: separator, start: start, end: end, plain: plain, text: (escaped ? unescapeText(decoded) : text.slice(start, end)).toLowerCase() });
      separator = end;
      plain = false;
    }
    while (at < text.length) {
      var first = text.charAt(at), value = first, length = 1;
      if (first === '\\' && /u/i.test(text.charAt(at + 1)) && isHex(text, at + 2, 4)) {
        value = String.fromCharCode(parseInt(text.substr(at + 2, 4), 16));
        length = 6;
      } else if (first === '%' && isHex(text, at + 1, 2)) {
        var digits = at + 1;
        while (text.substr(digits, 2) === '25' && isHex(text, digits + 2, 2)) { digits += 2; }
        value = '%' + text.substr(digits, 2);
        length = digits + 2 - at;
      }
      if (value === '/' || value === '\\' || /^%(2f|5c)$/i.test(value)) {
        add(at);
        plain = plain || first === '/';
        start = at + length;
        decoded = '';
        escaped = false;
      } else {
        escaped = escaped || length > 1;
        decoded += value;
      }
      at += length;
    }
    add(text.length);
    return { text: text, segments: segments, trailing: text.slice(separator) };
  }
  // With resolve, '..' takes the segment before it along, as it does for the server that answers the URL.
  function withoutDots(path, resolve) {
    function isDots(segment) { return segment.text === '.' || segment.text === '..'; }
    if (!path.segments.some(isDots)) { return path; }
    var origin = path.text.charAt(path.segments[0].end - 1) === ':' ? 2 : 0;
    var kept = [];
    path.segments.forEach(function (segment) {
      if (!isDots(segment)) { kept.push(segment); } else if (resolve && segment.text === '..' && kept.length > origin) { kept.pop(); }
    });
    return { text: path.text, segments: kept, trailing: path.trailing };
  }
  // Marks the segments a rule covers, over every place and every way it matches: first, from the end, which
  // (segment, rule segment) cells lead to a match; then, from the start, which of those are reached.
  function markRule(segments, rule, marks) {
    var width = rule.length, count = segments.length, first = 0, cell, index, part;
    while (first < count && !(segments[first].start > segments[first].separator && segments[first].text === rule[0].literal)) { first++; }
    if (first === count) { return; }
    var size = (count - first) * width;
    var leads = new Uint8Array(size), reached = new Uint8Array(size), continued = new Uint8Array(size);
    for (cell = size - 1; cell >= 0; cell--) {
      index = first + Math.floor(cell / width);
      part = cell % width;
      var kind = rule[part].kind, lastPart = part === width - 1, hasNext = index < count - 1;
      var leadsOn = !lastPart && hasNext && leads[cell + width + 1];
      leads[cell] = kind === 'rest'
        || (kind === 'literal' && (lastPart ? segments[index].text.lastIndexOf(rule[part].literal, 0) === 0 : leadsOn && segments[index].text === rule[part].literal))
        || (kind === 'parameter' && (lastPart || rule[part + 1].kind === 'rest' || leadsOn || (hasNext && !segments[index + 1].plain && leads[cell + width]))) ? 1 : 0;
    }
    for (cell = 0; cell < size; cell++) {
      index = first + Math.floor(cell / width);
      part = cell % width;
      if (part === 0 && leads[cell]) { reached[cell] = 1; }
      if (!reached[cell] && !continued[cell]) { continue; }
      marks.any = true;
      var last = index === count - 1, label = rule[part].text;
      if (rule[part].kind === 'literal') {
        if (!marks.labels[index] && segments[index].text === rule[part].literal) { marks.labels[index] = label; }
      } else {
        // A parameter wins over a literal: what one match reads as a name can be the secret of another.
        var isRest = rule[part].kind === 'rest';
        if (isRest ? index < marks.rest : !marks.parameters[index]) { marks.labels[index] = label; }
        marks.parameters[index] = true;
        if (isRest) { marks.rest = Math.min(marks.rest, index); continue; }
        if (!reached[cell]) { marks.continued[index] = true; }
        if (last && part < width - 1) { marks.emptyRest = marks.emptyRest || rule[part + 1].text; }
        if (!last && !segments[index + 1].plain) { continued[cell + width] = leads[cell + width]; }
      }
      if (!last && part < width - 1) { reached[cell + width + 1] = leads[cell + width + 1]; }
    }
  }
  // All rules mark the original segments before any text is replaced, so one match cannot hide another.
  function applyRules(path, values) {
    var marks = { any: false, labels: {}, parameters: {}, continued: {}, rest: Infinity, emptyRest: '' };
    urlRules.forEach(function (rule) { markRule(path.segments, rule, marks); });
    if (!marks.any) { return null; }
    function swallowed(index) { return index > marks.rest || (marks.continued[index] && index !== marks.rest); }
    if (values) {
      path.segments.forEach(function (segment, index) {
        var isRest = index >= marks.rest, end = index;
        if (!isRest && (swallowed(index) || !marks.parameters[index])) { return; }
        // A catch-all covers separate segments; a parameter with an encoded separator is one value.
        while (!isRest && end + 1 < path.segments.length && end + 1 < marks.rest && swallowed(end + 1)) { end++; }
        values.push({ text: path.text.slice(segment.start, path.segments[end].end), label: marks.labels[index] || marks.labels[marks.rest] });
      });
    }
    var result = '';
    path.segments.forEach(function (segment, index) {
      if (!swallowed(index)) { result += marks.labels[index] ? '/' + marks.labels[index] : path.text.slice(segment.separator, segment.end); }
    });
    if (marks.emptyRest && marks.rest === Infinity) { return result + '/' + marks.emptyRest; }
    var last = path.segments.length - 1;
    return (swallowed(last) || marks.parameters[last]) && path.trailing.indexOf('/') < 0 ? result : result + path.trailing;
  }
  function redactToken(token, isUrl) {
    var relative = isUrl && !/^[\/\\]/.test(token);
    var url = (relative ? '/' : '') + token;
    // Each path on its own: a URL's query can hold another URL. The query string of a matched URL goes too.
    for (var start = 0, end; start < url.length; start = end + 1) {
      var length = url.slice(start).search(/[?#]/);
      end = length < 0 ? url.length : start + length;
      var text = url.slice(start, end);
      if (!/[\/%\\]/.test(text)) { continue; }
      var path = parsePath(text), resolved = withoutDots(path, true);
      var redacted = applyRules(resolved);
      if (redacted !== null) { return (url.slice(0, start) + redacted).slice(relative ? 1 : 0); }
      // Only the spelling before '..' is resolved matches. Which segment is the secret cannot be said: all of it goes.
      if (resolved !== path && applyRules(withoutDots(path, false)) !== null) { return '[redacted]'; }
    }
    return token;
  }
  function redactText(text, hasRelativeUrls) { return text.replace(/[^\x00-\x20"<>`]+/g, function (token) { return /[\/%\\]/.test(token) ? redactToken(token, hasRelativeUrls) : token; }); }
  // The whole value is the URL, so what would end it in a text is part of it; a browser drops tabs and line breaks.
  function asOneToken(url) { return url.replace(/[\t\r\n]/g, '').replace(/[\x00-\x20"<>`]/g, '%20'); }
  function redactUrl(url) {
    var escaped = asOneToken(url);
    var redacted = redactToken(escaped, true);
    return redacted === escaped ? url : redacted;
  }

  // What the page's URLs hold where a pattern has a parameter. A message often repeats the key alone, or in a
  // spelling no pattern matches, so these values are replaced everywhere; the patterns are the second net. The
  // server does the same per batch (ClientUrlRedaction). Kept beyond a batch: an error can come after the page
  // has moved on. In memory only. By decoded value, the one seen last at the end.
  var known = new Map(), spellings = {}, starts = new Uint8Array(4096), lastSeen;
  function remember(url) {
    if (!urlRules.length || typeof url !== 'string' || url === lastSeen) { return; }
    lastSeen = url;
    try {
      var added = 0, changed = false;
      valuesOf(url).forEach(function (value) {
        var text = unescapeText(value.text);
        // A URL with hundreds of segments must not push out the key that another URL brought.
        if (added >= 8 || !isIdentifier(text)) { return; }
        added++;
        var before = known.get(text);
        // The label and spelling of the last one, as on the server.
        if (!before || before.label !== value.label || before.raw !== value.text) {
          try { before = { label: value.label, raw: value.text, spellings: spellingsOf(text, value.text) }; } catch (e) { return; }
          changed = true;
        }
        known.delete(text);
        known.set(text, before);
      });
      if (changed) { index(); }
    } catch (e) { /* a URL nobody can read holds nothing to remember */ }
  }
  // Every part, also after a match: /success/K1?next=/success/K2 holds two keys. In a query '&' ends a value.
  function valuesOf(url) {
    var token = asOneToken(url), values = [], delimiters = /[?#]/g;
    if (!/^[\/\\]/.test(token)) { token = '/' + token; }
    for (var start = 0, end; start < token.length; start = end + 1) {
      delimiters.lastIndex = start;
      var found = delimiters.exec(token);
      end = found ? found.index : token.length;
      var text = token.slice(start, end);
      if (/[\/%\\]/.test(text)) {
        var path = parsePath(text), resolved = withoutDots(path, true);
        if (applyRules(resolved, values) === null && resolved !== path) { applyRules(withoutDots(path, false), values); }
      }
      delimiters = /[?#&]/g;
    }
    return values;
  }
  // THE rule: it looks like an identifier or a key, not like a word ("request", "create"), which other text uses too.
  function isIdentifier(text) {
    if (text.length < 6 || (text.length < 20 && !/[0-9]/.test(text))) { return false; }
    // Not a word of a pattern itself, or the URLs the pattern is there to find would be hidden from it.
    var lower = text.toLowerCase();
    return !urlRules.some(function (rule) { return rule.some(function (part) { return part.literal.indexOf(lower) >= 0 || part.text.toLowerCase().indexOf(lower) >= 0; }); });
  }
  // Throws on half a surrogate pair.
  function spellingsOf(text, raw) {
    var encoded = encodeURIComponent(text);
    var strict = encoded.replace(/[!'()*]/g, function (c) { return '%' + c.charCodeAt(0).toString(16).toUpperCase(); });
    return [text, raw, encoded, strict, strict.replace(/%../g, function (c) { return c.toLowerCase(); })];
  }
  function startAt(text, at) {
    return (((text.charCodeAt(at) * 31 + text.charCodeAt(at + 1)) * 31 + text.charCodeAt(at + 2)) * 31 + text.charCodeAt(at + 3)) & 4095;
  }
  // The spellings by their first 6 characters, the longest first, and a table that rules most places out at once.
  function index() {
    known.forEach(function (value, text) { if (known.size > 200) { known.delete(text); } });
    spellings = Object.create(null);
    starts = new Uint8Array(4096);
    known.forEach(function (value) {
      value.spellings.forEach(function (text) {
        var start = text.slice(0, 6);
        (spellings[start] = spellings[start] || []).push({ text: text, label: value.label });
        starts[startAt(text, 0)] = 1;
      });
    });
    Object.keys(spellings).forEach(function (start) { spellings[start].sort(function (a, b) { return b.text.length - a.text.length; }); });
  }
  // One pass, however many values there are: a batch can be large, and this holds up the page.
  function replaceValues(text) {
    if (!known.size) { return text; }
    var result = '', copied = 0, start = -1, end = 0, label = '';
    function flushMatch() { if (start >= 0) { result += text.slice(copied, start) + label; copied = end; } }
    for (var at = 0; at <= text.length - 6; at++) {
      var list = starts[startAt(text, at)] && spellings[text.slice(at, at + 6)];
      if (!list) { continue; }
      for (var i = 0; i < list.length; i++) {
        if (text.startsWith(list[i].text, at)) {
          // Values that overlap go together, or the end of the second one would stay.
          if (start < 0 || at >= end) { flushMatch(); start = at; end = at; label = list[i].label; }
          end = Math.max(end, at + list[i].text.length);
          break;
        }
      }
    }
    flushMatch();
    return result + text.slice(copied);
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
  // What the browser resolves a relative URL against: a <base> tag moves it away from the page.
  function baseUrl() { return document.baseURI || location.href; }
  // A breadcrumb keeps the path only: query strings and fragments carry tokens and search terms.
  function crumbUrl(url) {
    if (url === undefined || url === null) { return url; }
    var path = String(url).split(/[?#]/)[0];
    // A pattern can only match the path the browser really asks for, so read the URL as the browser does.
    if (urlRules.length) {
      try {
        var resolved = new URL(path || location.pathname, baseUrl());
        remember(resolved.href);
        if (/^https?:$/.test(resolved.protocol)) {
          var written = /^([a-z][a-z\d+.\-]*:|[\/\\]{2})/i.test(path);
          path = (written || resolved.origin !== location.origin ? resolved.origin : '') + resolved.pathname;
        }
      } catch (e) { }
    }
    return path || location.pathname;
  }

  remember(location.href);
  var queue = [];
  var timer = null;
  // For what the page itself calls or listens behind: a fault of this script must not become one of the page.
  function safely(action) { return function () { try { return action.apply(this, arguments); } catch (e) { } }; }
  function enqueue(evt) {
    if (!sampled) { return; }
    evt.ts = Date.now();
    if (!evt.url) { evt.url = location.pathname; }
    remember(location.href);
    queue.push(evt);
    if (!timer) { timer = setTimeout(flush, 3000); }
  }

  function flush() {
    timer = null;
    if (!queue.length) { return; }
    var events = queue.splice(0, 100).map(beforeSend).filter(function (evt) { return evt && typeof evt === 'object'; });
    if (!events.length) { return; }
    try {
      // After beforeSend, so a URL the page's own hook puts back is redacted too.
      var batch = clean({ app: app, session: session, release: release, events: events });
      // A changed name repeats a secret of a URL. Without one the page is shown by its host; the changed one is refused.
      if (batch.app !== app) { batch.app = undefined; }
      // The release the same way: a redacted copy would be a second spelling of it, so a changed one is left out.
      if (batch.release !== release) { batch.release = undefined; }
      batch.key = key;
      var body = JSON.stringify(batch);
      if (typeof fetch === 'function') {
        var headers = { 'content-type': 'application/json' };
        if (key) { headers['x-warp-key'] = key; }
        // Caught, or a refused post would raise unhandledrejection, which is recorded and posted again.
        fetch(endpoint, { method: 'POST', headers: headers, body: body, keepalive: true, mode: 'cors', referrerPolicy: 'origin' }).catch(function () { });
      } else if (navigator.sendBeacon && redactUrl(location.href) === location.href) {
        // A beacon sends the page's own URL as the referrer, and has no option to leave it out.
        navigator.sendBeacon(endpoint, new Blob([body], { type: 'application/json' }));
      }
    } catch (e) { /* lossy by design */ }
  }

  // A copy with every string redacted, property names included. Through JSON first, so a Date or an object with its
  // own toJSON is the text that is sent.
  function clean(batch) {
    if (!urlRules.length) { return batch; }
    var copy = JSON.parse(JSON.stringify(batch));
    copy.events.forEach(function (evt) {
      remember(evt.url);
      if (Array.isArray(evt.breadcrumbs)) { evt.breadcrumbs.forEach(function (c) { if (isUrlData(c, 'data')) { remember(splitUrlData(c)[1]); } }); }
    });
    var cleaned = cleanValue(copy);
    copy.events.forEach(function (evt, i) {
      var target = cleaned.events[i];
      // The fields the server reads as one of a few known words, and numbers it measures with: never a secret, and
      // a changed one costs the event. Anything else in them is cleaned like other text.
      keep(evt, target, ['type', 'level'], /^[a-z]+$/i);
      keep(evt, target, ['traceId'], /^[0-9a-f]{32}$/);
      ['ts', 'value'].forEach(function (name) { if (typeof evt[name] === 'number') { target[name] = evt[name]; } });
      if (Array.isArray(evt.breadcrumbs)) { evt.breadcrumbs.forEach(function (c, n) { if (c && typeof c === 'object') { keep(c, target.breadcrumbs[n], ['type'], /^[a-z]+$/i); } }); }
    });
    return cleaned;
  }
  function keep(from, to, names, shape) {
    names.forEach(function (name) { if (name in to && shape.test(from[name])) { to[name] = from[name]; } });
  }
  // The data of a navigation or fetch breadcrumb is a URL: "/orders", or "GET /orders -> 200".
  function isUrlData(owner, name) { return !!owner && name === 'data' && typeof owner.data === 'string' && (owner.type === 'navigation' || owner.type === 'fetch'); }
  function splitUrlData(owner) {
    var data = owner.data;
    if (owner.type !== 'fetch') { return ['', data.split(/[?#]/)[0], '']; }
    var method = (/^[A-Z]+ /.exec(data) || [''])[0], arrow = data.lastIndexOf(' -> ');
    var end = arrow >= method.length && /^[0-9]+$/.test(data.slice(arrow + 4)) ? arrow : data.length;
    return [method, data.slice(method.length, end).split(/[?#]/)[0], data.slice(end)];
  }
  function cleanValue(value, name, owner) {
    if (typeof value === 'string') {
      if (isUrlData(owner, name)) { var parts = splitUrlData(owner); return parts[0] + redactUrl(replaceValues(parts[1])) + parts[2]; }
      return name === 'url' ? redactUrl(replaceValues(value)) : redactText(replaceValues(value), name === 'data');
    }
    // An order number in a URL is often a number in a property. Only as a whole: part of one says nothing.
    if (typeof value === 'number') { var number = known.get(String(value)); return number ? number.label : value; }
    if (!value || typeof value !== 'object') { return value; }
    if (Array.isArray(value)) { return value.map(function (item) { return cleanValue(item, name); }); }
    // No prototype, so a property named __proto__ is an ordinary one.
    var result = Object.create(null), numbers = Object.create(null);
    Object.keys(value).forEach(function (property) {
      var redacted = redactText(replaceValues(property)), target = redacted;
      // Two names can become the same one; the later gets a number, so neither value is lost.
      while (target in result) { numbers[redacted] = (numbers[redacted] || 1) + 1; target = redacted + ' (' + numbers[redacted] + ')'; }
      result[target] = cleanValue(value[property], property, value);
    });
    return result;
  }

  // The page's hook: return the event (changed or not) to send it, anything else drops it. A hook that throws
  // drops the event: it is often there to keep something private.
  function beforeSend(evt) {
    if (typeof warp.beforeSend !== 'function') { return evt; }
    try { return warp.beforeSend(evt); } catch (e) { return null; }
  }

  var warp = {
    beforeSend: window.warp && window.warp.beforeSend,
    log: safely(function (level, message, props) { enqueue({ type: 'log', level: level || 'info', message: String(message), props: props }); }),
    track: safely(function (name, props) { enqueue({ type: 'event', name: String(name), props: props }); })
  };
  window.warp = warp;

  // The last API call that failed, for an error that follows it. A guess by time, so the server only calls it related.
  var failedCall = null;
  function relatedTrace() { return failedCall && Date.now() - failedCall.at < 30000 ? failedCall.traceId : undefined; }

  window.addEventListener('error', function (e) {
    enqueue({ type: 'error', name: (e.error && e.error.name) || 'Error', message: (e.message || (e.error && e.error.message)), stack: e.error && e.error.stack, traceId: relatedTrace(), breadcrumbs: trail() });
  });
  window.addEventListener('unhandledrejection', safely(function (e) {
    var r = e.reason || {};
    enqueue({ type: 'error', name: r.name || 'UnhandledRejection', message: String(r.message || r), stack: r.stack, traceId: relatedTrace(), breadcrumbs: trail() });
  }));

  if (captureBreadcrumbs) {
    document.addEventListener('click', function (e) { var t = e.target; crumb('click', t && t.tagName ? (t.tagName + (t.id ? '#' + t.id : '')) : 'node'); }, true);
  }
  // Every URL the page shows is read for keys, whatever is captured: a page can come and go without an event, and
  // an error after it still name its key.
  var crumbNavigation = safely(function (url) { crumb('navigation', crumbUrl(url)); });
  var rememberPage = safely(function () { remember(location.href); });
  ['pushState', 'replaceState'].forEach(function (name) {
    var native = history[name], isCrumb = captureBreadcrumbs && name === 'pushState';
    if (!isCrumb && !urlRules.length) { return; }
    history[name] = function () {
      if (isCrumb) { crumbNavigation(arguments[2]); }
      var result = native.apply(this, arguments);
      rememberPage();
      return result;
    };
  });
  if (urlRules.length) {
    addEventListener('popstate', rememberPage);
    addEventListener('hashchange', rememberPage);
  }

  // Distributed tracing: on same-origin API calls, inject a W3C traceparent and emit a 'request' event carrying
  // the trace id. The server adopts that trace id (its endpoint/job telemetry keys on it), so a session's
  // client requests stitch to the server work they triggered — the unified client<->server timeline.
  function hex(n) { var s = ''; for (var i = 0; i < n; i++) { s += Math.floor(Math.random() * 16).toString(16); } return s; }
  function sameOrigin(u) { try { return new URL(u, baseUrl()).origin === location.origin; } catch (e) { return false; } }
  // The trace id of a complete, valid W3C traceparent (version not ff, ids not all zero, nothing after version 00's flags).
  function ownTraceId(v) {
    var m = /^([0-9a-f]{2})-([0-9a-f]{32})-([0-9a-f]{16})-[0-9a-f]{2}(-|$)/.exec(v);
    if (!m || m[1] === 'ff' || /^0+$/.test(m[2]) || /^0+$/.test(m[3]) || (m[1] === '00' && m[4])) { return null; }
    return m[2];
  }
  if (captureRequests && typeof fetch === 'function') {
    var nativeFetch = fetch;
    window.fetch = function (input, init) {
      init = init || {};
      // As fetch reads it: a Request has its url, anything else is its text. A URL object taken for an empty, so local, URL
      // sent the trace and session headers to another origin. Text that cannot be read is no origin of ours.
      var reqUrl; try { reqUrl = input && typeof input.url === 'string' ? input.url : String(input); } catch (e) { reqUrl = 'about:blank'; }
      var method = (init.method || (typeof input !== 'string' && input.method) || 'GET').toUpperCase();
      var traceId = null;
      var local = sameOrigin(reqUrl);
      if (local) {
        traceId = hex(32);
        try {
          var headers = new Headers(init.headers || (typeof input !== 'string' && input.headers) || undefined);
          // A page with tracing of its own keeps its header: the server follows that trace, so that id is the one to report.
          var own = headers.get('traceparent');
          if (own) { traceId = ownTraceId(own); }
          else { headers.set('traceparent', '00-' + traceId + '-' + hex(16) + '-01'); }
          // Propagate the session id as W3C baggage (OTel session.id) so the server stamps it on the request
          // and on every job it spawns — the session threads all the way down.
          if (!headers.has('baggage')) { headers.set('baggage', 'session.id=' + encodeURIComponent(session)); }
          init.headers = headers;
        } catch (e) { traceId = null; }
      }
      var start = (window.performance && performance.now) ? performance.now() : Date.now();
      var done = safely(function (status, aborted) {
        var dur = ((window.performance && performance.now) ? performance.now() : Date.now()) - start;
        crumb('fetch', method + ' ' + crumbUrl(reqUrl) + ' -> ' + status);
        // Never record posts to the ingest endpoint itself (feedback loop).
        if (reqUrl.indexOf(endpoint) === -1) {
          // The latest failure decides, also when it has no usable trace: an older one is no longer the likely cause.
          if (local && !aborted && (status === 0 || status >= 500)) { failedCall = traceId ? { traceId: traceId, at: Date.now() } : null; }
          var pathOnly = reqUrl; try { pathOnly = new URL(reqUrl, baseUrl()).pathname; } catch (e) { }
          enqueue({ type: 'request', name: method, value: Math.round(dur), url: pathOnly, traceId: traceId || undefined, props: { status: status } });
        }
      });
      return nativeFetch.call(this, input, init).then(function (resp) { done(resp.status); return resp; }, function (err) { done(0, err && err.name === 'AbortError'); throw err; });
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
            urls = options.UrlRedactor.Rules.Select(x => x.Template),
            requests = options.CaptureRequests,
            breadcrumbs = options.CaptureBreadcrumbs,
            persistSession = options.PersistSessionId,
        });

        return Content.Replace(ConfigPlaceholder, config, StringComparison.Ordinal);
    }
}
