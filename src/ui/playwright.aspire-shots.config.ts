import { defineConfig } from '@playwright/test';
import live from './playwright.aspire.config';

/**
 * Walkthrough screenshots from the LIVE Aspire stack — never part of `npm run test:e2e:live`, whose config only
 * matches `*.spec.ts`. This one matches `*.shots.ts` only, and writes PNGs to WARP_SHOTS_DIR (required, outside the
 * repo). Same stack, same boot, same reuse switch:
 *
 *   WARP_SHOTS_DIR=/some/scratch/dir npx playwright test --config playwright.aspire-shots.config.ts
 *
 * The run seeds several minutes of traffic on purpose (rates and charts need it), so it is slow by design.
 */
export default defineConfig({
  ...live,
  testMatch: '**/*.shots.ts',
  timeout: 20 * 60_000,
  use: {
    ...live.use,
    viewport: { width: 1440, height: 900 },
    colorScheme: 'light',
  },
});
