---
sidebar_position: 3
---

# Requests

Requests implement `IRequest<TResponse>` and have a **single handler** that returns a typed response. Unlike jobs and messages, requests are **not persisted to the database** — they execute immediately in-process via `IMediator.Send()`.

Use requests for queries, commands that need a response, or any synchronous in-process work that benefits from the pipeline.

## Install

`Moberg.Warp.Core` includes the mediator, and `AddWarp` / `AddWarpServer` register it. If you use Warp for jobs, there is nothing more to do.

To use requests and streams **without jobs and without a database**, install the mediator package on its own. It does not depend on Warp.Core or EF Core:

```bash
dotnet add package Moberg.Warp.Mediator
```

```csharp
using Warp.Core.Handlers;

builder.Services.AddWarpMediator();
```

The types are the same and in the same namespace, so moving to `Moberg.Warp.Core` later changes no request, handler or behavior.

`AddWarpMediator()` registers `IMediator` and the handlers and behaviors of **every loaded assembly**, not only of the project that calls it. A handler library that nothing has used yet is not loaded; name it so that its handlers are registered:

```csharp
builder.Services.AddWarpMediator(null, typeof(SomeLibraryRequest).Assembly);
```

See [Multi-Project Source Generation](../operations/multi-project-source-gen.md#when-a-librarys-handlers-are-found).

## Define a request

```csharp
public class GetUser : IRequest<UserDto>
{
    public int UserId { get; set; }
}

public class GetUserHandler : IRequestHandler<GetUser, UserDto>
{
    private readonly AppDbContext _db;

    public GetUserHandler(AppDbContext db) => _db = db;

    public async Task<UserDto> HandleAsync(GetUser request, CancellationToken ct)
    {
        var user = await _db.Users.FindAsync(request.UserId, ct);
        return new UserDto { Id = user.Id, Name = user.Name };
    }
}
```

## Send

Inject `IMediator` and call `Send()`:

```csharp
public class UserController : ControllerBase
{
    private readonly IMediator _mediator;

    public async Task<IActionResult> GetUser(int id)
    {
        var user = await _mediator.Send(new GetUser { UserId = id });
        return Ok(user);
    }
}
```

## How it works

1. `Send()` resolves `IRequestHandler<TRequest, TResponse>` from DI
2. Wraps the handler in the `IPipelineBehavior<TRequest, TResponse>` chain
3. Executes in-process, returns `TResponse` directly
4. No database, no Job entity, no worker involved

## A scope per send (Blazor Server)

By default a handler runs in the DI scope `IMediator` was resolved from. In an HTTP request that is one scope per request. In Blazor Server it is the circuit's scope, which lives as long as the browser tab, so every send from a page shares one scoped `DbContext`: concurrent component work throws "A second operation was started on this context instance", and tracked entities pile up.

Turn on a scope per send to give each `Send` and `CreateStream` its own scope, disposed when the send returns or the stream finishes:

```csharp
builder.Services.AddWarp<AppDbContext>(opt =>
{
    opt.Mediator.ScopePerSend = true;
});
```

With the mediator package alone, set it on `AddWarpMediator`:

```csharp
builder.Services.AddWarpMediator(x => x.ScopePerSend = true);
```

The handler's `DbContext` and `IPublisher` then belong to the same short-lived scope, so one `SaveChangesAsync` commits the business rows and the jobs together.

State bound to the outer scope (tenant, acting user) does not follow automatically. Register an `ISendScopeInitializer` for each piece; all of them run before the handler is resolved:

```csharp
public sealed class TenantScopeInitializer : ISendScopeInitializer
{
    public void Initialize(IServiceProvider parent, IServiceProvider child)
    {
        var tenant = parent.GetRequiredService<TenantScope>();
        if (tenant.IsSet)
        {
            child.GetRequiredService<TenantScope>().Set(tenant.Id);
        }
    }
}

builder.Services.AddSingleton<ISendScopeInitializer, TenantScopeInitializer>();
```

What to know:

- **Nested sends get their own scope too.** A handler that calls `mediator.Send` does not share its `DbContext` with the inner handler; each commits its own work.
- **Warp HTTP endpoints keep the request's scope.** A request already has one scope, so an endpoint's handler still shares the request's `DbContext`.
- **Streams:** the scope is created when enumeration starts and disposed when it ends or is abandoned.
- **Jobs are unaffected.** A worker already runs each job in its own scope.
- An application that calls both `AddWarp` and `AddWarpMediator` gets a scope per send when either of them turned it on.

## Key differences from Jobs/Messages

| | Jobs/Messages | Requests |
|---|---|---|
| Storage | Persisted to database | In-memory only |
| Execution | Background worker | Immediate, in-process |
| Response | None (Unit) | Typed TResponse |
| Retries | Automatic | None (caller handles errors) |
| Dashboard | Visible in UI | Not visible |
| Interface | `IPublisher.Enqueue` / `Publish` | `IMediator.Send` |

## Pipeline Behaviors

All three patterns (jobs, messages, requests) run through a unified pipeline. Implement `IPipelineBehavior<TRequest, TResponse>` to add cross-cutting concerns like logging, validation, or timing:

```csharp
public class LoggingBehavior<TRequest, TResponse> : IPipelineBehavior<TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    private readonly ILogger<LoggingBehavior<TRequest, TResponse>> _logger;

    public LoggingBehavior(ILogger<LoggingBehavior<TRequest, TResponse>> logger) => _logger = logger;

    public async Task<TResponse> HandleAsync(
        TRequest request,
        RequestHandlerDelegate<TRequest, TResponse> next,
        CancellationToken ct)
    {
        _logger.LogInformation("Handling {RequestType}", typeof(TRequest).Name);
        var response = await next(request, ct);
        _logger.LogInformation("Handled {RequestType}", typeof(TRequest).Name);
        return response;
    }
}
```

### Registration

A public behavior class that is not nested in another class is registered by the source generator, like a handler. There is nothing to add, and registering it again by hand runs it twice.

The generator leaves out internal and nested behavior classes. Register those yourself:

```csharp
builder.Services.AddTransient(typeof(IPipelineBehavior<,>), typeof(LoggingBehavior<,>));
```

Behaviors run in registration order, the first one outermost, and the handler is the innermost call. The order among behaviors the generator registers is not defined, so when the order matters, make those classes internal and register them in the order you want.

## Streams

Stream requests implement `IStreamRequest<TResponse>` (which extends `IRequest<IAsyncEnumerable<TResponse>>`) and return `IAsyncEnumerable<TResponse>` — items are yielded lazily, one at a time. Like all request types, streams are part of the unified type hierarchy. `IPipelineBehavior` applies at the request level (auth, logging). Streams are not persisted to the database.

### Define a stream request

```csharp
public class GetUsers : IStreamRequest<UserDto>
{
    public string Role { get; set; }
}

public class GetUsersHandler : IStreamRequestHandler<GetUsers, UserDto>
{
    private readonly AppDbContext _db;

    public GetUsersHandler(AppDbContext db) => _db = db;

    public async IAsyncEnumerable<UserDto> HandleAsync(GetUsers request, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var user in _db.Users.Where(x => x.Role == request.Role).AsAsyncEnumerable().WithCancellation(ct))
        {
            yield return new UserDto { Id = user.Id, Name = user.Name };
        }
    }
}
```

### CreateStream

Inject `IMediator` and call `CreateStream()`:

```csharp
await foreach (var user in mediator.CreateStream(new GetUsers { Role = "Admin" }))
{
    Console.WriteLine(user.Name);
}
```

### Stream pipeline behaviors

Streams use a separate pipeline — `IStreamPipelineBehavior<TRequest, TResponse>`:

```csharp
public class StreamTimingBehavior<T, TResponse> : IStreamPipelineBehavior<T, TResponse>
    where T : IStreamRequest<TResponse>
{
    public async IAsyncEnumerable<TResponse> HandleAsync(T request, StreamHandlerDelegate<T, TResponse> next, [EnumeratorCancellation] CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        await foreach (var item in next(request, ct).WithCancellation(ct))
        {
            yield return item;
        }

        _logger.LogInformation("Streamed {Type} in {Ms}ms", typeof(T).Name, sw.ElapsedMilliseconds);
    }
}
```

### Key differences from Requests

| | Requests | Streams |
|---|---|---|
| Interface | `IRequest<T>` | `IStreamRequest<T>` (extends `IRequest<IAsyncEnumerable<T>>`) |
| Handler | `IRequestHandler<TReq, T>` | `IStreamRequestHandler<TReq, T>` |
| Return type | `Task<T>` | `IAsyncEnumerable<T>` |
| Request pipeline | `IPipelineBehavior` | `IPipelineBehavior` (same, applies automatically) |
| Enumeration pipeline | N/A | `IStreamPipelineBehavior` |
| Dispatch | `mediator.Send()` | `mediator.CreateStream()` |
| Execution | Eager — single result | Lazy — items yielded on demand |
