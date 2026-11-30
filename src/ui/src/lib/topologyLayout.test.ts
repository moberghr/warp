import { describe, expect, it } from 'vitest';
import { layoutTopology, NODE_HEIGHT, NODE_WIDTH, COLUMN_GAP } from './topologyLayout';
import { buildLayoutInput } from './topologyModel';
import { demoTopology } from '@/demo/data/topology';

describe('topology layout', () => {
  const graph = demoTopology({ range: '1h' });
  const layout = layoutTopology(buildLayoutInput(graph));
  const x = (id: string) => layout.nodes.find((n) => n.id === id)!.x;

  it('positions every node once', () => {
    expect(layout.nodes).toHaveLength(graph.nodes.length);
    expect(new Set(layout.nodes.map((n) => n.id)).size).toBe(graph.nodes.length);
  });

  it('pins entry points to the first column and the outside world to one last column', () => {
    const column = NODE_WIDTH + COLUMN_GAP;
    expect(x('endpoint:POST /orders')).toBe(0);
    expect(x('recurring:Inventory Sync')).toBe(0);
    const outside = graph.nodes.filter((n) => n.kind === 'adapter' || n.kind === 'webhook').map((n) => x(n.id));
    expect(new Set(outside).size).toBe(1);
    expect(outside[0]).toBe(Math.max(...layout.nodes.map((n) => n.x)));
    expect(outside[0] % column).toBe(0);
  });

  it('orders the middle by the flow: message before its handlers before what they publish', () => {
    const message = x('message:Acme.Orders.OrderPlaced, Acme.Orders');
    const handler = x('job:Acme.Payments.ChargePaymentHandler, Acme.Payments');
    const published = x('job:Acme.Shipping.ShipItemRequest, Acme.Shipping');
    expect(message).toBeLessThan(handler);
    expect(handler).toBeLessThan(published);
  });

  it('stacks one band per application without overlap', () => {
    expect(layout.showLanes).toBe(true);
    expect(layout.lanes.map((l) => l.key)).toEqual(['checkout-worker', 'orders-api']);
    const [first, second] = layout.lanes;
    expect(second.y).toBeGreaterThanOrEqual(first.y + first.height);
    for (const lane of layout.lanes) {
      const ids = graph.nodes.filter((n) => (n.application ?? '') === lane.key).map((n) => n.id);
      for (const id of ids) {
        const y = layout.nodes.find((n) => n.id === id)!.y;
        expect(y).toBeGreaterThanOrEqual(lane.y);
        expect(y).toBeLessThan(lane.y + lane.height);
      }
    }
  });

  // SendConfirmationHandler → order.completed skips the column ShipItemRequest sits in: the straight edge must not
  // run through ShipItemRequest, or it reads as ShipItemRequest sending the webhook.
  it('keeps a column-skipping edge clear of the nodes in the columns it passes', () => {
    const y = (id: string) => layout.nodes.find((n) => n.id === id)!.y;
    const sender = y('job:Acme.Notifications.SendConfirmationHandler, Acme.Notifications') + NODE_HEIGHT / 2;
    const webhook = y('webhook:order.completed') + NODE_HEIGHT / 2;
    const between = y('job:Acme.Shipping.ShipItemRequest, Acme.Shipping');
    const low = Math.min(sender, webhook);
    const high = Math.max(sender, webhook);

    expect(between + NODE_HEIGHT <= low || between >= high).toBe(true);
  });

  it('draws no bands when everything sits in one lane', () => {
    const single = layoutTopology(buildLayoutInput({ nodes: graph.nodes.map((n) => ({ ...n, application: null })), edges: graph.edges }));
    expect(single.showLanes).toBe(false);
  });
});
