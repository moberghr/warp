// What the dashboard's Health card calls unhealthy. Pure, and deliberately not a definition of its own:
// each rule below is the one the page it links to already applies, so the card and that page can never
// disagree about the same row.

import { isStale } from '@/lib/liveness';
import type { ServerModel } from '@/types';
import type { ApplicationSummaryModel } from '@/types/applications';
import { SloState, type SloObjective } from '@/types/slo';

/** How many rows each section lists before folding the rest into "+N more". */
export const HEALTH_ROWS_LIMIT = 4;

/**
 * The objectives that have a state to report: enabled and evaluated, the rule a board's SLO tile
 * counts by (boardModel.tileState). A disabled objective reads "Disabled" on the SLO page whatever its
 * stored state, and one the evaluator has not reached yet has no verdict at all.
 */
export function reportingSlos(objectives: readonly SloObjective[]): SloObjective[] {
  return objectives.filter((x) => x.enabled && x.evaluated);
}

/**
 * Objectives that are breached (Breaching: target missed) or burning (Warning: spending budget faster
 * than the window allows). Acknowledged is a breach someone has already answered for and NoData is
 * "measuring nothing": neither is quiet-green on the SLO page, and neither is a new thing to look at.
 *
 * Breached first, then the least budget left.
 */
export function unhealthySlos(objectives: readonly SloObjective[]): SloObjective[] {
  return reportingSlos(objectives)
    .filter((x) => x.state === SloState.Breaching || x.state === SloState.Warning)
    .sort((a, b) =>
      Number(b.state === SloState.Breaching) - Number(a.state === SloState.Breaching)
      || a.budgetRemaining - b.budgetRemaining
      || a.name.localeCompare(b.name));
}

/**
 * Applications with an instance that has stopped checking in: fewer live instances than instances,
 * the same two numbers the Applications roster prints as "1/2 live". The API counts liveness against
 * ApplicationInstanceStaleGrace; an instance silent past it stays on the roster until it is swept.
 *
 * Fewest live first (a fully dark application before a degraded one), then by name.
 */
export function unhealthyApplications(applications: readonly ApplicationSummaryModel[]): ApplicationSummaryModel[] {
  return applications
    .filter((x) => x.liveInstanceCount < x.instanceCount)
    .sort((a, b) =>
      a.liveInstanceCount / a.instanceCount - b.liveInstanceCount / b.instanceCount
      || a.name.localeCompare(b.name));
}

/**
 * The servers no application roster counts: GET /applications groups only servers that name an
 * application, so in a mixed deployment a server without one is judged nowhere else on the card.
 * The same null test the API applies, so no server is counted in both places or in neither.
 */
export function serversWithoutApplication(servers: readonly ServerModel[]): ServerModel[] {
  return servers.filter((x) => x.application == null);
}

/**
 * Servers that have gone silent: the whole flat list when no application is named (what the
 * Applications page falls back to), or only those outside every application when some are. Silent is lib/liveness' rule against the threshold the server
 * sent; a paused server is left out because paused outranks stale on every status dot — it stopped on
 * purpose, and calling that a fault sends the operator after a problem they created.
 */
export function silentServers(servers: readonly ServerModel[], now: number): ServerModel[] {
  return servers
    .filter((x) => !x.pausedAt)
    .filter((x) => isStale(x.lastHeartbeatTime, now))
    .sort((a, b) => a.serverName.localeCompare(b.serverName));
}
