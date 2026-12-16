import { useState, type ReactNode } from 'react';
import { useNavigate } from 'react-router-dom';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { ConfirmDialog } from '@/components/ConfirmDialog';
import { RelativeTime } from '@/components/RelativeTime';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table';
import * as api from '@/api';
import { errorMessage } from '@/lib/apiError';
import type { ClientApp, ClientAppKey, ClientApps, ClientAppSettings } from '@/types/clientApps';
import { CLIENT_APPS_QUERY_KEY, buildSnippet, ingestUrlOf, parseOrigins, suggestedIngestUrl } from './clientAppModel';

const inputClass = 'w-full rounded-md border border-border bg-background px-2 py-1.5 text-sm font-mono';
const labelClass = 'mb-1 block text-xs uppercase tracking-wide text-muted-foreground';

type Pending = { kind: 'disable' | 'deleteKey'; key: ClientAppKey } | { kind: 'deleteApp' };

/**
 * Setup of one frontend application (§8.27): the script tag, its ingest keys and its settings. Self-contained, so a page
 * mounts it with the application's name. Renders `fallback` for an application that has no key here, in code or stored.
 */
export function FrontendSetupSection({ name, fallback = null }: { name: string; fallback?: ReactNode }) {
  const query = useQuery({
    queryKey: [...CLIENT_APPS_QUERY_KEY, name],
    queryFn: () => api.getClientApps(name),
    enabled: name !== '',
  });

  if (query.isError) {
    return (
      <>
        {fallback}
        <p role="alert" className="mt-4 text-sm text-destructive">
          Unable to load the frontend setup: {errorMessage(query.error, 'the request failed.')}
        </p>
      </>
    );
  }
  if (!query.data) {
    return query.isLoading ? null : fallback;
  }

  // The read matches with the database's collation, which may ignore case.
  const app = query.data.apps.find((x) => x.name === name);
  if (!app && query.data.codeKeys.length === 0) {
    return fallback;
  }

  return <Setup app={app} data={query.data} />;
}

