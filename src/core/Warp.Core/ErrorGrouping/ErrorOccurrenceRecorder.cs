using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warp.Core.Data.Entities;
using Warp.Core.Enums;

namespace Warp.Core.ErrorGrouping;

// Off every hot path: callers are background loops (a bridge listener). One small save on Warp's own context
// (§2.14), so it works in any process AddWarp registered.
internal sealed class ErrorOccurrenceRecorder : IErrorOccurrenceRecorder
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IOptions<WarpConfiguration> _configuration;
    private readonly TimeProvider _time;
    private readonly ILogger<ErrorOccurrenceRecorder> _logger;

    public ErrorOccurrenceRecorder(IServiceScopeFactory scopes, IOptions<WarpConfiguration> configuration, TimeProvider time, ILogger<ErrorOccurrenceRecorder> logger)
    {
        _scopes = scopes;
        _configuration = configuration;
        _time = time;
        _logger = logger;
    }

    public async Task RecordAsync(ErrorOccurrenceReport report, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);

        // Job, Endpoint, Adapter and Client occurrences are written by their own pipelines, with their own
        // counting rules (§8.29); a second writer would double-count them.
        if (report.Source is not ErrorSource.Bridge)
        {
            throw new ArgumentException($"Error source {report.Source} is recorded by Warp itself; {nameof(IErrorOccurrenceRecorder)} accepts {ErrorSource.Bridge} only.", nameof(report));
        }

        if (string.IsNullOrWhiteSpace(report.ErrorType))
        {
            throw new ArgumentException("An error occurrence needs an error type.", nameof(report));
        }

        var configuration = _configuration.Value;
        if (configuration.ErrorGroupingInterval is null)
        {
            return;
        }

        var occurrence = ErrorOccurrenceFactory.FromError(
            report.Source,
            report.ErrorType,
            report.Message,
            report.Stack,
            report.Culprit,
            report.TraceId,
            configuration.ApplicationName,
            _time.GetUtcNow().UtcDateTime,
            configuration.ApplicationVersion,
            configuration.ApplicationEnvironment);

        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<IWarpContext>().Context;
            context.Set<ErrorOccurrence>().Add(occurrence);
            await context.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record a {Source} error occurrence ({ErrorType}) for {Culprit}", report.Source, report.ErrorType, report.Culprit);
        }
    }
}
