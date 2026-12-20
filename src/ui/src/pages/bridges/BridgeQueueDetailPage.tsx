import { useParams, useSearchParams } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { LoadingState, ErrorState } from '@/components/PageState';
import { PageHeading } from '@/components/PageHeading';
import { RelativeTime } from '@/components/RelativeTime';
import { BridgeQueueChart, type QueueSeries } from '@/components/BridgeQueueChart';
import { bridgeEndpointName, bridgeKindLabel } from '@/lib/bridge';
import { DASHBOARD_LOCALE } from '@/utils/format';
import * as api from '@/api';
import { directionLabel, formatBucketMs, isSendOnly } from './bridgeQueueModel';
import { Count, StateBadge, WindowPicker } from './bridgeQueueParts';
import { RecentMessagesCard } from './RecentMessagesCard';
import { queryKeys } from '@/lib/queryClient';

const REFRESH_MS = 15_000;

const RATE_SERIES: QueueSeries[] = [
  { label: 'Received / min', color: 'rgba(14, 165, 233, 0.9)', value: (p) => p.received },
  { label: 'Sent / min', color: 'rgba(139, 92, 246, 0.9)', dashed: true, value: (p) => p.sent },
];

const FAILURE_SERIES: QueueSeries[] = [
  { label: 'Unmapped', color: 'rgba(245, 158, 11, 0.75)', value: (p) => p.unmapped },
  { label: 'Receive failures', color: 'rgba(239, 68, 68, 0.75)', value: (p) => p.receiveFailures },
  { label: 'Send failures', color: 'rgba(190, 24, 93, 0.75)', value: (p) => p.sendFailures },
  { label: 'Duplicates', color: 'rgba(156, 163, 175, 0.7)', value: (p) => p.duplicates },
];

