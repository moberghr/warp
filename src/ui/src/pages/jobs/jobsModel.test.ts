import { describe, expect, it } from 'vitest';
import {
  DEFAULT_JOB_LIST_PARAMS,
  jobTypeStat,
  matchesJobType,
  parseJobListParams,
  parseMetricsDimension,
  writeJobListParams,
  writeMetricsDimension,
  type JobListParams,
} from './jobsModel';

const write = (list: JobListParams) => writeJobListParams(new URLSearchParams(), list);

describe('jobs list URL parameters', () => {
  it.each<[JobListParams, string]>([
    [{ page: 3, type: null }, 'page=3'],
    [{ page: 0, type: 'Acme.SendInvoice' }, 'type=Acme.SendInvoice'],
    [{ page: 2, type: 'Acme.Orders+Ship, Acme' }, 'type=Acme.Orders%2BShip%2C+Acme&page=2'],
  ])('round-trips %j', (list, query) => {
    expect(write(list).toString()).toBe(query);
    expect(parseJobListParams(write(list))).toEqual(list);
  });

  it('leaves the defaults out of the URL and lists every key it writes', () => {
    expect(write(DEFAULT_JOB_LIST_PARAMS).toString()).toBe('');
    expect(parseJobListParams(new URLSearchParams())).toEqual(DEFAULT_JOB_LIST_PARAMS);
    expect(new Set(write({ page: 1, type: 'T' }).keys())).toEqual(new Set(['page', 'type']));
  });

  it('keeps other parameters', () => {
    expect(writeJobListParams(new URLSearchParams('x=1&page=9'), { page: 0, type: 'T' }).toString()).toBe('x=1&type=T');
  });

  it.each(['page=abc', 'page=-2', 'page=1.5', 'page=', 'type=', 'type=%20%20'])('ignores the invalid %s and reads the default', (query) => {
    expect(parseJobListParams(new URLSearchParams(query))).toEqual(DEFAULT_JOB_LIST_PARAMS);
  });
});

describe('jobs-by-type metrics dimension', () => {
  it('round-trips the handler dimension and leaves the type default out', () => {
    expect(writeMetricsDimension(new URLSearchParams('page=2'), 'handler').toString()).toBe('page=2&metrics=handler');
    expect(parseMetricsDimension(writeMetricsDimension(new URLSearchParams(), 'handler'))).toBe('handler');
    expect(writeMetricsDimension(new URLSearchParams('metrics=handler'), 'type').toString()).toBe('');
    expect(parseMetricsDimension(new URLSearchParams())).toBe('type');
  });

  it('reads an unknown dimension as the default', () => {
    expect(parseMetricsDimension(new URLSearchParams('metrics=queue'))).toBe('type');
  });

  it('lists its keys', () => {
    expect(new Set([...writeMetricsDimension(new URLSearchParams('page=1'), 'handler').keys()])).toEqual(new Set(['page', 'metrics']));
  });
});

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

  it('adds up the assembly versions of a type given without its assembly', () => {
    expect(jobTypeStat([v1, v2, other], 'Shop.Send')).toEqual({
      stat: { identifier: 'Shop.Send', executedCount: 400, errorCount: 10, errorRate: 0.025, avgDurationMs: 125, p95DurationMs: 1000, p99DurationMs: 2500 },
      rows: 2,
    });
  });

  it('is null when no row is of that type, or the metrics have not loaded', () => {
    expect(jobTypeStat([other], 'Shop.Send')).toBeNull();
    expect(jobTypeStat(undefined, 'Shop.Send')).toBeNull();
  });
});
