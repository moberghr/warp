using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using Warp.Core.ClientObservability;
using Warp.Http.ClientObservability;

namespace Warp.Tests.ClientObservability;

/// <summary>
/// The ingest endpoint with keys managed in the dashboard (§8.27), on a host that has NO database: every answer comes
/// from the in-memory table, or it would fail.
/// </summary>
[Trait("Category", "NoDb")]
public sealed class ClientIngestStoredKeyTests : IAsyncLifetime
{
    private const string Path = "/warp/ingest";
    private const string CodeOrigin = "https://code.test";
    private const string ShopOrigin = "https://shop.test";
    private const string BlogOrigin = "https://blog.test";

    private readonly CapturingRecorder _recorder = new();
    private readonly ClientIngestKeyTable _table = new(Options.Create(CodeOptions(withKey: true)));
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _app = await StartAsync(_table, _recorder);
        _client = _app.GetTestClient();
        _table.Replace([Stored("stored_shop", 1, "shop", ShopOrigin), Stored("stored_blog", 2, "blog", BlogOrigin)]);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [TimedFact]
    public async Task Post_StoredKey_RecordsUnderItsApplication()
    {
        (await PostAsync("stored_shop", ShopOrigin)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        _recorder.Records.ShouldHaveSingleItem().Application.ShouldBe("shop");
    }

    [TimedFact]
    public async Task Post_CodeKey_WorksBesideStoredOnes()
    {
        (await PostAsync("pk_code", CodeOrigin)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        _recorder.Records.ShouldHaveSingleItem().Application.ShouldBe("code-app");
    }

    [TimedFact]
    public async Task Post_SameKeyInCodeAndStored_CodeWins()
    {
        _table.Replace([Stored("pk_code", 3, "other")]);

        await PostAsync("pk_code", CodeOrigin);

        _recorder.Records.ShouldHaveSingleItem().Application.ShouldBe("code-app");
    }

    [TimedFact]
    public async Task Post_KeyNoLongerInTheTable_IsAnsweredLikeAnUnknownKey()
    {
        _table.Replace([Stored("stored_blog", 2, "blog", BlogOrigin)]);

        var disabled = await PostAsync("stored_shop", BlogOrigin);
        var unknown = await PostAsync("never_existed", BlogOrigin);

        disabled.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        unknown.StatusCode.ShouldBe(disabled.StatusCode);
        (await disabled.Content.ReadAsStringAsync(Ct)).ShouldBe(await unknown.Content.ReadAsStringAsync(Ct));
        _recorder.Records.ShouldBeEmpty();
    }

    [TimedFact]
    public async Task Post_UnknownKeyInHeader_IsRefusedBeforeTheBodyIsRead()
    {
        // Over MaxIngestBytes: a 413 here would mean the body was looked at first.
        var request = Request("never_existed", ShopOrigin, new { events = new[] { new { type = "log", message = new string('x', 200_000) } } });

        (await _client.SendAsync(request, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [TimedTheory]
    [InlineData(ShopOrigin, HttpStatusCode.NoContent)]
    [InlineData(CodeOrigin, HttpStatusCode.NoContent)]
    [InlineData(BlogOrigin, HttpStatusCode.Forbidden)]
    [InlineData("https://evil.test", HttpStatusCode.Forbidden)]
    public async Task Post_StoredKey_TakesItsOwnOriginsAndTheOnesInCode(string origin, HttpStatusCode expected)
        => (await PostAsync("stored_shop", origin)).StatusCode.ShouldBe(expected);

    [TimedFact]
    public async Task Post_StoredKeyInTheBody_IsHeldToItsOwnOrigins()
    {
        var request = Request(key: null, BlogOrigin, new { key = "stored_shop", events = new[] { new { type = "log", message = "x" } } });

        (await _client.SendAsync(request, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [TimedFact]
    public async Task Options_OriginOfAStoredApplication_IsAllowed()
    {
        var request = new HttpRequestMessage(HttpMethod.Options, Path);
        request.Headers.Add("Origin", ShopOrigin);

        var response = await _client.SendAsync(request, Ct);

        response.Headers.GetValues("Access-Control-Allow-Origin").ShouldBe([ShopOrigin]);
    }

    [TimedFact]
    public async Task Post_NoKeyInCode_IsSwitchedOnByTheFirstStoredKey()
    {
        var table = new ClientIngestKeyTable(Options.Create(CodeOptions(withKey: false)));
        await using var app = await StartAsync(table, _recorder);
        using var client = app.GetTestClient();

        (await client.SendAsync(Request("stored_shop", ShopOrigin, OneLog()), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        table.Replace([Stored("stored_shop", 1, "shop", ShopOrigin)]);
        (await client.SendAsync(Request("stored_shop", ShopOrigin, OneLog()), Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [TimedFact]
    public async Task Post_Accepted_NotesTheKeyAsUsed_RefusedDoesNot()
    {
        await PostAsync("stored_shop", ShopOrigin);
        await PostAsync("stored_blog", ShopOrigin);
        await PostAsync("pk_code", CodeOrigin);

        _table.TakeUsed(_ => true).ShouldHaveSingleItem().Key.ShouldBe(1);
        _table.TakeUsed(_ => true).ShouldBeEmpty();
    }

    [TimedFact]
    public async Task TakeUsed_KeyNotDue_StaysForLater()
    {
        await PostAsync("stored_shop", ShopOrigin);

        _table.TakeUsed(_ => false).ShouldBeEmpty();
        _table.TakeUsed(_ => true).ShouldHaveSingleItem();
    }

    private static WarpClientObservabilityOptions CodeOptions(bool withKey)
    {
        var options = new WarpClientObservabilityOptions();
        options.AllowedOrigins.Add(CodeOrigin);

        return withKey ? options.AddIngestKey("code-app", "pk_code") : options;
    }

    private static KeyValuePair<string, ClientIngestKey> Stored(string key, int id, string application, params string[] origins)
        => KeyValuePair.Create(key, new ClientIngestKey(application, id, origins.ToFrozenSet(StringComparer.OrdinalIgnoreCase)));

    private static async Task<WebApplication> StartAsync(ClientIngestKeyTable table, CapturingRecorder recorder)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(table);
        builder.Services.AddSingleton(new ClientIngestRateLimiter(1_000, TimeProvider.System));
        builder.Services.AddSingleton<IClientEventRecorder>(recorder);
        builder.Services.Configure<WarpClientObservabilityOptions>(_ => { });

        var app = builder.Build();
        app.MapWarpClientObservability();
        await app.StartAsync(Ct);

        return app;
    }

    private static object OneLog() => new { events = new[] { new { type = "log", message = "x" } } };

    private static HttpRequestMessage Request(string? key, string origin, object payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Path) { Content = JsonContent.Create(payload) };
        request.Headers.Add("Origin", origin);
        if (key is not null)
        {
            request.Headers.Add("x-warp-key", key);
        }

        return request;
    }

    private Task<HttpResponseMessage> PostAsync(string key, string origin) => _client.SendAsync(Request(key, origin, OneLog()), Ct);

    private sealed class CapturingRecorder : IClientEventRecorder
    {
        public List<ClientEventRecord> Records { get; } = [];

        public bool Record(ClientEventRecord record)
        {
            Records.Add(record);

            return true;
        }
    }
}
