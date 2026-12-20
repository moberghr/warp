import { useMemo } from 'react';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import { useQuery, useMutation, useQueryClient } from '@tanstack/react-query';
import { ClientAppName } from '@/components/ClientAppName';
import { Card, CardContent } from '@/components/ui/card';
import { LoadingState, ErrorState } from '@/components/PageState';
import { RelativeTime } from '@/components/RelativeTime';
import { HourlyBars } from '@/components/HourlyBars';
import * as api from '@/api';
import { ErrorGroupStatus, ErrorSource } from '@/types/issues';
import type { ErrorGroupTrendPoint, ErrorSample } from '@/types/issues';
import { SourceBadge, StatusChip, IssueFlags } from './shared';
import { affectedJobsLink, trendSlots } from './issuesModel';
import { HttpStatus } from '@/pages/adapters/shared';
import { DASHBOARD_LOCALE } from '@/utils/format';
import { queryKeys, queryScopes } from '@/lib/queryClient';

// Detail for one issue (error group, §8.29): the grouped identity, the most recent captured sample,
// an hourly volume trend, a jump to a representative trace, and the resolve/ignore workflow — the
// drill-down from the Issues list.
export default function IssueDetailPage() {
  const { fingerprint: rawFp } = useParams<{ fingerprint: string }>();
  const fingerprint = useMemo(() => {
    if (!rawFp) return '';
    try { return decodeURIComponent(rawFp); } catch { return rawFp; }
  }, [rawFp]);

  // ?application=: which frontend the reader came from. An issue shared by several names only the one that had it first.
  const [searchParams] = useSearchParams();
  const queryClient = useQueryClient();
  const { data, isLoading, isError } = useQuery({
    queryKey: queryKeys.issueDetail(fingerprint),
    queryFn: () => api.getIssue(fingerprint),
  });

  const mutation = useMutation({
    mutationFn: (status: ErrorGroupStatus) => api.setIssueStatus(fingerprint, status),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: queryScopes.issues });
    },
  });

  if (isError) return <ErrorState message="Issue not found or it has been cleaned up" />;
  if (isLoading || !data) return <LoadingState />;

  const clientApplication = searchParams.get('application') || data.application;
  const affectedJobs = affectedJobsLink(data);
  // An older API process in a rolling upgrade sends no releases.
  const releases = data.releases ?? [];

  return (
    <div>
      <div className="mb-4">
        <Link to="/issues" className="text-sm text-primary hover:underline">← Issues</Link>
        <div className="flex flex-wrap items-center gap-3 mt-1">
          <h1 className="text-2xl font-bold font-mono">{data.exceptionType}</h1>
          <SourceBadge source={data.source} />
          <StatusChip status={data.status} />
          <IssueFlags isNew={data.isNew} isRegressed={data.isRegressed} />
        </div>
        <p className="text-sm text-muted-foreground mt-1">{data.title}</p>
      </div>

      <div className="flex flex-wrap items-center gap-2 mb-4">
        <button
          type="button"
          disabled={mutation.isPending || data.status === ErrorGroupStatus.Resolved}
          onClick={() => mutation.mutate(ErrorGroupStatus.Resolved)}
          className="inline-flex items-center rounded-md bg-primary text-primary-foreground px-3 py-1.5 text-sm font-medium hover:opacity-90 disabled:opacity-40"
        >
          Resolve
        </button>
        <button
          type="button"
          disabled={mutation.isPending || data.status === ErrorGroupStatus.Ignored}
          onClick={() => mutation.mutate(ErrorGroupStatus.Ignored)}
          className="inline-flex items-center rounded-md border px-3 py-1.5 text-sm font-medium hover:bg-accent disabled:opacity-40"
        >
          Ignore
        </button>
        {data.status !== ErrorGroupStatus.Unresolved && (
          <button
            type="button"
            disabled={mutation.isPending}
            onClick={() => mutation.mutate(ErrorGroupStatus.Unresolved)}
            className="inline-flex items-center rounded-md border px-3 py-1.5 text-sm font-medium hover:bg-accent disabled:opacity-40"
          >
            Reopen
          </button>
        )}
        {affectedJobs && (
          <Link
            to={affectedJobs}
            className="inline-flex items-center rounded-md border px-3 py-1.5 text-sm font-medium text-primary hover:bg-accent"
          >
            View jobs of this type →
          </Link>
        )}
        {data.sampleTraceId && (
          <Link
            to={`/trace/${data.sampleTraceId}`}
            className="inline-flex items-center rounded-md border px-3 py-1.5 text-sm font-medium text-primary hover:bg-accent ml-auto"
          >
            {data.source === ErrorSource.Client ? 'Possibly related trace →' : 'Jump to trace →'}
          </Link>
        )}
      </div>

      <Card className="mb-4">
        <CardContent className="p-4 grid grid-cols-1 md:grid-cols-2 gap-x-8 gap-y-2 text-sm">
          <Field label="First seen" value={data.firstSeenAt} relative />
          <Field label="Last seen" value={data.lastSeenAt} relative />
          <Field label="Events" value={data.count.toLocaleString(DASHBOARD_LOCALE)} />
          <div className="flex gap-2">
            <span className="text-muted-foreground w-28 shrink-0">Status code</span>
            <HttpStatus code={data.statusCode} />
          </div>
          <Field label="Culprit" value={data.culprit} />
          <Field label="Application" value={data.application} />
          {data.environment && <Field label="Environment" value={data.environment} />}
          {data.firstSeenVersion && data.lastSeenVersion && data.firstSeenVersion === data.lastSeenVersion ? (
            <Field label="Version" value={data.firstSeenVersion} />
          ) : (
            <>
              {data.firstSeenVersion && <Field label="First seen version" value={data.firstSeenVersion} />}
              {data.lastSeenVersion && <Field label="Last seen version" value={data.lastSeenVersion} />}
            </>
          )}
          <div className="flex gap-2 md:col-span-2">
            <span className="text-muted-foreground w-28 shrink-0">Fingerprint</span>
            <span className="font-mono break-all">{data.fingerprint}</span>
          </div>
        </CardContent>
      </Card>

      {data.trend.length > 0 && (
        <div className="mb-4">
          <h2 className="text-sm font-semibold text-muted-foreground uppercase mb-2">Events over time</h2>
          <Card>
            <CardContent className="p-3">
              <TrendChart points={data.trend} />
            </CardContent>
          </Card>
        </div>
      )}

      {releases.length > 0 && (
        <div className="mb-4">
          <h2 className="text-sm font-semibold text-muted-foreground uppercase mb-2">First seen per release</h2>
          <Card>
            <CardContent className="p-0 divide-y">
              {releases.map((x) => (
                <div key={`${x.application}|${x.release}`} className="flex flex-wrap items-center gap-x-4 gap-y-1 px-4 py-2 text-sm">
                  <span className="font-mono break-all">{x.release}</span>
                  {x.application && <span className="text-muted-foreground"><ClientAppName application={x.application} /></span>}
                  <span className="ml-auto text-muted-foreground"><RelativeTime date={x.firstSeenAt} /></span>
                </div>
              ))}
            </CardContent>
          </Card>
        </div>
      )}

      {data.source === ErrorSource.Client && clientApplication && (
        <ClientIssueEvents application={clientApplication} fingerprint={data.fingerprint} />
      )}

      <div className="mb-4">
        <h2 className="text-sm font-semibold text-muted-foreground uppercase mb-2">Recent occurrences</h2>
        {data.recentSamples.length > 0 ? (
          <Card>
            <CardContent className="p-0 divide-y">
              {data.recentSamples.map((sample, i) => (
                <SampleRow key={`${sample.timestamp}-${i}`} sample={sample} traceLabel={data.source === ErrorSource.Client ? 'possibly related trace →' : 'trace →'} />
              ))}
            </CardContent>
          </Card>
        ) : (
          <p className="text-sm text-muted-foreground">No recent samples retained.</p>
        )}
      </div>

      {data.lastSample && (
        <div className="mb-4">
          <h2 className="text-sm font-semibold text-muted-foreground uppercase mb-2">Latest sample</h2>
          <Card>
            <CardContent className="p-3">
              <pre className="whitespace-pre-wrap break-all text-sm font-mono">{data.lastSample}</pre>
            </CardContent>
          </Card>
        </div>
      )}
    </div>
  );
}

