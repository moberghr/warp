---
sidebar_position: 3
---

# Multi-Project Source Generation

Warp's mediator dispatch and HTTP endpoints are emitted by source generators (`Warp.SourceGenerator`, `Warp.Http.SourceGenerator`) at compile time. In single-project solutions this is invisible — you write a handler, it gets registered. In multi-project solutions there are a few patterns you need to know about, because the handlers of every assembly whose code has run are registered in the host.

## How the generator decides what to register

The source generator ships in `Moberg.Warp.Mediator`, which `Moberg.Warp.Core` depends on, so every project that references either package gets it once. Each project gets its own pass:

1. The generator looks at the handlers and pipeline behaviors **declared in that project**: handlers of `IRequest<>` and `IStreamRequest<>`, and, when the project references Warp.Core, of `IJob` and `IMessage`. The request, job or message type itself may live in a referenced project.
2. It emits internal code that registers what it found, and a `[ModuleInitializer]` that hands that registration to Warp **when code of the assembly first runs**.
3. `AddWarp`, `AddWarpServer` and `AddWarpMediator` add the registrations of all assemblies whose code has run so far to your `IServiceCollection`. Each registration is added once per service collection, also when a host calls several of these methods.

This means: **every handler of every assembly whose code has run ends up in your host's DI graph**, whichever project calls `AddWarp`.

That's usually what you want. In single-host solutions, "all handlers everywhere" is convenient. In multi-host solutions (API + Workers + BackOffice all built from the same monorepo), it isn't — your API host shouldn't have to satisfy worker-only dependencies just because it uses something from the worker assembly.

## When a library's handlers are found

.NET loads a referenced assembly when it is first used, not at startup, and its registrations are handed over when its own code first runs. A library's handlers are therefore registered only if the library has been used by the time `AddWarp` or `AddWarpMediator` runs. Loading it with `Assembly.Load` alone is not enough. That is usually so when `Program.cs` calls a setup method of the library or registers a DbContext that lives in it.

It is not so when the library is used only inside endpoints or controllers, or when the host uses a contracts project and nothing names the project with the handlers:

```csharp
builder.Services.AddWarp<AppDbContext>(opt => opt.UsePostgreSql());

var app = builder.Build();

// The first use of the library, long after AddWarp: "No handler registered for GetUser".
app.MapGet("/user", (IMediator mediator) => mediator.Send(new GetUser()));
```

`Send` then throws, and a job of that library fails on the server. Warp 10.1 behaves the same; its documentation said otherwise.

To be sure, name the library's assembly. Any type of it will do:

```csharp
// Before AddWarp / AddWarpServer. Also registers the library's job and message handlers.
builder.Services.AddWarpMediator(null, typeof(SomeLibraryMarker).Assembly);

builder.Services.AddWarpServer<AppDbContext>(opt => opt.UsePostgreSql());
```

`ExcludeHandlersFromAssembly` (Pattern 2) applies to what it adds, whether you call it before or after `AddWarp`. The host's own handlers need nothing: its code is already running.

## Pattern 1: Internal generated classes — no CS0436

Everything the generator emits is `internal`, so a host and a library that both have handlers each keep their own copy. A public generated type with the same name in both raises CS0436, which breaks the build under `TreatWarningsAsErrors`. Up to 10.1 two of the generated classes, `GeneratedMediator` and `GeneratedJobDispatcher`, were still public and could cause it; since 11.0 they are internal.

You don't need to do anything to benefit from this. If you suppressed `CS0436` for Warp's generated types, you can remove that.

## Pattern 2: Excluding handlers from a referenced assembly

When a host references an assembly whose handlers it doesn't want in its DI graph, exclude that assembly with `opt.ExcludeHandlersFromAssembly(...)`:

