import { afterEach, describe, expect, it, vi } from 'vitest';
import { AxiosError, CanceledError, type InternalAxiosRequestConfig } from 'axios';
import api, { WARP_REQUEST_HEADER } from './client';
import { reloadGuard } from './reauth';

const originalAdapter = api.defaults.adapter;

afterEach(() => {
  api.defaults.adapter = originalAdapter;
  vi.restoreAllMocks();
});

describe('api client', () => {
  // The server rejects state-changing calls that lack this header (its CSRF guard), so every request must send it.
  it('sends the Warp request header on every request', () => {
    expect(api.defaults.headers[WARP_REQUEST_HEADER]).toBe('1');
  });

  // A request the page cancelled (React Query aborts the fetch of a list page the table left) has no response,
  // like one a dead session's redirect broke. It must not be read as one: that reloads the page.
  it('does not reload the page for a request the page cancelled', async () => {
    const claim = vi.spyOn(reloadGuard, 'tryClaim').mockReturnValue(false);
    api.defaults.adapter = (config: InternalAxiosRequestConfig) => Promise.reject(new CanceledError(undefined, undefined, config));

    await expect(api.get('/jobs/enqueued')).rejects.toBeInstanceOf(CanceledError);

    expect(claim).not.toHaveBeenCalled();
  });

  it('still treats a request that got no response as a reason to reload', async () => {
    const claim = vi.spyOn(reloadGuard, 'tryClaim').mockReturnValue(false);
    api.defaults.adapter = (config: InternalAxiosRequestConfig) => Promise.reject(new AxiosError('Network Error', 'ERR_NETWORK', config));

    await expect(api.get('/jobs/enqueued')).rejects.toBeInstanceOf(AxiosError);

    expect(claim).toHaveBeenCalledOnce();
  });
});
