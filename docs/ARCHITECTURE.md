# Gated Demand Architecture on .NET — the port, and every place it diverges

This document is the map between the PHP kernel
(`AlfacodeTeam\PhpServicePlatform\Kernel`) and this one
(`AlfacodeTeam.ServicePlatform`). Read it before changing anything: most of
what looks like a gratuitous rename is load-bearing, and most of what looks
missing is deliberate.

The short version: **every architectural rule survived; the transport did not.**
The PHP kernel's organising unit is an HTTP request. A desktop application has
none, so the organising unit here is an ACTION — and a surprising amount follows
from that one substitution.

---

## 1. What carried over unchanged

These are the rules the whole thing exists to enforce. None of them was
weakened.

| Principle | Still true? | Where it lives now |
|---|---|---|
| Security before everything | Yes | `Security/SecurityGateway.cs`, run by `Pipelines/Actions/Stages/SecurityStage.cs` before any module loads |
| Load only what is needed | Yes | `Loading/DependencyGraphCalculator.cs`, `Loading/OnDemandLoader.cs` |
| One module, one domain | Yes, and enforced | `Boot/Stages/DetectConflictsStage.cs` |
| Isolation by default | Yes, enforced at runtime | `Container/ModuleContainer.cs` → `ScopeViolationException` |
| Infrastructure independence | Yes | `Ports/*.cs` define contracts; adapters are the application's |
| Explicit over implicit | Yes | `module.json` is still the single source of truth; nothing is auto-discovered |

The Five Access Rules are unchanged, and still enforced by the same mechanism
(`BindInternal` records the owning scope; cross-scope resolution throws):

```
Controller  →  Service      (published contract interface ONLY)
Service     →  Repository  AND  Gateway
Repository  →  IDatabasePort ONLY
Gateway     →  vendor SDK ONLY
Domain      →  NOTHING EXTERNAL
```

The mandatory service shape is unchanged, modulo `async`:

```csharp
collector.BeginCollection();
await transaction.BeginAsync(ct);
try
{
    var invoice = Invoice.Create(...);
    foreach (var e in invoice.ReleaseEvents()) collector.Collect(e);
    await repository.SaveAsync(invoice, ct);
    await transaction.CommitAsync(ct);
}
catch
{
    await transaction.RollbackAsync(ct);
    collector.Discard();          // ALWAYS — no phantom events on rollback
    throw;
}
// Integration events dispatch HERE — after commit, outside the try.
await events.DispatchAsync(new InvoiceCreatedIntegrationEvent(...), ct);
```

---

## 2. The central substitution: request → action

| PHP | .NET | Note |
|---|---|---|
| `Request` | `Pipelines/Actions/ActionRequest.cs` | immutable; every mutator returns a new instance |
| `Response` | `Pipelines/Actions/ActionResult.cs` | ONE result type, `sealed` |
| `HttpPipeline` | `Pipelines/Actions/ActionPipeline.cs` | same onion, same hook slots |
| `HttpStageContract` | `Pipelines/Actions/IActionStage.cs` | async |
| route (`METHOD /path`) | action NAME (`invoice.create`) | no verb, no path grammar |
| HTTP status code | `ActionStatus` enum | numeric codes kept for log parity only |
| `route-manifest.php` | `CompiledManifests.Actions` (in memory) | see §5 |

### Why a name and not a method-plus-path

A route key needs a verb because HTTP has one, and needs a path grammar
(`{id:num}`, `{file:path}`) because an HTTP path is a string that has to be
parsed and then validated. A desktop action is dispatched from code in the same
process. There is no string to parse and nothing to re-validate after decoding,
so the entire typed-route-parameter subsystem — `RouteParameter`, `RouteIndex`,
`RouteMatcher`, `UrlGenerator`, trailing-slash policy, HEAD fallback, 405-vs-404
— has no counterpart and is **not** ported. It is not missing; it answers a
question that cannot be asked here.

What replaces it is better: the payload is a real object.

```csharp
// PHP: string-keyed, coerced, hope the key is spelled right
$request->integer('page');
$request->input('title', 'Untitled');

// .NET: the compiler already checked
public Task<ActionResult> CreateAsync(CreateInvoiceInput input, CancellationToken ct)
```

`ActionRequest` deliberately has **no** `Input(string)` accessor. A renamed
field should be a build error, not a silent `null`.

### Handler parameters bind by TYPE

The PHP execute stage calls `$controller->$method($request, ...$routeParams)` —
positionally, because route params are an ordered list of strings. Here, each
parameter is classified **at boot** (`Manifest/HandlerParameterKind`):

