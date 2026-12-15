import { describe, it, expect, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import type { AxiosAdapter, AxiosResponse } from 'axios';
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
});
