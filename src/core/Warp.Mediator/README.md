# Moberg.Warp.Mediator

An in-memory mediator for .NET 10 and .NET 11. You define a request and its handler, and send the request through `IMediator`: the handler runs in the same process and returns a typed response. Streams and pipeline behaviors work the same way. A source generator registers your handlers and behaviors, so there is no assembly scanning at startup.

It has one dependency, `Microsoft.Extensions.DependencyInjection.Abstractions`.

## Install

```shell
dotnet add package Moberg.Warp.Mediator
```

A web or worker application already has a service container. A plain console application also needs `Microsoft.Extensions.DependencyInjection`.

## Example

```csharp
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Warp.Core.Handlers;

var services = new ServiceCollection();
services.AddWarpMediator();

await using var provider = services.BuildServiceProvider();
await using var scope = provider.CreateAsyncScope();
var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();

Console.WriteLine(await mediator.Send(new Greet("Ana")));

await foreach (var number in mediator.CreateStream(new CountTo(3)))
{
    Console.WriteLine(number);
}

// A request and its one handler.
public sealed record Greet(string Name) : IRequest<string>;

public sealed class GreetHandler : IRequestHandler<Greet, string>
{
    public Task<string> HandleAsync(Greet request, CancellationToken cancellationToken) =>
        Task.FromResult($"Hello {request.Name}");
}

// A stream: items are produced as the caller reads them.
public sealed record CountTo(int Last) : IStreamRequest<int>;

public sealed class CountToHandler : IStreamRequestHandler<CountTo, int>
{
    public async IAsyncEnumerable<int> HandleAsync(
        CountTo request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var i = 1; i <= request.Last; i++)
        {
            await Task.Delay(100, cancellationToken);

            yield return i;
        }
    }
}

// A behavior: runs around every request's handler.
public sealed class LoggingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    public async Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TRequest, TResponse> next,
        CancellationToken cancellationToken)
    {
        Console.WriteLine($"Handling {typeof(TRequest).Name}");

        return await next(request, cancellationToken);
    }
}
```

The types are in the namespace `Warp.Core.Handlers`, the same one they have in `Moberg.Warp.Core`.

### What is registered

`AddWarpMediator()` registers `IMediator`, and the handlers and public, non-nested behaviors of every assembly that was built with this package and whose code has run.

A referenced library's code first runs when something uses it. If a library holds handlers and nothing has used it yet when you call `AddWarpMediator()`, name it:

```csharp
services.AddWarpMediator(null, typeof(SomeLibraryRequest).Assembly);
```

### A scope per send

By default a handler runs in the scope `IMediator` was resolved from. To give each send a scope of its own, which helps where one scope lives long (Blazor Server):

```csharp
services.AddWarpMediator(x => x.ScopePerSend = true);
```

### Telemetry

Each send and stream reports an activity and two metrics, `warp.mediator.duration` and `warp.mediator.in_flight`, on the activity source and meter named `Warp`. They are recorded only while something listens.

## What it does not include

- **No jobs and no database.** Nothing is stored, retried or scheduled: `Send` runs now, and an exception goes to the caller.
- **No in-memory notifications.** A request has exactly one handler. To deliver one message to many handlers, use messages in `Moberg.Warp.Core`, which are stored in your database.

## Moving to Moberg.Warp.Core

[`Moberg.Warp.Core`](https://www.nuget.org/packages/Moberg.Warp.Core) adds background jobs, messages, recurring jobs and a dashboard on your own database. It depends on this package and contains the same mediator, so your requests, handlers and behaviors work unchanged. `AddWarp` registers the mediator itself. Keep all Warp packages on the same version.

## Compared with other in-process mediators

Two other packages, at the versions Warp's benchmark measures:

- **MediatR 12.5.0.** The newest version is 15.0.0. Since 13.0.0 MediatR is under the Reciprocal Public License 1.5 or a commercial license, and its [FAQ](https://luckypennysoftware.com/faq) says that production use needs a license key; without one the library runs and logs a warning. 12.5.0 is the last version under Apache-2.0, so that is the one measured.
- **Mediator 3.0.2** (`Mediator.SourceGenerator` with `Mediator.Abstractions`). The newest stable version.

Versions and licenses were checked on 23 December 2026.

| | Moberg.Warp.Mediator | MediatR 12.5.0 | Mediator 3.0.2 |
|---|---|---|---|
| Handler registration | Source generator | [Scans the assemblies you name](https://docs.mediatr.io/en/latest/Setup.html) at startup | [Source generator](https://github.com/martinothamar/Mediator#readme) |
| Dispatch | At run time: a cached generic method called through reflection, then typed calls | At run time | Generated code |
| Streams | Yes | Yes | Yes |
| Behaviors for requests and for streams | Yes | Yes | Yes |
| Behavior registration | Automatic for public, non-nested classes | By hand | By hand |
| Notifications to many handlers | **No** | Yes, with a choice of publisher | Yes, with a choice of publisher |
| Pre- and post-processors, exception handlers | **No** (write a behavior) | Yes | Yes |
| Separate command and query types | **No** | No, commands and queries are requests | Yes |
| Build warning for a request without a handler | **No** (throws on send) | Not documented | Yes |
| Native AOT | **Not supported** | Not documented | A stated goal, with settings for it |
| A scope per send | Built in, optional | Not documented | Not documented |
| Activity and metrics | Built in | Not documented | Not documented in 3.0.2 |
| Default lifetime of the mediator and handlers | Scoped mediator, transient handlers | Transient | Singleton |
| Handler return type | `Task<T>` | `Task<T>` | `ValueTask<T>` |
| Target frameworks | .NET 10, .NET 11 | .NET Standard 2.0, .NET 6 | .NET Standard 2.0, .NET 8 |
| Package dependencies on .NET 10 | DI abstractions | DI abstractions, `MediatR.Contracts` | DI abstractions |
| License | MIT | Apache-2.0 | MIT |

If you need notifications in memory or Native AOT, one of the others fits better. Warp's mediator is meant for applications that want requests, streams and behaviors now, and the same handler model for background jobs later.

### Measured

Moberg.Warp.Mediator is the slowest of the three per call in this benchmark.

Time and allocated memory for one `Send` to a handler that returns a cached object, with 0, 1 and 5 behaviors that only call the next one. Each package is registered with its own default lifetimes; the behaviors are transient in all three. Streams are not measured.

| Behaviors | Moberg.Warp.Mediator | MediatR 12.5.0 | Mediator 3.0.2 |
|---|---|---|---|
| 0 | 136 ns / 376 B | 56 ns / 200 B | 7.8 ns / 0 B |
| 1 | 186 ns / 560 B | 116 ns / 440 B | 10 ns / 0 B |
| 5 | 389 ns / 1,104 B | 214 ns / 1,016 B | 23 ns / 0 B |

One run of Warp 11.0 (commit `0133b9bc`) on a cloud VM: Intel Xeon 6973P-C, 8 logical cores, Ubuntu 26.04 in a container, .NET 10.0.16 (SDK 11.0.101), BenchmarkDotNet 0.14.0.

To run it yourself, from a clone of the [repository](https://github.com/moberghr/warp):

```shell
dotnet run -c Release --project src/benchmarks/Warp.Benchmarks -- --filter "*MediatorBenchmark*"
```

The `Warp_SourceGen` row of its output is an internal variant that applications do not get.

## Documentation

- [Requests, streams and behaviors](https://moberghr.github.io/warp/docs/patterns/requests)
- [Handlers in several projects](https://moberghr.github.io/warp/docs/operations/multi-project-source-gen)
- [Release notes](https://moberghr.github.io/warp/docs/releases)
