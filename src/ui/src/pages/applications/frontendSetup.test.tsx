import { beforeEach, describe, expect, it } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import api from '@/api/client';
import { ClientAppName } from '@/components/ClientAppName';
import { createDemoAdapter } from '@/demo/adapter';
import { ClientIngestRejection } from '@/types/clientFrontends';
import type { ClientFrontendSetup } from '@/types/clientFrontends';
import ApplicationsPage from './ApplicationsPage';
import { buildSnippet, isValidName } from './frontendModel';

const demo = createDemoAdapter(false);
let setupReads = 0;

// The demo adapter, with the setup replaced.
function serve(setup: Partial<ClientFrontendSetup> = {}, options: { noApps?: boolean } = {}) {
  setupReads = 0;
  api.defaults.adapter = async (config) => {
    const response = await demo(config);
    if (config.url === '/client/setup') {
      setupReads++;

      return { ...response, data: { ...response.data, ...setup } };
    }
    if (config.url === '/applications' && options.noApps) {
      return { ...response, data: [] };
    }

    return response;
  };
}

beforeEach(() => serve());

function renderPage() {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter><ApplicationsPage /></MemoryRouter>
    </QueryClientProvider>,
  );
}

describe('refused client events', () => {
  it('says which origin was refused and why, and shows the line that allows it', async () => {
    renderPage();
    const card = await screen.findByTestId('rejected-frontends');

    expect(card.textContent).toContain('https://beta.shop.example.com: the origin is not allowed');
    expect(card.textContent).toContain('214 requests');
    // One line to add inside the existing callback, where the endpoint is mapped: a second call composes with the first.
    expect(card.textContent).toContain('add o.AllowOrigin("https://beta.shop.example.com"); inside opt.AddClientObservability(o => …) where the endpoint is mapped');
  });

  it('shows no line for another reason, an unknown origin or one allowed since', async () => {
    const row = { count: 1, lastHour: '2026-12-16T12:00:00Z', isAllowedNow: false };
    serve({
      rejections: [
        { ...row, reason: ClientIngestRejection.InvalidName, origin: 'https://a.test' },
        { ...row, reason: ClientIngestRejection.OriginNotAllowed, origin: '{other}' },
        { ...row, reason: ClientIngestRejection.OriginMissing, origin: '{none}' },
        { ...row, reason: ClientIngestRejection.OriginNotAllowed, origin: 'https://b.test', isAllowedNow: true },
      ],
    });
    renderPage();
    const card = await screen.findByTestId('rejected-frontends');

    expect(card.textContent).not.toContain('AllowOrigin(');
    expect(card.textContent).toContain('Other origins');
    expect(card.textContent).toContain('No origin');
    expect(card.textContent).toContain('allowed since');
  });

  it('shows also where no server has an application name', async () => {
    serve({}, { noApps: true });
    renderPage();

    expect(await screen.findByTestId('rejected-frontends')).toBeTruthy();
    expect(await screen.findByText('Add a frontend')).toBeTruthy();
  });
});

describe('the script tag', () => {
  it('works bare, and carries the name once one is typed', async () => {
    renderPage();
    expect((await screen.findByTestId('snippet')).textContent).toBe('<script src="/warp/ingest/client.js"></script>');

    fireEvent.change(screen.getByLabelText('Application name'), { target: { value: ' shop-web ' } });
    expect(screen.getByTestId('snippet').textContent).toBe('<script src="/warp/ingest/client.js" data-app="shop-web"></script>');

    fireEvent.change(screen.getByLabelText('Application name'), { target: { value: 'https://shop' } });
    expect(screen.queryByTestId('snippet')).toBeNull();
    expect(screen.getByRole('alert').textContent).toContain('letters, digits');
  });

  it('is hidden where this process has no ingest endpoint', async () => {
    serve({ ingestPath: null, rejections: [] });
    renderPage();
    await screen.findByRole('link', { name: 'orders-api' });
    await waitFor(() => expect(setupReads).toBeGreaterThan(0));

    expect(screen.queryByText('Add a frontend')).toBeNull();
  });
});

describe('ClientAppName', () => {
  it('shows an unnamed frontend as its host with the port, marked, and a name as it is', () => {
    const { container, rerender } = render(<ClientAppName application="~shop.example.com~8443" />);
    expect(container.textContent).toBe('shop.example.com:8443 Unnamed');

    rerender(<ClientAppName application="shop-web" />);
    expect(container.textContent).toBe('shop-web');
  });
});

describe('frontendModel', () => {
  it('escapes what goes into the script tag', () => {
    expect(buildSnippet('/a"><b>', 'k"')).toBe('<script src="/a&quot;&gt;&lt;b&gt;/client.js" data-app="k&quot;"></script>');
  });

  it('accepts the names the server accepts', () => {
    expect(['a', 'Shop web 2.0', 'shop_web-x', 'a'.repeat(100)].every(isValidName)).toBe(true);
    expect(['', '-a', 'a.', 'a:b', 'a/b', 'ž', 'a'.repeat(101)].some(isValidName)).toBe(false);
  });
});
