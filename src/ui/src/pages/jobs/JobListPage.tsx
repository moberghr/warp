import { useEffect, useMemo, useRef, useState } from 'react';
import { useParams, Link } from 'react-router-dom';
import type { ColumnDef } from '@tanstack/react-table';
import { Button } from '@/components/ui/button';
import { StateBadge } from '@/components/StateBadge';
import { shortType, shortId } from '@/utils/format';
import { RelativeTime } from '@/components/RelativeTime';
import { ErrorState } from '@/components/PageState';
import { DataTable } from '@/components/DataTable';
import { Skeleton } from '@/components/ui/skeleton';
import { ConfirmDialog } from '@/components/ConfirmDialog';
import { usePersistedPageSize } from '@/hooks/usePersistedPageSize';
import { useListParams } from '@/hooks/useListParams';
import { isLiveCountState, useJobCountsStore, useLiveStatsWhile } from '@/stores/jobCounts';
import { useDashboardStore } from '@/stores/dashboard';
import { useRunningJobsRefresh } from './useRunningJobsRefresh';
import {
  DELETE_ONE_DESCRIPTION,
  DELETED_CAN_BE_REQUEUED_MANY,
  DELETED_CAN_BE_REQUEUED_ONE,
  PROCESSING_TOTAL_HINT,
  PROCESSING_TOTAL_HINT_LABEL,
  QUEUE_FILTER_STATES,
  expectedJobListTotal,
} from './jobsModel';
import {
  useJobList,
  useJobQueueCounts,
  useFailedJobTypes,
  useRequeueJob,
  useDeleteJob,
  useBulkRequeueJobs,
  useBulkDeleteJobs,
  useRequeueFailedJobsByType,
  useDeleteFailedJobsByType,
} from '@/api/hooks/useJobs';
import { State } from '@/types';
import type { JobModel, QueueCountModel } from '@/types';
import { ChevronDown, ChevronRight, Info } from 'lucide-react';
import { Hint } from '@/components/ui/tooltip';
import { isTabHidden, onTabVisible } from '@/lib/visibility';
import { retentionHint } from '@/lib/allTimeTotals';

type PendingAction =
  | { kind: 'requeue-one'; id: string }
  | { kind: 'delete-one'; id: string }
  | { kind: 'requeue-bulk'; ids: string[] }
  | { kind: 'delete-bulk'; ids: string[] }
  | { kind: 'requeue-by-type'; type: string }
  | { kind: 'delete-by-type'; type: string };

