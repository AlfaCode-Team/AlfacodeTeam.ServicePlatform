using Hkm.Plugin.Http;
using Hkm.Plugin.Http.Api.Contracts;
using KernelTests.Harness;

namespace ServerTests.Unit;

/// <summary>
/// The HTTP/1.1 protocol, end to end over a real socket.
/// </summary>
/// <remarks>
/// Several of these are REGRESSION TESTS for bugs that only a real socket found. Each
/// one says which, because the failure modes were not obvious from the code: a body
/// reader that never completed, a keep-alive promise broken on a round number of
/// requests, a 413 that silently became a 200 with an empty body.
/// </remarks>
public static class HttpProtocolTests
{
    private const string Area = "HTTP: protocol, framing and limits";

    private static HttpDelegate Echo() =>
        new HttpPipelineBuilder()
            .Use(20, async (context, next) =>
            {
                switch (context.Request.Path)
                {
                    case "/hello":
                    {
                        var body = "hello\n"u8.ToArray();
                        context.Response.ContentType = "text/plain";
                        context.Response.ContentLength = body.Length;
                        await context.Response.WriteAsync(body, context.RequestAborted);
                        await context.Response.CompleteAsync(context.RequestAborted);
                        return;
                    }

                    case "/echo":
                    {
                        // READS THE BODY AS A WHOLE, which is the shape that found the
                        // completion bug: it examines the buffer repeatedly and only
                        // consumes at the end.
                        var text = await context.Request.ReadBodyAsStringAsync(
                            cancellationToken: context.RequestAborted);

                        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                        context.Response.ContentType = "text/plain";
                        context.Response.ContentLength = bytes.Length;
                        await context.Response.WriteAsync(bytes, context.RequestAborted);
                        await context.Response.CompleteAsync(context.RequestAborted);
                        return;
                    }

                    case "/ignore-body":
                        // Deliberately does NOT read the body, so the drain path runs.
                        context.Response.ContentLength = 0;
                        await context.Response.CompleteAsync(context.RequestAborted);
                        return;

                    default:
                        await next(context);
                        return;
                }
            })
            .Build();

    public static void Register(TestRegistry r)
    {
        r.AddAsync(Area, "a GET is served, and an unmatched path is 404", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            var ok = await server.SendRawAsync("GET /hello HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
            Assert.Contains(ok, "200 OK");
            Assert.Contains(ok, "hello");

            var missing = await server.SendRawAsync("GET /nope HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");
            Assert.Contains(missing, "404 Not Found");
        });

        // REGRESSION. BoundedBodyReader reported IsCompleted only when the CONNECTION
        // completed, so on a keep-alive connection a reader that examines without
        // consuming — any parser needing a whole document, including the JSON codec —
        // waited forever for bytes that had already arrived. Every request with a body
        // hung until the idle timeout.
        r.AddAsync(Area, "a Content-Length body is readable and the response comes back", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            var response = await server.SendRawAsync(
                "POST /echo HTTP/1.1\r\nHost: x\r\nContent-Length: 11\r\nConnection: close\r\n\r\nround trip!");

            Assert.Contains(response, "200 OK");
            Assert.Contains(response, "round trip!");
        });

