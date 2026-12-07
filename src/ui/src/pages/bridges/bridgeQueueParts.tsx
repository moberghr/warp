import { Hint } from '@/components/ui/tooltip';
import { DASHBOARD_LOCALE, formatRelativeTime } from '@/utils/format';
import type { BridgeListenerState, BridgeQueueDepth } from '@/types/bridges';
import { QUEUE_WINDOWS, formatBucketMs } from './bridgeQueueModel';

const STATE_STYLES: Record<BridgeListenerState, string> = {
  running: 'bg-green-100 text-green-800 dark:bg-green-900/30 dark:text-green-400',
  failing: 'bg-red-100 text-red-800 dark:bg-red-900/30 dark:text-red-400',
  stopped: 'bg-muted text-muted-foreground',
};

export function StateBadge({ state, instances }: { state: BridgeListenerState; instances: number }) {
  return (
    <span className="flex items-center gap-2">
      <span data-testid="listener-state" className={`inline-flex items-center rounded-full px-2 py-0.5 text-xs font-medium ${STATE_STYLES[state] ?? STATE_STYLES.stopped}`}>
        {state}
      </span>
      {instances > 0 && <span className="text-xs text-muted-foreground">on {instances} server{instances === 1 ? '' : 's'}</span>}
    </span>
  );
}

export function Count({ value, warn = false }: { value: number; warn?: boolean }) {
  const cls = warn && value > 0 ? 'text-amber-600 dark:text-amber-400' : value > 0 ? '' : 'text-muted-foreground';
  return <span className={`tabular-nums ${cls}`}>{value.toLocaleString(DASHBOARD_LOCALE)}</span>;
}

export function WindowPicker({ hours, onChange }: { hours: number; onChange: (hours: number) => void }) {
  return (
    <div className="inline-flex rounded-md border text-xs" role="group" aria-label="Window">
      {QUEUE_WINDOWS.map((x) => (
        <button
          key={x.hours}
          type="button"
          aria-pressed={x.hours === hours}
          onClick={() => onChange(x.hours)}
          className={`px-2.5 py-1 ${x.hours === hours ? 'bg-muted font-medium' : 'text-muted-foreground hover:text-foreground'}`}
        >
          {x.label}
        </button>
      ))}
    </div>
  );
}

// The broker's last depth reading: messages waiting, in flight and the oldest one's age where the broker tells. A dash
// when no listener polls the queue or the broker cannot report it.
export function DepthCell({ depth }: { depth?: BridgeQueueDepth | null }) {
  if (!depth) return <span data-testid="queue-depth" className="text-muted-foreground">—</span>;
  const parts = [
    depth.inFlight != null ? `${depth.inFlight.toLocaleString(DASHBOARD_LOCALE)} in flight` : null,
    depth.oldestMessageAgeMs != null ? `oldest ${formatBucketMs(depth.oldestMessageAgeMs)}` : null,
    `read ${formatRelativeTime(depth.measuredAt)}`,
  ].filter(Boolean);
  return (
    <Hint text={parts.join(' · ')}>
      <span data-testid="queue-depth" className="tabular-nums">{depth.messages.toLocaleString(DASHBOARD_LOCALE)}</span>
    </Hint>
  );
}
