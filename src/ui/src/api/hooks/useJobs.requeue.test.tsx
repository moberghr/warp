import { describe, it, expect, afterEach, vi } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import type { AxiosAdapter, AxiosResponse } from 'axios';
import { toast } from 'sonner';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import type { BulkResult } from '@/types';
import { useBulkRequeueJobs, useRequeueFailedJobsByType } from './useJobs';

// The bulk requeues answer with what they requeued and what they skipped (a recurring job's run while another run
// of it is alive stays as it was), and the toast says both.
const answering = (result: BulkResult): AxiosAdapter => (config) =>
  Promise.resolve({ status: 200, statusText: 'OK', headers: {}, config, data: result } as AxiosResponse);

function wrapper({ children }: { children: ReactNode }) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } });

  return <QueryClientProvider client={qc}>{children}</QueryClientProvider>;
}

describe('bulk requeue toasts', () => {
  afterEach(() => {
    api.defaults.adapter = createDemoAdapter(false);
    vi.restoreAllMocks();
  });

  it('warns with both counts when a bulk requeue skipped jobs', async () => {
    const warning = vi.spyOn(toast, 'warning').mockImplementation(() => 0);
    api.defaults.adapter = answering({ succeeded: 1, skipped: 2 });
    const { result } = renderHook(() => useBulkRequeueJobs(), { wrapper });

    result.current.mutate(['a', 'b', 'c']);

    await waitFor(() => expect(warning).toHaveBeenCalledWith('1 requeued, 2 skipped'));
  });

  it('warns when requeueing the failed jobs of a type skipped every one', async () => {
    const warning = vi.spyOn(toast, 'warning').mockImplementation(() => 0);
    api.defaults.adapter = answering({ succeeded: 0, skipped: 1 });
    const { result } = renderHook(() => useRequeueFailedJobsByType(), { wrapper });

    result.current.mutate('SomeJob');

    await waitFor(() => expect(warning).toHaveBeenCalledWith('0 requeued, 1 skipped'));
  });

  it('reports the count as a success when nothing was skipped', async () => {
    const success = vi.spyOn(toast, 'success').mockImplementation(() => 0);
    api.defaults.adapter = answering({ succeeded: 3, skipped: 0 });
    const { result } = renderHook(() => useRequeueFailedJobsByType(), { wrapper });

    result.current.mutate('SomeJob');

    await waitFor(() => expect(success).toHaveBeenCalledWith('3 requeued'));
  });
});
