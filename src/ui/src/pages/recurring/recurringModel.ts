import cronstrue from 'cronstrue';
import { MissedRunPolicy, type RecurringJobModel } from '@/types';
import { formatDateTimeMinute } from '@/utils/format';

// Pure read-side model for the recurring surfaces (the counterModel precedent), so the two cells
// that offer the last run — the Last Execution timestamp and the Last Result badge — can never
// disagree about which run they describe, whether it is openable, or what "cleaned up" means.

// When the last run happened: the start of the SAME firing the Last Result badge reports (the newest
// non-skipped one, scheduled or manual). Not the scheduler's own lastExecution, which a manual
// trigger never moves — reading that made a definition only ever started with Trigger show "Never"
// beside a result. lastExecution stays the fallback for a definition whose history no longer holds a
// run (trimmed by a version whose cleanup did not yet always keep it), where it is the only record left.
export function lastRunTime(
  job: Pick<RecurringJobModel, 'lastRunAt' | 'lastExecution'>,
): string | null {
  return job.lastRunAt ?? job.lastExecution;
}

// A last run is openable only while its Job row still exists. ExpirationCleanup keeps up to 100
// RecurringJobLog rows per definition but sweeps the jobs themselves, and deleting a Job nulls
// RecurringJobLog.JobId (DeleteBehavior.SetNull) — so a cleaned-up run must render as plain text
// rather than a link into a 404 detail page, even though its outcome is still known.
export function lastRunHref(
  job: Pick<RecurringJobModel, 'lastJobId' | 'lastRunCleanedUp'>,
): string | null {
  if (!job.lastJobId || job.lastRunCleanedUp) {
    return null;
  }

  return `/detail/${job.lastJobId}`;
}

// "The run happened, its job row is gone, but ExpirationCleanup stamped the outcome before deleting
// it" — the result is displayable, just not clickable.
export function isLastRunCleanedUp(
  job: Pick<RecurringJobModel, 'hasLastRun' | 'lastRunCleanedUp'>,
): boolean {
  return job.hasLastRun && job.lastRunCleanedUp;
}

// The residual unknown: a run swept by a deployment that predates FinalState stamping. Nothing can
// recover its outcome, so it stays the bare "Cleaned up" label the UI used to show for every sweep.
export function isLastRunOutcomeUnknown(
  job: Pick<RecurringJobModel, 'hasLastRun' | 'lastState'>,
): boolean {
  return job.hasLastRun && job.lastState == null;
}

// A human-readable rendering of the cron expression, for the tooltip beside the raw one. The raw
// expression stays the primary display — it is what the definition was registered with and what an
// operator edits — so this is strictly an aid, and an expression cronstrue cannot parse (a typo, or
// syntax it does not cover) returns null rather than throwing: a bad cron must never blank the page.
// Warp accepts 5-part and 6-part (leading seconds) expressions, which cronstrue distinguishes by
// field count on its own.
// A definition with a time zone names it after the reading: "At 09:00 AM" alone would read as the
// viewer's time or UTC, while the cron is read in that zone. UTC (stored as null) adds nothing.
export function describeCron(cron: string | null | undefined, timeZone?: string | null): string | null {
  if (!cron?.trim()) {
    return null;
  }

  let reading: string;
  try {
    reading = cronstrue.toString(cron, { throwExceptionOnParseError: true, verbose: false });
  } catch {
    return null;
  }

  return isUtcZone(timeZone) ? reading : `${reading} (${timeZone})`;
}

// The ids a host can register UTC under; the server stores UTC itself as null.
const UtcZoneIds = new Set(['utc', 'etc/utc', 'etc/universal', 'universal', 'etc/zulu', 'zulu', 'etc/gmt', 'gmt']);

export function isUtcZone(timeZone: string | null | undefined): boolean {
  return !timeZone || UtcZoneIds.has(timeZone.toLowerCase());
}

export function missedRunsLabel(policy: MissedRunPolicy): string {
  switch (policy) {
    case MissedRunPolicy.RunAll:
      return 'Run each missed occurrence';
    case MissedRunPolicy.Skip:
      return 'Skip missed occurrences';
    default:
      return 'Run once';
  }
}

type ScheduleFields = Pick<RecurringJobModel, 'nextExecution' | 'endAt' | 'maxRuns' | 'runCount'>;

// "12 of 30 runs" with a run limit, the bare count without one.
export function runsLabel(job: Pick<RecurringJobModel, 'maxRuns' | 'runCount'>): string {
  return job.maxRuns == null ? `${job.runCount}` : `${job.runCount} of ${job.maxRuns}`;
}

// Ended = the scheduler cleared the next execution because of the end the definition was given. A
// cleared next execution with no end set is not an ending (nothing else clears it today), so it is
// left to read as before.
export function hasEnded(job: ScheduleFields): boolean {
  if (job.nextExecution) {
    return false;
  }

  return reachedMaxRuns(job) || job.endAt != null;
}

// Why an ended definition ended, as a sentence for a hint or the detail page. Null while it runs.
export function endedReason(job: ScheduleFields): string | null {
  if (!hasEnded(job)) {
    return null;
  }

  if (reachedMaxRuns(job)) {
    return `Ended after ${job.runCount} of ${job.maxRuns} runs`;
  }

  return `Ended: no occurrence before ${formatDateTimeMinute(job.endAt!)}`;
}

// The end a running definition was given, or null without one: "until 2027-06-30 00:00, 3 of 10 runs".
export function endLabel(job: Pick<RecurringJobModel, 'endAt' | 'maxRuns' | 'runCount'>): string | null {
  const parts = [
    job.endAt ? `until ${formatDateTimeMinute(job.endAt)}` : null,
    job.maxRuns == null ? null : `${runsLabel(job)} runs`,
  ].filter((x): x is string => x !== null);

  return parts.length === 0 ? null : parts.join(', ');
}

// The lines the list's schedule hint adds below the reading, only for what differs from the defaults.
export function scheduleNotes(job: Pick<RecurringJobModel, 'missedRuns' | 'endAt' | 'maxRuns' | 'runCount'>): string[] {
  const end = endLabel(job);

  return [
    job.missedRuns === MissedRunPolicy.RunOnce ? null : `Missed runs: ${missedRunsLabel(job.missedRuns)}`,
    end ? `Ends: ${end}` : null,
  ].filter((x): x is string => x !== null);
}

function reachedMaxRuns(job: Pick<RecurringJobModel, 'maxRuns' | 'runCount'>): boolean {
  return job.maxRuns != null && job.runCount >= job.maxRuns;
}
