import { useMemo } from 'react';
import { Link } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import { ClientAppName } from '@/components/ClientAppName';
import { Card, CardContent, CardHeader } from '@/components/ui/card';
import { LoadingState, ErrorState } from '@/components/PageState';
import * as api from '@/api';
import { encodeAppId } from '@/types/applications';
import type { ApplicationSummaryModel } from '@/types/applications';
import { InstancesTable, Spread } from './shared';
import { ClientApplicationFacts, ClientBadge } from './ClientApplicationFacts';
import { isClientOnly } from './clientApplicationModel';
import { FrontendSetup, RejectedFrontends } from './FrontendSetup';
import { formatCpu, formatMem, fromInstanceView, fromServer } from './instanceModel';
import { PageHeading } from '@/components/PageHeading';
import { INSTANCE_ROSTER_POLL_MS, queryKeys } from '@/lib/queryClient';

// The renamed Servers surface. When the multi-app roster has data we group instances (server ∪ non-server)
// per application; otherwise we degrade to a flat server list so single-app deployments keep working. A frontend alone
// does not count as multi-app data: its card is added under the flat list, so the servers stay visible.
export default function ApplicationsPage() {
  const appsQuery = useQuery({
    queryKey: queryKeys.applications,
    queryFn: () => api.getApplications(),
    refetchInterval: INSTANCE_ROSTER_POLL_MS,
  });

  const apps = useMemo(() => (Array.isArray(appsQuery.data) ? appsQuery.data : []), [appsQuery.data]);

  if (appsQuery.isError) return <ErrorState message="Unable to load applications" />;
  if (appsQuery.isLoading) return <LoadingState />;

  if (apps.every((x) => isClientOnly(x, x.instanceCount))) {
    return <FlatServerList clients={apps} />;
  }

  return (
    <div>
      <PageHeading className="mb-1">Applications</PageHeading>
      <p className="text-sm text-muted-foreground mb-4">
        Every running Warp process — servers and non-server processes (publishers, APIs, dashboards) — grouped by application,
        and the frontends that report client events.
      </p>

      <RejectedFrontends />

      <div className="space-y-4">
        {apps.map((app) => (
          isClientOnly(app, app.instanceCount)
            ? <ClientApplicationCard key={app.name} app={app} />
            : <ApplicationGroup key={app.name} app={app} />
        ))}
      </div>

      <FrontendSetup />
    </div>
  );
}

// A frontend with no process of its own: what its events say, and no instance table, CPU or memory to leave empty.
// The name link covers the card, so a click anywhere opens the application's details.
function ClientApplicationCard({ app }: { app: ApplicationSummaryModel }) {
  return (
    <Card className="relative transition-colors hover:bg-accent/40">
      <CardHeader>
        <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1">
          <div className="flex items-center gap-2">
            <Link to={`/applications/${encodeURIComponent(encodeAppId(app.name))}`} className="text-base font-semibold text-primary hover:underline after:absolute after:inset-0">
              <ClientAppName application={app.name} />
            </Link>
            <ClientBadge />
          </div>
          {app.client && <ClientApplicationFacts application={app.name} client={app.client} />}
        </div>
      </CardHeader>
    </Card>
  );
}

// One application card: rollup header from the roster summary + its instance list from the detail read.
function ApplicationGroup({ app }: { app: ApplicationSummaryModel }) {
  const id = encodeAppId(app.name);
  const detailQuery = useQuery({
    queryKey: ['applications', 'detail', app.name] as const,
    queryFn: () => api.getApplicationDetail(id),
    refetchInterval: INSTANCE_ROSTER_POLL_MS,
  });

  const instances = useMemo(
    () => (detailQuery.data?.instances ?? []).map((x) => fromInstanceView(x, id)),
    [detailQuery.data, id],
  );

  return (
    <Card>
      <CardHeader className="pb-2">
        <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1">
          <Link to={`/applications/${encodeURIComponent(id)}`} className="text-base font-semibold text-primary hover:underline">
            {app.name}
          </Link>
          <div className="flex flex-wrap items-center gap-x-4 gap-y-1 text-sm text-muted-foreground">
            <span>{app.liveInstanceCount}/{app.instanceCount} live</span>
            <span>CPU: {formatCpu(app.totalCpuUsagePercent)}</span>
            <span>Mem: {formatMem(app.totalMemoryWorkingSetBytes)}</span>
            <Spread label="Versions" values={app.versions} />
            <Spread label="Envs" values={app.environments} />
          </div>
        </div>
      </CardHeader>
      <CardContent className="p-0">
        {detailQuery.isLoading ? (
          <p className="text-sm text-muted-foreground py-4 text-center">Loading instances…</p>
        ) : (
          <InstancesTable instances={instances} />
        )}
        {/* A frontend reporting under the same name: its own labelled row, outside the instance totals above. */}
        {app.client && (
          <div className="flex flex-wrap items-center gap-x-4 gap-y-1 border-t px-4 pt-3">
            <Link to={`/applications/${encodeURIComponent(id)}`} aria-label={`Frontend details of ${app.name}`}><ClientBadge /></Link>
            <ClientApplicationFacts application={app.name} client={app.client} />
          </div>
        )}
      </CardContent>
    </Card>
  );
}

// Fallback for deployments without multi-app data (no ApplicationName set): the old flat server list.
function FlatServerList({ clients }: { clients: ApplicationSummaryModel[] }) {
  const serversQuery = useQuery({
    queryKey: queryKeys.serverList,
    queryFn: () => api.getServers(),
    refetchInterval: INSTANCE_ROSTER_POLL_MS,
  });

  const instances = useMemo(
    () => (serversQuery.data ?? []).map(fromServer),
    [serversQuery.data],
  );

  if (serversQuery.isError) return <ErrorState message="Unable to load servers" />;
  if (serversQuery.isLoading) return <LoadingState />;

  return (
    <div>
      <PageHeading className="mb-1">Applications</PageHeading>
      <p className="text-sm text-muted-foreground mb-4">Connected Warp servers.</p>

      <RejectedFrontends />

      {instances.length === 0 ? (
        <Card>
          <CardContent className="py-8 text-center text-muted-foreground">No servers connected</CardContent>
        </Card>
      ) : (
        <Card>
          <CardContent className="p-0">
            <InstancesTable instances={instances} />
          </CardContent>
        </Card>
      )}

      {clients.length > 0 && (
        <div className="space-y-4 mt-4">
          {clients.map((app) => <ClientApplicationCard key={app.name} app={app} />)}
        </div>
      )}

      <FrontendSetup />
    </div>
  );
}
