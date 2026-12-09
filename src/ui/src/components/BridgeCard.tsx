import { Link } from 'react-router-dom';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { Hint } from '@/components/ui/tooltip';
import { RelativeTime } from '@/components/RelativeTime';
import { bridgeEndpointLabel, formatBrokerWait } from '@/lib/bridge';
import { shortId, shortType } from '@/utils/format';
import type { JobBridgeSourceModel, JobBridgeTargetModel } from '@/types';

// Header badges for a job a bridge received or sent (#441). Broker-neutral: the kind is shown as given.
export function BridgeBadges({ source, target }: { source?: JobBridgeSourceModel | null; target?: JobBridgeTargetModel | null }) {
  return (
    <>
      {source && (
        <Hint text={source.address}>
          <span data-testid="bridge-received-badge" className="rounded-full bg-sky-100 text-sky-800 dark:bg-sky-950/50 dark:text-sky-300 px-2.5 py-0.5 text-xs font-medium">
            Received from {bridgeEndpointLabel(source.kind, source.address)}
          </span>
        </Hint>
      )}
      {target && (
        <Hint text={target.address}>
          <span data-testid="bridge-sent-badge" className="rounded-full bg-violet-100 text-violet-800 dark:bg-violet-950/50 dark:text-violet-300 px-2.5 py-0.5 text-xs font-medium">
            Sent to {bridgeEndpointLabel(target.kind, target.address)}
          </span>
        </Hint>
      )}
    </>
  );
}

// The broker facts behind the badges: addresses, ids, the wait at the broker and the link to the sender's job.
export function BridgeCard({ source, target }: { source?: JobBridgeSourceModel | null; target?: JobBridgeTargetModel | null }) {
  if (!source && !target) return null;
  return (
    <Card>
      <CardHeader className="pb-2"><CardTitle className="text-sm">Bridge</CardTitle></CardHeader>
      <CardContent className="space-y-2 text-sm">
        {source && (
          <>
            <div>
              <span className="text-muted-foreground">Received from:</span>{' '}
              <span className="font-mono text-xs break-all">{source.address}</span>
            </div>
            {source.viaKind && source.viaAddress && (
              <div>
                <span className="text-muted-foreground">Via:</span>{' '}
                <Hint text={source.viaAddress}><span>{bridgeEndpointLabel(source.viaKind, source.viaAddress)}</span></Hint>
              </div>
            )}
            {source.messageId && <div><span className="text-muted-foreground">Message id:</span> <span className="font-mono text-xs">{source.messageId}</span></div>}
            {source.sentAt && <div><span className="text-muted-foreground">Sent:</span> <RelativeTime date={source.sentAt} /></div>}
            {source.waitMs != null && (
              <div data-testid="bridge-wait">
                <span className="text-muted-foreground">Waited at the broker:</span> {formatBrokerWait(source.waitMs)}
              </div>
            )}
            {source.attempt != null && source.attempt > 1 && (
              <div><span className="text-muted-foreground">Delivery attempt:</span> {source.attempt}</div>
            )}
            {source.senderJobId && (
              <div data-testid="bridge-sender">
                <span className="text-muted-foreground">Sent by job:</span>{' '}
                {source.senderJob ? (
                  <Link to={`/detail/${source.senderJob.id}`} className="text-primary hover:underline">
                    {shortType(source.senderJob.type)} · <span className="font-mono text-xs">{shortId(source.senderJob.id)}</span>
                  </Link>
                ) : (
                  <Hint text="The sender's job is not in this database">
                    <span className="font-mono text-xs">{source.senderJobId}</span>
                  </Hint>
                )}
              </div>
            )}
          </>
        )}
        {target && (
          <>
            <div>
              <span className="text-muted-foreground">Sent to:</span>{' '}
              <span className="font-mono text-xs break-all">{target.address}</span>
            </div>
            {target.messageId && <div><span className="text-muted-foreground">Message id:</span> <span className="font-mono text-xs">{target.messageId}</span></div>}
          </>
        )}
      </CardContent>
    </Card>
  );
}
