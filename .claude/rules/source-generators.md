---
paths:
  - "src/core/{Warp.SourceGenerator,Warp.Http.SourceGenerator,Warp.Mediator}/**"
  - "src/tests/{Warp.Mediator.Tests,Warp.Mediator.Tests.Library}/**"
  - "src/core/Warp.Core/Handlers/*{Generated,Registry,Dispatch}*.cs"
  - "src/core/Warp.Http/**"
  - "src/tests/Warp.Tests/Http/**"
  - "src/tests/Warp.Tests/Core/*{Generator,Generated}*.cs"
---

# Source generators (§8.10)

> Rules only. Why, history, measurements and full guard lists: `.claude/references/design-notes/<section>-*.md`. Read the note, where there is one, before you change a section's area.

- **§8.10** **Source generators** (`Warp.SourceGenerator`, `Warp.Http.SourceGenerator`) target `netstandard2.0`. **`Warp.SourceGenerator` is packed in `Moberg.Warp.Mediator` only** (11.0; a second copy in Core is CS0101 for every user), and reaches the users of every package that depends on Core (`check-mediator-package.sh`). It emits job code only when the compilation has `IJob`. **Everything it emits is `internal`** (public copies in a host and a library are CS0436), and its registration method is never named `AddWarpMediator`: a no-argument call would bind to it instead of the public one. Guard `MediatorOnlyGeneratorTests`. The worker runs jobs/messages through the generated dispatch (`GeneratedJobDispatcher` per assembly → `WarpGeneratedHandlerRegistry.AddJobDispatch`, first registration wins), with the reflection path as fallback for types no generator saw. **Keep generated dispatch out of failed jobs' stack traces:** per-type `Execute_*` methods are not `async`, `Task` → `Task<Unit>` through the one `AsUnit` helper, class emitted under `#line hidden` (`[StackTraceHidden]` does not work). **Both dispatch paths report the handler's entry** (`JobHandlerEntry.Begin()` before the behaviours, `Enter()` right before `HandleAsync`): the workers tell a job whose pipeline failed before the handler, once the host stopped, from one that ran (design note 6.13); a new dispatch path must call both. `[WarpHttpGet/Post/Put/Patch/Delete]` emit `RequestDelegate`s; `IJob`/`IMessage` rejected (`WHTTP001`). A handler returning `IResult` owns the HTTP response. Form members (`IFormFile`/`IFormFileCollection`/`IFormCollection`/`[FromForm]`) bind from the form; form + JSON `[FromBody]` is `WHTTP006`. **`WARP003`** (contract nothing handles) is a warning; projects with no job-family handler, saga messages (`ISagaHandler<,>`), self-handling jobs, open generics, referenced contracts and types passed concretely to a direct call of a generic method marked `[RegistersJobHandler]` (bridge sends: `AddBridgeSend<T>`, `AwsBridgeBuilder.Send<T>`; put the attribute on every public method a user calls, a helper generic over T is not followed) are exempt; `IRequest`/`IStreamRequest` are out of scope. Guards: `GeneratedJobDispatchTests`, `UnhandledJobDiagnosticTests`.
