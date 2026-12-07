using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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

    [TimedFact]
    public async Task RecordAsync_BlankErrorType_Throws()
    {
        var scopes = new Mock<IServiceScopeFactory>(MockBehavior.Strict);
        var recorder = new ErrorOccurrenceRecorder(scopes.Object, Options.Create(new WarpConfiguration()), TimeProvider.System, NullLogger<ErrorOccurrenceRecorder>.Instance);

        var error = await Should.ThrowAsync<ArgumentException>(() => recorder.RecordAsync(new ErrorOccurrenceReport { Source = ErrorSource.Bridge, ErrorType = " ", Culprit = "q" }, CancellationToken.None));

        error.Message.ShouldContain("error type");
    }

    [TimedFact]
    public async Task RecordAsync_SaveFails_CompletesAndLogsAWarning()
    {
        var scopes = new Mock<IServiceScopeFactory>();
        scopes.Setup(x => x.CreateScope()).Throws(new InvalidOperationException("database down"));
        var logger = new CapturingLogger();
        var recorder = new ErrorOccurrenceRecorder(scopes.Object, Options.Create(new WarpConfiguration()), TimeProvider.System, logger);

        await recorder.RecordAsync(Report(ErrorSource.Bridge), CancellationToken.None);

        logger.Entries.ShouldHaveSingleItem().ShouldBe((LogLevel.Warning, typeof(InvalidOperationException)));
    }

    [TimedFact]
    public async Task RecordAsync_Cancelled_Throws()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var scopes = new Mock<IServiceScopeFactory>();
        scopes.Setup(x => x.CreateScope()).Throws(new OperationCanceledException(cts.Token));
        var recorder = new ErrorOccurrenceRecorder(scopes.Object, Options.Create(new WarpConfiguration()), TimeProvider.System, NullLogger<ErrorOccurrenceRecorder>.Instance);

        await Should.ThrowAsync<OperationCanceledException>(() => recorder.RecordAsync(Report(ErrorSource.Bridge), cts.Token));
    }

    private static ErrorOccurrenceReport Report(ErrorSource source) => new()
    {
        Source = source,
        ErrorType = "UnmappableMessage",
        Culprit = "q",
    };

    private sealed class CapturingLogger : ILogger<ErrorOccurrenceRecorder>
    {
        public List<(LogLevel Level, Type? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception?.GetType()));
    }
}
