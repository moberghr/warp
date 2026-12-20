import { useMemo, useState, type ReactNode } from 'react';
import { Link } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { ErrorState, LoadingState } from '@/components/PageState';
import { HourlyBars } from '@/components/HourlyBars';
import { RelativeTime } from '@/components/RelativeTime';
import * as api from '@/api';
import type { ClientApplicationOverview, ClientIssue } from '@/types/client';
import { ErrorSource } from '@/types/issues';
import { DASHBOARD_LOCALE } from '@/utils/format';
import { VitalTile } from '@/pages/client/VitalTile';
import { IssueFlags, SourceBadge } from '@/pages/issues/shared';
import { DEFAULT_ISSUES_FILTERS, writeIssuesParams } from '@/pages/issues/issuesModel';
import { countChange, errorFreeSessions, floorPercent, shareChange, sortIssues, type Change, type IssueSort } from './clientOverviewModel';
import { queryKeys } from '@/lib/queryClient';

const number = (value: number) => value.toLocaleString(DASHBOARD_LOCALE);

/**
 * A frontend's problems, in the order they are asked about: is it healthy now, what is broken, did a release break it,
 * how slow is it, and what happened in the sessions that hit it.
 */
export function ClientOverviewSection({ application }: { application: string }) {
  const { data, isError } = useQuery({
    queryKey: queryKeys.clientOverview(application),
    queryFn: () => api.getClientOverview(application),
    refetchInterval: 60_000,
  });

  if (isError && !data) return <ErrorState message="Unable to load the client overview" />;
  if (!data) return <LoadingState />;

  return (
    <div className="space-y-4 mt-4">
      {/* React Query keeps the last data on a failed refetch: say it is no longer current. */}
      {isError && <p role="alert" className="text-sm text-destructive">Unable to refresh: showing the last read</p>}
      <Health data={data} />
      <Issues data={data} />
      <Releases data={data} />
      {(data.vitals.length > 0 || data.latestEventsAreCapped) && (
        <section>
          <h2 className="text-sm font-semibold text-muted-foreground uppercase mb-2">Core Web Vitals (p75), last 24 h</h2>
          <div className="grid grid-cols-2 md:grid-cols-5 gap-3">
            {data.vitals.map((x) => <VitalTile key={x.name} vital={x} />)}
          </div>
          {data.vitals.length === 0 && <Empty>None among the latest events.</Empty>}
          {data.latestEventsAreCapped && <p className="mt-2 text-xs text-muted-foreground">From the latest stored events only.</p>}
        </section>
      )}
      <Requests data={data} />
      <ServerFailures data={data} />
      <ErrorSessions data={data} />
    </div>
  );
}

function Health({ data }: { data: ClientApplicationOverview }) {
  const { current } = data;
  const previous = data.previous ?? undefined;
  const errorFree = errorFreeSessions(current);
  // A capped read counted the newest errors only: there are at least this many. Sessions are counted in full.
  const plus = data.errorCountsAreCapped ? '+' : '';

  return (
    <section>
      <h2 className="text-sm font-semibold text-muted-foreground uppercase mb-2">Last 24 hours</h2>
      <div className="grid grid-cols-2 md:grid-cols-4 gap-3 mb-3">
        <HealthTile label="Errors" value={`${number(current.errorCount)}${plus}`} change={countChange(current.errorCount, previous?.errorCount)} />
        <HealthTile
          label="Error rate"
          value={plus ? `${floorPercent(current.errorRate)}+` : `${(current.errorRate * 100).toFixed(1)}%`}
          change={shareChange(current.errorRate, previous?.errorRate, true)}
        />
        <HealthTile
          label="Error-free sessions"
          value={errorFree === null ? '—' : floorPercent(errorFree)}
          change={shareChange(errorFree, previous && errorFreeSessions(previous), false)}
        />
        <HealthTile label="Sessions with errors" value={`${number(current.sessionsWithErrors)} of ${number(current.sessionCount)}`} change={null} />
      </div>
      {!data.previous && (
        <p className="text-xs text-muted-foreground mb-3">
          {data.errorCountsAreCapped
            ? 'Errors are counted from the latest ones only, so there is no comparison with the 24 hours before.'
            : 'No comparison: the stored events do not reach back to the 24 hours before.'}
        </p>
      )}
      <Card>
        <CardContent className="p-3 grid gap-4 md:grid-cols-2">
          <Volume title="Errors per hour" slots={data.hours.map((x) => ({ hour: new Date(x.hour), count: x.errors }))} className="text-destructive" />
          <Volume title="Events per hour" slots={data.hours.map((x) => ({ hour: new Date(x.hour), count: x.events }))} className="text-primary" />
        </CardContent>
      </Card>
    </section>
  );
}

