namespace Warp.Worker.Services;

// Why the aggregator folded a new fingerprint into its source's {other} issue (§8.29). From 1 (§8.11).
internal enum FoldReason
{
    // The source holds MaxDistinctErrorGroups issues.
    IssueCap = 1,

    // MaxNewClientIssuesPerMinute new client issues were opened this minute.
    NewIssueRate = 2,
}
