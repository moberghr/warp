import type React from 'react';
import { describe, it, expect, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import api from '@/api/client';
import { initSDK } from './sdk';

// The Retry extension ships as plain JS inside Warp.Dashboard and reads the SDK from window.Warp, so this loads
// the shipped file itself after the SDK is up, the order the extension loader uses.
describe('Retry extension', () => {
  it('prints the configured delays in the configured-interval format', async () => {
    initSDK();
    vi.spyOn(api, 'get').mockResolvedValue({
      data: { metadata: { MaxRetries: 3, RetriedTimes: 2, RetryDelays: [15, 60, 300] } },
    });
    const mod = (await import(
      // @ts-expect-error -- plain JS shipped in Warp.Dashboard, it has no declaration file
      '../../../core/Warp.Dashboard/Extensions/Retry/dist/index.js'
    )) as {
      install: (warp: { insertAfter: (selector: string, component: React.ComponentType<{ jobId: string }>) => void }) => void;
    };
    let RetryCard: React.ComponentType<{ jobId: string }> | undefined;
    mod.install({ insertAfter: (_: string, component: React.ComponentType<{ jobId: string }>) => { RetryCard = component; } });

    expect(RetryCard).toBeDefined();
    const Card = RetryCard!;
    render(<Card jobId="j1" />);

    expect((await screen.findByText('Delays:')).parentElement?.textContent).toBe('Delays: 15s, 1m, 5m');
    expect(screen.getByText('Next delay:').parentElement?.textContent).toBe('Next delay: 5m');
  });
});
