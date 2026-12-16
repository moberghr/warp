using System.Runtime.CompilerServices;

namespace Warp.Tests.Fixtures;

internal static class TestProcessSetup
{
    // Every host a test builds (WarpTestServer and the endpoint, dashboard and HTTP test hosts) comes from
    // Host.CreateDefaultBuilder or WebApplication.CreateBuilder, which watch the content root for appsettings
    // changes by default: one file watcher per host, set up on the test's bin directory, which has no appsettings
    // file to reload. That set-up was most of the cost of building a WarpTestServer host, on the test's own budget,
    // and it is CPU work that stretches on a loaded machine. The builders read this switch from the host
    // configuration's DOTNET_ environment variables; no test depends on a configuration reload.
    [ModuleInitializer]
    internal static void DisableConfigurationReload()
        => Environment.SetEnvironmentVariable("DOTNET_hostBuilder__reloadConfigOnChange", "false");
}
