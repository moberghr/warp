import { describe, it, expect } from 'vitest';
import { STATE_META, STATE_ORDER } from '@/utils/format';
import * as data from './data';

// The batch/message sidebar lists every state in STATE_ORDER and asks for that state's children. The demo has to
// answer each one with only that state's children (an unanswered state used to fall back to every child).
const parents = [
  { name: 'batch', counts: data.batchJobCounts, children: data.getBatchChildren },
  { name: 'message', counts: data.messageJobCounts, children: data.getMessageChildren },
];

describe.each(parents)('demo $name children', ({ counts, children }) => {
  it.each(STATE_ORDER.map((x) => [STATE_META[x].slug, x] as const))('answer %s with only that state', (slug, state) => {
    expect(counts).toHaveProperty(slug);
    expect(children(slug).every((x) => x.currentState === state)).toBe(true);
  });

  it('answer an unknown state with nothing', () => {
    expect(children('nonsense')).toEqual([]);
  });

  it('answer no state with every child', () => {
    expect(children().length).toBeGreaterThan(0);
  });
});
