using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Warp.Core.Handlers;

namespace Warp.Core.Bridging;

// Handlers are registered by the generated registry inside AddWarp, which can run after a bridge send is
// registered, so a local handler of a sent type is only visible once registration is over. The worker
// resolves the LAST IJobHandler<T>, so without this check a local handler would silently replace the send.
internal sealed class BridgeStartupCheck : IHostedService
{
    private readonly IServiceCollection _services;

    public BridgeStartupCheck(IServiceCollection services)
    {
        _services = services;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Check(_services);

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static void Check(IServiceCollection services)
    {
        var registrations = services
            .Where(x => x.ServiceType == typeof(BridgeSendRegistration))
            .Select(x => x.ImplementationInstance)
            .OfType<BridgeSendRegistration>();

        foreach (var registration in registrations)
        {
            var handlerInterface = typeof(IJobHandler<>).MakeGenericType(registration.JobType);
            var local = services
                .Where(x => x.ServiceType == handlerInterface)
                .Where(x => !ReferenceEquals(x.ImplementationFactory, registration.HandlerFactory))
                .Select(x => x.ImplementationType?.FullName ?? "a factory registration")
                .ToList();

            if (local.Count > 0)
            {
                throw new InvalidOperationException(
                    $"{registration.JobType.Name} is sent through the {registration.BrokerKind} bridge, so it cannot also have a local handler "
                    + $"({string.Join(", ", local)}). Remove the handler or the bridge send.");
            }
        }
    }
}
