import { StrictMode } from 'react';
import { describe, it, expect, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import { ServiceScope, BackgroundServiceLogSource, LogLevel } from '@/types/backgroundServices';
import type { BackgroundServiceDetail, BackgroundServiceLogDto } from '@/types/backgroundServices';
import BackgroundServiceDetailPage from './Detail';

const log = (id: number): BackgroundServiceLogDto => ({
  id,
  serverId: 'srv-1',
  serverName: 'server-1',
  serviceName: 'Mailer',
  timestamp: new Date(Date.UTC(2026, 0, 1, 0, 0, id)).toISOString(),
  level: LogLevel.Information,
  source: BackgroundServiceLogSource.User,
  message: `log message ${id}`,
  exceptionType: null,
  exceptionMessage: null,
});

const detail = {
  name: 'Mailer',
  declaredScope: ServiceScope.PerServer,
  firstSeenAt: new Date().toISOString(),
  lastSeenAt: new Date().toISOString(),
  instances: [],
} as unknown as BackgroundServiceDetail;

vi.mock('@/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api')>()),
  getBackgroundService: () => Promise.resolve(detail),
  getBackgroundServiceLease: () => Promise.resolve(null),
  // Every initial read (no fromId) returns the same tail, as the server would for two overlapping reads
  getBackgroundServiceLogs: () => Promise.resolve([log(2), log(1)]),
}));

describe('BackgroundServiceDetail logs', () => {
  it('shows each log row once when two initial reads overlap', async () => {
    const consoleError = vi.spyOn(console, 'error').mockImplementation(() => {});
    // StrictMode runs the mount effect twice, so two initial log reads are out at once
    render(
      <StrictMode>
        <MemoryRouter initialEntries={['/services/Mailer']}>
          <Routes>
            <Route path="/services/:name" element={<BackgroundServiceDetailPage />} />
          </Routes>
        </MemoryRouter>
      </StrictMode>,
    );

    expect(await screen.findByText('log message 2')).toBeTruthy();
    await new Promise(resolve => setTimeout(resolve, 0));

    expect(screen.getAllByText('log message 2')).toHaveLength(1);
    expect(screen.getAllByText('log message 1')).toHaveLength(1);
    expect(consoleError.mock.calls.some(c => String(c[0]).includes('same key'))).toBe(false);
    consoleError.mockRestore();
  });

  // lastSeenAt is written only when an instance registers (BackgroundServiceStateService), never by a heartbeat,
  // so the label says what it is rather than reading as liveness next to the instances' heartbeats.
  it('labels the definition time as the last registration', async () => {
    render(
      <MemoryRouter initialEntries={['/services/Mailer']}>
        <Routes>
          <Route path="/services/:name" element={<BackgroundServiceDetailPage />} />
        </Routes>
      </MemoryRouter>,
    );

    expect(await screen.findByText('Last registered:')).toBeTruthy();
    expect(screen.queryByText('Last seen:')).toBeNull();
  });
});
