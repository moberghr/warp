using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.ClientObservability;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;
using Warp.Core.Models;

namespace Warp.Tests.ClientObservability;

/// <summary>The in-memory pieces behind keyless ingest (§8.27): origins and names, the cap on names, the refusal counts and their keys.</summary>
[Trait("Category", "NoDb")]
public sealed class ClientFrontendUnitTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 16, 12, 10, 0, TimeSpan.Zero));

    [TimedTheory]
    [InlineData("https://shop.example.com", "https://shop.example.com")]
    [InlineData(" HTTPS://Shop.Example.com:443/ ", "https://shop.example.com")]
    [InlineData("http://localhost:5173", "http://localhost:5173")]
    [InlineData("http://[::1]:5173", "http://[::1]:5173")]
    [InlineData("https://tržnica.example", "https://xn--trnica-4pb.example")]
    public void TryNormalizeOrigin_Origin_BecomesWhatABrowserSends(string value, string expected)
    {
        ClientFrontend.TryNormalizeOrigin(value, out var origin).ShouldBeTrue();

        origin.ShouldBe(expected);
    }

    [TimedTheory]
    [InlineData(null)]
    [InlineData("*")]
    [InlineData("https://*.example.com")]
    [InlineData("shop.example.com")]
    [InlineData("https://shop.example.com/path")]
    [InlineData("https://shop.example.com/?a=b")]
    [InlineData("https://shop.example.com/#top")]
    [InlineData("https://user@shop.example.com")]
    [InlineData("ftp://shop.example.com")]
    [InlineData("null")]
    public void TryNormalizeOrigin_NotAnOrigin_IsRefused(string? value)
        => ClientFrontend.TryNormalizeOrigin(value, out _).ShouldBeFalse();

    [TimedTheory]
    [InlineData("https://shop.test", "~shop.test")]
    [InlineData("https://shop.test:8443", "~shop.test~8443")]
    [InlineData("http://[::1]:5173", "~[~~1]~5173")]
    public void Unnamed_Origin_IsOneSegmentOfACounterKeyThatNoNameCanTake(string origin, string expected)
    {
        var application = ClientFrontend.Unnamed(origin);

        application.ShouldBe(expected);
        ClientFrontend.IsValidName(application).ShouldBeFalse();

        // As stored: the flusher's own cleaning changes nothing, so a name read back from a key finds the rows.
        var key = ClientEventKeys.Build(ClientEventType.Log, "info", null, application, "2026-12-16-12")
            .Select(x => x.Key)
            .Single(x => x.StartsWith(ClientEventKeys.AppPrefix, StringComparison.Ordinal));
        ClientEventKeys.TryParseAppTypeTotal(key, out var parsed, out _).ShouldBeTrue();
        parsed.ShouldBe(application);
        ErrorGroupKeys.HourlyAppKey("fp", application, _time.GetUtcNow().UtcDateTime).Split(':').Length.ShouldBe(4);
        UrlSafeId.TryDecode(UrlSafeId.Encode(application)).ShouldBe(application);
    }

    [TimedFact]
    public void IsValidName_LengthLimit()
    {
        ClientFrontend.IsValidName(new string('a', ClientFrontend.MaxNameLength)).ShouldBeTrue();
        ClientFrontend.IsValidName(new string('a', ClientFrontend.MaxNameLength + 1)).ShouldBeFalse();
    }

    [TimedFact]
    public void AllowOrigin_NotAnOrigin_ThrowsAtConfiguration()
        => Should.Throw<ArgumentException>(() => new WarpClientObservabilityOptions().AllowOrigin("shop.example.com"));

    [TimedFact]
    public void IsOriginAllowed_OriginAddedToTheSetByHand_IsNormalized()
    {
        var options = new WarpClientObservabilityOptions();
        options.AllowedOrigins.Add("https://Shop.test:443/");

        new ClientFrontends(Options.Create(options)).IsOriginAllowed("https://shop.test").ShouldBeTrue();
    }

    [TimedFact]
    public void Track_ManyOrigins_FoldsThoseBeyondTheCapForTheHour()
    {
        var rejections = new ClientIngestRejections(_time);
        foreach (var i in Enumerable.Range(1, ClientIngestRejections.MaxOriginsPerHour + 5))
        {
            rejections.Track(ClientIngestRejection.OriginNotAllowed, $"https://s{i}.test");
        }

        var counts = rejections.Drain();
        counts.Count.ShouldBe(ClientIngestRejections.MaxOriginsPerHour + 1);
        counts[(ClientIngestRejection.OriginNotAllowed, ClientIngestRejections.OtherOrigin)].ShouldBe(5);

        // A drain does not open the cap again; the next hour does.
        rejections.Track(ClientIngestRejection.OriginNotAllowed, "https://new.test");
        rejections.Drain().Keys.ShouldHaveSingleItem().Origin.ShouldBe(ClientIngestRejections.OtherOrigin);
        _time.Advance(TimeSpan.FromHours(1));
        rejections.Track(ClientIngestRejection.OriginNotAllowed, "https://new.test");
        rejections.Drain().Keys.ShouldHaveSingleItem().Origin.ShouldBe("https://new.test");
    }

    [TimedFact]
    public void PutBack_AfterMoreWereCounted_AddsUp()
    {
        var rejections = new ClientIngestRejections(_time);
        rejections.Track(ClientIngestRejection.TooLarge, "https://shop.test");
        var drained = rejections.Drain();
        rejections.Track(ClientIngestRejection.TooLarge, "https://shop.test");

        rejections.PutBack(drained);

        rejections.Drain().ShouldHaveSingleItem().Value.ShouldBe(2);
    }

    [TimedTheory]
    [InlineData("https://shop.test:8443")]
    [InlineData("http://[::1]:5173")]
    [InlineData(ClientIngestRejections.OtherOrigin)]
    [InlineData(ClientIngestRejections.NoOrigin)]
    public void RejectionKey_EveryReason_RoundTrips(string origin)
    {
        foreach (var reason in Enum.GetValues<ClientIngestRejection>())
        {
            var key = ClientIngestRejectionKeys.Build(reason, origin, _time.GetUtcNow().UtcDateTime);

            ClientIngestRejectionKeys.TryParse(key, out var parsedReason, out var parsedOrigin, out var hour).ShouldBeTrue();
            parsedReason.ShouldBe(reason);
            parsedOrigin.ShouldBe(origin);
            hour.ShouldBe(new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc));
        }
    }
}
