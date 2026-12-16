using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Warp.Tests.Fixtures;

[Trait("Category", "NoDb")]
public sealed class TestProcessSetupTests
{
    [TimedFact]
    public void CreateDefaultBuilder_InTheTestProcess_WatchesNoConfigurationFile()
    {
        using var host = Host.CreateDefaultBuilder().Build();

        ReloadingJsonSources(host.Services.GetRequiredService<IConfiguration>()).ShouldBeEmpty();
    }

    [TimedFact]
    public async Task WebApplicationCreateBuilder_InTheTestProcess_WatchesNoConfigurationFile()
    {
        await using var app = WebApplication.CreateBuilder().Build();

        ReloadingJsonSources(app.Configuration).ShouldBeEmpty();
    }

    private static string?[] ReloadingJsonSources(IConfiguration configuration)
        =>
        [
            .. ((IConfigurationRoot)configuration).Providers
                .OfType<JsonConfigurationProvider>()
                .Where(x => x.Source.ReloadOnChange)
                .Select(x => x.Source.Path),
        ];
}
