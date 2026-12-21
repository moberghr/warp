import { useLivePoll } from '@/hooks/useLivePoll';
import { useDashboardStore } from '@/stores/dashboard';
import { useRealtimeStore } from '@/stores/realtime';

// The heartbeat's interval (HealthCheckInterval, 5 s by default): the running count is no fresher than that.
export const RUNNING_JOBS_REFRESH_MS = 5_000;

function fetchStatus() {
  void useDashboardStore.getState().fetchStats();
}

/**
 * Keeps the running count (#560) fresh on the Processing page while push is connected. Push sends the status only
 * when a job finishes or a message is enqueued, and the 1 Hz /status poll is off then, but the servers' heartbeats
 * change the count with no event: a long job would show none running, or a finished one stay counted. So the page
 * fetches the status itself every heartbeat interval while it is open, push is connected and the tab is visible.
 * Without push the feed already polls every second.
 */
export function useRunningJobsRefresh(isProcessingPage: boolean) {
  const pushConnected = useRealtimeStore((x) => x.status === 'connected');
  useLivePoll(fetchStatus, isProcessingPage && pushConnected, RUNNING_JOBS_REFRESH_MS);
}
