import { describe, expect, it } from 'vitest';
import {
  buildLayoutInput,
  columnOf,
  countMarker,
  edgeLink,
  edgeWidth,
  errorTone,
  formatRate,
  jobListUrl,
  limitsOf,
  MAX_EDGE_WIDTH,
  MIN_EDGE_WIDTH,
  nodeLink,
  parseJobEdgeFilter,
  toneColor,
  UNATTRIBUTED_LANE,
} from './topologyModel';
import { decodeUrlSafeId } from './urlSafeId';
import type { TopologyEdge, TopologyGraph, TopologyNode } from '@/types/topology';

function node(id: string, kind: TopologyNode['kind'], extra: Partial<TopologyNode> = {}): TopologyNode {
  return {
    id, kind, name: id, fullName: id.slice(id.indexOf(':') + 1), application: null, adapter: null, otherApplications: [], identifiedBy: kind === 'job' ? 'type' : null,
    queues: [], badges: null, count: 1, errors: 0, errorRate: 0, finished: 1, p50Ms: null, p95Ms: null, inFlight: 0, statsSource: 'rows',
    estimated: false, lowerBound: false, successesNotRecorded: false, attempts: null, statuses: null, ...extra,
  };
}

function edge(source: string, target: string, kind: TopologyEdge['kind'], extra: Partial<TopologyEdge> = {}): TopologyEdge {
  return {
    source, target, kind, count: 1, errors: 0, errorRate: 0, finished: 1, p50Ms: null, p95Ms: null, queueWaitP50Ms: null, queueWaitP95Ms: null,
    inFlight: 0, exact: true, estimated: false, lowerBound: false, attempts: null, ...extra,
  };
}

function graph(nodes: TopologyNode[], edges: TopologyEdge[], extra: Partial<TopologyGraph> = {}): TopologyGraph {
  return {
    from: '2026-11-29T11:00:00Z', to: '2026-11-29T12:00:00Z', coveredFrom: '2026-11-29T11:00:00Z', retentionClamped: false, truncated: false,
    adapterRowsTruncated: false, maxJobRows: 20000, retentionSeconds: 86400, application: null, applications: [], foldedNodes: 0,
    nodes, edges, compare: null, ...extra,
  };
}

describe('layout input', () => {
  it('puts entry points left, the outside world right and the rest in between', () => {
    expect(columnOf('endpoint')).toBe('entry');
    expect(columnOf('recurring')).toBe('entry');
    expect(columnOf('external')).toBe('entry');
    expect(columnOf('job')).toBe('middle');
    expect(columnOf('message')).toBe('middle');
    expect(columnOf('adapter')).toBe('outside');
    expect(columnOf('webhook')).toBe('outside');
    expect(columnOf('broker-source')).toBe('entry');
    expect(columnOf('broker-target')).toBe('outside');
  });

  it('groups nodes into alphabetical lanes with the unattributed lane last, and splits cross-lane edges out', () => {
    const input = buildLayoutInput(graph(
      [node('endpoint:a', 'endpoint', { application: 'web' }), node('job:b', 'job', { application: 'api' }), node('job:c', 'job', { application: 'api' }), node('job:d', 'job')],
      [edge('endpoint:a', 'job:b', 'endpoint'), edge('job:b', 'job:c', 'published'), edge('job:c', 'job:d', 'published')],
    ));

    expect(input.lanes.map((x) => x.key)).toEqual(['api', 'web', UNATTRIBUTED_LANE]);
    expect(input.lanes[2].label).toBe('Unattributed');
    expect(input.lanes[0].edges.map((x) => x.target)).toEqual(['job:c']);
    expect(input.crossLaneEdges.map((x) => `${x.source}->${x.target}`)).toEqual(['endpoint:a->job:b', 'job:c->job:d']);
  });

  it('drops edges below the minimum count but keeps their nodes', () => {
    const input = buildLayoutInput(graph([node('job:a', 'job'), node('job:b', 'job')], [edge('job:a', 'job:b', 'published', { count: 2 })]), 5);

    expect(input.lanes[0].nodes).toHaveLength(2);
    expect(input.lanes[0].edges).toHaveLength(0);
  });
});

