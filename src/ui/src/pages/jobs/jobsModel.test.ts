import { describe, expect, it } from 'vitest';
import {
  DEFAULT_JOB_LIST_PARAMS,
  expectedJobListTotal,
  parseJobListParams,
  parseMetricsDimension,
  writeJobListParams,
  writeMetricsDimension,
  type JobListParams,
  type JobStateCounts,
} from './jobsModel';

const write = (list: JobListParams) => writeJobListParams(new URLSearchParams(), list);

describe('jobs list URL parameters', () => {
  it.each<[JobListParams, string]>([
    [{ page: 3, type: null }, 'page=3'],
    [{ page: 0, type: 'Acme.SendInvoice' }, 'type=Acme.SendInvoice'],
    [{ page: 2, type: 'Acme.Orders+Ship, Acme' }, 'type=Acme.Orders%2BShip%2C+Acme&page=2'],
  ])('round-trips %j', (list, query) => {
    expect(write(list).toString()).toBe(query);
    expect(parseJobListParams(write(list))).toEqual(list);
  });

  it('leaves the defaults out of the URL and lists every key it writes', () => {
    expect(write(DEFAULT_JOB_LIST_PARAMS).toString()).toBe('');
    expect(parseJobListParams(new URLSearchParams())).toEqual(DEFAULT_JOB_LIST_PARAMS);
    expect(new Set(write({ page: 1, type: 'T' }).keys())).toEqual(new Set(['page', 'type']));
  });

  it('keeps other parameters', () => {
    expect(writeJobListParams(new URLSearchParams('x=1&page=9'), { page: 0, type: 'T' }).toString()).toBe('x=1&type=T');
  });

  it.each(['page=abc', 'page=-2', 'page=1.5', 'page=', 'type=', 'type=%20%20'])('ignores the invalid %s and reads the default', (query) => {
    expect(parseJobListParams(new URLSearchParams(query))).toEqual(DEFAULT_JOB_LIST_PARAMS);
  });
});

describe('jobs-by-type metrics dimension', () => {
  it('round-trips the handler dimension and leaves the type default out', () => {
    expect(writeMetricsDimension(new URLSearchParams('page=2'), 'handler').toString()).toBe('page=2&metrics=handler');
    expect(parseMetricsDimension(writeMetricsDimension(new URLSearchParams(), 'handler'))).toBe('handler');
    expect(writeMetricsDimension(new URLSearchParams('metrics=handler'), 'type').toString()).toBe('');
    expect(parseMetricsDimension(new URLSearchParams())).toBe('type');
  });

  it('reads an unknown dimension as the default', () => {
    expect(parseMetricsDimension(new URLSearchParams('metrics=queue'))).toBe('type');
  });

  it('lists its keys', () => {
    expect(new Set([...writeMetricsDimension(new URLSearchParams('page=1'), 'handler').keys()])).toEqual(new Set(['page', 'metrics']));
  });
});

describe('expected job list total', () => {
  const counts: JobStateCounts = { created: 1, scheduled: 2, processing: 3, completed: 4, failed: 5, awaiting: 6, deleted: 7 };
  const types = [{ type: 'Acme.A', count: 9 }, { type: 'Acme.B', count: 0 }];

  it.each([
    ['enqueued', 1],
    ['scheduled', 2],
    ['processing', 3],
    ['completed', 4],
    ['failed', 5],
    ['awaiting', 6],
    ['deleted', 7],
  ])('reads the %s list from the dashboard count of that state', (state, expected) => {
    expect(expectedJobListTotal(state, null, counts, undefined)).toBe(expected);
  });

  it('has none for Retrying, which is a filter and not a state, nor for an unknown state', () => {
    expect(expectedJobListTotal('retrying', null, counts, types)).toBeUndefined();
    expect(expectedJobListTotal('bogus', null, counts, types)).toBeUndefined();
  });

  it('has none before the dashboard statistics have loaded', () => {
    expect(expectedJobListTotal('completed', null, null, types)).toBeUndefined();
    expect(expectedJobListTotal('completed', null, undefined, undefined)).toBeUndefined();
  });

  it('reads the failed list under a type filter from that type, zero included', () => {
    expect(expectedJobListTotal('failed', 'Acme.A', counts, types)).toBe(9);
    expect(expectedJobListTotal('failed', 'Acme.B', counts, types)).toBe(0);
  });

  it('has none for a type the counts do not list, or before they have loaded', () => {
    expect(expectedJobListTotal('failed', 'Acme.C', counts, types)).toBeUndefined();
    expect(expectedJobListTotal('failed', 'Acme.A', counts, undefined)).toBeUndefined();
  });

  it('ignores a type on any other state, as the list does', () => {
    expect(expectedJobListTotal('completed', 'Acme.A', counts, types)).toBe(4);
  });
});
