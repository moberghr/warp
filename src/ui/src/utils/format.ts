import { DateTime } from 'luxon';
import { JobKind, State } from '@/types';

// Uses `Date.now()` rather than `new Date()` for the "now" baseline so demo
// mode can pin the clock via a single `Date.now` override and keep "X ago"
// labels stable across screenshot runs. Luxon (already pulled in by
// chartjs-adapter-luxon) replaces date-fns here so the bundle ships a single
// date library instead of two.
// The dashboard renders identically for every viewer. Every locale-sensitive call site passes this
// rather than defaulting to the host locale — a number, a weekday or a relative label that changes
// per machine makes two people looking at the same deployment see different text, and turns a
// screenshot in a bug report into something that cannot be compared against your own screen.
//
// Nothing here is translated: headers, badges and labels are hardcoded English, so a localised
// "za 10 minuta" or "1.234" was mixed-language output, not localisation. If the dashboard is ever
// really localised, this constant is the seam to make configurable.
export const DASHBOARD_LOCALE = 'en-US';

// `now` is a parameter rather than an internal `Date.now()` so the shared ticker (lib/clockTick) can
// format every label on the page against one instant. Defaulted, so the non-ticking callers are
// unchanged.
export function formatRelativeTime(dateString: string, now: number = Date.now()): string {
  return DateTime.fromJSDate(new Date(dateString))
    .toRelative({ base: DateTime.fromMillis(now), locale: DASHBOARD_LOCALE }) ?? '';
}

// How far past its instant a pending row may sit before the label stops saying "due now" — and it
// has to cover the worst-case HEALTHY latency, or "overdue" accuses a working deployment. A
// scheduled job waits up to ScheduledActivationInterval (10s) to be flipped to Enqueued, and then,
// on a multi-server deployment without UseDatabasePush(), up to MaxPollingInterval (30s) for a peer
// server's worker backoff — the activating server's own workers get the in-process JobEnqueued
// signal, its peers do not. 40s of normal, so 30s was too tight.
export const DUE_GRACE_MS = 60_000;

export type CountdownPhase = 'future' | 'due' | 'overdue';

export function countdownPhase(dateString: string, now: number = Date.now()): CountdownPhase {
  const delta = new Date(dateString).getTime() - now;

  // An unparseable timestamp reads as 'future' so it neither claims to be overdue nor asks the page
  // to refetch; formatCountdown renders it as empty, the way Luxon degrades for the same input.
  if (Number.isNaN(delta) || delta >= 1_000) {
    return 'future';
  }

  return delta > -DUE_GRACE_MS ? 'due' : 'overdue';
}

// Largest whole unit, hand-rolled rather than Luxon's `toRelative`, because a countdown needs the
// same phrasing on both sides of zero: "in 45 seconds" / "overdue by 45 seconds". Stops at days —
// past that nobody is watching a countdown, and "in 40 days" beats "in 1 month" for a cron preview.
/**
 * A millisecond duration, the one format every page uses: "<1ms", "850ms", "3.4s", "2m 5s", "1h 3m", "2d 4h".
 * DeployVerdictMath.Duration (Core) mirrors it for the verdict's reasons: change both.
 * Rounds to the unit it shows before it splits, so a value just under a boundary carries over
 * ("1m 0s", never "60.0s" or "1m 60s"). Null or not a number reads "—".
 */
export function formatMs(ms: number | null | undefined): string {
  if (ms == null || !Number.isFinite(ms)) return '—';
  if (ms > 0 && ms < 1) return '<1ms';
  const millis = Math.round(ms);
  if (millis < 1000) return `${millis}ms`;
  const tenths = Math.round(ms / 100);
  if (tenths < 600) return `${(tenths / 10).toFixed(1)}s`;
  const seconds = Math.round(ms / 1000);
  if (seconds < 3600) return `${Math.floor(seconds / 60)}m ${seconds % 60}s`;
  const minutes = Math.round(ms / 60_000);
  if (minutes < 1440) return `${Math.floor(minutes / 60)}h ${minutes % 60}m`;
  const hours = Math.round(ms / 3_600_000);

  return `${Math.floor(hours / 24)}d ${hours % 24}h`;
}

/**
 * A configured interval in seconds (a schedule, a retry delay, a task's period), the app's second duration format.
 * The two are kept apart on purpose:
 * - formatMs is for MEASURED durations (how long something took): "3.4s", "2m 5s".
 * - formatInterval is for CONFIGURED values someone chose in round units: "15s", "1m", "5m", "6h", "1d".
 * A value that is a whole number of the largest unit it reaches shows in that unit alone; one that is not
 * (90 → "1m 30s") falls back to formatMs's split so nothing is rounded away. Null or not a number reads "—".
 */