| Parameter type | Receives |
|---|---|
| the payload type (at most one) | `request.Payload` |
| `ActionRequest` | the whole request |
| `CancellationToken` | `request.CancellationToken` |
| `Identity` | `request.Identity` |
| anything else | **boot failure**, naming the method and parameter |

So all of these are valid, and an unbindable signature fails at startup rather
than on the first click:

```csharp
public ActionResult Ping();
public Task<ActionResult> ListAsync(CancellationToken ct);
public Task<ActionResult> CreateAsync(CreateInvoiceInput input, Identity who, CancellationToken ct);
```

---

## 3. Async, and why it is not optional

The PHP kernel is synchronous throughout, which is correct for PHP: a request
has nothing else to do while it waits. A desktop application does — it has a UI
thread that must keep painting. So the pipeline, the ports, the security layers
and the event bus are all `Task`/`ValueTask`, and `CancellationToken` is threaded
to the ports.

Cancellation is not decoration. The user is present for the whole operation:
they close the dialog, they navigate away, they press Escape. An action that
cannot be cancelled is a window that will not close.

**One deliberate exception.** `ILoggerPort` is synchronous. It is called from
`catch` and `finally` blocks where there may be no `await` available and no
sensible way to handle a failure; an async logger would have to be either
awaited in those places (often impossible) or fired and forgotten, which loses
exactly the records that matter because the process is usually about to end.
An adapter that wants to batch does so behind the interface.

**Container factories are synchronous too**, and there is no async overload.
If constructing a service could do I/O, then resolving a dependency becomes
something that can block a UI thread or fail halfway through an object graph.
Adapters connect lazily, inside the port method, which is already async.

---

## 4. Ports: what changed, and why

| PHP port | .NET | Status |
|---|---|---|
| `DatabasePort` | `IDatabasePort` | ported, async, `UpsertAsync` kept |
| `CachePort` + `Lock` | `ICachePort` + `ILock` | ported; `ILock` is `IAsyncDisposable` |
| `QueuePort` | `IQueuePort` | ported, with the full pop/ack/release/fail surface |
| `StoragePort` | `IStoragePort` | ported; `TemporaryUrl` → `TryGetLocalPath` |
| `LoggerPort` | `ILoggerPort` | ported, synchronous (see §3) |
| `ClockPort` | `IClockPort` | ported, plus `FrozenClock` for tests |
| `MailPort`, `SmsPort` | **→ `INotificationPort`** | replaced |
| `SessionPort` | **→ `ISettingsPort`** | replaced |
| `HttpClientPort` | not ported | belongs in an adapter package, not the kernel |
| — | **`IDialogPort`** | new, and the one a desktop app cannot do without |

### The three that are genuinely different

**`INotificationPort` replaces `MailPort`/`SmsPort`.** Same purpose — reach a
person who is not watching the thing that happened — but on the desktop they are
at the machine, so the channel is the OS notification centre. Its
`OnClickAction` is an action NAME, not a callback: a callback would have to
survive the notification, which can outlive the window that raised it and, for a
scheduled toast, the process. A name is data, so it survives a restart — and
dispatching it goes through the same pipeline, security and all. A notification
is not a way past the gateway.

**`ISettingsPort` replaces `SessionPort`.** A session is per-connection and
expires; this is per-user and persists across restarts. What a web app keeps in a
session therefore splits in two: *who you are* is the `Identity` a security layer
resolved at startup; *what you prefer* is this. It is never authoritative and
never secret — the backing store is a file under the user's own profile, which
they can edit, so storing `IsAdministrator` there means they can grant it to
themselves with Notepad.

**`IDialogPort` is new.** On a server, "ask the user" is not an operation: a
request arrives with every answer in it. On the desktop an import genuinely needs
to ask "12 rows already exist — overwrite?" halfway through. Without a port for
it, that question is asked by referencing WPF from the service layer, which makes
the service untestable and unusable from a background job in one stroke.

> **Never call `IDialogPort` inside a transaction.** A dialog waits for a person.
> A transaction open while it waits holds its locks until they come back from
> lunch.

### `WithPorts` has no transient option, on purpose

Every port binding is a **lazy singleton**. A transient port is a bug with a very
quiet symptom, and the PHP side shipped it: a database adapter bound
per-resolution handed out a new connection each time, so `BeginTransaction`
opened a transaction on one connection and the writes ran on others — outside it.
Every write committed individually and the rollback rolled back nothing. Not
offering the option is cheaper than documenting it.

---

## 5. No manifest files, and therefore no `BOOT_CACHE`

