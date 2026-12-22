import { describe, it, expect, beforeEach, vi } from 'vitest';
import type { DashboardStatistics } from '@/types';

// Fake SignalR: a builder whose fluent chain yields one connection whose `.on(event, cb)` we can capture
// and invoke, so we can drive the bridge without a real hub. `vi.hoisted` keeps it stable across the
// hoisted vi.mock factory.
const h = vi.hoisted(() => {
  const handlers: Record<string, (payload?: unknown) => void> = {};
  const conn = {
    state: 'Disconnected' as string,
    on: vi.fn((event: string, cb: (payload?: unknown) => void) => { handlers[event] = cb; }),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    start: vi.fn(),
    stop: vi.fn(),
  };
  return { handlers, conn };
});

vi.mock('@microsoft/signalr', () => {
  class HubConnectionBuilder {
    withUrl() { return this; }
    withAutomaticReconnect() { return this; }
    configureLogging() { return this; }
    build() { return h.conn; }
  }
  return { HubConnectionBuilder, HubConnectionState: { Disconnected: 'Disconnected' }, LogLevel: { Warning: 3 } };
});

// The loader goes through the fake above by default; a test can make it reject, as a failed chunk download would.
const loader = vi.hoisted(() => ({ fail: false }));
vi.mock('@/lib/loadSignalR', () => ({
  loadSignalR: () => (loader.fail ? Promise.reject(new Error('chunk failed to load')) : import('@microsoft/signalr')),
}));

import { useRealtimeStore, resetStatsFallbackForTests } from './realtime';
import { setTabVisibility } from '@/lib/visibility.testUtils';
import { useDashboardStore } from '@/stores/dashboard';
import { subscribeRealtime } from '@/lib/realtimeBus';
import { statsVersionOf } from '@/lib/countVersion';

// zustand copies state on every setState, so a vi.spyOn on getState() leaks into later tests; stub the
// action through setState instead and put the real one back before each test.
const realFetchStats = useDashboardStore.getState().fetchStats;
function stubFetchStats() {
  const fetchStats = vi.fn().mockResolvedValue(undefined);
  useDashboardStore.setState({ fetchStats });

  return fetchStats;
}

beforeEach(() => {
  for (const k of Object.keys(h.handlers)) delete h.handlers[k];
  h.conn.on.mockClear();
  h.conn.onreconnecting.mockClear();
  h.conn.onreconnected.mockClear();
  h.conn.onclose.mockClear();
  h.conn.stop.mockClear().mockResolvedValue(undefined);
  h.conn.start.mockClear().mockResolvedValue(undefined);
  h.conn.state = 'Disconnected';
  useRealtimeStore.setState({ status: 'idle', connection: null, lastEventAt: null });
  useDashboardStore.setState({ stats: null, fetchStats: realFetchStats });
  resetStatsFallbackForTests();
  loader.fail = false;
});

