import { useCallback, useMemo } from 'react';
import { Link } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { RelativeLabel } from '@/components/RelativeTime';
import * as api from '@/api';
import { useTickingValue } from '@/hooks/useTicking';
import { useLayoutAddons } from '@/layouts/layoutContext';
import { INSTANCE_ROSTER_POLL_MS, queryKeys } from '@/lib/queryClient';
import { SloStatePill } from '@/pages/slo/shared';
import { formatBudget } from '@/pages/slo/sloDisplay';
import type { ServerModel } from '@/types';
import { encodeAppId } from '@/types/applications';
import { SloState } from '@/types/slo';
import { formatDateTimeExact } from '@/utils/format';
import { HEALTH_ROWS_LIMIT, reportingSlos, silentServers, unhealthyApplications, unhealthySlos } from './healthModel';

/** The SLO page's own cadence: objectives move when the evaluator runs, not per event. */
const SLO_POLL_MS = 30_000;

// What is unhealthy right now, on the landing page: applications (or, with none named, servers) that
// have stopped checking in, and objectives that are burning or breached. Each section is one calm line
// while there is nothing to say and names what is wrong when there is, linking to the page that owns
// the detail. It reads the lists those pages already read, on their cache keys and cadences, so
// opening one afterwards costs no request and the two can never show different answers.
export function HealthCard({ className = '' }: { className?: string }) {
  // SLOs are gated exactly as the nav gates them. Null (the probe has not answered) is "not known yet",
  // so the section and its request wait rather than flash in and out.
  const sloEnabled = useLayoutAddons()?.slo === true;

  return (
    <Card className={className}>
      <CardHeader className="pb-2"><CardTitle className="text-sm">Health</CardTitle></CardHeader>
      <CardContent className="space-y-4">
        <ApplicationsHealth />
        {sloEnabled && <SloHealth />}
      </CardContent>
    </Card>
  );
}

function ApplicationsHealth() {
  const query = useQuery({
    queryKey: queryKeys.applications,
    queryFn: () => api.getApplications(),
    refetchInterval: INSTANCE_ROSTER_POLL_MS,
  });
  const applications = useMemo(() => (Array.isArray(query.data) ? query.data : []), [query.data]);

  // No application is named: the roster is empty and the Applications page shows the flat server
  // list instead, so that is what gets judged here too.
  if (query.isSuccess && applications.length === 0) {
    return <ServersHealth />;
  }

  if (!query.data) {
    return (
      <Section title="Applications" to="/applications">
        {query.isError ? <Unavailable>Unable to load applications</Unavailable> : <Pending />}
      </Section>
    );
  }

  const unhealthy = unhealthyApplications(applications);

  return (
    <Section title="Applications" to="/applications">
      {unhealthy.length === 0 ? (
        <Calm detail={plural(applications.length, 'application')}>All instances live</Calm>
      ) : (
        <Rows to="/applications" hidden={unhealthy.length - HEALTH_ROWS_LIMIT}>
          {unhealthy.slice(0, HEALTH_ROWS_LIMIT).map((x) => (
            <Row key={x.name} to={`/applications/${encodeURIComponent(encodeAppId(x.name))}`} dot="bg-red-500" name={x.name}>
              <span className="tabular-nums text-red-600 dark:text-red-400">{x.liveInstanceCount}/{x.instanceCount} live</span>
            </Row>
          ))}
        </Rows>
      )}
    </Section>
  );
}

function ServersHealth() {
  const query = useQuery({
    queryKey: queryKeys.serverList,
    queryFn: () => api.getServers(),
    refetchInterval: INSTANCE_ROSTER_POLL_MS,
  });
  const servers = useMemo(() => (Array.isArray(query.data) ? query.data : []), [query.data]);
  const silent = useSilentServers(servers);

  if (!query.data) {
    return (
      <Section title="Servers" to="/applications">
        {query.isError ? <Unavailable>Unable to load servers</Unavailable> : <Pending />}
      </Section>
    );
  }

  return (
    <Section title="Servers" to="/applications">
      {servers.length === 0 ? (
        <Calm dot="bg-muted-foreground/40">No servers connected</Calm>
      ) : silent.length === 0 ? (
        <Calm detail={plural(servers.length, 'server')}>All servers checking in</Calm>
      ) : (
        <Rows to="/applications" hidden={silent.length - HEALTH_ROWS_LIMIT}>
          {silent.slice(0, HEALTH_ROWS_LIMIT).map((x) => (
            <Row key={x.id} to={`/servers/${x.id}`} dot="bg-red-500" name={x.serverName}>
              <span className="text-red-600 dark:text-red-400" title={formatDateTimeExact(x.lastHeartbeatTime)}>
                last seen <RelativeLabel date={x.lastHeartbeatTime} />
              </span>
            </Row>
          ))}
        </Rows>
      )}
    </Section>
  );
}