function HealthTile({ label, value, change }: { label: string; value: string; change: Change | null }) {
  return (
    <Card>
      <CardContent className="p-3">
        <div className="text-xs text-muted-foreground">{label}</div>
        <div className="text-xl font-bold tabular-nums">{value}</div>
        {change && <div className={`text-xs ${change.worse ? 'text-destructive' : 'text-muted-foreground'}`}>{change.text}</div>}
      </CardContent>
    </Card>
  );
}

function Volume({ title, slots, className }: { title: string; slots: { hour: Date; count: number }[]; className: string }) {
  return (
    <div className="min-w-0">
      <div className="text-xs text-muted-foreground mb-1">{title}</div>
      <HourlyBars slots={slots} name={title} height={56} className={className} />
    </div>
  );
}

const SORTS: { key: IssueSort; label: string }[] = [
  { key: 'recent', label: 'Last seen' },
  { key: 'newest', label: 'Newest' },
  { key: 'frequent', label: 'Most frequent' },
];

function Issues({ data }: { data: ClientApplicationOverview }) {
  const [sort, setSort] = useState<IssueSort>('recent');
  const issues = useMemo(() => sortIssues(data.issues, sort), [data.issues, sort]);
  const all = writeIssuesParams(new URLSearchParams(), { ...DEFAULT_ISSUES_FILTERS, source: ErrorSource.Client, application: data.application });

  return (
    <Section
      title="Issues"
      note={data.issueCount > data.issues.length ? `The ${data.issues.length} last seen of ${number(data.issueCount)} unresolved.` : undefined}
      actions={
        <>
          <div className="inline-flex rounded-md border p-0.5 text-xs" role="group" aria-label="Sort issues">
            {SORTS.map((x) => (
              <button
                key={x.key}
                type="button"
                aria-pressed={sort === x.key}
                onClick={() => setSort(x.key)}
                className={`px-2.5 py-1 rounded font-medium transition-colors ${sort === x.key ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'}`}
              >
                {x.label}
              </button>
            ))}
          </div>
          <Link to={`/issues?${all}`} className="text-sm text-primary hover:underline">All issues →</Link>
        </>
      }
    >
      {issues.length === 0 ? (
        <Empty>
          {data.errorSessions.length > 0 || data.current.errorCount > 0
            ? 'No unresolved issues. New errors are grouped within about a minute, unless error grouping is turned off.'
            : 'No unresolved issues.'}
        </Empty>
      ) : (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Issue</TableHead>
              <TableHead className="hidden lg:table-cell w-40" title="Counted by whole hours: up to an hour more than the last 24">Last 24 h</TableHead>
              <TableHead className="w-20 text-right">Events</TableHead>
              <TableHead className="hidden sm:table-cell w-20 text-right" title="Among the latest stored errors">Sessions</TableHead>
              <TableHead className="hidden md:table-cell w-32">First seen</TableHead>
              <TableHead className="w-28">Last seen</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {issues.map((x) => <IssueRow key={x.fingerprint} issue={x} application={data.application} />)}
          </TableBody>
        </Table>
      )}
      {data.errorsAreCapped && <Note>Sessions cover the latest stored errors only.</Note>}
    </Section>
  );
}

function IssueRow({ issue, application }: { issue: ClientIssue; application: string }) {
  return (
    <TableRow>
      <TableCell className="max-w-0 w-full">
        <Link to={`/issues/${encodeURIComponent(issue.fingerprint)}?application=${encodeURIComponent(application)}`} className="block min-w-0 hover:underline">
          <span className="flex items-center gap-2">
            <span className="font-mono text-xs text-primary truncate">{issue.exceptionType}</span>
            <IssueFlags isNew={issue.isNew} isRegressed={issue.isRegressed} />
            {issue.isNewInCurrentRelease && (
              <span className="shrink-0 rounded-full bg-amber-100 text-amber-800 dark:bg-amber-900/40 dark:text-amber-300 px-1.5 py-0.5 text-[11px] font-medium">
                since {issue.firstRelease}
              </span>
            )}
          </span>
          <span className="block truncate text-sm">{issue.title}</span>
        </Link>
        <span className="flex gap-3 text-xs">
          {issue.culprit && <span className="truncate text-muted-foreground">{issue.culprit}</span>}
          {issue.lastEventId && <Link to={`/client/events/${issue.lastEventId}`} className="shrink-0 text-primary hover:underline">latest event</Link>}
          {issue.lastSessionId && (
            <Link to={`/client/sessions/${encodeURIComponent(issue.lastSessionId)}`} className="shrink-0 text-primary hover:underline">session</Link>
          )}
        </span>
      </TableCell>
      <TableCell className="hidden lg:table-cell"><Sparkline values={issue.trend} total={issue.recentCount} /></TableCell>
      <TableCell className="text-right tabular-nums">{number(issue.count)}</TableCell>
      <TableCell className="hidden sm:table-cell text-right tabular-nums">{number(issue.sessionsAffected)}</TableCell>
      <TableCell className="hidden md:table-cell text-sm text-muted-foreground">
        <RelativeTime date={issue.firstSeenAt} display="relative" />
        {issue.firstRelease && <span className="block truncate font-mono text-xs">{issue.firstRelease}</span>}
      </TableCell>
      <TableCell className="text-sm text-muted-foreground"><RelativeTime date={issue.lastSeenAt} display="relative" /></TableCell>
    </TableRow>
  );
}

