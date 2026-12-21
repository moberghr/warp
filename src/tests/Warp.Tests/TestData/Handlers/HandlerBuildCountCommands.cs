using Warp.Core.Handlers;

namespace Warp.Tests.TestData.Handlers;

// Handlers that count their constructions, for the handler-built-once integration tests. Each test resets the count
// it reads, and that class serializes in the heavy integration collection, so no other test builds these meanwhile.
public class CountedBuildRequest : IJob;

public class CountedBuildCommand : IJobHandler<CountedBuildRequest>
{
    private static int _constructed;

    public CountedBuildCommand()
    {
        Interlocked.Increment(ref _constructed);
    }

    public static int Constructed => Volatile.Read(ref _constructed);

    public static void Reset() => Interlocked.Exchange(ref _constructed, 0);

    public Task HandleAsync(CountedBuildRequest message, CancellationToken cancellationToken) => Task.CompletedTask;
}

public class CountedRetryRequest : IJob;

// Fails while failures are left, so a retry requeues the job (and clears its handler type) before it succeeds.
public class CountedRetryCommand : IJobHandler<CountedRetryRequest>
{
    private static int _constructed;
    private static int _failuresLeft;

    public CountedRetryCommand()
    {
        Interlocked.Increment(ref _constructed);
    }

    public static int Constructed => Volatile.Read(ref _constructed);

    public static void Reset(int failures)
    {
        Interlocked.Exchange(ref _constructed, 0);
        Interlocked.Exchange(ref _failuresLeft, failures);
    }

    public Task HandleAsync(CountedRetryRequest message, CancellationToken cancellationToken)
    {
        if (Interlocked.Decrement(ref _failuresLeft) >= 0)
        {
            throw new InvalidOperationException("Fails until its failures are spent");
        }

        return Task.CompletedTask;
    }
}

// A job type nothing handles (WARP003 is off in this project), for the worker's "No handler registered" failure.
public class HandlerlessRequest : IJob;