// One concrete occurrence in the recent-occurrences timeline: when it fired, the raw message, the
// build it hit, and (when the row carries them) a jump to the job that hit it and to the full cross-source trace.
// A sample stored before 10.1, or by an older aggregator, has no job id and shows no job link.
function SampleRow({ sample, traceLabel }: { sample: ErrorSample; traceLabel: string }) {
  return (
    <div className="flex items-start gap-3 p-3 text-sm">
      <span className="text-xs text-muted-foreground shrink-0 w-28">
        <RelativeTime date={sample.timestamp} />
      </span>
      <span className="font-mono text-xs break-all min-w-0 flex-1">{sample.message ?? '—'}</span>
      {sample.version && (
        <span className="inline-flex items-center rounded bg-muted px-1.5 py-0.5 text-[11px] font-medium text-muted-foreground shrink-0">
          {sample.version}
        </span>
      )}
      {sample.jobId && (
        <Link to={`/jobs/detail/${encodeURIComponent(sample.jobId)}`} className="text-xs text-primary hover:underline shrink-0">
          job →
        </Link>
      )}
      {sample.traceId && (
        <Link to={`/trace/${sample.traceId}`} className="text-xs text-primary hover:underline shrink-0">
          {traceLabel}
        </Link>
      )}
    </div>
  );
}

