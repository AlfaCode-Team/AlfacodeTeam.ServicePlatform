using System.Security.Cryptography.X509Certificates;
using AlfacodeTeam.ServicePlatform.Ports;
using Hkm.Plugin.Compression;
using Hkm.Plugin.Http;
using Hkm.Plugin.Http.Api.Contracts;
using Hkm.Plugin.Http.Protocol;
using Hkm.Plugin.HttpRouting;
using Hkm.Plugin.HttpsRedirect;
using Hkm.Plugin.HttpsRedirect.Api.Contracts;
using Hkm.Plugin.Json;
using Hkm.Plugin.ServiceHost;
using Hkm.Plugin.ServiceHost.Api.Contracts;
using Hkm.Plugin.StaticFiles;
using Hkm.Plugin.StaticFiles.Api.Contracts;
using Hkm.Plugin.Tls;
using Hkm.Plugin.Tls.Api.Contracts;
using Hkm.Plugin.Transport;
using Hkm.Plugin.Transport.Api.Contracts;
using Sample.Service;

// ─────────────────────────────────────────────────────────────────────────────
// A server that installs itself as a Windows service and serves HTTP and HTTPS.
//
//   Sample.Service install      register it with the Service Control Manager
//   Sample.Service start        start it
//   Sample.Service status       what the SCM says it is doing
//   Sample.Service stop
//   Sample.Service uninstall
//   Sample.Service             (or "run") serve in the foreground
//
// install/uninstall/start/stop need an elevated prompt and are Windows-only; "run"
// and "status" work everywhere, and "run" stops cleanly on Ctrl+C, SIGTERM and
// SIGHUP — so the same executable is a systemd or launchd daemon as well.
// ─────────────────────────────────────────────────────────────────────────────

var contentRoot = AppContext.BaseDirectory;

var httpPort = Port("SAMPLE_HTTP_PORT", 18080);
var httpsPort = Port("SAMPLE_HTTPS_PORT", 18443);

// ONE PORT FOR BOTH SCHEMES, decided by the first byte the client sends. Off by
// default: it is a real capability for an appliance on a port somebody else chose,
// and it is also a downgrade the client performs unilaterally. See
// TlsOptions.AllowPlaintext.
var singlePort = Environment.GetEnvironmentVariable("SAMPLE_SINGLE_PORT") == "1";

// BOTH SCHEMES SERVE REAL CONTENT BY DEFAULT IN THIS SAMPLE. The plugin's own default
// is the other way round — plaintext gets a 308 — because that is the right posture
// for anything carrying a session. Here the point is to show both working, so
// SAMPLE_HTTPS_REDIRECT=1 is what turns the redirect on.
var redirectPlaintext = Environment.GetEnvironmentVariable("SAMPLE_HTTPS_REDIRECT") == "1";

var options = new ServiceHostOptions
{
    Name = Environment.GetEnvironmentVariable("SAMPLE_SERVICE_NAME") ?? "hkm-sample",
    DisplayName = "HKM Sample Server",
    Description = "A sample HTTP and HTTPS server built from the hkm server plugins. "
        + "Serves a page, a static file and a JSON endpoint that reports the connection's TLS facts.",

    // ABSOLUTE, because a Windows service's working directory is C:\Windows\System32
    // and a relative path would write there or fail on permissions.
    LogDirectory = Environment.GetEnvironmentVariable("SAMPLE_LOG_DIR") ?? contentRoot,

    // Longer than the transport's own 10-second drain, so the transport finishes
    // first and the deadline reported to the SCM is never the tighter of the two.
    StopTimeout = TimeSpan.FromSeconds(20),
};

var logger = ServiceHost.CreateLogger(options, minimum: LogLevel.Info);

// A LIST OF WHAT TO DISPOSE AFTER THE HOST RETURNS. The certificate holds an
// unmanaged key handle and the transports hold sockets; both must outlive the
// serving and not outlive the process.
var owned = new List<IAsyncDisposable>();
X509Certificate2? certificate = null;

try
{
    // EVERYTHING BELOW RUNS ONLY FOR "run", because it is passed as a FACTORY. Built
    // eagerly instead — which is how this sample was first written — "install"
    // generated a development certificate it would never use, "status" bound the
    // ports of the service it was asking about, and both printed a listening banner
    // before doing their actual job. Found by running the verbs.
    return await ServiceCommandLine.RunAsync(args, options, BuildComponents, logger);
}
finally
{
    // AFTER THE HOST RETURNS, so the components' own stop records are written before
    // the sinks close. A logger disposed first swallows the shutdown.
    foreach (var resource in owned)
    {
        await resource.DisposeAsync();
    }

    certificate?.Dispose();

    if (logger is IDisposable closeable)
    {
        closeable.Dispose();
    }
}

