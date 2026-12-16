// Matching a job type as the jobs-by-type list does, and the page's metrics for it. Pure.

import type { JobExecutionStatModel } from '@/types/applications';

/**
 * Whether a stored job type is the one the jobs-by-type page was opened for, as `GET jobs/by-type` matches it
 * (TypeMatch.ShortNamePattern): the same name, or, for a name given without any assembly part (an issue's culprit,
 * `Shop.Jobs.SendEmail`), a stored assembly-qualified name that continues with a comma right after it. So
 * `Shop.Jobs.SendEmailLater, Shop` is another type.
 */
export function matchesJobType(stored: string, type: string): boolean {
  if (stored === type) return true;

  return type !== '' && !type.includes(',') && stored.startsWith(`${type},`);
}

/** The execution metrics of one type, and how many matching metric rows they add up. */
export interface JobTypeStat {
  stat: JobExecutionStatModel;
  /**
   * More than one: the percentiles are upper bounds, the largest of the rows'. A row with executions but no timing
   * (every one failed before the handler ran, so no histogram: percentile 0) bounds nothing, so the bound is over
   * the timed executions only.
   */
  rows: number;
}

/**
 * The jobs-by-type header's metrics for `type`. The metric rows are keyed by the stored assembly-qualified name, so
 * a type given without its assembly can match several rows: one per deployed assembly version, the same full name in
 * another assembly, and, for a generic type whose name ends inside its first type argument, other types sharing that
 * prefix. Their counts add up, the average is weighted by executions, and the percentile of the union is at most the
 * largest of the rows'.
 */
export function jobTypeStat(rows: JobExecutionStatModel[] | undefined, type: string): JobTypeStat | null {
  const matched = (rows ?? []).filter((x) => matchesJobType(x.identifier, type));
  if (matched.length === 0) return null;
  if (matched.length === 1) return { stat: matched[0], rows: 1 };

  const executedCount = matched.reduce((sum, x) => sum + x.executedCount, 0);
  const errorCount = matched.reduce((sum, x) => sum + x.errorCount, 0);
  const durationSum = matched.reduce((sum, x) => sum + x.avgDurationMs * x.executedCount, 0);

  return {
    stat: {
      identifier: type,
      executedCount,
      errorCount,
      errorRate: executedCount > 0 ? errorCount / executedCount : 0,
      avgDurationMs: executedCount > 0 ? durationSum / executedCount : 0,
      p95DurationMs: Math.max(...matched.map((x) => x.p95DurationMs)),
      p99DurationMs: Math.max(...matched.map((x) => x.p99DurationMs)),
    },
    rows: matched.length,
  };
}
