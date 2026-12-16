namespace Warp.Core.Data;

// What a name parsed out of a Statistic / Counter key names. StoreKeySpellings keeps one spelling per name AND
// dimension, so an operation "GitHub" of an adapter "github" keeps its own.
internal enum StoreKeyDimension
{
    Adapter = 1,
    Operation = 2,
    Group = 3,
    Application = 4,
    Route = 5,
    Queue = 6,
    JobType = 7,
    Handler = 8,
    ErrorName = 9,
    EventName = 10,
    Counter = 11,
}
