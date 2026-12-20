import { describe, it, expect, beforeAll } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import SloPage from './SloPage';

beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

describe('SloPage', () => {
  // text-gray-600 on the dark card is about 2.6:1; the primary token is what the dashboard's other links use
  // and reads at well over 4.5:1 in both themes.
  it('colours the Edit action with the link token, not a fixed grey', async () => {
    render(
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <SloPage />
        </MemoryRouter>
      </QueryClientProvider>,
    );

    const edit = (await screen.findAllByRole('button', { name: 'Edit' }, { timeout: 5000 }))[0];
    expect(edit.className).toContain('text-primary');
    expect(edit.className).not.toMatch(/text-gray-\d/);
  });
});
