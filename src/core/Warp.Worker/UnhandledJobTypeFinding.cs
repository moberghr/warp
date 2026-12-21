using Warp.Core.Services;

namespace Warp.Worker;

/// <summary>One job type a server cannot run, with how many unfinished jobs it had at the server's start (#558).</summary>
internal sealed record UnhandledJobTypeFinding(UnhandledTypeProblem Problem, string Name, long Jobs);