describe('realtime store', () => {
  it('ends disabled, not connecting, when the SignalR chunk fails to load, and can try again', async () => {
    loader.fail = true;

    await useRealtimeStore.getState().connectIfEnabled(true);

    expect(useRealtimeStore.getState().status).toBe('disabled');
    expect(h.conn.start).not.toHaveBeenCalled();

    loader.fail = false;
    await useRealtimeStore.getState().connectIfEnabled(true);

    expect(useRealtimeStore.getState().status).toBe('connected');
  });

  it('marks status disabled without connecting when push is off', async () => {
    await useRealtimeStore.getState().connectIfEnabled(false);

    expect(useRealtimeStore.getState().status).toBe('disabled');
    expect(h.conn.start).not.toHaveBeenCalled();
  });

  it('connects, wires both event channels, and drains on initial connect', async () => {
    const drained: string[] = [];
    const u1 = subscribeRealtime('JobFinalized', () => drained.push('job'));
    const u2 = subscribeRealtime('MessageEnqueued', () => drained.push('msg'));

    await useRealtimeStore.getState().connectIfEnabled(true);

    expect(useRealtimeStore.getState().status).toBe('connected');
    expect(useRealtimeStore.getState().connection).toBe(h.conn);
    expect(h.conn.start).toHaveBeenCalledOnce();
    expect(h.handlers.JobFinalized).toBeTypeOf('function');
    expect(h.handlers.MessageEnqueued).toBeTypeOf('function');
    // Initial-connect drain fires both events so subscribed pages refetch.
    expect(drained).toEqual(['job', 'msg']);

    u1(); u2();
  });

  it('bridges a pushed event: writes the stats payload, bumps lastEventAt, re-emits on the bus', async () => {
    await useRealtimeStore.getState().connectIfEnabled(true);
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-02-02T00:00:00Z'));

    const busHits: string[] = [];
    const u = subscribeRealtime('JobFinalized', () => busHits.push('hit'));
    const payload = { totalSucceeded: 42, totalFailed: 1 } as unknown as DashboardStatistics;

    h.handlers.JobFinalized(payload);

    expect(useDashboardStore.getState().stats).toBe(payload);
    // Versioned when received, so a /status answer to a request sent before it cannot overwrite it.
    expect(statsVersionOf(payload)).toBeDefined();
    expect(useRealtimeStore.getState().lastEventAt).toBe(Date.parse('2026-02-02T00:00:00Z'));
    expect(busHits).toEqual(['hit']);

    u();
    vi.useRealTimers();
  });

  it('a non-stats payload still bumps lastEventAt + emits but does not overwrite stats', async () => {
    await useRealtimeStore.getState().connectIfEnabled(true);
    stubFetchStats();
    useDashboardStore.setState({ stats: { totalSucceeded: 7 } as unknown as DashboardStatistics });

    const busHits: string[] = [];
    const u = subscribeRealtime('MessageEnqueued', () => busHits.push('hit'));

    h.handlers.MessageEnqueued(undefined);

    expect(useDashboardStore.getState().stats).toEqual({ totalSucceeded: 7 });
    expect(busHits).toEqual(['hit']);
    u();
  });

  describe('events without a stats snapshot', () => {
    it('fetch /status themselves, at most once a second, keeping the last event of a burst', async () => {
      await useRealtimeStore.getState().connectIfEnabled(true);
      vi.useFakeTimers();
      try {
        const fetchStats = stubFetchStats();

        h.handlers.JobFinalized(undefined);
        expect(fetchStats).toHaveBeenCalledTimes(1);

        h.handlers.JobFinalized(undefined);
        h.handlers.JobFinalized(undefined);
        expect(fetchStats).toHaveBeenCalledTimes(1);

        vi.advanceTimersByTime(1000);
        expect(fetchStats).toHaveBeenCalledTimes(2);
      } finally {
        vi.useRealTimers();
      }
    });

    it('do not fetch from a hidden tab, and fetch once when it is shown', async () => {
      await useRealtimeStore.getState().connectIfEnabled(true);
      const fetchStats = stubFetchStats();
      setTabVisibility('hidden');
      try {
        h.handlers.JobFinalized(undefined);
        h.handlers.JobFinalized(undefined);
        expect(fetchStats).not.toHaveBeenCalled();
      } finally {
        setTabVisibility('visible');
      }

      expect(fetchStats).toHaveBeenCalledTimes(1);
    });

    it('do not fetch when the event carries a snapshot', async () => {
      await useRealtimeStore.getState().connectIfEnabled(true);
      const fetchStats = stubFetchStats();

      h.handlers.JobFinalized({ totalSucceeded: 1 } as unknown as DashboardStatistics);

      expect(fetchStats).not.toHaveBeenCalled();
    });
  });

  it('falls back to disabled when the connection fails to start', async () => {
    h.conn.start.mockRejectedValueOnce(new Error('handshake failed'));

    await useRealtimeStore.getState().connectIfEnabled(true);

    expect(useRealtimeStore.getState().status).toBe('disabled');
    expect(useRealtimeStore.getState().connection).toBeNull();
  });

  it('disconnect stops a live connection and returns to idle', async () => {
    await useRealtimeStore.getState().connectIfEnabled(true);
    h.conn.state = 'Connected';

    await useRealtimeStore.getState().disconnect();

    expect(h.conn.stop).toHaveBeenCalledOnce();
    expect(useRealtimeStore.getState().status).toBe('idle');
    expect(useRealtimeStore.getState().connection).toBeNull();
  });

  it('reconnect lifecycle callbacks drive status, and reconnected drains missed events', async () => {
    const drained: string[] = [];
    const u1 = subscribeRealtime('JobFinalized', () => drained.push('job'));
    const u2 = subscribeRealtime('MessageEnqueued', () => drained.push('msg'));
    await useRealtimeStore.getState().connectIfEnabled(true);
    drained.length = 0; // discard the initial-connect drain

    const onReconnecting = h.conn.onreconnecting.mock.calls.at(-1)![0] as () => void;
    const onReconnected = h.conn.onreconnected.mock.calls.at(-1)![0] as () => void;
    const onClose = h.conn.onclose.mock.calls.at(-1)![0] as () => void;

    onReconnecting();
    expect(useRealtimeStore.getState().status).toBe('reconnecting');

    onReconnected();
    expect(useRealtimeStore.getState().status).toBe('connected');
    expect(drained).toEqual(['job', 'msg']);

    onClose();
    expect(useRealtimeStore.getState().status).toBe('disabled');
    expect(useRealtimeStore.getState().connection).toBeNull();

    u1(); u2();
  });
});
