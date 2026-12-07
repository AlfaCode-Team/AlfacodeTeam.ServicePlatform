# Server plugins

A web server assembled from plugins. Each one solves exactly one thing, declares
what it needs in `module.json`, and can be left out of a deployment that does not
want it.

Nothing here is in the kernel. The kernel's organising unit is an **action**; these
plugins add a network surface that can drive actions, and the kernel does not know
they exist.

---

## The twelve plugins

| Plugin | `solves` | Requires | What it owns |
|---|---|---|---|
| `Hkm.Plugin.Transport` | `net.transport` | — | Accepting TCP connections. Hands each out as a pair of pipes. |
| `Hkm.Plugin.Tls` | `net.tls` | `net.transport` | Terminating TLS. Encrypted bytes in, plaintext pipes out. Certificates, SNI, ALPN, client certificates. |
| `Hkm.Plugin.Http` | `http.protocol` | `net.transport` | HTTP/1.1: parsing, framing, keep-alive, limits. |
| `Hkm.Plugin.HttpsRedirect` | `http.https_redirect` | `http.protocol` | Deciding what a plaintext request gets: a redirect to HTTPS, or the same content the encrypted side serves. Plus HSTS. |
| `Hkm.Plugin.HttpRouting` | `http.routing` | `http.protocol` | Matching a method and path to a handler. Typed parameters, host groups, URL generation. |
| `Hkm.Plugin.StaticFiles` | `http.static` | `http.protocol` | Serving files: ETags, conditional requests, byte ranges, pre-compressed siblings, an in-memory cache. |
| `Hkm.Plugin.Compression` | `http.compression` | `http.protocol` | Compressing a generated body — gzip and brotli. |
| `Hkm.Plugin.WebSocket` | `websocket.protocol` | `http.protocol` | The RFC 6455 handshake and frame codec. |
| `Hkm.Plugin.Json` | `json.codec` | — | JSON over UTF-8 bytes, with one configured policy. |
| `Hkm.Plugin.Templates` | `site.templates` | — | Rendering a page: layouts, partials, loops, escaping by default. |
| `Hkm.Plugin.HttpActions` | `http.actions` | `http.protocol`, `http.routing`, `json.codec` | The one plugin that knows both worlds: HTTP request in, kernel action dispatched, `ActionResult` rendered. |
| `Hkm.Plugin.ServiceHost` | `host.service` | — | Process lifecycle: a Windows service under the Service Control Manager, a launchd job on macOS, a signal-handling daemon elsewhere. Installs, removes, starts, stops, reports. |

```
                   net.transport ───── net.tls
                         │
                   http.protocol ─────┬──────────┬───────────────┬────────────────────┐
                         │            │          │               │                    │
                   http.routing  http.static  http.compression  websocket.protocol  http.https_redirect
                         │
   json.codec ───── http.actions
                         │
                    (kernel actions)

   site.templates    — depends on nothing, so it also renders emails and static sites
   host.service      — depends on nothing, so it can host a scheduler with no listener
```

Three plugins depend on nothing at all, and that is deliberate: `json.codec` is used by
a settings adapter and a queue payload as well as by HTTP, a `site.templates` that
required HTTP could not render an email or generate a static site, and a `host.service`
that required a transport could not run a job worker.

### Why TLS and the HTTPS redirect are two plugins, not one

They look like one feature and are not. `net.tls` turns encrypted bytes into plaintext
pipes and knows no protocol — no status codes, no headers, nothing above the
connection. `http.https_redirect` decides what to do with a request that arrived
*without* encryption, which is a question about an HTTP response and involves no
certificate.

Splitting them is what lets each deployment load only what it uses:

| Deployment | Loads |
|---|---|
| HTTPS terminated here | `net.tls` + `http.https_redirect` |
| Behind nginx or a load balancer that terminates TLS | `http.https_redirect` only, with `TrustForwardedProto` |
| A `wss://`-only or line-protocol service | `net.tls` only — a 308 means nothing to it |
| Plaintext on a private network | neither |

