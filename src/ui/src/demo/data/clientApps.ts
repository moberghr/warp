// Demo-mode fixtures for the frontend applications managed in the dashboard (§8.27), anchored to the pinned demo clock.
import { FROZEN_NOW } from '@/lib/demoMode';
import type { ClientApps } from '@/types/clientApps';

function ago(minutes: number): string {
  return new Date(FROZEN_NOW - minutes * 60_000).toISOString();
}

export const demoClientApps: ClientApps = {
  apps: [
    {
      id: 2,
      name: 'shop-admin',
      allowedOrigins: ['https://admin.shop.example.com'],
      ingestUrl: 'https://api.shop.example.com/warp/ingest',
      createdAt: ago(25),
      createdBy: 'alice',
      keys: [
        { id: 4, key: 'warp_pk_5b1f0a9c3de2476f8a10c4e7d92b6f31', label: null, createdAt: ago(25), createdBy: 'alice', disabledAt: null, disabledBy: null, lastUsedAt: null },
      ],
    },
    {
      id: 1,
      name: 'warp-demo-spa',
      allowedOrigins: ['https://shop.example.com'],
      ingestUrl: 'https://api.shop.example.com/warp/ingest',
      createdAt: ago(60 * 24 * 40),
      createdBy: 'alice',
      keys: [
        { id: 3, key: 'warp_pk_c27e4d81b05f49a3962e1fd8307ab54c', label: 'since 2.3', createdAt: ago(60 * 24 * 6), createdBy: 'bob', disabledAt: null, disabledBy: null, lastUsedAt: ago(1) },
        { id: 1, key: 'warp_pk_08d3f6a21c7b4e5f90ab36c8e14d7f29', label: 'first key', createdAt: ago(60 * 24 * 40), createdBy: 'alice', disabledAt: ago(60 * 24 * 2), disabledBy: 'bob', lastUsedAt: ago(60 * 24 * 2 + 30) },
      ],
    },
  ],
  codeKeys: [{ application: 'legacy-portal', key: 'pk_legacy_portal' }],
  publicIngestUrl: null,
  suggestedIngestPath: '/warp/ingest',
};

export function demoClientAppsFor(name: string | undefined): ClientApps {
  return name === undefined
    ? demoClientApps
    : {
      ...demoClientApps,
      apps: demoClientApps.apps.filter((x) => x.name === name),
      codeKeys: demoClientApps.codeKeys.filter((x) => x.application === name),
    };
}
