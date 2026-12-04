import { describe, it, expect } from 'vitest';
import { formatCount, jobsSidebarBadge, retentionHint } from './allTimeTotals';

const stats = { totalSucceeded: 390270688, totalFailed: 1362, totalDeleted: 4817 };

describe('jobsSidebarBadge', () => {
  it('shows stats:succeeded on Completed, exact with separators', () => {
    expect(jobsSidebarBadge('/jobs/completed', 15692, stats)).toEqual({ count: 390270688, display: '390,270,688', title: 'All time' });
  });

  it('shows stats:deleted on Deleted', () => {
    expect(jobsSidebarBadge('/jobs/deleted', 62, stats)).toEqual({ count: 4817, display: '4,817', title: 'All time' });
  });

  it.each(['/jobs/failed', '/jobs/enqueued', '/jobs/scheduled', '/jobs/processing', '/jobs/awaiting', '/jobs/retrying'])(
    'leaves %s on its row count with no title',
    (to) => {
      expect(jobsSidebarBadge(to, 47, stats)).toEqual({ count: 47, display: '47' });
    },
  );

  it('falls back to the row count until the status payload has arrived', () => {
    expect(jobsSidebarBadge('/jobs/completed', 0, null)).toEqual({ count: 0, display: '0' });
  });
});

describe('retentionHint', () => {
  it.each([
    ['completed', 'completed jobs still stored', 'successful runs'],
    ['deleted', 'deleted jobs still stored', 'deletions'],
  ])('explains on %s why the total is below the sidebar badge', (state, stored, counted) => {
    const hint = retentionHint(state)!;

    expect(hint).toContain(stored);
    expect(hint).toContain('JobExpirationTimeout');
    expect(hint).toContain(`all-time count of ${counted}`);
    expect(hint).not.toContain('—');
  });

  it.each(['failed', 'enqueued', 'scheduled', 'processing', 'awaiting', 'retrying'])('gives %s no hint', (state) => {
    expect(retentionHint(state)).toBeNull();
  });
});

describe('formatCount', () => {
  it('groups digits', () => {
    expect(formatCount(390270688)).toBe('390,270,688');
  });
});
