import { describe, expect, it } from 'vitest';
import { samePagedList, skeletonRowCount } from './pagedList';

describe('skeletonRowCount', () => {
  it.each<[string, number, number, number | null | undefined, number]>([
    ['a full page when the total is unknown', 0, 20, undefined, 20],
    ['a full page when the total is null', 3, 50, null, 50],
    ['a full page when more than a page is left', 0, 20, 45, 20],
    ['a full page in the middle of the list', 1, 20, 45, 20],
    ['what is left on the last, partial page', 2, 20, 45, 5],
    ['a full page when the last page is exactly full', 1, 20, 40, 20],
    ['the whole list when it is shorter than a page', 0, 20, 3, 3],
    ['one row for an empty list', 0, 20, 0, 1],
    ['one row for a page beyond the end', 7, 20, 45, 1],
    ['one row for a negative total', 0, 20, -4, 1],
    ['the first page for a negative page', -2, 20, 45, 20],
    ['the first page for a page that is not a number', Number.NaN, 20, 45, 20],
    ['a full page for a total that is not a number', 0, 20, Number.NaN, 20],
    ['one row for a page size below one', 0, 0, undefined, 1],
    ['one row for a page size that is not a number', 0, Number.NaN, 45, 1],
    ['whole rows for a fractional total', 0, 20, 2.9, 2],
  ])('gives %s', (_, page, pageSize, totalCount, expected) => {
    expect(skeletonRowCount(page, pageSize, totalCount)).toBe(expected);
  });

  it('never leaves the range of one row to one page', () => {
    for (const pageSize of [1, 10, 20, 100]) {
      for (const page of [0, 1, 5, 1000]) {
        for (const total of [undefined, 0, 1, 19, 20, 21, 2000, 1e9]) {
          const rows = skeletonRowCount(page, pageSize, total);

          expect(rows).toBeGreaterThanOrEqual(1);
          expect(rows).toBeLessThanOrEqual(pageSize);
        }
      }
    }
  });
});

describe('samePagedList', () => {
  it('is the same list when only the page or the page size differs', () => {
    expect(samePagedList(['jobs', 'completed', 0, 20], ['jobs', 'completed', 1, 20])).toBe(true);
    expect(samePagedList(['jobs', 'completed', 3, 20], ['jobs', 'completed', 0, 50])).toBe(true);
    expect(samePagedList(['recurring', 0, 20], ['recurring', 1, 20])).toBe(true);
  });

  it('is another list when the state or a filter differs', () => {
    expect(samePagedList(['jobs', 'completed', 0, 20], ['jobs', 'failed', 0, 20])).toBe(false);
    expect(samePagedList(['jobs', 'failed', 'by-type', 'A', 0, 20], ['jobs', 'failed', 'by-type', 'B', 0, 20])).toBe(false);
  });

  it('tells the failed list from the failed list narrowed to a type', () => {
    expect(samePagedList(['jobs', 'failed', 2, 20], ['jobs', 'failed', 'by-type', 'A', 0, 20])).toBe(false);
    expect(samePagedList(['jobs', 'failed', 'by-type', 'A', 0, 20], ['jobs', 'failed', 0, 20])).toBe(false);
  });

  it('compares object parts by value, whatever their property order', () => {
    const previous = ['jobsByType', 'T', null, { from: 'a', to: 'b' }, 0, 20];

    expect(samePagedList(previous, ['jobsByType', 'T', null, { to: 'b', from: 'a' }, 1, 20])).toBe(true);
    expect(samePagedList(previous, ['jobsByType', 'T', null, { from: 'a', to: 'c' }, 1, 20])).toBe(false);
    expect(samePagedList(previous, ['jobsByType', 'T', null, null, 1, 20])).toBe(false);
  });

  it('has nothing to keep without a previous query', () => {
    expect(samePagedList(undefined, ['jobs', 'completed', 0, 20])).toBe(false);
    expect(samePagedList([], [])).toBe(false);
  });
});
