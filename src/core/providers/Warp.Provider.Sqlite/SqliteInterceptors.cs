using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Warp.Provider.Sqlite;

// The interceptors the provider puts on every SQLite context in the process, Warp's own (SqliteServerContextConfigurator)
// and the application's (SqliteApplicationContextInterceptors): the write gate everywhere, and the pool guard only
// where Microsoft.Data.Sqlite 10.x can be loaded. The net11.0 build references 11.0.0, which has the fix
// (SqlitePoolOpenInterceptor), and a net11.0 application cannot run an older driver.
internal static class SqliteInterceptors
{
    public static readonly IInterceptor[] All =
#if NET11_0_OR_GREATER
        [SqliteWriteGateInterceptor.Instance];
#else
        [SqliteWriteGateInterceptor.Instance, SqlitePoolOpenInterceptor.Instance];
#endif
}
