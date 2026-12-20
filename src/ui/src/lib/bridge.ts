// Broker-neutral display helpers for bridge sources and targets (#441). The kind is the broker's own string;
// nothing here knows SQS or SNS beyond the generic address shapes (a URL path or a colon-separated id).
import { formatMs } from '@/utils/format';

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

/**
 * A wait at the broker, rounded for a badge: 850ms, 3.4s, 2m 5s, 1h 3m. Each tier rounds to its smaller unit first
 * and then splits, so a value just under a boundary carries over ("2m 0s", never "1m 60s").
 */
export function formatBrokerWait(ms: number): string {
  return formatMs(ms);
}
