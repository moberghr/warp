// "Open issues" as the nav badge and the dashboard card mean it: one definition and one request shape,
// so the number on the bar and the rows on the dashboard can never disagree. Pure.

import { ErrorGroupKind, ErrorGroupStatus } from '@/types/issues';
import type { ErrorGroupSummary } from '@/types/issues';

/** How many open issues the dashboard card lists. */
export const OPEN_ISSUES_LIMIT = 5;

/**
 * What "open issues" asks the API for, everywhere it is asked: the Issues page's default view
 * (unresolved, 4xx status-code groups left out), newest activity first, a handful of rows. The
 * response's `total` is then the open-issue count, so the nav badge needs no request of its own.
 */
export const OPEN_ISSUES_QUERY = {
  status: ErrorGroupStatus.Unresolved,
  kind: ErrorGroupKind.Exception,
  pageSize: OPEN_ISSUES_LIMIT,
} as const;

/**
 * The open issues to list, most recent activity first. The API already filters and orders this way
 * (it sorts by last seen and nothing else); doing it again here keeps the card honest about what it
 * claims to show if a response ever carries more than was asked for.
 */
export function topOpenIssues(items: readonly ErrorGroupSummary[], limit = OPEN_ISSUES_LIMIT): ErrorGroupSummary[] {
  return items
    .filter((x) => x.status === ErrorGroupStatus.Unresolved)
    .filter((x) => x.kind !== ErrorGroupKind.StatusCode)
    .sort((a, b) => new Date(b.lastSeenAt).getTime() - new Date(a.lastSeenAt).getTime())
    .slice(0, limit);
}
