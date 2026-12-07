using System.Text;
using Hkm.Plugin.Http;
using Hkm.Plugin.Http.Api.Contracts;
using Hkm.Plugin.HttpsRedirect;
using Hkm.Plugin.HttpsRedirect.Api.Contracts;
using KernelTests.Harness;

namespace ServerTests.Unit;

/// <summary>Refusing plaintext HTTP, and HSTS.</summary>
public static class HttpsRedirectTests
{
    private const string BothArea = "HTTP and HTTPS: serving both schemes";
    private const string RedirectArea = "HTTPS redirect: refusing plaintext";
    private const string HstsArea = "HSTS: when it is sent and when it is not";
    private const string ForwardedArea = "HTTPS redirect: behind a proxy";
    private const string ConfigurationArea = "HTTPS redirect: configuration refused at startup";

    public static void Register(TestRegistry r)
    {
        // ── Serving both schemes ─────────────────────────────────────────────

        r.AddAsync(BothArea, "with RedirectPlaintext off, a plaintext request is SERVED", async () =>
        {
            // THE WHOLE POINT OF THE SETTING. With it on — the default — the plaintext
            // side of the server never returns a body. With it off, http:// gets the
            // same content https:// does.
            await using var server = await Server(new HttpsRedirectOptions { RedirectPlaintext = false });

            var response = await server.SendRawAsync(
                "GET /page HTTP/1.1\r\nHost: shop.test\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
            Assert.Contains(response, "served");
            Assert.DoesNotContain(response, "308");
        });

        r.AddAsync(BothArea, "serving both does not make a plaintext request claim to be secure", async () =>
        {
            // IsSecure COMES FROM THE CONNECTION, NOT FROM THIS MIDDLEWARE. That has to
            // hold in both modes: a plaintext request told it was encrypted is what
            // marks a session cookie Secure while it travels in clear text.
            await using var server = await TestServer.StartAsync(
                new HttpPipelineBuilder()
                    .Use(new HttpsRedirectMiddleware(new HttpsRedirectOptions { RedirectPlaintext = false }))
                    .Use(100, ReportScheme)
                    .Build());

            var response = await server.SendRawAsync(
                "GET / HTTP/1.1\r\nHost: shop.test\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "secure=False");
        });

        r.AddAsync(BothArea, "the encrypted side still serves, and reports itself secure", async () =>
        {
            await using var server = await TlsTestServer.StartAsync(
                new HttpPipelineBuilder()
                    .Use(new HttpsRedirectMiddleware(new HttpsRedirectOptions { RedirectPlaintext = false }))
                    .Use(100, ReportScheme)
                    .Build());

            var response = await server.SendOverTlsAsync(
                "GET / HTTP/1.1\r\nHost: shop.test\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
            Assert.Contains(response, "secure=True");
        });

        r.Add(BothArea, "serving plaintext together with HSTS is refused at startup", () =>
        {
            // THE ONE COMBINATION THAT BREAKS QUIETLY AND PER CLIENT: the HTTP side
            // keeps working for curl and dies permanently for every browser that has
            // seen one HTTPS response — at whatever moment that happened to be, with
            // nothing logged, and undoable only over working HTTPS.
            var options = new HttpsRedirectOptions
            {
                RedirectPlaintext = false,
                HstsMaxAgeSeconds = 300,
            };

            var failure = Assert.Throws<InvalidOperationException>(options.Validate);

            Assert.Contains(failure.Message, "never to use plaintext");
        });

        r.Add(BothArea, "serving both with no HSTS is a valid configuration", () =>
            new HttpsRedirectOptions { RedirectPlaintext = false }.Validate());

        // ── Refusing plaintext ───────────────────────────────────────────────

        r.AddAsync(RedirectArea, "a plaintext request is answered 308, not 301", async () =>
        {
            // 308, NOT 301, AND IT IS NOT COSMETIC. A 301 lets the client change the
            // method, and every browser does — so a plaintext POST redirected with a
            // 301 arrives as a GET with no body, and a form submission silently loses
            // its payload. 308 preserves both.
            await using var server = await Server(new HttpsRedirectOptions { HttpsPort = 8443 });

            var response = await server.SendRawAsync(
                "POST /orders HTTP/1.1\r\nHost: shop.test\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "308");
            Assert.Contains(response, "Location: https://shop.test:8443/orders");
        });

        r.AddAsync(RedirectArea, "the plaintext port is replaced, not carried into the https URL", async () =>
        {
            // The Host header names the port the client reached the PLAINTEXT listener
            // on. Carrying :8080 into an https:// URL points the client at a TLS
            // handshake on the plaintext port, which fails in a way that looks like a
            // server problem.
            await using var server = await Server(new HttpsRedirectOptions { HttpsPort = 8443 });

            var response = await server.SendRawAsync(
                "GET / HTTP/1.1\r\nHost: shop.test:8080\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "Location: https://shop.test:8443/");
            Assert.DoesNotContain(response, "8080");
        });

        r.AddAsync(RedirectArea, "port 443 is left out of the Location", async () =>
        {
            await using var server = await Server(new HttpsRedirectOptions { HttpsPort = 443 });

            var response = await server.SendRawAsync(
                "GET /a HTTP/1.1\r\nHost: shop.test\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "Location: https://shop.test/a");
        });

        r.AddAsync(RedirectArea, "the query string survives verbatim", async () =>
        {
            // THE RAW TARGET, NOT THE DECODED PATH. Re-encoding a decoded path
            // double-encodes a legitimate %20 and changes which resource the redirect
            // points at.
            await using var server = await Server(new HttpsRedirectOptions());

            var response = await server.SendRawAsync(
                "GET /search?q=a%20b&page=2 HTTP/1.1\r\nHost: shop.test\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "Location: https://shop.test/search?q=a%20b&page=2");
        });

        r.AddAsync(RedirectArea, "an exempt path is served instead of redirected", async () =>
        {
            // The ACME HTTP-01 challenge is defined over plaintext on port 80, so a
            // server that redirects it cannot be issued the certificate it is
            // redirecting to.
            await using var server = await Server(new HttpsRedirectOptions());

            var response = await server.SendRawAsync(
                "GET /.well-known/acme-challenge/token HTTP/1.1\r\nHost: shop.test\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
            Assert.DoesNotContain(response, "308");
        });

        r.AddAsync(RedirectArea, "a sibling prefix is NOT exempt", async () =>
        {
            // THE SEGMENT-BOUNDARY GUARD. A bare StartsWith would exempt
            // /.well-known-public from a /.well-known prefix — the same
            // sibling-prefix mistake the static-file plugin guards against, and here
            // it would leave a path reachable in the clear that nobody exempted.
            await using var server = await Server(new HttpsRedirectOptions());

            var response = await server.SendRawAsync(
                "GET /.well-known-public/x HTTP/1.1\r\nHost: shop.test\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "308");
        });

        r.AddAsync(RedirectArea, "a request with no Host is 400, not a guessed redirect", async () =>
        {
            await using var server = await Server(new HttpsRedirectOptions());

            // HTTP/1.0 has no Host requirement, so the parser admits it and this
            // middleware is the one with nowhere to send it.
            var response = await server.SendRawAsync("GET / HTTP/1.0\r\n\r\n");

            Assert.Contains(response, "400");
        });

        // ── HSTS ─────────────────────────────────────────────────────────────

        r.AddAsync(HstsArea, "HSTS is not sent over plaintext", async () =>
        {
            // The specification requires a client to IGNORE a
            // Strict-Transport-Security received over plaintext, precisely because an
            // attacker who can modify a cleartext response could otherwise inject one
            // and make the host unreachable.
            await using var server = await Server(new HttpsRedirectOptions { HstsMaxAgeSeconds = 300 });

            var response = await server.SendRawAsync(
                "GET / HTTP/1.1\r\nHost: shop.test\r\nConnection: close\r\n\r\n");

            Assert.DoesNotContain(response, "Strict-Transport-Security");
        });

        r.AddAsync(HstsArea, "HSTS is sent on a secure response for a dotted host", async () =>
        {
            await using var server = await TlsTestServer.StartAsync(
                Pipeline(new HttpsRedirectOptions
                {
                    HstsMaxAgeSeconds = 31536000,
                    HstsIncludeSubDomains = true,
                }));

            var response = await server.SendOverTlsAsync(
                "GET / HTTP/1.1\r\nHost: shop.test\r\nConnection: close\r\n\r\n",
                host: "localhost");

            Assert.Contains(response, "Strict-Transport-Security: max-age=31536000; includeSubDomains");
        });

        r.AddAsync(HstsArea, "HSTS is NOT sent for an IP-literal host", async () =>
        {
            // Browsers do not apply HSTS to a bare IP, and sending it for localhost
            // pins every developer's browser to HTTPS for every project that later
            // serves plaintext there — a cross-project breakage that outlives the
            // service that caused it.
            await using var server = await TlsTestServer.StartAsync(
                Pipeline(new HttpsRedirectOptions { HstsMaxAgeSeconds = 300 }));

            var response = await server.SendOverTlsAsync(
                "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
            Assert.DoesNotContain(response, "Strict-Transport-Security");
        });

        r.AddAsync(HstsArea, "HSTS is NOT sent for a single-label host", async () =>
        {
            await using var server = await TlsTestServer.StartAsync(
                Pipeline(new HttpsRedirectOptions { HstsMaxAgeSeconds = 300 }));

            var response = await server.SendOverTlsAsync(
                "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

            Assert.DoesNotContain(response, "Strict-Transport-Security");
        });

        // ── Behind a proxy ───────────────────────────────────────────────────

        r.AddAsync(ForwardedArea, "X-Forwarded-Proto is ignored unless it is trusted", async () =>
        {
            // THE DEFAULT HAS TO BE "IGNORE". On a publicly reachable socket, trusting
            // it means any client can send "X-Forwarded-Proto: https" and be treated as
            // encrypted: cookies get Secure, HSTS is emitted, and anything gated on
            // "this arrived over TLS" opens on an unencrypted connection.
            await using var server = await Server(new HttpsRedirectOptions());

            var response = await server.SendRawAsync(
                "GET / HTTP/1.1\r\nHost: shop.test\r\nX-Forwarded-Proto: https\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "308");
        });

        r.AddAsync(ForwardedArea, "a trusted X-Forwarded-Proto: https is served, not redirected", async () =>
        {
            // Without this, a server behind a TLS-terminating proxy redirects every
            // request to HTTPS, the proxy follows the redirect back to the same
            // plaintext socket, and the client sees a redirect loop.
            await using var server = await Server(new HttpsRedirectOptions { TrustForwardedProto = true });

            var response = await server.SendRawAsync(
                "GET /ok HTTP/1.1\r\nHost: shop.test\r\nX-Forwarded-Proto: https\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
        });

        r.AddAsync(ForwardedArea, "the LAST forwarded value wins, not the first", async () =>
        {
            // X-Forwarded-Proto accumulates left to right as a request crosses
            // proxies, so the rightmost entry is the one added by the hop closest to
            // this server — the only one the trust setting actually covers. Reading
            // the FIRST takes whatever the original client sent, which is the value an
            // attacker controls.
            await using var server = await Server(new HttpsRedirectOptions { TrustForwardedProto = true });

            // The client claimed https; the adjacent proxy says this hop was http.
            var spoofed = await server.SendRawAsync(
                "GET / HTTP/1.1\r\nHost: shop.test\r\nX-Forwarded-Proto: https, http\r\nConnection: close\r\n\r\n");

            Assert.Contains(spoofed, "308");

            var genuine = await server.SendRawAsync(
                "GET / HTTP/1.1\r\nHost: shop.test\r\nX-Forwarded-Proto: http, https\r\nConnection: close\r\n\r\n");

            Assert.Contains(genuine, "200 OK");
        });

        // ── Configuration ────────────────────────────────────────────────────

        r.Add(ConfigurationArea, "a status that is not a redirect is refused", () =>
            Assert.Throws<InvalidOperationException>(
                new HttpsRedirectOptions { StatusCode = 200 }.Validate));

        r.Add(ConfigurationArea, "preload with a max-age under a year is refused", () =>
        {
            // The preload list refuses a submission under a year, so a preload
            // directive with a shorter max-age is a promise that will not be accepted
            // — and nothing reports that back.
            var options = new HttpsRedirectOptions { HstsMaxAgeSeconds = 300, HstsPreload = true };
            var failure = Assert.Throws<InvalidOperationException>(options.Validate);

            Assert.Contains(failure.Message, "31536000");
        });

        r.Add(ConfigurationArea, "includeSubDomains with no max-age is refused", () =>
            Assert.Throws<InvalidOperationException>(
                new HttpsRedirectOptions { HstsIncludeSubDomains = true }.Validate));
    }

    /// <summary>Reports whether the request arrived encrypted.</summary>
    private static async Task ReportScheme(IHttpContext context, HttpDelegate next)
    {
        var body = Encoding.UTF8.GetBytes($"secure={context.Request.IsSecure}\n");
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.ContentLength = body.Length;
        await context.Response.WriteAsync(body, context.RequestAborted);
        await context.Response.CompleteAsync(context.RequestAborted);
    }

    private static Task<TestServer> Server(HttpsRedirectOptions options) =>
        TestServer.StartAsync(Pipeline(options));

    private static HttpDelegate Pipeline(HttpsRedirectOptions options) =>
        new HttpPipelineBuilder()
            .Use(new HttpsRedirectMiddleware(options))
            .Use(100, async (context, _) =>
            {
                var body = Encoding.UTF8.GetBytes("served\n");
                context.Response.ContentType = "text/plain; charset=utf-8";
                context.Response.ContentLength = body.Length;
                await context.Response.WriteAsync(body, context.RequestAborted);
                await context.Response.CompleteAsync(context.RequestAborted);
            })
            .Build();
}