function Field({ label, value, relative }: { label: string; value: string | null | undefined; relative?: boolean }) {
  return (
    <div className="flex gap-2">
      <span className="text-muted-foreground w-28 shrink-0">{label}</span>
      {value ? (relative ? <RelativeTime date={value} /> : <span className="break-all">{value}</span>) : <span>—</span>}
    </div>
  );
}

function TrendChart({ points }: { points: ErrorGroupTrendPoint[] }) {
  const slots = useMemo(() => trendSlots(points, new Date()), [points]);

  return <HourlyBars slots={slots} name="Events per hour" />;
}

// The stored browser errors of a client issue: each opens its event (stack, breadcrumbs) or the session it happened in.
function ClientIssueEvents({ application, fingerprint }: { application: string; fingerprint: string }) {
  const { data, isError } = useQuery({
    queryKey: queryKeys.clientIssueEvents(application, fingerprint),
    queryFn: () => api.getClientIssueEvents(application, fingerprint),
  });

  return (
    <div className="mb-4">
      <h2 className="text-sm font-semibold text-muted-foreground uppercase mb-2">Browser events in {application}</h2>
      {isError ? (
        <p role="alert" className="text-sm text-destructive">Unable to load the browser events</p>
      ) : !data ? (
        <p className="text-sm text-muted-foreground">Loading…</p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">None among the latest stored errors of this application.</p>
      ) : (
        <Card>
          <CardContent className="p-0 divide-y">
            {data.map((x) => (
              <div key={x.id} className="flex flex-wrap items-center gap-x-3 gap-y-1 p-3 text-sm">
                <span className="text-xs text-muted-foreground shrink-0 w-28"><RelativeTime date={x.timestamp} /></span>
                <Link to={`/client/events/${x.id}`} className="font-mono text-xs text-primary hover:underline break-all min-w-0 flex-1">
                  {x.message ?? '(event)'}
                </Link>
                {x.url && <span className="text-xs text-muted-foreground break-all">{x.url}</span>}
                {x.release && <span className="rounded bg-muted px-1.5 py-0.5 text-[11px] font-medium text-muted-foreground">{x.release}</span>}
                {x.relatedTraceId && (
                  <Link to={`/trace/${x.relatedTraceId}`} className="text-xs text-primary hover:underline shrink-0">possibly related trace →</Link>
                )}
                {x.sessionId && (
                  <Link to={`/client/sessions/${encodeURIComponent(x.sessionId)}`} className="text-xs text-primary hover:underline shrink-0">session →</Link>
                )}
              </div>
            ))}
          </CardContent>
        </Card>
      )}
    </div>
  );
}