export function formatInterval(seconds: number | null | undefined): string {
  if (seconds == null || !Number.isFinite(seconds)) return '—';
  const units: [number, string][] = [[86_400, 'd'], [3_600, 'h'], [60, 'm']];
  for (const [size, suffix] of units) {
    if (seconds >= size && seconds % size === 0) return `${seconds / size}${suffix}`;
  }
  if (seconds < 60 && Number.isInteger(seconds)) return `${seconds}s`;

  return formatMs(seconds * 1000);
}

/** formatMs for an aggregate where zero means "no samples": zero or less reads "—". */
export function formatPositiveMs(ms: number | null | undefined): string {
  return ms != null && ms > 0 ? formatMs(ms) : '—';
}

export function formatDurationRough(ms: number): string {
  const seconds = Math.floor(Math.abs(ms) / 1000);
  if (seconds < 60) {
    return plural(seconds, 'second');
  }

  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) {
    return plural(minutes, 'minute');
  }

  const hours = Math.floor(minutes / 60);
  if (hours < 24) {
    return plural(hours, 'hour');
  }

  return plural(Math.floor(hours / 24), 'day');
}

// The label for an instant something is still *waiting for*: a scheduled job, a retry's next attempt,
// a webhook's next delivery, a recurring job's next firing.
//
// Luxon would happily flip "in 30 seconds" to "30 seconds ago" on its own, and for those surfaces
// that reading is wrong: a past `scheduleTime` means the row is due and waiting on activation plus a
// worker, not that it already ran. "due now" says waiting; "overdue by 5 minutes" says something is
// actually wrong (a stopped scheduler, a drained worker pool) instead of quietly claiming a run.
export function formatCountdown(dateString: string, now: number = Date.now()): string {
  const delta = new Date(dateString).getTime() - now;

  if (Number.isNaN(delta)) {
    return '';
  }

  switch (countdownPhase(dateString, now)) {
    case 'future':
      return `in ${formatDurationRough(delta)}`;
    case 'due':
      return 'due now';
    default:
      return `overdue by ${formatDurationRough(delta)}`;
  }
}

export function formatDateTimeExact(dateString: string): string {
  return DateTime.fromJSDate(new Date(dateString)).toFormat('yyyy-MM-dd HH:mm:ss.SSS');
}

// Second precision — the default for every surface. Milliseconds are three digits of noise in a
// table column: they widen it, they compete with the relative label beside them, and nobody scans a
// list by fractions of a second. The full instant stays one hover away (see RelativeTime), so the
// precision is not lost, just not spent on the default read.
export function formatDateTimeSecond(dateString: string): string {
  return DateTime.fromJSDate(new Date(dateString)).toFormat('yyyy-MM-dd HH:mm:ss');
}

// Minute precision for the recurring surfaces (next/last execution, firing history): a cron
// occurrence is minute-aligned, and a run starts within a scheduler tick of one or at a manual
// trigger, where the minute is what a reader scans for; seconds and milliseconds are noise
// there. Job/log timestamps keep the exact formatter.
export function formatDateTimeMinute(dateString: string): string {
  return DateTime.fromJSDate(new Date(dateString)).toFormat('yyyy-MM-dd HH:mm');
}

export type TimePrecision = 'exact' | 'second' | 'minute';

// The absolute half of a timestamp, at whichever precision the surface asked for. Lives here rather
// than in RelativeTime so that component file only exports components (fast-refresh rule).
export function absoluteLabel(dateString: string, precision: TimePrecision = 'second'): string {
  if (precision === 'minute') {
    return formatDateTimeMinute(dateString);
  }

  return precision === 'exact' ? formatDateTimeExact(dateString) : formatDateTimeSecond(dateString);
}

export function shortType(fullType: string | null | undefined): string {
  if (!fullType) return '—';
  return shortClrName(fullType.trim());
}

// A CLR type name without namespaces and assemblies; a generic one keeps its arguments, so
// `Ns.Handler`1[[Ns.Order, App]], Lib` reads `Handler<Order>` (it read `Order`, the handler's argument).
function shortClrName(name: string): string {
  const tick = name.indexOf('`');
  const comma = name.indexOf(',');
  if (tick < 0 || (comma >= 0 && comma < tick)) {
    const parts = name.split(',')[0].split('.');
    return parts[parts.length - 1];
  }

  const base = name.slice(0, tick).split('.').pop() ?? name;
  const open = name.indexOf('[', tick);
  if (open < 0) return base;

  const args: string[] = [];
  let depth = 0;
  let start = -1;
  for (let i = open + 1; i < name.length; i++) {
    const c = name[i];
    if (c === '[') {
      if (depth === 0) start = i + 1;
      depth++;
    } else if (c === ']') {
      if (depth === 0) break;
      depth--;
      if (depth === 0) args.push(name.slice(start, i));
    }
  }

  return args.length > 0 ? `${base}<${args.map(shortClrName).join(', ')}>` : base;
}

/**
 * The one table of job states: the slug the API takes and returns (`?state=failed`, child counts), the label,
 * and the chip colour every badge and count uses. Listed in the order a state sidebar shows them.
 */