### HTTPS on localhost needs no setup

A server bound **only to loopback** gets a self-signed certificate automatically, with
nothing configured:

```csharp
var transport = new TransportOptions().ListenLocalhost(8443);
var tls = TlsFactory.OptionsFor(ConfigRepository.Empty, transport);   // certificate: done
```

`DevelopmentCertificate.ForLocalhost()` is what does it. It creates a certificate for
`localhost`, `127.0.0.1` and `::1` the first time, keeps it in a stable per-machine
directory, **reuses it on every later start**, and replaces it 30 days before expiry.

| | Windows | macOS | Linux |
|---|---|---|---|
| Shared, writable by an admin / root | `C:\ProgramData\hkm\certificates` | `/Library/Application Support/hkm/certificates` | `/var/lib/hkm/certificates` |
| Otherwise, per user | `%LOCALAPPDATA%\hkm\certificates` | `~/Library/Application Support/hkm/certificates` | `~/.local/share/hkm/certificates` |

The shared location is preferred so a **service** and a developer's own run share one
certificate — trusted once rather than once per account. Two rules make that actually
happen:

- **Writing** decides where a *new* certificate goes, and the probe is a real write:
  directory permissions are inherited, virtualised and overridable in enough ways on
  all three platforms that querying them is not an honest test.
- **Reading** is the weaker requirement, and it is checked first. A non-elevated run
  cannot write the shared directory but can usually read what a service already put
  there, and `ForLocalhost` uses it — otherwise that developer gets a second
  certificate and a second browser warning while a perfectly good one sits unread.
  `DevelopmentCertificate.ResolvedPath()` reports which file is actually in play.

**The Unix paths are spelled out rather than taken from the framework.**
`Environment.SpecialFolder.CommonApplicationData` is `C:\ProgramData` on Windows —
exactly right — and `/usr/share` on macOS and Linux, which belongs to the operating
system's own packaging. A root daemon would *succeed* in writing there, which is the
worst of the three outcomes because it is the one nobody notices.

**Not in the application's own directory**, which is where the first version put it and
is wrong twice: a rebuild wipes `bin/`, so a developer got a new certificate — and a
fresh browser warning — after every build; and a Windows service under
`C:\Program Files` cannot write next to its own executable at all.

**Reuse is the point.** A browser's "proceed anyway" exception is pinned to the public
key, so a fresh certificate per start means granting it again every time. Two separate
process starts were verified to serve a byte-identical certificate.

#### Why automatic is safe here and nowhere else

The fallback applies **only when every bound endpoint is loopback**. Such a server
cannot be reached from the network, so the only client it can ever have is on this
machine and a self-signed certificate is the only sensible answer. Bind anything else
with no certificate configured and the server still refuses to start — a deployment
whose certificate path is misspelled must not quietly serve one that every client
rejects, because the symptom then points at the client.

`0.0.0.0` and `[::]` are **not** loopback, which is the case that matters: they
*include* loopback, so a check phrased as "can this be reached from localhost" would
answer yes for a wide-open server.

#### Making the browser stop warning

```csharp
DevelopmentCertificate.Trust(certificate);     // Windows and macOS, no elevation
```

The same thing `dotnet dev-certs https --trust` does, by the same means on each
platform:

| | Store written | How | Reversed by |
|---|---|---|---|
| Windows | `CurrentUser\Root` | `X509Store` | `Untrust`, or `certmgr.msc` → Trusted Root Certification Authorities |
| macOS | the user trust domain | `security add-trusted-cert -r trustRoot -p ssl -p basic` | `Untrust`, or Keychain Access → login → Certificates |
| Linux | — | returns `false` | — |

