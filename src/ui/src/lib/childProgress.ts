/**
 * Progress of a batch's or message's child jobs, one derivation for every progress bar. Completed, failed and
 * deleted children are all settled — the Orchestrator ends the parent once none is left running or waiting — so
 * all three count as done, and a parent that has ended reads 100%. Each settled state has its own bar segment;
 * the three widths add up to the done share.
 */
export interface ChildProgress {
  done: number;
  pct: number;
  completedPct: number;
  failedPct: number;
  deletedPct: number;
}

export function childProgress(total: number, completed: number, failed: number, deleted: number): ChildProgress {
  const share = (count: number) => (total > 0 ? (count / total) * 100 : 0);
  const done = completed + failed + deleted;

  return {
    done,
    pct: total > 0 ? Math.round((done / total) * 100) : 0,
    completedPct: share(completed),
    failedPct: share(failed),
    deletedPct: share(deleted),
  };
}
