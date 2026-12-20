import { useMemo } from 'react';
import { Link, useParams, useSearchParams } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import type { ColumnDef } from '@tanstack/react-table';
import { StateBadge } from '@/components/StateBadge';
import { Card, CardContent } from '@/components/ui/card';
import { shortType, shortId, DASHBOARD_LOCALE } from '@/utils/format';
import { RelativeTime } from '@/components/RelativeTime';
import { ErrorState } from '@/components/PageState';
import { DataTable } from '@/components/DataTable';
import { Skeleton } from '@/components/ui/skeleton';
import { usePersistedPageSize } from '@/hooks/usePersistedPageSize';
import { useListParams } from '@/hooks/useListParams';
import { useJobsByType } from '@/api/hooks/useJobs';
import * as api from '@/api';
import type { JobModel } from '@/types';
import { parseJobListParams, parseMetricsDimension, writeJobListParams, writeMetricsDimension, type JobMetricsDimension } from './jobsModel';
import { jobTypeStat, type JobTypeStat } from './jobTypeMatch';
import { parseJobEdgeFilter } from '@/lib/topologyModel';
import { queryKeys } from '@/lib/queryClient';

// #1: the destination for a clickable job type — every job of a given type across all states.
export default function JobsByTypePage() {
  const { type: rawType } = useParams<{ type: string }>();
  const type = useMemo(() => {
    if (!rawType) return '';
    // A hand-crafted URL with a stray "%" throws in decodeURIComponent — fall back to the raw value.
    try { return decodeURIComponent(rawType); } catch { return rawType; }
  }, [rawType]);
  const { page, setPage } = useListParams();
  const [pageSize, setPageSize] = usePersistedPageSize();
  // The metrics dimension rides the URL like the page, so a shared link keeps it.
  const [searchParams, setSearchParams] = useSearchParams();
  const dimension = parseMetricsDimension(searchParams);
  const setDimension = (next: JobMetricsDimension) =>
    setSearchParams((prev) => writeMetricsDimension(prev, next), { replace: true });

  // Opened from a topology edge (§8.35): the list is narrowed to that pair and window.
  const edge = useMemo(() => parseJobEdgeFilter(searchParams), [searchParams]);
  // Only the edge keys go: the metrics dimension stays, and the unfiltered list opens on its first page.
  const clearEdge = () => {
    setSearchParams((prev) => {
      const next = new URLSearchParams(prev);
      // anyVersion stays: the type in the path is a topology name without an assembly version.
      for (const key of ['from', 'to', 'handler', 'spawnedByType', 'spawnedByHandler', 'parentType', 'parentHandler', 'parentKind', 'parentUnnamed']) next.delete(key);

      return writeJobListParams(next, { ...parseJobListParams(next), page: 0 });
    }, { replace: true });
  };

  // Paging keeps the previous rows (dimmed) until the new page arrives; another type or edge starts from skeleton rows.
  const { data, isError, isPlaceholderData } = useJobsByType(type, page, pageSize, undefined, edge);

  // Durable execution metrics (folded Statistic aggregates) for the header — these survive Job-row cleanup,
  // so the numbers stay meaningful even after the live rows below have been expired.
  const metricsQuery = useQuery({
    queryKey: queryKeys.jobMetrics,
    queryFn: () => api.getJobMetrics(),
  });

  // Look this identifier up in the chosen dimension, as the list matches it (a type given without its assembly
  // covers every stored name that continues with a comma right after it, #478). Self-handling jobs match in both; a routed
  // message matches its type in byType and its handler in byHandler (identifiers differ), so the toggle
  // gracefully shows "no metrics" when the current type isn't present in the selected view.
  const stat = useMemo(
    () => jobTypeStat(dimension === 'type' ? metricsQuery.data?.byType : metricsQuery.data?.byHandler, type),
    [metricsQuery.data, dimension, type],
  );

  const columns = useMemo<ColumnDef<JobModel>[]>(
    () => [
      {
        accessorKey: 'id',
        header: 'ID',
        cell: ({ row }) => (
          <Link to={`/detail/${row.original.id}`} className="font-mono text-xs text-primary hover:underline">
            {shortId(row.original.id)}
          </Link>
        ),
        meta: { headerClassName: 'w-[100px]' },
      },
      {
        accessorKey: 'currentState',
        header: 'State',
        cell: ({ row }) => <StateBadge state={row.original.currentState} cancellationMode={row.original.cancellationMode} />,
        meta: { headerClassName: 'w-[110px] text-right', cellClassName: 'text-right' },
      },
      {
        accessorKey: 'createTime',
        header: 'Created',
        cell: ({ row }) => (
          <span className="text-sm text-muted-foreground">
            <RelativeTime date={row.original.createTime} />
          </span>
        ),
        meta: { headerClassName: 'w-[120px] text-right', cellClassName: 'text-sm text-muted-foreground text-right' },
      },
    ],
    [],
  );

  if (isError) return <ErrorState message="Unable to load jobs" />;

  return (
    <div>
      <div className="flex items-center justify-between mb-4">
        <h1 className="text-2xl font-bold">
          Jobs · <span className="font-mono">{shortType(type)}</span>
        </h1>
        <span className="text-sm text-muted-foreground">
          {data ? <>{data.totalCount} total</> : <Skeleton aria-hidden="true" className="h-4 w-16" />}
        </span>
      </div>

      {edge && Object.keys(edge).some((x) => x !== 'anyVersion') && (
        <div className="mb-4 flex flex-wrap items-center gap-2 rounded-md border bg-muted/30 px-3 py-2 text-xs">
          <span className="font-medium">Topology edge</span>
          {edge.spawnedByType && <span>published by <span className="font-mono">{shortType(edge.spawnedByType)}</span></span>}
          {edge.spawnedByHandler && <span>published by handler <span className="font-mono">{shortType(edge.spawnedByHandler)}</span></span>}
          {edge.parentType && <span>child of <span className="font-mono">{edge.parentKind === 'Batch' ? edge.parentType : shortType(edge.parentType)}</span></span>}
          {edge.parentUnnamed === 'true' && <span>child of an unnamed batch</span>}
          {edge.parentHandler && <span>continuing handler <span className="font-mono">{shortType(edge.parentHandler)}</span></span>}
          {edge.handler && <span>handled by <span className="font-mono">{shortType(edge.handler)}</span></span>}
          {edge.from && edge.to && (
            <span className="text-muted-foreground">
              created {new Date(edge.from).toLocaleString(DASHBOARD_LOCALE)} – {new Date(edge.to).toLocaleString(DASHBOARD_LOCALE)}
            </span>
          )}
          <button type="button" onClick={clearEdge} className="ml-auto text-primary hover:underline">Show all of this type</button>
        </div>
      )}

      <MetricsHeader
        stat={stat}
        isLoading={metricsQuery.isPending}
        isError={metricsQuery.isError}
        dimension={dimension}
        onDimensionChange={setDimension}
      />

      <DataTable
        columns={columns}
        data={data?.items}
        isLoading={!data}
        isStale={isPlaceholderData}
        emptyMessage="No jobs found for this type"
        getRowId={(row) => row.id}
        pagination={{
          page,
          pageSize,
          pageCount: data?.pageCount ?? 0,
          totalCount: data?.totalCount,
          onPageChange: setPage,
          onPageSizeChange: (size) => {
            setPageSize(size);
            setPage(0);
          },
        }}
      />
    </div>
  );
}