// One bridge queue (#441): throughput and failures over the window, the time messages waited in the queue, how long
// sends took, its listeners, and the wait for a worker on the Warp queues it feeds.
export default function BridgeQueueDetailPage() {
  const { id = '' } = useParams<{ id: string }>();
  const [params, setParams] = useSearchParams();
  const hours = Number(params.get('hours')) || 24;
  const { data, isLoading, isError } = useQuery({
    queryKey: queryKeys.bridgeQueue(id, hours),
    queryFn: () => api.getBridgeQueue(id, hours),
    refetchInterval: REFRESH_MS,
    // A new window keeps the page (picker, charts, the messages card and its loaded pages) while it loads; another
    // queue does not show this one's numbers meanwhile.
    placeholderData: (previous, previousQuery) => (previousQuery?.queryKey[2] === id ? previous : undefined),
  });

  if (isError) return <ErrorState message="Unable to load the queue" />;
  if (isLoading || !data) return <LoadingState />;

  const { queue } = data;
  const s = queue.stats;
  const sendOnly = isSendOnly(queue);

  return (
    <div className="space-y-4">
      {/* The heading carries no bottom margin here, so the kind and direction sit on the name's baseline. */}
      <div className="flex items-center gap-4">
        <div data-testid="queue-title" className="flex items-baseline gap-3">
          <PageHeading className="mb-0">{bridgeEndpointName(queue.address)}</PageHeading>
          <span className="text-sm text-muted-foreground">{bridgeKindLabel(queue.kind)} · {directionLabel(queue)}</span>
        </div>
        <div className="flex-1" />
        <WindowPicker hours={hours} onChange={(h) => setParams({ hours: String(h) })} />
      </div>
      <div className="font-mono text-xs text-muted-foreground break-all">{queue.address}</div>

      <div className="grid grid-cols-2 lg:grid-cols-4 gap-4">
        {!sendOnly && <Tile label="Received" value={<Count value={s.received} />} />}
        <Tile label="Sent" value={<Count value={s.sent} />} />
        {!sendOnly && <Tile label="Wait in queue p50 / p95" value={<span data-testid="queue-wait">{formatBucketMs(s.waitP50Ms)} / {formatBucketMs(s.waitP95Ms)}</span>} />}
        <Tile label="Send time p50 / p95" value={<span>{formatBucketMs(s.sendP50Ms)} / {formatBucketMs(s.sendP95Ms)}</span>} />
      </div>
      {sendOnly && (
        <p data-testid="queue-send-only" className="text-sm text-muted-foreground">
          Sent to only: nothing in this application receives from it, so there is no wait or depth to show.
        </p>
      )}
      {queue.depth && (
        <p data-testid="queue-depth-line" className="text-sm text-muted-foreground">
          {queue.depth.messages.toLocaleString(DASHBOARD_LOCALE)} waiting in the queue
          {queue.depth.inFlight != null && <>, {queue.depth.inFlight.toLocaleString(DASHBOARD_LOCALE)} in flight</>}
          {queue.depth.oldestMessageAgeMs != null && <>, oldest {formatBucketMs(queue.depth.oldestMessageAgeMs)}</>}
          {' '}(read <RelativeTime date={queue.depth.measuredAt} />, approximate)
        </p>
      )}

      <Card>
        <CardHeader className="pb-2"><CardTitle className="text-sm">Throughput</CardTitle></CardHeader>
        <CardContent>
          <BridgeQueueChart points={data.points} windowEnd={data.to} series={RATE_SERIES} rate yLabel="Messages / min" empty="Nothing received or sent in this window." />
        </CardContent>
      </Card>

      <Card>
        <CardHeader className="pb-2"><CardTitle className="text-sm">Failures and duplicates</CardTitle></CardHeader>
        <CardContent>
          <BridgeQueueChart points={data.points} windowEnd={data.to} series={FAILURE_SERIES} rate={false} yLabel="Messages" empty="No failures or duplicates in this window." />
        </CardContent>
      </Card>

      <div className="grid grid-cols-1 lg:grid-cols-2 gap-4">
        {queue.listeners.length > 0 && (
          <Card>
            <CardHeader className="pb-2"><CardTitle className="text-sm">Listeners</CardTitle></CardHeader>
            <CardContent className="space-y-3 text-sm">
              {queue.listeners.map((x) => (
                <div key={x.name} className="space-y-1">
                  <div className="flex items-center gap-2"><span className="font-medium">{x.name}</span><StateBadge state={x.state} instances={x.instances} /></div>
                  <div className="text-xs text-muted-foreground">
                    Warp queue <span className="font-mono">{x.queue ?? 'default'}</span>
                    {' · '}{x.lastReceiveAt ? <>received <RelativeTime date={x.lastReceiveAt} /></> : 'never received'}
                    {x.lastErrorAt && <span className="text-red-600 dark:text-red-400"> · failed <RelativeTime date={x.lastErrorAt} /></span>}
                  </div>
                </div>
              ))}
            </CardContent>
          </Card>
        )}
        {data.warpQueues.length > 0 && (
          <Card>
            <CardHeader className="pb-2"><CardTitle className="text-sm">Wait for a worker</CardTitle></CardHeader>
            <CardContent className="space-y-2 text-sm">
              <p className="text-xs text-muted-foreground">
                Time from enqueued to claimed on the Warp queue each listener feeds, for every job on that queue (queue metrics).
              </p>
              {data.warpQueues.map((x) => (
                <div key={x.queue} data-testid="warp-queue-wait" className="flex items-center gap-3">
                  <span className="font-mono text-xs">{x.queue}</span>
                  <span className="tabular-nums">{formatBucketMs(x.waitP50Ms)} / {formatBucketMs(x.waitP95Ms)}</span>
                  <span className="text-xs text-muted-foreground">{x.claimed.toLocaleString(DASHBOARD_LOCALE)} claimed</span>
                </div>
              ))}
            </CardContent>
          </Card>
        )}
      </div>

      <RecentMessagesCard queue={queue} />
    </div>
  );
}

function Tile({ label, value }: { label: string; value: React.ReactNode }) {
  return (
    <Card>
      <CardContent className="pt-4">
        <div className="text-xs text-muted-foreground">{label}</div>
        <div className="text-xl font-semibold mt-1">{value}</div>
      </CardContent>
    </Card>
  );
}
