import { describe, it, expect } from 'vitest';
import {
  lastRunHref,
  lastRunTime,
  isLastRunCleanedUp,
  isLastRunOutcomeUnknown,
  describeCron,
  isUtcZone,
  missedRunsLabel,
  runsLabel,
  hasEnded,
  endedReason,
  endLabel,
  scheduleNotes,
} from './recurringModel';
import { MissedRunPolicy, State } from '@/types';

describe('lastRunTime', () => {
  it('is the last run, not the scheduler bookkeeping, when a manual trigger came later', () => {
    expect(
      lastRunTime({ lastRunAt: '2026-11-03T09:41:00Z', lastExecution: '2026-11-03T02:00:00Z' }),
    ).toBe('2026-11-03T09:41:00Z');
  });

  it('reports a definition only ever triggered manually, which the scheduler never fired', () => {
    // Issue #472: lastExecution is null here, and reading it made the page say "Never".
    expect(lastRunTime({ lastRunAt: '2026-11-03T09:41:00Z', lastExecution: null })).toBe('2026-11-03T09:41:00Z');
  });

  it('falls back to the scheduler bookkeeping when the history no longer holds a run', () => {
    expect(lastRunTime({ lastRunAt: null, lastExecution: '2026-11-03T02:00:00Z' })).toBe('2026-11-03T02:00:00Z');
  });

  it('is null when the definition never ran', () => {
    expect(lastRunTime({ lastRunAt: null, lastExecution: null })).toBeNull();
  });
});

describe('lastRunHref', () => {
  it('links to the job detail while the job row is live', () => {
    expect(lastRunHref({ lastJobId: 'abc', lastRunCleanedUp: false })).toBe('/detail/abc');
  });

  it('does not link a cleaned-up run, even though its outcome is known', () => {
    // ExpirationCleanup stamped FinalState, but the Job row — and its detail page — is gone.
    expect(lastRunHref({ lastJobId: null, lastRunCleanedUp: true })).toBeNull();
  });

  it('does not link on either signal alone — a stale id must never reach a missing job', () => {
    expect(lastRunHref({ lastJobId: 'abc', lastRunCleanedUp: true })).toBeNull();
    expect(lastRunHref({ lastJobId: null, lastRunCleanedUp: false })).toBeNull();
  });
});

describe('isLastRunCleanedUp', () => {
  it('is true when a run happened and its job row was swept', () => {
    expect(isLastRunCleanedUp({ hasLastRun: true, lastRunCleanedUp: true })).toBe(true);
  });

  it('is false when the definition never fired', () => {
    expect(isLastRunCleanedUp({ hasLastRun: false, lastRunCleanedUp: true })).toBe(false);
  });

  it('is false while the job row is still there', () => {
    expect(isLastRunCleanedUp({ hasLastRun: true, lastRunCleanedUp: false })).toBe(false);
  });
});

describe('isLastRunOutcomeUnknown', () => {
  it('is true only for a run swept before FinalState stamping existed', () => {
    expect(isLastRunOutcomeUnknown({ hasLastRun: true, lastState: null })).toBe(true);
  });

  it('is false once the outcome was preserved', () => {
    expect(isLastRunOutcomeUnknown({ hasLastRun: true, lastState: State.Completed })).toBe(false);
  });

  it('is false when the definition never fired', () => {
    expect(isLastRunOutcomeUnknown({ hasLastRun: false, lastState: null })).toBe(false);
  });
});

describe('describeCron', () => {
  it('reads the documented 5-part forms in plain English', () => {
    expect(describeCron('* * * * *')).toBe('Every minute');
    expect(describeCron('0 9 * * *')).toBe('At 09:00 AM');
    expect(describeCron('*/5 * * * *')).toBe('Every 5 minutes');
    expect(describeCron('0 9 * * 1-5')).toBe('At 09:00 AM, Monday through Friday');
    expect(describeCron('0 0 1 * *')).toBe('At 12:00 AM, on day 1 of the month');
  });

  it('handles the 6-part form with leading seconds', () => {
    expect(describeCron('30 0 9 * * *')).toBe('At 09:00:30 AM');
  });

  it('returns null instead of throwing on an unparseable expression', () => {
    // A bad cron must never blank the page — the raw expression is still displayed beside this.
    expect(describeCron('not a cron')).toBeNull();
    expect(describeCron('99 99 99 99 99')).toBeNull();
  });

  it('returns null for a missing or blank expression', () => {
    expect(describeCron(null)).toBeNull();
    expect(describeCron(undefined)).toBeNull();
    expect(describeCron('   ')).toBeNull();
  });
});

