namespace Warp.Worker.Services;

/// <summary>
/// Runs the idle collection (<see cref="IdleCollection"/>). A seam so tests count the collections instead of
/// running them.
/// </summary>
internal interface IHeapCollector
{
    void Collect();
}