IReadOnlyList<IHostedComponent> BuildComponents()
{
    // ── The certificate ───────────────────────────────────────────────────────
    //
    // NO CONFIGURATION NEEDED FOR LOCALHOST. DevelopmentCertificate.ForLocalhost()
    // creates a self-signed certificate for localhost, 127.0.0.1 and ::1 the first
    // time, keeps it in a stable per-machine directory, reuses it on every later
    // start, and replaces it a month before it expires.
    //
    // IT IS NOT IN THIS APPLICATION'S OWN DIRECTORY, which is where the first version
    // put it and is wrong twice: a rebuild wipes bin/, so a developer got a new
    // certificate — and a fresh browser warning — after every build; and a Windows
    // service under C:\Program Files cannot write next to its own executable at all.
    var certificatePath = Environment.GetEnvironmentVariable("SAMPLE_CERT_PATH");
    var certificatePassword = Environment.GetEnvironmentVariable("SAMPLE_CERT_PASSWORD");

    certificate = certificatePath is { Length: > 0 }
        ? Certificates.FromPfxFile(certificatePath, certificatePassword)
        : DevelopmentCertificate.ForLocalhost(logger: logger);

    // TRUSTING IT IS A SEPARATE, EXPLICIT STEP. Installing a root certificate changes
    // what this account trusts from then on, for every program on the machine — so it
    // happens when somebody asks, not because a server started. This is the same thing
    // `dotnet dev-certs https --trust` does: the Windows root store, or the macOS user
    // trust domain, which is also why macOS asks for the login password.
    if (certificatePath is null or { Length: 0 }
        && Environment.GetEnvironmentVariable("SAMPLE_TRUST_CERT") == "1")
    {
        DevelopmentCertificate.Trust(certificate, logger);
    }

    var tls = new TlsOptions
    {
        Certificate = certificate,
        AllowPlaintext = singlePort,
    };

    // ── The pipeline ──────────────────────────────────────────────────────────
    //
    // ONE PIPELINE SERVES BOTH SCHEMES. The redirect middleware is what makes them
    // behave differently: on a plaintext connection it answers 308 and never calls
    // the rest of the chain, and on an encrypted one it adds HSTS and gets out of
    // the way. Nothing downstream knows which it is on.
    var json = JsonFactory.From(AlfacodeTeam.ServicePlatform.Config.ConfigRepository.Empty);
    var routes = new RouteBuilder();

    routes.Get("/", async context =>
    {
        var tlsInfo = context.Connection.Tls();

        var html = $"""
            <!doctype html>
            <meta charset="utf-8">
            <title>hkm sample service</title>
            <h1>Running as a service</h1>
            <p>scheme: <b>{(context.Request.IsSecure ? "https" : "http")}</b></p>
            <p>tls: <b>{(tlsInfo is null ? "none" : tlsInfo.Protocol.ToString())}</b></p>
            <p><a href="/tls">/tls</a> &middot; <a href="/assets/sample.txt">/assets/sample.txt</a></p>
            """;

        var bytes = System.Text.Encoding.UTF8.GetBytes(html);
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength = bytes.Length;
        await context.Response.WriteAsync(bytes, context.RequestAborted);
        await context.Response.CompleteAsync(context.RequestAborted);
    }, name: "home");

    // What the handshake actually established, read off the connection. This is the
    // whole public surface of the TLS plugin from a handler's point of view: one
    // extension method, and null when the connection is not encrypted.
    routes.Get("/tls", async context =>
    {
        var info = context.Connection.Tls();

        var body = json.SerializeToUtf8(new
        {
            isSecure = context.Request.IsSecure,
            protocol = info?.Protocol.ToString(),
            cipherSuite = info?.CipherSuite.ToString(),
            serverName = info?.ServerName,
            applicationProtocol = info?.ApplicationProtocol,
            clientCertificate = info?.ClientCertificate?.Subject,
            mutuallyAuthenticated = info?.IsMutuallyAuthenticated ?? false,
        });

        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = body.Length;
        await context.Response.WriteAsync(body, context.RequestAborted);
        await context.Response.CompleteAsync(context.RequestAborted);
    }, name: "tls");

    var pipeline = new HttpPipelineBuilder()
        .Use(new HttpsRedirectMiddleware(new HttpsRedirectOptions
        {
            RedirectPlaintext = redirectPlaintext,
            HttpsPort = singlePort ? httpPort : httpsPort,

            // HSTS ONLY WHEN REDIRECTING, and the options refuse the other pairing
            // outright. Telling a browser never to use plaintext for this host while
            // also serving plaintext gives an HTTP endpoint that works for curl and is
            // permanently dead for any browser that has seen one HTTPS response.
            //
            // 300 SECONDS, NOT A YEAR, when it is on: HSTS is the one header a client
            // is required to remember after the response is gone, and it cannot be
            // retracted except over working HTTPS. Five minutes is the value to ship
            // with; raise it once nothing has broken.
            HstsMaxAgeSeconds = redirectPlaintext ? 300 : 0,
        }))
        .Use(new CompressionMiddleware())
        .Use(new RoutingMiddleware(routes.Build()))
        .Use(new StaticFileMiddleware(new StaticFileOptions
        {
            RootPath = Path.Combine(contentRoot, "wwwroot"),
            RequestPrefix = "/assets",
        }))
        .Build();

    var limits = new HttpLimits();

    // ── The listeners ─────────────────────────────────────────────────────────
    var components = new List<IHostedComponent>();

    if (singlePort)
    {
        // ONE TRANSPORT, and the TLS layer decides per connection. The HTTP handler
        // underneath is the same object either way; it reads whether the connection
        // is encrypted from the connection, not from a flag set at startup.
        components.Add(new TransportComponent(
            "http+https",
            TransportFactory.Create(new TransportOptions().ListenLocalhost(httpPort), logger),
            TlsFactory.Wrap(new Http1ConnectionHandler(pipeline, limits, logger), tls, logger),
            logger));
    }
    else
    {
        components.Add(new TransportComponent(
            "http",
            TransportFactory.Create(new TransportOptions().ListenLocalhost(httpPort), logger),
            new Http1ConnectionHandler(pipeline, limits, logger),
            logger));

        components.Add(new TransportComponent(
            "https",
            TransportFactory.Create(new TransportOptions().ListenLocalhost(httpsPort), logger),
            TlsFactory.Wrap(new Http1ConnectionHandler(pipeline, limits, logger), tls, logger),
            logger));
    }

    if (Environment.GetEnvironmentVariable("SAMPLE_QUIET") != "1")
    {
        var plain = redirectPlaintext ? "redirects to https" : "serves";

        Console.WriteLine(singlePort
            ? $"listening on ONE port {httpPort}: http:// ({plain}) and https:// both answer there"
            : $"listening on http://127.0.0.1:{httpPort} ({plain}) and https://127.0.0.1:{httpsPort} (serves)");

        Console.WriteLine("  /                 a page, reporting its own scheme");
        Console.WriteLine("  /tls              what the handshake established, as JSON");
        Console.WriteLine("  /assets/...       a static file");
        Console.WriteLine();
        Console.WriteLine($"  curl -k https://127.0.0.1:{(singlePort ? httpPort : httpsPort)}/tls");
        Console.WriteLine($"  curl    http://127.0.0.1:{httpPort}/tls");
        Console.WriteLine();
        Console.WriteLine("  SAMPLE_HTTPS_REDIRECT=1   answer plaintext with a 308 instead of content");
        Console.WriteLine("  SAMPLE_SINGLE_PORT=1      serve both schemes on one port");

        if (certificatePath is null or { Length: 0 })
        {
            var trustable = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

            Console.WriteLine("  SAMPLE_TRUST_CERT=1       trust the certificate"
                + (trustable ? " (stops the browser warning)" : " (Windows and macOS only)"));
            Console.WriteLine();

            // ResolvedPath, NOT DefaultPath: when a service already put a certificate in
            // the shared directory this run is using THAT one, and naming the per-user
            // path instead would send somebody to inspect a file that is not being served.
            Console.WriteLine($"  certificate: {DevelopmentCertificate.ResolvedPath()}");
        }
    }

    foreach (var component in components)
    {
        if (component is IAsyncDisposable disposable)
        {
            owned.Add(disposable);
        }
    }

    return components;
}

static int Port(string variable, int fallback) =>
    int.TryParse(Environment.GetEnvironmentVariable(variable), out var value) ? value : fallback;
