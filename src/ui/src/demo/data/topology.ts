// Deterministic demo fixture for the topology page (§8.35): the shop's request → message → handlers → outside world
// flow across two applications, plus a recurring job and a root job with no known source. It exercises every marker
// the page draws: an approximate (dashed) call edge, an estimated (≈) one from a sampled adapter, a lower-bound (≥)
// endpoint edge, a collapsed webhook node, badges, and a previous window for compare. Typed against the real DTOs.
import { ago } from './history';
import type { TopologyEdge, TopologyGraph, TopologyNode, TopologySnapshot } from '@/types/topology';

const API = 'orders-api';
const WORKER = 'checkout-worker';

const ORDER_PLACED = 'Acme.Orders.OrderPlaced, Acme.Orders';

function node(partial: Partial<TopologyNode> & Pick<TopologyNode, 'id' | 'kind' | 'name' | 'fullName' | 'count'>): TopologyNode {
  return {
    application: null,
    adapter: partial.kind === 'adapter' ? partial.fullName.slice(0, partial.fullName.indexOf('.')) : null,
    otherApplications: [],
    identifiedBy: partial.kind === 'job' ? 'type' : null,
    queues: partial.kind === 'job' ? ['default'] : [],
    badges: null,
    errors: 0,
    errorRate: partial.count > 0 ? 0 : null,
    finished: partial.count - (partial.inFlight ?? 0),
    p50Ms: null,
    p95Ms: null,
    inFlight: 0,
    statsSource: 'rows',
    estimated: false,
    lowerBound: false,
    successesNotRecorded: false,
    attempts: null,
    statuses: null,
    ...partial,
  };
}

function edge(partial: Partial<TopologyEdge> & Pick<TopologyEdge, 'source' | 'target' | 'kind' | 'count'>): TopologyEdge {
  return {
    errors: 0,
    errorRate: partial.count > 0 ? 0 : null,
    finished: partial.count - (partial.inFlight ?? 0),
    p50Ms: null,
    p95Ms: null,
    queueWaitP50Ms: null,
    queueWaitP95Ms: null,
    inFlight: 0,
    exact: true,
    estimated: false,
    lowerBound: false,
    attempts: null,
    ...partial,
  };
}

