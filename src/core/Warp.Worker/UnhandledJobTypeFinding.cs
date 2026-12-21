using Warp.Core.Enums;
using Warp.Core.Services;

namespace Warp.Worker;

/// <summary>
/// One job type a server cannot run, with how many unfinished jobs of it the server's start read (#558); a lower bound
/// when <paramref name="AtLeast"/> (a state the jobs were read from held more rows than the read takes).
/// </summary>
internal sealed record UnhandledJobTypeFinding(UnhandledTypeProblem Problem, string Name, long Jobs, bool AtLeast = false, JobKind Kind = JobKind.Job);
