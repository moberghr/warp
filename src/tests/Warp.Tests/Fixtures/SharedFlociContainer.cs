using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SQS;
using Amazon.SQS.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace Warp.Tests.Fixtures;

// Process-wide Floci (an AWS emulator speaking the SQS and SNS APIs, MIT, no account) for the SQS bridge
// tests. One container for the run; every test makes its own queues with unique names, so tests never share
// state and nothing needs resetting. WARP_TEST_FLOCI_IMAGE swaps the image (another LocalStack-compatible
// emulator, or a newer Floci).
internal static class SharedFlociContainer
{
    private const string DefaultImage = "floci/floci:2.5.0";
    private const int Port = 4566;

    // Never read: the field keeps the started container referenced for the whole run (Testcontainers' reaper removes it
    // when the process exits), so the unread-field diagnostics do not apply.
#pragma warning disable IDE0052, S4487
    private static IContainer? _container;
#pragma warning restore IDE0052, S4487
    private static string? _serviceUrl;
    private static readonly SemaphoreSlim _initLock = new(1, 1);

    public static async Task<AmazonSQSClient> CreateSqsClientAsync(CancellationToken ct)
    {
        var serviceUrl = await EnsureStartedAsync(ct);

        return new AmazonSQSClient(new BasicAWSCredentials("test", "test"), new AmazonSQSConfig { ServiceURL = serviceUrl, AuthenticationRegion = "us-east-1" });
    }

    public static async Task<AmazonSimpleNotificationServiceClient> CreateSnsClientAsync(CancellationToken ct)
    {
        var serviceUrl = await EnsureStartedAsync(ct);

        return new AmazonSimpleNotificationServiceClient(new BasicAWSCredentials("test", "test"), new AmazonSimpleNotificationServiceConfig { ServiceURL = serviceUrl, AuthenticationRegion = "us-east-1" });
    }

    // A fresh queue per call. Returns its URL and ARN.
    public static async Task<(string Url, string Arn)> CreateQueueAsync(IAmazonSQS sqs, string prefix, Dictionary<string, string>? attributes = null, CancellationToken ct = default)
    {
        var created = await sqs.CreateQueueAsync(
            new CreateQueueRequest
            {
                QueueName = $"{prefix}-{Guid.NewGuid():N}",
                Attributes = attributes,
            },
            ct);
        var arn = await sqs.GetQueueAttributesAsync(created.QueueUrl, ["QueueArn"], ct);

        return (created.QueueUrl, arn.Attributes["QueueArn"]);
    }

    private static async Task<string> EnsureStartedAsync(CancellationToken ct)
    {
        if (_serviceUrl != null)
        {
            return _serviceUrl;
        }

        await _initLock.WaitAsync(ct);
        try
        {
            if (_serviceUrl == null)
            {
                var image = Environment.GetEnvironmentVariable("WARP_TEST_FLOCI_IMAGE") is { Length: > 0 } configured ? configured : DefaultImage;
                var container = new ContainerBuilder(image)
                    .WithPortBinding(Port, assignRandomHostPort: true)
                    .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Listening on: http"))
                    .Build();
                await container.StartAsync(ct);
                _container = container;
                _serviceUrl = $"http://{container.Hostname}:{container.GetMappedPublicPort(Port)}";
            }

            return _serviceUrl;
        }
        finally
        {
            _initLock.Release();
        }
    }
}
