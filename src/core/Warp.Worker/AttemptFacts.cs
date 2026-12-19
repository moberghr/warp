using System.Runtime.InteropServices;

namespace Warp.Worker;

// What both finalizations need from a job's metadata, read once before its handler runs (JobAttempt.ReadAttempt): the
// Total-scope timeout deadline, and how many retries the job had already spent.
[StructLayout(LayoutKind.Auto)]
internal readonly record struct AttemptFacts(DateTime? TotalDeadlineUtc, long IncomingAttempts);
