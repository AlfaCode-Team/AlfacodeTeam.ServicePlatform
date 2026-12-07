using Hkm.Plugin.Http;
using Hkm.Plugin.Http.Api.Contracts;
using Hkm.Plugin.Http.Protocol;
using Hkm.Plugin.Transport;
using Hkm.Plugin.Transport.Api.Contracts;
using AlfacodeTeam.ServicePlatform.Ports;
using Sample.WebServer;

// A deliberately minimal host: the transport plugin accepting connections and the
// HTTP plugin speaking HTTP/1.1 on them, with one inline middleware. Everything
// else — routing, static files, WebSockets, compression — is a separate plugin, and
// this file is what a deployment that wants none of them looks like.
var logger = new ConsoleLogger(
    Environment.GetEnvironmentVariable("SAMPLE_QUIET") == "1" ? LogLevel.Warning : LogLevel.Info);
var options = new TransportOptions().ListenLocalhost(18080);

var pipeline = new HttpPipelineBuilder()
    .Use(20, async (context, next) =>
    {
        if (context.Request.Path == "/hello")
        {
            var body = System.Text.Encoding.UTF8.GetBytes(
                $"hello {context.Request.Query.GetValueOrDefault("name", "world")}\n");

            // CONTENT-LENGTH WHERE THE SIZE IS KNOWN. Chunked is the correct default
            // when it is not, but it costs a size line and a terminator per write and
            // forces the client to run a decoder — so a handler that knows the length
            // should say so.
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.ContentLength = body.Length;
            await context.Response.WriteAsync(body, context.RequestAborted);
            return;
        }

        if (context.Request.Path == "/echo" && context.Request.HasBody)
        {
            var body = await context.Request.ReadBodyAsStringAsync(cancellationToken: context.RequestAborted);
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync(body, context.RequestAborted);
            return;
        }

        await next(context);
    })
    .Build();

await using var server = TransportFactory.Create(options, logger);
await server.StartAsync(new Http1ConnectionHandler(pipeline, logger: logger));

Console.WriteLine($"listening on {string.Join(", ", server.BoundEndPoints)}");

// WAIT ON A SIGNAL, NOT ON STDIN. Console.ReadLine() returns immediately when stdin
// is redirected — which it is under a service manager, a container, or any script —
// so a server that waits on it starts, announces itself, and exits. SIGINT and
// SIGTERM are what actually stop a server, and handling SIGTERM is what makes the
// graceful drain in StopAsync run on a container stop instead of being skipped.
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
