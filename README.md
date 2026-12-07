# AlfacodeTeam.ServicePlatform.Kernel

A **Gated Demand Architecture** kernel for .NET. Pure C#, **zero NuGet
dependencies**, UI-framework-agnostic — it runs a desktop application, a network
service, or both in one process.

This is a port of the PHP `AlfacodeTeam PhpServicePlatform` kernel. Every
architectural rule carried over; the HTTP transport did not. The organising unit
here is an **action**, not a request — and the network surface that was the PHP
kernel's reason to exist is twelve optional plugins here, so an application that
has no sockets pays for none of it.

> **`docs/ARCHITECTURE.md` is the map between the two.** If you know the PHP
> kernel, read that first — it lists every divergence and why each one exists.

---

## Status

**Builds, runs, and is tested. 224 tests passing.**

```bash
# The kernel and everything that depends only on the kernel. Needs no feed,
# no token and no prior release — a fresh clone builds this.
dotnet build AlfacodeTeam.ServicePlatform.slnx
dotnet run --project tests/Kernel.Tests      #  67 tests — the kernel
dotnet run --project samples/Sample.App      # the desktop sample, end to end

# The plugins live in twelve repositories of their own now, so the suite and
# the samples that COMPOSE them reach them as packages. Restores from nuget.org.
dotnet build AlfacodeTeam.ServicePlatform.Integration.slnx
dotnet run --project tests/Server.Tests      # 157 tests — the server plugins
dotnet run --project samples/Sample.WebSite  # the composed web server, port 18090
dotnet run --project samples/Sample.Service  # HTTP + HTTPS, installable as a service
```

Both suites exit non-zero on failure, so CI needs nothing but `dotnet run`.

> **Why two solutions.** The twelve plugins depend on the kernel package, so the
> kernel cannot depend on theirs to build — that is a cycle with no first step.
> `AlfacodeTeam.ServicePlatform.slnx` therefore reaches nothing by package and
> always builds; `…Integration.slnx` composes the published plugins and is red
> until the set has been released once. That is the trade the split costs, and
> it is paid once per version rather than on every clone.

### In the kernel

Kernel builder · boot pipeline (7 validating stages) · DI containers with
runtime scope isolation · module contract + `module.json` · security gateway ·
action pipeline with hooks and filters · nine ports · events · transactions ·
configuration · error pipeline.

### The network surface — twelve separate repositories

Twelve plugins, each solving one thing: **transport** (TCP, pipes), **tls**,
**http** (HTTP/1.1), **httpsredirect** (both schemes, or redirect plus HSTS),
**routing** (typed parameters, host groups), **static files** (ETags, ranges,
pre-compressed siblings), **compression** (gzip/brotli), **websocket**
(RFC 6455), **json**, **templates**, **httpactions** — the one plugin that
bridges an HTTP request to a kernel action — and **servicehost**, which turns
the executable into its own installer.