function Sparkline({ values, total }: { values: number[]; total: number }) {
  const max = Math.max(1, ...values);
  const width = values.length * 5;

  return (
    <svg width={width} height="24" viewBox={`0 0 ${width} 24`} className="text-destructive" role="img" aria-label={`${number(total)} in the last 24 hours`}>
      {values.map((x, i) => {
        const h = x > 0 ? Math.max(2, (x / max) * 22) : 1;

        return <rect key={i} x={i * 5} y={24 - h} width={4} height={h} fill="currentColor" opacity={x > 0 ? 0.75 : 0.15} />;
      })}
    </svg>
  );
}

function Releases({ data }: { data: ClientApplicationOverview }) {
  if (data.releases.length === 0) return null;

  // New issues are counted among the issues listed above only; errors and sessions from a capped read of the newest
  // errors. Either way there are at least this many, so a zero gets the plus as well.
  const newPlus = data.issueCount > data.issues.length ? '+' : '';
  const plus = data.errorCountsAreCapped ? '+' : '';
  const newTitle = newPlus ? `Among the ${number(data.issues.length)} latest unresolved issues` : undefined;

  return (
    <Section title="Releases" note="Errors in the last 48 hours.">
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead>Release</TableHead>
            <TableHead className="w-24 text-right" title={newTitle}>New issues</TableHead>
            <TableHead className="w-20 text-right">Errors</TableHead>
            <TableHead className="hidden sm:table-cell w-44 text-right">Sessions with errors</TableHead>
            <TableHead className="hidden sm:table-cell w-28">Last event</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {data.releases.map((x) => (
            <TableRow key={x.release}>
              <TableCell className="font-mono text-sm break-all whitespace-normal">
                {x.release}
                {x.isCurrent && <span className="ml-2 font-sans text-xs text-muted-foreground">current</span>}
              </TableCell>
              <TableCell className={`text-right tabular-nums ${x.newIssueCount > 0 ? 'text-destructive font-medium' : ''}`}>{number(x.newIssueCount)}{newPlus}</TableCell>
              <TableCell className="text-right tabular-nums">{number(x.errorCount)}{plus}</TableCell>
              <TableCell className="hidden sm:table-cell text-right tabular-nums">{number(x.sessionsWithErrors)}{plus}</TableCell>
              <TableCell className="hidden sm:table-cell text-sm text-muted-foreground"><RelativeTime date={x.lastSeenAt} display="relative" /></TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
      {newPlus && <Note>New issues are counted among the {number(data.issues.length)} latest unresolved issues only.</Note>}
      {plus && <Note>Errors and sessions cover the latest stored errors only.</Note>}
    </Section>
  );
}

function Requests({ data }: { data: ClientApplicationOverview }) {
  if (data.requests.length === 0 && !data.latestEventsAreCapped) return null;

  return (
    <Section title="API requests, last 24 h" note="Most failures first, then slowest. Failed: no response, or a 5xx.">
      {data.requests.length === 0 && <Empty>None among the latest events.</Empty>}
      {data.requests.length > 0 && <Table>
        <TableHeader>
          <TableRow>
            <TableHead>Request</TableHead>
            <TableHead className="w-20 text-right">Failed</TableHead>
            <TableHead className="w-20 text-right">Total</TableHead>
            <TableHead className="w-24 text-right">p75</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {data.requests.map((x) => (
            <TableRow key={`${x.method} ${x.path}`}>
              <TableCell className="font-mono text-xs break-all whitespace-normal">
                {x.method} {x.path}
                {x.lastFailedTraceId && <Link to={`/trace/${x.lastFailedTraceId}`} className="ml-2 font-sans text-primary hover:underline">latest failure</Link>}
              </TableCell>
              <TableCell className={`text-right tabular-nums ${x.failedCount > 0 ? 'text-destructive font-medium' : ''}`}>{number(x.failedCount)}</TableCell>
              <TableCell className="text-right tabular-nums">{number(x.count)}</TableCell>
              <TableCell className="text-right tabular-nums">{number(Math.round(x.p75Ms))} ms</TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>}
      {data.latestEventsAreCapped && <Note>From the latest stored events only.</Note>}
    </Section>
  );
}

function ServerFailures({ data }: { data: ClientApplicationOverview }) {
  if (data.serverFailures.length === 0 && !data.latestEventsAreCapped) return null;

  return (
    <Section title="Server failures behind its requests" note="Endpoints and jobs that failed on a trace this frontend started. A job that succeeded on a retry is left out.">
      {data.serverFailures.length === 0 && <Empty>None behind the latest requests.</Empty>}
      <div className="divide-y">
        {data.serverFailures.map((x) => (
          <div key={`${x.source}-${x.jobId ?? `${x.traceId}-${x.timestamp}`}`} className="flex flex-wrap items-center gap-x-3 gap-y-1 px-4 py-2 text-sm">
            <SourceBadge source={x.source as ErrorSource} />
            <span className="font-mono text-xs break-all min-w-48 flex-1">{x.name}</span>
            {x.isRetrying && <span className="text-xs text-muted-foreground">retrying</span>}
            {x.application && <span className="text-xs text-muted-foreground">{x.application}</span>}
            <span className="text-xs text-muted-foreground"><RelativeTime date={x.timestamp} display="relative" /></span>
            {x.issueFingerprint && <Link to={`/issues/${encodeURIComponent(x.issueFingerprint)}`} className="text-xs text-primary hover:underline">issue</Link>}
            {x.jobId && <Link to={`/jobs/detail/${x.jobId}`} className="text-xs text-primary hover:underline">job</Link>}
            <Link to={`/trace/${x.traceId}`} className="text-xs text-primary hover:underline">trace</Link>
            {x.sessionId && <Link to={`/client/sessions/${encodeURIComponent(x.sessionId)}`} className="text-xs text-primary hover:underline">session</Link>}
          </div>
        ))}
      </div>
      {data.latestEventsAreCapped && <Note>From the latest stored events only.</Note>}
    </Section>
  );
}

function ErrorSessions({ data }: { data: ClientApplicationOverview }) {
  if (data.errorSessions.length === 0 && !data.errorsAreCapped) return null;

  return (
    <Section title="Recent sessions with errors">
      {data.errorSessions.length === 0 && <Empty>None among the latest errors.</Empty>}
      <div className="divide-y">
        {data.errorSessions.map((x) => (
          <Link
            key={x.sessionId}
            to={`/client/sessions/${encodeURIComponent(x.sessionId)}`}
            className="flex flex-wrap items-center gap-x-3 gap-y-1 px-4 py-2 text-sm hover:bg-accent/40"
          >
            <span className="font-mono text-xs text-primary w-20 truncate">{x.sessionId}</span>
            <span className="font-mono text-xs min-w-0 flex-1 truncate">{x.lastError}</span>
            {x.release && <span className="font-mono text-xs text-muted-foreground">{x.release}</span>}
            <span className="text-xs tabular-nums">{number(x.errorCount)} {x.errorCount === 1 ? 'error' : 'errors'}</span>
            <span className="text-xs text-muted-foreground"><RelativeTime date={x.lastErrorAt} display="relative" /></span>
          </Link>
        ))}
      </div>
      {data.errorsAreCapped && <Note>Sessions cover the latest stored errors only.</Note>}
    </Section>
  );
}

function Section({ title, note, actions, children }: { title: string; note?: string; actions?: ReactNode; children: ReactNode }) {
  return (
    <Card>
      <CardHeader>
        <div className="flex flex-wrap items-center justify-between gap-2">
          <CardTitle className="text-base">{title}</CardTitle>
          {actions && <div className="flex flex-wrap items-center gap-3">{actions}</div>}
        </div>
        {note && <p className="text-xs text-muted-foreground">{note}</p>}
      </CardHeader>
      <CardContent className="p-0">{children}</CardContent>
    </Card>
  );
}

function Empty({ children }: { children: ReactNode }) {
  return <p className="text-sm text-muted-foreground py-4 px-4 text-center">{children}</p>;
}

function Note({ children }: { children: ReactNode }) {
  return <p className="text-xs text-muted-foreground px-4 pt-2">{children}</p>;
}