This is the largest structural divergence.

The PHP boot pipeline WRITES its compiled output to disk —
`route-manifest.php`, `service-manifest.php`, `config-manifest.php` and the rest
— because under PHP-FPM every request re-executes the bootstrap, so the result
has to survive in a place the next process can read. That is also why it needs
`BOOT_CACHE`, a `BootStamp`, invalidation rules covering mtime and per-directory
file counts, and a documented warning that leaving the flag off costs ~2 ms and
~150 KB of writes **per request**.

A desktop application is one long-lived process. `Build()` runs once at launch and
the result stays in memory (`Manifest/CompiledManifests.cs`). So:

- no cache directory, and nothing that needs write access under `Program Files`;
- no stamp, no invalidation rules, no "clear `var/cache` on deploy";
- no stale-cache failure mode, and in particular no "an env var that disappears
  is not re-detected until the cache is cleared" caveat.

The property the PHP cache exists to protect is kept exactly: compilation happens
once, and dispatch is a dictionary lookup.

---

## 6. Boot stages

| PHP stage | .NET | Note |
|---|---|---|
| `ValidateConfigStage` | `ValidateConfigStage` | also RESOLVES values and applies defaults; reports every problem at once |
| `DetectConflictsStage` | `DetectConflictsStage` | same |
| `DetectCyclesStage` | folded into `CompileServiceManifestStage` | same check, one less pass |
| `CompileServiceManifestStage` | `CompileServiceManifestStage` | also validates essential modules are registered |
| `CompileRouteManifestStage` | `CompileActionManifestStage` | groups, disable policy and override all kept |
| `CompileViewManifestStage` | — | views are a UI concern; see §8 |
| `CompileLangManifestStage` | — | not ported |
| `CompileJobManifestStage` | — | phase 2 |
| `CompileCommandManifestStage` | — | phase 2 |
| `CompileScheduleManifestStage` | — | phase 2 |
| `CompileConfigManifestStage` | folded into `ValidateConfigStage` | one pass over the declarations |
| `RegisterPortsStage` | `RegisterPortsStage` | **now verifies declared ports** — see below |
| `BindSecurityStage` | `BindSecurityStage` | also rejects a duplicate layer |
| — | **`DetectManifestDriftStage`** | new — see below |

### Two stages that are new, and why

**`DetectManifestDriftStage`.** The PHP `ModuleContract::requires()` carries the
instruction that the method "must MIRROR module.json" and that the manifest "is
the single source of truth the kernel reads; this method is documentation."
Nothing verifies it. So the two can drift, and the manifest wins silently: a
developer adds a dependency to the provider, resolves a contract from it, and
gets an unbound-contract failure pointing at the container — while the fault is
in a JSON file they never opened. That is exactly the class of defect the PHP
project's own verification rule is written about. Here the two are compared and
the boot fails with both values.

**Declared ports.** A port is resolved from the application-lifetime container,
so it is deliberately absent from `requires[]` — which leaves nothing anywhere
recording that a module cannot work without a database. The failure arrives at
the first dispatch that reaches the repository. So `module.json` gains a `ports`
array, verified at boot exactly the way `config[]` is:

```jsonc
{
  "ports": ["IDatabasePort", "ICachePort"]
}
```

Optional ports are deliberately NOT declared — a module taking
`ICachePort? cache = null` and degrading gracefully is saying the port is
optional, and listing it would turn graceful degradation into a refusal to start.

### Handlers are ALWAYS verified

PHP's `ROUTE_VERIFY_HANDLERS` is opt-in and off in production, because verifying
a handler there forces the autoloader to load every controller class. .NET has
already loaded the assembly to read its embedded manifest, so the check is close
to free — and it is always on, which turns "that button does nothing on the
installed build" into a failure on the developer's machine.

---

## 7. `module.json` — what changed

Same file, same role, same single-source-of-truth rule. It travels as an
**embedded resource** inside the module's assembly, because a compiled assembly
has no file next to a class. Declare it like this:

```xml
<ItemGroup>
  <EmbeddedResource Include="module.json">
    <LogicalName>module.json</LogicalName>
  </EmbeddedResource>
</ItemGroup>
```

Setting `LogicalName` is worth doing: without it MSBuild derives the resource
name from the root namespace and folder, so renaming either silently moves the
manifest. One assembly carrying several modules needs
`[ModuleManifestResource("...")]` on each module class, because convention cannot
resolve that case and the reader refuses to guess.

