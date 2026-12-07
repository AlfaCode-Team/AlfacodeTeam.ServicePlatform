using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Hkm.Plugin.Http.Api.Contracts;
using Hkm.Plugin.Http.Protocol;
using Hkm.Plugin.Tls;
using Hkm.Plugin.Tls.Api.Contracts;
using Hkm.Plugin.Transport;
using Hkm.Plugin.Transport.Api.Contracts;

namespace ServerTests;

/// <summary>
/// A real HTTPS server on a real socket, with a real handshake.
/// </summary>
/// <remarks>
/// <para>
/// A GENUINE <c>SslStream</c> AT BOTH ENDS, not a stand-in. Everything interesting
/// about the TLS layer is in what happens at a boundary: a record split across two
/// socket reads, a response whose segments become separate records, a
/// <c>close_notify</c> racing a final write, a handshake that never completes. A
/// fake encryption layer does whatever the test author expected and pins none of it.
/// </para>
/// <para>
/// THE CERTIFICATE IS GENERATED PER SERVER AND DISPOSED WITH IT. It holds an
/// unmanaged key handle, and one shared across tests would be disposed by whichever
/// finished first.
/// </para>
/// </remarks>
internal sealed class TlsTestServer : IAsyncDisposable
{
    private readonly ITransportServer _server;
    private readonly X509Certificate2 _certificate;

    private TlsTestServer(ITransportServer server, X509Certificate2 certificate, int port)
    {
        _server = server;
        _certificate = certificate;
        Port = port;
    }

    public int Port { get; }

    /// <summary>The certificate the server presents.</summary>
    public X509Certificate2 Certificate => _certificate;

