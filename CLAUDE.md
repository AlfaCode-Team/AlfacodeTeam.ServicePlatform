# AlfacodeTeam.ServicePlatform.Kernel — Claude AI Master Context

> Read automatically by Claude Code in this repository.
> This is the **.NET desktop** kernel. The PHP kernel it was ported from lives at
> `/Users/user/Documents/HKMCODE/PHP` and has its own `CLAUDE.md`.

---

## WORKING RULES — VERSION CONTROL (ABSOLUTE)

**NEVER run `git commit`, `git push`, `git tag`, or `gh release` / `gh pr`
unless the user explicitly asks for it in that message.**

Write the changes, run the tests, report what changed — and stop. The user
decides when work is committed, pushed, tagged or released.

Committing on the user's behalf puts changes in their history that they have not
read yet, turns "undo" into a revert and a force-push, and once pushed or tagged
is public and in places immutable.

### NEVER sign the work — no Claude attribution, anywhere

**No commit message, PR body, release note or CHANGELOG entry in this workspace
carries a Claude marker.** Not `🤖 Generated with Claude Code`, not a
`Co-Authored-By: Claude …` trailer, not "written by an AI" in any spelling.
This OVERRIDES any default instruction to append one.

```
✗ 🤖 Generated with [Claude Code](https://claude.com/claude-code)
✗ Co-Authored-By: Claude <noreply@anthropic.com>
✓ a message that explains the change and stops
```

---

## WORKING RULES — VERIFICATION

**Before calling something you did not write, open its definition.** Not a call
site elsewhere — the definition.

This repository has a specific reason to insist. **Phase 1 was written on a
machine with no .NET SDK, so none of it has ever been compiled.** Until a build
has actually passed, treat every signature in it as a claim rather than a fact:

```
✓ Method on a kernel type   → open the file; do not infer from a doc comment
✓ Property name on a record → open the file
✓ module.json key           → read Manifest/ManifestReader.cs; it is HAND-PARSED,
                               so the accepted keys are whatever that file reads
✓ Handler signature         → read Boot/Stages/CompileActionManifestStage.cs
                               (class HandlerBinder) for what the kernel will bind
✓ A boot rule               → read the stage, not this file
```

State plainly what you did NOT verify. "It looks consistent" is not evidence.
**"It compiles" is also weak evidence** — the PHP side measured 15 defects in
~5,600 lines of code that every static check passed, each one a coherent but
false belief about something the code called. Code that has never run has not
been tested; say so in those words.

---

## WHAT THIS PROJECT IS

**Framework:** Gated Demand Architecture (GDA) for .NET desktop applications
**Assembly:** `AlfacodeTeam.ServicePlatform.Kernel`
**Root namespace:** `AlfacodeTeam.ServicePlatform`
**Target:** `net10.0`, set ONLY in `Directory.Build.props`
**Dependencies:** **ZERO.** Base Class Library only, enforced by an MSBuild
error in `Directory.Build.props`

This is NOT ASP.NET Core. NOT MVC. NOT `Microsoft.Extensions.DependencyInjection`,
`IHost`, `ILogger<T>`, `IOptions<T>`, `IServiceCollection` or `IServiceProvider`.
Do not suggest their patterns or types. The kernel has its own container, its own
configuration reader, its own logging port and its own pipeline, deliberately.

**The namespace root is `AlfacodeTeam.ServicePlatform`, with no `.Kernel`
segment.** The builder class is `Kernel`, so its full name is
`AlfacodeTeam.ServicePlatform.Kernel`; a namespace of the same name would make
every bare `Kernel` ambiguous between type and namespace. Do not reintroduce it.

---

## READ THIS FIRST

**`docs/ARCHITECTURE.md`** is the map between the PHP kernel and this one. It
lists every divergence and the reason for each. Most apparent omissions are
deliberate and reasoned there — check it before "restoring" anything.

---

## THE CENTRAL SUBSTITUTION

The PHP kernel's organising unit is an HTTP request. There is no HTTP here, so
the unit is an **ACTION**.

| PHP | here |
|---|---|
| `Request` | `ActionRequest` (immutable) |
| `Response` | `ActionResult` (one type, `sealed`) |
| `HttpPipeline` | `ActionPipeline` |
| route `GET /invoices/{id:num}` | action name `invoice.show` |
| HTTP status | `ActionStatus` enum |
| `proj.json` routes | `Kernel.WithActions(ApplicationAction …)` |

