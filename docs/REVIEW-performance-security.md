# Review: security, memory, CPU

> ## Status, 2026-10-30 (later the same day)
>
> An SDK became available, the tree now builds and both test suites pass, and the
> highest-value findings have been **applied**. What landed:
>
> | # | Item | State |
> |---|---|---|
> | **S1** | gateway launders a caller-supplied identity | **fixed**, 3 regression tests |
> | **M1** | nothing is ever disposed | **fixed** — `LoadStage` owns container lifetime; `ShutdownAsync` flushes then disposes ports; 4 tests |
> | **C1** | `MethodInfo.Invoke` / `ConstructorInfo.Invoke` per dispatch | **fixed** — BCL `MethodInvoker` / `ConstructorInvoker` |
> | **C2** | constructor reflection re-run per build | **fixed** — `ConstructorPlan`, cached per type for the process |
> | **M2** | 5 dictionaries per action container | **fixed** — two scope tables merged; engine tables sized `concurrencyLevel: 1` for a per-action container |
> | — | `CoreContainer.IsFrozen` read unsynchronized | **fixed** — now `volatile` |
> | — | `ConfigRepository` held as an interface | **fixed** — concrete `Dictionary`, so `Keys` needs no copy |
> | — | `LoadStage` graph memo allocated a closure per call | **fixed** — static lambda with a state argument |
>
> Still open, and still worth doing in this order: **S2** (scope isolation lapses
> when the owning module is absent from the action's graph — needs a process-wide
> ownership table), **M3** (`EventBus.ForContainer` deep-copies an immutable routing
> table per action), **M5** (the stage continuation chain is rebuilt per dispatch),
> **S3/S4** (`FileNotifier`: unsanitised format, undisposed `SemaphoreSlim`),
> **B1** (`InvariantGlobalization` imposed solution-wide on every host built in the
> tree), **B3** (nothing tells the trimmer about the reflection, so `PublishTrimmed`
> and `PublishAot` break module loading at runtime rather than at publish).
>
> The performance caveat below **no longer applies to the server surface**: see
> `docs/SERVER-benchmarks.md` for measured numbers. It still applies to the items in
> this document, which were reasoned from the source and not profiled.

