import { describe, it, expect, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MemoryRouter, Routes, Route, useNavigate } from 'react-router-dom';
import { servers } from '@/demo/data';
import ServerDetailPage from './ServerDetailPage';

// The page stays mounted when the route moves to another server, so a collection read for one server must
// never show under the next: here server b's log request fails after server a's succeeded.
const getServerLogs = vi.hoisted(() => vi.fn());
vi.mock('@/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api')>()),
  getServerById: (id: string) => Promise.resolve({ ...servers[0], id, serverName: `server-${id}`, workers: [] }),
  getServerTaskSummaries: () => Promise.resolve([]),
  getServerLogs: (...args: unknown[]) => getServerLogs(...args),
}));

function GoToServerB() {
  const navigate = useNavigate();

  return <button onClick={() => navigate('/servers/b')}>go to b</button>;
}

describe('ServerDetailPage', () => {
  it("does not show server a's idle collection under server b when b's log request fails", async () => {
    getServerLogs.mockImplementation((id: string) =>
      id === 'a'
        ? Promise.resolve({
            items: [{
              id: 1,
              taskName: 'IdleCollection',
              status: 'Completed',
              message: 'Heap 580 MB -> 150 MB, committed 600 MB -> 210 MB',
              timestamp: new Date().toISOString(),
              durationMs: 100,
            }],
            totalCount: 1,
            page: 0,
            pageSize: 1,
            pageCount: 1,
          })
        : Promise.reject(new Error('failed')));
    render(
      <MemoryRouter initialEntries={['/servers/a']}>
        <Routes>
          <Route path="/servers/:id" element={<><ServerDetailPage /><GoToServerB /></>} />
        </Routes>
      </MemoryRouter>,
    );
    expect(await screen.findByText('Last idle collection:')).toBeTruthy();

    fireEvent.click(screen.getByText('go to b'));

    expect(await screen.findByText('server-b')).toBeTruthy();
    expect(screen.queryByText('Last idle collection:')).toBeNull();
  });
});
