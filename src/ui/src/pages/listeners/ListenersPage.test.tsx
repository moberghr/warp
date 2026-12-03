import { describe, it, expect, beforeAll } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { NAV_GROUPS } from '@/layouts/navModel';
import ListenersPage from './ListenersPage';

beforeAll(() => {
  api.defaults.adapter = createDemoAdapter(false);
});

function renderPage() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter>
        <ListenersPage />
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('listeners page', () => {
  it('shows each listener with its kind, queue name, state and counts', async () => {
    renderPage();

    expect(await screen.findByText('sqs:order-events')).toBeTruthy();
    expect(screen.getByText('SQS · order-events')).toBeTruthy();
    expect(screen.getByText('SQS · partner-payments.fifo')).toBeTruthy();
    expect(screen.getAllByTestId('listener-state').map((x) => x.textContent)).toEqual(['running', 'failing']);
    expect(screen.getByText('18,342')).toBeTruthy();
    expect(screen.getByText('7')).toBeTruthy();
  });

  it('is gated on the bridges addon flag in the nav', () => {
    const item = NAV_GROUPS.flatMap((x) => x.items).find((x) => x.to === '/listeners');

    expect(item?.addon).toBe('bridges');
    expect(item?.page).toBe('listeners');
  });
});