Each is its own repository and its own NuGet package, under
[`AlfaCode-Team`](https://github.com/AlfaCode-Team):

- [`Hkm.Plugin.Transport`](https://github.com/AlfaCode-Team/Hkm.Plugin.Transport)
- [`Hkm.Plugin.Tls`](https://github.com/AlfaCode-Team/Hkm.Plugin.Tls)
- [`Hkm.Plugin.Http`](https://github.com/AlfaCode-Team/Hkm.Plugin.Http)
- [`Hkm.Plugin.HttpsRedirect`](https://github.com/AlfaCode-Team/Hkm.Plugin.HttpsRedirect)
- [`Hkm.Plugin.HttpRouting`](https://github.com/AlfaCode-Team/Hkm.Plugin.HttpRouting)
- [`Hkm.Plugin.StaticFiles`](https://github.com/AlfaCode-Team/Hkm.Plugin.StaticFiles)
- [`Hkm.Plugin.Compression`](https://github.com/AlfaCode-Team/Hkm.Plugin.Compression)
- [`Hkm.Plugin.WebSocket`](https://github.com/AlfaCode-Team/Hkm.Plugin.WebSocket)
- [`Hkm.Plugin.Json`](https://github.com/AlfaCode-Team/Hkm.Plugin.Json)
- [`Hkm.Plugin.Templates`](https://github.com/AlfaCode-Team/Hkm.Plugin.Templates)
- [`Hkm.Plugin.HttpActions`](https://github.com/AlfaCode-Team/Hkm.Plugin.HttpActions)
- [`Hkm.Plugin.ServiceHost`](https://github.com/AlfaCode-Team/Hkm.Plugin.ServiceHost)

`plugins/README.md` in THIS repository is still the guide to the set — the
dependency graph, the composition rules and the security decisions — because
those are properties of the twelve together and belong with none of them. See `docs/SERVER-benchmarks.md` for measured throughput and
memory, including a same-machine comparison against nginx that this server
**loses** on memory and narrowly loses on throughput.

### Not yet

HTTP/2 · HTTP/3 · OCSP stapling · an ACME client · a systemd unit generator ·
a CLI surface · worker/jobs · a scheduler · a WPF reference host.
`IKernelBootContext` is a context object specifically so these can be added
without breaking a single module. See `docs/ARCHITECTURE.md` §10.

---

# Setup

## What you actually need

| Requirement | |
|---|---|
| **The .NET SDK**, 10.0 or newer | the only prerequisite |
| Anything else | **nothing.** No runtime packages, no database server, no web server, no NuGet dependency |

The solution targets `net10.0`. Two things follow, and they are the only
platform-specific friction in the whole repository:

- **An SDK 11 or newer still builds it**, but it downloads the .NET 10
  *targeting pack* from nuget.org the first time, so the first build on such a
  machine needs network access.
- **It also needs to run on that newer runtime**, which a framework-dependent
  application refuses to do by default. `<RollForward>Major</RollForward>` in
  `Directory.Build.props` is what permits it. This is not hypothetical: a
  Homebrew SDK upgrade on the development machine replaced the .NET 10 runtime
  with .NET 11, and every sample and the entire test suite stopped *starting*
  while still compiling perfectly — the targeting pack survived in the NuGet
  cache and only the runtime went away.

If you are installing fresh and have the choice, **install the .NET 10 SDK** and
neither paragraph applies to you.

---

## macOS

```bash
brew install --cask dotnet-sdk          # Homebrew — installs to /usr/local/share/dotnet
```

Or the `.pkg` from <https://dotnet.microsoft.com/download/dotnet/10.0>. On Apple
Silicon take the **arm64** build; the x64 one runs under Rosetta and is slower
for no reason.

Two macOS-specific notes:

- The Homebrew cask tracks the **newest** major, so `brew install --cask
  dotnet-sdk` today gives you .NET 11 and the roll-forward paragraph above
  applies. To pin .NET 10 instead, use Microsoft's `.pkg`.
- **Homebrew upgrading the cask removes the previous runtime.** That is the
  failure described above. If every project on the machine suddenly refuses to
  start while still compiling, that is what happened — check
  `dotnet --list-runtimes` against what your apps target.

Verified on this machine: `darwin 27.2.0`, SDK `11.0.100` at
`/usr/local/share/dotnet`, runtime `11.0.0`, all 224 tests green.

---

## Windows

```powershell
winget install Microsoft.DotNet.SDK.10
```

Or the installer from <https://dotnet.microsoft.com/download/dotnet/10.0>.
**Close and reopen the terminal afterwards** — `winget` updates `PATH` for new
processes, not the one you are standing in.

Then:

```powershell
git clone <this-repo> ; cd C#
dotnet build AlfacodeTeam.ServicePlatform.slnx
```

Windows-specific notes:

- **`install` / `uninstall` / `start` / `stop` need an elevated prompt.** They
  talk to the Service Control Manager, which is an administrator operation.
  Run the shell as Administrator; the verbs do not prompt, because they are
  built to be driven by installers and CI, which cannot answer a prompt.
- **Windows is the one platform where the whole surface works unattended** —
  service registration, Event Log, and certificate trust all go through APIs
  that need no window server.
- A WPF or WinForms host overrides `TargetFramework` to `net10.0-windows` and
  sets `UseWPF` / `UseWindowsForms` **in its own project file**. Do not change
  it in `Directory.Build.props`: `net10.0-windows` there would stop the entire
  solution building on macOS and Linux.

> **Not verified.** The Windows behaviour described here and below is read from
> the source — the platform guards, the P/Invoke declarations and the SCM calls
> — and from `winget`'s published package naming. The development machine is
> macOS; no step in this section was executed on Windows.

---

## Kali Linux (and any other Debian-based distribution)

Microsoft's apt feed does not list Kali, and Kali is a rolling release tracking
Debian testing, so whatever `dotnet-sdk-*` its repositories carry drifts. The
**official install script** sidesteps both problems: it needs no root, installs
into your home directory, and works the same on every distribution.

```bash
sudo apt update
sudo apt install -y curl libicu-dev ca-certificates

curl -fsSL https://dot.net/v1/dotnet-install.sh -o dotnet-install.sh
chmod +x dotnet-install.sh
./dotnet-install.sh --channel 10.0          # installs into ~/.dotnet
```

Put it on `PATH` permanently:

```bash
cat >> ~/.bashrc <<'EOF'
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$DOTNET_ROOT:$DOTNET_ROOT/tools:$PATH"
EOF
exec bash
```

If you would rather use apt, check first what is actually offered rather than
assuming a version — `apt-cache policy dotnet-sdk-10.0` — and fall back to the
script when it is absent or older than 10.

Linux-specific notes, and these are real limits rather than caveats:

- **`install` / `start` / `stop` / `status` do not work here, by design.** The
  ServiceHost plugin registers with the Service Control Manager on Windows and
  with launchd on macOS, and generates no systemd unit. Those verbs exit `1`
  with a message saying so. `run` is fully supported — see
  *Running it as a service* below for the unit to write.
- **Nothing will trust the development certificate.** `DevelopmentCertificate
  .Trust(...)` returns `false` on Linux and logs why: trust there is per-tool.
  `update-ca-certificates` covers OpenSSL and curl; Firefox and Chrome each keep
  their own NSS database; no single action covers them. HTTPS still *serves* —
  clients just warn.
- `libicu` is listed above for the SDK's benefit. This solution itself sets
  `InvariantGlobalization=true`, so the built applications do not need it.

> **Not verified.** Everything in this section is read from the source and from
> the documented behaviour of `dotnet-install.sh`. The development machine is
> macOS; no step here was executed on Kali. The macOS and cross-platform claims
> elsewhere in this file were run.

---

## Verify the install — identical on all three

```bash
dotnet --list-sdks                                   # expect 10.x or newer
dotnet build AlfacodeTeam.ServicePlatform.slnx       # expect 0 Error(s)

dotnet run --project tests/Kernel.Tests              # expect  67 / 67
dotnet build AlfacodeTeam.ServicePlatform.Integration.slnx   # needs the released plugins
dotnet run --project tests/Server.Tests              # expect 157 / 157
```

Then drive something real — the samples bind high ports so they need no
privileges anywhere:

```bash
dotnet run --project samples/Sample.App              # no sockets; the kernel end to end
dotnet run --project samples/Sample.WebServer        # transport + HTTP     → :18080
dotnet run --project samples/Sample.WebSite          # every plugin         → :18090
dotnet run --project samples/Sample.Service          # HTTP + HTTPS  → :18080 + :18443
```

`Sample.WebServer` and `Sample.Service` both use 18080, so run one at a time.
`Sample.Service` can be moved (`SAMPLE_HTTP_PORT`, `SAMPLE_HTTPS_PORT`) and so
can `Sample.WebSite` (`SAMPLE_PORT`); `Sample.WebServer`'s 18080 is hardcoded.
`SAMPLE_QUIET=1` turns the logging down on all three.

A warning count in the build output is expected and is analyser advice
(`CA####`), not a problem. The number that matters is `0 Error(s)`.

---

# Running it as a service

`Hkm.Plugin.ServiceHost` gives one executable seven verbs, so the thing that
installs the service is the service:

```
run        serve in the foreground. THE DEFAULT, so no arguments also serves
install    register with the operating system's service manager
uninstall  remove that registration
start      stop     restart
status
```

Exit codes are the interface — `0` success, `1` failure, `2` usage error, and
`status` returns `3` when the service exists but is not running, so a health
check can branch without parsing text. Nothing is interactive.

```bash
dotnet publish samples/Sample.Service -c Release -o ./out
```

### Windows

```powershell
./out/Sample.Service.exe install      # elevated prompt required
./out/Sample.Service.exe start
./out/Sample.Service.exe status
```

The path registered is the running process's own, resolved at install time —
which removes the step that usually goes wrong, an installer writing a path to a
different build or to a directory that later moved.

### macOS

```bash
./out/Sample.Service install          # writes a launchd property list and loads it
./out/Sample.Service status
```

### Kali Linux and other systemd distributions

`install` is not implemented here. `run` is, and it stops cleanly on `SIGINT`,
`SIGTERM` and `SIGHUP` — which is exactly what `systemctl stop` and
`docker stop` send. So write the unit yourself:

```ini
# /etc/systemd/system/sample-service.service
[Unit]
Description=Sample.Service
After=network-online.target

[Service]
Type=simple
ExecStart=/opt/sample-service/Sample.Service run
WorkingDirectory=/opt/sample-service
User=sample
Restart=on-failure
RestartSec=5

[Install]
WantedBy=multi-user.target
```

```bash
sudo systemctl daemon-reload
sudo systemctl enable --now sample-service
```

*(The unit above is a template, written to match the signal handling the plugin
documents. It has not been executed — the development machine is macOS.)*

---

# HTTPS in development

`DevelopmentCertificate.ForLocalhost()` mints a self-signed localhost
certificate without being asked, reuses it, and renews it when it is near
expiry. Where it lands depends on who is running: a machine-wide directory when
that is writable — so a service and a developer's own run share one certificate
and a browser trusts it once rather than once per account — and a per-user
directory otherwise. **The probe is a real write, not a permission query**,
because directory permissions are inherited, virtualised and overridable in
enough ways on all three platforms that the only honest test of "can I write
here" is to write there.

| Platform | Shared (admin/root) | Per user |
|---|---|---|
| **Windows** | `%PROGRAMDATA%\hkm\certificates` | `%LOCALAPPDATA%\hkm\certificates` |
| **macOS** | `/Library/Application Support/hkm/certificates` | `~/Library/Application Support/hkm/certificates` |
| **Linux** | `/var/lib/hkm/certificates` | `~/.local/share/hkm/certificates` |

Trusting it is a **separate, explicit call** and never automatic:

| Platform | What `Trust()` does |
|---|---|
| **Windows** | adds to `CurrentUser\Root`. No elevation, works unattended |
| **macOS** | `security add-trusted-cert` into the user's trust domain — **which opens a GUI password dialog.** A launchd daemon or an ssh session has that refused; the call returns `false` and logs why. That is not a reason to fail a start |
| **Linux** | returns `false`. There is nothing to call — see the Kali notes above |

Both the Windows and macOS paths are per-account on purpose. The machine-wide
stores (`LocalMachine\Root`, `/Library/Keychains/System.keychain`) would change
what every account on the machine trusts, and need an administrator.

For a real certificate, set `TLS_CERT_PATH` to a `.pfx` (plus
`TLS_CERT_PASSWORD`), or point at a certificate store. There is no ACME client.

---

# Where it puts files

Never beside the executable. `KernelPaths` resolves the conventional location
per platform, and the reason is blunt: `Program Files` is not writable by a
standard user, so an application that writes next to itself works on the
developer's machine and fails on everyone else's.

| `KernelPaths` member | Windows | macOS | Linux |
|---|---|---|---|
| `DataDirectory` | `%LOCALAPPDATA%\<App>` | `~/Library/Application Support/<App>` | `~/.local/share/<App>` |
| `RoamingDataDirectory` | `%APPDATA%\<App>` | `~/Library/Application Support/<App>` | `~/.config/<App>` |

`LogDirectory`, `CacheDirectory` and `StorageDirectory` are `logs/`, `cache/`
and `storage/` under `DataDirectory` on every platform — logs do not roam, and
the cache is safe to delete at any time, so nothing there may be the only copy
of anything. `InstallDirectory` is `AppContext.BaseDirectory`; treat it as
read-only.

**On macOS those first two rows are the same directory**, measured rather than
assumed: .NET resolves both `SpecialFolder.ApplicationData` and
`SpecialFolder.LocalApplicationData` to `~/Library/Application Support`. So the
roaming/local split that is real on Windows and on Linux collapses there. Do not
rely on it to keep two files apart — give them different names.

*(Windows and macOS values measured on this machine. The Linux column is .NET's
documented XDG behaviour — `$XDG_DATA_HOME` and `$XDG_CONFIG_HOME` with those
fallbacks — and was not run here.)*

---

## Using this from another project

Everything in `samples/` reaches the kernel by relative `ProjectReference`, which
works only because it shares this directory tree. An application that is built and
installed separately cannot do that, so the kernel is
**NuGet packages**. That is the supported way in from outside, and the only one.

```bash
./pack.sh                 # -> ./artifacts/feed  (the kernel + its symbol package)
```

A consuming project needs a `NuGet.config` beside its `.csproj` naming that feed,
and package references instead of project references:

```xml
<ItemGroup>
  <PackageReference Include="AlfacodeTeam.ServicePlatform.Kernel" Version="0.1.0" />
  <PackageReference Include="Hkm.Plugin.Transport" Version="0.1.0" />
  <PackageReference Include="Hkm.Plugin.Http" Version="0.1.0" />
  <PackageReference Include="Hkm.Plugin.Tls" Version="0.1.0" />
</ItemGroup>
```

```xml
<!-- NuGet.config -->
<configuration>
  <packageSources>
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="hkm" value="/absolute/path/to/C#/artifacts/feed" />
  </packageSources>
</configuration>
```

Transitive references resolve on their own: `Hkm.Plugin.Tls` already depends on
`Hkm.Plugin.Transport` and the kernel, so naming it is enough. `nuget.org` has to
stay in the list even though nothing here depends on a package from it — the .NET
10 targeting pack comes from there when the installed SDK is newer.

**Many separate applications, one runtime, many copies of the kernel.** This is the
part that differs from PHP and is worth being clear about. The .NET **runtime** is
installed once in the operating system and shared by every application on the
machine — that half already behaves exactly like `php` on `PATH`, and an
application's `runtimeconfig.json` is it asking the OS for a runtime rather than
carrying one. The **kernel** is not shared that way: each application restores its
own copy into its own output directory. Projects can therefore sit on different
versions, upgrade independently, and never break each other — which is usually
what is wanted, and is the reason this is packages rather than a shared framework
installed into the dotnet root.

### One version for the whole set

`HkmVersion` in `Directory.Build.props` versions all thirteen packages together —
the same number in this repository and in each of the twelve plugin repositories,
and every first-party reference between them written `[0.1.0]`, in brackets,
meaning that version and no other. Across thirteen repositories that exact pin is
the only thing left holding the set together,
and that is deliberate. A plugin references the kernel and other plugins, and .NET
resolves those references at **build** time but binds them at **load** time: a
signature that changed between two independently-versioned packages is not a
compile error in the consuming application, it is a `MissingMethodException` the
first time that code path runs. Shipping the set together means the combination a
consumer restores is the combination that was built and tested together.

### Roll-forward is the application's decision

`<RollForward>Major</RollForward>` is set here for the samples and tests. It
reaches no consumer: a library has no `runtimeconfig.json`, so an application that
references these packages makes that choice for itself, which is where it belongs.


## The idea in one screen

```csharp
var kernel = Kernel.Configure()
    .WithApplicationName("Ledger")
    .WithSettingsFile()                      // environment, then .env.local, then .env
    .WithPorts(ports => ports
        .Bind<IDatabasePort>(_ => new SqliteAdapter(KernelPaths.DataFile("ledger.db")))
        .Bind<ILoggerPort>(_   => new RollingFileLogger(KernelPaths.LogFile("app.log")))
        .Bind<IDialogPort>(_   => new WpfDialogAdapter(Application.Current.Dispatcher)))
    .WithSecurity(new LocalAccountLayer())
    .WithModules(typeof(Invoices.Module), typeof(Customers.Module))
    .Build();                                // validates everything, shows no window

// Then, from a button, a menu item, a keyboard shortcut, an HTTP route:
var result = await kernel.Actions.DispatchAsync("invoice.create", input, identity, ct);

if (result.IsFailure)
{
    ShowError(result.Error!);                 // one error shape for the whole app
    return;
}

Bind(result.Value<InvoiceDto>());
```

`Build()` is safe to call before any UI exists, and that is the point: a bad
install produces one clear message at startup instead of a splash screen
followed by nothing.

---

## The five layers, and the one rule each

```
Controller  →  Service        published contract interface ONLY
Service     →  Repository + Gateway     the only layer allowed both
Repository  →  IDatabasePort  ONLY      no HTTP, no vendor SDK
Gateway     →  vendor SDK     ONLY      no DB, no services
Domain      →  NOTHING EXTERNAL        zero imports outside Domain/
```

These are **enforced at runtime**, not reviewed. A repository bound with
`container.BindInternal(...)` is unreachable from any other module no matter what
that module imports — resolving it throws `ScopeViolationException`, and the
message points at the published contract instead.

---

## Project layout

```
src/AlfacodeTeam.ServicePlatform.Kernel/
├── Kernel.cs                  fluent builder; Build() compiles, first use materializes
├── PortBinder.cs              WithPorts(...) — lazy singletons only, deliberately
├── Contracts/IModule.cs       Solves, Requires, Exposes, Register, Boot
├── Manifest/                  module.json parsing + the compiled result
├── Boot/                      BootPipeline + 7 stages, fail-fast
├── Container/                 the BCL DI engine; CoreContainer + ModuleContainer
├── Security/                  gateway, verdict, Identity, layer contracts
├── Loading/                   dependency graph + per-action module loader
├── Pipelines/Actions/         request, result, pipeline, 7 stages, filters
├── Events/                    EventBus, DomainEventCollector, contracts
├── Ports/                     the nine contracts the kernel defines
├── Database/                  TransactionManager (nesting-aware)
├── Config/                    settings sources + ConfigRepository
├── Error/                     classifier, pipeline, notifiers
├── Exceptions/                the layer hierarchy
└── Support/KernelPaths.cs     where an application's files actually belong

plugins/README.md              the plugin catalogue; the twelve live in their own repos
├── Hkm.Plugin.Transport/      TCP accept loop; a connection is a pair of pipes
├── Hkm.Plugin.Tls/            TLS termination; localhost gets a certificate unasked
├── Hkm.Plugin.Http/           HTTP/1.1 parse, frame, keep-alive, limits
├── Hkm.Plugin.HttpsRedirect/  serve both schemes, or redirect plaintext; HSTS
├── Hkm.Plugin.HttpRouting/    method + path to handler; typed params, host groups
├── Hkm.Plugin.StaticFiles/    ETags, ranges, pre-compressed siblings, memory cache
├── Hkm.Plugin.Compression/    gzip and brotli, for generated bodies
├── Hkm.Plugin.WebSocket/      RFC 6455 handshake and frame codec
├── Hkm.Plugin.Json/           one JSON policy, over UTF-8 bytes
├── Hkm.Plugin.Templates/      layouts, partials, loops, escaping by default
├── Hkm.Plugin.HttpActions/    HTTP request to kernel action to rendered result
└── Hkm.Plugin.ServiceHost/    Windows service, launchd job or plain daemon; install and control

samples/Sample.Invoices/       a module showing all five layers
samples/Sample.App/            console host proving the kernel end to end
samples/Sample.WebServer/      transport + HTTP only — the minimal server     :18080
samples/Sample.WebSite/        every plugin composed: pages, assets, API, sockets :18090
samples/Sample.Service/        HTTP and HTTPS both serving, and its own installer 18080+18443
tests/Kernel.Tests/            console test runner — no xUnit, by constraint
tests/Server.Tests/            the plugins, driven over a real socket (Integration.slnx)
docs/ARCHITECTURE.md           the PHP → .NET map
docs/SERVER-benchmarks.md      measured throughput and memory, vs nginx
docs/REVIEW-performance-security.md  the design review, and what was applied from it
plugins/README.md              the plugin catalogue and composition rules
pack.sh                        pack the kernel into artifacts/feed
```

---

## Writing a module

Four things: a manifest, a provider, your layers, and nothing else.

**`module.json`** — the single source of truth the kernel reads. Embed it:

```xml
<ItemGroup>
  <EmbeddedResource Include="module.json">
    <LogicalName>module.json</LogicalName>
  </EmbeddedResource>
</ItemGroup>
```

```jsonc
{
  "name":    "invoice",
  "version": "1.0.0",
  "solves":  "invoice.generation",

  "requires": ["customer.directory"],
  "exposes":  ["IInvoiceService"],
  "emits":    ["invoice.created"],
  "ports":    ["IDatabasePort"],

  "actionPrefix": "invoice.",
  "actions": [
    { "name": "create", "handler": "InvoiceController@Create", "filters": ["auth"] },
    { "name": "list",   "handler": "InvoiceController@List" }
  ],

  "config": [
    { "key": "INVOICE_CURRENCY", "default": "UGX" },
    { "key": "INVOICE_TAX_RATE", "type": "float", "required": false, "default": 0.18 }
  ]
}
```

**`Module.cs`** — and it must AGREE with the manifest, or the boot fails and
names both values:

```csharp
public sealed class Module : ModuleBase
{
    public override string Solves => "invoice.generation";

    public override IReadOnlyList<string> Requires => ["customer.directory"];

    public override IReadOnlyList<Type> Exposes => [typeof(IInvoiceService)];

    public override void Register(ModuleContainer container)
    {
        container.BindInternal<InvoiceRepository>();                    // internal: nobody else

        container.Bind<IInvoiceService>(r => new InvoiceService(        // published
            r.Make<InvoiceRepository>(),
            r.Make<TransactionManager>(),
            r.Make<DomainEventCollector>(),
            r.Make<EventBus>(),
            r.Make<Identity>()));
    }

    public override void Boot(IKernelBootContext context)
    {
        context.Events.Subscribe<PaymentSucceededListener>("payment.succeeded");
        context.Actions.Filter<RequireAuthStage>("auth");
    }
}
```

**A controller** — three lines, and typed parameters the kernel binds:

```csharp
public sealed class InvoiceController(IInvoiceService service)
{
    public async Task<ActionResult> Create(CreateInvoiceInput input, CancellationToken ct)
    {
        var dto = await service.CreateAsync(input, ct);
        return ActionResult.Created(dto);
    }
}
```

---

## What the boot refuses to start on

Every one of these is a startup failure with a message naming what to change.
That matters more for installed software than for a server you deploy yourself:
a bad deploy is noticed in minutes by whoever deployed it, and a bad build is
noticed by a user, a week later, on a machine nobody can attach a debugger to.

- a declared setting that is missing, empty, or the wrong type
- two modules declaring the same setting with different defaults
- two modules claiming the same `solves` domain
- a module whose `IModule` properties disagree with its `module.json`
- a `requires[]` entry no registered module solves
- a dependency cycle between modules
- an essential module that is not also registered
- a handler type or method that does not exist
- a handler returning the wrong type, or with a parameter the kernel cannot bind
- two handler parameters both looking like the payload
- a declared port nothing has bound
- a filter alias no module registered
- a disable-policy entry matching nothing
- the same security layer installed twice

---

## Things that will bite you

- **Bind ports as singletons.** `WithPorts` gives you no other option, and that
  is why: a transient database adapter hands out a new connection per
  resolution, so a transaction opens on one and the writes run on others, and
  the rollback rolls back nothing.
- **Never call `IDialogPort` inside a transaction.** It waits for a person.
- **`Discard()` in every catch block that rolls back**, or you dispatch events
  for something that did not happen.
- **Dispatch integration events after the commit, outside the `try`.**
- **Check what `EventBus.DispatchAsync` returns** if you record delivery. It
  isolates listener failures and tells you which failed; treating a normal
  return as success is how a dropped event gets marked delivered.
- **Write to `KernelPaths.DataDirectory`, never beside the executable.**
  `Program Files` is not writable by a standard user.
- **A stage is a global hook OR a filter alias, never both.** Registered both
  ways it runs twice, and a rate limiter double-counts.
- **Stages hold no per-action state.** They are built once and shared by every
  action, including two running concurrently.

---

## Tests

No xUnit — a zero-dependency kernel cannot take a test-framework dependency
either. `tests/Kernel.Tests` is a console app with a small BCL harness; it exits
non-zero on failure, so CI needs nothing but `dotnet run`.

### What the first build cost

The kernel was written before an SDK was available on this machine, and reviewed
instead by reading it against its own documentation — twice, independently, by
writing the sample and the test suite against it. That review found **eight real
defects**, since fixed, including three that would have broken normal use (every
`BindInternal<TConcrete>()` threw `CircularDependencyException`; a crashed security
layer put its exception text on the user's screen; the event bus could build a
listener without the dependency it declared and report success). `docs/ARCHITECTURE.md`
§9a lists all eight.

The first actual build then needed **three fixes**: a `--` inside an XML comment in
two project files, one `IEnumerable<string>` where an `IReadOnlyCollection<string>`
was declared, and a missing `using` in two test files. The test suite passed 59/59 on
its first run.

That is a good outcome for code that had never met a compiler, and it says nothing
about whether the design is right — which is what the review in
`docs/REVIEW-performance-security.md` was for, and what that document's findings have
now been applied from.

### What has been fixed since

- **A privilege escalation in the security gateway.** It finished by reading the
  identity back off the request and returning `AllowWith(it)` — but a caller can put
  an identity on a request, so an unauthenticated assertion came back out of the gate
  counter-signed. `Identity.AsAdmin()` carries `"*"`, so one line anywhere in the
  process satisfied every permission check in the application. The gateway is now the
  only thing that can resolve an identity, and `SecurityStage` *replaces* rather than
  fills. Three regression tests pin it.
- **Nothing was ever disposed.** Per-action containers were created and dropped, so a
  disposable bound per action waited on a finaliser — which for a managed-only type is
  never. `LoadStage` now owns the container's lifetime and `Kernel.ShutdownAsync`
  flushes *then* disposes every port.
- **Reflection on the hot path.** `MethodInfo.Invoke` per dispatch and a full
  constructor re-walk per object; both now use the BCL's `MethodInvoker` /
  `ConstructorInvoker` with the plan cached per type.
- **Per-action allocation.** Two scope dictionaries merged into one; the engine's
  concurrent tables sized for one action instead of `ProcessorCount` lock objects each.

---

> **A note on the folder name.** This repository lives in a directory called
> `C#`. The `#` character is legal in a path and did not in fact trouble MSBuild
> here — but if a future build reports something inexplicable about paths, it is
> still the first thing to rule out.
