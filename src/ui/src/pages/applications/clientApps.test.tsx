import { beforeEach, describe, expect, it } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import type { InternalAxiosRequestConfig } from 'axios';
import api from '@/api/client';
import { createDemoAdapter } from '@/demo/adapter';
import { demoClientApps } from '@/demo/data/clientApps';
import { encodeAppId } from '@/types/applications';
import type { ClientApps } from '@/types/clientApps';
import ApplicationDetailPage from './ApplicationDetailPage';
import ApplicationsPage from './ApplicationsPage';
import { buildSnippet, parseOrigins } from './clientAppModel';

const demo = createDemoAdapter(false);
let requests: InternalAxiosRequestConfig[] = [];

// The demo adapter, with the managed apps replaced and some requests refused.
function serve(apps?: Partial<ClientApps>, options: { client?: boolean; refuse?: { url: string; status: number; error: string } } = {}) {
  requests = [];
  api.defaults.adapter = async (config) => {
    requests.push(config);
    const { refuse } = options;
    if (refuse && config.url === refuse.url && config.method !== 'get') {
      return Promise.reject({ response: { status: refuse.status, data: { error: refuse.error }, headers: {}, config } });
    }
    const response = await demo(config);
    if (config.url === '/client/apps' && config.method === 'get') {
      return { ...response, data: { ...response.data, ...apps } };
    }
    if (config.url === '/addons' && options.client === false) {
      return { ...response, data: { ...response.data, client: false } };
    }

    return response;
  };
}

beforeEach(() => serve());

function renderAt(path: string) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return render(
    <QueryClientProvider client={qc}>
      <MemoryRouter initialEntries={[path]}>
        <Routes>
          <Route path="/applications" element={<ApplicationsPage />} />
          <Route path="/applications/:id" element={<ApplicationDetailPage />} />
        </Routes>
      </MemoryRouter>
    </QueryClientProvider>,
  );
}

const detail = (name: string) => `/applications/${encodeAppId(name)}`;
const writes = () => requests.filter((x) => x.method !== 'get').map((x) => `${x.method} ${x.url}`);
const spa = demoClientApps.apps[1];

