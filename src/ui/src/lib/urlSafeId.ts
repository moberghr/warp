/**
 * URL-safe base64 codec for a string identity travelling as one route segment — mirrors the backend
 * Warp.Core.Models.UrlSafeId (base64 of the UTF-8 bytes, '+'→'-', '/'→'_', trailing '=' trimmed).
 *
 * Used wherever the dashboard addresses something by an arbitrary name rather than a numeric id:
 * endpoint routes, application names, and recurring job names (which may hold '/' and spaces).
 */
export function encodeUrlSafeId(value: string): string {
  const bytes = new TextEncoder().encode(value);
  let binary = '';
  for (const b of bytes) {
    binary += String.fromCharCode(b);
  }

  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

/** Inverse of encodeUrlSafeId: restores the padding and the two substitutions. */
export function decodeUrlSafeId(id: string): string {
  const b64 = id.replace(/-/g, '+').replace(/_/g, '/');
  const padded = b64 + '='.repeat((4 - (b64.length % 4)) % 4);

  return new TextDecoder().decode(Uint8Array.from(atob(padded), (c) => c.charCodeAt(0)));
}

/**
 * decodeUrlSafeId for a route segment someone may have typed or mangled: null when the segment is missing, not
 * URL-safe base64 (atob refuses it with a throw), or decodes to nothing (atob skips whitespace, so "%20%20%20%20"
 * decodes to ""; no recurring job or metric has an empty name). A detail page shows its own not-found state for null
 * rather than letting the throw reach the error boundary, or waiting forever on a name it never fetches.
 */
export function tryDecodeUrlSafeId(id: string | undefined): string | null {
  if (!id) {
    return null;
  }

  try {
    const decoded = decodeUrlSafeId(id);

    return decoded === '' ? null : decoded;
  } catch {
    return null;
  }
}
