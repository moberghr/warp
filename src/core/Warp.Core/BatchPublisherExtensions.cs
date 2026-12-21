using Warp.Core.Enums;
using Warp.Core.Handlers;

namespace Warp.Core;

/// <summary>
/// <see cref="IBatchPublisher"/> overloads that take any sequence of jobs (an array, a LINQ query, a
/// read-only collection), so a batch can be staged without calling <c>ToList()</c> first. Each enumerates
/// the sequence once and stages the same batch as the <c>List&lt;T&gt;</c> method it forwards to; a call that
/// passes a <c>List&lt;T&gt;</c> still binds to that method.
/// </summary>
public static class BatchPublisherExtensions
{
    /// <summary>Stages a new batch of the jobs in <paramref name="batchJobMessages"/>; see <see cref="IBatchPublisher.StartNew{T}"/>.</summary>
    /// <returns>The id of the batch.</returns>
    public static Task<Guid> StartNew<T>(this IBatchPublisher publisher, IEnumerable<T> batchJobMessages, string? name = null, ContinuationOptions options = ContinuationOptions.OnlyOnSucceeded, Dictionary<string, object>? metadata = null, string? queue = null)
        where T : class, IJob
    {
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(batchJobMessages);

        return publisher.StartNew(batchJobMessages.ToList(), name, options, metadata, queue);
    }

    /// <summary>Stages a batch of the jobs in <paramref name="batchJobMessages"/> that starts when
    /// <paramref name="parentId"/> has finished; see <see cref="IBatchPublisher.ContinueBatchWith{T}"/>.</summary>
    /// <returns>The id of the batch.</returns>
    public static Task<Guid> ContinueBatchWith<T>(this IBatchPublisher publisher, IEnumerable<T> batchJobMessages, Guid parentId, string? name = null, ContinuationOptions options = ContinuationOptions.OnlyOnSucceeded, Dictionary<string, object>? metadata = null, string? queue = null)
        where T : class, IJob
    {
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(batchJobMessages);

        return publisher.ContinueBatchWith(batchJobMessages.ToList(), parentId, name, options, metadata, queue);
    }
}