describe('thickness and colour', () => {
  it('scales thickness logarithmically between the bounds', () => {
    expect(edgeWidth(0, 1000)).toBe(MIN_EDGE_WIDTH);
    expect(edgeWidth(1000, 1000)).toBe(MAX_EDGE_WIDTH);
    const ten = edgeWidth(10, 1000);
    const hundred = edgeWidth(100, 1000);
    expect(ten).toBeGreaterThan(MIN_EDGE_WIDTH);
    expect(hundred).toBeGreaterThan(ten);
    expect(hundred).toBeLessThan(MAX_EDGE_WIDTH);
  });

  it('colours by error rate: under 1 % neutral, 1-5 % amber, 5 % and up red, none without finished work', () => {
    expect(errorTone(null)).toBe('none');
    expect(errorTone(0)).toBe('ok');
    expect(errorTone(0.0099)).toBe('ok');
    expect(errorTone(0.01)).toBe('warn');
    expect(errorTone(0.0499)).toBe('warn');
    expect(errorTone(0.05)).toBe('bad');
    expect(toneColor('bad')).toBe('var(--destructive)');
    expect(toneColor('ok')).toBe(toneColor('none'));
  });

  it('formats rates', () => {
    expect(formatRate(null)).toBe('–');
    expect(formatRate(0.0005)).toBe('<0.1%');
    expect(formatRate(0.025)).toBe('2.5%');
  });
});

describe('markers', () => {
  it('marks lower bounds with ≥ (wins over ≈), scaled counts with ≈, exact counts with nothing', () => {
    expect(countMarker({ estimated: false, lowerBound: false })).toBe('');
    expect(countMarker({ estimated: true, lowerBound: false })).toBe('≈');
    expect(countMarker({ estimated: true, lowerBound: true })).toBe('≥');
  });

  it('lists every limit that applies, including the approximate-edge note', () => {
    const limits = limitsOf(graph([node('adapter:a.b', 'adapter', { estimated: true })], [edge('job:x', 'adapter:a.b', 'call', { exact: false })], {
      retentionClamped: true, truncated: true, coveredFrom: '2026-11-29T11:30:00Z', foldedNodes: 3,
    }));

    expect(limits.some((x) => x.includes('retention'))).toBe(true);
    expect(limits.some((x) => x.includes('last 30 min'))).toBe(true);
    expect(limits.some((x) => x.includes('≈'))).toBe(true);
    expect(limits.some((x) => x.includes('Dashed'))).toBe(true);
    expect(limits.some((x) => x.includes('3 low-traffic'))).toBe(true);
  });

  it('lists nothing for a clean graph', () => {
    expect(limitsOf(graph([node('job:a', 'job')], []))).toEqual([]);
  });
});

