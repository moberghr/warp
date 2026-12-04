// Broker-neutral display helpers for bridge sources and targets (#441). The kind is the broker's own string;
// nothing here knows SQS or SNS beyond the generic address shapes (a URL path or a colon-separated id).

/** "sqs" → "SQS": short broker kinds read as acronyms; longer ones keep their spelling. */
export function bridgeKindLabel(kind: string): string {
  return kind.length <= 4 ? kind.toUpperCase() : kind;
}

/** The short name of a broker address: the last URL path segment or the last colon-separated part. */
export function bridgeEndpointName(address: string): string {
  const trimmed = address.replace(/\/+$/, '');
  const cut = Math.max(trimmed.lastIndexOf('/'), trimmed.lastIndexOf(':'));
  const name = cut >= 0 ? trimmed.slice(cut + 1) : trimmed;
  return name || address;
}

/** "SQS orders": kind and short name, as badges and trace nodes show an endpoint. */
export function bridgeEndpointLabel(kind: string, address: string): string {
  return `${bridgeKindLabel(kind)} ${bridgeEndpointName(address)}`;
}

/** A wait at the broker, rounded for a badge: 850ms, 3.4s, 2m 5s, 1h 3m. */
export function formatBrokerWait(ms: number): string {
  if (ms < 1000) return `${Math.round(ms)}ms`;
  if (ms < 60_000) return `${(ms / 1000).toFixed(1)}s`;
  if (ms < 3_600_000) return `${Math.floor(ms / 60_000)}m ${Math.round((ms % 60_000) / 1000)}s`;
  return `${Math.floor(ms / 3_600_000)}h ${Math.round((ms % 3_600_000) / 60_000)}m`;
}