| Key | Change |
|---|---|
| `name`, `version`, `solves`, `requires`, `exposes`, `emits` | unchanged |
| `config` | unchanged, including the three-shape default/required/optional rule |
| `routePrefix` / `routeFilters` / `routeRequires` | → `actionPrefix` / `actionFilters` / `actionRequires` |
| `routes` | → `actions`, with `name` + `handler` and no `method`/`path` |
| `groups` | kept — name prefix, filters, requires; nestable |
| `domain` / `subdomain` / `faces` | **not ported** — a desktop app has no hosts |
| `views`, `lang`, `jobs`, `commands`, `schedule`, `files` | not ported (phase 2 or N/A) |
| `ports` | **new** — see §6 |

Route groups kept their semantics: expanded at boot into flat actions, nothing
subtracts, and filters merge **de-duplicated by alias** so an action's
`throttle:5,1` REPLACES a group's `throttle:60,1` rather than running the stage
twice.

The three verbs are intact — module actions compile first (two modules claiming
one name is a hard failure), the application's disable policy then REMOVES, and
application actions compile last and OVERRIDE. That order is what lets an
application veto a module's action and declare its own on the freed name.

---

## 8. What is deliberately absent

| Not here | Why |
|---|---|
| HTTP layer (`Request`/`Response`/`Uri`/`Negotiate`/uploads) | there is no HTTP |
| Routing (`RouteParameter`, `RouteIndex`, `UrlGenerator`, signed URLs) | an action has a name, not a path — §2 |
| Domain/subdomain grouping, `faces`, `DomainResolver` | a desktop app serves no hosts |
| `WafLayer`, `CsrfTokenLayer` | both defend an HTTP boundary that does not exist |
| View cascade / `PhpViewRenderer` | the UI framework owns rendering; the kernel stays UI-agnostic |
| CLI pipeline, worker pipeline, scheduler | phase 2 — `IKernelBootContext` exists so they can be added without breaking `IModule` |
| `BOOT_CACHE`, `BootStamp` | §5 |
| Global helpers (`config()`, `route()`, `env()`) | a global reachable from any window dissolves the scope rules; everything is injected |
| Container decorators (`extend`) | the PHP container has them and the kernel never uses them |
| String-keyed bindings | keyed by `Type`, so a typo is a build error |

### Why CSRF and the WAF are not here

Both answer "this request arrived over a network from someone I cannot
identify". An in-process action dispatch has no such property: there is no
cross-origin form to forge and no attacker-controlled path or query to pattern-
match. Porting them would produce a security control that looks like it is doing
something and is not, which is worse than its absence.

The real desktop analogues are different problems, and belong in modules:
confirming a destructive action (`IDialogPort.ConfirmAsync`), re-authenticating
before a sensitive operation, and treating anything read from disk or a queue as
untrusted input.

---

## 9. Improvements over the PHP original, and why each exists

Each of these fixes something the PHP source either documents as a hazard or
records as a defect — or something this port got wrong first and had corrected
by review before it ever ran. The ones marked **[review]** were found by reading
this code against its own documentation, which is the only verification
available until it has been compiled.

### 9a. Found by review, before anything ran

1. **Cycle detection is PHASE-AWARE.** **[review]** "Resolve the binding for
   `T`" and "construct `T`" legitimately nest — and the framework's single most
   common registration does exactly that:
   ```csharp
   container.BindInternal<InvoiceRepository>();   // a binding for T, whose factory constructs T
   ```
   With one undifferentiated stack, the factory pushed `T`, the constructor
   pushed `T` again, and **every `BindInternal<TConcrete>()` and `Bind<T,T>()`
   failed with `CircularDependencyException`** — sending the reader hunting for
   a cycle in their own constructors that did not exist.
   `ResolutionContext` now tags each entry with its phase; a real cycle repeats
   within one phase, so nothing is lost.

2. **A broken security layer RAISES, it does not deny.** **[review]** Returning
   a denial was wrong three ways at once. A verdict's reason is published as the
   user-facing message, so a layer reading a keychain or a database put its
   host, path or connection string **on the user's screen** and into their
   support screenshot. Nothing logged a denial, so a layer crashing on every
   action looked like users mysteriously losing access. And a denial defaults to
   `Forbidden`, so a crash read as "you do not have permission" — sending people
   to ask an administrator for a right they already had. It now raises a
   `KernelException`: fixed public sentence, full detail to the notifiers, and
   it still fails closed.