describe('links', () => {
  const message = node('message:Shop.OrderPlaced', 'message');
  const handler = node('job:Shop.BillingHandler', 'job', { identifiedBy: 'handler' });
  const ship = node('job:Shop.Ship', 'job');
  const g = graph([message, handler, ship, node('endpoint:POST api/orders', 'endpoint'), node('adapter:stripe.Charge', 'adapter', { adapter: 'stripe' })], [
    edge(message.id, handler.id, 'routed'),
    edge(handler.id, ship.id, 'published'),
    edge(handler.id, 'adapter:stripe.Charge', 'call', { exact: false }),
  ]);

  it('opens a routed handler as its message type narrowed to the handler', () => {
    expect(nodeLink(handler, g)).toBe('/jobs/by-type/Shop.OrderPlaced?handler=Shop.BillingHandler&anyVersion=true');
  });

  it('opens an endpoint by its url-safe route id and an adapter by its name', () => {
    const endpointUrl = nodeLink(g.nodes[3], g)!;
    expect(decodeUrlSafeId(endpointUrl.split('/')[2])).toBe('POST api/orders');
    expect(nodeLink(g.nodes[4], g)).toBe('/adapters/stripe');
  });

  it('opens a broker node on its queue page, and on the Bridges list without an id', () => {
    expect(nodeLink(node('broker-source:sqs:q', 'broker-source', { queueId: 'a1b2' }), g)).toBe('/bridges/a1b2');
    expect(nodeLink(node('broker-target:sqs:q', 'broker-target'), g)).toBe('/bridges');
  });

  it('opens a published edge from a handler as the job list filtered to that publisher and the window', () => {
    const url = new URL(edgeLink(g.edges[1], g)!, 'http://x');

    expect(url.pathname).toBe('/jobs/by-type/Shop.Ship');
    expect(url.searchParams.get('spawnedByHandler')).toBe('Shop.BillingHandler');
    expect(url.searchParams.get('from')).toBe(g.coveredFrom);
    expect(url.searchParams.get('to')).toBe(g.to);
    expect(url.searchParams.get('anyVersion')).toBe('true');
  });

  it('opens a routed edge as the message type, its parent type and the handler', () => {
    const url = new URL(edgeLink(g.edges[0], g)!, 'http://x');

    expect(url.pathname).toBe('/jobs/by-type/Shop.OrderPlaced');
    expect(url.searchParams.get('parentType')).toBe('Shop.OrderPlaced');
    expect(url.searchParams.get('parentKind')).toBe('Message');
    expect(url.searchParams.get('handler')).toBe('Shop.BillingHandler');
  });

  // Adapter names may contain dots ('api.stripe.com'): the link uses the node's adapter, never a split of its name.
  it('opens an adapter whose name has dots by its own name', () => {
    const dotted = node('adapter:api.stripe.com.POST /v1/charges', 'adapter', { adapter: 'api.stripe.com' });

    expect(nodeLink(dotted, graph([dotted], []))).toBe('/adapters/api.stripe.com');
  });

  // An unnamed batch stores no Type: its edge filters on a nameless batch parent, not on a placeholder name.
  it('opens an edge from an unnamed batch with the parent-unnamed filter', () => {
    const batch = node('batch:', 'batch', { fullName: '', name: 'Unnamed batch' });
    const child = node('job:Shop.ImportRow', 'job');
    const b = graph([batch, child], [edge(batch.id, child.id, 'batch')]);
    const url = new URL(edgeLink(b.edges[0], b)!, 'http://x');

    expect(url.searchParams.get('parentKind')).toBe('Batch');
    expect(url.searchParams.get('parentUnnamed')).toBe('true');
    expect(url.searchParams.has('parentType')).toBe(false);
  });

  it('opens a call edge as the adapter page', () => {
    expect(edgeLink(g.edges[2], g)).toBe('/adapters/stripe');
  });

  it('opens each routed edge of a handler of two message types as its own message type', () => {
    const second = node('message:Shop.OrderCancelled', 'message');
    const multi = graph([message, second, handler], [edge(message.id, handler.id, 'routed'), edge(second.id, handler.id, 'routed')]);
    const url = new URL(edgeLink(multi.edges[1], multi)!, 'http://x');

    expect(url.pathname).toBe('/jobs/by-type/Shop.OrderCancelled');
    expect(url.searchParams.get('parentType')).toBe('Shop.OrderCancelled');
    expect(url.searchParams.get('handler')).toBe('Shop.BillingHandler');
    expect(nodeLink(handler, multi)).toBeNull();
  });

  it('round-trips the edge filter through the job list query string', () => {
    const url = new URL(jobListUrl('Shop.Ship', { spawnedByType: 'Shop.PlaceOrder', from: 'a', to: 'b' }), 'http://x');

    expect(parseJobEdgeFilter(url.searchParams)).toEqual({ spawnedByType: 'Shop.PlaceOrder', from: 'a', to: 'b' });
    expect(parseJobEdgeFilter(new URLSearchParams('page=2'))).toBeUndefined();
  });
});
