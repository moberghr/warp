import { useState, useEffect, useCallback } from 'react';
import { useParams, useNavigate, Link } from 'react-router-dom';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { Button } from '@/components/ui/button';
import { ConfirmDialog } from '@/components/ConfirmDialog';
import { StateBadge } from '@/components/StateBadge';
import { Pagination } from '@/components/Pagination';
import { RelativeTime } from '@/components/RelativeTime';
import { LoadingState, ErrorState } from '@/components/PageState';
import { usePersistedPageSize } from '@/hooks/usePersistedPageSize';
import { shortType, formatDateTimeMinute, shortId } from '@/utils/format';
import { describeCron, endedReason, endLabel, isUtcZone, lastRunTime, runsLabel } from './recurringModel';
import { Hint } from '@/components/ui/tooltip';
import { tryDecodeUrlSafeId } from '@/lib/urlSafeId';
import type { RecurringJobDetailModel, RecurringJobHistoryModel, PagedList } from '@/types';
import * as api from '@/api';
import {
  useDeleteRecurringJob,
  useDisableRecurringJob,
  useEnableRecurringJob,
  useTriggerRecurringJob,
} from '@/api/hooks/useRecurring';

export default function RecurringDetailPage() {
  // The route segment is the URL-safe base64 of the definition's NAME (the identity the API keys
  // on — see lib/urlSafeId). A hand-mangled segment either decodes to garbage, and the API answers 404, or is not
  // base64 at all (null here); both show the not-found state below.
  const { id } = useParams<{ id: string }>();
  const name = tryDecodeUrlSafeId(id);
  const navigate = useNavigate();
  const [detail, setDetail] = useState<RecurringJobDetailModel | null>(null);
  const [jobs, setJobs] = useState<PagedList<RecurringJobHistoryModel> | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [page, setPage] = useState(0);
  const [pageSize, setPageSize] = usePersistedPageSize();
  const [pending, setPending] = useState<'trigger' | 'delete' | 'disable' | null>(null);
  const enable = useEnableRecurringJob();
  const disable = useDisableRecurringJob();
  const trigger = useTriggerRecurringJob();
  const remove = useDeleteRecurringJob();
  // A mutation runs its per-call callbacks only for its latest call, so calls must not overlap: a second delete
  // refused after the first went through would keep this page open on a deleted definition.
  const busy = enable.isPending || disable.isPending || trigger.isPending || remove.isPending;

  useEffect(() => {
    if (name) {
      api.getRecurringJob(name).then(setDetail).catch(() => setError('Unable to load recurring job'));
    }
  }, [name]);

  const fetchJobs = useCallback(async () => {
    if (name) {
      try {
        const result = await api.getRecurringJobJobs(name, page, pageSize);
        setJobs(result);
      } catch {
        // Jobs loading failure is non-critical
      }
    }
  }, [name, page, pageSize]);

  useEffect(() => { fetchJobs(); }, [fetchJobs]);

  if (error || name === null) return <ErrorState message={error ?? 'Unable to load recurring job'} />;
  if (!detail) return <LoadingState />;

  const cronDescription = describeCron(detail.cron, detail.timeZone);
  const ended = endedReason(detail);
  const end = endLabel(detail);
  const lastRanAt = lastRunTime(detail);

  const refreshDetail = async () => {
    setDetail(await api.getRecurringJob(detail.name));
  };

  // Every action goes through the list's mutations: a refused call shows its error toast and the page stays as
  // it was; the page refreshes (or, after a delete, leaves) only after a call that went through.
  // Enable is reversible and harmless — apply immediately. Disable on a production
  // recurring job (billing sweep, reconciliation, etc.) is potentially an outage, so it
  // goes through the confirm dialog like the other destructive actions.
  const handleEnable = () => {
    enable.mutate(detail.name, { onSuccess: refreshDetail });
  };

  const handleDisable = () => {
    disable.mutate(detail.name, { onSuccess: refreshDetail });
  };

  // A refused trigger (409, a run still in progress) shows the server's reason as the error toast.
  const handleTrigger = () => {
    trigger.mutate(detail.name, {
      onSuccess: async () => {
        setDetail(await api.getRecurringJob(detail.name));
        fetchJobs();
      },
    });
  };

  const handleDelete = () => {
    remove.mutate(detail.name, { onSuccess: () => navigate('/recurring') });
  };

  return (
    <div>
      {/* Header */}
      <div className="flex items-center gap-4 mb-6">
        <h1 className="text-2xl font-bold">{detail.name}</h1>
        <Hint text={cronDescription}>
          <span className="font-mono text-sm bg-muted px-2 py-1 rounded">{detail.cron}</span>
        </Hint>
        {/* The detail page has the room, so the plain-English reading is shown outright here rather
            than hidden behind the tooltip the list has to rely on. */}
        {cronDescription && <span className="text-sm text-muted-foreground">{cronDescription}</span>}
        {ended ? (
          <span className="inline-flex items-center rounded-full bg-muted px-2.5 py-0.5 text-xs font-medium text-muted-foreground">Ended</span>
        ) : detail.disabledAt ? (
          <span className="inline-flex items-center gap-1 rounded-full bg-orange-100 px-2.5 py-0.5 text-xs font-medium text-orange-800 dark:bg-orange-900/30 dark:text-orange-400">
            Disabled <RelativeTime date={detail.disabledAt} precision="minute" />
          </span>
        ) : (
          <span className="inline-flex items-center rounded-full bg-green-100 px-2.5 py-0.5 text-xs font-medium text-green-800 dark:bg-green-900/30 dark:text-green-400">Enabled</span>
        )}
        <div className="flex-1" />
        <Button
          variant="outline"
          size="sm"
          onClick={detail.disabledAt ? handleEnable : () => setPending('disable')}
          disabled={busy}
        >
          {detail.disabledAt ? 'Enable' : 'Disable'}
        </Button>
        <Button variant="outline" size="sm" onClick={() => setPending('trigger')} disabled={busy}>Trigger</Button>
        <Button variant="destructive" size="sm" onClick={() => setPending('delete')} disabled={busy}>Delete</Button>
      </div>

      <ConfirmDialog
        open={pending !== null}
        onOpenChange={(open) => !open && setPending(null)}
        title={
          pending === 'delete' ? `Remove recurring job "${detail.name}"?`
            : pending === 'trigger' ? `Trigger "${detail.name}" now?`
              : pending === 'disable' ? `Disable recurring job "${detail.name}"?`
                : ''
        }
        description={
          pending === 'delete'
            ? 'The recurring job definition and its history will be removed permanently. Any future scheduled runs will not fire. This cannot be undone.'
            : pending === 'trigger'
              ? 'A job will be enqueued immediately, on top of the normal cron schedule.'
              : pending === 'disable'
                ? 'No new runs will fire until the job is re-enabled. In-flight jobs from earlier runs continue to completion. Disable a job that drives critical work (reconciliation, billing, etc.) only with the same care as deleting it.'
                : null
        }
        confirmLabel={pending === 'delete' ? 'Remove' : pending === 'disable' ? 'Disable' : 'Trigger'}
        variant={pending === 'delete' || pending === 'disable' ? 'destructive' : 'default'}
        onConfirm={() => {
          if (pending === 'trigger') handleTrigger();
          else if (pending === 'delete') handleDelete();
          else if (pending === 'disable') handleDisable();
          setPending(null);
        }}
      />

      <div className="grid grid-cols-1 lg:grid-cols-2 gap-6">
        {/* Left column */}
        <div className="space-y-4">
          {/* Details */}
          <Card>
            <CardHeader className="pb-2"><CardTitle className="text-sm">Details</CardTitle></CardHeader>
            <CardContent className="space-y-2 text-sm">
              <div><span className="text-muted-foreground">Type:</span> {shortType(detail.type)}</div>
              <div><span className="text-muted-foreground">Created:</span> {formatDateTimeMinute(detail.createdAt)}</div>
              {detail.updatedAt && <div><span className="text-muted-foreground">Updated:</span> {formatDateTimeMinute(detail.updatedAt)}</div>}
              <div>
                <span className="text-muted-foreground">Time zone:</span>{' '}
                {isUtcZone(detail.timeZone) ? 'UTC' : detail.timeZone}
              </div>
              {end && <div><span className="text-muted-foreground">Ends:</span> {end}</div>}
              <div><span className="text-muted-foreground">Scheduled runs:</span> {runsLabel(detail)}</div>
              <div>
                <span className="text-muted-foreground">Next Execution:</span>{' '}
                {ended ? (
                  ended
                ) : detail.disabledAt ? (
                  <Hint text="Disabled — this recurring job will not execute"><span>—</span></Hint>
                ) : detail.nextExecution ? (
                  <RelativeTime date={detail.nextExecution} precision="minute" display="relative" tense="countdown" />
                ) : (
                  'N/A'
                )}
              </div>
              {/* The newest real run, the same one the list reports — a manual Trigger counts,
                  where the scheduler's own lastExecution would still say Never. */}
              <div>
                <span className="text-muted-foreground">Last Execution:</span>{' '}
                {lastRanAt ? <RelativeTime date={lastRanAt} precision="minute" display="relative" /> : 'Never'}
              </div>
            </CardContent>
          </Card>

          {/* Payload */}
          {detail.message && (
            <Card>
              <CardHeader className="pb-2"><CardTitle className="text-sm">Payload</CardTitle></CardHeader>
              <CardContent>
                <pre className="text-xs bg-muted p-3 rounded-md overflow-auto max-h-40">{detail.message}</pre>
              </CardContent>
            </Card>
          )}
        </div>

        {/* Right column: Execution History */}
        <div className="space-y-4">
          <Card>
            <CardHeader className="pb-2">
              <CardTitle className="text-sm">Execution History</CardTitle>
            </CardHeader>
            <CardContent>
              {jobs && jobs.items.length > 0 ? (
                <>
                  <Table>
                    <TableHeader>
                      <TableRow>
                        <TableHead>Job</TableHead>
                        <TableHead>State</TableHead>
                        <TableHead>Executed</TableHead>
                      </TableRow>
                    </TableHeader>
                    <TableBody>
                      {jobs.items.map((entry, idx) => (
                        <TableRow key={entry.jobId ?? `log-${idx}`}>
                          <TableCell className="font-mono text-xs">
                            {entry.jobExists && entry.jobId ? (
                              <Link to={`/detail/${entry.jobId}`} className="text-primary hover:underline">{shortId(entry.jobId)}</Link>
                            ) : entry.jobId ? (
                              <span className="text-muted-foreground">{shortId(entry.jobId)}</span>
                            ) : (
                              <span className="text-muted-foreground">-</span>
                            )}
                          </TableCell>
                          <TableCell>
                            {entry.skipped ? (
                              <span className="inline-flex items-center rounded-full bg-orange-100 px-2 py-0.5 text-xs font-medium text-orange-800 dark:bg-orange-900/30 dark:text-orange-400">Skipped</span>
                            ) : entry.currentState != null ? (
                              // The outcome survives the job row (ExpirationCleanup stamps FinalState
                              // before deleting it), so an old firing still reports its result — with
                              // a "(cleaned up)" note, since there is no detail page left to open.
                              <span className="inline-flex items-center gap-1">
                                <StateBadge state={entry.currentState} />
                                {!entry.jobExists && (
                                  <Hint text="The job for this run has been cleaned up">
                                    <span className="text-xs text-muted-foreground">(cleaned up)</span>
                                  </Hint>
                                )}
                              </span>
                            ) : (
                              <span className="text-xs text-muted-foreground">Cleaned up</span>
                            )}
                          </TableCell>
                          <TableCell className="text-sm"><RelativeTime date={entry.createdAt} precision="minute" /></TableCell>
                        </TableRow>
                      ))}
                    </TableBody>
                  </Table>
                  <Pagination
                    page={page}
                    pageCount={jobs.pageCount}
                    onPageChange={setPage}
                    pageSize={pageSize}
                    onPageSizeChange={(size) => { setPageSize(size); setPage(0); }}
                  />
                </>
              ) : (
                <p className="text-muted-foreground text-sm py-4 text-center">No executions yet</p>
              )}
            </CardContent>
          </Card>
        </div>
      </div>
    </div>
  );
}
