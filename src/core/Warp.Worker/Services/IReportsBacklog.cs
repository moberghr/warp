namespace Warp.Worker.Services;

// A drain that knows whether its last run stopped at its cap. Without it the scheduler reran a task after every
// run that did work, so under a steady trickle a drain ran back to back, folding a few new rows each run (rule
// 6.2.1). Internal so that IServerTask, a public contract, does not change.
internal interface IReportsBacklog
{
    bool BacklogRemains { get; }
}