export const demoTopologyNodes: TopologyNode[] = [
  node({ id: 'endpoint:POST /orders', kind: 'endpoint', name: 'POST /orders', fullName: 'POST /orders', application: API, count: 4210, errors: 21, errorRate: 21 / 4210, p50Ms: 38, p95Ms: 142, badges: { slo: null, circuitOpen: false, openIssues: 1, backlog: null } }),
  node({ id: `message:${ORDER_PLACED}`, kind: 'message', name: 'OrderPlaced', fullName: ORDER_PLACED, application: API, count: 1630 }),
  node({ id: 'job:Acme.Inventory.ReserveStockHandler, Acme.Inventory', kind: 'job', name: 'ReserveStockHandler', fullName: 'Acme.Inventory.ReserveStockHandler, Acme.Inventory', identifiedBy: 'handler', application: WORKER, count: 1630, errors: 4, errorRate: 4 / 1630, p50Ms: 22, p95Ms: 91 }),
  node({ id: 'job:Acme.Payments.ChargePaymentHandler, Acme.Payments', kind: 'job', name: 'ChargePaymentHandler', fullName: 'Acme.Payments.ChargePaymentHandler, Acme.Payments', identifiedBy: 'handler', application: WORKER, count: 1630, errors: 41, errorRate: 41 / 1630, p50Ms: 310, p95Ms: 1240, badges: { slo: 'Warning', circuitOpen: false, openIssues: 2, backlog: 37 } }),
  node({ id: 'job:Acme.Notifications.SendConfirmationHandler, Acme.Notifications', kind: 'job', name: 'SendConfirmationHandler', fullName: 'Acme.Notifications.SendConfirmationHandler, Acme.Notifications', identifiedBy: 'handler', application: WORKER, count: 1630, p50Ms: 15, p95Ms: 48 }),
  node({ id: 'job:Acme.Shipping.ShipItemRequest, Acme.Shipping', kind: 'job', name: 'ShipItemRequest', fullName: 'Acme.Shipping.ShipItemRequest, Acme.Shipping', application: WORKER, count: 1589, errors: 112, errorRate: 112 / 1589, p50Ms: 640, p95Ms: 2900, inFlight: 12, badges: { slo: 'Breaching', circuitOpen: true, openIssues: 3, backlog: 37 } }),
  node({ id: 'recurring:Inventory Sync', kind: 'recurring', name: 'Inventory Sync', fullName: 'Inventory Sync', application: WORKER, count: 4 }),
  node({ id: 'job:Acme.Inventory.SyncInventoryRequest, Acme.Inventory', kind: 'job', name: 'SyncInventoryRequest', fullName: 'Acme.Inventory.SyncInventoryRequest, Acme.Inventory', application: WORKER, count: 4, p50Ms: 8200, p95Ms: 11_400 }),
  node({ id: `external:${WORKER}`, kind: 'external', name: 'external', fullName: 'external', application: WORKER, count: 26 }),
  node({ id: 'job:Acme.Reports.GenerateReportRequest, Acme.Reports', kind: 'job', name: 'GenerateReportRequest', fullName: 'Acme.Reports.GenerateReportRequest, Acme.Reports', application: WORKER, count: 26, errors: 1, errorRate: 1 / 26, p50Ms: 1900, p95Ms: 4700 }),
  node({ id: 'adapter:stripe.CreatePaymentIntent', kind: 'adapter', name: 'stripe.CreatePaymentIntent', fullName: 'stripe.CreatePaymentIntent', application: WORKER, count: 1630, errors: 39, errorRate: 39 / 1630, p50Ms: 168, p95Ms: 690 }),
  node({ id: 'adapter:geocoder.Lookup', kind: 'adapter', name: 'geocoder.Lookup', fullName: 'geocoder.Lookup', application: WORKER, count: 3180, errors: 6, errorRate: 6 / 3180, p50Ms: 44, p95Ms: 120, estimated: true }),
  node({ id: 'webhook:order.completed', kind: 'webhook', name: 'order.completed', fullName: 'order.completed', application: WORKER, count: 1630, errors: 3, errorRate: 3 / 1624, p50Ms: 210, p95Ms: 880, inFlight: 6, attempts: 1702, statuses: { Delivered: 1621, Pending: 6, Exhausted: 3 } }),
];

