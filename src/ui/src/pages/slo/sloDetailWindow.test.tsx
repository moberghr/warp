import { describe, it, expect, beforeAll } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import SloDetailPage from './SloDetailPage';

beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

function renderAt(path: string) {
  render(
    <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/slo/:id" element={<SloDetailPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

// The window and the fast-burn window are configured values, so they read in the configured-interval format
// (formatInterval: "6h", "30m"), not the measured-duration one ("6h 0m", "30m 0s").
describe('SloDetailPage windows', () => {
  it('shows the window and the fast-burn window as configured intervals', async () => {
    // Demo objective 3: a 21,600 s window, so the fast-burn window is 21,600 / 12 s = 30 minutes.
    renderAt('/slo/3');

    expect(await screen.findByText('Window: 6h · fast-burn window: 30m', {}, { timeout: 5000 })).toBeTruthy();
  });
});
