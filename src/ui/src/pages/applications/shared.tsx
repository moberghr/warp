import { Link } from 'react-router-dom';
import { Badge } from '@/components/ui/badge';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import { RelativeTime } from '@/components/RelativeTime';
import { statusDotColor } from '@/lib/liveness';
import { useInstanceLive } from '@/hooks/useTicking';
import { clockSkewLabel, formatCpu, formatMem, type NormalizedInstance } from './instanceModel';

/**
 * Green when live, amber when paused, red when stale/dead — re-derived every second from the heartbeat
 * so a process that dies while the page is open goes red on its own, instead of holding the answer the
 * API gave when the row was fetched.
 */
export function StatusDot({
  isLive,
  pausedAt,
  lastHeartbeatAt,
}: {
  isLive: boolean;
  pausedAt?: string | null;
  lastHeartbeatAt: string;
}) {
  const live = useInstanceLive(lastHeartbeatAt, isLive);

  return <span className={`inline-block w-2 h-2 shrink-0 rounded-full ${statusDotColor(!live, pausedAt ?? null)}`} />;
}

/** Server vs non-server kind badge. */
export function KindBadge({ isServer }: { isServer: boolean }) {
  return isServer ? (
    <Badge variant="outline" className="text-xs">Server</Badge>
  ) : (
    <Badge variant="outline" className="text-xs text-muted-foreground">Process</Badge>
  );
}

// Fixed layout: every column but Instance has a set width and Instance takes the rest, so a column sits
// at the same x in every application's card, whatever its rows hold and however its labels tick. The
// minimum width is the sum of the columns shown at that breakpoint plus 12rem for Instance (in a fixed
// layout the column without a width would otherwise shrink to nothing); below it the table scrolls.
// Change a width and the minimums change with it.
export function InstancesTable({ instances }: { instances: NormalizedInstance[] }) {
  if (instances.length === 0) {
    return <p className="text-sm text-muted-foreground py-4 text-center">No instances</p>;
  }

  return (
    <Table className="table-fixed min-w-[43.5rem] sm:min-w-[49.5rem] md:min-w-[56.5rem] lg:min-w-[74rem]">
      <TableHeader>
        <TableRow>
          <TableHead>Instance</TableHead>
          <TableHead className="w-20">Kind</TableHead>
          <TableHead className="text-right w-16">CPU</TableHead>
          <TableHead className="text-right w-20">Memory</TableHead>
          <TableHead className="hidden sm:table-cell w-24">Version</TableHead>
          <TableHead className="hidden md:table-cell w-28">Environment</TableHead>
          <TableHead className="hidden lg:table-cell w-70">Started</TableHead>
          <TableHead className="w-70">Heartbeat</TableHead>
        </TableRow>
      </TableHeader>
      <TableBody>
        {instances.map((x) => (
          <TableRow key={x.id}>
            <TableCell>
              <Link to={x.href} className="flex flex-wrap items-center gap-x-2 gap-y-1 text-primary hover:underline font-medium">
                {/* The badges wrap below before the name gives up any room. */}
                <span className="flex min-w-0 max-w-full items-center gap-2">
                  <StatusDot isLive={x.isLive} pausedAt={x.pausedAt} lastHeartbeatAt={x.lastHeartbeatAt} />
                  <span className="min-w-0 truncate" title={x.machineName}>{x.machineName}</span>
                </span>
                {x.pausedAt && <Badge variant="outline" className="text-amber-600 border-amber-300 text-xs">Paused</Badge>}
                {clockSkewLabel(x.clockOffsetMs) && (
                  <Badge variant="outline" className="text-amber-600 border-amber-300 text-xs" title="This server's clock is off from the database's. Warp corrects for it; fix the clock (NTP).">
                    {clockSkewLabel(x.clockOffsetMs)}
                  </Badge>
                )}
              </Link>
            </TableCell>
            <TableCell><KindBadge isServer={x.isServer} /></TableCell>
            <TableCell className="text-right tabular-nums text-sm">{formatCpu(x.cpuUsagePercent)}</TableCell>
            <TableCell className="text-right tabular-nums text-sm">{formatMem(x.memoryWorkingSetBytes)}</TableCell>
            <TableCell className="hidden sm:table-cell truncate text-sm text-muted-foreground" title={x.version ?? undefined}>{x.version ?? '—'}</TableCell>
            <TableCell className="hidden md:table-cell truncate text-sm text-muted-foreground" title={x.environment ?? undefined}>{x.environment ?? '—'}</TableCell>
            <TableCell className="hidden lg:table-cell text-sm text-muted-foreground"><RelativeTime date={x.startedAt} /></TableCell>
            <TableCell className="text-sm text-muted-foreground"><RelativeTime date={x.lastHeartbeatAt} /></TableCell>
          </TableRow>
        ))}
      </TableBody>
    </Table>
  );
}

/** A comma-joined spread of distinct version/environment values (or a placeholder when empty). */
export function Spread({ label, values }: { label: string; values: string[] }) {
  if (values.length === 0) {
    return null;
  }

  return (
    <span className="text-xs text-muted-foreground">
      {label}: <span className="font-mono">{values.join(', ')}</span>
    </span>
  );
}
