import { describe, expect, it } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import type { UnhandledJobType } from '@/types';
import { UnhandledJobTypesLine } from './UnhandledJobTypesLine';

// The dashboard line for job types a server found unfinished jobs of at its start and cannot run (#558).
function renderLine(types: UnhandledJobType[] | undefined) {
  return render(
    <MemoryRouter>
      <UnhandledJobTypesLine types={types} />
    </MemoryRouter>,
  );
}

describe('UnhandledJobTypesLine', () => {
  it('shows nothing when every type is handled or the server is older', () => {
    renderLine([]);
    renderLine(undefined);

    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('names each server that cannot run the type, with its count and when it took it, and links the type to its jobs', () => {
    renderLine([
      {
        name: 'Shop.Orders.SendInvoice',
        problem: 'type-not-found',
        servers: [{ server: 'web-2', version: '2.0.0', checkedAt: '2026-12-21T10:02:00Z', jobs: 5000, jobsAtLeast: true }],
      },
      {
        name: 'Shop.Orders.InvoiceSentHandler',
        problem: 'handler-not-found',
        servers: [{ server: 'web-3', version: null, checkedAt: '2026-12-21T10:03:00Z', jobs: 1 }],
      },
    ]);

    const alert = screen.getByRole('alert');
    expect(alert.textContent).toContain('2 job types have unfinished jobs a server cannot run');
    const items = within(alert).getAllByRole('listitem');
    expect(items[0].textContent).toContain('type not found (renamed or removed?): not handled by server web-2 2.0.0 (at least 5,000 jobs when it started');
    expect(within(items[0]).getByRole('link').getAttribute('href')).toBe('/jobs/by-type/Shop.Orders.SendInvoice');
    expect(items[1].textContent).toContain('handler class not found (renamed or removed?): not handled by server web-3 (1 job when it started');
    expect(within(items[1]).queryByRole('link')).toBeNull();
  });

  it('gives a message type and a cut name no link, since the jobs list cannot find them', () => {
    renderLine([
      {
        name: 'Shop.Orders.OrderPlaced',
        kind: 'message',
        problem: 'no-handler',
        servers: [{ server: 'web-2', version: null, checkedAt: '2026-12-21T10:02:00Z', jobs: 2 }],
      },
      {
        name: 'Shop.Orders.VeryLong~0A1B2C3D',
        nameCut: true,
        problem: 'type-not-found',
        servers: [{ server: 'web-2', version: null, checkedAt: '2026-12-21T10:02:00Z', jobs: 1 }],
      },
    ]);

    const items = within(screen.getByRole('alert')).getAllByRole('listitem');
    expect(items[0].textContent).toContain('OrderPlaced (message)');
    expect(within(items[0]).queryByRole('link')).toBeNull();
    expect(within(items[1]).queryByRole('link')).toBeNull();
  });
});
