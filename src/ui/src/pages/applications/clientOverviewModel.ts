// Pure read-side model of a frontend's overview: the comparison with the period before, and the issue order.
import type { ClientIssue, ClientPeriod } from '@/types/client';

export type IssueSort = 'recent' | 'newest' | 'frequent';

/** Share of sessions without an error, or null when no session reported. */
export function errorFreeSessions(period: ClientPeriod): number | null {
  return period.sessionCount > 0 ? 1 - period.sessionsWithErrors / period.sessionCount : null;
}

/** One decimal, rounded down: 99.96% with errors must not read as 100.0%. */
export function floorPercent(value: number): string {
  return `${(Math.floor(value * 1000 + 1e-9) / 10).toFixed(1)}%`;
}

export interface Change {
  text: string;
  worse: boolean;
}

/** How a count moved against the 24 hours before. Null when there is nothing to compare with. */
export function countChange(current: number, previous: number | undefined): Change | null {
  if (previous === undefined) {
    return null;
  }

  if (current === previous) {
    return { text: 'same as the 24 h before', worse: false };
  }

  if (previous === 0) {
    return { text: 'none in the 24 h before', worse: true };
  }

  const percent = Math.round((Math.abs(current - previous) / previous) * 100);

  return { text: `${current > previous ? '+' : '−'}${percent}% vs the 24 h before`, worse: current > previous };
}

/** How a share moved, in percentage points. */
export function shareChange(current: number | null, previous: number | null | undefined, higherIsWorse: boolean): Change | null {
  if (current === null || previous === null || previous === undefined) {
    return null;
  }

  const points = Math.round((current - previous) * 1000) / 10;
  if (points === 0) {
    return { text: 'same as the 24 h before', worse: false };
  }

  return { text: `${points > 0 ? '+' : '−'}${Math.abs(points).toFixed(1)} points vs the 24 h before`, worse: points > 0 === higherIsWorse };
}

export function sortIssues(issues: ClientIssue[], sort: IssueSort): ClientIssue[] {
  const time = (value: string) => new Date(value).getTime();
  const by: Record<IssueSort, (a: ClientIssue, b: ClientIssue) => number> = {
    recent: (a, b) => time(b.lastSeenAt) - time(a.lastSeenAt),
    newest: (a, b) => time(b.firstSeenAt) - time(a.firstSeenAt),
    frequent: (a, b) => b.recentCount - a.recentCount || b.count - a.count,
  };

  return [...issues].sort(by[sort]);
}