// The states in lifecycle order: the order of every list of states (the child sidebar). Object.values(STATE_META)
// would not do, since a record with numeric keys iterates in key order (Enqueued first, Scheduled last).
export const STATE_ORDER: readonly State[] = [
  State.Awaiting, State.Scheduled, State.Enqueued, State.Processing, State.Completed, State.Failed, State.Deleted,
];

export const STATE_META: Record<State, { slug: string; label: string; color: string }> = {
  [State.Awaiting]: { slug: 'awaiting', label: 'Awaiting', color: 'bg-yellow-100 text-yellow-800 dark:bg-yellow-900 dark:text-yellow-300' },
  [State.Scheduled]: { slug: 'scheduled', label: 'Scheduled', color: 'bg-amber-100 text-amber-800 dark:bg-amber-900 dark:text-amber-300' },
  [State.Enqueued]: { slug: 'enqueued', label: 'Enqueued', color: 'bg-blue-100 text-blue-800 dark:bg-blue-900 dark:text-blue-300' },
  [State.Processing]: { slug: 'processing', label: 'Processing', color: 'bg-purple-100 text-purple-800 dark:bg-purple-900 dark:text-purple-300' },
  [State.Completed]: { slug: 'completed', label: 'Completed', color: 'bg-green-100 text-green-800 dark:bg-green-900 dark:text-green-300' },
  [State.Failed]: { slug: 'failed', label: 'Failed', color: 'bg-red-100 text-red-800 dark:bg-red-900 dark:text-red-300' },
  [State.Deleted]: { slug: 'deleted', label: 'Deleted', color: 'bg-gray-100 text-gray-800 dark:bg-gray-800 dark:text-gray-300' },
};

const UNKNOWN_STATE_COLOR = 'bg-gray-100 text-gray-800 dark:bg-gray-800 dark:text-gray-300';

export function kindLabel(kind: number | null | undefined): string {
  if (kind === JobKind.Batch) return 'Batch';
  if (kind === JobKind.Message) return 'Message';

  return 'Job';
}

export function stateName(state: State): string {
  return STATE_META[state]?.label ?? 'Unknown';
}

export function stateColor(state: State): string {
  return STATE_META[state]?.color ?? UNKNOWN_STATE_COLOR;
}

// Job ids are UUIDv7: the leading 12 hex digits are the creation millisecond, so jobs created close
// together share a prefix. The tail is random (on v4 ids too), and it is still a literal substring of
// the full id, so a short id can be found by searching the full id on the detail page or in logs.
export function shortId(id: string): string {
  return id.slice(-8);
}

// IANA reason phrases for the status codes that realistically show up in call logs; anything
// unmapped falls back to its class so the hover label never comes up empty.
const httpStatusNames: Record<number, string> = {
  100: 'Continue', 101: 'Switching Protocols',
  200: 'OK', 201: 'Created', 202: 'Accepted', 204: 'No Content', 206: 'Partial Content',
  301: 'Moved Permanently', 302: 'Found', 303: 'See Other', 304: 'Not Modified', 307: 'Temporary Redirect', 308: 'Permanent Redirect',
  400: 'Bad Request', 401: 'Unauthorized', 402: 'Payment Required', 403: 'Forbidden', 404: 'Not Found',
  405: 'Method Not Allowed', 406: 'Not Acceptable', 407: 'Proxy Authentication Required', 408: 'Request Timeout',
  409: 'Conflict', 410: 'Gone', 411: 'Length Required', 412: 'Precondition Failed', 413: 'Content Too Large',
  414: 'URI Too Long', 415: 'Unsupported Media Type', 416: 'Range Not Satisfiable', 417: 'Expectation Failed',
  418: "I'm a Teapot", 421: 'Misdirected Request', 422: 'Unprocessable Content', 423: 'Locked', 424: 'Failed Dependency',
  425: 'Too Early', 426: 'Upgrade Required', 428: 'Precondition Required', 429: 'Too Many Requests',
  431: 'Request Header Fields Too Large', 451: 'Unavailable For Legal Reasons',
  500: 'Internal Server Error', 501: 'Not Implemented', 502: 'Bad Gateway', 503: 'Service Unavailable',
  504: 'Gateway Timeout', 505: 'HTTP Version Not Supported',
};

export function httpStatusName(code: number): string {
  const name = httpStatusNames[code];
  if (name) return name;
  if (code >= 100 && code < 200) return 'Informational';
  if (code >= 200 && code < 300) return 'Success';
  if (code >= 300 && code < 400) return 'Redirection';
  if (code >= 400 && code < 500) return 'Client Error';
  if (code >= 500 && code < 600) return 'Server Error';
  return 'Unknown';
}

export function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(0)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(0)} MB`;

  return `${(bytes / (1024 * 1024 * 1024)).toFixed(1)} GB`;
}

function plural(value: number, unit: string): string {
  return `${value} ${unit}${value === 1 ? '' : 's'}`;
}
