using Shouldly;
using Warp.Core.Enums;
using Warp.Core.Services;

namespace Warp.Tests.Observability;

// The Statistic key a server stores a job type it cannot run under (#558): it fits the key column, reads back, and two
// long names that share their start stay two keys, and a cut name reads back as cut.
[Trait("Category", "NoDb")]
public sealed class UnhandledJobTypeKeyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnhandledType_ShortName_ReadsBackAsWritten(bool message)
    {
        var server = Guid.NewGuid();
        var (kind, problem) = message ? (JobKind.Message, UnhandledTypeProblem.NoHandler) : (JobKind.Job, UnhandledTypeProblem.HandlerNotFound);

        var key = ServerGaugeKeys.UnhandledType(server, problem, "Shop.Orders.InvoiceHandler", kind);

        ServerGaugeKeys.TryReadUnhandledType(key, out var read).ShouldBeTrue();
        read.ShouldBe(new UnhandledTypeKey(server, kind, problem, "Shop.Orders.InvoiceHandler", NameCut: false));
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
        ServerGaugeKeys.TryReadUnhandledType(first, out var read).ShouldBeTrue();
        read.Name.ShouldStartWith("Shop.AAAA");
        read.NameCut.ShouldBeTrue();
    }

    [Fact]
    public void TryReadUnhandledType_RunningJobGauge_IsNotAReport()
    {
        ServerGaugeKeys.TryReadUnhandledType(ServerGaugeKeys.RunningJobs(Guid.NewGuid()), out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData(4L, false)]
    [InlineData(5_000L, true)]
    public void ReadUnhandledJobs_AValueWritten_ReadsBackTheCountAndWhetherItIsALowerBound(long jobs, bool atLeast)
    {
        ServerGaugeKeys.ReadUnhandledJobs(ServerGaugeKeys.UnhandledJobs(jobs, atLeast)).ShouldBe((jobs, atLeast));
    }
}
