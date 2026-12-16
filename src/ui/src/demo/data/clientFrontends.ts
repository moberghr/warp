// Demo-mode fixture for the setup of browser frontends (§8.27), anchored to the pinned demo clock.
import { FROZEN_NOW } from '@/lib/demoMode';
import { ClientIngestRejection } from '@/types/clientFrontends';
import type { ClientFrontendSetup } from '@/types/clientFrontends';

function ago(minutes: number): string {
  return new Date(FROZEN_NOW - minutes * 60_000).toISOString();
}

export const demoClientSetup: ClientFrontendSetup = {
  ingestPath: '/warp/ingest',
  rejections: [
    { reason: ClientIngestRejection.OriginNotAllowed, origin: 'https://beta.shop.example.com', count: 214, lastHour: ago(60), isAllowedNow: false },
  ],
};
