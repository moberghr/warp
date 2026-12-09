using Microsoft.EntityFrameworkCore.Diagnostics;
using Warp.Core;

namespace Warp.Provider.Sqlite;

// Puts the application's own context behind the write gate, as Warp's contexts are: a handler's write queues with
// Warp's writers instead of in Microsoft.Data.Sqlite's busy wait. On .NET 10 its opens also take the pool's open lock
// (SqlitePoolOpenInterceptor): it shares the pool with Warp's contexts.
internal sealed class SqliteApplicationContextInterceptors : IWarpApplicationContextInterceptors
{
    public IReadOnlyList<IInterceptor> Interceptors { get; } = SqliteInterceptors.All;
}
