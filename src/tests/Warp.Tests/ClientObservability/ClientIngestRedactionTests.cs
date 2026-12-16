using System.Net;
using System.Text.Json;
using Shouldly;
using Warp.Core.Enums;

namespace Warp.Tests.ClientObservability;

/// <summary>NoDb coverage for what the ingest endpoint does to URLs, breadcrumbs and switched-off captures (§8.27).</summary>
[Trait("Category", "NoDb")]
public sealed class ClientIngestRedactionTests
{
    [Fact]
    public async Task Post_WithoutPatterns_KeepsUrlAndRequestEventsAsSent()
    {
        await using var host = await ClientIngestTestHost.StartAsync();

        await host.PostAsync("""
            {"session":"s1","release":"1.0","events":[
              {"type":"error","name":"Error","message":"GET /success/abc?x=1","stack":"at https://shop.example/success/abc?x=1:1:2","url":"/success/abc?x=1#top"},
              {"type":"request","name":"GET","value":42,"url":"/api/orders/public/abc","props":{"status":200,"link":"/success/abc?x=1"}}]}
            """);

        var error = host.Records[0];
        error.Url.ShouldBe("/success/abc?x=1#top");
        error.Message.ShouldBe("GET /success/abc?x=1");
        error.Stack.ShouldBe("at https://shop.example/success/abc?x=1:1:2");
        error.Breadcrumbs.ShouldBeNull();

        var request = host.Records[1];
        request.Type.ShouldBe(ClientEventType.Request);
        request.Url.ShouldBe("/api/orders/public/abc");
        request.Name.ShouldBe("GET");
        request.Value.ShouldBe(42);
        request.Properties.ShouldBe("""{"status":200,"link":"/success/abc?x=1"}""");
    }

    [Fact]
    public async Task Post_BreadcrumbUrls_LoseQueryAndFragmentWithoutAnyPattern()
    {
        await using var host = await ClientIngestTestHost.StartAsync();

        await host.PostAsync("""
            {"events":[{"type":"error","breadcrumbs":[
              {"t":1,"type":"navigation","data":"/orders?token=abc#tab"},
              {"t":2,"type":"navigation","data":"?token=abc"},
              {"t":3,"type":"navigation","data":null},
              {"t":4,"type":"fetch","data":"GET https://shop.example/api/orders?token=a b -> 200"},
              {"t":5,"type":"fetch","data":"GET /api/orders -> 200"},
              {"t":6,"type":"click","data":"BUTTON#save"}]}]}
            """);

        Crumbs(host).ShouldBe(["/orders", string.Empty, null, "GET https://shop.example/api/orders -> 200", "GET /api/orders -> 200", "BUTTON#save"]);
    }

    [Fact]
    public async Task Post_BreadcrumbsMatchingAPattern_StoreThePattern()
    {
        await using var host = await ClientIngestTestHost.StartAsync(x => x.RedactUrl("/success/{key}"));

        // Escaped slashes and a relative URL: the patterns see the decoded text, not the JSON.
        await host.PostAsync("""
            {"events":[{"type":"error","breadcrumbs":[
              {"type":"navigation","data":"\/success\/SECRET"},
              {"type":"navigation","data":"/success/SECRET"},
              {"type":"navigation","data":"success/SECRET"},
              {"type":"click","data":"/success/SECRET#SECRET"}]}]}
            """);

        Crumbs(host).ShouldBe(["/success/{key}", "/success/{key}", "success/{key}", "/success/{key}"]);
    }

    [Fact]
    public async Task Post_TruncationCutsThePattern_StillRedacts()
    {
        await using var host = await ClientIngestTestHost.StartAsync(x =>
        {
            x.RedactUrl("/invites/{team}/join/{code}");
            x.MaxCapturedBodySize = 24;
        });

        // Cut at 24 bytes first, the message would end before "/join/" and keep the team.
        await host.PostAsync("""{"events":[{"type":"log","message":"x /invites/SECRETSECRET/join/SECRET"}]}""");

        host.Records.ShouldHaveSingleItem().Message!.ShouldNotContain("SECRET");
    }

    [Fact]
    public async Task Post_UnpairedSurrogate_DoesNotFailTheBatch()
    {
        await using var host = await ClientIngestTestHost.StartAsync(x => x.RedactUrl("/success/{key}"));

        await host.PostAsync("""
            {"events":[{"type":"error","breadcrumbs":[{"type":"click","data":"\ud83d"},{"type":"navigation","data":"/success/SECRET"}],"props":{"\ud83d":"\ud83d","ok":"yes"}}]}
            """);

        Crumbs(host).ShouldBe(["[unreadable]", "/success/{key}"]);
        host.Records[0].Properties!.ShouldContain("yes");
    }

    [Fact]
    public async Task Post_CapturesSwitchedOff_AreNotRecorded()
    {
        await using var host = await ClientIngestTestHost.StartAsync(x =>
        {
            x.CaptureRequests = false;
            x.CaptureBreadcrumbs = false;
        });

        // What a script cached from before the switch still sends.
        await host.PostAsync("""
            {"events":[{"type":"request","name":"GET","url":"/api/orders"},{"type":"error","name":"Error","breadcrumbs":[{"type":"click","data":"A"}]}]}
            """);

        var record = host.Records.ShouldHaveSingleItem();
        record.Type.ShouldBe(ClientEventType.Error);
        record.Breadcrumbs.ShouldBeNull();
    }

    [Fact]
    public async Task GetScript_CarriesTheServerOptionsAndRevalidates()
    {
        await using var host = await ClientIngestTestHost.StartAsync(x =>
        {
            x.RedactUrl("/success/{key}");
            x.CaptureRequests = false;
        });

        var ct = Xunit.TestContext.Current.CancellationToken;
        using var response = await host.Client.GetAsync(ClientIngestTestHost.IngestPath + "/client.js", ct);
        var script = await response.Content.ReadAsStringAsync(ct);

        script.ShouldContain("\"template\":\"/success/{key}\"");
        script.ShouldContain("\"requests\":false");
        script.ShouldNotContain("warp-config");

        // Revalidated on every use, so a pattern added on the server reaches browsers that hold a cached copy.
        response.Headers.CacheControl!.NoCache.ShouldBeTrue();
        var tag = response.Headers.ETag.ShouldNotBeNull();

        using var again = new HttpRequestMessage(HttpMethod.Get, ClientIngestTestHost.IngestPath + "/client.js");
        again.Headers.IfNoneMatch.Add(tag);
        using var notModified = await host.Client.SendAsync(again, ct);
        notModified.StatusCode.ShouldBe(HttpStatusCode.NotModified);
    }

    private static List<string?> Crumbs(ClientIngestTestHost host)
        => [.. JsonElement.Parse(host.Records[0].Breadcrumbs!)
            .EnumerateArray()
            .Select(x => x.GetProperty("data").GetString()),];
}
