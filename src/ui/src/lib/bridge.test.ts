import { describe, it, expect } from 'vitest';
import { bridgeEndpointLabel, bridgeEndpointName, bridgeKindLabel, formatBrokerWait } from './bridge';

describe('bridge display helpers', () => {
  it('names a queue URL by its last path segment', () => {
    expect(bridgeEndpointName('https://queue.example/000000000000/orders')).toBe('orders');
  });

  it('names a colon-separated id by its last part', () => {
    expect(bridgeEndpointName('arn:aws:sns:eu-west-1:000000000000:order-placed')).toBe('order-placed');
  });

  it('ignores a trailing slash', () => {
    expect(bridgeEndpointName('https://queue.example/q1/')).toBe('q1');
  });

  it('keeps a plain name', () => {
    expect(bridgeEndpointName('orders')).toBe('orders');
  });

  it('upper-cases short kinds only', () => {
    expect(bridgeKindLabel('sqs')).toBe('SQS');
    expect(bridgeKindLabel('servicebus')).toBe('servicebus');
  });

  it('labels an endpoint with kind and name', () => {
    expect(bridgeEndpointLabel('sns', 'arn:x:orders')).toBe('SNS orders');
  });

  it('rounds waits by size', () => {
    expect(formatBrokerWait(850)).toBe('850ms');
    expect(formatBrokerWait(3400)).toBe('3.4s');
    expect(formatBrokerWait(125_000)).toBe('2m 5s');
    expect(formatBrokerWait(3_780_000)).toBe('1h 3m');
  });
});
