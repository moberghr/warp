using Shouldly;
using Warp.Core.Services;

namespace Warp.Tests.Observability;

// The Statistic key a server stores a job type it cannot run under (#558): it fits the key column, reads back, and two
// long names that share their start stay two keys.
[Trait("Category", "NoDb")]
public sealed class UnhandledJobTypeKeyTests
{
    [Fact]
    public void UnhandledType_ShortName_ReadsBackAsWritten()
    {
        var server = Guid.NewGuid();

        var key = ServerGaugeKeys.UnhandledType(server, UnhandledTypeProblem.HandlerNotFound, "Shop.Orders.InvoiceHandler");

        ServerGaugeKeys.TryReadUnhandledType(key, out var readServer, out var problem, out var name).ShouldBeTrue();
        (readServer, problem, name).ShouldBe((server, UnhandledTypeProblem.HandlerNotFound, "Shop.Orders.InvoiceHandler"));
        key.ShouldStartWith(ServerGaugeKeys.UnhandledTypes(server));
    }

    [Fact]
    public void UnhandledType_NamesLongerThanTheKey_FitAndStayDistinct()
    {
        var server = Guid.NewGuid();
        var start = "Shop." + new string('A', 600);

        var first = ServerGaugeKeys.UnhandledType(server, UnhandledTypeProblem.TypeNotFound, start + ".One");
        var second = ServerGaugeKeys.UnhandledType(server, UnhandledTypeProblem.TypeNotFound, start + ".Two");

        first.Length.ShouldBe(ServerGaugeKeys.MaxKeyLength);
        second.Length.ShouldBe(ServerGaugeKeys.MaxKeyLength);
        first.ShouldNotBe(second);
        ServerGaugeKeys.TryReadUnhandledType(first, out _, out _, out var name).ShouldBeTrue();
        name.ShouldStartWith("Shop.AAAA");
    }

    [Fact]
    public void TryReadUnhandledType_RunningJobGauge_IsNotAReport()
    {
        ServerGaugeKeys.TryReadUnhandledType(ServerGaugeKeys.RunningJobs(Guid.NewGuid()), out _, out _, out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(4L, false)]
    [InlineData(5_000L, true)]
    public void ReadUnhandledJobs_AValueWritten_ReadsBackTheCountAndWhetherItIsALowerBound(long jobs, bool atLeast)
    {
        ServerGaugeKeys.ReadUnhandledJobs(ServerGaugeKeys.UnhandledJobs(jobs, atLeast)).ShouldBe((jobs, atLeast));
    }
}
