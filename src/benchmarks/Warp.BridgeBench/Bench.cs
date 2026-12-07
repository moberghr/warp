using System.Diagnostics;
using System.Globalization;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Warp.Bridge.Aws;
using Warp.Core;
using Warp.Core.Bridging;
using Warp.Core.Data.Entities;
using Warp.Core.Entities;
using Warp.Core.Enums;
using Warp.Provider.PostgreSql;
using Warp.Provider.SqlServer;
using Warp.Worker;
using SqsAttribute = Amazon.SQS.Model.MessageAttributeValue;

namespace Warp.BridgeBench;

public sealed record RunSettings(
    string Mode,
    string Db,
    string Broker,
    int N,
    int Listeners,
    int MaxMessages,
    bool Execute,
    int Workers,
    string Target,
    int Run,
    int WaitSeconds,
    bool Capture,
    string PostgreSql,
    string SqlServer,
    string FlociUrl);

/// <summary>
/// One measured run. Every mode goes through the same steps: a fresh database, a warm-up of 200 messages or jobs on a
/// host of its own (so the window does not pay for building the EF model, the SDK client or the first connection),
/// the warm-up's rows deleted, the backlog written with no server running, then the window: start the server, wait
/// until the backlog is staged (receive) or completed (send, drain), stop.
/// </summary>
public static class Bench
{
    private const int WarmUp = 200;
    private const string MemoryAddress = "mem://bench/in";
    private const string MemorySendAddress = "mem://bench/out";
    private static readonly BasicAWSCredentials EmulatorCredentials = new("test", "test");
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(20);

    public static async Task<RunResult> RunAsync(RunSettings s)
    {
        var observer = new EfObserver();
        observer.Start();
        observer.Capture = s.Capture;
        var database = $"bb_{s.Mode}_{s.Db}_{Guid.NewGuid():N}"[..40];
        var connectionString = string.Equals(s.Db, "pg", StringComparison.Ordinal)
            ? $"{s.PostgreSql};Database={database};Maximum Pool Size=200"
            : $"{s.SqlServer};Database={database};Max Pool Size=200";
        using var sqs = new AmazonSQSClient(EmulatorCredentials, new AmazonSQSConfig { ServiceURL = s.FlociUrl, AuthenticationRegion = "us-east-1" });
        using var sns = new AmazonSimpleNotificationServiceClient(EmulatorCredentials, new AmazonSimpleNotificationServiceConfig { ServiceURL = s.FlociUrl, AuthenticationRegion = "us-east-1" });
        var floci = string.Equals(s.Broker, "floci", StringComparison.Ordinal);
        var memory = new MemoryBroker();
        var timing = new TimingHolder();

        // The broker addresses: a fresh queue (and topic) per run on the emulator, a fixed name in memory.
        string? queueUrl = null;
        string? topicArn = null;
        if (floci)
        {
            queueUrl = (await sqs.CreateQueueAsync($"bb-{Guid.NewGuid():N}")).QueueUrl;
            if (string.Equals(s.Mode, "send", StringComparison.Ordinal) && string.Equals(s.Target, "topic", StringComparison.Ordinal))
            {
                topicArn = (await sns.CreateTopicAsync($"bb-{Guid.NewGuid():N}")).TopicArn;
                var queueArn = (await sqs.GetQueueAttributesAsync(queueUrl, ["QueueArn"])).Attributes["QueueArn"];
                await sns.SubscribeAsync(new SubscribeRequest
                {
                    TopicArn = topicArn,
                    Protocol = "sqs",
                    Endpoint = queueArn,
                    Attributes = new() { ["RawMessageDelivery"] = "true" },
                });
            }
        }

        var receiveAddress = floci ? queueUrl! : MemoryAddress;

        // The warm-up listens on a queue of its own: a long poll still open at the emulator when the warm-up host stops
        // would take a batch of the measured backlog and hide it for the visibility timeout.
        var warmQueueUrl = floci ? (await sqs.CreateQueueAsync($"bb-warm-{Guid.NewGuid():N}")).QueueUrl : null;

        IHost Build(string? listenUrl) => Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.SetMinimumLevel(LogLevel.Warning))
            .ConfigureServices(services =>
            {
                services.AddDbContext<BenchContext>(x => UseDb(x, s.Db, connectionString));
                services.AddSingleton<IAmazonSQS>(sqs);
                services.AddSingleton<IAmazonSimpleNotificationService>(sns);
                services.AddKeyedSingleton<IBridgeBroker>(MemoryBroker.Kind, (_, _) => timing.For("mem", memory));
                services.AddWarpServer<BenchContext>(opt =>
                {
                    UseProvider(opt, s.Db);
                    opt.WorkerCount = s.Workers;

                    // Staging alone: a service-only server runs the listeners and never claims a job.
                    opt.RunWorker = !string.Equals(s.Mode, "receive", StringComparison.Ordinal) || s.Execute;
                    if (string.Equals(s.Mode, "receive", StringComparison.Ordinal))
                    {
                        for (var i = 0; i < s.Listeners; i++)
                        {
                            var name = string.Create(CultureInfo.InvariantCulture, $"bench-{i}");
                            if (floci)
                            {
                                opt.AddSqsListener(listenUrl!, x =>
                                {
                                    x.Name = name;
                                    x.MaxMessages = s.MaxMessages;
                                    x.WaitTimeSeconds = s.WaitSeconds;
                                    x.Receive<BenchEvent>();
                                });
                            }
                            else
                            {
                                opt.AddBridgeListener(MemoryBroker.Kind, new BridgeListenerOptions(MemoryAddress)
                                {
                                    Name = name,
                                    MaxMessages = s.MaxMessages,
                                    Mapper = BridgeMappers.OneType<BenchEvent>(),
                                });
                            }
                        }
                    }

                    if (string.Equals(s.Mode, "send", StringComparison.Ordinal))
                    {
                        if (floci && topicArn is not null)
                        {
                            opt.UseAwsBridge(x => x.Send<BenchSend>().ToTopic(topicArn));
                        }
                        else if (floci)
                        {
                            opt.UseAwsBridge(x => x.Send<BenchSend>().ToQueue(queueUrl!));
                        }
                        else
                        {
                            opt.AddBridgeSend<BenchSend>(MemoryBroker.Kind, MemorySendAddress);
                        }
                    }
                });
                TimingHolder.Wrap(services, "sqs", timing);
                TimingHolder.Wrap(services, "sns", timing);
            })
            .Build();