Both platforms write a **per-account** store, which is the property that makes them
equivalent: the machine-wide ones (`LocalMachine\Root`,
`/Library/Keychains/System.keychain`) change what every account trusts and need an
administrator. macOS asks for the login password in a GUI dialog, so a launchd daemon or
an ssh session has it refused — the call returns `false` and logs why, which is not a
reason to fail a start.

**Linux has nothing to call**, and that is the platform rather than an omission: trust
there is per-tool. `update-ca-certificates` covers OpenSSL and curl, Firefox and Chrome
each keep their own NSS database, and no single action covers them.

On macOS it is a subprocess because there is no alternative: trust settings live behind
`SecTrustSettingsSetTrustSettings`, a CoreFoundation C API, and .NET's `X509Store` for
`CurrentUser\Root` is **read-only** on macOS — adding to it throws rather than trusting
anything.

It is a **separate, explicit call and never automatic**: adding a root certificate
changes what that account trusts from then on, for every program on the machine — not a
decision a library should make because a server happened to start.

In `Sample.Service` it is behind `SAMPLE_TRUST_CERT=1`.

Verified with full chain validation: `curl --cacert <the certificate> https://localhost:…`
returns 200, so once trusted a browser accepts it by hostname.

### Serving both schemes for real

By default the plaintext side never returns a body — every request is answered with a
`308`. Set `RedirectPlaintext = false` (or `HTTPS_REDIRECT=false`) and `http://` and
`https://` both serve the same content, each request reporting its own `IsSecure`:

```csharp
new HttpsRedirectMiddleware(new HttpsRedirectOptions
{
    RedirectPlaintext = false,   // http:// serves content instead of a 308
    HstsMaxAgeSeconds = 0,       // required — see below
})
```

That is a legitimate deployment, not a lapse: an appliance or desktop service on a LAN
whose clients cannot be made to trust a certificate, a health check that has to work
before TLS is configured, machine callers on a private network. What makes it a lapse
is doing it with something worth stealing on the connection.

**HSTS and serving plaintext are refused together, at startup.** HSTS tells a browser
never to use plaintext for this host again, so the two combined give an HTTP endpoint
that works for `curl` and for anything that has not yet seen an HTTPS response, and is
*permanently* dead for every browser that has — at whatever moment that happened to be,
with nothing logged, and undoable only by serving `max-age=0` over working HTTPS.
`Validate()` names the pair and the two ways out.

Combined with `net.tls`'s `AllowPlaintext`, one socket then answers both schemes with
real content:

| | `RedirectPlaintext` | `AllowPlaintext` | Result |
|---|---|---|---|
| HTTPS only, HTTP redirects | `true` | `false` | two ports; `http://` → 308 |
| Both schemes, two ports | `false` | `false` | `http://` and `https://` both serve |
| Both schemes, ONE port | `false` | `true` | one socket, first byte decides, both serve |
| One port, cleartext says go away | `true` | `true` | one socket; `http://` → 308 |

### `net.tls` works for WebSockets without knowing they exist

`wss://` needed no change to `Hkm.Plugin.WebSocket`, and that is the plugin split
paying for itself. The TLS layer is a decorator over `IConnectionHandler` — the same
interface the HTTP plugin implements — so it hands the protocol above it a connection
that behaves exactly like a plain socket and happens to decrypt. Everything above the
TLS layer is unchanged, including the frame codec.

The one thing a protocol *does* need to know is whether its connection is encrypted,
and that is `ISecureConnection` in the **transport** contract rather than in the TLS
plugin — a one-property interface that mentions no TLS type. The HTTP plugin tests
`connection is ISecureConnection` to answer `IsSecure`, which is why `http.protocol`
still requires only `net.transport` and a deployment with no TLS loads no TLS code.

---

## Composing them

The host is the only place the wiring lives. `samples/Sample.WebSite/Program.cs` is
the full version; this is the shape:

