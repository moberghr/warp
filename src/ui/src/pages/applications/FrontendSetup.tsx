import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Button } from '@/components/ui/button';
import { Card, CardContent, CardHeader, CardTitle } from '@/components/ui/card';
import * as api from '@/api';
import { DASHBOARD_LOCALE } from '@/utils/format';
import { ClientIngestRejection } from '@/types/clientFrontends';
import type { ClientRejection } from '@/types/clientFrontends';
import { CLIENT_SETUP_QUERY_KEY, allowOriginCode, buildSnippet, isValidName, rejectionOrigin, rejectionReason } from './frontendModel';

function useSetup() {
  return useQuery({ queryKey: CLIENT_SETUP_QUERY_KEY, queryFn: () => api.getClientSetup(), refetchInterval: 60_000 });
}

/** Refused client events of the last 24 hours (§8.27): the only sign of a misconfigured site outside its own console. */
export function RejectedFrontends() {
  const { data } = useSetup();

  if (!data || data.rejections.length === 0) {
    return null;
  }

  return (
    <Card className="mb-4 ring-amber-500/60" data-testid="rejected-frontends">
      <CardHeader className="pb-2">
        <CardTitle className="text-base">Client events refused in the last 24 hours</CardTitle>
      </CardHeader>
      <CardContent>
        <ul className="divide-y divide-border text-sm">
          {data.rejections.map((x) => <Rejection key={`${x.reason}-${x.origin}`} rejection={x} />)}
        </ul>
      </CardContent>
    </Card>
  );
}

function Rejection({ rejection }: { rejection: ClientRejection }) {
  const { reason, origin, count, isAllowedNow } = rejection;
  const fix = reason === ClientIngestRejection.OriginNotAllowed && !isAllowedNow ? allowOriginCode(origin) : null;

  return (
    <li className="py-2">
      <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-1">
        <span className="min-w-0">
          <span className="break-all font-mono text-xs">{rejectionOrigin(origin)}</span>
          <span className="text-muted-foreground">: {rejectionReason(reason)}</span>
        </span>
        <span className="text-muted-foreground">
          {count.toLocaleString(DASHBOARD_LOCALE)} {count === 1 ? 'request' : 'requests'}{isAllowedNow && ', allowed since'}
        </span>
      </div>
      {fix && (
        <p className="mt-1 text-xs text-muted-foreground">
          If this is your site, add <code className="break-all font-mono text-foreground">{fix}</code> inside{' '}
          <code className="font-mono text-foreground">opt.AddClientObservability(o =&gt; …)</code> where the endpoint is mapped.
        </p>
      )}
    </li>
  );
}

/** The script tag for a page (§8.27). Hidden where the answering process does not map the ingest endpoint: the path is not known there. */
export function FrontendSetup() {
  const { data } = useSetup();
  const [name, setName] = useState('');
  const [copied, setCopied] = useState<'yes' | 'failed' | null>(null);

  if (!data?.ingestPath) {
    return null;
  }

  const app = name.trim();
  const snippet = app === '' || isValidName(app) ? buildSnippet(data.ingestPath, app) : null;

  const copy = async (text: string) => {
    try {
      // Missing on a page served over plain HTTP.
      await navigator.clipboard.writeText(text);
      setCopied('yes');
    } catch {
      setCopied('failed');
    }
  };

  return (
    <Card className="mt-4">
      <CardHeader>
        <CardTitle className="text-base">Add a frontend</CardTitle>
        <p className="text-sm text-muted-foreground">
          Put this tag on your pages to see their errors, web vitals and events.
        </p>
      </CardHeader>
      <CardContent className="space-y-3">
        <label className="block max-w-md">
          <span className="mb-1 block text-xs uppercase tracking-wide text-muted-foreground">Application name</span>
          <input className="w-full rounded-md border border-border bg-background px-2 py-1.5 text-sm" placeholder="shop-web" value={name} onChange={(e) => { setName(e.target.value); setCopied(null); }} />
        </label>
        {snippet ? (
          <div className="flex items-start gap-2">
            <pre data-testid="snippet" className="min-w-0 flex-1 overflow-x-auto rounded-md bg-muted p-3 font-mono text-xs">{snippet}</pre>
            <Button size="sm" variant="outline" onClick={() => void copy(snippet)}>{copied === 'yes' ? 'Copied' : 'Copy'}</Button>
          </div>
        ) : (
          <p role="alert" className="text-xs text-destructive">At most 100 letters, digits, spaces, dots, underscores and hyphens, with a letter or digit at both ends.</p>
        )}
        {copied === 'failed' && <p role="alert" className="text-xs text-destructive">Could not reach the clipboard; select the text instead.</p>}
        <p className="text-xs text-muted-foreground">
          For pages on another address than this app, put this app's address in front of <code className="font-mono">{data.ingestPath}</code> and
          allow the site in code with <code className="font-mono">o.AllowOrigin("https://…")</code>.
        </p>
      </CardContent>
    </Card>
  );
}
