import { formatBrokerWait } from '@/lib/bridge';
import type { BridgeQueue, BridgeQueuePoint } from '@/types/bridges';

/** A bucket's count as a per-minute rate; buckets of different tiers (5 min, hour, day) stay comparable. */
export function perMinute(count: number, minutes: number): number {
  return minutes > 0 ? count / minutes : 0;
}

/**
 * The minutes of a bucket that have happened by `windowEnd`: all of them for a past bucket, the elapsed part (at
 * least one minute) for the bucket still filling. Dividing the newest bucket's count by its full length drew every
 * live chart with a false drop at the right edge.
 */
export function coveredMinutes(start: string, minutes: number, windowEnd: string): number {
  const elapsed = (new Date(windowEnd).getTime() - new Date(start).getTime()) / 60_000;

  return Math.min(minutes, Math.max(1, elapsed));
}

/** The windows the Queues pages offer, in hours (the server caps at 168). */
export const QUEUE_WINDOWS = [
  { hours: 1, label: '1 h' },
  { hours: 6, label: '6 h' },
  { hours: 24, label: '24 h' },
  { hours: 168, label: '7 d' },
] as const;

/** "in", "out" or "in · out": whether the application receives from the queue, sends to it, or both. */
export function directionLabel(queue: Pick<BridgeQueue, 'listeners' | 'sentTo'>): string {
  const parts = [queue.listeners.length > 0 ? 'in' : null, queue.sentTo ? 'out' : null].filter(Boolean);
  return parts.join(' · ');
}

/**
 * Only sent to: no listener and nothing received in the window (a partner's queue, an SNS topic). Its page leaves out
 * the receive-side numbers, which would read as zero for something the application never receives from.
 */
export function isSendOnly(queue: Pick<BridgeQueue, 'listeners' | 'sentTo' | 'stats'>): boolean {
  return queue.sentTo && queue.listeners.length === 0 && queue.stats.received === 0;
}

/** A bucket-resolution duration: "250ms", "2.5s", "15m", "6h"; a dash when there is no sample. */
export function formatBucketMs(ms: number | null | undefined): string {
  if (ms == null) return '—';
  // The broker-wait formatter, so a wait reads the same on every bridge page; a bucket bound is round, so a zero
  // smaller unit or tenth is left off ("15m", not "15m 0s"; "1s", not "1.0s").
  return formatBrokerWait(ms).replace(/ 0[sm]$/, '').replace(/\.0s$/, 's');
}

/** The worst of the queue's listener states, for one badge on the overview row. */
export function worstState(queue: Pick<BridgeQueue, 'listeners'>): 'running' | 'failing' | 'stopped' | null {
  if (queue.listeners.length === 0) return null;
  if (queue.listeners.some((x) => x.state === 'failing')) return 'failing';
  if (queue.listeners.some((x) => x.state === 'running')) return 'running';
  return 'stopped';
}

/** All failures of the window, both directions. */
export function failureCount(queue: Pick<BridgeQueue, 'stats'>): number {
  const s = queue.stats;
  return s.unmapped + s.receiveFailures + s.sendFailures;
}

export interface QueueSeries {
  label: string;
  color: string;
  /** Dashed line, so a series that often equals another (sent vs received on one queue) stays visible. */
  dashed?: boolean;
  value: (point: BridgeQueuePoint) => number;
}

/**
 * The series with at least one non-zero point: a send-only queue's chart has no Received line lying on zero (and a
 * receive-only one no Sent line), and a failure chart lists only the kinds that happened.
 */
export function seriesWithData(points: BridgeQueuePoint[], series: QueueSeries[]): QueueSeries[] {
  return series.filter((s) => points.some((p) => s.value(p) > 0));
}

/**
 * The chart.js datasets of a queue chart: per-minute rates as lines (`rate`), otherwise stacked counts. Chart.js
 * draws the first dataset on top, so a dashed series is ordered first: drawn under an equal solid line it vanished.
 */
export function queueDatasets(points: BridgeQueuePoint[], series: QueueSeries[], rate: boolean, windowEnd: string) {
  return series.map((s) => ({
    label: s.label,
    borderColor: s.color,
    backgroundColor: s.color,
    pointRadius: 0,
    borderWidth: 2,
    borderDash: s.dashed ? [6, 4] : undefined,
    order: s.dashed ? -1 : 0,
    stack: rate ? undefined : 's',
    data: (rate ? withQuietBuckets(points, windowEnd) : points).map((p) => ({
      x: new Date(p.start).getTime(),
      y: rate ? perMinute(s.value(p), coveredMinutes(p.start, p.minutes, windowEnd)) : s.value(p),
    })),
  }));
}

const quiet = (start: number, minutes: number): BridgeQueuePoint => ({
  start: new Date(start).toISOString(),
  minutes,
  received: 0,
  duplicates: 0,
  unmapped: 0,
  receiveFailures: 0,
  sent: 0,
  sendFailures: 0,
});

/**
 * The server returns only buckets with traffic, so a line drawn through them crossed a quiet stretch as one
 * diagonal. This adds zero points where a gap starts and ends (and after the last bucket, up to the window end), so
 * the line drops to zero and stays there.
 */
export function withQuietBuckets(points: BridgeQueuePoint[], windowEnd: string): BridgeQueuePoint[] {
  const sorted = [...points].sort((a, b) => new Date(a.start).getTime() - new Date(b.start).getTime());
  const end = new Date(windowEnd).getTime();
  const filled: BridgeQueuePoint[] = [];
  sorted.forEach((p, i) => {
    filled.push(p);
    const pEnd = new Date(p.start).getTime() + p.minutes * 60_000;
    const next = sorted[i + 1];
    const gapEnd = next ? new Date(next.start).getTime() : end;
    if (pEnd >= gapEnd) return;
    filled.push(quiet(pEnd, p.minutes));
    const lastQuiet = next ? gapEnd - next.minutes * 60_000 : null;
    if (lastQuiet != null && lastQuiet > pEnd) filled.push(quiet(lastQuiet, next!.minutes));
  });
  return filled;
}
