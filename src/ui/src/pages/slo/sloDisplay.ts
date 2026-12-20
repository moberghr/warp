import { SloComparison, SloGaugeAggregate, SloGaugeAggregateLabel, SloKind, SloState, isRatioKind, type SloObjective } from '@/types/slo';
import { isCountKind } from './sloForm';
import { formatMs } from '@/utils/format';

/** Formats a target/observed value per kind: ratio kinds as a %, latency as a duration (formatMs), depth as a count. */
export function formatObjectiveValue(kind: SloKind, value: number): string {
  if (isRatioKind(kind)) {
    return `${(value * 100).toFixed(2)}%`;
  }
  if (isCountKind(kind)) {
    return `${Math.round(value)}`;
  }
  return formatMs(value);
}

export function formatBudget(budget: number): string {
  return `${Math.round(budget * 100)}%`;
}

/**
 * What an objective's attainment, budget and burn cells may show:
 * - `not-evaluated`: the evaluator has not produced a status yet;
 * - `no-data`: evaluated, but nothing matched the objective in the window — the stored budget and burn are
 *   placeholders, and rendering them would make a NoData objective look healthy;
 * - `values`: real numbers.
 */
/**
 * The error-budget bar's colour, from the state the server evaluated (SloMath) rather than a second copy of its
 * thresholds: an acknowledged objective reads grey beside its "Acknowledged" pill, not red.
 */
export function sloBarColor(state: SloState): string {
  switch (state) {
    case SloState.Breaching: return 'bg-red-500';
    case SloState.Warning: return 'bg-amber-500';
    case SloState.Healthy: return 'bg-green-500';
    default: return 'bg-gray-400';
  }
}

export type SloValueDisplay = 'not-evaluated' | 'no-data' | 'values';

export function sloValueDisplay(objective: Pick<SloObjective, 'evaluated' | 'state'>): SloValueDisplay {
  if (!objective.evaluated) {
    return 'not-evaluated';
  }

  return objective.state === SloState.NoData ? 'no-data' : 'values';
}

/** True only when the attainment, budget, burn and budget bar carry real numbers. */
export function showsSloValues(objective: Pick<SloObjective, 'evaluated' | 'state'>): boolean {
  return sloValueDisplay(objective) === 'values';
}

const DEFAULT_PERCENTILE = 95;

function plain(value: number): string {
  return `${Number(value.toPrecision(7))}`;
}

function percent(fraction: number): string {
  return `${(fraction * 100).toFixed(2)}%`;
}

function points(fraction: number): string {
  return `${(fraction * 100).toFixed(2)} pts`;
}

/**
 * The target cell. A metric latency objective shows its percentile and threshold (in the instrument's unit, which the
 * objective does not know, so no unit is printed); every other kind formats its target value.
 */
export function formatTarget(
  o: Pick<SloObjective, 'kind' | 'targetValue' | 'percentile' | 'comparison' | 'gaugeAggregate' | 'baselineDays'>,
): string {
  if (o.kind === SloKind.MetricGaugeThreshold) {
    const aggregate = SloGaugeAggregateLabel[o.gaugeAggregate ?? SloGaugeAggregate.Average];
    const sign = o.comparison === SloComparison.AtLeast ? '≥' : '≤';

    return `${aggregate} ${sign} ${plain(o.targetValue)} in ${o.percentile ?? DEFAULT_PERCENTILE}%`;
  }
  if (o.kind === SloKind.MetricLatency) {
    return `p${o.percentile ?? DEFAULT_PERCENTILE} ≤ ${plain(o.targetValue)}`;
  }
  if (o.kind === SloKind.WebhookDeliveryLatency) {
    return `${o.percentile ?? DEFAULT_PERCENTILE}% delivered within ${plain(o.targetValue)} min`;
  }
  if (o.kind === SloKind.MetricRatio && o.baselineDays != null) {
    return `a drop of at most ${points(o.targetValue)} from the ${o.baselineDays}-day baseline`;
  }
  if (o.kind === SloKind.MetricVolumeFloor) {
    return `≥ ${percent(o.targetValue)} of baseline`;
  }

  return formatObjectiveValue(o.kind, o.targetValue);
}

/**
 * The observed cell. A metric latency objective's attainment is the share of events within the threshold; a gauge
 * threshold's is the compliant share of the window's observed time.
 */
export function formatObserved(o: Pick<SloObjective, 'kind' | 'targetValue' | 'attainment' | 'baselineDays'>): string {
  if (o.kind === SloKind.MetricGaugeThreshold) {
    return `${percent(o.attainment)} compliant`;
  }
  if (o.kind === SloKind.MetricLatency) {
    return `${percent(o.attainment)} ≤ ${plain(o.targetValue)}`;
  }
  if (o.kind === SloKind.WebhookDeliveryLatency) {
    return `${percent(o.attainment)} delivered within ${plain(o.targetValue)} min`;
  }
  if (o.kind === SloKind.MetricRatio && o.baselineDays != null) {
    return `a drop of ${points(o.attainment)}`;
  }
  if (o.kind === SloKind.MetricVolumeFloor) {
    return `${percent(o.attainment)} of baseline`;
  }

  return formatObjectiveValue(o.kind, o.attainment);
}

/** True for the kinds whose attainment is a share on the right side of a threshold (events, or observed time). */
export function sharesWithinThreshold(kind: SloKind): boolean {
  return kind === SloKind.MetricLatency || kind === SloKind.MetricGaugeThreshold || kind === SloKind.WebhookDeliveryLatency;
}

/**
 * The numeric target a verdict check reports, on the attainment's scale (the server's `DeployVerdictMath.SloTarget`):
 * the required share `percentile / 100` for a metric latency or gauge objective, else the target value.
 */
export function checkTarget(o: Pick<SloObjective, 'kind' | 'targetValue' | 'percentile'>): number {
  return sharesWithinThreshold(o.kind) ? (o.percentile ?? DEFAULT_PERCENTILE) / 100 : o.targetValue;
}

/** The threshold a verdict check carries beside its share: metric latency, gauge and webhook delivery latency objectives. */
export function checkThreshold(o: Pick<SloObjective, 'kind' | 'targetValue'>): number | null {
  return sharesWithinThreshold(o.kind) ? o.targetValue : null;
}
