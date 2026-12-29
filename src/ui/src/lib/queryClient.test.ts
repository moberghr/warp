import { describe, it, expect } from 'vitest';
import { queryKeys, queryScopes, queryClient } from './queryClient';

describe('queryKeys', () => {
  it('builds stable, structured keys', () => {
    expect(queryKeys.jobs('failed', 0, 20)).toEqual(['jobs', 'failed', 0, 20]);
    expect(queryKeys.failedJobsByType('T', [], 1, 50)).toEqual(['jobs', 'failed', 'by-type', 'T', [], 1, 50]);
    expect(queryKeys.jobsInQueues('enqueued', ['io'], 0, 20)).toEqual(['jobs', 'enqueued', 'in-queues', ['io'], 0, 20]);
    expect(queryKeys.batchJobs('b', 0, 20, 'processing')).toEqual(['batches', 'b', 'jobs', 'processing', 0, 20]);
    expect(queryKeys.trace('x')).toEqual(['trace', 'x']);
  });

  it('defaults optional segments (undefined state → "all", no range → "24h")', () => {
    expect(queryKeys.messages(undefined, 0, 20)).toEqual(['messages', 'all', 0, 20]);
    expect(queryKeys.batches(undefined, 0, 20)).toEqual(['batches', 'all', 0, 20]);
    expect(queryKeys.dashboardStats()).toEqual(['dashboard', 'stats', '24h']);
  });

  it('builds every remaining key with its expected shape', () => {
    expect(queryKeys.dashboardStatus).toEqual(['dashboard', 'status']);
    expect(queryKeys.dashboardStats('7d')).toEqual(['dashboard', 'stats', '7d']);
    expect(queryKeys.statsHistory(48)).toEqual(['stats', 'history', 48]);
    expect(queryKeys.failedJobTypes).toEqual(['jobs-failed-types']);
    expect(queryKeys.job('j')).toEqual(['job', 'j']);
    expect(queryKeys.jobLogs('j')).toEqual(['job', 'j', 'logs']);
    expect(queryKeys.messageJobs('m', 0, 20, 'processing')).toEqual(['messages', 'm', 'jobs', 'processing', 0, 20]);
    expect(queryKeys.messageJobs('m', 0, 20)).toEqual(['messages', 'm', 'jobs', 'all', 0, 20]);
    expect(queryKeys.messageJobCounts('m')).toEqual(['messages', 'm', 'jobs', 'counts']);
    expect(queryKeys.batchJobCounts('b')).toEqual(['batches', 'b', 'jobs', 'counts']);
    expect(queryKeys.recurring(0, 20)).toEqual(['recurring', 0, 20]);
    expect(queryKeys.recurringDetail('nightly')).toEqual(['recurring', 'nightly']);
    expect(queryKeys.recurringJobs('nightly', 0, 20)).toEqual(['recurring', 'nightly', 'jobs', 0, 20]);
    expect(queryKeys.servers).toEqual(['servers']);
    expect(queryKeys.serverDetail('s')).toEqual(['servers', 's']);
    expect(queryKeys.serverTasks('s')).toEqual(['servers', 's', 'tasks']);
    expect(queryKeys.serverLogs('s', 0, 20, 'Heartbeat')).toEqual(['servers', 's', 'logs', 'Heartbeat', 0, 20]);
    expect(queryKeys.serverLogs('s', 0, 20)).toEqual(['servers', 's', 'logs', 'all', 0, 20]);
    expect(queryKeys.workerDetail('w')).toEqual(['workers', 'w']);
    expect(queryKeys.workerLogs('w', 0, 20)).toEqual(['workers', 'w', 'logs', 0, 20]);
    expect(queryKeys.counters).toEqual(['counters']);
    expect(queryKeys.countersHistory(24)).toEqual(['counters', 'history', 24]);
    expect(queryKeys.concurrencyLimits).toEqual(['concurrency-limits']);
    expect(queryKeys.rateLimits).toEqual(['rate-limits']);
    expect(queryKeys.detail('d')).toEqual(['detail', 'd']);
  });

  it('exposes every scope as a single-segment prefix', () => {
    expect(Object.values(queryScopes).every((s) => s.length === 1)).toBe(true);
    expect(queryScopes.workers).toEqual(['workers']);
    expect(queryScopes.recurring).toEqual(['recurring']);
    expect(queryScopes.servers).toEqual(['servers']);
  });
});

describe('queryScopes', () => {
  it('are prefixes of their detailed keys, so prefix invalidation matches every variant', () => {
    const jobsKey = queryKeys.jobs('failed', 3, 50);
    expect(jobsKey.slice(0, queryScopes.jobs.length)).toEqual([...queryScopes.jobs]);

    const batchesKey = queryKeys.batches('processing', 0, 20);
    expect(batchesKey.slice(0, queryScopes.batches.length)).toEqual([...queryScopes.batches]);
  });
});

describe('queryClient retry policy', () => {
  const retry = queryClient.getDefaultOptions().queries!.retry as (n: number, e: unknown) => boolean;

  it('never retries auth/not-found responses', () => {
    for (const status of [401, 403, 404]) {
      expect(retry(0, { response: { status } })).toBe(false);
    }
  });

  it('retries other failures up to 2 attempts', () => {
    expect(retry(0, { response: { status: 500 } })).toBe(true);
    expect(retry(1, {})).toBe(true);
    expect(retry(2, {})).toBe(false);
  });
});

describe('query key spelling', () => {
  it('every query key and invalidation goes through queryKeys or queryScopes', () => {
    // A key spelled by hand drifts from the one an invalidation names: ['slo', id] once sat beside
    // ['slos'], so acknowledging an objective left the list stale. Keys built by metricModel are their
    // own factory (kept in step with C# by MetricChartQueryKeysSyncTests) and are not array literals.
    const sources = import.meta.glob('/src/**/*.{ts,tsx}', { query: '?raw', import: 'default', eager: true }) as Record<string, string>;
    const offenders: string[] = [];

    for (const [path, source] of Object.entries(sources)) {
      if (path.includes('.test.') || path.endsWith('/lib/queryClient.ts')) {
        continue;
      }

      source.split(String.fromCharCode(10)).forEach((line, index) => {
        // A key handed over as a prop (AnnotationPanel's `invalidate`) counts too.
        if (/queryKey\s*(:|=)\s*\[/.test(line) || /invalidate\s*=\s*\{\s*\[/.test(line)) {
          offenders.push(path + ':' + (index + 1));
        }
      });
    }

    expect(Object.keys(sources).length).toBeGreaterThan(50);
    expect(offenders).toEqual([]);
  });

  it('keeps the SLO detail under the list key, so refreshing the list refreshes the detail', () => {
    expect(queryKeys.slo(7).slice(0, 1)).toEqual(queryKeys.slos);
  });

  it('keeps the whole-table aggregates out of the scopes realtime invalidation sweeps', () => {
    for (const key of [queryKeys.failedJobTypes, queryKeys.webhookSummary, queryKeys.webhookHistory('global'), queryKeys.webhookGroups('type')]) {
      expect(key[0]).not.toBe(queryScopes.jobs[0]);
      expect(key[0]).not.toBe(queryScopes.webhooks[0]);
    }
  });
});
