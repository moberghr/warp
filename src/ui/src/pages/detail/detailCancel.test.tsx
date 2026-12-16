import { describe, it, expect, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import type { AxiosAdapter } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import * as data from '@/demo/data';
import DetailPage from './DetailPage';

// Cancel and Delete are two requests on a running job: both stop the handler, a cancel leaves the job
// Failed (and not retried) and a delete leaves it Deleted. Cancel used to call the delete endpoint.
const demo = createDemoAdapter(false);

afterEach(() => {
  api.defaults.adapter = demo;
});

function recordingPosts() {
  const posts: string[] = [];
  const adapter: AxiosAdapter = (config) => {
    if ((config.method ?? 'get').toLowerCase() === 'post') {
      posts.push(config.url ?? '');
    }

    return demo(config);
  };

  return { posts, adapter };
}

async function renderRunningJob(adapter: AxiosAdapter) {
  api.defaults.adapter = adapter;
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[`/detail/${data.IDS.processingJob}`]}>
        <Routes>
          <Route path="/detail/:id" element={<DetailPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
  await screen.findByText('History');
}

describe('running job actions', () => {
  it('offers Cancel and Delete, and no Requeue', async () => {
    await renderRunningJob(demo);

    expect(screen.queryByRole('button', { name: 'Cancel' })).not.toBeNull();
    expect(screen.queryByRole('button', { name: 'Delete' })).not.toBeNull();
    expect(screen.queryByRole('button', { name: 'Requeue' })).toBeNull();
  });

  it('sends a confirmed Cancel to the cancel endpoint, not the delete one', async () => {
    const { posts, adapter } = recordingPosts();
    await renderRunningJob(adapter);

    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    expect(await screen.findByText(/marked Failed and is not retried/)).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: 'Cancel job' }));

    await waitFor(() => expect(posts).toEqual([`/jobs/${data.IDS.processingJob}/cancel`]));
  });

  it('sends a confirmed Delete to the delete endpoint', async () => {
    const { posts, adapter } = recordingPosts();
    await renderRunningJob(adapter);

    fireEvent.click(screen.getByRole('button', { name: 'Delete' }));
    expect(await screen.findByText(/the job is then Deleted/)).toBeTruthy();
    // The header button and the dialog's confirm button share the name; the dialog's is the last one.
    const deletes = screen.getAllByRole('button', { name: 'Delete' });
    fireEvent.click(deletes[deletes.length - 1]);

    await waitFor(() => expect(posts).toEqual([`/jobs/${data.IDS.processingJob}/delete`]));
  });
});