// Durable execution-metrics header: throughput + latency + error rate for the current type, with a
// by-TYPE / by-HANDLER view toggle. Sourced from the folded Statistic aggregates (survive Job-row expiry).
// While the metrics have not answered, the tiles stand with a bar for each value: "no metrics recorded" is not
// known yet, and the list below no longer waits for the page to load (#475).
function MetricsHeader({
  stat: found,
  isLoading,
  isError,
  dimension,
  onDimensionChange,
}: {
  stat: JobTypeStat | null;
  isLoading: boolean;
  isError: boolean;
  dimension: 'type' | 'handler';
  onDimensionChange: (dimension: 'type' | 'handler') => void;
}) {
  const stat = found?.stat ?? null;
  // Several matching rows added up: the percentile of them all is not known, only that none exceeds the largest.
  const bound = found && found.rows > 1 ? '≤ ' : '';

  return (
    <div className="mb-4">
      <div className="flex items-center justify-between mb-2">
        <h2 className="text-sm font-semibold text-muted-foreground uppercase">Execution metrics</h2>
        <div className="inline-flex rounded-md border p-0.5 text-xs">
          <ToggleButton active={dimension === 'type'} onClick={() => onDimensionChange('type')}>By type</ToggleButton>
          <ToggleButton active={dimension === 'handler'} onClick={() => onDimensionChange('handler')}>By handler</ToggleButton>
        </div>
      </div>

      {!isLoading && !isError && found && found.rows > 1 && (
        <p className="mb-2 text-xs text-muted-foreground">
          Added up over {found.rows} matching {dimension === 'type' ? 'types' : 'handlers'}; the percentiles are upper bounds.
        </p>
      )}

      {isLoading ? (
        <div className="grid grid-cols-2 md:grid-cols-5 gap-3" aria-busy="true" data-slot="metrics-skeleton">
          <span role="status" className="sr-only">Loading execution metrics…</span>
          {METRIC_LABELS.map((label) => (
            <MetricTile key={label} label={label} value={<Skeleton aria-hidden="true" className="my-0.5 h-6 w-16" />} />
          ))}
        </div>
      ) : isError ? (
        <Card>
          <CardContent className="py-4 text-center text-sm text-muted-foreground">
            Unable to load execution metrics.
          </CardContent>
        </Card>
      ) : stat ? (
        <div className="grid grid-cols-2 md:grid-cols-5 gap-3">
          <MetricTile label="Executed" value={stat.executedCount.toLocaleString(DASHBOARD_LOCALE)} />
          <MetricTile
            label="Error rate"
            value={`${(Math.round(stat.errorRate * 1000) / 10).toFixed(1)}%`}
            emphasis={stat.errorRate > 0 ? 'text-destructive' : undefined}
          />
          <MetricTile label="Avg" value={formatDuration(stat.avgDurationMs)} />
          <MetricTile label="p95" value={formatPercentile(stat.p95DurationMs, bound)} />
          <MetricTile label="p99" value={formatPercentile(stat.p99DurationMs, bound)} />
        </div>
      ) : (
        <Card>
          <CardContent className="py-4 text-center text-sm text-muted-foreground">
            No {dimension === 'type' ? 'type-level' : 'handler-level'} execution metrics recorded for this type yet.
          </CardContent>
        </Card>
      )}
    </div>
  );
}

