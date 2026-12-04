import { describe, it, expect } from 'vitest';
import { allTimeOutcomes, formatCount, retainedSummary, SIDEBAR_RETAINED_HINT, ALL_TIME_HINT } from './allTimeTotals';

const stats = { totalSucceeded: 58931, totalFailed: 12, totalDeleted: 340 };

describe('allTimeOutcomes', () => {
  it('lists the three outcome counters in lifecycle order', () => {
    expect(allTimeOutcomes(stats)).toEqual([
      { key: 'succeeded', value: 58931, label: 'succeeded' },
      { key: 'failed', value: 12, label: 'failed' },
      { key: 'deleted', value: 340, label: 'deleted' },
    ]);
  });
});

describe('retainedSummary', () => {
  it('puts stats:succeeded beside the completed list, labelled as succeeded rather than completed', () => {
    const summary = retainedSummary('completed', 1204, stats);

    expect(summary).toMatchObject({ retained: 1204, allTime: 58931, allTimeLabel: 'succeeded all time' });
    expect(summary?.hint).toContain('JobExpirationTimeout');
    expect(summary?.hint).toContain('once per run');
  });

  it('puts stats:deleted beside the deleted list', () => {
    expect(retainedSummary('deleted', 7, stats)).toMatchObject({ retained: 7, allTime: 340, allTimeLabel: 'deleted all time' });
  });

  it.each(['failed', 'enqueued', 'scheduled', 'processing', 'awaiting', 'retrying'])(
    'leaves the %s list on its plain total',
    (state) => {
      expect(retainedSummary(state, 5, stats)).toBeNull();
    },
  );

  it('falls back to the plain total until the status payload has arrived', () => {
    expect(retainedSummary('completed', 5, null)).toBeNull();
  });
});

describe('copy', () => {
  it('has no em dashes', () => {
    const all = [
      ALL_TIME_HINT,
      ...Object.values(SIDEBAR_RETAINED_HINT),
      retainedSummary('completed', 1, stats)!.hint,
      retainedSummary('deleted', 1, stats)!.hint,
    ];

    for (const text of all) {
      expect(text).not.toContain('—');
    }
  });

  it('formats counts with grouping', () => {
    expect(formatCount(1248305)).toBe('1,248,305');
  });
});
