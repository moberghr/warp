import { describe, expect, it } from 'vitest';
import { ErrorGroupStatus, ErrorSource } from '@/types/issues';
import { DEFAULT_ISSUES_FILTERS, TREND_MAX_HOURS, TREND_MIN_HOURS, affectedJobsLink, parseIssuesParams, trendSlots, writeIssuesParams, type IssuesFilters } from './issuesModel';

const write = (filters: IssuesFilters) => writeIssuesParams(new URLSearchParams(), filters);

describe('issues URL parameters', () => {
  const cases: [keyof IssuesFilters, Partial<IssuesFilters>, string][] = [
    ['source', { source: ErrorSource.Job }, 'source=job'],
    ['source', { source: ErrorSource.Endpoint }, 'source=endpoint'],
    ['source', { source: ErrorSource.Adapter }, 'source=adapter'],
    ['source', { source: ErrorSource.Client }, 'source=client'],
    ['source', { source: ErrorSource.Bridge }, 'source=bridge'],
    ['status', { status: ErrorGroupStatus.Resolved }, 'status=resolved'],
    ['status', { status: ErrorGroupStatus.Ignored }, 'status=ignored'],
    ['application', { application: 'shop-api' }, 'application=shop-api'],
    ['show4xx', { show4xx: true }, 'show4xx=1'],
  ];

  it.each(cases)('round-trips %s (%j)', (_field, patch, query) => {
    const filters = { ...DEFAULT_ISSUES_FILTERS, ...patch };

    expect(write(filters).toString()).toBe(query);
    expect(parseIssuesParams(write(filters))).toEqual(filters);
  });

  it('covers every filter and lists every key it writes', () => {
    expect(new Set(cases.map(([field]) => field))).toEqual(new Set(Object.keys(DEFAULT_ISSUES_FILTERS)));

    const all = write({ source: ErrorSource.Client, status: ErrorGroupStatus.Ignored, application: 'a', show4xx: true });
    expect(new Set(all.keys())).toEqual(new Set(['source', 'status', 'application', 'show4xx']));
  });

  it('leaves the defaults out of the URL', () => {
    expect(write(DEFAULT_ISSUES_FILTERS).toString()).toBe('');
    expect(parseIssuesParams(new URLSearchParams())).toEqual(DEFAULT_ISSUES_FILTERS);
    expect(write({ ...DEFAULT_ISSUES_FILTERS, status: ErrorGroupStatus.Unresolved }).toString()).toBe('');
  });

  it('keeps other parameters and drops stale filters', () => {
    const params = writeIssuesParams(new URLSearchParams('x=1&source=job&show4xx=1'), { ...DEFAULT_ISSUES_FILTERS, application: 'b' });

    expect(params.toString()).toBe('x=1&application=b');
  });

  it.each(['source=database', 'source=1', 'status=open', 'status=2', 'application=', 'application=%20', 'show4xx=yes'])(
    'ignores the invalid %s and reads the default',
    (query) => {
      expect(parseIssuesParams(new URLSearchParams(query))).toEqual(DEFAULT_ISSUES_FILTERS);
    },
  );
});

describe('issue trend slots', () => {
  const now = new Date('2026-12-03T12:45:00Z');

  it('pads a single busy hour to a day of hourly slots ending at the current hour', () => {
    const slots = trendSlots([{ hour: '2026-12-03T12:00:00Z', count: 6 }], now);

    expect(slots).toHaveLength(TREND_MIN_HOURS);
    expect(slots.at(-1)).toEqual({ hour: new Date('2026-12-03T12:00:00Z'), count: 6 });
    expect(slots[0].hour).toEqual(new Date('2026-12-02T13:00:00Z'));
    expect(slots.slice(0, -1).every((x) => x.count === 0)).toBe(true);
  });

  it('reaches back to an older event, up to a week', () => {
    const slots = trendSlots([{ hour: '2026-11-30T09:00:00Z', count: 2 }, { hour: '2026-12-03T11:00:00Z', count: 1 }], now);

    expect(slots[0]).toEqual({ hour: new Date('2026-11-30T09:00:00Z'), count: 2 });
    expect(slots).toHaveLength(76);

    expect(trendSlots([{ hour: '2026-11-01T00:00:00Z', count: 1 }], now)).toHaveLength(TREND_MAX_HOURS);
  });

  it('sums points that fall in the same hour', () => {
    const slots = trendSlots([{ hour: '2026-12-03T12:00:00Z', count: 2 }, { hour: '2026-12-03T12:30:00Z', count: 3 }], now);

    expect(slots.at(-1)?.count).toBe(5);
  });
});

describe('"View jobs of this type" link', () => {
  it('opens the jobs-by-type list of a job-source issue with its culprit, the type without its assembly', () => {
    expect(affectedJobsLink({ source: ErrorSource.Job, culprit: 'Reports.Jobs.NightlySummaryJob' })).toBe('/jobs/by-type/Reports.Jobs.NightlySummaryJob');
  });

  // Only a job's culprit is a job type: a route, an operation, a script location or a queue would open an empty list.
  it.each([
    [ErrorSource.Endpoint, 'POST /orders'],
    [ErrorSource.Adapter, 'payments.Charge'],
    [ErrorSource.Client, 'Checkout.tsx:42'],
    [ErrorSource.Bridge, 'orders-queue'],
  ])('is not offered for source %s (%s)', (source, culprit) => {
    expect(affectedJobsLink({ source, culprit })).toBeNull();
  });

  // The overflow bucket and a job stored without a type carry a placeholder, not a type.
  it.each(['{other}', 'job', '', '  ', null, undefined])('is not offered for the job culprit %j', (culprit) => {
    expect(affectedJobsLink({ source: ErrorSource.Job, culprit })).toBeNull();
  });

  // A nested type has a `+`, a generic one a backtick and brackets (its culprit is cut inside the first argument).
  it.each([
    ['Acme.Orders+Ship', '/jobs/by-type/Acme.Orders%2BShip'],
    ['Acme.Wrap`1[[Acme.Order', '/jobs/by-type/Acme.Wrap%601%5B%5BAcme.Order'],
    ['Acme.Jobs.Send Mail', '/jobs/by-type/Acme.Jobs.Send%20Mail'],
    ['Acme.Odd%2FName?x=1#y', '/jobs/by-type/Acme.Odd%252FName%3Fx%3D1%23y'],
  ])('encodes %s as one path segment', (culprit, link) => {
    expect(affectedJobsLink({ source: ErrorSource.Job, culprit })).toBe(link);
    expect(decodeURIComponent(link.slice('/jobs/by-type/'.length))).toBe(culprit);
  });
});