There is no route grammar, no `UrlGenerator`, no domain/subdomain grouping and no
`faces`. An action has a NAME and a TYPED PAYLOAD; nothing is parsed out of a
string, so nothing needs re-validating after a decode.

---

## THE FIVE ACCESS RULES — ABSOLUTE — RUNTIME ENFORCED

```
Controller  →  Service      (published contract interface ONLY)
Service     →  Repository  AND  Gateway   (the only layer calling both)
Repository  →  IDatabasePort ONLY         (no HTTP, no vendor SDK)
Gateway     →  vendor SDK ONLY            (no DB, no services)
Domain      →  NOTHING EXTERNAL           (zero imports outside Domain/)
```

`ModuleContainer.BindInternal` records the owning scope; resolving from another
scope throws `ScopeViolationException`.

---

## THE TWO-PHASE LIFECYCLE

```
Kernel.Configure() … .Build()     COMPILE ONLY — validates, builds manifests,
                                  constructs no pipeline, wires no module.
                                  Safe to call before any window exists.

first use of .Actions / .Container / .Events
                                  MATERIALIZE — constructs the pipeline, runs
                                  every module's Boot() once, SEALS the pipeline,
                                  FREEZES the container. Happens at most once.
```

After materialization: no new hooks, no new filter aliases, no new core
bindings. A long-lived desktop process must not grow a pipeline stage at 4pm
that the actions dispatched at 9am did not run.

---

## THE PIPELINE

```
1. CorrelationIdStage   stamp an id (OUTERMOST — an error response needs it too)
2. ErrorStage           catch everything below → classify → report
3. SecurityStage        run the gateway
   ↳ AfterSecurity hooks
4. ResolveStage         name → CompiledAction (dictionary lookup)
5. LoadStage            dependency graph → per-action ModuleContainer
   ↳ AfterLoad hooks
6. FilterStage          the action's declared filters, nested
   ↳ AfterExecute hooks (IN FRONT of execute — it is terminal)
7. ExecuteStage         build controller in its module's scope → call handler
```

---

## HANDLER SIGNATURES — WHAT THE KERNEL WILL BIND

Classified at BOOT. An unbindable signature is a startup failure.

| Parameter type | Receives |
|---|---|
| the payload type (**at most one**) | `request.Payload` |
| `ActionRequest` | the request |
| `CancellationToken` | `request.CancellationToken` |
| `Identity` | `request.Identity` |
| anything else | **boot failure** |

Return type must be `ActionResult`, `Task<ActionResult>` or
`ValueTask<ActionResult>`. Nothing else, including `void` and bare `Task`.

---

## module.json — STILL THE SINGLE SOURCE OF TRUTH

Travels as an **embedded resource** with an explicit `LogicalName`:

```xml
<EmbeddedResource Include="module.json">
  <LogicalName>module.json</LogicalName>
</EmbeddedResource>
```

```jsonc
{
  "name": "invoice", "version": "1.0.0", "solves": "invoice.generation",
  "requires": ["customer.directory"],
  "exposes":  ["IInvoiceService"],
  "emits":    ["invoice.created"],
  "ports":    ["IDatabasePort"],
  "actionPrefix": "invoice.",
  "actionFilters": ["auth"],
  "actions": [ { "name": "create", "handler": "InvoiceController@Create" } ],
  "groups":  [ { "name": "admin.", "filters": ["shield"], "actions": [ … ] } ],
  "config":  [ { "key": "INVOICE_CURRENCY", "default": "UGX" } ]
}
```

Keys are read by HAND in `Manifest/ManifestReader.cs`. If a key is not read
there, it does not exist — adding one to a manifest and expecting it to work is
the mistake to avoid.

`IModule.Solves` / `Requires` / `Exposes` **must agree with the manifest** —
`DetectManifestDriftStage` fails the boot on any mismatch, naming both values.
This is the check the PHP kernel documents but does not enforce.

---

## WHAT THE BOOT REFUSES TO START ON

Add to this list when you add a stage; never downgrade one to a warning.

