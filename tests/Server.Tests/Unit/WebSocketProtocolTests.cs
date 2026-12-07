using Hkm.Plugin.WebSocket;
using Hkm.Plugin.WebSocket.Api.Contracts;
using KernelTests.Harness;

namespace ServerTests.Unit;

/// <summary>The WebSocket handshake. The frame codec is exercised end to end by the sample.</summary>
public static class WebSocketProtocolTests
{
    private const string Area = "WebSocket: handshake and origin policy";

    public static void Register(TestRegistry r)
    {
        r.Add(Area, "the accept key is the SHA-1 of the client key and the RFC 6455 GUID", () =>
        {
            // The example from RFC 6455 section 1.3, so this pins the computation
            // against the specification rather than against itself.
            Assert.Equal<string?>(
                "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=",
                WebSocketHandshake.ComputeAccept("dGhlIHNhbXBsZSBub25jZQ=="));
        });

        r.Add(Area, "Connection is a comma list, so a browser's header is recognised", () =>
        {
            // Browsers send "Connection: keep-alive, Upgrade". An equality test against
            // "Upgrade" rejects every real browser — a bug that presents as "WebSockets
            // do not work in Chrome" with a handshake that looks right in a unit test.
            Assert.True(WebSocketHandshake.IsUpgradeRequest(
                new FakeRequest { Upgrade = "websocket", Connection = "keep-alive, Upgrade" }));

            Assert.True(WebSocketHandshake.IsUpgradeRequest(
                new FakeRequest { Upgrade = "websocket", Connection = "Upgrade" }));

            Assert.False(WebSocketHandshake.IsUpgradeRequest(
                new FakeRequest { Upgrade = "websocket", Connection = "keep-alive" }));
        });

        r.Add(Area, "a key that is not 16 base64 bytes is refused", () =>
        {
            var request = new FakeRequest { Upgrade = "websocket", Connection = "Upgrade", Key = "tooshort" };

            Assert.False(WebSocketHandshake.TryAccept(request, new WebSocketOptions(), out _, out _, out var fault));
            Assert.Equal(HandshakeFault.MalformedKey, fault);
        });

        r.Add(Area, "a version other than 13 is refused", () =>
        {
            var request = new FakeRequest { Upgrade = "websocket", Connection = "Upgrade", Version = "8" };

            Assert.False(WebSocketHandshake.TryAccept(request, new WebSocketOptions(), out _, out _, out var fault));
            Assert.Equal(HandshakeFault.WrongVersion, fault);

            // The refusal must say which version IS supported, or an old client has
            // nothing to retry with.
            Assert.Equal(426, WebSocketHandshake.Describe(fault).Status);
        });

        // THE CROSS-SITE HIJACKING DEFENCE. A WebSocket handshake is exempt from the
        // same-origin policy and DOES carry cookies, so without an Origin check any
        // page a logged-in user visits can open an authenticated socket as them. There
        // is no preflight and no browser-side refusal: this check is the only thing.
        r.Add(Area, "a disallowed Origin is refused once an allow-list is configured", () =>
        {
            var options = new WebSocketOptions();
            options.AllowedOrigins.Add("https://app.example.com");

            var allowed = new FakeRequest { Upgrade = "websocket", Connection = "Upgrade", Origin = "https://app.example.com" };
            var hostile = new FakeRequest { Upgrade = "websocket", Connection = "Upgrade", Origin = "https://evil.example" };

            Assert.True(WebSocketHandshake.TryAccept(allowed, options, out _, out _, out _));
            Assert.False(WebSocketHandshake.TryAccept(hostile, options, out _, out _, out var fault));
            Assert.Equal(HandshakeFault.OriginNotAllowed, fault);

            // Deliberately vague: naming the allowed origins would hand an attacker
            // the list of sites whose users are worth targeting.
            Assert.Equal(403, WebSocketHandshake.Describe(fault).Status);
            Assert.False(WebSocketHandshake.Describe(fault).Message.Contains("app.example.com", StringComparison.Ordinal));
        });

        r.Add(Area, "an absent Origin is allowed — a non-browser client sends none", () =>
        {
            var options = new WebSocketOptions();
            options.AllowedOrigins.Add("https://app.example.com");

            var service = new FakeRequest { Upgrade = "websocket", Connection = "Upgrade", Origin = null };

            Assert.True(WebSocketHandshake.TryAccept(service, options, out _, out _, out _),
                "a service, a CLI or a mobile app sends no Origin and is not subject to the attack");
        });

        r.Add(Area, "a sub-protocol is chosen from the intersection, in the SERVER's order", () =>
        {
            var options = new WebSocketOptions();
            options.SubProtocols.Add("v2.hkm");
            options.SubProtocols.Add("v1.hkm");

            var request = new FakeRequest
            {
                Upgrade = "websocket",
                Connection = "Upgrade",
                Protocols = "v1.hkm, v2.hkm",
            };

            Assert.True(WebSocketHandshake.TryAccept(request, options, out _, out var chosen, out _));
            Assert.Equal<string?>("v2.hkm", chosen);
        });

        r.Add(Area, "no overlap means no sub-protocol, not a refusal", () =>
        {
            var options = new WebSocketOptions();
            options.SubProtocols.Add("v2.hkm");

            var request = new FakeRequest { Upgrade = "websocket", Connection = "Upgrade", Protocols = "mqtt" };

            Assert.True(WebSocketHandshake.TryAccept(request, options, out _, out var chosen, out _));
            Assert.Equal<string?>(string.Empty, chosen);
        });
    }
}
