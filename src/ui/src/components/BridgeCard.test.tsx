import { describe, it, expect } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { State } from '@/types';
import type { JobBridgeSourceModel } from '@/types';
import { BridgeBadges, BridgeCard } from './BridgeCard';

const source: JobBridgeSourceModel = {
  kind: 'sqs',
  address: 'https://queue.example/000000000000/orders',
  messageId: 'm-1',
  sentAt: '2026-12-01T10:00:00Z',
  waitMs: 3400,
  attempt: 2,
  senderJobId: '11111111-1111-1111-1111-111111111111',
  senderJob: null,
  viaKind: 'sns',
  viaAddress: 'arn:example:order-placed',
  viaMessageId: 'n-1',
};

const renderIn = (node: React.ReactNode) => render(<MemoryRouter>{node}</MemoryRouter>);

describe('BridgeBadges', () => {
  it('names the source and the target by kind and short name', () => {
    renderIn(<BridgeBadges source={source} target={{ kind: 'sns', address: 'arn:example:audit', messageId: null }} />);

    expect(screen.getByTestId('bridge-received-badge').textContent).toBe('Received from SQS orders');
    expect(screen.getByTestId('bridge-sent-badge').textContent).toBe('Sent to SNS audit');
  });

  it('renders nothing for a job no bridge touched', () => {
    const { container } = renderIn(<BridgeBadges />);

    expect(container.textContent).toBe('');
  });
});

describe('BridgeCard', () => {
  it('shows the wait, the via envelope and the attempt', () => {
    renderIn(<BridgeCard source={source} />);

    expect(screen.getByTestId('bridge-wait').textContent).toContain('3.4s');
    expect(screen.getByText('SNS order-placed')).toBeTruthy();
    expect(screen.getByText('Delivery attempt:').parentElement?.textContent).toBe('Delivery attempt: 2');
  });

  it('shows a send job its target address and message id, and no source facts', () => {
    renderIn(<BridgeCard target={{ kind: 'sns', address: 'arn:aws:sns:eu-west-1:000000000000:order-events', messageId: 'sns-1' }} />);

    expect(screen.getByText('Sent to:').parentElement?.textContent).toBe('Sent to: arn:aws:sns:eu-west-1:000000000000:order-events');
    expect(screen.getByText('Message id:').parentElement?.textContent).toBe('Message id: sns-1');
    expect(screen.queryByTestId('bridge-wait')).toBeNull();
    expect(screen.queryByTestId('bridge-sender')).toBeNull();
  });

  it('renders nothing for a job no bridge touched', () => {
    const { container } = renderIn(<BridgeCard />);

    expect(container.textContent).toBe('');
  });

  it('shows a sender in another database as text', () => {
    renderIn(<BridgeCard source={source} />);

    const sender = screen.getByTestId('bridge-sender');
    expect(sender.querySelector('a')).toBeNull();
    expect(sender.textContent).toContain(source.senderJobId);
  });

  it('links a sender in this database to its job', () => {
    const senderJob = { id: source.senderJobId!, kind: 1, currentState: State.Completed, type: 'Shop.OrderPlaced', handlerType: null };
    renderIn(<BridgeCard source={{ ...source, senderJob }} />);

    const link = screen.getByTestId('bridge-sender').querySelector('a');
    expect(link?.getAttribute('href')).toBe(`/detail/${source.senderJobId}`);
  });

  it('hides the attempt on a first delivery', () => {
    renderIn(<BridgeCard source={{ ...source, attempt: 1 }} />);

    expect(screen.queryByText('Delivery attempt:')).toBeNull();
  });
});
