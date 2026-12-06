import { describe, it, expect } from 'vitest';
import { coveredMinutes, queueDatasets, seriesWithData, directionLabel, failureCount, formatBucketMs, isSendOnly, perMinute, withQuietBuckets, worstState } from './bridgeQueueModel';
import type { BridgeListener, BridgeQueueStats } from '@/types/bridges';

const listener = (state: BridgeListener['state']): BridgeListener => ({
  name: 'l', kind: 'sqs', address: 'q', queue: null, state, instances: 1, lastReceiveAt: null, lastErrorAt: null,
});

const stats = (s: Partial<BridgeQueueStats>): BridgeQueueStats => ({
  received: 0, duplicates: 0, unmapped: 0, receiveFailures: 0, sent: 0, sendFailures: 0,
  waitP50Ms: null, waitP95Ms: null, sendP50Ms: null, sendP95Ms: null, ...s,
});

describe('bridge queue model', () => {
  it('names the directions', () => {
    expect(directionLabel({ listeners: [listener('running')], sentTo: false })).toBe('in');
    expect(directionLabel({ listeners: [], sentTo: true })).toBe('out');
    expect(directionLabel({ listeners: [listener('running')], sentTo: true })).toBe('in · out');
  });

  it('tells a send-only target (a partner queue, a topic) from a queue the application receives from', () => {
    expect(isSendOnly({ sentTo: true, listeners: [], stats: stats({ sent: 4 }) })).toBe(true);
    expect(isSendOnly({ sentTo: true, listeners: [], stats: stats({ received: 3 }) })).toBe(false);
    expect(isSendOnly({ sentTo: true, listeners: [listener('running')], stats: stats({}) })).toBe(false);
  });

  it('formats bucket-resolution durations', () => {
    expect(formatBucketMs(null)).toBe('—');
    expect(formatBucketMs(250)).toBe('250ms');
    expect(formatBucketMs(2500)).toBe('2.5s');
    expect(formatBucketMs(900_000)).toBe('15m');
    expect(formatBucketMs(21_600_000)).toBe('6h');
    expect(formatBucketMs(5400_000)).toBe('1h 30m');
    expect(formatBucketMs(1000)).toBe('1s');
  });

  it('shows the worst listener state, none for a send-only queue', () => {
    expect(worstState({ listeners: [] })).toBeNull();
    expect(worstState({ listeners: [listener('running'), listener('failing')] })).toBe('failing');
    expect(worstState({ listeners: [listener('stopped'), listener('running')] })).toBe('running');
  });

  it('adds up failures of both directions, not duplicates', () => {
    expect(failureCount({ stats: stats({ unmapped: 2, receiveFailures: 1, sendFailures: 3, duplicates: 9 }) })).toBe(6);
  });

  it('turns a bucket count into a per-minute rate', () => {
    expect(perMinute(300, 5)).toBe(60);
    expect(perMinute(60, 60)).toBe(1);
    expect(perMinute(5, 0)).toBe(0);
  });
});

describe('coveredMinutes', () => {
  it('is the whole bucket once it has passed', () => {
    expect(coveredMinutes('2026-12-03T12:35:00Z', 5, '2026-12-03T12:45:30Z')).toBe(5);
  });

  it('is the elapsed part of the bucket still filling, so its rate is not diluted', () => {
    expect(coveredMinutes('2026-12-03T12:45:00Z', 5, '2026-12-03T12:47:00Z')).toBe(2);
    expect(perMinute(40, coveredMinutes('2026-12-03T12:45:00Z', 5, '2026-12-03T12:47:00Z'))).toBe(20);
  });

  it('is at least a minute right after the bucket opens', () => {
    expect(coveredMinutes('2026-12-03T12:45:00Z', 5, '2026-12-03T12:45:10Z')).toBe(1);
  });
});

