namespace Warp.Worker.Services;

/// <summary>
/// Runs the idle collection (<see cref="IdleCollection"/>) and returns what it did to the heap. A seam so tests
/// count the collections instead of running them.
/// </summary>
internal interface IHeapCollector
{
    HeapCollection Collect();
}
