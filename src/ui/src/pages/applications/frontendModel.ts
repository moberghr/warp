import { ClientIngestRejection } from '@/types/clientFrontends';

export const CLIENT_SETUP_QUERY_KEY = ['client', 'setup'] as const;

const REASONS: Record<number, string> = {
  [ClientIngestRejection.OriginNotAllowed]: 'the origin is not allowed',
  [ClientIngestRejection.OriginMissing]: 'no origin was sent, so the frontend is unknown',
  [ClientIngestRejection.UnknownKey]: 'the ingest key is unknown',
  [ClientIngestRejection.InvalidName]: 'the name in data-app is not valid',
  [ClientIngestRejection.TooManyNames]: 'too many different names are in use (MaxFrontendNames)',
  [ClientIngestRejection.RateLimited]: 'too many requests from one address (RateLimitPerMinute)',
  [ClientIngestRejection.TooLarge]: 'the request was too large (MaxIngestBytes)',
  [ClientIngestRejection.Malformed]: 'the request was not valid JSON',
};

export function rejectionReason(reason: number): string {
  return REASONS[reason] ?? 'another reason';
}

export function rejectionOrigin(origin: string): string {
  if (origin === '{none}') {
    return 'No origin';
  }

  return origin === '{other}' ? 'Other origins' : origin;
}

/** The rule of ClientFrontend.IsValidName on the server. */
export function isValidName(name: string): boolean {
  return name.length <= 100 && /^[A-Za-z0-9]([A-Za-z0-9 ._-]*[A-Za-z0-9])?$/.test(name);
}

function escapeAttribute(value: string): string {
  return value
    .replace(/&/g, '&amp;')
    .replace(/"/g, '&quot;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;');
}

export function buildSnippet(ingestPath: string, name: string): string {
  const app = name ? ` data-app="${escapeAttribute(name)}"` : '';

  return `<script src="${escapeAttribute(ingestPath)}/client.js"${app}></script>`;
}

/**
 * The line that allows a refused origin, to add inside the AddClientObservability callback of the process that maps the
 * endpoint (a second call composes with the first, so a new one works too); null where the origin itself is not known.
 */
export function allowOriginCode(origin: string): string | null {
  return origin.startsWith('{') ? null : `o.AllowOrigin("${origin}");`;
}
