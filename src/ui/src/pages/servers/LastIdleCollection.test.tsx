import { describe, it, expect } from 'vitest';
import { render, screen } from '@testing-library/react';
import { LastIdleCollection } from './LastIdleCollection';
import type { ServerLogModel } from '@/types';

const log: ServerLogModel = {
  id: 1,
  taskName: 'IdleCollection',
  status: 'Completed',
  message: 'Collected after an idle period: heap 580 MB -> 150 MB, committed 600 MB -> 210 MB',
  timestamp: new Date(Date.now() - 5 * 60_000).toISOString(),
  durationMs: 120,
};

describe('LastIdleCollection', () => {
  it('shows the newest collection with its stored message', () => {
    render(<LastIdleCollection log={log} />);

    expect(screen.getByText('Last idle collection:')).toBeTruthy();
    expect(screen.getByText(/heap 580 MB -> 150 MB, committed 600 MB -> 210 MB/)).toBeTruthy();
  });

  it('renders nothing when the server has no collection', () => {
    const { container } = render(<LastIdleCollection log={null} />);

    expect(container.innerHTML).toBe('');
  });
});