describe('queueDatasets', () => {
  const point = { start: '2026-12-03T12:45:00Z', minutes: 5, received: 40, sent: 40, duplicates: 0, unmapped: 0, receiveFailures: 0, sendFailures: 0 };
  const series = [
    { label: 'Received / min', color: 'blue', value: (p: typeof point) => p.received },
    { label: 'Sent / min', color: 'violet', dashed: true, value: (p: typeof point) => p.sent },
  ];

  it('draws the dashed series on top, so it shows where it equals the solid one', () => {
    const [received, sent] = queueDatasets([point], series, true, '2026-12-03T12:47:00Z');

    expect(sent.borderDash).toEqual([6, 4]);
    expect(sent.order).toBeLessThan(received.order);
  });

  it('drops a rate line to zero across buckets with no traffic instead of drawing a diagonal over them', () => {
    const later = { ...point, start: '2026-12-03T13:05:00Z' };
    const [received] = queueDatasets([point, later], series, true, '2026-12-03T13:10:00Z');

    expect(received.data.map((x) => [new Date(x.x).toISOString(), x.y])).toEqual([
      ['2026-12-03T12:45:00.000Z', 8],
      ['2026-12-03T12:50:00.000Z', 0],
      ['2026-12-03T13:00:00.000Z', 0],
      ['2026-12-03T13:05:00.000Z', 8],
    ]);
  });

  it('stacks raw counts, without gap points, for the failures chart', () => {
    const later = { ...point, start: '2026-12-03T13:05:00Z', received: 3 };
    const datasets = queueDatasets([point, later], series, false, '2026-12-03T13:10:00Z');

    expect(datasets.map((x) => x.stack)).toEqual(['s', 's']);
    expect(datasets[0].data.map((x) => x.y)).toEqual([40, 3]);
  });

  it('draws nothing from no points', () => {
    const datasets = queueDatasets([], series, true, '2026-12-03T13:10:00Z');

    expect(datasets.map((x) => x.data)).toEqual([[], []]);
  });

  it('plots the filling bucket at its rate so far', () => {
    const [received] = queueDatasets([point], series, true, '2026-12-03T12:47:00Z');

    expect(received.data[0].y).toBe(20);
  });
});

describe('seriesWithData', () => {
  it('drops a series that is zero at every point, as Received on a send-only queue', () => {
    const points = [
      { start: '2026-12-03T12:40:00Z', minutes: 5, received: 0, sent: 12, duplicates: 0, unmapped: 0, receiveFailures: 0, sendFailures: 0 },
      { start: '2026-12-03T12:45:00Z', minutes: 5, received: 0, sent: 9, duplicates: 0, unmapped: 0, receiveFailures: 0, sendFailures: 0 },
    ];
    const series = [
      { label: 'Received / min', color: 'blue', value: (p: (typeof points)[number]) => p.received },
      { label: 'Sent / min', color: 'violet', value: (p: (typeof points)[number]) => p.sent },
    ];

    expect(seriesWithData(points, series).map((x) => x.label)).toEqual(['Sent / min']);
  });
});

describe('withQuietBuckets', () => {
  const bucket = (start: string, received = 5) => ({ start, minutes: 5, received, sent: 0, duplicates: 0, unmapped: 0, receiveFailures: 0, sendFailures: 0 });
  const starts = (points: { start: string; received: number }[]) => points.map((x) => [new Date(x.start).toISOString().slice(11, 16), x.received]);

  it('drops to zero after the last bucket when the window runs on past it', () => {
    expect(starts(withQuietBuckets([bucket('2026-12-03T12:00:00Z')], '2026-12-03T12:30:00Z'))).toEqual([['12:00', 5], ['12:05', 0]]);
  });

  it('adds one zero point for a one-bucket gap', () => {
    expect(starts(withQuietBuckets([bucket('2026-12-03T12:00:00Z'), bucket('2026-12-03T12:10:00Z')], '2026-12-03T12:15:00Z')))
      .toEqual([['12:00', 5], ['12:05', 0], ['12:10', 5]]);
  });

  it('sorts its input first', () => {
    expect(starts(withQuietBuckets([bucket('2026-12-03T12:05:00Z', 2), bucket('2026-12-03T12:00:00Z', 1)], '2026-12-03T12:10:00Z')))
      .toEqual([['12:00', 1], ['12:05', 2]]);
  });
});