describe('describeCron with a time zone', () => {
  it('names the zone after the reading when it is not UTC', () => {
    expect(describeCron('0 9 * * *', 'Europe/Zagreb')).toBe('At 09:00 AM (Europe/Zagreb)');
  });

  it('adds nothing for UTC, however the host spelled it, or without a zone', () => {
    expect(describeCron('0 9 * * *', null)).toBe('At 09:00 AM');
    expect(describeCron('0 9 * * *', 'UTC')).toBe('At 09:00 AM');
    expect(describeCron('0 9 * * *', 'Etc/UTC')).toBe('At 09:00 AM');
  });

  it('still returns null for an unparseable expression', () => {
    expect(describeCron('not a cron', 'Europe/Zagreb')).toBeNull();
  });
});

describe('isUtcZone', () => {
  it('is true for no zone and the UTC ids, false for a real zone', () => {
    expect(isUtcZone(null)).toBe(true);
    expect(isUtcZone('utc')).toBe(true);
    expect(isUtcZone('Europe/Zagreb')).toBe(false);
  });
});

describe('missedRunsLabel', () => {
  it('labels every policy', () => {
    expect(missedRunsLabel(MissedRunPolicy.RunOnce)).toBe('Run once');
    expect(missedRunsLabel(MissedRunPolicy.RunAll)).toBe('Run each missed occurrence');
    expect(missedRunsLabel(MissedRunPolicy.Skip)).toBe('Skip missed occurrences');
  });
});

describe('the end of a definition', () => {
  const running = { nextExecution: '2026-12-01T08:00:00Z', endAt: null, maxRuns: null, runCount: 4 };

  it('counts runs against the limit when there is one', () => {
    expect(runsLabel({ maxRuns: 10, runCount: 4 })).toBe('4 of 10');
    expect(runsLabel({ maxRuns: null, runCount: 4 })).toBe('4');
  });

  it('a definition with a next execution has not ended, whatever its end', () => {
    expect(hasEnded({ ...running, maxRuns: 4 })).toBe(false);
    expect(endedReason({ ...running, maxRuns: 4 })).toBeNull();
  });

  it('ended by its run limit says so', () => {
    const job = { ...running, nextExecution: null, maxRuns: 4 };

    expect(hasEnded(job)).toBe(true);
    expect(endedReason(job)).toBe('Ended after 4 of 4 runs');
  });

  it('ended by its end date says so, to the minute', () => {
    const job = { ...running, nextExecution: null, endAt: '2027-06-30T22:00:00Z' };

    expect(hasEnded(job)).toBe(true);
    expect(endedReason(job)).toMatch(/^Ended: no occurrence before \d{4}-\d{2}-\d{2} \d{2}:\d{2}$/);
  });

  it('a cleared next execution with no end set is not an ending', () => {
    expect(hasEnded({ ...running, nextExecution: null })).toBe(false);
  });

  it('describes the end a running definition was given, or nothing without one', () => {
    expect(endLabel({ endAt: null, maxRuns: null, runCount: 0 })).toBeNull();
    expect(endLabel({ endAt: null, maxRuns: 10, runCount: 3 })).toBe('3 of 10 runs');
    expect(endLabel({ endAt: '2027-06-30T22:00:00Z', maxRuns: 10, runCount: 3 })).toMatch(/^until \d{4}-\d{2}-\d{2} \d{2}:\d{2}, 3 of 10 runs$/);
  });
});

describe('scheduleNotes', () => {
  it('is empty for a definition registered without options', () => {
    expect(scheduleNotes({ missedRuns: MissedRunPolicy.RunOnce, endAt: null, maxRuns: null, runCount: 7 })).toEqual([]);
  });

  it('names a policy other than the default and the end', () => {
    expect(scheduleNotes({ missedRuns: MissedRunPolicy.Skip, endAt: null, maxRuns: 5, runCount: 1 })).toEqual([
      'Missed runs: Skip missed occurrences',
      'Ends: 1 of 5 runs',
    ]);
  });
});
