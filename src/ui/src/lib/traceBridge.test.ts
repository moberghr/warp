import { describe, it, expect } from 'vitest';
import { State } from '@/types';
import type { TraceJobModel } from '@/types';
import { brokerNodes } from './traceBridge';

const job = (id: string, extra: Partial<TraceJobModel> = {}): TraceJobModel => ({
  id,
  kind: 1,
  type: 'OrderPlaced',
  handlerType: null,
  currentState: State.Completed,
  parentJobId: null,
  spawnedByJobId: null,
  createTime: '2026-12-01T10:00:00Z',
  ...extra,
});

const source = (senderJobId: string | null) => ({
  kind: 'sqs',
  address: 'https://queue.example/000000000000/orders',
  messageId: 'm-1',
  sentAt: null,
  waitMs: 1200,
  attempt: 1,
  senderJobId,
  senderJob: null,
  viaKind: null,
  viaAddress: null,
  viaMessageId: null,
});

const target = { kind: 'sqs', address: 'https://queue.example/000000000000/orders', messageId: 'm-1' };

describe('brokerNodes', () => {
  it('puts one queue between a send job and the job it became', () => {
    const nodes = brokerNodes([job('s', { bridgeTarget: target }), job('r', { bridgeSource: source('s') })]);

    expect(nodes).toEqual([
      { id: 'broker-in-r', kind: 'sqs', address: target.address, waitMs: 1200, from: 's', to: 'r' },
    ]);
  });

  it('makes the queue the origin when the sender is not in the trace', () => {
    const nodes = brokerNodes([job('r', { bridgeSource: source('elsewhere') })]);

    expect(nodes).toEqual([
      { id: 'broker-in-r', kind: 'sqs', address: target.address, waitMs: 1200, from: null, to: 'r' },
    ]);
  });

  it('draws the target of an unanswered send as a leaf', () => {
    const nodes = brokerNodes([job('s', { bridgeTarget: target }), job('x')]);

    expect(nodes).toEqual([
      { id: 'broker-out-s', kind: 'sqs', address: target.address, waitMs: null, from: 's', to: null },
    ]);
  });

  it('adds nothing for a trace without bridge jobs', () => {
    expect(brokerNodes([job('a'), job('b')])).toEqual([]);
  });
});