Read against the source on 2026-10-30, phase-1 tree (107 C# files). **Nothing here
was measured** — there was no .NET SDK on this machine when this was written, so every
performance claim below is an allocation or a call the source provably makes on a given
path, not a number from a profiler. Where I say "per dispatch" it means I traced the
path; where a fix needs a benchmark to justify it, it says so.

Ordered by what it buys, not by where it lives. Each item names the file, the
mechanism, and the fix.

| # | Item | Kind | Worth |
|---|---|---|---|
| S1 | The gateway launders a caller-supplied identity | security | high |
| M1 | Nothing is ever disposed; `Reset()` has no caller | memory | high |
| C1 | `MethodInfo.Invoke` / `ConstructorInfo.Invoke` per dispatch | cpu | high |
| C2 | Constructor reflection re-run on every build | cpu | high |
| S2 | Scope isolation lapses when the owning module is absent | security | medium |
| M2 | 5 dictionaries allocated per action container | memory | medium |
| M3 | `EventBus.ForContainer` deep-copies the routing table | memory | medium |
| M5 | Delegate chains rebuilt per dispatch | memory | medium |
| C4 | Error reporting blocks the result, serially | cpu/UX | medium |
| B1 | `InvariantGlobalization` imposed solution-wide | build | medium |
| B2 | Reflection-heavy, nothing told to the trimmer | build | medium |
| S3–S6, M4, M6, M7, C3, C5, C6, B3, B4 | see below | mixed | low |

---

## Security

### S1 — The security gateway launders a caller-supplied identity · high

`ActionRequest.For(name, payload, identity)` takes an identity from the caller, and
`DispatchAsync` surfaces it as an ordinary parameter. Two paths then make it
authoritative:

- `SecurityGateway.InspectAsync` ends with
  `return request.Identity.IsGuest ? Allow() : AllowWith(request.Identity)`
  ([SecurityGateway.cs:118](../src/AlfacodeTeam.ServicePlatform.Kernel/Security/SecurityGateway.cs#L118)).
  If no layer resolved an identity, the one being read back off the request is the
  caller's. The gateway signs it.
- With no layers installed at all, `InspectAsync` returns `Allow()` with no
  identity, `SecurityStage` leaves the request untouched, and the caller's identity
  flows on unexamined.

From there `OnDemandLoader.BindPerActionKernelServices` does
`container.Instance(identity)`, so every service-layer `_identity.HasPermission(…)`
check — the mechanism the five access rules rely on — is answered by an object the
caller chose. `Identity.AsAdmin()` is a public factory carrying `"*"`.

So any code in the process, including a third-party module the architecture
explicitly supports loading, escalates to administrator in one line. Worse, the
identity-chaining feature makes the obvious layer shortcut look reasonable:

```csharp
// A layer that trusts what it was handed. Bypassed by the caller setting it.
if (request.Identity.IsAuthenticated) return SecurityVerdict.Allow();
```

**Fix.** Make the gateway the only source. Track the resolution in a local through
the loop rather than reading it back off the request:

```csharp
Identity? resolved = null;
// … in the loop, on an allow with an identity:
resolved = verdict.Identity;
request = request.WithIdentity(resolved);     // still visible to later layers
// … after the loop:
return resolved is null ? SecurityVerdict.Allow() : SecurityVerdict.AllowWith(resolved);
```

A layer may still *read* `request.Identity` — that is what makes a
"validate the token the host already has" layer possible — but reading it is now a
decision a layer took, not a default. An application with no accounts gets Guest,
and a single-user tool that wants everything permitted installs a one-line layer.
That is the explicit-over-implicit trade this architecture makes everywhere else.

Also worth doing: rename the parameter to `proposedIdentity` on both overloads, so
a reader cannot mistake it for an assertion the kernel honours.

### S2 — Scope isolation lapses exactly when the owning module is absent · medium

`ModuleContainer.Resolve` step 4 autowires any constructible type
([ModuleContainer.cs:190](../src/AlfacodeTeam.ServicePlatform.Kernel/Container/ModuleContainer.cs#L190)).
Internal-binding ownership is recorded only in the per-action container, by
`BindInternal`, which runs only for modules in *this* action's graph.

So: module A marks `InvoiceRepository` internal. Module B asks for
`typeof(InvoiceRepository)`.

- A **is** in the graph → step 1 fires, `ScopeViolationException`. Correct.
- A is **not** in the graph → nothing is bound, step 4 autowires it, and B gets a
  working repository over A's tables. Its constructor needs `IDatabasePort` (a port,
  always available) and `Identity` (bound per action), so it builds cleanly.

The guarantee holds when both modules are loaded and lapses when the owner is
absent, which is the easier case for a caller to arrange. The PHP kernel has the
same hole for the same reason, so this is carried over rather than introduced.

**Fix.** Ownership is a process-wide fact, so record it process-wide. Have
`BindInternal` publish `Type → owning domain` into a `ConcurrentDictionary` owned by
`OnDemandLoader`, and have step 4 consult it before autowiring. One lookup on the
autowire path, and behaviour changes only in the violating case. If you want the
table complete from launch rather than warmed by use, the boot pipeline already has
the machinery to run each module's `Register` once against a probe container.

### S3 — Unsanitised caller text in the forensic log · low–medium

`FileNotifier.Format` interpolates `context.ActionName`, `context.CorrelationId`
and every `Diagnostics` value into a line-oriented log
([FileNotifier.cs:121](../src/AlfacodeTeam.ServicePlatform.Kernel/Error/Notifiers/FileNotifier.cs#L121)).
`ActionName` is `request.Name` — unvalidated when the failure happens *before*
`ResolveStage`, which is precisely the broken-security-layer case. Diagnostics
values come from module-authored exception context.

A dispatch name containing a newline and a fake `─── … [Info]` header forges log
records in the one file that is the entire record on a user's machine.

**Fix.** Strip CR/LF and control characters from every interpolated value, and cap
each field's length. The stack trace block is already indented line by line; the
scalar fields are not.

### S4 — `FileNotifier` is not multi-instance safe · low

`_gate` is a per-instance `SemaphoreSlim`, but two instances of the same desktop
application share `%LOCALAPPDATA%\<app>\logs\errors.log`. `File.Move` and
`File.Delete` in `RollIfTooLarge` will throw across processes, and the surrounding
`catch` swallows it — so the log stops being written at exactly the size that means
something is going wrong repeatedly.

**Fix.** A named `Mutex` for the roll, or drop rollover from the writer and open
append-only with `FileShare.ReadWrite`, trimming on startup instead.

### S5 — `FileNotFoundException.FileName` is shown to the user · low

`ErrorClassifier` echoes the path, reasoning "the path is safe to show: they chose
it" ([ErrorClassifier.cs:74](../src/AlfacodeTeam.ServicePlatform.Kernel/Error/ErrorClassifier.cs#L74)).
That premise is false for the two commonest sources of this exception in .NET:
assembly and dependency load failures, where `FileName` is an internal assembly or
probing path; and app-internal files (a template, a seed database, a config) the
user never saw. It contradicts the rule stated at the top of the same file.

**Fix.** Echo a path only when it demonstrably came from the user — a dedicated
exception thrown by the dialog or storage port — and otherwise use the fixed
sentence.

### S6 — `.env` placement · informational, nothing to change

`WithSettingsFile()` resolves against `KernelPaths.InstallDirectory`
(`AppContext.BaseDirectory`), **not** the current directory
([Kernel.cs:164](../src/AlfacodeTeam.ServicePlatform.Kernel/Kernel.cs#L164)). That
is the right choice and closes the planted-`.env` problem a CWD default would open.
Worth saying in the docs that the file sits in a world-readable directory and must
not hold secrets; secrets belong behind `ISettingsPort` over DPAPI or Credential
Manager.

---

## Memory

### M1 — Nothing is ever disposed, and `ModuleContainer.Reset()` has no caller · high

This is the largest memory item, and it is structural rather than a micro-fix.

- **Per action.** `LoadStage` creates a `ModuleContainer` and nobody tears it down.
  Anything `IDisposable` a module binds per action — a unit of work, a stream, a
  `DbCommand`, a held `ILock` — survives until GC and finalization. `Reset()` exists
  and is documented as being for a host that pools containers; grep finds no caller
  anywhere in the kernel.
- **At exit.** `ShutdownAsync` flushes `ISettingsPort` and stops
  ([Kernel.cs:605](../src/AlfacodeTeam.ServicePlatform.Kernel/Kernel.cs#L605)). Port
  adapters are application-lifetime singletons in the `CoreContainer` and are never
  disposed: a SQLite connection does not checkpoint its WAL, a buffered file logger
  loses its tail — the part describing whatever just went wrong.

`grep -rn "IDisposable\|Dispose"` over the kernel returns three hits, all of them
comments on `ILock`. Disposal is already a concept in the ports; the kernel just
never participates.

**Fix, two parts.**

1. `LoadStage` owns the container's lifetime:
   ```csharp
   var container = _loader.Load(graph, request.Identity);
   try     { return await next(request.WithContainer(container)).ConfigureAwait(false); }
   finally { await container.DisposeScopeAsync().ConfigureAwait(false); }
   ```
   `DisposeScopeAsync` disposes instances the container *created*, not ones handed in
   through `Instance` — it does not own those. (Note this makes `LoadStage.HandleAsync`
   genuinely async, costing one state machine per dispatch; that is a good trade for
   bounded per-action memory, and it is the behaviour the PHP kernel gets from its
   end-of-request `reset()`.)
2. `Kernel : IAsyncDisposable`, and `ShutdownAsync` disposes core-container
   instances in reverse registration order *after* the settings flush, each in its
   own try/catch for the same reason the flush has one.

### M2 — Five dictionaries per action container · medium

Every `ModuleContainer` allocates, before a single binding exists:

| Field | Type | Where |
|---|---|---|
| `_bindings` | `ConcurrentDictionary<Type, Binding>` | `Container` |
| `_instances` | `ConcurrentDictionary<Type, object>` | `Container` |
| `_creationGates` | `ConcurrentDictionary<Type, object>` | `Container` |
| `_bindingScope` | `Dictionary<Type, string>(32)` | `ModuleContainer` |
| `_internal` | `Dictionary<Type, bool>(32)` | `ModuleContainer` |

A `ConcurrentDictionary` pre-allocates a bucket array *and* a lock array sized to
the processor count, so three of them is the expensive part; the two capacity-32
dictionaries are pure waste for an action that binds four types. Call it 1.5–3 KB
per dispatch on the path a grid row or a keystroke-driven search takes.

**Fixes, best first.**

- A `ModuleContainer` is registered and then read, by one logical flow. It does not
  need concurrent collections at all. Let `Container` obtain its storage from an
  abstract factory and give the module container plain `Dictionary`; `CoreContainer`
  keeps `ConcurrentDictionary`, where it is genuinely needed for lazy singletons.
- **Merge `_bindingScope` and `_internal`** into one
  `Dictionary<Type, BindingScope>` with `readonly record struct BindingScope(string Scope, bool Internal)`.
  Halves the allocation *and* collapses the three separate lookups at the top of
  `Resolve` (lines 142, 144, 162) into one `TryGetValue`.
- Drop the capacity-32 pre-sizing.
- Allocate `_creationGates` lazily — a per-action container is almost never contended.

### M3 — `EventBus.ForContainer` deep-copies the routing table · medium

One new `Dictionary` plus one new `List<Subscription>` *per event name*, on every
action that resolves the bus
([EventBus.cs:138](../src/AlfacodeTeam.ServicePlatform.Kernel/Events/EventBus.cs#L138)).
The doc comment explains the copy is safe "precisely because subscribing only
happens during materialization" — which is the argument for not copying at all.

**Fix.** Share the table by reference and type the field `IReadOnlyDictionary<string, IReadOnlyList<Subscription>>`,
freezing it when the kernel seals. Saves `1 + eventCount` allocations per action and
makes the immutability a property of the type instead of a property of a comment.

### M4 — Three of four `GetOrAdd` sites allocate a closure on every call · low, free

Including on cache hits, because the lambda is constructed before `GetOrAdd` decides
it is not needed:

- `OnDemandLoader.cs:210` — captures `domain`. Per module in the graph, per action.
- `LoadStage.cs:61` — captures `descriptor`. Per action.
- `FilterStage.cs:97` — captures `this`. Per filter, per action.

`Container.cs:260` already does it correctly with `static _ => new object()`.

**Fix.** The `GetOrAdd(key, static (k, arg) => …, arg)` overload, or `TryGetValue`
first.

### M5 — Delegate chains rebuilt per dispatch · medium

**`ActionPipeline.Invoke`** allocates one continuation lambda plus display class per
stage, per dispatch — eight to ten of them — and every capture is a function of
`(stages, index)`, both fixed at `Seal()`
([ActionPipeline.cs:253](../src/AlfacodeTeam.ServicePlatform.Kernel/Pipelines/Actions/ActionPipeline.cs#L253)).

Build the chain once in `Seal()` into an `ActionDelegate[]`, and dispatch becomes
`_entry(request)` with no chain allocation at all. The retry/fan-out property that
index-passing exists to protect is preserved: each pre-built entry still closes over
its own fixed index, so calling `next` twice re-enters from the same place.

**`FilterStage`** does the same per filter, and additionally calls `WithAttribute`,
which allocates a fresh `Dictionary` *and* a fresh `ActionRequest` per filter. Both
are constants per action name once `next` is stable.

- Memoise the assembled filter chain by action name.
- Give `ActionRequest` a typed `CurrentFilter` property. Routing a kernel concept
  through the string-keyed attribute bag costs a dictionary per filter and gives up
  the type checking that is the stated reason the attribute bag is not the payload.

### M6 — Properties that allocate · low

`ActionNames()` sorts and copies the whole action table per call, and is exposed
through `ActionPipeline.AvailableActions`, which reads like a field — a command
palette filtering on keystroke sorts the table per keystroke. Same shape in
`OnDemandLoader.EssentialModules`, `DependencyGraph.Domains`,
`EventBus.SubscribedEvents`, `ErrorPipeline.Notifiers`, and
`EnvironmentSettingsSource.Keys`, which materialises the entire environment block
(and is reached through `ChainedSettingsSource.Keys`, which then `SelectMany`s and
`Distinct`s it).

**Fix.** Compute once and cache behind the property, or make it a method so the cost
is visible at the call site.

### M7 — A dictionary per dispatch for the correlation id · low

`CorrelationIdStage` calls `result.WithCorrelationId(id)` unconditionally on the way
out, and `ActionResult.WithCorrelationId` copies `Meta` into a new dictionary — which
is empty on the overwhelming majority of results.

**Fix.** Make `CorrelationId` a first-class property of `ActionResult`, or short-circuit
to a cached single-entry map when `Meta.Count == 0`.

---

## CPU

### C1 — `MethodInfo.Invoke` and `ConstructorInfo.Invoke` on every dispatch · high

`ExecuteStage` calls `descriptor.Method.Invoke(controller, arguments)`
([ExecuteStage.cs:50](../src/AlfacodeTeam.ServicePlatform.Kernel/Pipelines/Actions/Stages/ExecuteStage.cs#L50)),
and the container calls `constructor.Invoke(arguments)` for the controller and every
autowired dependency below it. These are the slowest calls on the hot path.

`net10.0` ships `System.Reflection.MethodInvoker` and `ConstructorInvoker` **in the
BCL** — no package, so the zero-dependency constraint holds. They pre-compile the
invocation stub once and are several times faster per call, and their
`Invoke(ReadOnlySpan<object?>)` overloads avoid the `object?[]` for four arguments
or fewer.

**Fix.** Create the invoker at boot and store it on `CompiledAction` beside the
`MethodInfo` — the type already exists to hold exactly this kind of precomputation —
and on the constructor plan from C2. The hot path becomes a span fill and a
near-direct call.

### C2 — Constructor reflection re-run on every build, on every action · high

`SelectConstructor` calls `type.GetConstructors()` (allocates an array), and for more
than one constructor runs `Max` + `Where` + `ToArray` LINQ; then `BuildConcrete`
calls `GetParameters()` (another array), and `ResolveParameter` reads
`HasDefaultValue`/`DefaultValue` per parameter
([Container.cs:316–466](../src/AlfacodeTeam.ServicePlatform.Kernel/Container/Container.cs#L316)).
All of it for each type built, every dispatch — and none of it can change for the
life of the process.

**Fix.** A process-wide `ConcurrentDictionary<Type, ConstructorPlan>` built once:

```csharp
sealed class ConstructorPlan
{
    ConstructorInvoker Invoker;        // C1
    ParameterInfo[]    Parameters;
    Type[]             ParameterTypes; // avoids re-reading ParameterType per call
    bool[]             HasDefault;
    object?[]          Defaults;
}
```

C1 and C2 together are most of the per-action CPU cost. They are also the two
easiest to verify once there is a compiler: build the sample, dispatch one action in
a loop, compare.

### C3 — Every constructor parameter is looked up twice · low

`ResolveParameter` calls `Has(parameterType)` and then `Resolve(parameterType, …)`
([Container.cs:350](../src/AlfacodeTeam.ServicePlatform.Kernel/Container/Container.cs#L350)).
In `ModuleContainer` each of those walks the scope map and then `Core`. With the
merged map from M2 this becomes one `TryGetValue` whose result is used directly.

Related, and worth fixing at the same time: step 3 of `ModuleContainer.Resolve` calls
`Core.Make(abstractType)`, which starts a **fresh** `ResolutionContext` — two list
allocations per port resolution, and it discards the resolution chain, so
`ChainSuffix` reports nothing in the one error ("nothing is bound for `IDatabasePort`")
where the chain would help most. Pass the existing context through with the scope
stack reset, rather than starting over.

### C4 — Error reporting blocks the result, serially · medium, and felt

`ErrorStage` awaits `ErrorPipeline.ReportAsync` **before** returning the result the
UI binds to, and `ReportAsync` runs its notifiers in a sequential `foreach`
([ErrorPipeline.cs:159](../src/AlfacodeTeam.ServicePlatform.Kernel/Error/ErrorPipeline.cs#L159)).
So on every failure the user waits for the log file write plus every other notifier,
in series. On a desktop that is the difference between an instant dialog and a
visible stall, and it scales with how many notifiers the application configured.

**Fix.** The notifiers are independent and already failure-isolated, so fan them out
with `Task.WhenAll`. Better still, return the result immediately and report on a
bounded background queue, keeping one guarantee: the **fallback** notifier completes
before the process is allowed to exit (which needs M1's shutdown path to exist).

Separately, `FileNotifier` uses `File.AppendAllTextAsync`, which opens and closes the
file per record. An error repeating in a timer loop pays a file open per occurrence.
Hold a `FileStream` opened `FileShare.ReadWrite` and flush periodically.

### C5 — `Generate()` costs three allocations and a crypto GUID for 8 hex characters · low

`DateTime.UtcNow.ToString("yyyyMMdd")` + `Guid.NewGuid().ToString("N")[..8]`, per
dispatch ([CorrelationIdStage.cs:61](../src/AlfacodeTeam.ServicePlatform.Kernel/Pipelines/Actions/Stages/CorrelationIdStage.cs#L61)).

**Fix.** Cache the date string and recompute it when the day changes; take the 32
bits from an interlocked counter mixed with `Random.Shared`; format into a
`stackalloc` span via `string.Create`. One allocation, the string itself.

Also: it reads the clock directly while the kernel defines `IClockPort` with a
`FrozenClock` for exactly this purpose. The inconsistency makes correlation ids
untestable, which for an id whose whole job is to be found again later is the wrong
way round.

### C6 — `RegisterModules` allocates a `HashSet<Type>` per action · low

`OnDemandLoader.RegisterModules` builds the set unconditionally, but it only exists
to de-duplicate essential modules against the graph. Skip it when
`_essentialModules.Count == 0` — the graph entries are already distinct.

---

## Build and runtime settings

### B1 — `InvariantGlobalization` is imposed on the whole solution · medium

`<InvariantGlobalization>true</InvariantGlobalization>` in `Directory.Build.props`
is a real win — ICU is not loaded, which saves several MB of working set and
measurable startup — and for the kernel it is correct, since the kernel formats
nothing for a human.

But it applies to **every project built in this tree**, including a host
application, and it silently changes `ToUpper`, `string.Compare`, and date, number
and currency formatting to invariant everywhere. For an application formatting money
and dates for Ugandan users, that is a functional decision rather than a build tweak,
and it will surface as a bug report about a date format rather than as a build
setting anyone thinks to check.

**Fix.** Move it out of `Directory.Build.props` into the kernel and test projects, and
let the host opt in deliberately.

### B2 — Reflection-heavy, and nothing tells the trimmer · medium

`Activator.CreateInstance`, `GetConstructors`, `MethodInfo.Invoke`, and
embedded-resource lookup by logical name. `dotnet publish -p:PublishTrimmed=true` or
`-p:PublishAot=true` — both ordinary choices for shipping one desktop executable —
will break module loading, and the symptom will be a missing constructor at runtime
on a user's machine rather than a warning at publish time.

**Fix.** `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, `<IsTrimmable>false</IsTrimmable>`,
and `[RequiresUnreferencedCode]` on the reflective entry points, so the trimmer
complains at publish time. Say it in the README too: this kernel is not
trim-compatible by design, and that is the cost of `module.json` being the single
source of truth.

### B3 — Nothing addresses startup cost · low

For installed desktop software, launch time is the performance number a user
actually perceives, and `PublishReadyToRun` is the single biggest lever — it moves
JIT work to build time. The kernel cannot set it for the host, so it belongs in the
docs beside the host wiring. Workstation GC and tiered compilation are already the
right defaults for this workload; nothing to change there.

### B4 — `FileNotifier` holds an undisposed `SemaphoreSlim` · low

The class is not `IDisposable`. `.editorconfig` deliberately keeps `CA1001` at
warning, so this will appear on the first build. Same fix as M1.

---

## Smaller correctness and API notes

- **`TransactionManager.RollbackAsync(CancellationToken)`** accepts a token and then
  deliberately ignores it, passing `CancellationToken.None` to the port. The
  reasoning in the comment is right; the parameter should go, or the next reader will
  assume it is honoured.
- **`CoreContainer.IsFrozen`** is written under `SyncRoot` and read without
  synchronisation. Harmless as used — freezing happens on the startup thread before
  any dispatch — but `volatile` costs nothing and records the intent.
- **`ModuleContainer`'s scope metadata is in plain `Dictionary` while the bindings it
  describes are in `ConcurrentDictionary`.** Since the class documents concurrent
  resolution inside one action as supported (`Task.WhenAll` over two services), the
  two should agree. M2's merge is the opportunity to decide which way.
- **`ResolutionContext` allocates two `List`s per `Make()`** and scans the chain
  linearly on each push. At `MaxDepth = 64` the scan is free; the allocations are not,
  given C3 means one context per port resolution as well. A `struct` context with
  inline arrays, or a pooled one, removes them.
- **Autowiring makes a near-miss silent.** A service asking for `InvoiceService`
  (concrete) instead of `IInvoiceService` gets a second, separately-built instance
  rather than the published binding, with no failure anywhere. It is the documented
  behaviour and matches the PHP container, so this is a note for the module-author
  docs rather than a defect.

---

## Suggested order of work

Once there is a compiler and the first build is green:

1. **S1** — it is a one-method change and it is the only item on this list that is a
   hole rather than a cost.
2. **M1** — needs a design decision (who owns container lifetime), so it is better
   settled before more code depends on the current answer.
3. **C1 + C2** together — one cache, two call sites, and the largest CPU win. Verify
   with a dispatch loop before and after.
4. **M2 + C3** together — the merged scope map is the same edit.
5. **M5, M3, M4** — mechanical, independent, no design questions.
6. **S2** — needs the ownership registry; behaviour-visible, so it wants a test.
7. **B1, B2** — build settings, cheap, and both prevent a class of bug report that
   is hard to diagnose from the outside.
8. Everything else as it comes up.

None of this is worth starting before the first successful build. Several of the
fixes touch signatures that have never been checked by a compiler, and fixing a
hot-path allocation in code that does not yet compile is how a review's findings get
mixed up with its first build errors.
