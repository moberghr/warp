using System.Net;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Warp.Core.ClientObservability;

namespace Warp.Tests.ClientObservability;

/// <summary>
/// NoDb coverage for the ingest rate limiter's caller key (IPv4 whole, IPv6 by its /64, IPv4-mapped as IPv4) and for
/// its bounded table, which makes room for a new caller instead of refusing it (§8.27).
/// </summary>
[Trait("Category", "NoDb")]
public class ClientIngestRateLimiterTests
{
    [Fact]
    public void Key_IPv4_IsTheWholeAddress()
    {
        ClientIngestRateLimiter.Key(IPAddress.Parse("203.0.113.7")).ShouldBe("203.0.113.7");
        ClientIngestRateLimiter.Key(IPAddress.Parse("203.0.113.8")).ShouldNotBe(ClientIngestRateLimiter.Key(IPAddress.Parse("203.0.113.7")));
    }

    [Fact]
    public void Key_IPv6InOneSlash64_IsTheSame()
    {
        var first = ClientIngestRateLimiter.Key(IPAddress.Parse("2001:db8:1:2:aaaa:bbbb:cccc:dddd"));
        var second = ClientIngestRateLimiter.Key(IPAddress.Parse("2001:db8:1:2::1"));

        first.ShouldBe("2001:db8:1:2::/64");
        second.ShouldBe(first);
    }

    [Fact]
    public void Key_IPv6InAnotherSlash64_Differs()
        => ClientIngestRateLimiter.Key(IPAddress.Parse("2001:db8:1:3::1"))
            .ShouldNotBe(ClientIngestRateLimiter.Key(IPAddress.Parse("2001:db8:1:2::1")));

    [Fact]
    public void Key_IPv4MappedIPv6_IsTheIPv4Address()
        => ClientIngestRateLimiter.Key(IPAddress.Parse("::ffff:203.0.113.7")).ShouldBe("203.0.113.7");

    [Fact]
    public void Key_NoAddress_IsOneSharedKey()
        => ClientIngestRateLimiter.Key(null).ShouldBe("unknown");

    [Fact]
    public void TryAcquire_TwoAddressesOfOneSlash64_ShareOneBudget()
    {
        var limiter = new ClientIngestRateLimiter(perMinute: 2, new FakeTimeProvider());

        limiter.TryAcquire(ClientIngestRateLimiter.Key(IPAddress.Parse("2001:db8::1")), 1).ShouldBeTrue();
        limiter.TryAcquire(ClientIngestRateLimiter.Key(IPAddress.Parse("2001:db8::2")), 1).ShouldBeTrue();
        limiter.TryAcquire(ClientIngestRateLimiter.Key(IPAddress.Parse("2001:db8::3")), 1).ShouldBeFalse();

        // Another /64 has its own budget.
        limiter.TryAcquire(ClientIngestRateLimiter.Key(IPAddress.Parse("2001:db8:0:1::1")), 1).ShouldBeTrue();
    }

    [Fact]
    public void TryAcquire_TableFullOfLiveCallers_AdmitsANewCallerByDroppingTheLeastRecentlySeen()
    {
        var time = new FakeTimeProvider();
        var limiter = new ClientIngestRateLimiter(perMinute: 1, time, maxTrackedKeys: 2);

        limiter.TryAcquire("a", 1).ShouldBeTrue();
        time.Advance(TimeSpan.FromSeconds(1));
        limiter.TryAcquire("b", 1).ShouldBeTrue();
        time.Advance(TimeSpan.FromSeconds(1));

        // The table is full and both windows are live: the new caller is still admitted.
        limiter.TryAcquire("c", 1).ShouldBeTrue();

        // "b" (seen after "a") kept its window and its spent budget; "a" was dropped and starts again.
        limiter.TryAcquire("b", 1).ShouldBeFalse();
        limiter.TryAcquire("a", 1).ShouldBeTrue();
    }

    [Fact]
    public void TryAcquire_TableFull_DropsExpiredWindowsBeforeLiveOnes()
    {
        var time = new FakeTimeProvider();
        var limiter = new ClientIngestRateLimiter(perMinute: 1, time, maxTrackedKeys: 2);

        limiter.TryAcquire("old", 1).ShouldBeTrue();
        time.Advance(TimeSpan.FromSeconds(61));
        limiter.TryAcquire("live", 1).ShouldBeTrue();

        limiter.TryAcquire("new", 1).ShouldBeTrue();

        // The live caller is still held to its budget.
        limiter.TryAcquire("live", 1).ShouldBeFalse();
    }
}
