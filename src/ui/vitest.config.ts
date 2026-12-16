import { defineConfig } from 'vitest/config';
import path from 'node:path';

// UI unit tests (#187). happy-dom is enough for the pure-logic / store / hook tests we assert on; we do
// not render to a real canvas (Chart.js component tests are intentionally out of scope). The `@` alias
// mirrors tsconfig so tests import modules the same way the app does.
export default defineConfig({
  resolve: {
    alias: { '@': path.resolve(__dirname, './src') },
  },
  // src/clientScript.test.ts reads the browser script and its URL cases from the .NET projects.
  server: { fs: { allow: [path.resolve(__dirname, '..')] } },
  test: {
    environment: 'happy-dom',
    globals: true,
    // Node has its own localStorage / sessionStorage globals (on by default since Node 25), and its localStorage is
    // undefined without --localstorage-file. Vitest does not replace a global that already exists, so the tests got
    // Node's instead of happy-dom's. This turns Node's off in the test workers.
    execArgv: ['--no-experimental-webstorage'],
    // Pinned so local-time and number formatting read the same on a developer machine and in CI; tests that are about
    // local time switch to a DST zone themselves (lib/timeZone.testUtils.ts).
    env: { TZ: 'UTC' },
    // Playwright screenshot specs under e2e/ are a separate runner.
    include: ['src/**/*.{test,spec}.{ts,tsx}'],
    coverage: {
      provider: 'v8',
      reporter: ['text-summary', 'text'],
      // Gate coverage on the non-view logic only. React pages/components, thin axios/react-query
      // wrappers, demo fixtures, and generated types are integration/rendering concerns that the unit
      // suite intentionally does not assert on (#187) — including them would make the threshold noise.
      include: ['src/lib/**', 'src/stores/**', 'src/hooks/**', 'src/utils/**', 'src/config.ts'],
      thresholds: { statements: 85, branches: 80, functions: 85, lines: 85 },
    },
  },
});