/**
 * The silent servers, re-derived on the shared clock. Liveness decays: a cluster that has stopped
 * checking in returns the same rows on every poll, so nothing would re-render and the card would go on
 * saying everything is fine. The ticking snapshot has to be a primitive, hence the joined ids.
 */
function useSilentServers(servers: readonly ServerModel[]): ServerModel[] {
  const ids = useTickingValue(
    useCallback((now: number) => silentServers(servers, now).map((x) => x.id).join('|'), [servers]),
  );

  return useMemo(() => {
    const silent = new Set(ids ? ids.split('|') : []);

    return servers.filter((x) => silent.has(x.id));
  }, [ids, servers]);
}

function SloHealth() {
  const query = useQuery({
    queryKey: queryKeys.slos,
    queryFn: () => api.getSlos(),
    refetchInterval: SLO_POLL_MS,
  });

  if (!query.data) {
    // Hide-on-404: a backend that does not serve SLOs gets no section, like the nav item. Any other
    // failure says so, because a silently missing section would read as "nothing is burning".
    if (query.isError) {
      return isNotFound(query.error) ? null : <Section title="SLOs" to="/slo"><Unavailable>Unable to load SLOs</Unavailable></Section>;
    }

    return <Section title="SLOs" to="/slo"><Pending /></Section>;
  }

  const objectives = Array.isArray(query.data.items) ? query.data.items : [];
  const unhealthy = unhealthySlos(objectives);
  // NoData is deliberately not Healthy (§8.31), so the calm line never says "all healthy": it says
  // nothing is burning, and names how many objectives are measuring nothing.
  const noData = reportingSlos(objectives).filter((x) => x.state === SloState.NoData).length;
  const detail = [plural(objectives.length, 'objective'), noData > 0 ? `${noData} with no data` : null]
    .filter((x) => x !== null)
    .join(', ');

  return (
    <Section title="SLOs" to="/slo">
      {objectives.length === 0 ? (
        <Calm dot="bg-muted-foreground/40">No objectives defined</Calm>
      ) : unhealthy.length === 0 ? (
        <Calm detail={detail}>Nothing burning or breached</Calm>
      ) : (
        <Rows to="/slo" hidden={unhealthy.length - HEALTH_ROWS_LIMIT}>
          {unhealthy.slice(0, HEALTH_ROWS_LIMIT).map((x) => (
            <Row key={x.id} to={`/slo/${x.id}`} name={x.name}>
              <span className="hidden sm:inline tabular-nums text-muted-foreground">budget {formatBudget(x.budgetRemaining)}</span>
              <SloStatePill state={x.state} enabled={x.enabled} />
            </Row>
          ))}
        </Rows>
      )}
    </Section>
  );
}

function isNotFound(error: unknown): boolean {
  return (error as { response?: { status?: number } } | null)?.response?.status === 404;
}

function plural(count: number, noun: string): string {
  return `${count} ${noun}${count === 1 ? '' : 's'}`;
}

function Section({ title, to, children }: { title: string; to: string; children: React.ReactNode }) {
  return (
    <section>
      <h3 className="mb-1.5 text-xs font-semibold uppercase text-muted-foreground">
        <Link to={to} className="hover:text-foreground hover:underline">{title}</Link>
      </h3>
      {children}
    </section>
  );
}

/** The one-line "nothing to see" state. Green unless the caller says the line is merely neutral. */
function Calm({ dot = 'bg-green-500', detail, children }: { dot?: string; detail?: string; children: React.ReactNode }) {
  return (
    <p className="flex min-h-7 items-center gap-2 text-sm">
      <span className={`inline-block h-2 w-2 shrink-0 rounded-full ${dot}`} />
      <span>{children}</span>
      {detail && <span className="truncate text-xs text-muted-foreground">{detail}</span>}
    </p>
  );
}

function Pending() {
  return <p className="flex min-h-7 items-center text-sm text-muted-foreground">Checking...</p>;
}

function Unavailable({ children }: { children: React.ReactNode }) {
  return <p className="flex min-h-7 items-center text-sm text-muted-foreground">{children}</p>;
}

function Rows({ to, hidden, children }: { to: string; hidden: number; children: React.ReactNode }) {
  return (
    <div>
      <ul className="-mx-2">{children}</ul>
      {hidden > 0 && (
        <Link to={to} className="mt-1 inline-block text-xs text-muted-foreground hover:text-foreground hover:underline">
          +{hidden} more
        </Link>
      )}
    </div>
  );
}

function Row({ to, dot, name, children }: { to: string; dot?: string; name: string; children: React.ReactNode }) {
  return (
    <li>
      <Link to={to} className="flex min-h-7 items-center gap-2 rounded-md px-2 py-0.5 text-sm transition-colors hover:bg-accent/50">
        {dot && <span className={`inline-block h-2 w-2 shrink-0 rounded-full ${dot}`} />}
        <span className="min-w-0 flex-1 truncate font-medium">{name}</span>
        <span className="flex shrink-0 items-center gap-2 text-xs whitespace-nowrap">{children}</span>
      </Link>
    </li>
  );
}
