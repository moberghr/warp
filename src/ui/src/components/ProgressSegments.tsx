/** The settled segments of a child-progress bar (see lib/childProgress): completed, failed, then deleted. */
export function ProgressSegments({ completedPct, failedPct, deletedPct }: { completedPct: number; failedPct: number; deletedPct: number }) {
  return (
    <>
      {completedPct > 0 && <div data-segment="completed" className="h-full bg-green-500 transition-all" style={{ width: `${completedPct}%` }} />}
      {failedPct > 0 && <div data-segment="failed" className="h-full bg-red-500 transition-all" style={{ width: `${failedPct}%` }} />}
      {deletedPct > 0 && <div data-segment="deleted" className="h-full bg-muted-foreground/40 transition-all" style={{ width: `${deletedPct}%` }} />}
    </>
  );
}