function ToggleButton({ active, onClick, children }: { active: boolean; onClick: () => void; children: React.ReactNode }) {
  return (
    <button
      type="button"
      onClick={onClick}
      className={`px-2.5 py-1 rounded font-medium transition-colors ${
        active ? 'bg-primary text-primary-foreground' : 'text-muted-foreground hover:text-foreground'
      }`}
    >
      {children}
    </button>
  );
}

const METRIC_LABELS = ['Executed', 'Error rate', 'Avg', 'p95', 'p99'] as const;

function MetricTile({ label, value, emphasis }: { label: string; value: React.ReactNode; emphasis?: string }) {
  return (
    <Card>
      <CardContent className="p-3">
        <div className="text-xs text-muted-foreground">{label}</div>
        <div className={`text-xl font-bold tabular-nums ${emphasis ?? ''}`}>{value}</div>
      </CardContent>
    </Card>
  );
}

function formatPercentile(ms: number, bound: string): string {
  return ms > 0 ? `${bound}${formatDuration(ms)}` : formatDuration(ms);
}

function formatDuration(ms: number): string {
  if (ms <= 0) {
    return '—';
  }
  if (ms < 1000) {
    return `${Math.round(ms)}ms`;
  }

  return `${(ms / 1000).toFixed(2)}s`;
}
