using System.Net;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Warp.Bridge.Sqs;
using Warp.Core;
using Warp.Core.BackgroundServices;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Tests.Fixtures;

namespace Warp.Tests.Bridge.Sqs;

// Faults an emulator cannot produce on demand, through a stubbed IAmazonSQS and an in-memory SQLite database.
[Trait("Category", "NoDb")]
public sealed class SqsListenerFaultTests : IAsyncLifetime
{
    private const string QueueUrl = "https://sqs.eu-west-1.amazonaws.com/000000000000/in";

    private readonly Mock<IAmazonSQS> _sqs = new();
    private SqliteConnection _connection = null!;
    private ServiceProvider _provider = null!;

    private static CancellationToken CT => Xunit.TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        await _connection.OpenAsync(CT);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<HarnessContext>(o => o.UseSqlite(_connection));
        services.AddSingleton(_sqs.Object);
        services.AddSingleton<Warp.Core.Data.IDatabaseExceptionClassifier, FakeExceptionClassifier>();
        services.AddWarp<HarnessContext>(opt =>
        {
            opt.Schema = null;
            opt.UseInProcessLock();
            opt.AddSqsListener(QueueUrl, x => x.Mapper = SqsMappers.TypeAttribute().Map<SqsPurchaseEvent>("PurchaseEvent"));
        });
        _provider = services.BuildServiceProvider(validateScopes: true);

        await using var scope = _provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<HarnessContext>().Database.EnsureCreatedAsync(CT);
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [TimedFact]
    public async Task PollOnceAsync_DeleteEntryFails_KeepsTheJobAndReportsTheFailure()
    {
        ReceiveReturns(Message("m-1"), Message("m-2"));
        _sqs.Setup(x => x.DeleteMessageBatchAsync(It.IsAny<DeleteMessageBatchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeleteMessageBatchResponse
            {
                Successful = [new DeleteMessageBatchResultEntry { Id = "0" }],
                Failed = [new BatchResultErrorEntry { Id = "1", Code = "ReceiptHandleIsInvalid", SenderFault = true }],
            });

        var outcome = await Listener().PollOnceAsync(CT);

        outcome.ShouldBe(new SqsPollOutcome(Received: 2, Created: 2, Duplicates: 0, Unmapped: 0, Failed: 0, DeleteFailures: 1));
        (await CountAsync<Job>()).ShouldBe(2);
    }

    [TimedFact]
    public async Task PollOnceAsync_DeleteThrowsAfterCommit_KeepsTheJobs()
    {
        ReceiveReturns(Message("m-1"));
        _sqs.Setup(x => x.DeleteMessageBatchAsync(It.IsAny<DeleteMessageBatchRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonSQSException("throttled") { StatusCode = HttpStatusCode.ServiceUnavailable });

        var outcome = await Listener().PollOnceAsync(CT);

        outcome.ShouldBe(new SqsPollOutcome(Received: 1, Created: 1, Duplicates: 0, Unmapped: 0, Failed: 0, DeleteFailures: 1));
        (await CountAsync<Job>()).ShouldBe(1);
        (await CountAsync<ReceivedMessage>()).ShouldBe(1);
    }

    [TimedFact]
    public async Task PollOnceAsync_ReceiveThrottled_ThrowsAndCreatesNothing()
    {
        _sqs.Setup(x => x.ReceiveMessageAsync(It.IsAny<ReceiveMessageRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonSQSException("Rate exceeded") { ErrorCode = "ThrottlingException" });

        await Should.ThrowAsync<AmazonSQSException>(() => Listener().PollOnceAsync(CT));

        (await CountAsync<Job>()).ShouldBe(0);
        _sqs.Verify(x => x.DeleteMessageBatchAsync(It.IsAny<DeleteMessageBatchRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TimedFact]
    public async Task PollOnceAsync_EmptyReceive_DoesNothing()
    {
        _sqs.Setup(x => x.ReceiveMessageAsync(It.IsAny<ReceiveMessageRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiveMessageResponse());

        var outcome = await Listener().PollOnceAsync(CT);

        outcome.ShouldBe(SqsPollOutcome.Empty);
        _sqs.Verify(x => x.DeleteMessageBatchAsync(It.IsAny<DeleteMessageBatchRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private SqsListenerService<HarnessContext> Listener() =>
        _provider.GetServices<WarpBackgroundService>()
            .OfType<SqsListenerService<HarnessContext>>()
            .Single();

    private void ReceiveReturns(params Message[] messages) =>
        _sqs.Setup(x => x.ReceiveMessageAsync(It.IsAny<ReceiveMessageRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReceiveMessageResponse { Messages = [.. messages] });

    private async Task<int> CountAsync<T>()
        where T : class
    {
        await using var scope = _provider.CreateAsyncScope();

        return await scope.ServiceProvider.GetRequiredService<HarnessContext>().Set<T>().CountAsync(CT);
    }

    private static Message Message(string id) =>
        new()
        {
            MessageId = id,
            ReceiptHandle = $"rh-{id}",
            Body = "{\"orderId\":\"o-1\"}",
            MessageAttributes = new() { ["Type"] = new MessageAttributeValue { DataType = "String", StringValue = "PurchaseEvent" } },
        };

    public sealed class HarnessContext(DbContextOptions<HarnessContext> options) : DbContext(options);
}