```csharp
// API host's Program.cs
builder.Services.AddWarp<AppDbContext>(opt =>
{
    opt.UsePostgreSql();

    // The API host references Domain → which is also referenced by Workers.
    // Workers defines IJobHandler<SendWelcomeEmail> with a worker-only IEmailDispatcher
    // dependency that the API host can't satisfy. Don't register handlers from Workers
    // into the API host's DI graph.
    opt.ExcludeHandlersFromAssembly(typeof(WorkersAssemblyMarker).Assembly);
});
```

What `ExcludeHandlersFromAssembly` actually does:

- The excluded assembly still hands its registrations over when it loads.
- After `AddWarp` has added the registrations, it walks the `IServiceCollection` and removes any `IRequestHandler<,>`, `IJobHandler<>`, `IMessageHandler<>`, or `IStreamRequestHandler<,>` whose `ImplementationType.Assembly` is in the excluded list. A later `AddWarpMediator` call leaves them out too.
- Pipeline behaviors and other DI registrations are **not** removed — exclusion is scoped to handlers.

The exclusion is per-host: your API host can exclude Workers, your Workers host can exclude BackOffice, etc. Each `AddWarp` lambda configures its own.

### When to use it

- Multi-host monorepo where hosts pull in each other's handlers transitively and you don't want cross-host DI satisfaction.
- A library project that exports types deliberately *not* meant to be auto-registered as handlers in the consuming app.

### When it's a smell

- If you're excluding every assembly except one, you probably want to split the solution differently — perhaps move shared handler types into a leaf assembly and let the hosts reference *that* directly.
- If the same handler should be registered in two hosts but with different dependencies, that's a design issue exclusion won't solve cleanly. Use distinct handler types per host.

## Pattern 3: `IJob` types cannot also be `[WarpHttp*]` request bodies

The `Warp.Http.SourceGenerator` rejects a type that implements both `IJob` (or `IMessage`) and is wired to a `[WarpHttpPost]` / `[WarpHttpGet]` / etc. attribute. The diagnostic is `WHTTP001`.

The rationale: HTTP endpoints expose a synchronous request/response contract. `IJob` is durable, retried, scheduled, and asynchronous. Conflating the two means a single request body shape that's simultaneously a transient HTTP DTO and a persisted job record — which leaks job-orchestration concerns into your HTTP contract and HTTP-shape concerns into your durable store.

If you want "submit via HTTP, process as job," use **two** types:

```csharp
// HTTP request DTO — what the API contract is.
public sealed record QueueEmailRequest(int EmailLogId) : IRequest<Guid>;

[WarpHttpPost("/http/queue-email")]
public sealed class QueueEmailHandler : IRequestHandler<QueueEmailRequest, Guid>
{
    private readonly IPublisher _publisher;
    public QueueEmailHandler(IPublisher publisher) => _publisher = publisher;

    public async Task<Guid> HandleAsync(QueueEmailRequest request, CancellationToken ct)
    {
        // The job — what gets persisted and retried.
        var id = await _publisher.Enqueue(new SendEmailJob { EmailLogId = request.EmailLogId });
        await _publisher.SaveChangesAsync(ct);
        return id;
    }
}

public sealed record SendEmailJob : IJob
{
    public int EmailLogId { get; init; }
}
```

The HTTP DTO is shaped for the API, the job is shaped for processing, and they're explicitly mapped between by the handler. If they diverge over time (you add tenant resolution, schema versioning, etc.) you mutate them independently rather than fighting one type doing both jobs.

## Pattern 4: `[WarpHttp*]` requires an instance class

A class implementing `IRequestHandler<TRequest, TResponse>` (or `IStreamRequestHandler<,>`) — the interface methods are instance methods, so static handler classes don't compile against the contract. Coming from frameworks where HTTP endpoints can be static methods (Wolverine, FastEndpoints in some modes), this is a constraint to know up front.

The instance is resolved from DI per request. It can have constructor-injected dependencies — `IPublisher`, your own services, logging, etc. — and is disposed at request scope teardown.