function Setup({ app, data }: { app: ClientApp | undefined; data: ClientApps }) {
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const refresh = () => queryClient.invalidateQueries({ queryKey: CLIENT_APPS_QUERY_KEY });
  const [pending, setPending] = useState<Pending | null>(null);
  const [label, setLabel] = useState('');

  // One mutation for every key action, so one place shows the last failure. Re-read on failure too: the row may be gone.
  const act = useMutation({ mutationFn: (run: () => Promise<unknown>) => run(), onSettled: refresh });
  const addKey = useMutation({
    mutationFn: () => api.createClientAppKey(app!.id, label.trim() || null),
    onSuccess: () => setLabel(''),
    onSettled: refresh,
  });
  const deleteApp = useMutation({
    mutationFn: () => api.deleteClientApp(app!.id),
    onSuccess: async () => {
      await refresh();
      navigate('/applications');
    },
  });

  const enabledKeys = [
    ...(app?.keys ?? []).filter((x) => x.disabledAt === null).map((x) => x.key),
    ...data.codeKeys.map((x) => x.key),
  ];
  const failure = act.error ?? addKey.error ?? deleteApp.error;

  const confirm = () => {
    if (pending?.kind === 'disable') {
      const { id } = pending.key;
      act.mutate(() => api.setClientAppKeyEnabled(id, false));
    }
    if (pending?.kind === 'deleteKey') {
      const { id } = pending.key;
      act.mutate(() => api.deleteClientAppKey(id));
    }
    if (pending?.kind === 'deleteApp') {
      deleteApp.mutate();
    }
    setPending(null);
  };

  return (
    <Card className="mt-4">
      <CardHeader>
        <CardTitle className="text-base">Frontend setup</CardTitle>
        <p className="text-sm text-muted-foreground">
          Ingest keys are public, not secrets: every visitor can read them in your page. A key can only send events for this
          application; it cannot read anything.
        </p>
      </CardHeader>
      <CardContent className="space-y-6">
        <Snippet key={enabledKeys.join()} ingestUrl={ingestUrlOf(app, data)} keys={enabledKeys} isManaged={!!app} />

        <section>
          <h3 className="mb-2 text-sm font-medium">Ingest keys</h3>
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>Key</TableHead>
                <TableHead className="w-24">State</TableHead>
                <TableHead className="hidden md:table-cell w-44">Created</TableHead>
                <TableHead className="hidden sm:table-cell w-32">Last used</TableHead>
                <TableHead className="w-36" />
              </TableRow>
            </TableHeader>
            <TableBody>
              {(app?.keys ?? []).map((x) => (
                <TableRow key={x.id}>
                  <TableCell className="text-sm">
                    <span className="break-all font-mono text-xs">{x.key}</span>
                    {x.label && <span className="block text-xs text-muted-foreground">{x.label}</span>}
                  </TableCell>
                  <TableCell className="text-sm">
                    {x.disabledAt ? (
                      <span className="text-muted-foreground" title={x.disabledBy ? `By ${x.disabledBy}` : undefined}>Disabled</span>
                    ) : 'Enabled'}
                  </TableCell>
                  <TableCell className="hidden md:table-cell text-sm text-muted-foreground">
                    <RelativeTime date={x.createdAt} /> by {x.createdBy}
                  </TableCell>
                  <TableCell className="hidden sm:table-cell text-sm text-muted-foreground">
                    {x.lastUsedAt ? <RelativeTime date={x.lastUsedAt} /> : 'Never'}
                  </TableCell>
                  <TableCell>
                    <span className="flex justify-end gap-3 text-xs">
                      {x.disabledAt ? (
                        <button type="button" className="text-primary hover:underline" onClick={() => act.mutate(() => api.setClientAppKeyEnabled(x.id, true))}>Enable</button>
                      ) : (
                        <button type="button" className="text-muted-foreground hover:underline" onClick={() => setPending({ kind: 'disable', key: x })}>Disable</button>
                      )}
                      <button type="button" className="text-destructive hover:underline" onClick={() => setPending({ kind: 'deleteKey', key: x })}>Delete</button>
                    </span>
                  </TableCell>
                </TableRow>
              ))}
              {data.codeKeys.map((x) => (
                <TableRow key={`code-${x.key}`}>
                  <TableCell><span className="break-all font-mono text-xs">{x.key}</span></TableCell>
                  <TableCell className="text-sm">In code</TableCell>
                  <TableCell className="hidden md:table-cell text-sm text-muted-foreground">
                    <code className="font-mono text-xs">AddIngestKey</code>
                  </TableCell>
                  <TableCell className="hidden sm:table-cell text-sm text-muted-foreground">Not tracked</TableCell>
                  <TableCell />
                </TableRow>
              ))}
              {enabledKeys.length === 0 && app?.keys.length === 0 && (
                <TableRow><TableCell colSpan={5} className="py-4 text-center text-sm text-muted-foreground">No keys. Add one to receive events.</TableCell></TableRow>
              )}
            </TableBody>
          </Table>

          {app && (
            <form
              className="mt-3 flex flex-wrap items-center gap-2"
              onSubmit={(e) => {
                e.preventDefault();
                addKey.mutate();
              }}
            >
              <input aria-label="Label of the new key" className="h-8 w-56 rounded-md border border-border bg-background px-2 text-sm" placeholder="Label (optional)" value={label} onChange={(e) => setLabel(e.target.value)} />
              <Button type="submit" size="sm" variant="outline" disabled={addKey.isPending}>Add key</Button>
              <span className="text-xs text-muted-foreground">To replace a key: add one, update your pages, then disable the old one when it is no longer used.</span>
            </form>
          )}
          {failure && <p role="alert" className="mt-2 text-sm text-destructive">{errorMessage(failure, 'The change failed.')}</p>}
        </section>

        {app && <Settings key={app.id} app={app} data={data} onSaved={refresh} />}

        {app && (
          <div className="border-t border-border pt-4">
            <Button size="sm" variant="destructive" disabled={deleteApp.isPending} onClick={() => setPending({ kind: 'deleteApp' })}>Delete frontend app</Button>
          </div>
        )}
      </CardContent>

      <ConfirmDialog
        open={pending !== null}
        onOpenChange={(isOpen) => !isOpen && setPending(null)}
        title={pending?.kind === 'disable' ? 'Disable this key?' : pending?.kind === 'deleteKey' ? 'Delete this key?' : 'Delete this frontend app?'}
        description={
          pending?.kind === 'disable' ? 'Pages that use it stop reporting, usually within seconds. You can enable it again.'
          : pending?.kind === 'deleteKey' ? 'Pages that use it stop reporting, usually within seconds. This cannot be undone.'
          : 'All its keys are deleted and pages that use them stop reporting. Events already stored are kept until their retention ends.'
        }
        confirmLabel={pending?.kind === 'disable' ? 'Disable' : 'Delete'}
        variant="destructive"
        onConfirm={confirm}
      />
    </Card>
  );
}