export default function JobListPage() {
  const { state } = useParams<{ state: string }>();
  const activeState = state ?? 'enqueued';
  const isFailed = activeState === 'failed';

  const { page, setPage, type: selectedType, setType: setSelectedType, queues, setQueues } = useListParams();
  const [pageSize, setPageSize] = usePersistedPageSize();
  const [selectedIds, setSelectedIds] = useState<Set<string>>(new Set());

  // The state whose queue filter is open. Held by state, so the counts are never asked for a list just switched to.
  const [queueFilterFor, setQueueFilterFor] = useState<string | null>(null);

  // Page and type ride the URL, so a state switch via the nav already lands on a clean query.
  useEffect(() => {
    setSelectedIds(new Set());
    setQueueFilterFor(null);
  }, [state]);

  const takesQueueFilter = QUEUE_FILTER_STATES.includes(activeState);
  const activeQueues = takesQueueFilter ? queues : [];
  const active = useJobList(activeState, selectedType, page, pageSize, activeQueues);
  const typeCounts = useFailedJobTypes(isFailed);
  const queueFilterOpen = takesQueueFilter && queueFilterFor === activeState;
  // Asked for only once the filter is opened: on most states the counts read every job in the state.
  const queueCounts = useJobQueueCounts(activeState, queueFilterOpen);
  // The column, only where it tells rows apart: the page's jobs are on several queues, or the list is filtered.
  const showsQueueColumn = takesQueueFilter && (activeQueues.length > 0 || new Set(active.data?.items.map((x) => x.queue)).size > 1);

  const requeue = useRequeueJob();
  const remove = useDeleteJob();
  const bulkRequeue = useBulkRequeueJobs();
  const bulkDelete = useBulkDeleteJobs();
  const requeueByType = useRequeueFailedJobsByType();
  const deleteByType = useDeleteFailedJobsByType();

  const [pending, setPending] = useState<PendingAction | null>(null);

  const runPending = () => {
    if (!pending) return;
    switch (pending.kind) {
      case 'requeue-one':
        requeue.mutate(pending.id);
        break;
      case 'delete-one':
        remove.mutate(pending.id);
        break;
      case 'requeue-bulk':
        bulkRequeue.mutate(pending.ids, { onSuccess: () => setSelectedIds(new Set()) });
        break;
      case 'delete-bulk':
        bulkDelete.mutate(pending.ids, { onSuccess: () => setSelectedIds(new Set()) });
        break;
      case 'requeue-by-type':
        requeueByType.mutate(pending.type);
        break;
      case 'delete-by-type':
        deleteByType.mutate(pending.type);
        break;
    }
    setPending(null);
  };

  const data = active.data;
  // No rows yet and an answer on its way: the table shows skeleton rows. A state this page has no list for never
  // asks (the query is off), and shows an empty table, not a skeleton that would pulse for ever.
  const isLoadingList = !data && active.fetchStatus !== 'idle';
  // Sizes the skeleton of a list that has not answered yet (expectedJobListTotal), so it is read only then: the
  // statistics change with every finished job, and a list that is on screen has no use for a re-render each time.
  const stateCounts = useLiveStatsWhile(!data);
  // While another page of this list loads, `data` is still the previous page (placeholder data): the table shows it
  // dimmed and inert. Nothing may be selected from it, so "select all" waits for the page it will apply to. A
  // selection made earlier stays, as it always has across a page change; it is a set of job ids, not of rows.
  const isReplacingPage = active.isPlaceholderData;
  // The shared live count of this state (stores/jobCounts), which this list's own answers write too. A list filtered
  // by type or queue has a total of its own and neither writes nor reads it. Only this state's NUMBER is subscribed to, so a
  // status update that moves another state's count, or restamps this one unchanged, does not re-render the page.
  const countState = (selectedType === null || !isFailed) && activeQueues.length === 0 ? activeState : null;
  const sharedCount = useJobCountsStore((x) => (countState && isLiveCountState(countState) ? x.counts[countState]?.count : undefined));
  const totalCount = data && sharedCount !== undefined ? sharedCount : data?.totalCount;
  const pageCount = data && sharedCount !== undefined ? Math.ceil(sharedCount / pageSize) : (data?.pageCount ?? 0);
  // A newer answer moved the count away from the one the rows on screen came with: fetch this page again so the rows
  // do not lag the total. The page subscribes to the version of that newer count, or null while the rows are up to
  // date (so a status update that leaves this count alone re-renders nothing): every newer differing count changes it,
  // so a refetch that failed is tried again at the next one. Once per list and version (the refetch writes the count
  // itself, versioned newer than what it replaces, so it does not set this off again; one status answer versions every
  // state alike, so the key names the list), not while a fetch is on its way, and not from a hidden tab, which catches
  // up once when it is shown again, as useRealtimeInvalidation does.
  const rowsVersion = data?.version;
  const rowsCount = data?.totalCount;
  const behindVersion = useJobCountsStore((x) => {
    const entry = countState && isLiveCountState(countState) ? x.counts[countState] : undefined;

    return entry && rowsVersion !== undefined && entry.version > rowsVersion && entry.count !== rowsCount ? entry.version : null;
  });
  // Processing only: the jobs a worker is executing now (pipeline included), from the servers' heartbeats (#560). Only the number is
  // subscribed to, so a status update that leaves it alone does not re-render the page. Null while no server reports it.
  const runningJobs = useDashboardStore((x) => (activeState === 'processing' ? (x.stats?.runningJobs ?? null) : null));
  useRunningJobsRefresh(activeState === 'processing');
  const refetchedFor = useRef<string | null>(null);
  const missedWhileHidden = useRef(false);
  const [shownAgain, setShownAgain] = useState(0);
  useEffect(() => onTabVisible(() => {
    if (missedWhileHidden.current) {
      missedWhileHidden.current = false;
      setShownAgain((x) => x + 1);
    }
  }), []);
  const refetchList = active.refetch;
  const isFetchingList = active.isFetching;
  useEffect(() => {
    if (behindVersion === null || isReplacingPage || isFetchingList) {
      return;
    }

    if (isTabHidden()) {
      missedWhileHidden.current = true;

      return;
    }

    const key = `${countState}|${page}|${pageSize}|${behindVersion}`;
    if (refetchedFor.current === key) {
      return;
    }

    refetchedFor.current = key;
    void refetchList();
  }, [behindVersion, countState, page, pageSize, isReplacingPage, isFetchingList, refetchList, shownAgain]);
  // A row is two lines tall once its job has a handler type, which a plain job gets when a run ends. An estimate
  // for the skeleton: a routed message's job has one from the start, and a job deleted before it ran has none.
  const showsHandler = ['completed', 'failed', 'deleted'].includes(activeState);

  const columns = useMemo<ColumnDef<JobModel>[]>(
    () => [
      {
        id: 'select',
        header: () => {
          const allSelected =
            (data?.items.length ?? 0) > 0 && (data?.items.every((j) => selectedIds.has(j.id)) ?? false);

          return (
            <input
              type="checkbox"
              aria-label="Select all jobs on this page"
              disabled={!data || isReplacingPage}
              checked={allSelected}
              onChange={(e) => {
                if (e.target.checked) {
                  setSelectedIds(new Set(data?.items.map((j) => j.id) ?? []));
                } else {
                  setSelectedIds(new Set());
                }
              }}
              className="rounded"
            />
          );
        },
        cell: ({ row }) => (
          <input
            type="checkbox"
            checked={selectedIds.has(row.original.id)}
            onChange={(e) => {
              const next = new Set(selectedIds);
              if (e.target.checked) {
                next.add(row.original.id);
              } else {
                next.delete(row.original.id);
              }
              setSelectedIds(next);
            }}
            className="rounded"
            onClick={(e) => e.stopPropagation()}
          />
        ),
        // The skeletons below are about as wide as what they stand for, so the columns stay put when the rows arrive.
        meta: { headerClassName: 'w-[40px]', skeleton: <Skeleton className="inline-block size-4 rounded-sm align-middle" /> },
      },
      {
        accessorKey: 'id',
        header: 'ID',
        cell: ({ row }) => (
          <Link to={`/detail/${row.original.id}`} className="font-mono text-xs text-primary hover:underline">
            {shortId(row.original.id)}
          </Link>
        ),
        meta: { headerClassName: 'w-[100px]', skeleton: <Skeleton className="inline-block h-4 w-14 align-middle" /> },
      },
      {
        accessorKey: 'type',
        header: 'Type',
        cell: ({ row }) => (
          <div>
            <div>{shortType(row.original.type)}</div>
            {row.original.handlerType && (
              <div className="text-xs text-muted-foreground">{shortType(row.original.handlerType)}</div>
            )}
          </div>
        ),
        // Sets the skeleton row's height: at least the action buttons' (h-7), and both text lines where rows have two.
        meta: {
          skeleton: (
            <div className="flex min-h-7 flex-col justify-center">
              <div className="flex h-5 items-center">
                <Skeleton className="h-4 w-40" />
              </div>
              {showsHandler && (
                <div className="flex h-4 items-center">
                  <Skeleton className="h-3 w-28" />
                </div>
              )}
            </div>
          ),
        },
      },
      ...(showsQueueColumn
        ? [
            {
              accessorKey: 'queue',
              header: 'Queue',
              cell: ({ row }) => <span className="font-mono text-xs">{row.original.queue}</span>,
            } as ColumnDef<JobModel>,
          ]
        : []),
      {
        accessorKey: 'currentState',
        header: 'State',
        cell: ({ row }) => (
          <StateBadge state={row.original.currentState} cancellationMode={row.original.cancellationMode} />
        ),
      },
      {
        accessorKey: 'createTime',
        header: 'Created',
        cell: ({ row }) => (
          <span className="text-sm text-muted-foreground">
            <RelativeTime date={row.original.createTime} />
          </span>
        ),
        meta: { skeleton: <Skeleton className="inline-block h-4 w-64 align-middle" /> },
      },
      // Only the retrying listing computes retryCount — everywhere else it is null, which means
      // "not computed", not "never retried", so the column is not offered there.
      ...(activeState === 'retrying'
        ? [
            {
              id: 'attempt',
              header: 'Attempt',
              cell: ({ row }) =>
                row.original.retryCount == null ? (
                  <span className="text-sm text-muted-foreground">—</span>
                ) : (
                  <span className="text-sm">
                    #{row.original.retryCount + 1}
                    <span className="text-muted-foreground"> ({row.original.retryCount} failed)</span>
                  </span>
                ),
            } as ColumnDef<JobModel>,
          ]
        : []),
      ...(activeState === 'scheduled' || activeState === 'retrying'
        ? [
            {
              id: 'scheduled',
              header: activeState === 'retrying' ? 'Next attempt' : 'Scheduled',
              // Countdown only for a row still waiting on its instant. The Retrying listing spans
              // Scheduled AND Enqueued (an empty retry schedule requeues straight to Enqueued), and
              // an Enqueued row is already released — its ScheduleTime is in the past by definition,
              // so a countdown would read "overdue by 5 minutes" over an ordinary queue backlog and
              // accuse a healthy system. Same gate as the job detail page.
              cell: ({ row }) => (
                <span className="text-sm text-muted-foreground">
                  <RelativeTime
                    date={row.original.scheduleTime ?? row.original.createTime}
                    tense={row.original.currentState === State.Scheduled ? 'countdown' : 'past'}
                  />
                </span>
              ),
            } as ColumnDef<JobModel>,
          ]
        : []),
      {
        id: 'actions',
        header: 'Actions',
        cell: ({ row }) => (
          <>
            <Button
              variant="ghost"
              size="sm"
              onClick={() => setPending({ kind: 'requeue-one', id: row.original.id })}
            >
              Requeue
            </Button>
            {offersDelete(activeState) && (
              <Button
                variant="ghost"
                size="sm"
                className="text-destructive"
                onClick={() => setPending({ kind: 'delete-one', id: row.original.id })}
              >
                Delete
              </Button>
            )}
          </>
        ),
        meta: { headerClassName: 'text-right', cellClassName: 'text-right' },
      },
    ],
    [data, selectedIds, activeState, isReplacingPage, showsHandler, showsQueueColumn],
  );

  if (active.isError) return <ErrorState message="Unable to load jobs" />;

  const title = activeState.charAt(0).toUpperCase() + activeState.slice(1);
  // Completed and Deleted rows expire, so this total runs below the sidebar's all-time badge; the hint says why.
  // Processing can run briefly above the worker count while finished jobs wait for their completion batch.
  const retention = retentionHint(activeState);
  const hint = retention ?? (activeState === 'processing' ? PROCESSING_TOTAL_HINT : null);
  const hintLabel = retention ? 'Why this total is smaller than the sidebar count' : PROCESSING_TOTAL_HINT_LABEL;
  const handlePageSizeChange = (size: number) => {
    setPageSize(size);
    setPage(0);
    setSelectedIds(new Set());
  };

  return (
    <div>
      <div className="flex items-center justify-between mb-4">
        <h1 className="text-2xl font-bold">{title} Jobs</h1>
        <span className="flex items-center gap-1 text-sm text-muted-foreground">
          {data && <>{totalCount} total</>}
          {data && runningJobs !== null && <span>· {runningJobs} running</span>}
          {isLoadingList && <Skeleton aria-hidden="true" className="h-4 w-16" />}
          {hint && (
            <Hint text={hint}>
              {/* Icon-only trigger: the tooltip sets aria-describedby only, so the button names itself. */}
              <button type="button" aria-label={hintLabel} className="inline-flex hover:text-foreground">
                <Info className="h-3.5 w-3.5" />
              </button>
            </Hint>
          )}
        </span>
      </div>

      {/* Queue filter: several queues can be picked; jobs belong to a queue whichever worker group drains it. Closed, it
          offers only the queues already picked (from the URL), without counts. */}
      {takesQueueFilter && (
        <div className="flex flex-wrap items-center gap-2 mb-3">
          <Button
            variant="ghost"
            size="sm"
            aria-expanded={queueFilterOpen}
            onClick={() => setQueueFilterFor(queueFilterOpen ? null : activeState)}
          >
            Filter by queue
            {queueFilterOpen ? <ChevronDown className="h-3.5 w-3.5" /> : <ChevronRight className="h-3.5 w-3.5" />}
          </Button>
          {(queueFilterOpen || activeQueues.length > 0) && (
            <Button
              variant={activeQueues.length === 0 ? 'default' : 'outline'}
              size="sm"
              onClick={() => {
                setQueues([]);
                setSelectedIds(new Set());
              }}
            >
              All queues
            </Button>
          )}
          {queueOptions(queueFilterOpen ? queueCounts.data : undefined, activeQueues).map((qc) => {
            const selected = activeQueues.includes(qc.queue);

            return (
              <Button
                key={qc.queue}
                variant={selected ? 'default' : 'outline'}
                size="sm"
                aria-pressed={selected}
                className="font-mono"
                onClick={() => {
                  setQueues(selected ? activeQueues.filter((x) => x !== qc.queue) : [...activeQueues, qc.queue]);
                  setSelectedIds(new Set());
                }}
              >
                {qc.count === undefined ? qc.queue : `${qc.queue} (${qc.count})`}
              </Button>
            );
          })}
          {queueFilterOpen && queueCounts.isPending && <span className="text-sm text-muted-foreground">Loading queues…</span>}
          {queueFilterOpen && queueCounts.isError && <span className="text-sm text-destructive">Unable to load queues</span>}
        </div>
      )}

      {/* Failed type filter bar */}
      {isFailed && (typeCounts.data?.length ?? 0) > 0 && (
        <div className="flex flex-wrap items-center gap-2 mb-3">
          <Button
            variant={selectedType === null ? 'default' : 'outline'}
            size="sm"
            onClick={() => {
              setSelectedType(null);
              setSelectedIds(new Set());
            }}
          >
            All
          </Button>
          {typeCounts.data?.map((tc) => (
            <Button
              key={tc.type}
              variant={selectedType === tc.type ? 'default' : 'outline'}
              size="sm"
              onClick={() => {
                setSelectedType(tc.type);
                setSelectedIds(new Set());
              }}
            >
              {shortType(tc.type)} ({tc.count})
            </Button>
          ))}
        </div>
      )}

      {/* Bulk actions for type filter */}
      {isFailed && selectedType && (
        <div className="flex items-center gap-3 mb-3 p-3 bg-muted rounded-md">
          <span className="text-sm font-medium">Filtered: {shortType(selectedType)}</span>
          <Button
            variant="outline"
            size="sm"
            onClick={() => setPending({ kind: 'requeue-by-type', type: selectedType })}
          >
            {/* By type acts on every queue, whatever the queue filter shows. */}
            {activeQueues.length > 0 ? 'Requeue All (every queue)' : 'Requeue All'}
          </Button>
          <Button
            variant="outline"
            size="sm"
            className="text-destructive"
            onClick={() => setPending({ kind: 'delete-by-type', type: selectedType })}
          >
            {activeQueues.length > 0 ? 'Delete All (every queue)' : 'Delete All'}
          </Button>
        </div>
      )}

      {selectedIds.size > 0 && (
        <div className="flex items-center gap-3 mb-3 p-3 bg-muted rounded-md">
          <span className="text-sm font-medium">{selectedIds.size} selected</span>
          <Button
            variant="outline"
            size="sm"
            onClick={() => setPending({ kind: 'requeue-bulk', ids: Array.from(selectedIds) })}
          >
            Requeue
          </Button>
          {offersDelete(activeState) && (
            <Button
              variant="outline"
              size="sm"
              className="text-destructive"
              onClick={() => setPending({ kind: 'delete-bulk', ids: Array.from(selectedIds) })}
            >
              Delete
            </Button>
          )}
          <Button variant="ghost" size="sm" onClick={() => setSelectedIds(new Set())}>
            Clear
          </Button>
        </div>
      )}

      <DataTable
        columns={columns}
        data={data?.items}
        isLoading={isLoadingList}
        isStale={isReplacingPage}
        emptyMessage="No jobs found"
        getRowId={(row) => row.id}
        pagination={{
          page,
          pageSize,
          pageCount,
          totalCount: totalCount ?? expectedJobListTotal(activeState, selectedType, stateCounts, typeCounts.data),
          onPageChange: setPage,
          onPageSizeChange: handlePageSizeChange,
        }}
      />

      <ConfirmDialog
        open={pending !== null}
        onOpenChange={(open) => !open && setPending(null)}
        title={pending ? pendingTitle(pending) : ''}
        description={pending ? pendingDescription(pending) : null}
        confirmLabel={pending ? pendingConfirmLabel(pending) : 'Confirm'}
        variant={pending && pending.kind.startsWith('delete') ? 'destructive' : 'default'}
        onConfirm={runPending}
      />
    </div>
  );
}

