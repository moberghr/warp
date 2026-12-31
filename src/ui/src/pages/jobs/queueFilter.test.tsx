import { beforeEach, describe, expect, it } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { Link, MemoryRouter, Routes, Route } from 'react-router-dom';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import JobListPage from './JobListPage';

// The counts behind the queue filter are a GROUP BY over the state, so they are asked for only once it is opened.
let countRequests: string[] = [];

beforeEach(() => {
  countRequests = [];
  const demo = createDemoAdapter(false);
  api.defaults.adapter = (config) => {
    if (config.url?.endsWith('/jobs/queues')) {
      countRequests.push(String(config.params.state));
    }

    return demo(config);
  };
});

function renderAt(path: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[path]}>
        <Link to="/jobs/scheduled">Go to scheduled</Link>
        <Routes>
          <Route path="/jobs/:state" element={<JobListPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

const toggle = () => screen.getByRole('button', { name: 'Filter by queue' });

describe('job list queue filter', () => {
  it('asks for the counts when opened, not before', async () => {
    renderAt('/jobs/failed');
    await screen.findByText(/ total$/);
    expect(countRequests).toEqual([]);

    fireEvent.click(toggle());

    expect(await screen.findByRole('button', { name: /^default \(\d+\)$/ })).toBeTruthy();
    expect(countRequests).toEqual(['failed']);
  });

  it('closes on another state without asking for its counts', async () => {
    renderAt('/jobs/failed');
    await screen.findByText(/ total$/);
    fireEvent.click(toggle());
    await screen.findByRole('button', { name: /^default \(\d+\)$/ });

    fireEvent.click(screen.getByText('Go to scheduled'));

    expect(await screen.findByText('Scheduled Jobs')).toBeTruthy();
    await screen.findByText(/ total$/);
    expect(toggle().getAttribute('aria-expanded')).toBe('false');
    expect(countRequests).toEqual(['failed']);
  });

  it('shows the queues picked in the URL while closed, and takes them off, without asking for counts', async () => {
    renderAt('/jobs/enqueued?queue=high-priority');
    await screen.findByText(/ total$/);

    fireEvent.click(screen.getByRole('button', { name: 'high-priority', pressed: true }));

    expect(screen.queryByRole('button', { name: 'high-priority' })).toBeNull();
    expect(countRequests).toEqual([]);
  });

  it('is not offered on a finished list', async () => {
    renderAt('/jobs/completed');
    await screen.findByText(/ total$/);

    expect(screen.queryByRole('button', { name: 'Filter by queue' })).toBeNull();
  });
});