        // A fresh database, created through the application's context as a host's first migration would.
        await using (var setup = Build(queueUrl).Services.CreateAsyncScope())
        {
            var context = setup.ServiceProvider.GetRequiredService<BenchContext>();
            await context.Database.EnsureDeletedAsync();
            await context.Database.EnsureCreatedAsync();
        }

        var harnessServices = new ServiceCollection();
        harnessServices.AddDbContext<BenchContext>(x => UseDb(x, s.Db, connectionString));
        harnessServices.AddWarp<BenchContext>(x => UseProvider(x, s.Db));
        await using var harness = harnessServices.BuildServiceProvider();

        // Warm-up on a host of its own, then its rows go.
        await PrefillAsync(s, WarmUp, sqs, memory, warmQueueUrl, harness);
        using (var warm = Build(warmQueueUrl))
        {
            await warm.StartAsync();
            await WaitAsync(harness, s, WarmUp, warmQueueUrl ?? receiveAddress, stagedOnly: !s.Execute);
            await warm.StopAsync();
        }

        await DeleteRowsAsync(harness);

        // The backlog, written with no server running.
        var prefill = Stopwatch.StartNew();
        await PrefillAsync(s, s.N, sqs, memory, queueUrl, harness);
        prefill.Stop();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{s.Mode}/{s.Db}/{s.Broker}: prefilled {s.N:N0} in {prefill.Elapsed.TotalSeconds:0.0} s"));

        var result = string.Equals(s.Mode, "enqueue", StringComparison.Ordinal)
            ? await EnqueueWindowAsync(s, Build(queueUrl), observer)
            : await WindowAsync(s, Build(queueUrl), observer, timing, harness, receiveAddress);

        if (floci)
        {
            await sqs.DeleteQueueAsync(queueUrl);
            await sqs.DeleteQueueAsync(warmQueueUrl);
            if (topicArn is not null)
            {
                await sns.DeleteTopicAsync(topicArn);
            }
        }

        await DropAsync(harness);

