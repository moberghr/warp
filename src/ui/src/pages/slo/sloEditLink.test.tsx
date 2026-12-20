import { describe, it, expect, beforeAll } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import SloPage from './SloPage';

beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

function renderPage() {
  render(
    <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MemoryRouter>
        <SloPage />
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

// Dark-theme contrast of the row and form actions, on the dark page background (oklch 0.145) and the dark
// dialog (gray-900): a fixed text-gray-600 reads about 2.6:1 and text-red-600 about 4.2:1. The tokens the rest
// of the app uses for these actions reach 4.5:1: primary 15.7, amber-400 11.5, destructive 6.8, muted-foreground 6.8.
describe('SloPage action colours', () => {
  it('uses the link, warning and destructive tokens for the row actions', async () => {
    renderPage();

    const edit = (await screen.findAllByRole('button', { name: 'Edit' }, { timeout: 5000 }))[0];
    expect(edit.className).toContain('text-primary');
    expect(edit.className).not.toMatch(/text-gray-\d/);
    expect(screen.getAllByRole('button', { name: 'Delete' })[0].className).toContain('text-destructive');
    const acks = screen.getAllByRole('button', { name: 'Ack 1h' });
    expect(acks.length).toBeGreaterThan(0);
    for (const ack of acks) {
      expect(ack.className).toContain('dark:text-amber-400');
    }
  });

  it('uses the muted-foreground token for the form Cancel', async () => {
    renderPage();

    fireEvent.click((await screen.findAllByRole('button', { name: 'Edit' }, { timeout: 5000 }))[0]);

    const cancel = await screen.findByRole('button', { name: 'Cancel' });
    expect(cancel.className).toContain('text-muted-foreground');
    expect(cancel.className).not.toMatch(/text-gray-\d/);
  });
});
