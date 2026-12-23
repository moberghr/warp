import { beforeEach, describe, expect, it, vi } from 'vitest';

const { get, post, put, del } = vi.hoisted(() => ({
  get: vi.fn(() => Promise.resolve({ data: {} })),
  post: vi.fn(() => Promise.resolve({ data: {} })),
  put: vi.fn(() => Promise.resolve({ data: {} })),
  del: vi.fn(() => Promise.resolve({ data: {} })),
}));

vi.mock('./client', () => ({ default: { get, post, put, delete: del } }));

import * as warpApi from './index';
import { encodeUrlSafeId } from '@/lib/urlSafeId';

type Method = typeof get;
type Case = [name: string, call: (id: string) => Promise<unknown>, method: Method, path: (id: string) => string];

const e = encodeURIComponent;
const u = encodeUrlSafeId;

// Every exported function that places an id in a path. A new one belongs here.
const cases: Case[] = [
  ['getClientIssueEvents', id => warpApi.getClientIssueEvents('app', id), get, id => `/client/issues/${e(id)}/events`],
  ['getClientEvent', id => warpApi.getClientEvent(id), get, id => `/client/events/${e(id)}`],
  ['getClientSession', id => warpApi.getClientSession(id), get, id => `/client/sessions/${e(id)}`],
  ['getSiblingJobs', id => warpApi.getSiblingJobs(id), get, id => `/jobs/${e(id)}/siblings`],
  ['getChildJobs', id => warpApi.getChildJobs(id), get, id => `/jobs/${e(id)}/children`],
  ['getTraceJobs', id => warpApi.getTraceJobs(id), get, id => `/jobs/${e(id)}/trace`],
  ['getTraceTree', id => warpApi.getTraceTree(id), get, id => `/trace/${e(id)}`],
  ['getTrace', id => warpApi.getTrace(id), get, id => `/traces/${e(id)}`],
  ['getDetail', id => warpApi.getDetail(id), get, id => `/detail/${e(id)}`],
  ['getJobLogs', id => warpApi.getJobLogs(id), get, id => `/jobs/${e(id)}/logs`],
  ['getJobProgress', id => warpApi.getJobProgress(id), get, id => `/jobs/${e(id)}/progress`],
  ['requeueJob', id => warpApi.requeueJob(id), post, id => `/jobs/${e(id)}/requeue`],
  ['deleteJob', id => warpApi.deleteJob(id), post, id => `/jobs/${e(id)}/delete`],
  ['cancelJob', id => warpApi.cancelJob(id), post, id => `/jobs/${e(id)}/cancel`],
  ['getMessageById', id => warpApi.getMessageById(id), get, id => `/messages/${e(id)}`],
  ['getMessageJobCounts', id => warpApi.getMessageJobCounts(id), get, id => `/messages/${e(id)}/jobs/counts`],
  ['getMessageJobs', id => warpApi.getMessageJobs(id), get, id => `/messages/${e(id)}/jobs`],
  ['getRecurringJob', id => warpApi.getRecurringJob(id), get, id => `/recurring/${u(id)}`],
  ['getRecurringJobJobs', id => warpApi.getRecurringJobJobs(id), get, id => `/recurring/${u(id)}/jobs`],
  ['triggerRecurringJob', id => warpApi.triggerRecurringJob(id), post, id => `/recurring/${u(id)}/trigger`],
  ['enableRecurringJob', id => warpApi.enableRecurringJob(id), post, id => `/recurring/${u(id)}/enable`],
  ['disableRecurringJob', id => warpApi.disableRecurringJob(id), post, id => `/recurring/${u(id)}/disable`],
  ['deleteRecurringJob', id => warpApi.deleteRecurringJob(id), del, id => `/recurring/${u(id)}`],
  ['getBatchById', id => warpApi.getBatchById(id), get, id => `/batches/${e(id)}`],
  ['getBatchJobCounts', id => warpApi.getBatchJobCounts(id), get, id => `/batches/${e(id)}/jobs/counts`],
  ['getBatchJobs', id => warpApi.getBatchJobs(id), get, id => `/batches/${e(id)}/jobs`],
  ['cancelBatch', id => warpApi.cancelBatch(id), post, id => `/batches/${e(id)}/cancel`],
  ['getServerById', id => warpApi.getServerById(id), get, id => `/servers/${e(id)}`],
  ['getServerTaskSummaries', id => warpApi.getServerTaskSummaries(id), get, id => `/servers/${e(id)}/tasks`],
  ['getServerLogs', id => warpApi.getServerLogs(id), get, id => `/servers/${e(id)}/logs`],
  ['getWorkerById', id => warpApi.getWorkerById(id), get, id => `/workers/${e(id)}`],
  ['getWorkerJobLogs', id => warpApi.getWorkerJobLogs(id), get, id => `/workers/${e(id)}/logs`],
  ['pauseServer', id => warpApi.pauseServer(id), post, id => `/servers/${e(id)}/pause`],
  ['resumeServer', id => warpApi.resumeServer(id), post, id => `/servers/${e(id)}/resume`],
  ['pauseWorkerGroup', id => warpApi.pauseWorkerGroup(id), post, id => `/groups/${e(id)}/pause`],
  ['resumeWorkerGroup', id => warpApi.resumeWorkerGroup(id), post, id => `/groups/${e(id)}/resume`],
  ['getApplicationDetail', id => warpApi.getApplicationDetail(id), get, id => `/applications/${e(id)}`],
  ['getInstanceDetail', id => warpApi.getInstanceDetail(id, id), get, id => `/applications/${e(id)}/instances/${e(id)}`],
  ['getApplicationJobStats', id => warpApi.getApplicationJobStats(id), get, id => `/applications/${e(id)}/jobstats`],
  ['getApplicationDeploys', id => warpApi.getApplicationDeploys(id), get, id => `/applications/${e(id)}/deploys`],
  ['getConcurrencyLimit', id => warpApi.getConcurrencyLimit(id), get, id => `/concurrency/${e(id)}`],
  ['upsertConcurrencyLimit', id => warpApi.upsertConcurrencyLimit(id, 5), put, id => `/concurrency/${e(id)}`],
  ['deleteConcurrencyLimit', id => warpApi.deleteConcurrencyLimit(id), del, id => `/concurrency/${e(id)}`],
  ['getRateLimit', id => warpApi.getRateLimit(id), get, id => `/ratelimits/${e(id)}`],
  ['upsertRateLimit', id => warpApi.upsertRateLimit(id, 5, 60), put, id => `/ratelimits/${e(id)}`],
  ['deleteRateLimit', id => warpApi.deleteRateLimit(id), del, id => `/ratelimits/${e(id)}`],
  ['getBridgeQueue', id => warpApi.getBridgeQueue(id, 24), get, id => `/bridges/queues/${e(id)}`],
  ['getBridgeReceivedMessages', id => warpApi.getBridgeReceivedMessages(id), get, id => `/bridges/queues/${e(id)}/messages`],
  ['getBridgeSentMessages', id => warpApi.getBridgeSentMessages(id), get, id => `/bridges/queues/${e(id)}/sent`],
  ['getSagaById', id => warpApi.getSagaById(id), get, id => `/sagas/${e(id)}`],
  ['getSagaActivity', id => warpApi.getSagaActivity(id), get, id => `/sagas/${e(id)}/activity`],
  ['forceCompleteSaga', id => warpApi.forceCompleteSaga(id), del, id => `/sagas/${e(id)}`],
  ['getAdapterDetail', id => warpApi.getAdapterDetail(id), get, id => `/adapters/${e(id)}`],
  ['getAdapterCall', id => warpApi.getAdapterCall(id, id), get, id => `/adapters/${e(id)}/calls/${e(id)}`],
  ['getEndpointDetail', id => warpApi.getEndpointDetail(id), get, id => `/endpoints/${e(id)}`],
  ['getEndpointCall', id => warpApi.getEndpointCall(id, id), get, id => `/endpoints/${e(id)}/calls/${e(id)}`],
  ['getWebhookDetail', id => warpApi.getWebhookDetail(id), get, id => `/webhooks/${e(id)}`],
  ['redeliverWebhook', id => warpApi.redeliverWebhook(id), post, id => `/webhooks/${e(id)}/redeliver`],
  ['cancelWebhook', id => warpApi.cancelWebhook(id), post, id => `/webhooks/${e(id)}/cancel`],
  ['getIssue', id => warpApi.getIssue(id), get, id => `/issues/${e(id)}`],
  ['setIssueStatus', id => warpApi.setIssueStatus(id, 2), post, id => `/issues/${e(id)}/status`],
  ['getMetricSeries', id => warpApi.getMetricSeries(id, 'from=1'), get, id => `/metrics/${u(id)}/series?from=1`],
  ['getBackgroundService', id => warpApi.getBackgroundService(id), get, id => `/services/${e(id)}`],
  ['getBackgroundServiceLease', id => warpApi.getBackgroundServiceLease(id), get, id => `/services/${e(id)}/lease`],
  ['getBackgroundServiceLogs', id => warpApi.getBackgroundServiceLogs(id), get, id => `/services/${e(id)}/logs`],
];

// An id from the address bar is one path segment, whatever characters it holds.
describe.each([
  ['a slash', 'a/../b'],
  ['a question mark', 'x?y=1'],
  ['a hash', 'c#d'],
])('an id holding %s', (_, id) => {
  beforeEach(() => {
    for (const method of [get, post, put, del]) {
      method.mockClear();
    }
  });

  it.each(cases)('%s encodes it', async (_name, call, method, path) => {
    await call(id);

    expect(method).toHaveBeenCalledTimes(1);
    expect((method.mock.calls[0] as unknown[])[0]).toBe(path(id));
  });
});
