using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Warp.Core;
using Warp.Core.Enums;
using Warp.Core.ErrorGrouping;

namespace Warp.Tests.ErrorGrouping;

[Trait("Category", "NoDb")]
public class ErrorOccurrenceRecorderTests
{
    [TimedTheory]
    [InlineData(ErrorSource.Job)]
    [InlineData(ErrorSource.Endpoint)]
    [InlineData(ErrorSource.Adapter)]
    [InlineData(ErrorSource.Client)]
    public async Task RecordAsync_SourceOwnedByAWarpPipeline_ThrowsNamingTheAllowedSource(ErrorSource source)
    {
        var scopes = new Mock<IServiceScopeFactory>(MockBehavior.Strict);
        var recorder = new ErrorOccurrenceRecorder(scopes.Object, Options.Create(new WarpConfiguration()), TimeProvider.System, NullLogger<ErrorOccurrenceRecorder>.Instance);

        var error = await Should.ThrowAsync<ArgumentException>(() => recorder.RecordAsync(Report(source), CancellationToken.None));

        error.Message.ShouldContain(nameof(ErrorSource.Bridge));
        error.Message.ShouldContain(source.ToString());
        scopes.VerifyNoOtherCalls();
    }

    [TimedFact]
    public async Task RecordAsync_GroupingOff_WritesNothing()
    {
        var scopes = new Mock<IServiceScopeFactory>(MockBehavior.Strict);
        var recorder = new ErrorOccurrenceRecorder(scopes.Object, Options.Create(new WarpConfiguration { ErrorGroupingInterval = null }), TimeProvider.System, NullLogger<ErrorOccurrenceRecorder>.Instance);

        await recorder.RecordAsync(Report(ErrorSource.Bridge), CancellationToken.None);

        scopes.VerifyNoOtherCalls();
    }

    private static ErrorOccurrenceReport Report(ErrorSource source) => new()
    {
        Source = source,
        ErrorType = "UnmappableMessage",
        Culprit = "q",
    };
}
