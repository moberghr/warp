import { RelativeTime } from '@/components/RelativeTime';
import type { ServerLogModel } from '@/types';

/** The server task that collects after a burst (CollectWhenIdleAfter); it records one row per collection. */
export const IdleCollectionTaskName = 'IdleCollection';

/**
 * The newest idle collection of a server, its message as the server stored it (the heap sizes before and after).
 * Renders nothing without one: the setting is off, or the server has not collected yet.
 */
export function LastIdleCollection({ log }: { log: ServerLogModel | null }) {
  if (!log) return null;

  return (
    <div>
      <span className="text-muted-foreground">Last idle collection:</span>{' '}
      <RelativeTime date={log.timestamp} />
      {log.message && <>. {log.message}</>}
    </div>
  );
}
