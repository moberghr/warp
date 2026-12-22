import { describe, it, expect } from 'vitest';
import { childProgress } from './childProgress';

describe('childProgress', () => {
  it('counts a deleted child as done, so an ended batch reads 100%', () => {
    // 6 children: 5 completed and 1 deleted (cancelled) — the Orchestrator has ended the batch.
    const p = childProgress(6, 5, 0, 1);

    expect(p.done).toBe(6);
    expect(p.pct).toBe(100);
    expect(p.completedPct + p.failedPct + p.deletedPct).toBeCloseTo(100);
  });

  it('gives each settled state its own segment and leaves running children out', () => {
    const p = childProgress(4, 1, 1, 1);

    expect(p.done).toBe(3);
    expect(p.pct).toBe(75);
    expect(p.completedPct).toBe(25);
    expect(p.failedPct).toBe(25);
    expect(p.deletedPct).toBe(25);
  });

  it('reads 0% with no children', () => {
    expect(childProgress(0, 0, 0, 0)).toEqual({ done: 0, pct: 0, completedPct: 0, failedPct: 0, deletedPct: 0 });
  });
});