        return result;
    }

    // Receive, send, drain: start the server, wait for the backlog, stop.
    private static async Task<RunResult> WindowAsync(RunSettings s, IHost host, EfObserver observer, TimingHolder timing, ServiceProvider harness, string receiveAddress)
    {
        using var running = host;
        var receive = string.Equals(s.Mode, "receive", StringComparison.Ordinal);
        var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        observer.Reset();
        timing.Reset();
        var windowStart = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        await host.StartAsync();

        double? stagedSeconds = null;
        EfSnapshot? efAtStaged = null;
        BrokerSnapshot? brokerAtStaged = null;
        double? cpuAtStaged = null;
        if (receive)
        {
            await WaitAsync(harness, s, s.N, receiveAddress, stagedOnly: true);
            stagedSeconds = clock.Elapsed.TotalSeconds;
            efAtStaged = observer.Snapshot();
            brokerAtStaged = timing.Snapshot();
            process.Refresh();
            cpuAtStaged = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
        }

        double? executedSeconds = null;
        if (!receive || s.Execute)
        {
            await WaitAsync(harness, s, s.N, receiveAddress, stagedOnly: false);
            executedSeconds = clock.Elapsed.TotalSeconds;
        }

        var ef = observer.Snapshot();
        var brokerTimes = timing.Snapshot();
        process.Refresh();
        var cpu = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
        await host.StopAsync();

        await using var scope = harness.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<BenchContext>();
        double? stagedSteady = null;
        if (receive)
        {
            var times = await context.Set<ReceivedMessage>()
                .TagWith(EfObserver.HarnessTag)
                .GroupBy(x => 1)
                .Select(x => new { First = x.Min(y => y.ReceivedAt), Last = x.Max(y => y.ReceivedAt) })
                .SingleAsync();
            stagedSteady = Rate(s.N, (times.Last - times.First).TotalSeconds);
        }

        double? executedSteady = null;
        if (executedSeconds is not null)
        {
            var times = await context.Set<JobLog>()
                .TagWith(EfObserver.HarnessTag)
                .Where(x => x.EventType == "Completed")
                .GroupBy(x => 1)
                .Select(x => new { First = x.Min(y => y.Timestamp), Last = x.Max(y => y.Timestamp) })
                .SingleAsync();
            executedSteady = Rate(s.N, (times.Last - times.First).TotalSeconds);
        }

        var staged = efAtStaged ?? ef;
        var brokerStaged = brokerAtStaged ?? brokerTimes;

        return new RunResult(
            s.Mode,
            s.Db,
            s.Broker,
            s.N,
            s.Listeners,
            s.MaxMessages,
            s.Execute,
            s.Workers,
            s.Target,
            s.Run,
            windowStart,
            stagedSeconds,
            stagedSeconds is { } st ? s.N / st : null,
            stagedSteady,
            executedSeconds,
            executedSeconds is { } ex ? s.N / ex : null,
            executedSteady,
            (double)staged.Commands / s.N,
            (double)staged.Commits / s.N,
            (double)ef.Commands / s.N,
            (double)ef.Commits / s.N,
            staged.ListenerSaves,
            staged.ListenerSaves > 0 ? staged.ListenerSaveMs / staged.ListenerSaves : null,
            staged.ListenerSaves > 0 ? (double)staged.ListenerSaveCommands / staged.ListenerSaves : null,
            brokerStaged,
            brokerTimes,
            (cpuAtStaged ?? cpu) / s.N,
            cpu / s.N,
            Environment.ProcessorCount,
            ReadLoad(),
            observer.Capture ? new Dictionary<string, long>(observer.CommandShapes, StringComparer.Ordinal) : null,
            observer.Capture ? new Dictionary<string, long>(observer.CommitShapes, StringComparer.Ordinal) : null);
    }

    // Plain Warp's publish of the same messages, batched like the listener (MaxMessages per save, Listeners loops
    // at once): what staging costs without the bridge (no inbox row, no source metadata, no received counters).
    private static async Task<RunResult> EnqueueWindowAsync(RunSettings s, IHost host, EfObserver observer)
    {
        using var running = host;
        var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        observer.Reset();
        var windowStart = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        var next = -1;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, s.Listeners),
            new ParallelOptions { MaxDegreeOfParallelism = s.Listeners },
            async (_, ct) =>
            {
                while (true)
                {
                    var start = Interlocked.Add(ref next, s.MaxMessages) - s.MaxMessages + 1;
                    if (start >= s.N)
                    {
                        return;
                    }

                    await using var scope = host.Services.CreateAsyncScope();
                    var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
                    for (var i = start; i < Math.Min(s.N, start + s.MaxMessages); i++)
                    {
                        await publisher.Enqueue(new BenchEvent { Index = i, Payload = Payloads.Body });
                    }

                    await publisher.SaveChangesAsync(ct);
                }
            });
        var seconds = clock.Elapsed.TotalSeconds;
        var ef = observer.Snapshot();
        process.Refresh();
        var cpu = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
        var empty = new BrokerSnapshot(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

        return new RunResult(
            s.Mode,
            s.Db,
            s.Broker,
            s.N,
            s.Listeners,
            s.MaxMessages,
            s.Execute,
            s.Workers,
            s.Target,
            s.Run,
            windowStart,
            seconds,
            s.N / seconds,
            s.N / seconds,
            null,
            null,
            null,
            (double)ef.Commands / s.N,
            (double)ef.Commits / s.N,
            (double)ef.Commands / s.N,
            (double)ef.Commits / s.N,
            0,
            null,
            null,
            empty,
            empty,
            cpu / s.N,
            cpu / s.N,
            Environment.ProcessorCount,
            ReadLoad(),
            observer.Capture ? new Dictionary<string, long>(observer.CommandShapes, StringComparer.Ordinal) : null,
            observer.Capture ? new Dictionary<string, long>(observer.CommitShapes, StringComparer.Ordinal) : null);
    }

    // Receive: the messages at the broker. Send and drain: the jobs, one save per thousand (a host publishing a
    // backlog batches it the same way). Enqueue: nothing; its window is the publishing.
    private static async Task PrefillAsync(RunSettings s, int count, AmazonSQSClient sqs, MemoryBroker memory, string? queueUrl, ServiceProvider harness)
    {
        switch (s.Mode)
        {
            case "receive" when queueUrl is not null:
                var next = -10;
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, 16),
                    new ParallelOptions { MaxDegreeOfParallelism = 16 },
                    async (_, ct) =>
                    {
                        int start;
                        while ((start = Interlocked.Add(ref next, 10)) < count)
                        {
                            var entries = Enumerable.Range(start, Math.Min(10, count - start))
                                .Select(x =>
                                    new SendMessageBatchRequestEntry
                                    {
                                        Id = x.ToString(CultureInfo.InvariantCulture),
                                        MessageBody = Messages.Body(x),
                                        MessageAttributes = Messages.Attributes(Guid.NewGuid().ToString())
                                            .ToDictionary(y => y.Key, y => new SqsAttribute { DataType = "String", StringValue = y.Value }, StringComparer.Ordinal),
                                    })
                                .ToList();
                            var response = await sqs.SendMessageBatchAsync(new SendMessageBatchRequest { QueueUrl = queueUrl, Entries = entries }, ct);
                            if (response.Failed is { Count: > 0 } failed)
                            {
                                throw new InvalidOperationException($"Prefill failed: {failed[0].Code} {failed[0].Message}");
                            }
                        }
                    });
                break;
            case "receive":
                memory.Fill(count);
                break;
            case "send":
            case "drain":
                for (var start = 0; start < count; start += 1000)
                {
                    await using var scope = harness.CreateAsyncScope();
                    var publisher = scope.ServiceProvider.GetRequiredService<IPublisher>();
                    for (var i = start; i < Math.Min(count, start + 1000); i++)
                    {
                        if (string.Equals(s.Mode, "send", StringComparison.Ordinal))
                        {
                            await publisher.Enqueue(new BenchSend { Index = i, Payload = Payloads.Body });
                        }
                        else
                        {
                            await publisher.Enqueue(new NoopJob { Index = i, Payload = Payloads.Body });
                        }
                    }

                    await publisher.SaveChangesAsync();
                }

                break;
        }
    }

    private static async Task WaitAsync(ServiceProvider harness, RunSettings s, int count, string receiveAddress, bool stagedOnly)
    {
        if (string.Equals(s.Mode, "enqueue", StringComparison.Ordinal))
        {
            return;
        }

        var deadline = Stopwatch.StartNew();
        var receive = string.Equals(s.Mode, "receive", StringComparison.Ordinal);
        while (true)
        {
            await using var scope = harness.CreateAsyncScope();
            var context = scope.ServiceProvider.GetRequiredService<BenchContext>();
            var done = receive && stagedOnly
                ? await context.Set<ReceivedMessage>()
                    .TagWith(EfObserver.HarnessTag)
                    .Where(x => x.Source == receiveAddress)
                    .LongCountAsync()
                : await context.Set<Job>()
                    .TagWith(EfObserver.HarnessTag)
                    .Where(x => x.Kind == JobKind.Job)
                    .Where(x => x.CurrentState == State.Completed)
                    .LongCountAsync();
            if (done >= count)
            {
                return;
            }

            if (deadline.Elapsed > Deadline)
            {
                throw new TimeoutException($"Only {done} of {count} after {Deadline}");
            }

            await Task.Delay(100);
        }
    }

    private static async Task DeleteRowsAsync(ServiceProvider harness)
    {
        await using var scope = harness.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<BenchContext>();
        await context.Set<JobLog>().TagWith(EfObserver.HarnessTag).ExecuteDeleteAsync();
        await context.Set<Job>().TagWith(EfObserver.HarnessTag).ExecuteDeleteAsync();
        await context.Set<ReceivedMessage>().TagWith(EfObserver.HarnessTag).ExecuteDeleteAsync();
        await context.Set<SentMessage>().TagWith(EfObserver.HarnessTag).ExecuteDeleteAsync();
    }

    private static async Task DropAsync(ServiceProvider harness)
    {
        await using var scope = harness.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BenchContext>().Database.EnsureDeletedAsync();
    }

    private static double? Rate(int count, double seconds) => seconds > 0 ? count / seconds : null;

    private static double ReadLoad()
    {
        try
        {
            // Linux has it as a file; macOS only through sysctl.
            if (File.Exists("/proc/loadavg"))
            {
                return double.Parse(File.ReadAllText("/proc/loadavg").Split(' ')[0], CultureInfo.InvariantCulture);
            }

            using var uptime = Process.Start(new ProcessStartInfo("sysctl", "-n vm.loadavg") { RedirectStandardOutput = true, UseShellExecute = false })!;
            var text = uptime.StandardOutput.ReadToEnd().Trim('{', '}', ' ', '\n');
            uptime.WaitForExit();

            return double.Parse(text.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0], CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static void UseDb(DbContextOptionsBuilder options, string db, string connectionString)
    {
        if (string.Equals(db, "pg", StringComparison.Ordinal))
        {
            options.UseNpgsql(connectionString);
        }
        else
        {
            options.UseSqlServer(connectionString);
        }
    }

    private static void UseProvider<TBuilder>(TBuilder builder, string db)
        where TBuilder : IWarpBuilder<BenchContext>
    {
        if (string.Equals(db, "pg", StringComparison.Ordinal))
        {
            builder.UsePostgreSql();
        }
        else
        {
            builder.UseSqlServer();
        }
    }
}

/// <summary>
/// The timing decorators, one per broker kind, created on first resolve. The AWS package registers its brokers as keyed
/// singletons from a factory; <see cref="Wrap"/> replaces that registration with one that decorates what the original
/// factory builds, so the bridge runs its own broker code with a stopwatch around each call.
/// </summary>
public sealed class TimingHolder
{
    private readonly Dictionary<string, TimingBroker> _brokers = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public TimingBroker For(string kind, IBridgeBroker inner)
    {
        lock (_lock)
        {
            if (!_brokers.TryGetValue(kind, out var broker))
            {
                broker = new TimingBroker(inner);
                _brokers[kind] = broker;
            }

            return broker;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            foreach (var broker in _brokers.Values)
            {
                broker.Times.Reset();
            }
        }
    }

    public BrokerSnapshot Snapshot()
    {
        lock (_lock)
        {
            var all = _brokers.Values
                .Select(x => x.Times.Snapshot())
                .ToList();

            return new BrokerSnapshot(
                all.Sum(x => x.Receives),
                all.Sum(x => x.Received),
                all.Sum(x => x.ReceiveMs),
                all.Sum(x => x.EmptyReceives),
                all.Sum(x => x.EmptyReceiveMs),
                all.Sum(x => x.Acknowledges),
                all.Sum(x => x.AcknowledgeMs),
                all.Sum(x => x.Gaps),
                all.Sum(x => x.GapMs),
                all.Sum(x => x.Sends),
                all.Sum(x => x.SendMs),
                all.Sum(x => x.BetweenMs));
        }
    }

    public static void Wrap(IServiceCollection services, string kind, TimingHolder holder)
    {
        var original = services.LastOrDefault(x => x.ServiceType == typeof(IBridgeBroker) && x.IsKeyedService && Equals(x.ServiceKey, kind));
        if (original?.KeyedImplementationFactory is not { } factory)
        {
            return;
        }

        services.Remove(original);
        services.AddKeyedSingleton<IBridgeBroker>(kind, (sp, key) => holder.For(kind, (IBridgeBroker)factory(sp, key)));
    }
}
