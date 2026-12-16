import { useCallback } from 'react';
import { Link } from 'react-router-dom';
import { Badge } from '@/components/ui/badge';
import { RelativeTime } from '@/components/RelativeTime';
import { useTickingValue } from '@/hooks/useTicking';
import type { ClientApplicationModel } from '@/types/applications';
import { Spread } from './shared';
import { activityLabel, clientPageHref, isReceiving, windowLabel } from './clientApplicationModel';

/** The kind badge of a frontend, beside Server and Process. */
export function ClientBadge() {
  return <Badge variant="outline" className="text-xs">Client</Badge>;
}

/**
 * What is known about an application's frontend, from its stored client events. Grey, never red, when it goes quiet: no
 * event means nobody is using it, or that it cannot report, and Warp cannot tell which.
 */
export function ClientApplicationFacts({ application, client }: { application: string; client: ClientApplicationModel }) {
  const receiving = useTickingValue(useCallback((now: number) => isReceiving(client, now), [client]));

  return (
    <div className="flex flex-wrap items-center gap-x-4 gap-y-1 text-sm text-muted-foreground">
      <span
        className="flex items-center gap-2"
        title={`Receiving: an event arrived in the last ${windowLabel(client.liveWindowSeconds)}. A frontend nobody is using is quiet.`}
      >
        <span className={`inline-block w-2 h-2 rounded-full ${receiving ? 'bg-green-500' : 'bg-muted-foreground/40'}`} />
        {receiving ? 'Receiving events' : 'Quiet'}
      </span>
      <span>Last event <RelativeTime date={client.lastEventAt} display="relative" /></span>
      <span>{activityLabel(client)}</span>
      <Spread label="Releases" values={client.releases} />
      <Link to={clientPageHref(application)} className="relative z-10 text-primary hover:underline">Client events →</Link>
    </div>
  );
}
