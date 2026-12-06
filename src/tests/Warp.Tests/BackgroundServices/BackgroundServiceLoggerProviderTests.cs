using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Warp.Core.BackgroundServices;

namespace Warp.Tests.BackgroundServices;

// One provider per logger category; when one class backs several services, a log call reaches the service running on
// its flow, and a call made on no service's flow reaches none rather than the wrong one.
[Trait("Category", "NoDb")]
public sealed class BackgroundServiceLoggerProviderTests
{
    [TimedFact]
    public void Resolve_TwoServicesAndNoServiceOnTheFlow_RoutesNowhere()
    {
        var provider = new BackgroundServiceLoggerProvider("Acme.Worker");
        provider.AddService("a", LogLevel.Information, Mock.Of<IBackgroundServiceLogCollector>());
        provider.AddService("b", LogLevel.Information, Mock.Of<IBackgroundServiceLogCollector>());

        provider.Resolve().ShouldBeNull();
    }

    [TimedFact]
    public void Resolve_OneService_RoutesToItWithoutAFlow()
    {
        var provider = new BackgroundServiceLoggerProvider("Acme.Worker");
        var collector = Mock.Of<IBackgroundServiceLogCollector>();
        provider.AddService("a", LogLevel.Information, collector);

        provider.Resolve().ShouldNotBeNull().Collector.ShouldBeSameAs(collector);
    }

    [TimedFact]
    public void CreateLogger_AnotherCategory_IsTheNullLogger()
    {
        new BackgroundServiceLoggerProvider("Acme.Worker").CreateLogger("Acme.Other").ShouldBeSameAs(NullLogger.Instance);
    }
}
