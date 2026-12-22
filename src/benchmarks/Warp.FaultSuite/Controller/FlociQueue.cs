using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Warp.FaultSuite.Controller;

/// <summary>
/// An SQS queue on a Floci container (an AWS emulator) of the trial's own, for the bridge scenario. Messages left in
/// flight by a receiver come back after <see cref="VisibilityTimeout"/>. Set <c>WARP_TEST_FLOCI_IMAGE</c> for another
/// image, as the test suite does.
/// </summary>
public sealed class FlociQueue : IAsyncDisposable
{
    public static readonly TimeSpan VisibilityTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The message attribute the bridge's type mapper reads.</summary>
    public const string TypeAttribute = "Type";

    private const string DefaultImage = "floci/floci:2.5.0";
    private const int Port = 4566;

    private readonly IContainer _container;
    private readonly AmazonSQSClient _sqs;

    private FlociQueue(IContainer container, AmazonSQSClient sqs, string serviceUrl, string queueUrl)
    {
        _container = container;
        _sqs = sqs;
        ServiceUrl = serviceUrl;
        QueueUrl = queueUrl;
    }

    public string ServiceUrl { get; }

    public string QueueUrl { get; }

    public static async Task<FlociQueue> StartAsync()
    {
        var image = Environment.GetEnvironmentVariable("WARP_TEST_FLOCI_IMAGE") is { Length: > 0 } configured ? configured : DefaultImage;
        var container = new ContainerBuilder(image)
            .WithPortBinding(Port, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Listening on: http"))
            .Build();
        await container.StartAsync();
        var serviceUrl = $"http://{container.Hostname}:{container.GetMappedPublicPort(Port)}";
        var sqs = Client(serviceUrl);
        var created = await sqs.CreateQueueAsync(
            new CreateQueueRequest
            {
                QueueName = $"fault-{Guid.NewGuid():N}",
                Attributes = new() { [QueueAttributeName.VisibilityTimeout] = ((int)VisibilityTimeout.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture) },
            });

        return new FlociQueue(container, sqs, serviceUrl, created.QueueUrl);
    }

    /// <summary>An SQS client for the emulator, as a worker builds it.</summary>
    public static AmazonSQSClient Client(string serviceUrl) =>
        new(new BasicAWSCredentials("test", "test"), new AmazonSQSConfig { ServiceURL = serviceUrl, AuthenticationRegion = "us-east-1" });

    /// <summary>Sends <paramref name="count"/> messages of one mapped type, ten per call; returns their broker ids.</summary>
    public async Task<IReadOnlyList<string>> SendAsync(int count, string typeName)
    {
        var ids = new List<string>(count);
        for (var sent = 0; sent < count; sent += 10)
        {
            var entries = Enumerable.Range(sent, Math.Min(10, count - sent))
                .Select(x =>
                    new SendMessageBatchRequestEntry
                    {
                        Id = x.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        MessageBody = $"{{\"order\":\"order-{x}\"}}",
                        MessageAttributes = new() { [TypeAttribute] = new MessageAttributeValue { DataType = "String", StringValue = typeName } },
                    })
                .ToList();
            var response = await _sqs.SendMessageBatchAsync(new SendMessageBatchRequest { QueueUrl = QueueUrl, Entries = entries });
            if (response.Failed is { Count: > 0 } failed)
            {
                throw new InvalidOperationException($"SQS refused {failed.Count} messages: {failed[0].Message}");
            }

            ids.AddRange(response.Successful.Select(x => x.MessageId));
        }

        return ids;
    }

    /// <summary>Messages received and not yet deleted (in flight), and messages waiting.</summary>
    public async Task<(int InFlight, int Visible)> CountAsync()
    {
        var attributes = await _sqs.GetQueueAttributesAsync(
            QueueUrl,
            [QueueAttributeName.ApproximateNumberOfMessagesNotVisible, QueueAttributeName.ApproximateNumberOfMessages]);

        return (attributes.ApproximateNumberOfMessagesNotVisible, attributes.ApproximateNumberOfMessages);
    }

    /// <summary>
    /// Receives every visible message (up to <paramref name="expected"/>, for at most <paramref name="deadline"/>) and
    /// makes each visible again at once; returns their broker ids. Used with no listener running, to see which
    /// messages a killed receiver left behind.
    /// </summary>
    public async Task<IReadOnlyList<string>> PeekAsync(int expected, TimeSpan deadline)
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        using var timeout = new CancellationTokenSource(deadline);
        try
        {
            while (seen.Count < expected)
            {
                var received = await _sqs.ReceiveMessageAsync(
                    new ReceiveMessageRequest { QueueUrl = QueueUrl, MaxNumberOfMessages = 10, WaitTimeSeconds = 1, VisibilityTimeout = 60 },
                    timeout.Token);
                foreach (var message in received.Messages ?? [])
                {
                    seen[message.MessageId] = message.ReceiptHandle;
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // The deadline: what was received so far is the answer.
        }

        // Made visible again whatever ended the peek, on a budget of its own.
        using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var chunk in seen.Chunk(10))
        {
            await _sqs.ChangeMessageVisibilityBatchAsync(
                QueueUrl,
                [.. chunk.Select((x, i) => new ChangeMessageVisibilityBatchRequestEntry(i.ToString(System.Globalization.CultureInfo.InvariantCulture), x.Value) { VisibilityTimeout = 0 })],
                restore.Token);
        }

        return [.. seen.Keys];
    }

    public async ValueTask DisposeAsync()
    {
        _sqs.Dispose();
        await _container.DisposeAsync();
    }
}