function Snippet({ ingestUrl, keys, isManaged }: { ingestUrl: string | null; keys: string[]; isManaged: boolean }) {
  const [selected, setSelected] = useState(keys[0]);
  const [copied, setCopied] = useState<'yes' | 'failed' | null>(null);

  if (keys.length === 0) {
    return <p className="text-sm text-muted-foreground">Add or enable a key to get the script tag.</p>;
  }
  if (!ingestUrl) {
    return (
      <p className="text-sm text-muted-foreground">
        {isManaged
          ? 'Set the ingest URL below to get the script tag. Warp does not guess it: the endpoint can be in another process or behind another address.'
          : 'Set PublicIngestUrl in AddClientObservability to get the script tag here.'}
      </p>
    );
  }

  const snippet = buildSnippet(ingestUrl, selected);
  const copy = async () => {
    try {
      // Missing on a page served over plain HTTP.
      await navigator.clipboard.writeText(snippet);
      setCopied('yes');
    } catch {
      setCopied('failed');
    }
  };

  return (
    <section>
      <div className="mb-2 flex flex-wrap items-center justify-between gap-2">
        <h3 className="text-sm font-medium">Add this to your pages</h3>
        <span className="flex items-center gap-2">
          {keys.length > 1 && (
            <select aria-label="Key in the script tag" className="h-7 rounded-md border border-border bg-background px-2 font-mono text-xs" value={selected} onChange={(e) => { setSelected(e.target.value); setCopied(null); }}>
              {keys.map((x) => <option key={x} value={x}>{x}</option>)}
            </select>
          )}
          <Button size="sm" variant="outline" onClick={() => void copy()}>{copied === 'yes' ? 'Copied' : 'Copy'}</Button>
        </span>
      </div>
      <pre data-testid="snippet" className="overflow-x-auto rounded-md bg-muted p-3 font-mono text-xs">{snippet}</pre>
      <p className="mt-1 text-xs text-muted-foreground">
        {copied === 'failed' && <span role="alert" className="text-destructive">Could not reach the clipboard; select the text instead. </span>}
        Add <code className="font-mono">data-release="…"</code> with your version to compare releases.
      </p>
    </section>
  );
}

function Settings({ app, data, onSaved }: { app: ClientApp; data: ClientApps; onSaved: () => Promise<void> }) {
  const [origins, setOrigins] = useState(app.allowedOrigins.join('\n'));
  const [ingestUrl, setIngestUrl] = useState(app.ingestUrl ?? '');
  const save = useMutation({
    mutationFn: (settings: ClientAppSettings) => api.updateClientApp(app.id, settings),
    onSuccess: onSaved,
  });
  const suggestion = data.publicIngestUrl || app.ingestUrl ? '' : suggestedIngestUrl(data, window.location.origin);

  return (
    <form
      className="space-y-3"
      onSubmit={(e) => {
        e.preventDefault();
        save.mutate({ allowedOrigins: parseOrigins(origins), ingestUrl: ingestUrl.trim() || null });
      }}
    >
      <h3 className="text-sm font-medium">Settings</h3>
      <label className="block">
        <span className={labelClass}>Allowed origins</span>
        <textarea className={`${inputClass} min-h-16`} placeholder="https://shop.example.com" value={origins} onChange={(e) => { setOrigins(e.target.value); save.reset(); }} />
        <span className="text-xs text-muted-foreground">
          One per line, added to the ones configured in code. Pages on the ingest endpoint's own origin are always accepted.
        </span>
      </label>
      <div>
        <label className="block">
          <span className={labelClass}>Ingest URL</span>
          <input className={inputClass} placeholder={data.publicIngestUrl ?? 'https://api.example.com/warp/ingest'} value={ingestUrl} onChange={(e) => { setIngestUrl(e.target.value); save.reset(); }} />
        </label>
        <span className="text-xs text-muted-foreground">
          {data.publicIngestUrl ? 'Leave empty to use the URL configured in code. ' : 'Where browsers reach the ingest endpoint. '}
          Only used in the script tag.
          {suggestion && ingestUrl === '' && (
            <>
              {' '}
              <button type="button" className="text-primary hover:underline" onClick={() => setIngestUrl(suggestion)}>Use {suggestion}</button>
              {' '}if browsers reach it at this dashboard's address.
            </>
          )}
        </span>
      </div>
      <div className="flex items-center gap-3">
        <Button type="submit" size="sm" disabled={save.isPending}>Save settings</Button>
        {save.isSuccess && <span role="status" className="text-sm text-muted-foreground">Saved</span>}
        {save.isError && <span role="alert" className="text-sm text-destructive">{errorMessage(save.error, 'Failed to save the settings.')}</span>}
      </div>
      <p className="text-xs text-muted-foreground">Redaction, capture and size limits are set in code, for all frontend apps.</p>
    </form>
  );
}