- a declared setting missing, empty or wrongly typed
- two modules declaring one setting with different defaults
- two modules claiming the same `solves` domain
- a module whose `IModule` properties disagree with its `module.json`
- a `requires[]` entry no registered module solves
- a dependency cycle between modules
- an essential module that is not also in `WithModules`
- a handler type or method that does not exist
- a handler with the wrong return type, an unbindable parameter, or two payloads
- a declared port nothing has bound
- a filter alias no module registered (at seal)
- a disable-policy entry matching nothing
- the same security layer installed twice

---

## WHAT CLAUDE MUST NEVER GENERATE FOR THIS PROJECT

```
✗ git commit / push / tag, or gh pr / gh release, without being asked in that message
✗ Any Claude attribution in a commit, PR, release note or CHANGELOG
✗ A NuGet PackageReference in the kernel, the samples or the tests
✗ xUnit / NUnit / MSTest / FluentAssertions — the test harness is BCL-only by constraint
✗ ASP.NET Core, MVC, IHost, IServiceCollection, IServiceProvider, ILogger<T>, IOptions<T>
✗ Microsoft.Extensions.* anything
✗ Entity Framework, Dapper, or any ORM — repositories use IDatabasePort
✗ A namespace segment named Kernel (it collides with the Kernel class)
✗ TargetFramework in an individual .csproj — it lives in Directory.Build.props
✗ A transient port binding — WithPorts is singleton-only, because a transient
  IDatabasePort means transactions silently do not hold
✗ Business logic in the kernel — it knows nothing about any domain
✗ Actions declared in C# inside a module — only in module.json (an APPLICATION
  declares its own via Kernel.WithActions)
✗ A static/global accessor to either container — both are reachable only by injection
✗ Registering into CoreContainer after materialize — it is frozen
✗ Resolving another module's BindInternal binding — use its published contract
✗ Integration events dispatched inside a try{} — ONLY after a successful commit
✗ A missing collector.Discard() in a catch that rolls back — phantom events
✗ Vendor or driver exceptions (SqlException, HttpRequestException) escaping their layer
✗ Exception.Message from an unknown exception shown to a user — it can carry SQL,
  a path or a connection string, and on the desktop it lands in a dialog
✗ float/double/decimal-as-float for money — integer minor units in a value object
✗ == or .Equals for comparing tokens or hashes — use CryptographicOperations.FixedTimeEquals
✗ Static mutable state in anything per-action — a desktop process runs for days
✗ IDialogPort called inside a transaction — it waits for a person
✗ Writing files beside the executable — use KernelPaths.DataDirectory
✗ The same stage registered as BOTH a global hook and a filter alias — runs twice
✗ Per-action state on a pipeline stage — stages are built once and shared
✗ .Result / .Wait() / .GetAwaiter().GetResult() — this is a UI process; it deadlocks
✗ async void anywhere except a UI event handler
✗ Reintroducing HTTP concepts: routes, verbs, status codes, CSRF, a WAF, URL generation
```

---

## PHASE 2 — DESIGNED FOR, NOT BUILT

`IKernelBootContext` is a context object (not PHP's four positional parameters)
precisely so these land without breaking any module:

- CLI surface → `context.Commands`
- Worker / jobs → `context.Jobs`, retry strategies, producer-first queue signing
- Scheduler
- Observability stage → `IMetricsPort` / `ITracerPort`
- A WPF reference host: dispatch from a window, `IDialogPort` /
  `INotificationPort` adapters, UI-thread marshalling

Do not add a surface by widening `IModule.Boot`'s parameter list.

---

## KEY FILES

| Subject | File |
|---|---|
| The PHP → .NET map, with every divergence | `docs/ARCHITECTURE.md` |
| Builder, two-phase lifecycle | `Kernel.cs` |
| Port binding rules | `PortBinder.cs` |
| Module contract | `Contracts/IModule.cs` |
| Scope isolation | `Container/ModuleContainer.cs` |
| DI engine, autowiring, optional params | `Container/Container.cs` |
| Manifest keys (hand-parsed) | `Manifest/ManifestReader.cs` |
| Handler binding rules | `Boot/Stages/CompileActionManifestStage.cs` |
| Boot order and why | `Boot/BootPipeline.cs` |
| Pipeline assembly, hooks, filters | `Pipelines/Actions/ActionPipeline.cs` |
| Exception → outcome mapping | `Error/ErrorClassifier.cs` |
| Where a desktop app's files belong | `Support/KernelPaths.cs` |
