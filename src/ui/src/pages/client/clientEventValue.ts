import { ClientEventType } from '@/types/client';
import { formatMs } from '@/utils/format';

/**
 * The display of a client event's numeric value, one rule for the events table, the session page and the vital
 * tiles: a request's value is its duration and a vital's is milliseconds, both through formatMs, except CLS,
 * which has no unit. Any other event's value is the page's own number and is shown as sent.
 */
export function formatClientEventValue(type: ClientEventType, name: string | null | undefined, value: number): string {
  if (type === ClientEventType.Vital && name === 'CLS') {
    return value.toFixed(3);
  }

  return type === ClientEventType.Request || type === ClientEventType.Vital ? formatMs(value) : String(value);
}
