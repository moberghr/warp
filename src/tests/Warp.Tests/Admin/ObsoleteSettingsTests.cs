using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core;
using Warp.Worker;

namespace Warp.Tests.Admin;

// Settings marked [Obsolete] ahead of their removal in 11.0 still compile and bind until then, and change nothing.
[Trait("Category", "NoDb")]
public class ObsoleteSettingsTests
{
    [TimedFact]
    public void BackgroundServiceShutdownTimeout_Set_BindsAndLeavesTheHostShutdownTimeoutAlone()
    {
        var services = new ServiceCollection();
        services.AddDbContext<TestContext>(o => o.UseInMemoryDatabase($"obsolete-{Guid.NewGuid():N}"));
        var hostDefault = new HostOptions().ShutdownTimeout;

#pragma warning disable CS0618 // The setting is obsolete; this pins that it still binds until 11.0 removes it.
        services.AddWarpServer<TestContext>(opt => opt.BackgroundServiceShutdownTimeout = TimeSpan.FromMinutes(7));

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IOptions<WarpServerConfiguration>>().Value.BackgroundServiceShutdownTimeout
            .ShouldBe(TimeSpan.FromMinutes(7));
#pragma warning restore CS0618
        provider.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout.ShouldBe(hostDefault);
    }
}