function pendingTitle(p: PendingAction): string {
  switch (p.kind) {
    case 'requeue-one':
      return 'Requeue job?';
    case 'delete-one':
      return 'Delete job?';
    case 'requeue-bulk':
      return `Requeue ${p.ids.length} job${p.ids.length === 1 ? '' : 's'}?`;
    case 'delete-bulk':
      return `Delete ${p.ids.length} job${p.ids.length === 1 ? '' : 's'}?`;
    case 'requeue-by-type':
      return `Requeue all failed ${shortType(p.type)} jobs?`;
    case 'delete-by-type':
      return `Delete all failed ${shortType(p.type)} jobs?`;
  }
}

function pendingDescription(p: PendingAction): string {
  switch (p.kind) {
    case 'requeue-one':
      return 'The job will be re-enqueued and picked up by a worker on the next poll.';
    case 'delete-one':
      return DELETE_ONE_DESCRIPTION;
    case 'requeue-bulk':
      return `All ${p.ids.length} selected job${p.ids.length === 1 ? '' : 's'} will be re-enqueued.`;
    case 'delete-bulk':
      return p.ids.length === 1
        ? `The selected job will move to Deleted. ${DELETED_CAN_BE_REQUEUED_ONE}`
        : `${p.ids.length} selected jobs will move to Deleted. ${DELETED_CAN_BE_REQUEUED_MANY}`;
    case 'requeue-by-type':
      return 'All failed jobs of this type will be re-enqueued. Depending on the type, this may be a large number of jobs.';
    case 'delete-by-type':
      return `All failed jobs of this type will move to Deleted. ${DELETED_CAN_BE_REQUEUED_MANY}`;
  }
}

function pendingConfirmLabel(p: PendingAction): string {
  return p.kind.startsWith('delete') ? 'Delete' : 'Requeue';
}

// Deleting a job moves it to Deleted, so on the Deleted list it would change nothing (#474).
function offersDelete(listState: string): boolean {
  return listState !== 'deleted';
}

// The queues to offer: the state's counts, plus a selected queue that holds no job now (it stays visible, at 0, so the
// filter can be taken off). Without counts (undefined: not asked for, or not answered), the selected queues alone.
function queueOptions(counts: QueueCountModel[] | undefined, selected: readonly string[]): { queue: string; count?: number }[] {
  if (!counts) {
    return selected.map((queue) => ({ queue }));
  }

  const missing = selected.filter((x) => !counts.some((y) => y.queue === x)).map((queue) => ({ queue, count: 0 }));

  return [...counts, ...missing];
}
