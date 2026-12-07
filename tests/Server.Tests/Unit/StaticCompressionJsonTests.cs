using System.IO.Compression;
using Hkm.Plugin.Compression;
using Hkm.Plugin.Http;
using Hkm.Plugin.Http.Api.Contracts;
using Hkm.Plugin.Json;
using Hkm.Plugin.Json.Api.Contracts;
using Hkm.Plugin.StaticFiles;
using Hkm.Plugin.StaticFiles.Api.Contracts;
using KernelTests.Harness;

namespace ServerTests.Unit;

/// <summary>Static files, compression, and the JSON codec.</summary>
public static class StaticCompressionJsonTests
{
    private const string StaticArea = "Static files: caching, ranges and containment";
    private const string CompressionArea = "Compression: negotiation and ordering";
    private const string JsonArea = "JSON: limits and policy";

    public static void Register(TestRegistry r)
    {
        // ── Static files ─────────────────────────────────────────────────────

        r.AddAsync(StaticArea, "a file is served with an ETag, and revalidating is 304", async () =>
        {
            var root = Root(("hello.txt", "contents"));
            await using var server = await StaticServer(root);

            var first = await server.SendRawAsync("GET /hello.txt HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
            Assert.Contains(first, "200 OK");
            Assert.Contains(first, "contents");

            var etag = Header(first, "ETag");
            Assert.NotNull(etag);

            var second = await server.SendRawAsync(
                $"GET /hello.txt HTTP/1.1\r\nHost: x\r\nIf-None-Match: {etag}\r\nConnection: close\r\n\r\n");

            Assert.Contains(second, "304");

            // A 304 MUST CARRY NO BODY AND NO CONTENT-LENGTH. Either one
            // desynchronises a keep-alive connection.
            Assert.False(second.Contains("contents", StringComparison.Ordinal),
                "a 304 must not carry the body");
        });

        r.AddAsync(StaticArea, "a byte range returns 206 with Content-Range", async () =>
        {
            var root = Root(("data.txt", "0123456789"));
            await using var server = await StaticServer(root);

            var response = await server.SendRawAsync(
                "GET /data.txt HTTP/1.1\r\nHost: x\r\nRange: bytes=2-5\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "206");
            Assert.Contains(response, "Content-Range: bytes 2-5/10");
            Assert.Contains(response, "2345");
        });

        r.AddAsync(StaticArea, "a range past the end is 416, not a clamp", async () =>
        {
            // The client believes the file is larger than it is — usually a resumed
            // download of a file that changed. Returning different bytes than it asked
            // for would corrupt the file it is assembling.
            var root = Root(("data.txt", "0123456789"));
            await using var server = await StaticServer(root);

            var response = await server.SendRawAsync(
                "GET /data.txt HTTP/1.1\r\nHost: x\r\nRange: bytes=99-\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "416");
            Assert.Contains(response, "bytes */10");
        });

        r.AddAsync(StaticArea, "a suffix range returns the last N bytes, clamped", async () =>
        {
            var root = Root(("data.txt", "0123456789"));
            await using var server = await StaticServer(root);

            var response = await server.SendRawAsync(
                "GET /data.txt HTTP/1.1\r\nHost: x\r\nRange: bytes=-3\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "206");
            Assert.Contains(response, "789");
        });

        r.AddAsync(StaticArea, "multiple ranges are answered whole, not as multipart", async () =>
        {
            // A request for ten thousand one-byte ranges makes a multipart server build
            // ten thousand MIME parts — a real denial-of-service family in both Apache
            // and nginx. Ignoring the header is always permitted.
            var root = Root(("data.txt", "0123456789"));
            await using var server = await StaticServer(root);

            var response = await server.SendRawAsync(
                "GET /data.txt HTTP/1.1\r\nHost: x\r\nRange: bytes=0-1,4-5\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
            Assert.Contains(response, "0123456789");
        });

        r.AddAsync(StaticArea, "a file outside the root is unreachable, even via a sibling prefix", async () =>
        {
            var root = Root(("inside.txt", "fine"));

            // A directory that SHARES A PREFIX with the root. Comparing paths without
            // the separator would accept it: "/x/www" is a prefix of "/x/www-backup".
            var sibling = root + "-backup";
            Directory.CreateDirectory(sibling);
            await File.WriteAllTextAsync(Path.Combine(sibling, "secrets.txt"), "SECRET");

            await using var server = await StaticServer(root);

            var response = await server.SendRawAsync(
                "GET /../" + Path.GetFileName(sibling) + "/secrets.txt HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");

            Assert.False(response.Contains("SECRET", StringComparison.Ordinal),
                "a path outside the static root must never be served");
        });

        r.AddAsync(StaticArea, "an extension with no known content type is refused", async () =>
        {
            // An unknown extension served without a type is sniffed by the browser, so
            // a stray .bak or .pem is handed over as whatever it looks like.
            var root = Root(("database.bak", "BACKUP"));
            await using var server = await StaticServer(root);

            var response = await server.SendRawAsync("GET /database.bak HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "404");
            Assert.False(response.Contains("BACKUP", StringComparison.Ordinal));
        });

        r.AddAsync(StaticArea, "a pre-compressed sibling is served, with the same ETag and a Vary", async () =>
        {
            var root = Root(("app.js", new string('a', 2000)));
            await using (var gzip = new GZipStream(File.Create(Path.Combine(root, "app.js.gz")), CompressionLevel.Optimal))
            {
                await gzip.WriteAsync(System.Text.Encoding.UTF8.GetBytes(new string('a', 2000)));
            }

            await using var server = await StaticServer(root);

            var plain = await server.SendRawAsync("GET /app.js HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
            var compressed = await server.SendRawAsync(
                "GET /app.js HTTP/1.1\r\nHost: x\r\nAccept-Encoding: gzip\r\nConnection: close\r\n\r\n");

            Assert.Contains(compressed, "Content-Encoding: gzip");

            // VARY IS NOT OPTIONAL: without it a shared cache stores the gzip body
            // under the plain URL and serves it to a client that cannot decode it.
            Assert.Contains(compressed, "Vary: Accept-Encoding");

            // THE ETAG DESCRIBES THE RESOURCE, not the representation — a client that
            // asked for gzip and later asks without it must not be told it changed.
            Assert.Equal<string?>(Header(plain, "ETag"), Header(compressed, "ETag"));
        });

        // ── Compression ──────────────────────────────────────────────────────

        // REGRESSION. The middleware was ordered at 85, reading "after the handler" as
        // "a high number" — which in this onion put it INSIDE routing, and routing is
        // terminal on a match and never calls next. So it was never reached: no
        // exception, no warning, every response uncompressed.
        r.AddAsync(CompressionArea, "a large body IS compressed when a terminal middleware answered it", async () =>
        {
            var body = string.Concat(Enumerable.Repeat("repetitive text that compresses well. ", 200));

            var pipeline = new HttpPipelineBuilder()
                .Use(new CompressionMiddleware())
                .Use(20, async (context, _) =>
                {
                    // TERMINAL, like the router: it never calls next.
                    context.Response.ContentType = "text/plain; charset=utf-8";
                    await context.Response.WriteAsync(body, context.RequestAborted);
                    await context.Response.CompleteAsync(context.RequestAborted);
                })
                .Build();

            await using var server = await TestServer.StartAsync(pipeline);

            var response = await server.SendRawAsync(
                "GET /x HTTP/1.1\r\nHost: x\r\nAccept-Encoding: gzip\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "Content-Encoding: gzip");
            Assert.Contains(response, "Vary: Accept-Encoding");
        });

        r.AddAsync(CompressionArea, "a body below the floor is not compressed", async () =>
        {
            var pipeline = Compressing("small");
            await using var server = await TestServer.StartAsync(pipeline);

            var response = await server.SendRawAsync(
                "GET /x HTTP/1.1\r\nHost: x\r\nAccept-Encoding: gzip\r\nConnection: close\r\n\r\n");

            // Below about a kilobyte compression often makes the body LARGER, and it
            // still costs the CPU and still forces the client to run a decoder.
            Assert.False(response.Contains("Content-Encoding", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(response, "small");
        });

        r.AddAsync(CompressionArea, "q=0 is an explicit refusal, not a low preference", async () =>
        {
            var pipeline = Compressing(string.Concat(Enumerable.Repeat("compressible ", 300)));
            await using var server = await TestServer.StartAsync(pipeline);

            var response = await server.SendRawAsync(
                "GET /x HTTP/1.1\r\nHost: x\r\nAccept-Encoding: gzip;q=0\r\nConnection: close\r\n\r\n");

            Assert.False(response.Contains("Content-Encoding", StringComparison.OrdinalIgnoreCase),
                "gzip;q=0 means do NOT send gzip");
        });

        r.AddAsync(CompressionArea, "an uncompressible content type is left alone", async () =>
        {
            var pipeline = new HttpPipelineBuilder()
                .Use(new CompressionMiddleware())
                .Use(20, async (context, _) =>
                {
                    context.Response.ContentType = "image/png";
                    await context.Response.WriteAsync(new string('x', 4000), context.RequestAborted);
                    await context.Response.CompleteAsync(context.RequestAborted);
                })
                .Build();

            await using var server = await TestServer.StartAsync(pipeline);

            var response = await server.SendRawAsync(
                "GET /x HTTP/1.1\r\nHost: x\r\nAccept-Encoding: gzip\r\nConnection: close\r\n\r\n");

            Assert.False(response.Contains("Content-Encoding", StringComparison.OrdinalIgnoreCase),
                "an already-compressed format does not get smaller and burns CPU to prove it");
        });

        r.Add(CompressionArea, "middleware compose in Order, and a lower Order is further OUT", () =>
        {
            var order = new List<string>();

            var builder = new HttpPipelineBuilder()
                .Use(50, async (context, next) => { order.Add("inner-in"); await next(context); order.Add("inner-out"); })
                .Use(10, async (context, next) => { order.Add("outer-in"); await next(context); order.Add("outer-out"); });

            var pipeline = builder.Build(_ =>
            {
                order.Add("terminal");
                return Task.CompletedTask;
            });

            pipeline(null!).GetAwaiter().GetResult();

            Assert.SequenceEqual(
                new[] { "outer-in", "inner-in", "terminal", "inner-out", "outer-out" },
                order,
                "a lower Order must wrap a higher one — this is what a response transform depends on");
        });

        // ── JSON ─────────────────────────────────────────────────────────────

        r.Add(JsonArea, "a document deeper than the limit is refused", () =>
        {
            // "[[[[[..." costs the attacker one byte per level and the server one stack
            // frame. Without a bound it is a StackOverflowException, which in .NET
            // cannot be caught and takes the process down.
            var codec = new SystemTextJsonCodecProbe(maxDepth: 8);
            var deep = new string('[', 64) + new string(']', 64);

            Assert.Throws<System.Text.Json.JsonException>(() =>
                codec.Codec.Deserialize<object>(System.Text.Encoding.UTF8.GetBytes(deep)));
        });

        r.Add(JsonArea, "trailing commas and comments are rejected", () =>
        {
            var codec = new SystemTextJsonCodecProbe().Codec;

            Assert.Throws<System.Text.Json.JsonException>(() =>
                codec.Deserialize<Dictionary<string, int>>("{\"a\":1,}"u8));

            Assert.Throws<System.Text.Json.JsonException>(() =>
                codec.Deserialize<Dictionary<string, int>>("{/* note */\"a\":1}"u8));
        });

        r.Add(JsonArea, "non-ASCII is not escaped, so a non-English payload is not doubled in size", () =>
        {
            var codec = new SystemTextJsonCodecProbe().Codec;
            var bytes = codec.SerializeToUtf8(new Dictionary<string, string> { ["city"] = "Kampala — Uganda" });
            var text = System.Text.Encoding.UTF8.GetString(bytes);

            Assert.Contains(text, "—");
            Assert.False(text.Contains("\\u", StringComparison.Ordinal),
                "the default encoder escapes every non-ASCII character, which buys nothing for application/json");
        });
    }

    private static HttpDelegate Compressing(string body) =>
        new HttpPipelineBuilder()
            .Use(new CompressionMiddleware())
            .Use(20, async (context, _) =>
            {
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync(body, context.RequestAborted);
                await context.Response.CompleteAsync(context.RequestAborted);
            })
            .Build();

    private static Task<TestServer> StaticServer(string root) =>
        TestServer.StartAsync(new HttpPipelineBuilder()
            .Use(new StaticFileMiddleware(new StaticFileOptions { RootPath = root, RequestPrefix = "/" }))
            .Build());

    private static string Root(params (string Name, string Contents)[] files)
    {
        var directory = Path.Combine(Path.GetTempPath(), "hkm-static-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);

        foreach (var (name, contents) in files)
        {
            File.WriteAllText(Path.Combine(directory, name), contents);
        }

        return directory;
    }

    private static string? Header(string response, string name)
    {
        foreach (var line in response.Split("\r\n"))
        {
            if (line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
            {
                return line[(name.Length + 1)..].Trim();
            }
        }

        return null;
    }

    /// <summary>Reaches the codec with explicit options, since the concrete type is internal.</summary>
    private sealed class SystemTextJsonCodecProbe
    {
        public SystemTextJsonCodecProbe(int maxDepth = 32)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["JSON_MAX_DEPTH"] = maxDepth.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };

            Codec = JsonFactory.From(new AlfacodeTeam.ServicePlatform.Config.ConfigRepository(values));
        }

        public IJsonCodec Codec { get; }
    }
}