3. **The event bus has no `new()` fallback.** **[review]** The PHP bus falls
   back to constructing a listener directly when the container refuses, because
   its container's `has()` gate made the container path fail for ordinary
   listeners. This container autowires an unbound concrete class, so the
   fallback could never rescue a working listener — it could only mask a real
   refusal. And it did: a listener with both a parameterless and a greedy
   constructor, whose dependency was unbound, got built **without it** — event
   handled, nothing thrown, nothing logged, handler quietly doing half its job.

4. **Configuration merges order-independently.** **[review]** Resolving each key
   at first sight and skipping later declarations made the boot's outcome depend
   on module registration order: module A declaring `KEY` required-with-no-default
   and module B declaring it with a default meant registering A first failed and
   registering B first did not — same manifests, different result from reordering
   one line. Keys are now collected first, then decided once: required if ANY
   module requires it, and a disagreement about the default or the type fails the
   boot instead of letting order pick.

5. **Shared instances are built under a PER-TYPE gate.** **[review]** A single
   lock held while a factory runs serialises all shared construction in the
   process, and holds a process-wide lock across arbitrary user code — so a
   factory waiting on another thread that then needs any singleton deadlocks the
   application, which on the desktop is a window that never appears.

6. **Hook ties break on registration order.** **[review]** `List<T>.Sort` is
   unstable, and 50 is the default priority — so two hooks at equal priority
   could run in either order, and that order could change when an unrelated
   third hook was added.

7. **Event subscriptions remember which module made them.** **[review]** Without
   it, listeners resolve at kernel scope, so a listener belonging to module M
   that needs M's own repository is refused by the very scope rule meant to
   protect M from everyone *else*.

8. **A constructor side effect removed from startup.** **[review]** The file
   notifier created its log directory when constructed — i.e. during `Build()`,
   on every launch, whether or not anything ever failed, and able to throw on a
   machine with a redirected profile.

### 9b. Carried over from the PHP source's own hard-won lessons

1. **Resolution state is a parameter, not a field.** PHP keeps the scope stack on
   the container and unwinds it in `finally` — correct for a strictly sequential
   request. Async changes that: two services resolved inside one
   `Task.WhenAll` would interleave their pushes on a shared stack, and the result
   is not an exception but module A's dependency resolved under module B's scope.
   `ResolutionContext` is created per resolution and threaded through.

2. **The pipeline passes an index instead of sharing a cursor.** The PHP runner
   captures a mutable position in a closure, which breaks the moment a stage
   calls `next` more than once — a retry filter would resume from wherever the
   first attempt finished. `ActionPipeline.Invoke` passes the index, so retry and
   fan-out stages work.

3. **An optional parameter defaults only when its OWN type is unbound.**
   `EntryNotFoundException.MissingType` is compared against the parameter type, so
   a genuine wiring gap three levels down still throws instead of silently
   substituting `null` for a declared dependency.

4. **Module provider instances are shared** between `Boot()` and `Register()`.
   PHP builds two sets, so an author who puts a field on their provider gets two
   objects and a value that silently fails to carry across.

5. **The pipeline is SEALED after module boot**, and the container frozen. A
   long-lived desktop process should not be able to grow a stage at 4pm that the
   actions dispatched at 9am did not run.

6. **Environment beats `.env`.** `WithSettingsFile()` orders the sources
   environment → `.env.local` → `.env`, so `MY_SETTING=x app.exe` does what it
   looks like it does. The PHP deployments hit the opposite order, where a
   committed `.env` silently outranked the shell.

7. **`KernelPaths` encodes the one rule desktop code gets wrong**: read from the
   install directory, WRITE to the user's data directory. An application that puts
   its database next to its executable works for the developer and fails on the
   first machine where the user is not an administrator. `RoamingDataDirectory` is
   kept separate because a 3 GB cache in a roaming profile is a three-minute
   login.

8. **The error classifier never shows an unknown exception's message.** A
   third-party message can carry a connection string or a chunk of SQL, and on
   the desktop it lands in a dialog on the user's screen and then in a support
   screenshot. `RepositoryException` and `GatewayException` override
   `PublicMessage` to fixed sentences for the same reason.

---

## 10. Phase 2 — what is designed for but not built

`IKernelBootContext` is a context object rather than PHP's four positional
parameters (`http, cli, worker, events`) precisely so these can land without
breaking every module:

- **CLI surface** — `context.Commands`
- **Worker/jobs surface** — `context.Jobs`, plus retry strategies and the
  queue-signing rule (producer-first, dead-letter on rejection)
- **Scheduler** — cron-driven background work
- **An observability stage** — `IMetricsPort` / `ITracerPort`
- **A WPF reference host** — showing dispatch from a window, `IDialogPort` and
  `INotificationPort` adapters, and marshalling to the UI thread