```csharp
var pipeline = new HttpPipelineBuilder()
    .Use(new CompressionMiddleware())                    // Order  8 — outermost
    .Use(new WebSocketMiddleware("/ws", OnSocketAsync))  // Order 15
    .Use(new RoutingMiddleware(routes.Build()))          // Order 20 — terminal on a match
    .Use(new StaticFileMiddleware(staticOptions))        // Order 30
    .Build();

await using var server = TransportFactory.Create(new TransportOptions().ListenLocalhost(8080));
await server.StartAsync(new Http1ConnectionHandler(pipeline, logger: logger));
```

Registration order does not matter. Each middleware declares its own `Order`, and the
builder composes by that — so adding a plugin cannot silently land in the wrong place.

### `Order`: lower is further OUT

This is the one thing to get right, and it is counter-intuitive enough to have caused
a real bug during development. A lower `Order` runs **earlier on the way in** and
**later on the way back out**, because it is the outer layer of the onion. So a
middleware that *transforms a response* needs a **low** order even though its work
happens "after" the handler.

Compression was first written at `Order = 85`, reading "after the handler" as "a high
number". That put it inside `RoutingMiddleware`, which is terminal on a match and
never calls `next` — so it was never reached. No exception, no warning, every response
uncompressed, and the only requests it did touch were the ones that matched no route.

| Band | For | Note |
|---|---|---|
| 1–9 | whole-response concerns — compression, security headers | Must wrap everything, including a 404 from the end of the pipeline |
| 10–19 | security — auth, WebSocket upgrade, CORS | Before routing, so a refusal does not reveal whether the route exists |
| 20–39 | routing and content — router, static files | Usually **terminal** on a match |
| 40–59 | features reached after routing — the action bridge, a proxy | |
| 80–99 | innermost | Rarely right: runs only when nothing claimed the request |

---

## The security decisions, in one place

Each of these is a default somebody has to live with, so each is stated rather than
left to be discovered.

**The transport binds loopback, not `0.0.0.0`.** A server whose out-of-the-box bind is
every interface is reachable from the network the moment somebody runs it to try it
out. `ListenAnyIp(port)` is one line and is then a decision.

**Request smuggling is refused, not resolved.** `Content-Length` together with
`Transfer-Encoding`, two `Host` headers, a space before a header's colon, an obs-fold
continuation line — all 400. Each is a case where two parsers disagree about where a
request ends, and picking a side is what makes the disagreement exploitable.

**Paths are decoded and *then* validated.** `/static/..%2F..%2Fetc%2Fpasswd` contains
no `..` as sent and decodes to one. A server that checks the raw target and decodes
afterwards has a traversal hole that reads like correct code. There are three
independent checks — the parser, the `{x:path}` route type, and the static middleware's
root containment — because every real traversal bug in a web server has been one layer
being certain another had already checked.

**Static containment compares the separator too.** Checking that a resolved path
starts with `/srv/www` also accepts `/srv/www-backup/secrets.env`.

**An unknown file extension is not served.** Without a `Content-Type` the browser
sniffs, and a stray `.bak`, `.sql` or `.pem` is handed over as whatever it looks like.
`ServeUnknownTypes` opts in.

**WebSocket origins are the server's job.** A WebSocket handshake is exempt from the
same-origin policy and carries cookies, so any page a logged-in user visits can open
an authenticated socket as them. There is no preflight and no browser-side refusal:
`WebSocketOptions.AllowedOrigins` is the only defence. It defaults to permissive
because a token-authenticated socket does not need it — **set it** for a cookie
-authenticated one.

**Templates escape by default.** `{{ x }}` escapes five characters; only the visually
distinct `{{{ x }}}` does not. A language whose short form is raw produces XSS whenever
anyone forgets. The honest limit: HTML escaping is not enough inside a `<script>`
block, a `style` attribute or an `href` — pass data to scripts as JSON in a `data-`
attribute.

**No exception text reaches a client.** A 500 carries a fixed sentence and the
correlation id; the detail goes to the log under the same id.