    public static async Task<TlsTestServer> StartAsync(
        HttpDelegate pipeline,
        Action<TlsOptions>? configure = null,
        string[]? dnsNames = null)
    {
        var certificate = Certificates.CreateDevelopmentCertificate(dnsNames ?? ["localhost", "127.0.0.1"]);

        var tls = new TlsOptions { Certificate = certificate };
        configure?.Invoke(tls);

        var options = new TransportOptions();
        options.EndPoints.Clear();
        options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));

        var server = TransportFactory.Create(options);

        try
        {
            await server.StartAsync(TlsFactory.Wrap(new Http1ConnectionHandler(pipeline), tls));
        }
        catch
        {
            await server.DisposeAsync();
            certificate.Dispose();
            throw;
        }

        var bound = (IPEndPoint)server.BoundEndPoints[0];
        return new TlsTestServer(server, certificate, bound.Port);
    }

    /// <summary>Complete a handshake, send one raw request, and read the whole answer.</summary>
    public async Task<string> SendOverTlsAsync(string request, string host = "localhost", int timeoutMs = 8000)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, Port);
        client.ReceiveTimeout = timeoutMs;

        await using var ssl = await ConnectAsync(client, host, timeoutMs);

        await ssl.WriteAsync(Encoding.ASCII.GetBytes(request));
        await ssl.FlushAsync();

        return await ReadAllAsync(ssl, timeoutMs);
    }

    /// <summary>Send several requests on ONE encrypted connection, reading each answer.</summary>
    /// <remarks>
    /// KEEP-ALIVE IS THE CASE WORTH TESTING SEPARATELY, because the TLS layer adds a
    /// second set of pipes between the socket and the parser — so "the next request's
    /// bytes are already in a buffer" has two places to go wrong instead of one.
    /// </remarks>
    public async Task<List<string>> ConverseOverTlsAsync(string[] requests, string host = "localhost", int timeoutMs = 8000)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, Port);
        client.ReceiveTimeout = timeoutMs;

        await using var ssl = await ConnectAsync(client, host, timeoutMs);

        var answers = new List<string>(requests.Length);

        foreach (var request in requests)
        {
            await ssl.WriteAsync(Encoding.ASCII.GetBytes(request));
            await ssl.FlushAsync();
            answers.Add(await ReadOneResponseAsync(ssl, timeoutMs));
        }

        return answers;
    }

    /// <summary>Read a response body as raw bytes, for a byte-exactness check.</summary>
    public async Task<byte[]> SendForBytesAsync(string request, string host = "localhost", int timeoutMs = 20000)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, Port);
        client.ReceiveTimeout = timeoutMs;

        await using var ssl = await ConnectAsync(client, host, timeoutMs);

        await ssl.WriteAsync(Encoding.ASCII.GetBytes(request));
        await ssl.FlushAsync();

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];

        while (true)
        {
            int read;

            try
            {
                read = await ssl.ReadAsync(chunk);
            }
            catch (Exception)
            {
                break;
            }

            if (read == 0)
            {
                break;
            }

            buffer.Write(chunk, 0, read);
        }

        var all = buffer.ToArray();
        var separator = Find(all, "\r\n\r\n"u8);

        return separator < 0 ? [] : all[(separator + 4)..];
    }

    /// <summary>
    /// Connect in the CLEAR and send a plaintext request, with no handshake at all.
    /// </summary>
    /// <remarks>
    /// Two tests need this: the one that checks a TLS-only endpoint refuses it without
    /// taking the listener down, and the one that checks
    /// <see cref="TlsOptions.AllowPlaintext"/> serves it.
    /// </remarks>
    public async Task<string> SendPlaintextAsync(string request, int timeoutMs = 4000)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, Port);
        client.ReceiveTimeout = timeoutMs;

        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        await stream.FlushAsync();

        return await ReadAllAsync(stream, timeoutMs);
    }

    /// <summary>Open a socket, send nothing, and report whether the server closed it.</summary>
    public async Task<bool> SilentConnectionIsClosedAsync(int timeoutMs)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, Port);

        var stream = client.GetStream();
        var buffer = new byte[1];

        using var deadline = new CancellationTokenSource(timeoutMs);

        try
        {
            // ZERO MEANS THE SERVER CLOSED IT, which is what the handshake timeout is
            // supposed to produce. A cancellation means the connection is still open —
            // the failure this test is for.
            var read = await stream.ReadAsync(buffer, deadline.Token);
            return read == 0;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (SocketException)
        {
            return true;
        }
    }

    private async Task<SslStream> ConnectAsync(TcpClient client, string host, int timeoutMs)
    {
        var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);

        using var deadline = new CancellationTokenSource(timeoutMs);

        await ssl.AuthenticateAsClientAsync(
            new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ApplicationProtocols = [SslApplicationProtocol.Http11],

                // THE SERVER'S CERTIFICATE IS SELF-SIGNED, so validation is bypassed
                // HERE, in a test client, and nowhere else. CA5359 is suppressed
                // rather than left as a warning precisely so that a REAL instance of
                // it elsewhere in this solution is visible instead of being one of a
                // pair somebody has learned to scroll past.
#pragma warning disable CA5359
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
#pragma warning restore CA5359
            },
            deadline.Token);

        return ssl;
    }

    private static async Task<string> ReadAllAsync(Stream stream, int timeoutMs)
    {
        var buffer = new byte[16 * 1024];
        var text = new StringBuilder();

        using var deadline = new CancellationTokenSource(timeoutMs);

        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, deadline.Token);

                if (read == 0)
                {
                    break;
                }

                text.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
        }
        catch (Exception)
        {
            // A timeout or a reset. Whatever arrived is the answer under test.
        }

        return text.ToString();
    }

    /// <summary>
    /// Read exactly one response, so the next request on the connection starts clean.
    /// </summary>
    /// <remarks>
    /// FRAMING-AWARE, because reading "until it stops" on a keep-alive connection
    /// reads until the timeout and the test then takes four seconds per request. It
    /// handles the two framings the server emits — a declared length and chunked —
    /// and nothing else, which is all the server can produce.
    /// </remarks>
    private static async Task<string> ReadOneResponseAsync(Stream stream, int timeoutMs)
    {
        var text = new StringBuilder();
        var buffer = new byte[1];

        using var deadline = new CancellationTokenSource(timeoutMs);

        // Headers, one byte at a time: correct, and irrelevantly slow for a response
        // of a few hundred bytes in a test.
        while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, deadline.Token);

            if (read == 0)
            {
                return text.ToString();
            }

            text.Append((char)buffer[0]);
        }

        var headers = text.ToString();

        if (TryContentLength(headers, out var length))
        {
            await ReadExactlyAsync(stream, text, length, deadline.Token);
            return text.ToString();
        }

        if (headers.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase))
        {
            while (true)
            {
                var line = await ReadLineAsync(stream, deadline.Token);
                text.Append(line).Append("\r\n");

                var size = Convert.ToInt32(line.Split(';')[0].Trim(), 16);

                if (size == 0)
                {
                    // The trailer section, terminated by a blank line.
                    var trailer = await ReadLineAsync(stream, deadline.Token);
                    text.Append(trailer).Append("\r\n");
                    break;
                }

                await ReadExactlyAsync(stream, text, size + 2, deadline.Token);
            }
        }

        return text.ToString();
    }

    private static async Task ReadExactlyAsync(Stream stream, StringBuilder text, int count, CancellationToken token)
    {
        var buffer = new byte[count];
        var filled = 0;

        while (filled < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(filled, count - filled), token);

            if (read == 0)
            {
                break;
            }

            filled += read;
        }

        text.Append(Encoding.ASCII.GetString(buffer, 0, filled));
    }

    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken token)
    {
        var line = new StringBuilder();
        var buffer = new byte[1];

        while (true)
        {
            var read = await stream.ReadAsync(buffer, token);

            if (read == 0)
            {
                break;
            }

            if (buffer[0] == '\n')
            {
                break;
            }

            if (buffer[0] != '\r')
            {
                line.Append((char)buffer[0]);
            }
        }

        return line.ToString();
    }

    private static bool TryContentLength(string headers, out int length)
    {
        length = 0;

        foreach (var line in headers.Split("\r\n"))
        {
            if (!line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return int.TryParse(line.AsSpan("Content-Length:".Length).Trim(), out length);
        }

        return false;
    }

    private static int Find(byte[] haystack, ReadOnlySpan<byte> needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
            {
                return i;
            }
        }

        return -1;
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        _certificate.Dispose();
    }
}
