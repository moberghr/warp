namespace Warp.Worker.Services;

// Why the aggregator folded a new fingerprint into its source's {other} issue (§8.29). From 1 (§8.11).
internal enum FoldReason
{
    // The source (for client issues: the application) holds MaxDistinctErrorGroups issues.
    IssueCap = 1,

    // MaxClientIssueApplications applications already hold client issues and this one holds none.
    ApplicationCap = 2,

    // The application opened MaxNewClientIssuesPerMinute new client issues this minute.
    NewIssueRate = 3,
}
