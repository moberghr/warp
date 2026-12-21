import { describe, it, expect, afterEach, vi } from 'vitest';
import type { AxiosAdapter, InternalAxiosRequestConfig } from 'axios';
import api from '@/api/client';
import * as apiFunctions from '@/api';
import * as backgroundServiceFunctions from '@/api/backgroundServices';
import { createDemoAdapter, DEMO_UNHANDLED_HEADER } from './adapter';

// The demo adapter is a hand-kept copy of the API's routes. Every function in api/ is called against it here, and
// a GET no demo route answers fails the test: before, it got `{}` and the page broke only in the demo build (a
// chart reading `{}` as an array threw). Mutations all succeed in the demo, so only reads are checked.
const demo = createDemoAdapter(false);

afterEach(() => {
  api.defaults.adapter = demo;
  vi.restoreAllMocks();
});

// One plausible value for any parameter: a numeric string serves as an id or name in a path and as a page or
// page size, and reads as an empty filter where an object is expected.
const ARGS = ['1', '1', '1', '1', '1', '1'];

describe('demo adapter', () => {
  it('answers every GET the API functions send', async () => {
    vi.spyOn(console, 'warn').mockImplementation(() => {});
    const unhandled: string[] = [];
    const recording: AxiosAdapter = (config: InternalAxiosRequestConfig) => demo(config).then((response) => {
      if ((config.method ?? 'get').toLowerCase() === 'get' && response.headers[DEMO_UNHANDLED_HEADER]) {
        unhandled.push(`${current}: ${config.url ?? ''}`);
      }

      return response;
    });
    api.defaults.adapter = recording;

    const functions = { ...apiFunctions, ...backgroundServiceFunctions } as Record<string, unknown>;
    let called = 0;
    let current = '';
    for (const [name, fn] of Object.entries(functions)) {
      if (typeof fn !== 'function') {
        continue;
      }

      current = name;
      try {
        await (fn as (...args: unknown[]) => Promise<unknown>)(...ARGS);
      } catch {
        // A function may reject on the demo's shape for a bogus id; only an unanswered route is a failure here.
      }

      called++;
    }

    expect(called).toBeGreaterThan(100);
    expect(unhandled).toEqual([]);
  });

  it('answers the bulk requeues with a BulkResult, requeueing the failed jobs of a type included', async () => {
    api.defaults.adapter = demo;

    expect(await apiFunctions.requeueFailedJobsByType('SomeJob')).toEqual({ succeeded: 5, skipped: 0 });
    expect(await apiFunctions.bulkRequeueJobs(['a'])).toEqual({ succeeded: 5, skipped: 0 });
  });
});
