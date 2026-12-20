import { useEffect, useMemo, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import type { ColumnDef } from '@tanstack/react-table';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { DataTable } from '@/components/DataTable';
import { RelativeTime } from '@/components/RelativeTime';
import { COUNTDOWN_POLL_MS, queryKeys, WEBHOOK_STATS_POLL_MS } from '@/lib/queryClient';
import { LoadingState, ErrorState } from '@/components/PageState';
import { WebhookDeliveryChart } from '@/components/WebhookDeliveryChart';
import * as api from '@/api';
import { WebhookDeliveryStatus } from '@/types/webhooks';
import type { WebhookDeliveryListItem, WebhookDeliveryFilter, WebhookGroupModel } from '@/types/webhooks';
import { PageHeading } from '@/components/PageHeading';
import { Hint } from '@/components/ui/tooltip';
import { DASHBOARD_LOCALE } from '@/utils/format';
import { EndpointActions, EndpointHealthBadge, LastResult, WebhookStatusPill } from './WebhookBadges';
import { formatSuccessRate } from './webhookDisplay';
import { formatMs } from '@/utils/format';

const PAGE_SIZE = 20;

export default function WebhooksPage() {
  const navigate = useNavigate();
  const [statusFilter, setStatusFilter] = useState<string>('');
  const [referenceFilter, setReferenceFilter] = useState<string>('');
  const [page, setPage] = useState(0);

  const filter = useMemo<WebhookDeliveryFilter>(
    () => ({
      status: statusFilter ? (Number(statusFilter) as WebhookDeliveryStatus) : undefined,
      reference: referenceFilter || undefined,
      page,
      pageSize: PAGE_SIZE,
    }),
    [statusFilter, referenceFilter, page],
  );

  useEffect(() => {
    setPage(0);
  }, [statusFilter, referenceFilter]);

  const listQuery = useQuery({
    queryKey: queryKeys.webhookList(filter),
    queryFn: () => api.getWebhooks(filter),
    refetchInterval: COUNTDOWN_POLL_MS,
  });

  const summaryQuery = useQuery({
    queryKey: queryKeys.webhookSummary,
    staleTime: WEBHOOK_STATS_POLL_MS,
    refetchInterval: WEBHOOK_STATS_POLL_MS,
    queryFn: () => api.getWebhookSummary(),
  });

  const historyQuery = useQuery({
    queryKey: queryKeys.webhookHistory('global'),
    staleTime: WEBHOOK_STATS_POLL_MS,
    refetchInterval: WEBHOOK_STATS_POLL_MS,
    queryFn: () => api.getWebhookDeliveryHistory(),
  });

  const typeGroupsQuery = useQuery({
    queryKey: queryKeys.webhookGroups('type'),
    staleTime: WEBHOOK_STATS_POLL_MS,
    refetchInterval: WEBHOOK_STATS_POLL_MS,
    queryFn: () => api.getWebhookGroups('type'),
  });

  const endpointGroupsQuery = useQuery({
    queryKey: queryKeys.webhookGroups('endpoint'),
    staleTime: WEBHOOK_STATS_POLL_MS,
    refetchInterval: WEBHOOK_STATS_POLL_MS,
    queryFn: () => api.getWebhookGroups('endpoint'),
  });

  const columns = useMemo<ColumnDef<WebhookDeliveryListItem>[]>(
    () => [
      {
        accessorKey: 'createdAt',
        header: 'Created',
        meta: { headerClassName: 'w-40' },
        cell: ({ row }) => (
          <span className="text-sm text-muted-foreground">
            <RelativeTime date={row.original.createdAt} />
          </span>
        ),
      },
      {
        accessorKey: 'eventType',
        header: 'Event',
        cell: ({ row }) => <span className="font-medium">{row.original.eventType}</span>,
      },
      {
        id: 'endpoint',
        header: 'Endpoint',
        cell: ({ row }) => (
          <span className="font-mono text-xs text-muted-foreground truncate block max-w-xs">
            {row.original.groupName ?? row.original.url}
          </span>
        ),
      },
      {
        accessorKey: 'reference',
        header: 'Reference',
        meta: { headerClassName: 'w-40' },
        cell: ({ row }) =>
          row.original.reference ? (
            <span className="font-mono text-xs">{row.original.reference}</span>
          ) : (
            <span className="text-muted-foreground/40">—</span>
          ),
      },
      {
        accessorKey: 'status',
        header: 'Status',
        meta: { headerClassName: 'w-28' },
        cell: ({ row }) => <WebhookStatusPill status={row.original.status} />,
      },
      {
        id: 'lastResult',
        header: 'Last result',
        meta: { headerClassName: 'w-44' },
        cell: ({ row }) => (
          <LastResult
            lastStatusCode={row.original.lastStatusCode}
            lastFailureReason={row.original.lastFailureReason}
            lastAttemptAt={row.original.lastAttemptAt}
          />
        ),
      },
      {
        accessorKey: 'attemptCount',
        header: 'Attempts',
        meta: { headerClassName: 'text-right w-24', cellClassName: 'text-right tabular-nums' },
        cell: ({ row }) => row.original.attemptCount,
      },
      {
        accessorKey: 'nextAttemptAt',
        header: 'Next attempt',
        meta: { headerClassName: 'w-40' },
        cell: ({ row }) =>
          row.original.nextAttemptAt ? (
            <span className="text-sm text-muted-foreground">
              <RelativeTime date={row.original.nextAttemptAt} tense="countdown" />
            </span>
          ) : (
            <span className="text-muted-foreground/40">—</span>
          ),
      },
    ],
    [],
  );

  if (listQuery.isError) return <ErrorState message="Unable to load webhook deliveries" />;
  if (listQuery.isLoading || !listQuery.data) return <LoadingState />;

  const paged = listQuery.data;
  const summary = summaryQuery.data;
  const summaryError = summaryQuery.isError;
  const deliveredPercent =
    summary && summary.total > 0 ? Math.round((summary.delivered / summary.total) * 100) : 0;

  return (
    <div>
      <PageHeading className="mb-1">Webhooks</PageHeading>
      <p className="text-sm text-muted-foreground mb-4">
        Durable outbound delivery — the delivery is the state machine; attempts are recorded as adapter calls.
      </p>

      <div className="grid grid-cols-2 md:grid-cols-5 gap-4 mb-4">
        <Tile label="Deliveries" value={summaryError ? '—' : (summary?.total ?? 0).toLocaleString(DASHBOARD_LOCALE)} />
        <Tile label="Delivered" value={summaryError ? '—' : `${deliveredPercent}%`} />
        <Tile label="Pending" value={summaryError ? '—' : (summary?.pending ?? 0).toLocaleString(DASHBOARD_LOCALE)} />
        <Tile
          label="Exhausted"
          value={summaryError ? '—' : (summary?.exhausted ?? 0).toLocaleString(DASHBOARD_LOCALE)}
          emphasis={!summaryError && summary && summary.exhausted > 0 ? 'text-destructive' : undefined}
        />
        <Tile
          label="Parked"
          value={summaryError ? '—' : (summary?.parked ?? 0).toLocaleString(DASHBOARD_LOCALE)}
          emphasis={!summaryError && summary && summary.parked > 0 ? 'text-violet-700 dark:text-violet-300' : undefined}
        />
      </div>

      {summaryError && (
        <p className="text-sm text-destructive mb-4">Delivery totals are unavailable right now.</p>
      )}

      {/* Global delivery statistics over time */}
      <Card className="mb-4">
        <CardHeader><CardTitle className="text-base">Delivery statistics</CardTitle></CardHeader>
        <CardContent>
          <WebhookDeliveryChart points={historyQuery.data ?? []} />
        </CardContent>
      </Card>

      {/* Endpoint health (8.1) — one row per delivery group; click a row to open that endpoint's page. */}
      <EndpointHealthCard
        groups={endpointGroupsQuery.data}
        onOpen={(key) => navigate(`/webhooks/group/endpoint/${encodeURIComponent(key)}`)}
      />

      {/* Group webhooks by event type — click a row to open that group's page. */}
      <div className="mb-4">
        <GroupCard
          title="By event type"
          groups={typeGroupsQuery.data}
          keyHeader="Event type"
          onOpen={(key) => navigate(`/webhooks/group/type/${encodeURIComponent(key)}`)}
        />
      </div>

      <div className="flex flex-wrap items-center gap-2 mb-4">
        <select
          className="border rounded-md px-2 py-1 text-sm bg-background"
          value={statusFilter}
          onChange={(e) => setStatusFilter(e.target.value)}
        >
          <option value="">All statuses</option>
          <option value={WebhookDeliveryStatus.Pending}>Pending</option>
          <option value={WebhookDeliveryStatus.Delivered}>Delivered</option>
          <option value={WebhookDeliveryStatus.Exhausted}>Exhausted</option>
          <option value={WebhookDeliveryStatus.Parked}>Parked</option>
          <option value={WebhookDeliveryStatus.Cancelled}>Cancelled</option>
        </select>
        <input
          type="text"
          className="border rounded-md px-2 py-1 text-sm bg-background flex-1 max-w-xs"
          placeholder="Filter by reference…"
          value={referenceFilter}
          onChange={(e) => setReferenceFilter(e.target.value)}
        />
      </div>

      <DataTable
        columns={columns}
        data={paged.items}
        emptyMessage="No webhook deliveries match the current filters."
        getRowId={(row) => row.id}
        onRowClick={(row) => navigate(`/webhooks/${encodeURIComponent(row.id)}`)}
        pagination={{
          page,
          pageSize: PAGE_SIZE,
          pageCount: paged.pageCount,
          onPageChange: setPage,
        }}
      />
    </div>
  );
}

// A grouped-summary table (by type or by endpoint). Each row opens that group's own page.
function GroupCard({
  title,
  groups,
  keyHeader,
  onOpen,
}: {
  title: string;
  groups: WebhookGroupModel[] | undefined;
  keyHeader: string;
  onOpen: (key: string) => void;
}) {
  return (
    <Card>
      <CardHeader><CardTitle className="text-base">{title}</CardTitle></CardHeader>
      <CardContent className="p-0">
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>{keyHeader}</TableHead>
              <TableHead className="text-right w-20">Total</TableHead>
              <TableHead className="text-right w-24">Delivered</TableHead>
              <TableHead className="text-right w-20">Pending</TableHead>
              <TableHead className="text-right w-24">Exhausted</TableHead>
              <TableHead className="text-right w-20">Parked</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {!groups || groups.length === 0 ? (
              <TableRow>
                <TableCell colSpan={6} className="text-center text-muted-foreground py-6">
                  No deliveries yet.
                </TableCell>
              </TableRow>
            ) : (
              groups.map((g) => (
                <Hint key={g.key} text="Open this group">
                <TableRow
                  className="cursor-pointer"
                  onClick={() => onOpen(g.key)}
                >
                  <TableCell className="font-mono text-xs truncate max-w-[16rem] text-primary">{g.key}</TableCell>
                  <TableCell className="text-right tabular-nums">{g.total.toLocaleString(DASHBOARD_LOCALE)}</TableCell>
                  <TableCell className="text-right tabular-nums text-green-600 dark:text-green-400">{g.delivered.toLocaleString(DASHBOARD_LOCALE)}</TableCell>
                  <TableCell className="text-right tabular-nums text-amber-600 dark:text-amber-400">{g.pending.toLocaleString(DASHBOARD_LOCALE)}</TableCell>
                  <TableCell className={`text-right tabular-nums ${g.exhausted > 0 ? 'text-destructive' : ''}`}>{g.exhausted.toLocaleString(DASHBOARD_LOCALE)}</TableCell>
                  <TableCell className={`text-right tabular-nums ${g.parked > 0 ? 'text-violet-700 dark:text-violet-300' : ''}`}>{g.parked.toLocaleString(DASHBOARD_LOCALE)}</TableCell>
                </TableRow>
                </Hint>
              ))
            )}
          </TableBody>
        </Table>
      </CardContent>
    </Card>
  );
}

// Endpoint health: per delivery group, its health record (tracked groups that ever failed), parked count, last
// success / failure, 24-hour success rate and p95 send-to-delivered time, and the Retry now / Cancel all actions.
function EndpointHealthCard({ groups, onOpen }: { groups: WebhookGroupModel[] | undefined; onOpen: (key: string) => void }) {
  return (
    <Card className="mb-4">
      <CardHeader><CardTitle className="text-base">Endpoint health</CardTitle></CardHeader>
      <CardContent className="p-0 overflow-x-auto">
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Endpoint</TableHead>
              <TableHead className="w-24">State</TableHead>
              <TableHead className="w-32">Failing since</TableHead>
              <TableHead className="text-right w-20">Parked</TableHead>
              <TableHead className="w-32">Last success</TableHead>
              <TableHead className="w-32">Last failure</TableHead>
              <TableHead className="text-right w-24">Success (24h)</TableHead>
              <TableHead className="text-right w-24">p95 (24h)</TableHead>
              <TableHead className="text-right w-48" />
            </TableRow>
          </TableHeader>
          <TableBody>
            {!groups || groups.length === 0 ? (
              <TableRow>
                <TableCell colSpan={9} className="text-center text-muted-foreground py-6">
                  No deliveries yet.
                </TableCell>
              </TableRow>
            ) : (
              groups.map((g) => (
                <TableRow key={g.key} className="cursor-pointer" onClick={() => onOpen(g.key)}>
                  <TableCell className="font-mono text-xs truncate max-w-[16rem] text-primary">{g.key}</TableCell>
                  <TableCell><EndpointHealthBadge health={g.health} /></TableCell>
                  <TableCell className="text-sm text-muted-foreground">{g.failingSince ? <RelativeTime date={g.failingSince} /> : <Dash />}</TableCell>
                  <TableCell className={`text-right tabular-nums ${g.parked > 0 ? 'text-violet-700 dark:text-violet-300' : ''}`}>{g.parked.toLocaleString(DASHBOARD_LOCALE)}</TableCell>
                  <TableCell className="text-sm text-muted-foreground">{g.lastSuccessAt ? <RelativeTime date={g.lastSuccessAt} /> : <Dash />}</TableCell>
                  <TableCell className="text-sm text-muted-foreground">{g.lastFailureAt ? <RelativeTime date={g.lastFailureAt} /> : <Dash />}</TableCell>
                  <TableCell className="text-right tabular-nums">{formatSuccessRate(g.successRate)}</TableCell>
                  <TableCell className="text-right tabular-nums">{formatMs(g.p95DeliveryMs)}</TableCell>
                  <TableCell className="text-right"><EndpointActions group={g} size="xs" /></TableCell>
                </TableRow>
              ))
            )}
          </TableBody>
        </Table>
      </CardContent>
    </Card>
  );
}

function Dash() {
  return <span className="text-muted-foreground/40">—</span>;
}

function Tile({ label, value, emphasis }: { label: string; value: string; emphasis?: string }) {
  return (
    <Card>
      <CardContent className="p-4">
        <div className="text-sm text-muted-foreground">{label}</div>
        <div className={`text-2xl font-bold ${emphasis ?? ''}`}>{value}</div>
      </CardContent>
    </Card>
  );
}
