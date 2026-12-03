import { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import type { ColumnDef } from '@tanstack/react-table';
import { LoadingState, ErrorState } from '@/components/PageState';
import { DataTable } from '@/components/DataTable';
import { PageHeading } from '@/components/PageHeading';
import { RelativeTime } from '@/components/RelativeTime';
import { Hint } from '@/components/ui/tooltip';
import { bridgeEndpointName, bridgeKindLabel } from '@/lib/bridge';
import { DASHBOARD_LOCALE } from '@/utils/format';
import type { BridgeListener, BridgeListenerState } from '@/types/bridges';
import * as api from '@/api';

// Bridge listeners (#441): one row per listener registered in the serving process. State, last receive and counts
// come from the database, so they cover every server running the listener.
const REFRESH_MS = 10_000;

export default function ListenersPage() {
  const { data, isLoading, isError } = useQuery({
    queryKey: ['bridges', 'listeners'] as const,
    queryFn: api.listBridgeListeners,
    refetchInterval: REFRESH_MS,
  });

  const columns = useMemo<ColumnDef<BridgeListener>[]>(
    () => [
      {
        accessorKey: 'name',
        header: 'Listener',
        cell: ({ row }) => (
          <Hint text={row.original.address}>
            <span className="flex flex-col">
              <span className="font-medium">{row.original.name}</span>
              <span className="text-xs text-muted-foreground">
                {bridgeKindLabel(row.original.kind)} · {bridgeEndpointName(row.original.address)}
              </span>
            </span>
          </Hint>
        ),
      },
      {
        accessorKey: 'queue',
        header: 'Warp queue',
        cell: ({ row }) => <span className="font-mono text-xs">{row.original.queue ?? 'default'}</span>,
      },
      {
        accessorKey: 'state',
        header: 'State',
        cell: ({ row }) => <StateBadge state={row.original.state} instances={row.original.instances} />,
      },
      {
        accessorKey: 'lastReceiveAt',
        header: 'Last receive',
        cell: ({ row }) => (
          <span className="flex flex-col text-sm">
            {row.original.lastReceiveAt ? <RelativeTime date={row.original.lastReceiveAt} /> : <span className="text-muted-foreground">never</span>}
            {row.original.lastErrorAt && (
              <span className="text-xs text-red-600 dark:text-red-400">
                failed <RelativeTime date={row.original.lastErrorAt} />
              </span>
            )}
          </span>
        ),
      },
      { accessorKey: 'received', header: 'Received', cell: ({ row }) => <Count value={row.original.received} /> },
      { accessorKey: 'duplicates', header: 'Duplicates', cell: ({ row }) => <Count value={row.original.duplicates} /> },
      {
        accessorKey: 'unmapped',
        header: 'Unmapped',
        cell: ({ row }) => <Count value={row.original.unmapped} warn />,
      },
    ],
    [],
  );

  if (isError) return <ErrorState message="Unable to load bridge listeners" />;
  if (isLoading || !data) return <LoadingState />;

  return (
    <div>
      <PageHeading className="mb-1">Listeners</PageHeading>
      <p className="mb-4 text-sm text-muted-foreground">
        Broker queues this application receives from. Unmapped messages stay at the broker for its redrive and appear under Issues.
      </p>
      <DataTable columns={columns} data={data} emptyMessage="No bridge listeners registered" getRowId={(row) => row.name} />
    </div>
  );
}

const STATE_STYLES: Record<BridgeListenerState, string> = {
  running: 'bg-green-100 text-green-800 dark:bg-green-900/30 dark:text-green-400',
  failing: 'bg-red-100 text-red-800 dark:bg-red-900/30 dark:text-red-400',
  stopped: 'bg-muted text-muted-foreground',
};

function StateBadge({ state, instances }: { state: BridgeListenerState; instances: number }) {
  return (
    <span className="flex items-center gap-2">
      <span data-testid="listener-state" className={`inline-flex items-center rounded-full px-2 py-0.5 text-xs font-medium ${STATE_STYLES[state] ?? STATE_STYLES.stopped}`}>
        {state}
      </span>
      {instances > 0 && <span className="text-xs text-muted-foreground">on {instances} server{instances === 1 ? '' : 's'}</span>}
    </span>
  );
}

function Count({ value, warn = false }: { value: number; warn?: boolean }) {
  const cls = warn && value > 0 ? 'text-amber-600 dark:text-amber-400' : value > 0 ? '' : 'text-muted-foreground';
  return <span className={`tabular-nums ${cls}`}>{value.toLocaleString(DASHBOARD_LOCALE)}</span>;
}
