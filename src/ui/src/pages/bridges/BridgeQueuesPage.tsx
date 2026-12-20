import { useMemo, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { keepPreviousData, useQuery } from '@tanstack/react-query';
import type { ColumnDef } from '@tanstack/react-table';
import { LoadingState, ErrorState } from '@/components/PageState';
import { DataTable } from '@/components/DataTable';
import { PageHeading } from '@/components/PageHeading';
import { RelativeTime } from '@/components/RelativeTime';
import { Hint } from '@/components/ui/tooltip';
import { bridgeEndpointName, bridgeKindLabel } from '@/lib/bridge';
import { DASHBOARD_LOCALE } from '@/utils/format';
import type { BridgeQueue } from '@/types/bridges';
import * as api from '@/api';
import { QUEUE_WINDOWS, directionLabel, formatBucketMs, worstState } from './bridgeQueueModel';
import { WindowPicker, StateBadge, Count, DepthCell } from './bridgeQueueParts';
import { queryKeys } from '@/lib/queryClient';

// Bridge queues (#441): every external queue the application receives from or sends to, with its numbers over the
// chosen window. Each row opens the queue's charts. Counts come from Warp's time-bucketed counters, so they cover
// every server; the listeners' state comes from their background-service rows.
const REFRESH_MS = 15_000;

export default function BridgeQueuesPage() {
  const navigate = useNavigate();
  const [hours, setHours] = useState<number>(24);
  const { data, isLoading, isError } = useQuery({
    queryKey: queryKeys.bridgeQueues(hours),
    queryFn: () => api.listBridgeQueues(hours),
    refetchInterval: REFRESH_MS,
    // A new window keeps the table and picker on screen while it loads, instead of a page-wide spinner.
    placeholderData: keepPreviousData,
  });

  const columns = useMemo<ColumnDef<BridgeQueue>[]>(
    () => [
      {
        accessorKey: 'address',
        header: 'Queue',
        cell: ({ row }) => (
          <Hint text={row.original.address}>
            <span className="flex flex-col">
              <span className="font-medium">{bridgeEndpointName(row.original.address)}</span>
              <span className="text-xs text-muted-foreground">
                {bridgeKindLabel(row.original.kind)} · {directionLabel(row.original)}
              </span>
            </span>
          </Hint>
        ),
      },
      {
        id: 'state',
        header: 'Listener',
        cell: ({ row }) => {
          const state = worstState(row.original);
          const last = row.original.listeners.map((x) => x.lastReceiveAt).filter((x): x is string => !!x).sort().at(-1);
          return state
            ? (
              <span className="flex flex-col gap-0.5">
                <StateBadge state={state} instances={row.original.listeners.reduce((n, x) => n + x.instances, 0)} />
                <span className="text-xs text-muted-foreground">{last ? <>received <RelativeTime date={last} /></> : 'never received'}</span>
              </span>
            )
            : <span className="text-muted-foreground">—</span>;
        },
      },
      {
        id: 'depth',
        header: 'Waiting',
        cell: ({ row }) => <DepthCell depth={row.original.depth} />,
      },
      { id: 'received', header: 'Received', cell: ({ row }) => <Count value={row.original.stats.received} /> },
      { id: 'sent', header: 'Sent', cell: ({ row }) => <Count value={row.original.stats.sent} /> },
      {
        id: 'wait',
        header: 'Wait in queue p50 / p95',
        cell: ({ row }) => (
          <span className="tabular-nums text-sm">
            {formatBucketMs(row.original.stats.waitP50Ms)} / {formatBucketMs(row.original.stats.waitP95Ms)}
          </span>
        ),
      },
      { id: 'duplicates', header: 'Duplicates', cell: ({ row }) => <Count value={row.original.stats.duplicates} /> },
      {
        id: 'failures',
        header: 'Failures',
        cell: ({ row }) => {
          const s = row.original.stats;
          return (
            <Hint text={`${s.unmapped} unmapped · ${s.receiveFailures} receive failures · ${s.sendFailures} send failures`}>
              <span><Count value={s.unmapped + s.receiveFailures + s.sendFailures} warn /></span>
            </Hint>
          );
        },
      },
    ],
    [],
  );

  if (isError) return <ErrorState message="Unable to load bridge queues" />;
  if (isLoading || !data) return <LoadingState />;

  const totals = data.reduce((t, q) => ({ received: t.received + q.stats.received, sent: t.sent + q.stats.sent }), { received: 0, sent: 0 });

  return (
    <div>
      <div className="flex items-center gap-4 mb-1">
        <PageHeading>Bridges</PageHeading>
        <div className="flex-1" />
        <WindowPicker hours={hours} onChange={setHours} />
      </div>
      <p className="mb-4 text-sm text-muted-foreground">
        External queues and topics this application receives from or sends to, over the last {QUEUE_WINDOWS.find((x) => x.hours === hours)?.label}:{' '}
        {totals.received.toLocaleString(DASHBOARD_LOCALE)} received, {totals.sent.toLocaleString(DASHBOARD_LOCALE)} sent.
        Unmapped messages stay at the broker for its redrive and appear under Issues.
      </p>
      <DataTable
        columns={columns}
        data={data}
        emptyMessage="No bridge queues"
        getRowId={(row) => row.id}
        onRowClick={(row) => navigate(`/bridges/${encodeURIComponent(row.id)}?hours=${hours}`)}
      />
    </div>
  );
}
