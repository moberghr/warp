import { describe, expect, it } from 'vitest';
import { jobTypeStat, matchesJobType } from './jobTypeMatch';

describe('job type matching (jobs-by-type list and its metrics header)', () => {
  const v1 = 'Reports.Jobs.NightlySummaryJob, Reports, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null';

  it('matches a stored assembly-qualified type by its name without the assembly', () => {
    expect(matchesJobType(v1, 'Reports.Jobs.NightlySummaryJob')).toBe(true);
    expect(matchesJobType('Reports.Jobs.NightlySummaryJob', 'Reports.Jobs.NightlySummaryJob')).toBe(true);
    // A generic job's short name is cut inside its first argument: the stored name continues with that comma.
    expect(matchesJobType('Shop.Wrap`1[[Shop.Send, Shop, Version=1.0.0.0]], Shop, Version=1.0.0.0', 'Shop.Wrap`1[[Shop.Send')).toBe(true);
  });

  it.each([
    'Reports.Jobs.NightlySummaryJobV2, Reports, Version=1.0.0.0',
    'Reports.Jobs.NightlySummaryJob+Step, Reports, Version=1.0.0.0',
    'Reports.Jobs.NightlySummaryJob`1[[System.Int32, System.Private.CoreLib]], Reports',
    'Legacy.Reports.Jobs.NightlySummaryJob, Reports, Version=1.0.0.0',
  ])('does not match %s, which only shares text with the name', (stored) => {
    expect(matchesJobType(stored, 'Reports.Jobs.NightlySummaryJob')).toBe(false);
  });

  it('matches a name that carries its assembly only exactly', () => {
    expect(matchesJobType(v1, v1)).toBe(true);
    expect(matchesJobType(v1, 'Reports.Jobs.NightlySummaryJob, Reports')).toBe(false);
    expect(matchesJobType(v1, '')).toBe(false);
  });
});

describe('jobs-by-type header metrics', () => {
  const row = (identifier: string, executedCount: number, errorCount: number, avgDurationMs: number, p95DurationMs: number, p99DurationMs: number) => ({
    identifier,
    executedCount,
    errorCount,
    errorRate: errorCount / executedCount,
    avgDurationMs,
    p95DurationMs,
    p99DurationMs,
  });
  const v1 = row('Shop.Send, Shop, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null', 300, 3, 100, 250, 500);
  const v2 = row('Shop.Send, Shop, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null', 100, 7, 200, 1000, 2500);
  const other = row('Shop.SendLater, Shop, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null', 9, 9, 9, 9, 9);

  it('returns the one row of an assembly-qualified type as it is', () => {
    expect(jobTypeStat([v1, v2, other], v1.identifier)).toEqual({ stat: v1, rows: 1 });
    expect(jobTypeStat([v1, other], 'Shop.Send')).toEqual({ stat: v1, rows: 1 });
  });

  it('adds up the matching rows of a type given without its assembly', () => {
    expect(jobTypeStat([v1, v2, other], 'Shop.Send')).toEqual({
      stat: { identifier: 'Shop.Send', executedCount: 400, errorCount: 10, errorRate: 0.025, avgDurationMs: 125, p95DurationMs: 1000, p99DurationMs: 2500 },
      rows: 2,
    });
  });

  // A row whose executions all failed before the handler ran has a count but no histogram (percentiles 0): it bounds
  // nothing, so the percentiles are the largest over the timed rows, and stay 0 (shown as "—") when none was timed.
  it('bounds the percentiles over the timed rows only', () => {
    const untimed = row('Shop.Send, Shop, Version=3.0.0.0, Culture=neutral, PublicKeyToken=null', 100, 100, 0, 0, 0);

    expect(jobTypeStat([v1, untimed], 'Shop.Send')).toEqual({
      stat: { identifier: 'Shop.Send', executedCount: 400, errorCount: 103, errorRate: 103 / 400, avgDurationMs: 75, p95DurationMs: 250, p99DurationMs: 500 },
      rows: 2,
    });
    expect(jobTypeStat([untimed, { ...untimed, identifier: 'Shop.Send, Shop, Version=4.0.0.0' }], 'Shop.Send')?.stat).toMatchObject({
      executedCount: 200,
      p95DurationMs: 0,
      p99DurationMs: 0,
    });
  });

  it('is null when no row is of that type, or the metrics have not loaded', () => {
    expect(jobTypeStat([other], 'Shop.Send')).toBeNull();
    expect(jobTypeStat(undefined, 'Shop.Send')).toBeNull();
  });
});
