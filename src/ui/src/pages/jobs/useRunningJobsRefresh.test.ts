import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { setTabVisibility } from '@/lib/visibility.testUtils';
import { useDashboardStore } from '@/stores/dashboard';
import { useRealtimeStore } from '@/stores/realtime';
import { RUNNING_JOBS_REFRESH_MS, useRunningJobsRefresh } from './useRunningJobsRefresh';

// #560: with push connected the status arrives only with job events, and the heartbeat's running count changes
// without one, so the Processing page fetches the status itself at the heartbeat's interval.
describe('useRunningJobsRefresh', () => {
  const fetchStats = vi.fn(() => Promise.resolve());
  const realFetchStats = useDashboardStore.getState().fetchStats;

  beforeEach(() => {
    vi.useFakeTimers();
    setTabVisibility('visible');
    fetchStats.mockClear();
    useDashboardStore.setState({ fetchStats });
    useRealtimeStore.setState({ status: 'connected' });
  });

  afterEach(() => {
    vi.useRealTimers();
    setTabVisibility('visible');
    useDashboardStore.setState({ fetchStats: realFetchStats });
    useRealtimeStore.setState({ status: 'idle' });
  });

  it('fetches the status every heartbeat interval on the processing page while push is connected', () => {
    renderHook(() => useRunningJobsRefresh(true));

    vi.advanceTimersByTime(RUNNING_JOBS_REFRESH_MS * 2);

    expect(fetchStats).toHaveBeenCalledTimes(2);
  });

  it('does not fetch on another page', () => {
    renderHook(() => useRunningJobsRefresh(false));

    vi.advanceTimersByTime(RUNNING_JOBS_REFRESH_MS * 2);

    expect(fetchStats).not.toHaveBeenCalled();
  });

  it.each(['disabled', 'reconnecting', 'idle'] as const)('leaves it to the feed while push is %s', (status) => {
    useRealtimeStore.setState({ status });
    renderHook(() => useRunningJobsRefresh(true));

    vi.advanceTimersByTime(RUNNING_JOBS_REFRESH_MS * 2);

    expect(fetchStats).not.toHaveBeenCalled();
  });

  it('stops when push disconnects', () => {
    renderHook(() => useRunningJobsRefresh(true));
    act(() => useRealtimeStore.setState({ status: 'reconnecting' }));

    vi.advanceTimersByTime(RUNNING_JOBS_REFRESH_MS * 2);

    expect(fetchStats).not.toHaveBeenCalled();
  });

  it('skips while the tab is hidden', () => {
    renderHook(() => useRunningJobsRefresh(true));
    setTabVisibility('hidden');

    vi.advanceTimersByTime(RUNNING_JOBS_REFRESH_MS * 2);

    expect(fetchStats).not.toHaveBeenCalled();
  });
});
