using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Hkm.Plugin.Http;
using Hkm.Plugin.Http.Api.Contracts;
using Hkm.Plugin.Tls;
using AlfacodeTeam.ServicePlatform.Config;
using Hkm.Plugin.Tls.Api.Contracts;
using Hkm.Plugin.Transport.Api.Contracts;
using KernelTests.Harness;

namespace ServerTests.Unit;

/// <summary>TLS termination: the handshake, the framing, and the certificate.</summary>
public static class TlsTests
{
    private const string TerminationArea = "TLS: termination and framing";
    private const string SniffingArea = "TLS: one port, both schemes";
    private const string CertificateArea = "TLS: certificates";
    private const string ConfigurationArea = "TLS: configuration refused at startup";
    private const string LocalhostArea = "TLS: localhost always has a certificate";

    public static void Register(TestRegistry r)
    {
        // ── Termination ──────────────────────────────────────────────────────

        r.AddAsync(TerminationArea, "a request over TLS is served and reports IsSecure", async () =>
        {
            await using var server = await TlsTestServer.StartAsync(Echo);

            var response = await server.SendOverTlsAsync(
                "GET /x HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
            Assert.Contains(response, "secure=True");
        });

        r.AddAsync(TerminationArea, "the negotiated protocol and ALPN reach the handler", async () =>
        {
            await using var server = await TlsTestServer.StartAsync(Describe);

            var response = await server.SendOverTlsAsync(
                "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

            // Either version is a pass: which one is negotiated depends on the client
            // and the platform's TLS stack, and pinning one would make this a test of
            // the machine.
            Assert.True(
                response.Contains("protocol=Tls12", StringComparison.Ordinal)
                || response.Contains("protocol=Tls13", StringComparison.Ordinal),
                $"expected a TLS 1.2 or 1.3 handshake, got: {response}");

            Assert.Contains(response, "alpn=http/1.1");
        });

        r.AddAsync(TerminationArea, "keep-alive works over TLS: three requests, one handshake", async () =>
        {
            await using var server = await TlsTestServer.StartAsync(Echo);

            var answers = await server.ConverseOverTlsAsync(
            [
                "GET /one HTTP/1.1\r\nHost: localhost\r\n\r\n",
                "GET /two HTTP/1.1\r\nHost: localhost\r\n\r\n",
                "GET /three HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n",
            ]);

            Assert.Equal(3, answers.Count);
            Assert.Contains(answers[0], "path=/one");
            Assert.Contains(answers[1], "path=/two");
            Assert.Contains(answers[2], "path=/three");
        });

        r.AddAsync(TerminationArea, "a large body round-trips byte-exact over TLS", async () =>
        {
            // THE REGRESSION TEST FOR THE SEND LOOP. A response this size spans many
            // pooled pipe segments, and SslStream has no vectored write — so each
            // segment becomes its own TLS record. Any mistake in that loop (a skipped
            // segment, a double write, a wrong length) produces a body that is the
            // wrong size or the wrong bytes, and a small response would never show it.
            var payload = new byte[600_000];

            for (var i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)(i % 251);
            }

            await using var server = await TlsTestServer.StartAsync(async context =>
            {
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength = payload.Length;
                await context.Response.WriteAsync(payload, context.RequestAborted);
                await context.Response.CompleteAsync(context.RequestAborted);
            });

            var received = await server.SendForBytesAsync(
                "GET /big HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

            Assert.Equal(payload.Length, received.Length);
            Assert.True(payload.AsSpan().SequenceEqual(received), "the body came back altered");
        });

        r.AddAsync(TerminationArea, "a plaintext request to a TLS-only port is refused, and the listener survives", async () =>
        {
            // ONE BAD HANDSHAKE MUST NOT END THE SERVER. A scanner probing the port
            // produces exactly this, constantly; a listener that died on it would be a
            // one-packet denial of service.
            await using var server = await TlsTestServer.StartAsync(Echo);

            var refused = await server.SendPlaintextAsync(
                "GET / HTTP/1.1\r\nHost: localhost\r\n\r\n", timeoutMs: 2000);

            Assert.DoesNotContain(refused, "200 OK");

            var afterwards = await server.SendOverTlsAsync(
                "GET /still-here HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

            Assert.Contains(afterwards, "200 OK");
            Assert.Contains(afterwards, "path=/still-here");
        });

        r.AddAsync(TerminationArea, "a connection that completes no handshake is closed, not held", async () =>
        {
            await using var server = await TlsTestServer.StartAsync(
                Echo,
                tls => tls.HandshakeTimeout = TimeSpan.FromMilliseconds(400));

            // HALF-OPEN HANDSHAKES ARE THE CHEAP ATTACK on a TLS endpoint: the server
            // has allocated TLS state and the client has spent a SYN. The transport's
            // idle timeout is measured in minutes, so this deadline is what closes it.
            Assert.True(
                await server.SilentConnectionIsClosedAsync(timeoutMs: 4000),
                "a connection that sent nothing was still open well past the handshake timeout");
        });

        // ── One port, both schemes ───────────────────────────────────────────

        r.AddAsync(SniffingArea, "with AllowPlaintext, a plaintext request on the TLS port is served", async () =>
        {
            await using var server = await TlsTestServer.StartAsync(Echo, tls => tls.AllowPlaintext = true);

            var response = await server.SendPlaintextAsync(
                "GET /clear HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
            Assert.Contains(response, "path=/clear");

            // AND IT IS NOT REPORTED AS SECURE. This is the assertion that matters: a
            // plaintext request told it was encrypted is a session cookie marked Secure
            // travelling in clear text.
            Assert.Contains(response, "secure=False");
        });

        r.AddAsync(SniffingArea, "with AllowPlaintext, a TLS request on the same port still works", async () =>
        {
            await using var server = await TlsTestServer.StartAsync(Echo, tls => tls.AllowPlaintext = true);

            var response = await server.SendOverTlsAsync(
                "GET /encrypted HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
            Assert.Contains(response, "secure=True");
        });

        r.AddAsync(SniffingArea, "the sniff consumes nothing: the handshake still sees its first byte", async () =>
        {
            // THE REGRESSION TEST FOR AdvanceTo. Marking the peeked bytes as EXAMINED
            // rather than leaving them unexamined deadlocks every TLS client: the pipe
            // will not wake a reader until MORE than what was examined arrives, and a
            // client that has sent its ClientHello is waiting for the server. The
            // symptom is a handshake that hangs until the timeout — with no error.
            await using var server = await TlsTestServer.StartAsync(Echo, tls => tls.AllowPlaintext = true);

            var response = await server.SendOverTlsAsync(
                "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

            Assert.Contains(response, "200 OK");
        });

        r.AddAsync(SniffingArea, "Tls() is null on a plaintext connection and populated on an encrypted one", async () =>
        {
            await using var server = await TlsTestServer.StartAsync(Describe, tls => tls.AllowPlaintext = true);

            var clear = await server.SendPlaintextAsync(
                "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

            Assert.Contains(clear, "tls=none");

            var encrypted = await server.SendOverTlsAsync(
                "GET / HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");

            Assert.DoesNotContain(encrypted, "tls=none");
        });

        // ── Certificates ─────────────────────────────────────────────────────

        r.AddAsync(CertificateArea, "SNI selects a per-host certificate", async () =>
        {
            using var other = Certificates.CreateDevelopmentCertificate(["other.test"]);

            await using var server = await TlsTestServer.StartAsync(
                Describe,
                tls => tls.CertificatesByHost["other.test"] = other);

            var response = await server.SendOverTlsAsync(
                "GET / HTTP/1.1\r\nHost: other.test\r\nConnection: close\r\n\r\n",
                host: "other.test");

            Assert.Contains(response, "sni=other.test");
        });

        r.AddAsync(CertificateArea, "a wildcard host entry matches one label and not two", async () =>
        {
            using var wildcard = Certificates.CreateDevelopmentCertificate(["*.example.test"]);

            await using var server = await TlsTestServer.StartAsync(
                Describe,
                tls => tls.CertificatesByHost["*.example.test"] = wildcard);

            // One label: matched, so the handshake completes.
            var matched = await server.SendOverTlsAsync(
                "GET / HTTP/1.1\r\nHost: www.example.test\r\nConnection: close\r\n\r\n",
                host: "www.example.test");

            Assert.Contains(matched, "200 OK");
            Assert.Contains(matched, "sni=www.example.test");

            // Two labels: NOT matched by the wildcard, so it falls through to the
            // default certificate rather than being offered one the client would
            // reject. The handshake still completes because a default exists.
            var fellThrough = await server.SendOverTlsAsync(
                "GET / HTTP/1.1\r\nHost: a.b.example.test\r\nConnection: close\r\n\r\n",
                host: "a.b.example.test");

            Assert.Contains(fellThrough, "200 OK");
        });

        r.Add(CertificateArea, "a development certificate carries a SAN and the serverAuth EKU", () =>
        {
            // THE TWO THINGS WHOSE ABSENCE LOOKS LIKE A WORKING CERTIFICATE. Every
            // current client ignores the Common Name, so a certificate with only a CN
            // fails validation with an error naming the host rather than the missing
            // extension; and without serverAuth, macOS refuses it outright.
            using var certificate = Certificates.CreateDevelopmentCertificate(["localhost", "127.0.0.1"]);

            var san = certificate.Extensions["2.5.29.17"];
            Assert.NotNull(san);

            var names = san!.Format(multiLine: false);
            Assert.Contains(names, "localhost");
            Assert.Contains(names, "127.0.0.1");

            var eku = (X509EnhancedKeyUsageExtension?)certificate.Extensions["2.5.29.37"];
            Assert.NotNull(eku);

            var hasServerAuth = false;

            foreach (var oid in eku!.EnhancedKeyUsages)
            {
                hasServerAuth |= oid.Value == "1.3.6.1.5.5.7.3.1";
            }

            Assert.True(hasServerAuth, "the certificate is not valid for TLS server authentication");
            Assert.True(certificate.HasPrivateKey, "the certificate has no private key, so it cannot serve");
        });

        r.Add(CertificateArea, "a saved development certificate is reused, not regenerated", () =>
        {
            // THE REGRESSION TEST FOR TWO BUGS FOUND BY RUNNING THE SAMPLE. The first
            // version loaded the certificate and then exported the LOADED object to
            // save it — which throws on macOS, because the key on a loaded certificate
            // is in the keychain and non-exportable. The second used EphemeralKeySet,
            // which macOS refuses outright. Both only appeared on a real run.
            //
            // Reuse matters on its own: a browser's "proceed anyway" exception is
            // pinned to the public key, so a fresh certificate per start means
            // granting it again every time.
            var path = Path.Combine(Path.GetTempPath(), "hkm-tls-test-" + Guid.NewGuid().ToString("n") + ".pfx");

            try
            {
                using var first = Certificates.EnsureDevelopmentCertificate(path, ["localhost"]);
                Assert.True(File.Exists(path), "the certificate was not written to disk");

                using var second = Certificates.EnsureDevelopmentCertificate(path, ["localhost"]);

                Assert.Equal(first.Thumbprint, second.Thumbprint);
                Assert.True(second.HasPrivateKey, "the reloaded certificate lost its private key");
            }
            finally
            {
                File.Delete(path);
            }
        });

        // ── Localhost always has a certificate ───────────────────────────────

        r.Add(LocalhostArea, "a localhost certificate is created when none exists", () =>
        {
            var path = TempCertificatePath();

            try
            {
                using var certificate = DevelopmentCertificate.ForLocalhost(path);

                Assert.True(File.Exists(path), "the certificate was not saved");
                Assert.True(certificate.HasPrivateKey, "the certificate cannot serve without a private key");
                Assert.Contains(certificate.Subject, "localhost");
            }
            finally
            {
                File.Delete(path);
            }
        });

        r.Add(LocalhostArea, "it is valid for localhost, 127.0.0.1 and ::1", () =>
        {
            // ALL THREE, because a browser on Windows may reach a loopback server by
            // any of them and a certificate missing one fails with an error naming the
            // host rather than the missing name.
            var path = TempCertificatePath();

            try
            {
                using var certificate = DevelopmentCertificate.ForLocalhost(path);

                var names = Assert.NotNull(certificate.Extensions["2.5.29.17"]).Format(multiLine: false);

                Assert.Contains(names, "localhost");
                Assert.Contains(names, "127.0.0.1");

                // The formatted form spells ::1 out in full.
                Assert.True(
                    names.Contains("::1", StringComparison.Ordinal)
                    || names.Contains("0:0:0:0:0:0:0:1", StringComparison.Ordinal),
                    $"the certificate is not valid for ::1: {names}");
            }
            finally
            {
                File.Delete(path);
            }
        });

        r.Add(LocalhostArea, "the same certificate is reused across restarts, not regenerated", () =>
        {
            // THE POINT OF SAVING IT. A browser's "proceed anyway" exception is pinned
            // to the public key, so a fresh certificate per start means granting it
            // again every time — and on Windows, trusting it once would stop working
            // at the next restart.
            var path = TempCertificatePath();

            try
            {
                using var first = DevelopmentCertificate.ForLocalhost(path);
                using var second = DevelopmentCertificate.ForLocalhost(path);

                Assert.Equal(first.Thumbprint, second.Thumbprint);
            }
            finally
            {
                File.Delete(path);
            }
        });

        r.Add(LocalhostArea, "a certificate close to expiry is renewed, not served", () =>
        {
            var path = TempCertificatePath();

            try
            {
                using var expiring = DevelopmentCertificate.ForLocalhost(path, renewWithinDays: 0);
                var original = expiring.Thumbprint;

                // Asking for a 400-day runway on a 365-day certificate forces the
                // renewal branch without waiting a year for it.
                using var renewed = DevelopmentCertificate.ForLocalhost(path, renewWithinDays: 400);

                Assert.False(
                    string.Equals(original, renewed.Thumbprint, StringComparison.Ordinal),
                    "a certificate inside its renewal window was reused instead of replaced");
            }
            finally
            {
                File.Delete(path);
            }
        });

        r.Add(LocalhostArea, "a corrupt saved certificate is replaced rather than thrown", () =>
        {
            // A THROWAWAY CERTIFICATE MUST NOT BE ABLE TO FAIL A START. A half-written
            // file — a lost race, a full disk during the previous run — is replaced.
            var path = TempCertificatePath();

            try
            {
                File.WriteAllBytes(path, [0x00, 0x01, 0x02, 0x03]);

                using var certificate = DevelopmentCertificate.ForLocalhost(path);

                Assert.True(certificate.HasPrivateKey);
                Assert.Contains(certificate.Subject, "localhost");
            }
            finally
            {
                File.Delete(path);
            }
        });

        r.Add(LocalhostArea, "the default path is absolute and outside the application directory", () =>
        {
            // NOT IN bin/. A rebuild wipes it, so a developer got a new certificate —
            // and a fresh browser warning — after every build; and a Windows service
            // under C:\Program Files cannot write next to its own executable at all.
            var path = DevelopmentCertificate.DefaultPath();

            Assert.True(Path.IsPathRooted(path), $"the default certificate path is relative: {path}");

            Assert.False(
                path.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase),
                $"the default certificate path is inside the application directory: {path}");
        });

        r.Add(LocalhostArea, "the shared directory is the platform's own, not /usr/share", () =>
        {
            // Environment.SpecialFolder.CommonApplicationData is C:\ProgramData on
            // Windows — exactly right — and /usr/share on macOS and Linux, which belongs
            // to the operating system's packaging. A root daemon would SUCCEED in writing
            // there, which is the worst of the three outcomes because it is the one
            // nobody notices.
            var shared = DevelopmentCertificate.ResolvedPath();

            Assert.DoesNotContain(shared, "/usr/share");

            if (OperatingSystem.IsMacOS())
            {
                // Either the shared Apple-documented location, or the per-user fallback
                // under the home directory. Never /usr/share, and never a relative path.
                Assert.True(
                    shared.StartsWith("/Library/Application Support/hkm/", StringComparison.Ordinal)
                        || shared.Contains("/Library/Application Support/hkm/", StringComparison.Ordinal),
                    $"not an Application Support path: {shared}");
            }
        });

        r.Add(LocalhostArea, "a readable shared certificate is preferred over minting a second one", () =>
        {
            // THE CASE THIS EXISTS FOR: a service has already created the shared
            // certificate, and a developer — not elevated — runs the same executable by
            // hand. Choosing the location by WRITABILITY alone sends them to their own
            // per-user copy, so they get a second certificate and a second browser
            // warning, while a perfectly good one they can read sits in the shared
            // directory. Reading is the weaker requirement, and it is the one that
            // matters here.
            var directory = Path.Combine(Path.GetTempPath(), "hkm-shared-" + Guid.NewGuid().ToString("n"));
            var path = Path.Combine(directory, DevelopmentCertificate.FileName);

            try
            {
                using (var first = DevelopmentCertificate.ForLocalhost(path))
                {
                    // Served to a client, so the file must be the same one next time.
                    Assert.True(first.HasPrivateKey);
                }

                // Read-only from here on, which is what a non-elevated second process
                // faces: it must still use this certificate rather than mint its own.
                // FileAttributes.ReadOnly and not File.SetUnixFileMode, which the
                // platform analyser rightly reports as unsupported on Windows — .NET maps
                // this attribute to the write permission bits on Unix, so one call covers
                // both and the test asserts the same thing on either.
                File.SetAttributes(path, FileAttributes.ReadOnly);

                try
                {
                    using var second = DevelopmentCertificate.ForLocalhost(path);
                    using var reopened = DevelopmentCertificate.ForLocalhost(path);

                    Assert.Equal(second.Thumbprint, reopened.Thumbprint);
                }
                finally
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                }
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        });

        r.Add(LocalhostArea, "an untrusted certificate reports itself untrusted, on both platforms", () =>
        {
            // THE READ-ONLY HALF OF THE TRUST API, and the only half a test may run:
            // installing a root certificate changes what this account trusts for every
            // program on the machine. On macOS this evaluates the chain through the same
            // Security framework a browser uses, so a false here is what a browser would
            // also conclude.
            var path = Path.Combine(
                Path.GetTempPath(),
                "hkm-untrusted-" + Guid.NewGuid().ToString("n"),
                DevelopmentCertificate.FileName);

            try
            {
                using var certificate = DevelopmentCertificate.ForLocalhost(path);

                Assert.False(
                    DevelopmentCertificate.IsTrusted(certificate),
                    "a certificate generated a moment ago cannot already be trusted");

                // Trust() AND Untrust() ARE NOT CALLED, and not because they are
                // untested by oversight: both CHANGE the account's trust domain, and on
                // macOS both ask for the login password in a dialog that a test suite has
                // nobody to answer. A suite that could grant trust to a certificate it
                // just generated would be a worse thing to own than an untested branch.
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
            }
        });

        r.Add(LocalhostArea, "a loopback-only bind is recognised, and a wildcard bind is not", () =>
        {
            // THIS IS THE GUARD THAT MAKES THE AUTOMATIC CERTIFICATE SAFE. 0.0.0.0 and
            // [::] INCLUDE loopback, so an implementation that asked "can this be
            // reached from localhost" would answer yes for a wide-open server. The
            // question is whether it can be reached from anywhere ELSE.
            Assert.True(DevelopmentCertificate.IsLoopbackOnly(new TransportOptions().ListenLocalhost(0)));

            Assert.False(DevelopmentCertificate.IsLoopbackOnly(new TransportOptions().ListenAnyIp(0)));

            var mixed = new TransportOptions();
            mixed.EndPoints.Clear();
            mixed.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));
            mixed.EndPoints.Add(new IPEndPoint(IPAddress.Any, 0));

            Assert.False(
                DevelopmentCertificate.IsLoopbackOnly(mixed),
                "one public endpoint among loopback ones is still reachable from the network");

            var none = new TransportOptions();
            none.EndPoints.Clear();

            Assert.False(
                DevelopmentCertificate.IsLoopbackOnly(none),
                "no endpoints means nothing has been decided; treating that as safe is how a guard stops guarding");
        });

        r.Add(LocalhostArea, "a loopback server gets a certificate with no configuration at all", () =>
        {
            // THE WHOLE REQUEST, IN ONE ASSERTION: nothing configured, HTTPS works.
            var options = TlsFactory.OptionsFor(
                ConfigRepository.Empty,
                new TransportOptions().ListenLocalhost(0));

            try
            {
                var certificate = Assert.NotNull(options.Certificate);
                Assert.True(certificate.HasPrivateKey);

                // And it is a usable TLS configuration, not merely a non-null field.
                options.Validate();
            }
            finally
            {
                options.Certificate?.Dispose();
            }
        });

        r.Add(LocalhostArea, "a network-facing server with no certificate still refuses to start", () =>
        {
            // THE GUARD THE AUTOMATIC PATH MUST NOT WEAKEN. A production deployment
            // whose certificate path is misspelled would otherwise start, serve HTTPS,
            // and be rejected by every client for a reason that reads as a client
            // problem.
            var failure = Assert.Throws<InvalidOperationException>(() =>
                TlsFactory.OptionsFor(ConfigRepository.Empty, new TransportOptions().ListenAnyIp(0)));

            Assert.Contains(failure.Message, "reachable from the network");
            Assert.Contains(failure.Message, "TLS_CERT_PATH");
        });

        // ── Configuration refused at startup ─────────────────────────────────

        r.Add(ConfigurationArea, "no certificate is refused when the layer is built, not per handshake", () =>
        {
            var failure = Assert.Throws<InvalidOperationException>(() => new TlsOptions().Validate());

            // The message has to name a way forward: this is the error an operator sees
            // at the first HTTPS deployment.
            Assert.Contains(failure.Message, "TlsOptions.Certificate");
        });

        r.Add(ConfigurationArea, "a certificate with no private key is refused, naming the key", () =>
        {
            using var full = Certificates.CreateDevelopmentCertificate(["localhost"]);

            // Exporting only the certificate drops the key — which is exactly what
            // deploying a .crt instead of a .pfx does. It loads, it validates, and it
            // fails every handshake with a message about credentials.
            using var publicOnly = X509CertificateLoader.LoadCertificate(full.Export(X509ContentType.Cert));

            var options = new TlsOptions { Certificate = publicOnly };
            var failure = Assert.Throws<InvalidOperationException>(options.Validate);

            Assert.Contains(failure.Message, "no private key");
        });

        r.Add(ConfigurationArea, "an empty ALPN list is refused", () =>
        {
            using var certificate = Certificates.CreateDevelopmentCertificate(["localhost"]);

            var options = new TlsOptions { Certificate = certificate };
            options.ApplicationProtocols.Clear();

            Assert.Throws<InvalidOperationException>(options.Validate);
        });

        r.Add(ConfigurationArea, "a non-positive handshake timeout is refused", () =>
        {
            using var certificate = Certificates.CreateDevelopmentCertificate(["localhost"]);

            var options = new TlsOptions
            {
                Certificate = certificate,
                HandshakeTimeout = TimeSpan.Zero,
            };

            Assert.Throws<InvalidOperationException>(options.Validate);
        });
    }

    /// <summary>A unique throwaway path, so tests never touch the machine's real one.</summary>
    private static string TempCertificatePath() =>
        Path.Combine(Path.GetTempPath(), "hkm-devcert-" + Guid.NewGuid().ToString("n") + ".pfx");

    /// <summary>Reports the request's path and whether it arrived encrypted.</summary>
    private static async Task Echo(IHttpContext context)
    {
        var body = Encoding.UTF8.GetBytes(
            $"path={context.Request.Path} secure={context.Request.IsSecure}\n");

        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.ContentLength = body.Length;
        await context.Response.WriteAsync(body, context.RequestAborted);
        await context.Response.CompleteAsync(context.RequestAborted);
    }

    /// <summary>Reports what the handshake established, read off the connection.</summary>
    private static async Task Describe(IHttpContext context)
    {
        var tls = context.Connection.Tls();

        var body = Encoding.UTF8.GetBytes(tls is null
            ? "tls=none\n"
            : $"protocol={tls.Protocol} alpn={tls.ApplicationProtocol} sni={tls.ServerName} "
                + $"cipher={tls.CipherSuite} mutual={tls.IsMutuallyAuthenticated}\n");

        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.ContentLength = body.Length;
        await context.Response.WriteAsync(body, context.RequestAborted);
        await context.Response.CompleteAsync(context.RequestAborted);
    }
}
