import { useDashboardStore } from '@/stores/dashboard';
import { useRealtimeStore, type RealtimeStatus } from '@/stores/realtime';
import { isDemoMode } from '@/lib/demoMode';
import { isTabHidden } from '@/lib/visibility';

/**
 * Realtime data feed for the dashboard's per-second chart.
 *
 * Owns the two responsibilities needed to keep `useDashboardStore.realtimeData`
 * filled:
 *
 *   1. Freshness — `useDashboardStore.stats` must hold current totals. Either
 *      the SignalR push addon writes them on each `JobFinalized` event, or, when
 *      push is unavailable / reconnecting, this feed polls `fetchStats` at 1 Hz.
 *   2. Sampling — a 1 Hz tick reads the running totals from `stats` and appends
 *      a delta point to `realtimeData`.
 *
 * The chart (`RealtimeChart`) binds to `realtimeData` and never knows which path
 * filled it. `MainLayout` is the single owner of the feed lifecycle so sampling
 * keeps running while the user is on other dashboard pages — the graph looks
 * the same whether they stayed on the dashboard or navigated away and back.
 */

const SAMPLE_INTERVAL_MS = 1000;
const POLL_INTERVAL_MS = 1000;

let samplerId: ReturnType<typeof setInterval> | null = null;
let pollerId: ReturnType<typeof setInterval> | null = null;
let statusUnsub: (() => void) | null = null;

// "Push is delivering stats right now" — only 'connected' qualifies. During
// 'connecting' / 'reconnecting' / 'disabled' / 'idle' we poll, so the chart
// keeps moving across the gaps where the hub isn't actively pushing payloads.
function pushDelivering(status: RealtimeStatus) {
  return status === 'connected';
}

function applyMode(status: RealtimeStatus) {
  if (pushDelivering(status)) {
    if (pollerId !== null) {
      clearInterval(pollerId);
      pollerId = null;
    }

    return;
  }

  // Without push this polls /status (about twenty queries) every second, so a hidden tab skips it.
  if (pollerId === null) {
    pollerId = setInterval(() => {
      if (isTabHidden()) return;
      void useDashboardStore.getState().fetchStats();
    }, POLL_INTERVAL_MS);
  }
}

export function startRealtimeFeed() {
  if (samplerId !== null) {
    return;
  }

  // Demo mode pins Date.now() and pre-seeds realtimeData with a fixed 60s window
  // (see setupDemo / generateRealtimeHistory), so the chart renders a stable
  // snapshot. Running the 1 Hz poll + sampler would keep mutating realtimeData —
  // Current/Avg/Peak would drift while the frozen clock keeps the line static,
  // a visibly inconsistent half-alive chart. Skip the live feed entirely in demo.
  if (isDemoMode()) {
    return;
  }

  // A hidden tab skips the sample: nobody sees the chart, and the store write would re-render every
  // subscriber. The first sample after the tab returns re-establishes the baseline (sampleRate).
  samplerId = setInterval(() => {
    if (isTabHidden()) return;
    useDashboardStore.getState().sampleRate();
  }, SAMPLE_INTERVAL_MS);

  applyMode(useRealtimeStore.getState().status);
  statusUnsub = useRealtimeStore.subscribe((state, prevState) => {
    if (state.status === prevState.status) {
      return;
    }
    applyMode(state.status);
  });
}

export function stopRealtimeFeed() {
  if (samplerId !== null) {
    clearInterval(samplerId);
    samplerId = null;
  }
  if (pollerId !== null) {
    clearInterval(pollerId);
    pollerId = null;
  }
  statusUnsub?.();
  statusUnsub = null;
}