describe('creating a frontend app', () => {
  it('sends the name, origins and the confirmed ingest URL, then opens its page', async () => {
    renderAt('/applications');
    fireEvent.click(await screen.findByRole('button', { name: 'New frontend app' }));
    const dialog = screen.getByRole('dialog');
    // Suggested from this dashboard's address, for the operator to check.
    expect((within(dialog).getByPlaceholderText('https://api.example.com/warp/ingest') as HTMLInputElement).value)
      .toBe(`${window.location.origin}/warp/ingest`);

    fireEvent.change(within(dialog).getByPlaceholderText('shop-web'), { target: { value: ' shop-admin ' } });
    fireEvent.change(within(dialog).getByPlaceholderText('https://shop.example.com'), { target: { value: 'https://a.test\n\nhttps://b.test' } });
    fireEvent.change(within(dialog).getByPlaceholderText('https://api.example.com/warp/ingest'), { target: { value: 'https://api.test/warp/ingest' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Create' }));

    expect(await screen.findByText('Frontend setup')).toBeTruthy();
    const create = requests.find((x) => x.method === 'post');
    expect(JSON.parse(create!.data)).toEqual({ name: 'shop-admin', allowedOrigins: ['https://a.test', 'https://b.test'], ingestUrl: 'https://api.test/warp/ingest' });
  });

  it('suggests no ingest URL when the dashboard process has no ingest endpoint', async () => {
    serve({ suggestedIngestPath: null });
    renderAt('/applications');
    fireEvent.click(await screen.findByRole('button', { name: 'New frontend app' }));

    expect((screen.getByPlaceholderText('https://api.example.com/warp/ingest') as HTMLInputElement).value).toBe('');
  });

  it("shows the server's reason and stays open when the name is taken", async () => {
    serve(undefined, { refuse: { url: '/client/apps', status: 409, error: "A frontend application named 'x' already exists." } });
    renderAt('/applications');
    fireEvent.click(await screen.findByRole('button', { name: 'New frontend app' }));
    fireEvent.change(screen.getByPlaceholderText('shop-web'), { target: { value: 'x' } });
    fireEvent.click(screen.getByRole('button', { name: 'Create' }));

    expect((await screen.findByRole('alert')).textContent).toContain('already exists');
    expect(screen.getByRole('dialog')).toBeTruthy();
  });

  it('is not offered where nothing records client events and no app exists', async () => {
    serve({ apps: [] }, { client: false });
    renderAt('/applications');
    await waitFor(() => expect(requests.some((x) => x.url === '/addons')).toBe(true));
    await screen.findByRole('link', { name: 'orders-api' });

    expect(screen.queryByRole('button', { name: 'New frontend app' })).toBeNull();
  });
});

describe('the frontend setup section', () => {
  it('shows the page of an app that has sent nothing yet, with its script tag', async () => {
    renderAt(detail('shop-admin'));

    const snippet = await screen.findByTestId('snippet');
    expect(snippet.textContent).toBe(
      '<script src="https://api.shop.example.com/warp/ingest/client.js"\n        data-key="warp_pk_5b1f0a9c3de2476f8a10c4e7d92b6f31"></script>',
    );
    expect(screen.getByText(/public, not secrets/)).toBeTruthy();
    expect(screen.getByText('Never')).toBeTruthy();
  });

  it('puts an enabled key in the script tag, never a disabled one', async () => {
    serve({ apps: [{ ...spa, keys: [...spa.keys].reverse() }] });
    renderAt(detail(spa.name));

    const disabled = spa.keys.find((x) => x.disabledAt)!;
    const snippet = await screen.findByTestId('snippet');
    expect(snippet.textContent).not.toContain(disabled.key);
    expect(screen.getByText(disabled.key)).toBeTruthy();
  });

  it('asks for the ingest URL instead of guessing one', async () => {
    serve({ apps: [{ ...spa, ingestUrl: null }] });
    renderAt(detail(spa.name));

    expect(await screen.findByText(/Set the ingest URL below/)).toBeTruthy();
    expect(screen.queryByTestId('snippet')).toBeNull();
  });

  it('disables a key only after the confirmation', async () => {
    renderAt(detail(spa.name));
    fireEvent.click(await screen.findByRole('button', { name: 'Disable' }));
    const dialog = await screen.findByRole('alertdialog');
    expect(writes()).toEqual([]);

    fireEvent.click(within(dialog).getByRole('button', { name: 'Disable' }));
    await waitFor(() => expect(writes()).toEqual(['post /client/keys/3/disable']));
  });

  it('enables, adds and deletes keys through their routes', async () => {
    renderAt(detail(spa.name));
    fireEvent.click(await screen.findByRole('button', { name: 'Enable' }));
    await waitFor(() => expect(writes()).toEqual(['post /client/keys/1/enable']));

    fireEvent.change(screen.getByLabelText('Label of the new key'), { target: { value: 'next' } });
    fireEvent.click(screen.getByRole('button', { name: 'Add key' }));
    await waitFor(() => expect(writes()).toContain('post /client/apps/1/keys'));

    fireEvent.click(screen.getAllByRole('button', { name: 'Delete' })[1]);
    fireEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Delete' }));
    await waitFor(() => expect(writes()).toContain('delete /client/keys/1'));
  });

  it('saves the origins and the ingest URL', async () => {
    renderAt(detail(spa.name));
    fireEvent.change(await screen.findByLabelText(/Allowed origins/), { target: { value: 'https://new.test' } });
    fireEvent.change(screen.getByLabelText('Ingest URL'), { target: { value: '' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save settings' }));

    expect((await screen.findByRole('status')).textContent).toBe('Saved');
    const save = requests.find((x) => x.method === 'put');
    expect(save?.url).toBe('/client/apps/1');
    expect(JSON.parse(save!.data)).toEqual({ allowedOrigins: ['https://new.test'], ingestUrl: null });
  });

  it('deletes the app after the confirmation and goes back to the list', async () => {
    renderAt(detail('shop-admin'));
    fireEvent.click(await screen.findByRole('button', { name: 'Delete frontend app' }));
    fireEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Delete' }));

    expect(await screen.findByRole('button', { name: 'New frontend app' })).toBeTruthy();
    expect(writes()).toEqual(['delete /client/apps/2']);
  });

  it('shows a key from code read-only', async () => {
    renderAt(detail('legacy-portal'));

    expect(await screen.findByText('In code')).toBeTruthy();
    for (const name of ['Disable', 'Delete', 'Add key', 'Save settings', 'Delete frontend app']) {
      expect(screen.queryByRole('button', { name })).toBeNull();
    }
  });

  it('leaves the not-found text for a name nothing knows, and no section on a server application', async () => {
    const { unmount } = renderAt(detail('nobody'));
    expect(await screen.findByText(/has any registered instances/)).toBeTruthy();
    unmount();

    renderAt(detail('orders-api'));
    await screen.findByText('Deploys');
    await waitFor(() => expect(requests.some((x) => x.url === '/client/apps')).toBe(true));
    expect(screen.queryByText('Frontend setup')).toBeNull();
  });
});

describe('clientAppModel', () => {
  it('escapes what goes into the script tag', () => {
    expect(buildSnippet('https://a.test/"><b>', 'k"')).toBe('<script src="https://a.test/&quot;&gt;&lt;b&gt;/client.js"\n        data-key="k&quot;"></script>');
  });

  it('reads origins from lines and commas', () => {
    expect(parseOrigins(' https://a.test, https://b.test\n\n')).toEqual(['https://a.test', 'https://b.test']);
  });
});
