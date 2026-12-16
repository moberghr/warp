import { Link } from 'react-router-dom';
import { AlertTriangle, CircleCheck, Loader } from 'lucide-react';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { RelativeLabel } from '@/components/RelativeTime';
import { useOpenIssues } from '@/api/hooks/useOpenIssues';
import { IssueFlags, SourceBadge } from '@/pages/issues/shared';
import { topOpenIssues } from '@/pages/issues/openIssues';
import type { ErrorGroupSummary } from '@/types/issues';
import { DASHBOARD_LOCALE, formatDateTimeExact } from '@/utils/format';

// The open issues with the most recent activity (§8.29), so "is anything broken" is answered on the
// landing page instead of behind a menu. It shows identity only, the same fields the Issues list
// shows: a group's type, normalised title, source, application, count and last-seen time — never a
// sample, a stack or a payload.
//
// Every state fills the same box (five rows tall), so the charts below never move when the first read
// lands, when a poll changes the count, or when the read fails.
export function OpenIssuesCard({ className = '' }: { className?: string }) {
  const query = useOpenIssues();
  const issues = query.data ? topOpenIssues(query.data.items) : [];
  const total = query.data?.total ?? 0;

  return (
    <Card className={className}>
      <CardHeader className="pb-2">
        <div className="flex items-center justify-between gap-3">
          <CardTitle className="text-sm flex items-center gap-2">
            Open issues
            {total > 0 && <span className="tabular-nums text-muted-foreground font-normal">{total.toLocaleString(DASHBOARD_LOCALE)}</span>}
          </CardTitle>
          <Link to="/issues" className="text-xs text-muted-foreground hover:text-foreground hover:underline whitespace-nowrap">
            View all issues
          </Link>
        </div>
      </CardHeader>
      <CardContent className="px-0">
        <div className="min-h-60 flex flex-col">
          {/* A failed poll keeps the rows it already had, marked as the last read: stale rows beat a card that
              blanks every time one request drops. The all-clear does not survive it: it would be a guess. */}
          {query.data && issues.length > 0 ? (
            <>
              <ul className="divide-y">
                {issues.map((x) => <IssueRow key={x.fingerprint} issue={x} />)}
              </ul>
              {query.isError && <p className="px-4 pt-2 text-xs text-muted-foreground">Unable to refresh: showing the last read</p>}
            </>
          ) : query.data && !query.isError ? (
            <Filler>
              <CircleCheck className="h-5 w-5 text-green-600 dark:text-green-500" />
              <span>No open issues</span>
            </Filler>
          ) : query.isError ? (
            <Filler>
              <AlertTriangle className="h-5 w-5 text-destructive" />
              <span>Unable to load issues</span>
            </Filler>
          ) : (
            <Filler>
              <Loader className="h-4 w-4 animate-spin" />
              <span>Loading...</span>
            </Filler>
          )}
        </div>
      </CardContent>
    </Card>
  );
}

function Filler({ children }: { children: React.ReactNode }) {
  return (
    <div className="flex flex-1 items-center justify-center gap-2 px-4 text-sm text-muted-foreground">
      {children}
    </div>
  );
}

function IssueRow({ issue }: { issue: ErrorGroupSummary }) {
  return (
    <li>
      <Link
        to={`/issues/${encodeURIComponent(issue.fingerprint)}`}
        className="flex h-12 items-center gap-3 px-4 transition-colors hover:bg-accent/50"
      >
        <span className="min-w-0 flex-1">
          <span className="flex items-center gap-2 min-w-0">
            <span className="font-mono text-xs text-primary truncate">{issue.exceptionType}</span>
            <IssueFlags isNew={issue.isNew} isRegressed={issue.isRegressed} />
          </span>
          <span className="block truncate text-sm">{issue.title}</span>
        </span>
        {issue.application && (
          <span className="hidden xl:block max-w-40 shrink-0 truncate text-xs text-muted-foreground">{issue.application}</span>
        )}
        <span className="hidden sm:block w-16 shrink-0"><SourceBadge source={issue.source} /></span>
        <span className="w-24 shrink-0 text-right text-xs text-muted-foreground whitespace-nowrap">
          <span className="tabular-nums text-sm text-foreground">{issue.count.toLocaleString(DASHBOARD_LOCALE)}</span> {issue.count === 1 ? 'event' : 'events'}
        </span>
        {/* A native title, as RelativeTime uses in list rows: the exact instant is one hover away. */}
        <span
          className="hidden md:block w-32 shrink-0 text-right text-xs text-muted-foreground whitespace-nowrap"
          title={formatDateTimeExact(issue.lastSeenAt)}
        >
          <RelativeLabel date={issue.lastSeenAt} />
        </span>
      </Link>
    </li>
  );
}
