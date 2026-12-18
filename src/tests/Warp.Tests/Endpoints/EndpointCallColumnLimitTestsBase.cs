using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Warp.Core;
using Warp.Core.Data.Entities;
using Warp.Core.Endpoints;
using Warp.Core.Enums;
using Warp.Core.Logging;
using Warp.Core.Observability;
using Warp.Http.Observability;
using Warp.Tests.Fixtures;
using Warp.Tests.Helpers;

namespace Warp.Tests.Endpoints;

/// <summary>
/// Every value the inbound observability middleware takes from a request (or from the host's selector, principal and
/// exception) is cut to the length of the <see cref="EndpointCallLog"/> column it is stored in, read from the model
/// (<see cref="ColumnFit"/>), and the record then persists on every provider. Each such value is longer than its column.
/// </summary>
[GenerateDatabaseTests]
public abstract class EndpointCallColumnLimitTestsBase : IAsyncLifetime
{
    private readonly IDatabaseFixture _fixture;

    protected EndpointCallColumnLimitTestsBase(IDatabaseFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _fixture.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [TimedFact]
    public async Task Request_EveryCallerValueLongerThanItsColumn_RecordFitsTheModelAndPersists()
    {
        typeof(LongNamedException<Dictionary<string, List<int>>, Dictionary<string, List<long>>, Dictionary<string, List<short>>>).FullName!.Length
            .ShouldBeGreaterThan(512, "the exception's type name must be longer than its column for this test");

        var recorder = new CapturingRecorder();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.AddSingleton<IEndpointCallRecorder>(recorder);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.Configure<WarpConfiguration>(_ => { });
        builder.Services.Configure<WarpEndpointObservabilityOptions>(x =>
        {
            x.UseForwardedForIp = true;
            x.GroupSelector = context => context.Request.Headers["X-Group"].ToString();
        });

        await using var app = builder.Build();

        // The request's activity with the browser session in its baggage, and a signed-in user, as a host's own
        // middleware (OpenTelemetry, authentication) would leave them.
        app.Use(async (context, next) =>
        {
            using var activity = new Activity("request")
                .AddBaggage(WarpTelemetryAttributes.SessionId, new string('s', 5_000))
                .Start();
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, new string('u', 5_000))], "test"));

            try
            {
                await next(context);
            }
            catch (LongNamedException<Dictionary<string, List<int>>, Dictionary<string, List<long>>, Dictionary<string, List<short>>>)
            {
                // The response has started; the exception is the record's, not the client's.
            }
        });
        app.UseRouting();
        app.UseWarpHttpObservability();

        // Thrown after the response started, so the middleware records the call in the request's own flow, with the
        // activity above current (an exception before the response is recorded when the response completes).
        app.MapGet("/fail", async context =>
        {
            await context.Response.WriteAsync("partial", Ct);
            await context.Response.Body.FlushAsync(Ct);

            throw new LongNamedException<Dictionary<string, List<int>>, Dictionary<string, List<long>>, Dictionary<string, List<short>>>(new string('e', 9_000));
        }).WithMetadata(new WarpEndpointIdentity("GET", "/fail", "Fail"));
        await app.StartAsync(Ct);
        using var client = app.GetTestClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/fail");
        request.Headers.TryAddWithoutValidation("User-Agent", new string('a', 5_000)).ShouldBeTrue();
        request.Headers.Add("X-Forwarded-For", new string('9', 5_000) + ", 203.0.113.7");
        request.Headers.Add("X-Group", new string('g', 5_000));
        using var response = await client.SendAsync(request, Ct);

        var record = await recorder.WaitForRecordAsync();
        record.Outcome.ShouldBe(AdapterCallOutcome.Failed);

        // Request and response headers and bodies are unbounded columns; this record captured none.
        await using var context = _fixture.CreateContext();
        record.ShouldFitColumns<EndpointCallRecord, EndpointCallLog>(context.Model);
        record.ExceptionMessage.ShouldNotBeNull().ShouldStartWith("eee");

        await EndpointCallFlusher<TestContext>.PersistBatchAsync(context, [record], new WarpConfiguration(), TimeProvider.System, Ct);
        (await _fixture.CreateContext().Set<EndpointCallLog>().AsNoTracking().CountAsync(Ct)).ShouldBe(1);
    }

    // Generic over three generic types so its full name is longer than the ExceptionType column.
    public sealed class LongNamedException<T1, T2, T3> : Exception
    {
        public LongNamedException()
        {
        }

        public LongNamedException(string message)
            : base(message)
        {
        }

        public LongNamedException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private sealed class CapturingRecorder : IEndpointCallRecorder
    {
        private readonly TaskCompletionSource<EndpointCallRecord> _record = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Record(EndpointCallRecord record) => _record.TrySetResult(record);

        // The record of an exception before the response started is written when the response completes.
        public Task<EndpointCallRecord> WaitForRecordAsync() => _record.Task.WaitAsync(Ct);
    }
}
