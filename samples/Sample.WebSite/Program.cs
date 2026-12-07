using System.Text.Json;
using Hkm.Plugin.Json;
using AlfacodeTeam.ServicePlatform.Ports;
using Hkm.Plugin.Compression;
using Hkm.Plugin.Http;
using Hkm.Plugin.Http.Api.Contracts;
using Hkm.Plugin.Http.Protocol;
using Hkm.Plugin.HttpRouting;
using Hkm.Plugin.HttpRouting.Api.Contracts;
using Hkm.Plugin.StaticFiles;
using Hkm.Plugin.StaticFiles.Api.Contracts;
using Hkm.Plugin.Templates;
using Hkm.Plugin.Templates.Api.Contracts;
using Hkm.Plugin.Transport;
using Hkm.Plugin.Transport.Api.Contracts;
using Hkm.Plugin.WebSocket;
using Hkm.Plugin.WebSocket.Api.Contracts;
using Sample.WebSite;

// ─────────────────────────────────────────────────────────────────────────────
// Every plugin, composed. This file is the whole wiring surface: each plugin is
// one capability, and dropping one from the csproj drops that capability and
// nothing else.
//
// The pipeline order is the plugins' own declared Order values, not this list.
// See IHttpMiddleware.Order — a plugin states where it belongs rather than the
// host having to know, so adding one cannot silently land in the wrong place.
// ─────────────────────────────────────────────────────────────────────────────

var quiet = Environment.GetEnvironmentVariable("SAMPLE_QUIET") == "1";
var logger = new ConsoleLogger(quiet ? LogLevel.Warning : LogLevel.Info);
var port = int.TryParse(Environment.GetEnvironmentVariable("SAMPLE_PORT"), out var configured) ? configured : 18090;

var contentRoot = AppContext.BaseDirectory;

var templateOptions = new TemplateOptions { Cache = quiet };

// A CASCADE: the first path that has the file wins. One entry here, but the
// mechanism is what lets a deployment override one of a plugin's templates by
// putting a file of the same name in an earlier directory — without forking it.
templateOptions.SearchPaths.Add(Path.Combine(contentRoot, "views"));

var templates = new TemplateRenderer(templateOptions);

var json = JsonFactory.From(AlfacodeTeam.ServicePlatform.Config.ConfigRepository.Empty);

var posts = new[]
{
    new { slug = "pipes-not-streams", title = "Why the transport hands out pipes", date = "2026-10-28" },
    new { slug = "one-plugin-one-thing", title = "One plugin, one thing", date = "2026-10-29" },
    new { slug = "escaping-by-default", title = "Escaping by default", date = "2026-10-30" },
};

// ── Routes ───────────────────────────────────────────────────────────────────

var routes = new RouteBuilder();

routes.Get("/", async context =>
{
    var html = await templates.RenderAsync("home", new Dictionary<string, object?>
    {
        ["title"] = "hkm server",
        ["heading"] = "A server built from plugins",
        ["intro"] = "Transport, HTTP, routing, static files, compression, WebSockets, JSON and templates — each its own plugin.",
        ["posts"] = posts,

        // Reflected straight from the query string ON PURPOSE: it is how the escaping
        // is demonstrated. Try /?echo=<script>alert(1)</script> — the tags come back
        // as text because {{ }} escapes, which is the default.
        ["echo"] = context.Request.Query.GetValueOrDefault("echo", "(nothing — add ?echo=...)"),
    }, context.RequestAborted);

    await Html(context, html);
}, name: "home");

routes.Get("/posts/{slug:slug}", async context =>
{
    var slug = context.RouteValue("slug");
    var post = posts.FirstOrDefault(p => p.slug == slug);

    if (post is null)
    {
        context.Response.StatusCode = 404;
        await Html(context, await templates.RenderAsync("home", new Dictionary<string, object?>
        {
            ["title"] = "Not found",
            ["heading"] = "No such post",
            ["intro"] = $"Nothing is published at /posts/{slug}.",
            ["posts"] = posts,
            ["echo"] = string.Empty,
        }, context.RequestAborted));
        return;
    }

    await Html(context, await templates.RenderAsync("post", new Dictionary<string, object?>
    {
        ["title"] = post.title,
        ["post"] = new Dictionary<string, object?>
        {
            ["title"] = post.title,
            ["date"] = post.date,

            // {{{ }}} in post.html, so this markup is NOT escaped. That is the one
            // place in the sample where raw output is used, and it is trusted content
            // written by the application rather than anything from a request.
            ["body"] = "<p>The body is rendered with <code>{{{ }}}</code>, which does not escape — "
                + "so it must only ever carry markup the application itself produced.</p>",
        },
    }, context.RequestAborted));
}, name: "post.show");

// A JSON endpoint, to show the codec on the response path.
routes.Get("/api/posts", async context =>
{
    var body = json.SerializeToUtf8(posts);
    context.Response.ContentType = "application/json; charset=utf-8";
    context.Response.ContentLength = body.Length;
    await context.Response.WriteAsync(body, context.RequestAborted);
    await context.Response.CompleteAsync(context.RequestAborted);
}, name: "api.posts");

