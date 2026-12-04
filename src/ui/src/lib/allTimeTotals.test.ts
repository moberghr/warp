import { describe, it, expect } from 'vitest';
import { compactCount, formatCount, jobsSidebarBadge } from './allTimeTotals';

const stats = { totalSucceeded: 1248305, totalFailed: 1362, totalDeleted: 4817 };

describe('compactCount', () => {
  it.each([
    [0, '0'],
    [999, '999'],
    [4817, '4.8K'],
    [15692, '15.7K'],
    [1248305, '1.2M'],
    [3_400_000_000, '3.4B'],
  ])('%d reads as %s', (value, expected) => {
    expect(compactCount(value)).toBe(expected);
  });
});

describe('jobsSidebarBadge', () => {
  it('shows stats:succeeded on Completed, compact, with the exact number and the retained count in the tooltip', () => {
    const badge = jobsSidebarBadge('/jobs/completed', 15692, stats);

    expect(badge.count).toBe(1248305);
    expect(badge.display).toBe('1.2M');
    expect(badge.title).toBe(
      'All time: 1,248,305 successful runs (a job that ran again after a requeue counts once per run). Still retained: 15,692 completed jobs. Completed and deleted jobs are removed after their retention period (JobExpirationTimeout).',
    );
  });

  it('shows stats:deleted on Deleted', () => {
    const badge = jobsSidebarBadge('/jobs/deleted', 62, stats);

    expect(badge).toMatchObject({ count: 4817, display: '4.8K' });
    expect(badge.title).toContain('All time: 4,817 deletions. Still retained: 62 deleted jobs.');
  });

  it.each(['/jobs/failed', '/jobs/enqueued', '/jobs/scheduled', '/jobs/processing', '/jobs/awaiting', '/jobs/retrying'])(
    'leaves %s on its row count with no tooltip',
    (to) => {
      expect(jobsSidebarBadge(to, 47, stats)).toEqual({ count: 47, display: '47' });
    },
  );

  it('falls back to the row count until the status payload has arrived', () => {
    expect(jobsSidebarBadge('/jobs/completed', 0, null)).toEqual({ count: 0, display: '0' });
  });

  it('has no em dashes in its copy', () => {
    for (const to of ['/jobs/completed', '/jobs/deleted']) {
      expect(jobsSidebarBadge(to, 1, stats).title).not.toContain('—');
    }
  });
});

describe('formatCount', () => {
  it('groups digits', () => {
    expect(formatCount(1248305)).toBe('1,248,305');
  });
});
