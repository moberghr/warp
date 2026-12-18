namespace Warp.Tests.TestData.Handlers;

/// <summary>
/// A type that is neither a job nor a message nor a handler. It counts every instance created, so a test can
/// show that a job naming it was failed without its payload being read into it.
/// </summary>
public sealed class JobTypeCheckProbe
{
    private static int _constructed;

    public JobTypeCheckProbe()
    {
        Interlocked.Increment(ref _constructed);
    }

    public static int Constructed => Volatile.Read(ref _constructed);

    public string? Value { get; set; }
}
