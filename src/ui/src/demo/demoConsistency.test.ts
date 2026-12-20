import { describe, it, expect, beforeAll } from 'vitest';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { State } from '@/types';
import type { DashboardStatistics, JobModel, PagedList } from '@/types';

// The demo must agree with itself: the count a list reports is the number of rows it can page through, and the
// sidebar count of a state is that list's total.
beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

async function allPages(url: string, params: Record<string, unknown> = {}) {
  const first = (await api.get<PagedList<JobModel>>(url, { params: { ...params, page: 0, pageSize: 20 } })).data;
  const rows = [...first.items];
  for (let page = 1; page < first.pageCount; page++) {
    rows.push(...(await api.get<PagedList<JobModel>>(url, { params: { ...params, page, pageSize: 20 } })).data.items);
  }

  return { total: first.totalCount, rows };
}

describe('demo data', () => {
  it.each([
    ['/jobs/enqueued', 'pending', State.Enqueued],
    ['/jobs/scheduled', 'scheduled', State.Scheduled],
    ['/jobs/processing', 'processing', State.Processing],
    ['/jobs/completed', 'completed', State.Completed],
    ['/jobs/failed', 'failed', State.Failed],
    ['/jobs/awaiting', 'awaiting', State.Awaiting],
    ['/jobs/deleted', 'deleted', State.Deleted],
  ] as const)('%s reports the rows it pages through, in its own state, and the sidebar agrees', async (url, stat, state) => {
    const stats = (await api.get<DashboardStatistics>('/status')).data;
    const { total, rows } = await allPages(url);

    expect(rows).toHaveLength(total);
    expect(stats[stat]).toBe(total);
    expect(rows.every((r) => r.currentState === state)).toBe(true);
  });

  it.each(['batches', 'messages'])('%s child counts match the child rows in each state', async (kind) => {
    const id = kind === 'batches' ? 'b' : 'm';
    const counts = (await api.get<Record<string, number>>(`/${kind}/${id}/jobs/counts`)).data;

    for (const [slug, count] of Object.entries(counts)) {
      const { total, rows } = await allPages(`/${kind}/${id}/jobs`, { state: slug });
      expect([slug, rows.length, total]).toEqual([slug, count, count]);
    }
  });
});