// A JSON endpoint that reads a body, to show it on the request path.
//
// THE ERROR CASES ARE HANDLED HERE, by the handler, and that is where they belong
// when a route dispatches directly. The Hkm.Plugin.HttpActions bridge does this
// mapping for every action it dispatches — a route wired straight to a delegate,
// like this one, is outside that bridge and owns it. Without these three branches a
// malformed body reaches the connection handler as an unhandled exception and the
// client gets a 500 for its own typo.
routes.Post("/api/echo", async context =>
{
    Dictionary<string, JsonElement>? received;

    var contentType = context.Request.ContentType ?? string.Empty;

    if (!contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
    {
        await JsonError(context, 415, "request.unsupported_media_type", "This endpoint accepts application/json.");
        return;
    }

    try
    {
        received = await json.ReadAsync<Dictionary<string, JsonElement>>(
            context.Request.Body,
            maxBytes: 64 * 1024,
            context.RequestAborted);
    }
    catch (JsonTooLargeException)
    {
        await JsonError(context, 413, "request.body_too_large", "The request body is larger than this endpoint accepts.");
        return;
    }
    catch (JsonException)
    {
        // THE PARSER'S MESSAGE IS NOT ECHOED. It carries byte offsets and property
        // paths; one fixed sentence goes to the client and the detail stays in the log.
        await JsonError(context, 400, "request.malformed_json", "The request body is not valid JSON.");
        return;
    }

    var body = json.SerializeToUtf8(new { received = received?.Keys, count = received?.Count ?? 0 });
    context.Response.ContentType = "application/json; charset=utf-8";
    context.Response.ContentLength = body.Length;
    await context.Response.WriteAsync(body, context.RequestAborted);
    await context.Response.CompleteAsync(context.RequestAborted);
}, name: "api.echo");

// A big generated body, so compression has something to do.
routes.Get("/api/large", async context =>
{
    var rows = Enumerable.Range(1, 2000)
        .Select(i => new { id = i, name = $"row {i}", note = "repetitive text that compresses well" })
        .ToArray();

    var body = json.SerializeToUtf8(rows);
    context.Response.ContentType = "application/json; charset=utf-8";
    context.Response.ContentLength = body.Length;
    await context.Response.WriteAsync(body, context.RequestAborted);
    await context.Response.CompleteAsync(context.RequestAborted);
}, name: "api.large");

var table = routes.Build();

// ── The pipeline ─────────────────────────────────────────────────────────────

var pipeline = new HttpPipelineBuilder()
    .Use(new WebSocketMiddleware("/ws", EchoSocketAsync, new WebSocketOptions()))
    .Use(new CompressionMiddleware())
    .Use(new RoutingMiddleware(table))
    .Use(new StaticFileMiddleware(new StaticFileOptions
    {
        RootPath = Path.Combine(contentRoot, "wwwroot"),
        RequestPrefix = "/",
    }))
    .Build();

var transport = new TransportOptions().ListenLocalhost(port);

await using var server = TransportFactory.Create(transport, logger);
await server.StartAsync(new Http1ConnectionHandler(pipeline, logger: logger));

Console.WriteLine($"listening on http://127.0.0.1:{port}");
Console.WriteLine("  /                 a rendered page, through the template cascade");
Console.WriteLine("  /posts/{slug}     a typed route parameter");
Console.WriteLine("  /api/posts        JSON out");
Console.WriteLine("  /api/echo         JSON in  (POST)");
Console.WriteLine("  /api/large        a body worth compressing");
Console.WriteLine("  /assets/site.css  a static file, with an ETag");
Console.WriteLine("  /ws               a WebSocket that echoes");

var stopping = new TaskCompletionSource();

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.TrySetResult();
};

using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
    System.Runtime.InteropServices.PosixSignal.SIGTERM,
    signal =>
    {
        signal.Cancel = true;
        stopping.TrySetResult();
    });

await stopping.Task;
Console.WriteLine("draining");
await server.StopAsync();
Console.WriteLine("stopped");

// ── Helpers ──────────────────────────────────────────────────────────────────

async Task JsonError(IHttpContext context, int status, string code, string message)
{
    var body = json.SerializeToUtf8(new
    {
        error = new { code, message, requestId = context.CorrelationId },
    });

    context.Response.StatusCode = status;
    context.Response.ContentType = "application/json; charset=utf-8";
    context.Response.ContentLength = body.Length;
    await context.Response.WriteAsync(body, context.RequestAborted);
    await context.Response.CompleteAsync(context.RequestAborted);
}

static async Task Html(IHttpContext context, string html)
{
    var bytes = System.Text.Encoding.UTF8.GetBytes(html);
    context.Response.ContentType = "text/html; charset=utf-8";

    // A KNOWN LENGTH IS DECLARED. Chunked is the right default when the size is
    // unknown; here it is known, so the client gets a length and needs no decoder.
    context.Response.ContentLength = bytes.Length;
    await context.Response.WriteAsync(bytes, context.RequestAborted);
    await context.Response.CompleteAsync(context.RequestAborted);
}

static async Task EchoSocketAsync(IHttpContext context, IWebSocket socket)
{
    await socket.SendAsync("connected", context.RequestAborted);

    while (socket.IsOpen)
    {
        var message = await socket.ReceiveAsync(context.RequestAborted);

        if (message.Type == WebSocketMessageType.Close)
        {
            break;
        }

        if (message.Type == WebSocketMessageType.Text)
        {
            await socket.SendAsync("echo: " + message.Text, context.RequestAborted);
            continue;
        }

        await socket.SendAsync(message.Payload, context.RequestAborted);
    }
}
