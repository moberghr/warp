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
      { id: 'broker-in-r', kind: 'sqs', address: target.address, waitMs: 1200, from: 's', to: 'r', viaKind: null, viaAddress: null },
    ]);
  });

  it('makes the queue the origin when the sender is not in the trace', () => {
    const nodes = brokerNodes([job('r', { bridgeSource: source('elsewhere') })]);

    expect(nodes).toEqual([
      { id: 'broker-in-r', kind: 'sqs', address: target.address, waitMs: 1200, from: null, to: 'r', viaKind: null, viaAddress: null },
    ]);
  });

  it('draws the target of an unanswered send as a leaf', () => {
    const nodes = brokerNodes([job('s', { bridgeTarget: target }), job('x')]);

    expect(nodes).toEqual([
      { id: 'broker-out-s', kind: 'sqs', address: target.address, waitMs: null, from: 's', to: null },
    ]);
  });

  it('keeps the topic a message came through before the queue', () => {
    const topic = 'arn:aws:sns:us-east-1:000000000000:order-events';
    const nodes = brokerNodes([
      job('s', { bridgeTarget: { kind: 'sns', address: topic, messageId: 'n-1' } }),
      job('r', { bridgeSource: { ...source('s'), viaKind: 'sns', viaAddress: topic, viaMessageId: 'n-1' } }),
    ]);

    expect(nodes).toEqual([
      { id: 'broker-in-r', kind: 'sqs', address: target.address, waitMs: 1200, from: 's', to: 'r', viaKind: 'sns', viaAddress: topic },
    ]);
  });

  it('adds nothing for a trace without bridge jobs', () => {
    expect(brokerNodes([job('a'), job('b')])).toEqual([]);
  });
});