        r.AddAsync(Area, "a chunked body is de-chunked, trailers and all", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            // A trailer after the final chunk. REGRESSION: the trailer skip read
            // line.FirstSpan AFTER AdvanceTo had returned the memory to the pipe — a
            // use-after-free that threw on every chunked upload.
            var response = await server.SendRawAsync(
                "POST /echo HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n"
                + "5\r\nchunk\r\n3\r\ned!\r\n0\r\nX-Trailer: ignored\r\n\r\n");

            Assert.Contains(response, "200 OK");
            Assert.Contains(response, "chunked!");
        });

        // REGRESSION. The request limit was checked at the TOP of the loop, so request
        // 1000 was answered "Connection: keep-alive" and the connection then closed.
        // A client that believed the connection was reusable sent another request into
        // a socket nobody was reading and waited for its own timeout.
        r.AddAsync(Area, "the LAST request a connection serves is told the connection is closing", async () =>
        {
            var limits = new HttpLimits { MaxRequestsPerConnection = 3 };
            await using var server = await TestServer.StartAsync(Echo(), limits);

            var request = "GET /hello HTTP/1.1\r\nHost: x\r\n\r\n";
            var responses = await server.ConverseAsync(Enumerable.Repeat(request, 3));

            Assert.Equal(3, responses.Count);
            Assert.Contains(responses[0], "keep-alive");
            Assert.Contains(responses[1], "keep-alive");
            Assert.Contains(responses[2], "Connection: close");
        });

        r.AddAsync(Area, "several requests are served on one connection, in order", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            var responses = await server.ConverseAsync(
            [
                "GET /hello HTTP/1.1\r\nHost: x\r\n\r\n",
                "POST /echo HTTP/1.1\r\nHost: x\r\nContent-Length: 5\r\n\r\nfirst",
                "POST /echo HTTP/1.1\r\nHost: x\r\nContent-Length: 6\r\n\r\nsecond",
            ]);

            Assert.Equal(3, responses.Count);
            Assert.Contains(responses[0], "hello");
            Assert.Contains(responses[1], "first");
            Assert.Contains(responses[2], "second");
        });

        r.AddAsync(Area, "pipelined requests are parsed from the right byte, not from inside the previous body", async () =>
        {
            // THE CASE A BODY-BOUNDARY BUG CORRUPTS. Both requests are sent together,
            // so the second one's bytes are already in the connection's buffer while
            // the first one's body is being read. A reader that overshoots by one byte
            // answers the second request with garbage.
            await using var server = await TestServer.StartAsync(Echo());

            var response = await server.SendPipelinedAsync(
                "POST /echo HTTP/1.1\r\nHost: x\r\nContent-Length: 4\r\n\r\nabcd"
                + "GET /hello HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "abcd");
            Assert.Contains(response, "hello");
        });

        r.AddAsync(Area, "a body the handler ignored is drained, so the next request still parses", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            var responses = await server.ConverseAsync(
            [
                "POST /ignore-body HTTP/1.1\r\nHost: x\r\nContent-Length: 9\r\n\r\nunread!!!",
                "GET /hello HTTP/1.1\r\nHost: x\r\n\r\n",
            ]);

            Assert.Equal(2, responses.Count);
            Assert.Contains(responses[1], "200 OK");
            Assert.Contains(responses[1], "hello");
        });

        r.AddAsync(Area, "HEAD returns the headers a GET would, and NO body", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            var response = await server.SendRawAsync("HEAD /hello HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
            Assert.Contains(response, "Content-Length: 6");

            // The body must NOT be there. Sending it desynchronises a keep-alive
            // connection, so every later response on it is read as this one's tail.
            Assert.False(response.Contains("hello", StringComparison.Ordinal),
                "a HEAD response must not carry a body");
        });

        // ── Request smuggling and malformed input ────────────────────────────

        r.AddAsync(Area, "Content-Length AND Transfer-Encoding together is refused", async () =>
        {
            // THE CLASSIC SMUGGLING PAIR. Some parsers honour one and some the other,
            // so one byte stream is two different requests depending on who reads it.
            await using var server = await TestServer.StartAsync(Echo());

            var response = await server.SendRawAsync(
                "POST /echo HTTP/1.1\r\nHost: x\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n");

            Assert.Contains(response, "400 Bad Request");
        });

        r.AddAsync(Area, "two Host headers are refused", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            var response = await server.SendRawAsync("GET /hello HTTP/1.1\r\nHost: a\r\nHost: b\r\n\r\n");

            Assert.Contains(response, "400 Bad Request");
        });

        r.AddAsync(Area, "HTTP/1.1 without a Host header is refused", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            var response = await server.SendRawAsync("GET /hello HTTP/1.1\r\n\r\n");

            Assert.Contains(response, "400 Bad Request");
        });

        r.AddAsync(Area, "a space before the colon in a header is refused", async () =>
        {
            // Another documented smuggling vector: parsers disagree about whether
            // "Content-Length : 5" is a Content-Length header.
            await using var server = await TestServer.StartAsync(Echo());

            var response = await server.SendRawAsync(
                "POST /echo HTTP/1.1\r\nHost: x\r\nContent-Length : 5\r\n\r\nhello");

            Assert.Contains(response, "400 Bad Request");
        });

        r.AddAsync(Area, "an obs-fold continuation line is refused", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            var response = await server.SendRawAsync(
                "GET /hello HTTP/1.1\r\nHost: x\r\nX-Thing: a\r\n  continued\r\n\r\n");

            Assert.Contains(response, "400 Bad Request");
        });

        r.AddAsync(Area, "a traversal that only appears after percent-decoding is refused", async () =>
        {
            // DECODE THEN VALIDATE. "..%2F.." contains no ".." as sent and decodes to
            // one — so a server that checks the raw target has a hole that reads like
            // correct code.
            await using var server = await TestServer.StartAsync(Echo());

            var response = await server.SendRawAsync(
                "GET /static/..%2F..%2Fetc%2Fpasswd HTTP/1.1\r\nHost: x\r\n\r\n");

            Assert.Contains(response, "400 Bad Request");
        });

        r.AddAsync(Area, "a header value containing CR or LF is refused", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            // Encoded in the value by hand: a raw CR would end the header line, so the
            // injection has to arrive another way for this check to be the one that
            // catches it. A NUL is the reachable case.
            var response = await server.SendRawAsync("GET /hello HTTP/1.1\r\nHost: x\r\nX-Bad: a\0b\r\n\r\n");

            Assert.Contains(response, "400 Bad Request");
        });

        r.AddAsync(Area, "an unsupported HTTP version is 505", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            var response = await server.SendRawAsync("GET /hello HTTP/2.0\r\nHost: x\r\n\r\n");

            Assert.Contains(response, "505");
        });

        r.AddAsync(Area, "a malformed request line is 400", async () =>
        {
            await using var server = await TestServer.StartAsync(Echo());

            var response = await server.SendRawAsync("GARBAGE\r\n\r\n");

            Assert.Contains(response, "400 Bad Request");
        });

        // REGRESSION. A declared length over the limit used to bind an EMPTY body and
        // run the pipeline anyway, so a handler saw a POST with no payload, took it as
        // a request to do nothing, and answered 200. A silently-ignored upload is a
        // data-loss bug the client cannot detect.
        r.AddAsync(Area, "a declared body over the limit is 413, not a 200 with an empty body", async () =>
        {
            var limits = new HttpLimits { MaxRequestBodyBytes = 1024 };
            await using var server = await TestServer.StartAsync(Echo(), limits);

            var response = await server.SendRawAsync(
                "POST /echo HTTP/1.1\r\nHost: x\r\nContent-Length: 999999999\r\n\r\n");

            Assert.Contains(response, "413");
        });

        r.AddAsync(Area, "a request line past the limit is 414", async () =>
        {
            var limits = new HttpLimits { MaxRequestLineBytes = 64 };
            await using var server = await TestServer.StartAsync(Echo(), limits);

            var response = await server.SendRawAsync(
                "GET /" + new string('a', 200) + " HTTP/1.1\r\nHost: x\r\n\r\n");

            Assert.Contains(response, "414");
        });

        r.AddAsync(Area, "too many headers is 431", async () =>
        {
            var limits = new HttpLimits { MaxRequestHeaderCount = 5 };
            await using var server = await TestServer.StartAsync(Echo(), limits);

            var headers = string.Concat(Enumerable.Range(0, 20).Select(i => $"X-H{i}: v\r\n"));
            var response = await server.SendRawAsync($"GET /hello HTTP/1.1\r\nHost: x\r\n{headers}\r\n");

            Assert.Contains(response, "431");
        });

        r.AddAsync(Area, "writing past a declared Content-Length does not reach the wire, and the connection closes", async () =>
        {
            // THE HONEST OUTCOME, not a 500 — and the distinction is worth pinning
            // because 500 is what one would naively expect here.
            //
            // The handler sets Content-Length and then writes more than it declared.
            // The overflowing write throws, which is right: the extra bytes would be
            // read by the client as the START of the next response on this connection.
            // But the status and headers went out on the FIRST write, so the client
            // already has a 200 and there is no way to retract it — HasStarted is
            // exactly that fact. All the server can still do is refuse to send the
            // extra bytes and close, which gives the client a definite end instead of
            // a hang. The handler's bug is reported through the error pipeline, where
            // the stack names it.
            var pipeline = new HttpPipelineBuilder()
                .Use(20, async (context, _) =>
                {
                    context.Response.ContentLength = 2;
                    await context.Response.WriteAsync("far too long", context.RequestAborted);
                })
                .Build();

            await using var server = await TestServer.StartAsync(pipeline);

            var response = await server.SendRawAsync("GET /x HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
            Assert.False(response.Contains("far too long", StringComparison.Ordinal),
                "the bytes past the declared length must never be written");
        });

        r.AddAsync(Area, "an unhandled handler exception is a 500 that does not leak its message", async () =>
        {
            var pipeline = new HttpPipelineBuilder()
                .Use(20, (_, _) => throw new InvalidOperationException("connection string: Server=secret;"))
                .Build();

            await using var server = await TestServer.StartAsync(pipeline);

            var response = await server.SendRawAsync("GET /x HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "500");
            Assert.False(response.Contains("secret", StringComparison.OrdinalIgnoreCase),
                "an exception's text must never reach the client");
            Assert.Contains(response, "X-Correlation-Id");
        });
    }
}
