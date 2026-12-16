import { describe, expect, it } from 'vitest';
import { ErrorGroupKind, ErrorGroupStatus, ErrorSource, type ErrorGroupSummary } from '@/types/issues';
import { OPEN_ISSUES_LIMIT, OPEN_ISSUES_QUERY, topOpenIssues } from './openIssues';

describe('open issues', () => {
  const issue = (fingerprint: string, lastSeenAt: string, patch: Partial<ErrorGroupSummary> = {}): ErrorGroupSummary => ({
    fingerprint,
    source: ErrorSource.Job,
    kind: ErrorGroupKind.Exception,
    exceptionType: 'System.InvalidOperationException',
    title: fingerprint,
    culprit: 'Handler.HandleAsync',
    statusCode: null,
    application: null,
    firstSeenAt: '2026-12-01T00:00:00Z',
    lastSeenAt,
    count: 1,
    status: ErrorGroupStatus.Unresolved,
    isNew: false,
    isRegressed: false,
    ...patch,
  });

  it('asks for what the Issues page lists by default: unresolved exception groups', () => {
    expect(OPEN_ISSUES_QUERY).toEqual({
      status: ErrorGroupStatus.Unresolved,
      kind: ErrorGroupKind.Exception,
      pageSize: OPEN_ISSUES_LIMIT,
    });
  });

  it('orders by most recent activity', () => {
    const top = topOpenIssues([
      issue('old', '2026-12-03T08:00:00Z'),
      issue('newest', '2026-12-03T12:00:00Z'),
      issue('middle', '2026-12-03T10:00:00Z'),
    ]);

    expect(top.map((x) => x.fingerprint)).toEqual(['newest', 'middle', 'old']);
  });

  it('does not rank a high count above a recent one: a loud old issue is not what is breaking now', () => {
    const top = topOpenIssues([
      issue('loud-yesterday', '2026-12-02T12:00:00Z', { count: 90_000 }),
      issue('quiet-now', '2026-12-03T12:00:00Z', { count: 2 }),
    ]);

    expect(top[0].fingerprint).toBe('quiet-now');
  });

  it('keeps only open exception groups, whatever the response carried', () => {
    const top = topOpenIssues([
      issue('open', '2026-12-03T09:00:00Z'),
      issue('resolved', '2026-12-03T12:00:00Z', { status: ErrorGroupStatus.Resolved }),
      issue('ignored', '2026-12-03T12:00:00Z', { status: ErrorGroupStatus.Ignored }),
      issue('http-404', '2026-12-03T12:00:00Z', { kind: ErrorGroupKind.StatusCode }),
    ]);

    expect(top.map((x) => x.fingerprint)).toEqual(['open']);
  });

  it('stops at the limit', () => {
    const many = Array.from({ length: 9 }, (_, i) => issue(`i${i}`, `2026-12-03T0${i}:00:00Z`));

    expect(topOpenIssues(many)).toHaveLength(OPEN_ISSUES_LIMIT);
    expect(topOpenIssues(many, 2).map((x) => x.fingerprint)).toEqual(['i8', 'i7']);
  });

  it('leaves the list it was given untouched', () => {
    const items = [issue('a', '2026-12-03T08:00:00Z'), issue('b', '2026-12-03T12:00:00Z')];

    topOpenIssues(items);

    expect(items.map((x) => x.fingerprint)).toEqual(['a', 'b']);
  });
});