**Every limit in `HttpLimits` is a denial-of-service control**, not a tuning knob —
request line, header bytes, header count, body bytes, the header-block deadline
(the slow-loris defence), and requests per connection.

**TLS versions are named, not inherited from the machine.** `SslProtocols.None` means
"whatever this operating system's policy allows", which is a different answer on every
machine the service is deployed to — including ones whose policy still permits TLS 1.0.
The default is TLS 1.2 and 1.3; 1.0 and 1.1 are deprecated by RFC 8996 and are not
configurable.

**A self-signed certificate is generated automatically for a LOOPBACK-ONLY bind, and
never for any other.** A server reachable only from this machine has no client it
could mislead, so HTTPS on localhost needs no setup. Bind anything else with no
certificate configured and startup fails: a production deployment whose certificate
path is misspelled must not quietly serve one every client rejects, because the
symptom then points at the client. `TLS_DEV_CERT=true` asks for one explicitly.

**Renegotiation is off.** A client-initiated renegotiation mid-connection is the
CVE-2009-3555 shape and, on a server that has already read a request line, lets the
client change identity under a request authorized as somebody else. TLS 1.3 removed
it; this closes it on 1.2.

**SNI is not an authorization input.** It is sent in the clear and unauthenticated, so
it selects which certificate to offer and nothing else. What *is* trustworthy is that
the client accepted the certificate it was offered.

**A client certificate proves a key, not an identity.** A completed mutual handshake
proves the client holds the private key for the certificate it sent. Whether that
certificate names anyone this application should trust is a separate decision, and
with no `ClientCertificateValidator` it is made by the machine's trust store — which
for a private CA means rejecting all of them until that CA is installed machine-wide.
Pinning the issuer in a validator is narrower.

**`AllowPlaintext` is off by default, and the default is the security-relevant one.**
With it on, one port answers both `http://` and `https://` — useful for an appliance
on a port somebody else chose, and also a downgrade the client performs unilaterally.
Anything protected by "it arrived over HTTPS" is then protected only as long as every
client chooses HTTPS. Pair it with `http.https_redirect`, so the cleartext side only
ever says go away.

**`IsSecure` is asked of the connection, not of a startup flag.** With sniffing on,
one handler serves both schemes, so the answer differs per connection. A handler that
answered from a constructor flag would tell a plaintext client its connection was
encrypted — which is what marks a session cookie `Secure` while it travels in clear
text.

**`X-Forwarded-Proto` is ignored unless explicitly trusted, and then the LAST value
wins.** The header accumulates left to right across proxies, so the rightmost entry is
the one added by the hop closest to this server and the only one the trust covers.
Reading the first takes whatever the original client sent. On a publicly reachable
socket, trusting it at all lets any client be treated as encrypted.

**Serving plaintext content is opt-in, and cannot be combined with HSTS.** The
default answers `http://` with a redirect; `RedirectPlaintext = false` serves it
instead, and the options refuse that together with a non-zero HSTS max-age because the
pair breaks quietly and differently per client.

**HSTS is off by default, and is not sent over plaintext, for a bare IP, or for a
single-label host.** It is the one response header a client is *required* to remember
after the response is gone: once sent, a browser will not reach the host over
plaintext for the whole max-age, and it cannot be retracted except by serving
`max-age=0` over a *working* HTTPS connection. A certificate that then expires makes
the site unreachable rather than insecure — "proceed anyway" is not offered for an
HSTS host. Ship a small max-age, confirm, then raise it.

**The service runs as `LocalSystem` by default, which is more privilege than a web
server needs.** It is the default because it is the only account that works with no
further setup, and failing the first install for everyone is worse. Prefer a virtual
account — `"NT SERVICE\\<ServiceName>"` with a null password — which has no password
to rotate and no rights elsewhere; it then needs read access to the certificate's
private key and write access to the log directory, and will not have either by
default.

