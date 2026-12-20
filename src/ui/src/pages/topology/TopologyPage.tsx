import { useMemo, useState } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import {
  ReactFlow,
  Controls,
  Background,
  BackgroundVariant,
  Handle,
  Position,
  MarkerType,
  type Edge,
  type Node,
  type NodeProps,
  type NodeTypes,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';
import {
  AlertTriangle,
  ArrowDownToLine,
  Briefcase,
  Bug,
  Cable,
  Gauge,
  Globe,
  Inbox,
  Layers,
  Mail,
  RefreshCw,
  Send,
  Webhook,
  Zap,
} from 'lucide-react';
import * as api from '@/api';
import { DASHBOARD_LOCALE } from '@/utils/format';
import { LoadingState, ErrorState } from '@/components/PageState';
import { Card, CardContent } from '@/components/ui/card';
import {
  buildLayoutInput,
  countMarker,
  delta,
  edgeKey,
  edgeLink,
  edgeWidth,
  errorTone,
  formatCount,
  formatMs,
  formatRate,
  limitsOf,
  nodeLink,
  toneColor,
} from '@/lib/topologyModel';
import { layoutTopology, NODE_HEIGHT, NODE_WIDTH } from '@/lib/topologyLayout';
import type { TopologyEdge, TopologyGraph, TopologyNode, TopologyNodeKind, TopologyRange } from '@/types/topology';
import { queryKeys } from '@/lib/queryClient';

const RANGES: { value: TopologyRange; label: string; seconds: number }[] = [
  { value: '15m', label: '15 min', seconds: 900 },
  { value: '1h', label: '1 h', seconds: 3600 },
  { value: '6h', label: '6 h', seconds: 21_600 },
  { value: '24h', label: '24 h', seconds: 86_400 },
];

const REFRESH_MS = 30_000;

function kindIcon(kind: TopologyNodeKind) {
  const className = 'h-4 w-4 text-muted-foreground shrink-0';
  switch (kind) {
    case 'endpoint':
      return <ArrowDownToLine className={className} />;
    case 'recurring':
      return <RefreshCw className={className} />;
    case 'external':
      return <Zap className={className} />;
    case 'message':
      return <Mail className={className} />;
    case 'batch':
      return <Layers className={className} />;
    case 'adapter':
      return <Cable className={className} />;
    case 'webhook':
      return <Webhook className={className} />;
    case 'broker-source':
      return <Inbox className={className} />;
    case 'broker-target':
      return <Send className={className} />;
    default:
      return <Briefcase className={className} />;
  }
}

interface TopologyNodeData {
  node: TopologyNode;
  previousCount?: number;
  comparing: boolean;
  selected: boolean;
}

function TopologyNodeCard({ data }: NodeProps) {
  const { node, previousCount, comparing, selected } = data as unknown as TopologyNodeData;
  const tone = errorTone(node.errorRate);
  const change = comparing ? delta(node.count, previousCount) : null;

  return (
    <div
      className={`rounded-lg border bg-card px-3 py-2 shadow-sm transition-colors hover:border-primary ${selected ? 'ring-2 ring-primary border-primary' : ''} ${tone === 'bad' ? 'border-destructive' : ''}`}
      style={{ width: NODE_WIDTH, minHeight: NODE_HEIGHT }}
    >
      <Handle type="target" position={Position.Left} className="!opacity-0" />
      <div className="flex items-center gap-2">
        {kindIcon(node.kind)}
        <span className="truncate text-sm font-medium" title={node.fullName}>{node.name}</span>
      </div>
      <div className="mt-1 flex items-center gap-3 text-xs text-muted-foreground tabular-nums">
        <span title={node.estimated ? 'Scaled up from sampled rows' : 'From the rows in the window'}>
          {countMarker(node)}{formatCount(node.count)}
        </span>
        <span className={tone === 'bad' ? 'text-destructive' : tone === 'warn' ? 'text-amber-600 dark:text-amber-400' : ''}>{formatRate(node.errorRate)}</span>
        {node.p95Ms !== null && <span>p95 {formatMs(node.p95Ms)}</span>}
        {comparing && (
          <span className={change === null ? 'text-muted-foreground' : change > 0 ? 'text-foreground' : 'text-muted-foreground'}>
            {previousCount === undefined ? 'new' : change === null ? '' : `${change > 0 ? '+' : ''}${Math.round(change * 100)}%`}
          </span>
        )}
      </div>
      <Badges node={node} />
      <Handle type="source" position={Position.Right} className="!opacity-0" />
    </div>
  );
}

function Badges({ node }: { node: TopologyNode }) {
  const badges = node.badges;
  const chips: { key: string; label: string; className: string; icon: React.ReactNode }[] = [];
  if (badges?.slo && badges.slo !== 'Healthy') {
    chips.push({
      key: 'slo',
      label: `SLO ${badges.slo}`,
      className: badges.slo === 'Breaching' ? 'text-destructive border-destructive/40' : 'text-amber-600 border-amber-500/40 dark:text-amber-400',
      icon: <Gauge className="h-3 w-3" />,
    });
  }
  if (badges?.circuitOpen) {
    chips.push({ key: 'cb', label: 'Circuit open', className: 'text-destructive border-destructive/40', icon: <AlertTriangle className="h-3 w-3" /> });
  }
  if (badges && badges.openIssues > 0) {
    chips.push({ key: 'issues', label: `${badges.openIssues} issue${badges.openIssues === 1 ? '' : 's'}`, className: 'text-muted-foreground', icon: <Bug className="h-3 w-3" /> });
  }
  if (badges?.backlog) {
    chips.push({ key: 'backlog', label: `${formatCount(badges.backlog)} queued`, className: 'text-muted-foreground', icon: <Layers className="h-3 w-3" /> });
  }
  if (node.successesNotRecorded) {
    chips.push({ key: 'failures', label: 'failures only', className: 'text-muted-foreground', icon: <AlertTriangle className="h-3 w-3" /> });
  }
  if (chips.length === 0) return null;

  return (
    <div className="mt-1.5 flex flex-wrap gap-1">
      {chips.map((x) => (
        <span key={x.key} className={`inline-flex items-center gap-1 rounded border px-1.5 py-0.5 text-[10px] ${x.className}`}>
          {x.icon}
          {x.label}
        </span>
      ))}
    </div>
  );
}

function LaneBand({ data }: NodeProps) {
  const { label, width, height } = data as unknown as { label: string; width: number; height: number };

  return (
    <div className="rounded-xl border border-dashed bg-muted/30" style={{ width, height }}>
      <div className="px-4 py-2 text-xs font-semibold uppercase tracking-wide text-muted-foreground">{label}</div>
    </div>
  );
}

const nodeTypes: NodeTypes = { topology: TopologyNodeCard, lane: LaneBand };

type Selection = { kind: 'node'; id: string } | { kind: 'edge'; id: string } | null;

export default function TopologyPage() {
  const navigate = useNavigate();
  const [searchParams, setSearchParams] = useSearchParams();
  const range = (RANGES.find((x) => x.value === searchParams.get('range'))?.value ?? '1h') as TopologyRange;
  const application = searchParams.get('application') ?? '';
  const compare = searchParams.get('compare') === '1';
  const minCount = Number(searchParams.get('min') ?? '0') || 0;
  const [selection, setSelection] = useState<Selection>(null);
  const [hoveredEdge, setHoveredEdge] = useState<string | null>(null);

  const setParam = (key: string, value: string | null) =>
    setSearchParams((prev) => {
      const next = new URLSearchParams(prev);
      if (value === null || value === '') next.delete(key);
      else next.set(key, value);

      return next;
    }, { replace: true });

  const query = useQuery({
    queryKey: queryKeys.topology(range, application, compare),
    queryFn: () => api.getTopology({ range, application: application || undefined, compare }),
    refetchInterval: REFRESH_MS,
    refetchIntervalInBackground: false,
    placeholderData: (previous) => previous,
    retry: false,
  });

  const graph = query.data;
  const flow = useMemo(() => (graph ? toFlow(graph, minCount, compare, selection, hoveredEdge) : null), [graph, minCount, compare, selection, hoveredEdge]);
  const retentionSeconds = graph?.retentionSeconds ?? Number.POSITIVE_INFINITY;
  const rangeSeconds = RANGES.find((x) => x.value === range)!.seconds;
  const maxEdgeCount = Math.max(0, ...(graph?.edges.map((x) => x.count) ?? [0]));

  return (
    <div className="flex h-[calc(100vh-7rem)] flex-col gap-3">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-2xl font-bold">Topology</h1>
          <p className="text-sm text-muted-foreground">What led to what, aggregated from recorded traffic.</p>
        </div>
        <div className="flex flex-wrap items-center gap-3 text-sm">
          <div className="inline-flex rounded-md border p-0.5">
            {RANGES.map((x) => {
              const tooLong = x.seconds > retentionSeconds;

              return (
                <button
                  key={x.value}
                  type="button"
                  disabled={tooLong}
                  title={tooLong ? 'Longer than job retention: completed jobs are already deleted' : undefined}
                  onClick={() => {
                    // A compare that the new range cannot have (it would reach past retention) is dropped with it.
                    setSearchParams((prev) => {
                      const next = new URLSearchParams(prev);
                      next.set('range', x.value);
                      if (x.seconds * 2 > retentionSeconds) next.delete('compare');

                      return next;
                    }, { replace: true });
                  }}
                  className={`rounded px-2.5 py-1 text-xs ${range === x.value ? 'bg-primary text-primary-foreground' : 'hover:bg-accent'} disabled:opacity-40`}
                >
                  {x.label}
                </button>
              );
            })}
          </div>
          <select
            aria-label="Application"
            className="h-8 rounded-md border bg-background px-2 text-xs"
            value={application}
            onChange={(e) => setParam('application', e.target.value)}
          >
            <option value="">All applications</option>
            {(graph?.applications ?? []).map((x) => (
              <option key={x} value={x}>{x}</option>
            ))}
          </select>
          <label
            className="inline-flex items-center gap-1.5 text-xs"
            title={rangeSeconds * 2 > retentionSeconds ? 'The previous window would reach past job retention' : 'Compare with the window just before'}
          >
            <input
              type="checkbox"
              checked={compare}
              disabled={rangeSeconds * 2 > retentionSeconds}
              onChange={(e) => setParam('compare', e.target.checked ? '1' : null)}
            />
            Compare to previous
          </label>
          <label className="inline-flex items-center gap-1.5 text-xs">
            Hide edges below
            <input
              type="range"
              min={0}
              max={Math.max(1, maxEdgeCount)}
              value={Math.min(minCount, Math.max(1, maxEdgeCount))}
              onChange={(e) => setParam('min', e.target.value === '0' ? null : e.target.value)}
            />
            <span className="w-10 tabular-nums">{minCount}</span>
          </label>
        </div>
      </div>

      {graph && <LimitsBanner graph={graph} />}

      <div className="flex min-h-0 flex-1 gap-3">
        <Card className="relative min-h-0 flex-1 overflow-hidden py-0">
          {query.isError && <ErrorState message={errorMessage(query.error)} />}
          {query.isLoading && <LoadingState />}
          {graph && graph.nodes.length === 0 && (
            <div className="flex h-full flex-col items-center justify-center gap-2 p-6 text-center text-sm text-muted-foreground">
              <Globe className="h-8 w-8" />
              <p>No traffic in this window.</p>
              <p className="max-w-md text-xs">
                Jobs, messages and batches always appear. Endpoints need endpoint observability, outbound calls need
                <code className="mx-1">AddAdapters()</code>, and lanes need an <code className="mx-1">ApplicationName</code>.
              </p>
            </div>
          )}
          {flow && graph && graph.nodes.length > 0 && (
            <ReactFlow
              nodes={flow.nodes}
              edges={flow.edges}
              nodeTypes={nodeTypes}
              fitView
              fitViewOptions={{ padding: 0.1 }}
              minZoom={0.1}
              maxZoom={2}
              nodesConnectable={false}
              nodesDraggable={false}
              onNodeClick={(_, node) => node.type === 'topology' && setSelection({ kind: 'node', id: node.id })}
              onEdgeClick={(_, edge) => setSelection({ kind: 'edge', id: edge.id })}
              onEdgeMouseEnter={(_, edge) => setHoveredEdge(edge.id)}
              onEdgeMouseLeave={() => setHoveredEdge(null)}
              onPaneClick={() => setSelection(null)}
              proOptions={{ hideAttribution: true }}
            >
              <Controls className="!bg-card !border !border-border !shadow-sm [&>button]:!bg-card [&>button]:!border-border [&>button]:!fill-foreground [&>button:hover]:!bg-accent" />
              <Background variant={BackgroundVariant.Dots} gap={16} size={1} />
              <Legend />
            </ReactFlow>
          )}
        </Card>
        {graph && selection && (
          <SidePanel graph={graph} selection={selection} compare={compare} onClose={() => setSelection(null)} onOpen={(to) => navigate(to)} />
        )}
      </div>
    </div>
  );
}

function errorMessage(error: unknown): string {
  const data = (error as { response?: { data?: { error?: string } } })?.response?.data;

  return data?.error ?? 'Unable to load the topology';
}

function LimitsBanner({ graph }: { graph: TopologyGraph }) {
  const limits = limitsOf(graph);
  if (limits.length === 0) return null;

  return (
    <div className="rounded-md border border-amber-500/30 bg-amber-500/5 px-3 py-2 text-xs text-muted-foreground">
      <ul className="list-disc space-y-0.5 pl-4">
        {limits.map((x) => (
          <li key={x}>{x}</li>
        ))}
      </ul>
    </div>
  );
}

function Legend() {
  return (
    <div className="absolute right-3 top-3 z-10 space-y-1.5 rounded-lg border bg-card px-3 py-2 text-xs shadow-sm">
      <div className="font-medium">Edges</div>
      <div className="flex items-center gap-2"><span className="inline-block h-0.5 w-6" style={{ background: toneColor('ok') }} /> under 1 % errors</div>
      <div className="flex items-center gap-2"><span className="inline-block h-0.5 w-6" style={{ background: toneColor('warn') }} /> 1–5 %</div>
      <div className="flex items-center gap-2"><span className="inline-block h-0.5 w-6" style={{ background: toneColor('bad') }} /> 5 % and up</div>
      <div className="flex items-center gap-2"><span className="inline-block w-6 border-t-2 border-dashed border-muted-foreground" /> approximate</div>
      <div className="text-muted-foreground">thickness = throughput · hover for counts</div>
      <div className="text-muted-foreground">≈ scaled · ≥ lower bound</div>
    </div>
  );
}

// Edge counts are labelled only on hover or selection: on a fan-out the labels would pile up, and every count is on
// the nodes anyway.
function toFlow(graph: TopologyGraph, minCount: number, comparing: boolean, selection: Selection, hoveredEdge: string | null): { nodes: Node[]; edges: Edge[] } {
  const input = buildLayoutInput(graph, minCount);
  const layout = layoutTopology(input);
  const byId = new Map(graph.nodes.map((x) => [x.id, x]));
  const maxCount = Math.max(0, ...graph.edges.map((x) => x.count));

  const lanes: Node[] = layout.showLanes
    ? layout.lanes.map((lane) => ({
        id: `lane:${lane.key}`,
        type: 'lane',
        position: { x: -40, y: lane.y },
        data: { label: lane.label, width: layout.width + 80, height: lane.height },
        selectable: false,
        draggable: false,
        zIndex: -1,
      }))
    : [];
  const nodes: Node[] = layout.nodes.map((x) => ({
    id: x.id,
    type: 'topology',
    position: { x: x.x, y: x.y },
    data: {
      node: byId.get(x.id)!,
      previousCount: graph.compare?.nodes[x.id]?.count,
      comparing,
      selected: selection?.kind === 'node' && selection.id === x.id,
    } satisfies TopologyNodeData,
  }));

  const edges: Edge[] = [...input.lanes.flatMap((x) => x.edges), ...input.crossLaneEdges].map((edge) => {
    const color = toneColor(errorTone(edge.errorRate));
    const isNew = comparing && graph.compare !== null && graph.compare !== undefined && !(edgeKey(edge) in graph.compare.edges);
    const selected = selection?.kind === 'edge' && selection.id === edgeKey(edge);

    // React Flow sizes markers in stroke-width units: divide so every arrowhead is about 14 px.
    const width = edgeWidth(edge.count, maxCount) + (selected ? 1.5 : 0);
    const arrow = Math.max(4, 14 / width);

    return {
      id: edgeKey(edge),
      source: edge.source,
      target: edge.target,
      label: selected || hoveredEdge === edgeKey(edge) ? `${countMarker(edge)}${formatCount(edge.count)}${isNew ? ' · new' : ''}` : isNew ? 'new' : undefined,
      labelStyle: { fontSize: 10, fill: 'var(--muted-foreground)' },
      labelBgStyle: { fill: 'var(--card)' },
      markerEnd: { type: MarkerType.ArrowClosed, color, width: arrow, height: arrow },
      style: {
        stroke: color,
        strokeWidth: width,
        strokeDasharray: edge.exact ? undefined : '6 4',
        opacity: selected || !selection ? 1 : 0.55,
      },
    } satisfies Edge;
  });

  return { nodes: [...lanes, ...nodes], edges };
}

function SidePanel({
  graph,
  selection,
  compare,
  onClose,
  onOpen,
}: {
  graph: TopologyGraph;
  selection: NonNullable<Selection>;
  compare: boolean;
  onClose: () => void;
  onOpen: (to: string) => void;
}) {
  const node = selection.kind === 'node' ? graph.nodes.find((x) => x.id === selection.id) : undefined;
  const edge = selection.kind === 'edge' ? graph.edges.find((x) => edgeKey(x) === selection.id) : undefined;
  if (!node && !edge) return null;

  const link = node ? nodeLink(node, graph) : edgeLink(edge!, graph);
  const previous = compare ? (node ? graph.compare?.nodes[node.id] : graph.compare?.edges[edgeKey(edge!)]) : undefined;

  return (
    <Card className="w-80 shrink-0 overflow-y-auto">
      <CardContent className="space-y-3 p-4 text-sm">
        <div className="flex items-start justify-between gap-2">
          <div className="min-w-0">
            <div className="text-xs uppercase text-muted-foreground">{node ? node.kind : `${edge!.kind} edge`}</div>
            <div className="break-all font-mono text-xs">{node ? node.fullName : `${edge!.source} → ${edge!.target}`}</div>
          </div>
          <button type="button" onClick={onClose} className="text-xs text-muted-foreground hover:text-foreground">Close</button>
        </div>
        {node ? <NodeStats node={node} /> : <EdgeStats edge={edge!} />}
        {compare && (
          <div className="rounded border p-2 text-xs">
            <div className="mb-1 font-medium">Previous window</div>
            {previous ? (
              <div className="tabular-nums text-muted-foreground">
                {formatCount(previous.count)} · {formatRate(previous.errorRate)} errors · p95 {formatMs(previous.p95Ms)}
              </div>
            ) : (
              <div className="text-muted-foreground">Not present: new in this window.</div>
            )}
          </div>
        )}
        {link && (
          <button type="button" onClick={() => onOpen(link)} className="w-full rounded-md border px-3 py-1.5 text-xs hover:bg-accent">
            {node ? 'Open page' : edge!.kind === 'call' || edge!.kind === 'webhook' ? 'Open page' : 'Open the jobs behind this edge'}
          </button>
        )}
        {node?.kind === 'job' && node.queues.length > 0 && (
          <div className="text-xs text-muted-foreground">Queues: {node.queues.join(', ')}</div>
        )}
        {node && node.otherApplications.length > 0 && (
          <div className="text-xs text-muted-foreground">Also runs in: {node.otherApplications.join(', ')}</div>
        )}
        {node?.badges?.openIssues ? (
          <Link to="/issues" className="block text-xs text-primary hover:underline">{node.badges.openIssues} open issue(s)</Link>
        ) : null}
      </CardContent>
    </Card>
  );
}

function Row({ label, value }: { label: string; value: string }) {
  return (
    <div className="flex justify-between gap-2 text-xs">
      <span className="text-muted-foreground">{label}</span>
      <span className="tabular-nums">{value}</span>
    </div>
  );
}

function NodeStats({ node }: { node: TopologyNode }) {
  return (
    <div className="space-y-1">
      <Row label={node.kind === 'webhook' ? 'Deliveries' : 'Count'} value={`${countMarker(node)}${node.count.toLocaleString(DASHBOARD_LOCALE)}`} />
      <Row label="Errors" value={`${node.errors.toLocaleString(DASHBOARD_LOCALE)} (${formatRate(node.errorRate)})`} />
      <Row label="p50 / p95" value={`${formatMs(node.p50Ms)} / ${formatMs(node.p95Ms)}`} />
      {node.inFlight > 0 && <Row label="In flight" value={node.inFlight.toLocaleString(DASHBOARD_LOCALE)} />}
      {node.attempts !== null && <Row label="Attempts" value={node.attempts.toLocaleString(DASHBOARD_LOCALE)} />}
      {node.statuses && Object.entries(node.statuses).map(([status, count]) => <Row key={status} label={status} value={count.toLocaleString(DASHBOARD_LOCALE)} />)}
      <Row label="Source" value={node.estimated ? 'rows in window, scaled for sampling' : 'rows in window'} />
      {node.application && <Row label="Application" value={node.application} />}
    </div>
  );
}

function EdgeStats({ edge }: { edge: TopologyEdge }) {
  return (
    <div className="space-y-1">
      <Row label={edge.kind === 'webhook' ? 'Deliveries' : 'Count'} value={`${countMarker(edge)}${edge.count.toLocaleString(DASHBOARD_LOCALE)}`} />
      {edge.attempts !== null && <Row label="Attempts" value={edge.attempts.toLocaleString(DASHBOARD_LOCALE)} />}
      <Row label="Errors" value={`${edge.errors.toLocaleString(DASHBOARD_LOCALE)} (${formatRate(edge.errorRate)})`} />
      <Row label="p50 / p95" value={`${formatMs(edge.p50Ms)} / ${formatMs(edge.p95Ms)}`} />
      {edge.queueWaitP50Ms !== null && <Row label="Queue wait p50 / p95" value={`${formatMs(edge.queueWaitP50Ms)} / ${formatMs(edge.queueWaitP95Ms)}`} />}
      {edge.inFlight > 0 && <Row label="In flight" value={edge.inFlight.toLocaleString(DASHBOARD_LOCALE)} />}
      <Row label="Derivation" value={edge.exact ? 'exact (row link)' : 'approximate (trace + time)'} />
    </div>
  );
}
