import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { InstancesTable } from './shared';
import type { NormalizedInstance } from './instanceModel';

// happy-dom computes no layout, so these pin what the browser's layout follows from: the fixed layout,
// a width on every column but Instance, and a minimum table width that leaves Instance its room.

const instance = (overrides: Partial<NormalizedInstance> = {}): NormalizedInstance => ({
  id: 'a',
  machineName: 'orders-api-7c9f',
  isServer: true,
  isLive: true,
  cpuUsagePercent: 3.2,
  memoryWorkingSetBytes: 98_000_000,
  clockOffsetMs: null,
  version: '2.3.1',
  environment: 'production',
  startedAt: '2026-05-25T10:00:00Z',
  lastHeartbeatAt: '2026-05-25T10:59:00Z',
  pausedAt: null,
  href: '/servers/a',
  ...overrides,
});

const renderTable = (...instances: NormalizedInstance[]) =>
  render(
    <MemoryRouter>
      <InstancesTable instances={instances} />
    </MemoryRouter>,
  );

const REM_PER_SPACING = 0.25;
const INSTANCE_MIN_REM = 12;

describe('InstancesTable layout', () => {
  it('has a fixed layout with a width on every column but Instance', () => {
    renderTable(instance());

    expect(screen.getByRole('table').className).toMatch(/(^| )table-fixed( |$)/);

    const withoutWidth = screen.getAllByRole('columnheader').filter((x) => !/(^| )w-\d+( |$)/.test(x.className));
    expect(withoutWidth.map((x) => x.textContent)).toEqual(['Instance']);
  });

  it.each(['', 'sm', 'md', 'lg'])('leaves Instance its minimum width at breakpoint "%s"', (breakpoint) => {
    renderTable(instance());

    const order = ['', 'sm', 'md', 'lg'];
    const shownFrom = (x: HTMLElement) => /(\w+):table-cell/.exec(x.className)?.[1] ?? '';
    const columns = screen
      .getAllByRole('columnheader')
      .filter((x) => order.indexOf(shownFrom(x)) <= order.indexOf(breakpoint))
      .reduce((sum, x) => sum + Number(/(?:^| )w-(\d+)/.exec(x.className)?.[1] ?? 0) * REM_PER_SPACING, 0);

    const prefix = breakpoint ? `${breakpoint}:` : '';
    const minimum = screen.getByRole('table').className.split(' ').find((x) => x.startsWith(`${prefix}min-w-[`));

    expect(minimum).toBe(`${prefix}min-w-[${columns + INSTANCE_MIN_REM}rem]`);
  });

  it('truncates a long name, version and environment, with the full text as the title', () => {
    const long = { machineName: 'm'.repeat(80), version: `1.0.0+${'a'.repeat(40)}`, environment: 'e'.repeat(40) };
    renderTable(instance(long));

    for (const text of Object.values(long)) {
      const element = screen.getByText(text);

      expect(element.className).toMatch(/(^| )truncate( |$)/);
      expect(element.getAttribute('title')).toBe(text);
    }
  });
});
