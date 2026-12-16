import { useState } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import * as api from '@/api';
import { errorMessage } from '@/lib/apiError';
import { encodeAppId } from '@/types/applications';
import type { ClientApps } from '@/types/clientApps';
import { CLIENT_APPS_QUERY_KEY, keySummary, notOnRoster, parseOrigins, suggestedIngestUrl } from './clientAppModel';

const inputClass = 'w-full rounded-md border border-border bg-background px-2 py-1.5 text-sm';

/**
 * The frontend applications managed in the dashboard (§8.27), on the Applications page: the action that creates one, and
 * those that have not shown up on the roster yet. Hidden where no process records client events and none exists.
 */
export function ManagedFrontends({ rosterNames }: { rosterNames: string[] }) {
  const [creating, setCreating] = useState(false);
  const appsQuery = useQuery({ queryKey: CLIENT_APPS_QUERY_KEY, queryFn: () => api.getClientApps() });
  const addonsQuery = useQuery({ queryKey: ['addons'] as const, queryFn: () => api.getAddons() });

  const data = appsQuery.data;
  if (appsQuery.isError) {
    return addonsQuery.data?.client ? (
      <p role="alert" className="mb-4 text-sm text-destructive">
        Unable to load the frontend apps: {errorMessage(appsQuery.error, 'the request failed.')}
      </p>
    ) : null;
  }
  if (!data || (!addonsQuery.data?.client && data.apps.length === 0)) {
    return null;
  }

  const waiting = notOnRoster(data, rosterNames);

  return (
    <div className="mb-4">
      <div className="mb-3 flex justify-end">
        <Button size="sm" onClick={() => setCreating(true)}>New frontend app</Button>
      </div>

      {waiting.length > 0 && (
        <Card>
          <CardHeader><CardTitle className="text-base">Frontend apps set up here</CardTitle></CardHeader>
          <CardContent>
            <ul className="divide-y divide-border">
              {waiting.map((x) => (
                <li key={x.id} className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1 py-2 text-sm">
                  <Link to={`/applications/${encodeURIComponent(encodeAppId(x.name))}`} className="font-medium text-primary hover:underline">
                    {x.name}
                  </Link>
                  <span className="text-muted-foreground">{keySummary(x)}</span>
                </li>
              ))}
            </ul>
          </CardContent>
        </Card>
      )}

      {creating && <NewFrontendDialog data={data} onClose={() => setCreating(false)} />}
    </div>
  );
}

function NewFrontendDialog({ data, onClose }: { data: ClientApps; onClose: () => void }) {
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const [name, setName] = useState('');
  const [origins, setOrigins] = useState('');
  const [ingestUrl, setIngestUrl] = useState(() => suggestedIngestUrl(data, window.location.origin));

  const create = useMutation({
    mutationFn: () =>
      api.createClientApp({
        name: name.trim(),
        allowedOrigins: parseOrigins(origins),
        // With a URL from configuration the field is not shown, so the application keeps following the configuration.
        ingestUrl: data.publicIngestUrl ? null : ingestUrl.trim() || null,
      }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: CLIENT_APPS_QUERY_KEY });
      navigate(`/applications/${encodeURIComponent(encodeAppId(name.trim()))}`);
    },
  });

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/40 p-4" onClick={onClose}>
      <form
        role="dialog"
        aria-modal="true"
        aria-label="New frontend app"
        className="max-h-[90vh] w-full max-w-md overflow-y-auto rounded-xl bg-card p-6 shadow-lg ring-1 ring-foreground/10"
        onClick={(e) => e.stopPropagation()}
        onSubmit={(e) => {
          e.preventDefault();
          create.mutate();
        }}
      >
        <h2 className="mb-1 text-lg font-semibold">New frontend app</h2>
        <p className="mb-4 text-sm text-muted-foreground">
          You get an ingest key and a script tag for your pages. Nothing has to be deployed on the Warp side.
        </p>
        <div className="space-y-3 text-sm">
          <label className="block">
            <span className="mb-1 block text-xs uppercase tracking-wide text-muted-foreground">Name</span>
            <input autoFocus className={inputClass} placeholder="shop-web" value={name} onChange={(e) => setName(e.target.value)} />
            <span className="text-xs text-muted-foreground">Its events are stored under this name, so it cannot be changed later.</span>
          </label>
          <label className="block">
            <span className="mb-1 block text-xs uppercase tracking-wide text-muted-foreground">Allowed origins</span>
            <textarea className={`${inputClass} min-h-16 font-mono`} placeholder="https://shop.example.com" value={origins} onChange={(e) => setOrigins(e.target.value)} />
            <span className="text-xs text-muted-foreground">
              One per line. Not needed when the pages and the ingest endpoint share an origin. Can be changed later.
            </span>
          </label>
          {!data.publicIngestUrl && (
            <label className="block">
              <span className="mb-1 block text-xs uppercase tracking-wide text-muted-foreground">Ingest URL</span>
              <input className={`${inputClass} font-mono`} placeholder="https://api.example.com/warp/ingest" value={ingestUrl} onChange={(e) => setIngestUrl(e.target.value)} />
              <span className="text-xs text-muted-foreground">
                Where browsers reach the endpoint mapped by <code className="font-mono">MapWarpClientObservability()</code>.
                {data.suggestedIngestPath ? ' This is only a suggestion from this dashboard’s address: check it.' : ' Can be filled in later.'}
              </span>
            </label>
          )}
        </div>
        {create.isError && <p role="alert" className="mt-3 text-sm text-destructive">{errorMessage(create.error, 'Failed to create the app.')}</p>}
        <div className="mt-5 flex justify-end gap-2">
          <Button type="button" variant="outline" onClick={onClose}>Cancel</Button>
          <Button type="submit" disabled={name.trim() === '' || create.isPending}>Create</Button>
        </div>
      </form>
    </div>
  );
}
