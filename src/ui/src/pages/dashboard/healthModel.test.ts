import { afterEach, describe, expect, it } from 'vitest';
import { FALLBACK_STALE_MS, resetLivenessForTests, setInstanceStaleGrace } from '@/lib/liveness';
import type { ServerModel } from '@/types';
import type { ApplicationSummaryModel } from '@/types/applications';
import { SloKind, SloState, type SloObjective } from '@/types/slo';
import { reportingSlos, serversWithoutApplication, silentServers, unhealthyApplications, unhealthySlos } from './healthModel';

function slo(id: number, state: SloState, patch: Partial<SloObjective> = {}): SloObjective {
  return {
    id,
    name: `objective-${id}`,
    kind: SloKind.SuccessRate,
    dimension: '*',
    application: null,
    targetValue: 0.99,
    percentile: null,
    windowSeconds: 3600,
    enabled: true,
    evaluated: true,
    attainment: 0.995,
    budgetRemaining: 0.5,
    burnRateShort: 0,
    burnRateLong: 0,
    state,
    acknowledgedUntil: null,
    lastEvaluatedAt: '2026-12-03T12:00:00Z',
    ...patch,
  };
}

function app(name: string, live: number, total: number): ApplicationSummaryModel {
  return {
    name,
    instanceCount: total,
    liveInstanceCount: live,
    totalCpuUsagePercent: null,
    totalMemoryWorkingSetBytes: null,
    versions: [],
    environments: [],
  };
}

const NOW = Date.UTC(2026, 11, 3, 12, 0, 0);

function server(serverName: string, silentForMs: number, pausedAt: string | null = null): ServerModel {
  return {
    id: `id-${serverName}`,
    serverName,
    startedTime: '2026-12-01T00:00:00Z',
    lastHeartbeatTime: new Date(NOW - silentForMs).toISOString(),
    serviceCount: 0,
    cpuUsagePercent: null,
    memoryWorkingSetBytes: null,
    pausedAt,
    workers: [],
  };
}

describe('unhealthySlos', () => {
  it('lists burning and breached objectives only', () => {
    const unhealthy = unhealthySlos([
      slo(1, SloState.Healthy),
      slo(2, SloState.Warning),
      slo(3, SloState.Breaching),
      slo(4, SloState.Acknowledged),
      slo(5, SloState.NoData),
    ]);

    expect(unhealthy.map((x) => x.id).sort()).toEqual([2, 3]);
  });

  it('puts breached ahead of burning, then the least budget left', () => {
    const unhealthy = unhealthySlos([
      slo(1, SloState.Warning, { budgetRemaining: 0.1 }),
      slo(2, SloState.Breaching, { budgetRemaining: -0.2 }),
      slo(3, SloState.Warning, { budgetRemaining: 0.05 }),
      slo(4, SloState.Breaching, { budgetRemaining: -1.4 }),
    ]);

    expect(unhealthy.map((x) => x.id)).toEqual([4, 2, 3, 1]);
  });

  it('ignores a disabled objective whatever state it was left in, as the SLO page does', () => {
    expect(unhealthySlos([slo(1, SloState.Breaching, { enabled: false })])).toEqual([]);
  });

  it('ignores an objective the evaluator has not reached: it has no verdict yet', () => {
    expect(unhealthySlos([slo(1, SloState.Breaching, { evaluated: false })])).toEqual([]);
  });

  it('does not treat an acknowledged breach as something new to look at', () => {
    expect(unhealthySlos([slo(1, SloState.Acknowledged, { budgetRemaining: -3 })])).toEqual([]);
  });

  it('leaves the list it was given untouched', () => {
    const objectives = [slo(1, SloState.Warning), slo(2, SloState.Breaching)];

    unhealthySlos(objectives);

    expect(objectives.map((x) => x.id)).toEqual([1, 2]);
  });
});

describe('reportingSlos', () => {
  it('keeps enabled, evaluated objectives of any state', () => {
    const reporting = reportingSlos([
      slo(1, SloState.NoData),
      slo(2, SloState.Healthy, { enabled: false }),
      slo(3, SloState.Healthy, { evaluated: false }),
      slo(4, SloState.Healthy),
    ]);

    expect(reporting.map((x) => x.id)).toEqual([1, 4]);
  });
});

describe('unhealthyApplications', () => {
  it('lists an application with fewer live instances than instances', () => {
    const unhealthy = unhealthyApplications([app('orders-api', 1, 2), app('checkout-worker', 3, 3)]);

    expect(unhealthy.map((x) => x.name)).toEqual(['orders-api']);
  });

  it('puts a fully dark application ahead of a degraded one, then orders by name', () => {
    const unhealthy = unhealthyApplications([
      app('zeta', 3, 4),
      app('beta', 1, 2),
      app('dark', 0, 2),
      app('alpha', 1, 2),
    ]);

    expect(unhealthy.map((x) => x.name)).toEqual(['dark', 'alpha', 'beta', 'zeta']);
  });

  it('is empty when every instance is live', () => {
    expect(unhealthyApplications([app('a', 1, 1), app('b', 4, 4)])).toEqual([]);
  });
});

describe('silentServers', () => {
  afterEach(() => resetLivenessForTests());

  it('lists a server silent past the grace', () => {
    const silent = silentServers([server('live', 1_000), server('gone', FALLBACK_STALE_MS + 1_000)], NOW);

    expect(silent.map((x) => x.serverName)).toEqual(['gone']);
  });

  it('judges against the threshold the server sent, not the fallback', () => {
    setInstanceStaleGrace(120);

    expect(silentServers([server('slow', 60_000)], NOW)).toEqual([]);
    expect(silentServers([server('gone', 121_000)], NOW).map((x) => x.serverName)).toEqual(['gone']);
  });

  it('leaves out a paused server: it stopped on purpose, and paused outranks stale on every dot', () => {
    const paused = server('paused', FALLBACK_STALE_MS * 10, '2026-12-03T11:00:00Z');

    expect(silentServers([paused], NOW)).toEqual([]);
  });

  it('orders by name', () => {
    const silent = silentServers([server('b', 600_000), server('a', 600_000)], NOW);

    expect(silent.map((x) => x.serverName)).toEqual(['a', 'b']);
  });
});

describe('serversWithoutApplication', () => {
  it('keeps the servers that name no application, the ones the applications roster leaves out', () => {
    const named = { ...server('named', 0), application: 'orders-api' };
    const unnamed = { ...server('unnamed', 0), application: null };
    const older = server('older-backend', 0);

    expect(serversWithoutApplication([named, unnamed, older]).map((x) => x.serverName)).toEqual(['unnamed', 'older-backend']);
  });
});
