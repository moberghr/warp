import type { ClientApp, ClientApps } from '@/types/clientApps';

export const CLIENT_APPS_QUERY_KEY = ['client', 'apps'] as const;

/** The ingest URL to put in an application's snippet: its own, else the one configured in code, else unknown. */
export function ingestUrlOf(app: ClientApp | undefined, data: ClientApps): string | null {
  return app?.ingestUrl ?? data.publicIngestUrl;
}

/** A starting value for the ingest URL field. The operator confirms it: the endpoint may be on another origin. */
export function suggestedIngestUrl(data: ClientApps, origin: string): string {
  return data.suggestedIngestPath ? `${origin}${data.suggestedIngestPath}` : '';
}

function escapeAttribute(value: string): string {
  return value
    .replace(/&/g, '&amp;')
    .replace(/"/g, '&quot;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;');
}

export function buildSnippet(ingestUrl: string, key: string): string {
  return `<script src="${escapeAttribute(ingestUrl)}/client.js"\n        data-key="${escapeAttribute(key)}"></script>`;
}

/** One origin per line (commas work too); the server validates and normalizes them. */
export function parseOrigins(text: string): string[] {
  return text
    .split(/[\n,]/)
    .map((x) => x.trim())
    .filter((x) => x !== '');
}

/** Managed applications that are not on the roster yet, so nothing else on the page leads to them. */
export function notOnRoster(data: ClientApps | undefined, rosterNames: string[]): ClientApp[] {
  const known = new Set(rosterNames);

  return (data?.apps ?? []).filter((x) => !known.has(x.name));
}

export function keySummary(app: ClientApp): string {
  const enabled = app.keys.filter((x) => x.disabledAt === null).length;
  if (enabled === 0) {
    return 'No enabled key';
  }

  return app.keys.some((x) => x.lastUsedAt !== null) ? 'Receiving' : 'Waiting for the first event';
}