**Every path in the registered service image path is quoted**, including when it has
no space in it today. An unquoted service path is the finding every Windows audit
reports: it lets anything that can write `C:\Program.exe` be started as the service's
account.

**The service's account password is never read from configuration.** Windows stores it
under LSA at install time, so a deployment needs it for one command and not for every
start. Reading it from an environment variable would make every start of the process
carry it, where a crash dump or a diagnostics endpoint can reach it.

**Failure actions are restart, restart, then nothing.** Windows repeats the *last*
action for every failure after the third, so three restarts means restarting forever —
which turns a service that cannot bind its port into a crash loop that buries the
first failure. Ending the list with `SC_ACTION_NONE` makes it give up and stay down,
where a monitor will notice.

---

## Running and testing

```bash
dotnet run --project samples/Sample.WebSite     # the composed server, port 18090
dotnet run --project samples/Sample.WebServer   # transport + HTTP only, port 18080
dotnet run --project samples/Sample.Service     # HTTP + HTTPS + the service verbs
dotnet run --project tests/Server.Tests         # 157 tests, exits non-zero on failure
```

`Sample.Service` is also the service-installation surface:

```
Sample.Service install      register it with the OS (Windows service / launchd job)
Sample.Service start        start it and wait until it reports running
Sample.Service status       exit 0 running, 1 not installed, 3 otherwise
Sample.Service stop
Sample.Service uninstall
Sample.Service              serve in the foreground (the default, and what the OS runs)

SAMPLE_SINGLE_PORT=1    Sample.Service   http:// and https:// on ONE port
SAMPLE_HTTPS_REDIRECT=1 Sample.Service   answer plaintext with a 308 instead of content
SAMPLE_TRUST_CERT=1     Sample.Service   trust the localhost certificate
```

The sample serves **both schemes with real content by default**, which is the reverse
of the plugin's own default — the plugin ships with the safer posture, and the sample
exists to show both working.

`status`, `help` and `run` work everywhere. Composition happens only for `run`, so
`install` does not load a certificate and `status` does not bind the ports of the
service it is asking about.

### Installing as a service: the same verbs, two service managers

| | Windows | macOS |
|---|---|---|
| Registered as | a service with the Service Control Manager | a launchd job |
| Written to | the SCM database (`CreateServiceW`) | `/Library/LaunchDaemons/<name>.plist` as root, else `~/Library/LaunchAgents/<name>.plist` |
| Starts at | boot (delayed by default) | boot for a daemon, login for an agent |
| Restart on crash | failure actions: restart, restart, then stop | `KeepAlive = { SuccessfulExit: false }` |
| Drain budget | the SCM wait hint | `ExitTimeOut` |
| Needs elevation | yes, for every verb but `status` | only for a boot-time daemon |
| "Stopped" means | the SCM says stopped | the plist exists and the job is not in the domain |

**Daemon or agent is decided by who is running, not by an option.** Under `sudo` it
installs a LaunchDaemon that starts at boot before anyone logs in, which is what a
server wants; as an ordinary user it installs a LaunchAgent that starts at login and
needs no password — so `install` works on a developer's Mac without one. The privileged
install is the one that produces the privileged result, and the output says which it
did.

**`KeepAlive` is `SuccessfulExit = false`, not `true`.** A bare `KeepAlive` restarts
after the clean exit a drain produces, so every deliberate `stop` is undone and the job
cannot be stopped without being unloaded. Restarting only on an *unsuccessful* exit is
the same rule the Windows failure actions implement.

**`stop` boots the job out of the domain** rather than killing the process. Killing it
leaves the job loaded, so `KeepAlive` restarts it immediately — the mechanism that keeps
it up makes `stop` look broken.

**A reinstall unloads first.** launchd parses the plist at bootstrap and keeps the job
in memory, so overwriting the file under a loaded job changes nothing until the next
reboot — a deployment that did not deploy.