export const demoTopologyEdges: TopologyEdge[] = [
  edge({ source: 'endpoint:POST /orders', target: `message:${ORDER_PLACED}`, kind: 'endpoint', count: 1630, lowerBound: true }),
  edge({ source: `message:${ORDER_PLACED}`, target: 'job:Acme.Inventory.ReserveStockHandler, Acme.Inventory', kind: 'routed', count: 1630, errors: 4, errorRate: 4 / 1630, p50Ms: 22, p95Ms: 91, queueWaitP50Ms: 40, queueWaitP95Ms: 210 }),
  edge({ source: `message:${ORDER_PLACED}`, target: 'job:Acme.Payments.ChargePaymentHandler, Acme.Payments', kind: 'routed', count: 1630, errors: 41, errorRate: 41 / 1630, p50Ms: 310, p95Ms: 1240, queueWaitP50Ms: 55, queueWaitP95Ms: 380 }),
  edge({ source: `message:${ORDER_PLACED}`, target: 'job:Acme.Notifications.SendConfirmationHandler, Acme.Notifications', kind: 'routed', count: 1630, p50Ms: 15, p95Ms: 48, queueWaitP50Ms: 38, queueWaitP95Ms: 190 }),
  edge({ source: 'job:Acme.Payments.ChargePaymentHandler, Acme.Payments', target: 'job:Acme.Shipping.ShipItemRequest, Acme.Shipping', kind: 'published', count: 1589, errors: 112, errorRate: 112 / 1589, p50Ms: 640, p95Ms: 2900, queueWaitP50Ms: 900, queueWaitP95Ms: 8400, inFlight: 12 }),
  edge({ source: 'job:Acme.Payments.ChargePaymentHandler, Acme.Payments', target: 'adapter:stripe.CreatePaymentIntent', kind: 'call', count: 1630, errors: 39, errorRate: 39 / 1630, p50Ms: 168, p95Ms: 690, exact: false }),
  edge({ source: 'job:Acme.Shipping.ShipItemRequest, Acme.Shipping', target: 'adapter:geocoder.Lookup', kind: 'call', count: 3180, errors: 6, errorRate: 6 / 3180, p50Ms: 44, p95Ms: 120, exact: false, estimated: true }),
  edge({ source: 'job:Acme.Notifications.SendConfirmationHandler, Acme.Notifications', target: 'webhook:order.completed', kind: 'webhook', count: 1630, errors: 3, errorRate: 3 / 1624, p50Ms: 210, p95Ms: 880, inFlight: 6, attempts: 1702 }),
  edge({ source: 'recurring:Inventory Sync', target: 'job:Acme.Inventory.SyncInventoryRequest, Acme.Inventory', kind: 'recurring', count: 4, p50Ms: 8200, p95Ms: 11_400 }),
  edge({ source: `external:${WORKER}`, target: 'job:Acme.Reports.GenerateReportRequest, Acme.Reports', kind: 'external', count: 26, errors: 1, errorRate: 1 / 26, p50Ms: 1900, p95Ms: 4700 }),
];

/** The previous window: a little quieter, and without the geocoder calls (so they show as new). */
function previousSnapshot(): { nodes: Record<string, TopologySnapshot>; edges: Record<string, TopologySnapshot> } {
  const nodes = Object.fromEntries(
    demoTopologyNodes
      .filter((x) => x.id !== 'adapter:geocoder.Lookup')
      .map((x) => [x.id, { count: Math.round(x.count * 0.9), errorRate: x.errorRate === null ? null : x.errorRate * 0.7, p95Ms: x.p95Ms }]),
  );
  const edges = Object.fromEntries(
    demoTopologyEdges
      .filter((x) => x.target !== 'adapter:geocoder.Lookup')
      .map((x) => [`${x.source}->${x.target}:${x.kind}`, { count: Math.round(x.count * 0.9), errorRate: x.errorRate === null ? null : x.errorRate * 0.7, p95Ms: x.p95Ms }]),
  );

  return { nodes, edges };
}

/** Serves GET /topology: the application filter keeps that lane plus one hop, like the server. */
export function demoTopology(params: Record<string, unknown>): TopologyGraph {
  const application = typeof params.application === 'string' && params.application ? params.application : null;
  let nodes = demoTopologyNodes;
  let edges = demoTopologyEdges;
  if (application) {
    const lane = new Set(nodes.filter((x) => x.application === application).map((x) => x.id));
    edges = edges.filter((x) => lane.has(x.source) || lane.has(x.target));
    const kept = new Set([...lane, ...edges.flatMap((x) => [x.source, x.target])]);
    nodes = nodes.filter((x) => kept.has(x.id));
  }

  const range = typeof params.range === 'string' ? params.range : '1h';
  const minutes = range === '15m' ? 15 : range === '6h' ? 360 : range === '24h' ? 1440 : 60;
  const previous = params.compare === 'previous' ? previousSnapshot() : null;

  return {
    from: ago(minutes),
    to: ago(0),
    coveredFrom: ago(minutes),
    retentionClamped: false,
    truncated: false,
    adapterRowsTruncated: false,
    maxJobRows: 20_000,
    retentionSeconds: 86_400,
    application,
    applications: [API, WORKER],
    foldedNodes: 0,
    nodes,
    edges,
    compare: previous && { from: ago(minutes * 2), to: ago(minutes), truncated: false, ...previous },
  };
}
