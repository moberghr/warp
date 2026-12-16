// Pure read-side model for the frontend (browser) side of an application: labels and its own liveness rule. A frontend
// has no heartbeat, so it is never "down", only quiet.
import type { ClientApplicationModel } from '@/types/applications';
import { DASHBOARD_LOCALE } from '@/utils/format';

/** A frontend only: client events are stored under the name and no process reports it. */
export function isClientOnly(app: { client?: ClientApplicationModel | null }, instanceCount: number): boolean {
  return instanceCount === 0 && !!app.client;
}

/** Whether an event was received within the server's live window, re-derived against `now` as the page sits open. */
export function isReceiving(client: Pick<ClientApplicationModel, 'lastEventAt' | 'liveWindowSeconds'>, now: number): boolean {
  return now - new Date(client.lastEventAt).getTime() < client.liveWindowSeconds * 1000;
}

export function windowLabel(seconds: number): string {
  if (seconds === 3600) {
    return 'hour';
  }

  return seconds % 3600 === 0 ? `${seconds / 3600} hours` : `${Math.round(seconds / 60)} minutes`;
}

/** "1,204 events, 12 errors in the last hour"; counts the server capped read as lower bounds ("10,000+ events"). */
export function activityLabel(client: ClientApplicationModel): string {
  const count = (value: number, noun: string) => {
    // A capped read still knows there were no errors only among the newest events, so a zero gets the plus as well.
    const plus = client.countsAreCapped ? '+' : '';

    return `${value.toLocaleString(DASHBOARD_LOCALE)}${plus} ${noun}${value === 1 && !plus ? '' : 's'}`;
  };

  return `${count(client.eventCount, 'event')}, ${count(client.errorCount, 'error')} in the last ${windowLabel(client.countWindowSeconds)}`;
}

/** The Client page, narrowed to this application. */
export function clientPageHref(application: string): string {
  return `/client?application=${encodeURIComponent(application)}`;
}
