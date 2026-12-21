import { describe, it, expect, afterEach, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import { AxiosError, type AxiosAdapter, type AxiosResponse } from 'axios';
import { toast } from 'sonner';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import * as data from '@/demo/data';
import { State } from '@/types';
import DetailPage from './DetailPage';

// Which actions the job detail header offers for a job's state. Deleting a job that is already
// Deleted changes nothing on the server, so that state gets Requeue alone.
const demo = createDemoAdapter(false);

afterEach(() => {
  api.defaults.adapter = demo;
  vi.restoreAllMocks();
});

// The demo job, reported in the given state.
function jobIn(state: State): AxiosAdapter {
  return (config) => {
    const response = demo(config);
    if (!/^\/detail\//.test(config.url ?? '')) return response;

    return response.then((r): AxiosResponse => ({ ...r, data: { ...(r.data as object), currentState: state } }));
  };
}

async function renderJob(state: State) {
  api.defaults.adapter = jobIn(state);
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[`/detail/${data.IDS.completedJobWithTrace}`]}>
        <Routes>
          <Route path="/detail/:id" element={<DetailPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
  await screen.findByText('History');
}

const offered = () => ['Requeue', 'Delete', 'Cancel'].filter((name) => screen.queryByRole('button', { name }) !== null);

describe('job detail actions', () => {
  it('offers Requeue and no Delete for a deleted job', async () => {
    await renderJob(State.Deleted);

    expect(offered()).toEqual(['Requeue']);
  });

  it.each([
    ['enqueued', State.Enqueued],
    ['scheduled', State.Scheduled],
    ['completed', State.Completed],
    ['failed', State.Failed],
  ])('offers Requeue and Delete for a job that is %s', async (_, state) => {
    await renderJob(state);

    expect(offered()).toEqual(['Requeue', 'Delete']);
  });

  it('offers Cancel and no Requeue for a running job', async () => {
    await renderJob(State.Processing);

    expect(offered()).toContain('Cancel');
    expect(offered()).not.toContain('Requeue');
  });

  it("shows the server's reason when a requeue is refused because another run of its recurring job is alive", async () => {
    const inProgress = 'A run of this recurring job is still in progress.';
    const error = vi.spyOn(toast, 'error').mockImplementation(() => 0);
    const failed = jobIn(State.Failed);
    await renderJob(State.Failed);
    api.defaults.adapter = (config) => {
      if (config.method === 'post' && /\/requeue$/.test(config.url ?? '')) {
        const response = { status: 409, statusText: 'Conflict', headers: {}, config, data: { status: 409, detail: inProgress } } as AxiosResponse;

        return Promise.reject(new AxiosError('Request failed with status code 409', 'ERR_BAD_REQUEST', config, null, response));
      }

      return failed(config);
    };

    fireEvent.click(screen.getByRole('button', { name: 'Requeue' }));
    fireEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Requeue' }));

    await waitFor(() => expect(error).toHaveBeenCalledWith(inProgress));
  });
});