**macOS needs no equivalent of the Windows dispatcher.** A Windows service must connect
back to the SCM within 30 seconds and keep reporting its state; launchd just `execve`s
the program and signals it. So a launchd job *is* the foreground path — `run` already
stops cleanly on SIGTERM, and `ExitTimeOut` is the same promise the wait hint makes.

Three option fields have no launchd counterpart, and `install` prints that it is
ignoring them rather than letting them look effective: `DelayedAutoStart` (launchd has
no delayed start), `Dependencies` (launchd does not order jobs), and `Password`. An
`Account` containing a backslash — `NT AUTHORITY\NetworkService` — is recognised as a
Windows name and never written as a Unix `UserName`.

On any other platform the five install verbs print what to write instead — the `run`
verb is already a correct systemd service — and exit 1.

`tests/Server.Tests` drives a real server over a real socket on an OS-chosen port.
That is deliberate: every integration bug found while building this was invisible to a
unit test — a body reader that never reported completion, a keep-alive promise broken
on the thousandth request, a close frame discarded by an abort. All three are about
what one end does when the other does something at a particular moment, and a mock
does whatever the test author expected.

See `docs/SERVER-benchmarks.md` for measured throughput and memory, including a
same-machine comparison against nginx.

### What is verified, and what is not

The honest split, because one half of the service plugin cannot be exercised here.

**Verified by running it**, on macOS, against a real socket with a real handshake:
HTTPS end to end with no configuration at all on a loopback bind, the localhost
certificate being created once and reused byte-identically across restarts (verified
with `openssl s_client`) and validating by hostname under full chain verification,
both schemes serving real content on two ports and on one, the
redirect mode, HSTS and its four suppression cases, the plaintext 308, TLS
keep-alive, a 1.4 MB body byte-exact over TLS, SNI capture and per-host certificate
selection, both schemes on one port, a refused handshake that leaves the listener up,
the handshake timeout, the full component lifecycle, the `status`, `help` and `run`
verbs with their exit codes, and graceful shutdown on SIGINT, SIGTERM and SIGHUP.

For the launchd side: the generated property list is handed to **`plutil -lint`** —
Apple's own parser, so a malformed plist cannot reach a machine — and then read back
with `plutil -p`, so every assertion is about a value launchd will see rather than text
that happens to contain it. The `launchctl print` parsing is tested against that
command's real nested output.

**Not verified, in three pieces.**

1. *The Windows Service Control Manager hand-off* —
   `StartServiceCtrlDispatcherW`, `SetServiceStatus`, `CreateServiceW`,
   `ChangeServiceConfig2W`, `RegisterEventSourceW` and the registry calls. They compile
   on every platform and can only run on Windows, from a process the SCM started or an
   elevated one. The signatures are from the documented ABI and the structure layouts
   are explicit. The first install on a Windows machine is the step that has not
   happened.

2. *Installing a trust setting* — `Trust` and `Untrust` on both platforms. Each
   **changes what the account trusts for every program on the machine**, and on macOS
   each asks for the login password in a dialog a test suite has nobody to answer. The
   read-only half, `IsTrusted`, is exercised: it reports a freshly generated certificate
   as untrusted, which on macOS is `security verify-cert` evaluating the chain through
   the same Security framework a browser uses. A suite that could grant trust to a
   certificate it had just generated would be a worse thing to own than an untested
   branch.

3. *`launchctl bootstrap`, `bootout`, `kickstart` and `enable`* — reachable on the
   machine this was built on and deliberately not run, because each registers something
   that outlives the test process: a job that starts again at the next login. The plist
   that drives them is verified as above; the `install` that loads it is not.

Also absent, and deliberately: **no systemd unit generator** (the `run` verb is a
correct systemd service, but writing the unit file is left to a deployment), **no ACME
client** — the HTTP-01 challenge path is exempt from the redirect so an external client
can answer it — **no HTTP/2 or HTTP/3**, and no OCSP stapling.
