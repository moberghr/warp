import { describe, it, expect, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import { servers } from '@/demo/data';
import ServerDetailPage from './ServerDetailPage';

const pauseWorkerGroup = vi.hoisted(() => vi.fn(() => Promise.resolve()));
vi.mock('@/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api')>()),
  getServerById: (id: string) => Promise.resolve({ ...servers[0], id, pausedAt: null }),
  getServerTaskSummaries: () => Promise.resolve([{
    taskName: 'ExpirationCleanup',
    lastStatus: null,
    lastMessage: null,
    lastRun: null,
    lastDurationMs: null,
    intervalSeconds: 300,
  }]),
  getServerLogs: () => Promise.resolve({ items: [], totalCount: 0, page: 0, pageSize: 10, pageCount: 0 }),
  pauseWorkerGroup: (...args: unknown[]) => pauseWorkerGroup(...(args as [])),
}));

function renderPage() {
  return render(
    <MemoryRouter initialEntries={['/servers/a']}>
      <Routes>
        <Route path="/servers/:id" element={<ServerDetailPage />} />
      </Routes>
    </MemoryRouter>,
  );
}

describe('ServerDetailPage rows', () => {
  it('keeps the pause action out of the worker-group toggle, each with its own button', async () => {
    renderPage();
    const pause = (await screen.findAllByRole('button', { name: 'Pause group' }))[0];

    // A button inside a button is invalid HTML and React warns about it
    expect(pause.parentElement?.closest('button')).toBeNull();

    const toggle = screen.getAllByRole('button', { expanded: false }).find(b => b.textContent?.includes('workers'))!;
    fireEvent.click(pause);
    await waitFor(() => expect(pauseWorkerGroup).toHaveBeenCalled());
    expect(toggle.getAttribute('aria-expanded')).toBe('false');

    fireEvent.click(toggle);
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
  });

  it('shows a server task interval in the configured-interval format', async () => {
    renderPage();

    expect(await screen.findByText('every 5m')).toBeTruthy();
  });

  // A worker group's polling interval is configured (1000 ms in the demo data), not measured: "1s", not "1.0s".
  it('shows a worker group polling interval in the configured-interval format', async () => {
    renderPage();

    expect((await screen.findAllByText('Polling: 1s')).length).toBeGreaterThan(0);
  });
});
