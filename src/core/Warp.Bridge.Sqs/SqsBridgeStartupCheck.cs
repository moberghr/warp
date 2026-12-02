using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Warp.Bridge.Sqs;

// Handlers are registered by the generated registry inside AddWarp, which can run after UseSqsBridge, so a
// local handler of a sent type is only visible once registration is over. The worker resolves the LAST
// IJobHandler<T>, so without this check a local handler would silently replace the send.
internal sealed class SqsBridgeStartupCheck : IHostedService
{
    private readonly IServiceCollection _services;
    private readonly IReadOnlyList<SqsSendRegistration> _registrations;

    public SqsBridgeStartupCheck(IServiceCollection services, IReadOnlyList<SqsSendRegistration> registrations)
    {
        _services = services;
        _registrations = registrations;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Check(_services, _registrations);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static void Check(IServiceCollection services, IEnumerable<SqsSendRegistration> registrations)
    {
        foreach (var registration in registrations)
        {
            var local = services
                .Where(x => x.ServiceType == registration.HandlerInterface)
                .Where(x => x.ImplementationType != registration.BridgeHandler)
                .Select(x => x.ImplementationType?.FullName ?? "a factory registration")
                .ToList();

            if (local.Count > 0)
            {
                throw new InvalidOperationException(
                    $"{registration.JobType.Name} is sent to SQS by the bridge, so it cannot also have a local handler "
                    + $"({string.Join(", ", local)}). Remove the handler or the Send<{registration.JobType.Name}>() mapping.");
            }
        }
    }
}
