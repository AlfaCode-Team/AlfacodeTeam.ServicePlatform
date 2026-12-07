using System.Net;
using System.Net.Sockets;
using System.Text;
using Hkm.Plugin.Http;
using Hkm.Plugin.Http.Api.Contracts;
using Hkm.Plugin.Http.Protocol;
using Hkm.Plugin.Transport;
using Hkm.Plugin.Transport.Api.Contracts;

namespace ServerTests;

/// <summary>
/// A real server on a real socket, bound to an OS-chosen port.
/// </summary>
/// <remarks>
/// <para>
/// AN ACTUAL SOCKET, NOT AN IN-MEMORY PIPE PAIR. Every integration bug this suite
/// pins was invisible to a unit test: a body reader that never reported completion, a
/// keep-alive promise broken on the thousandth request, a close frame discarded by an
/// abort. All three are about what one end does when the other end does something at
/// a particular moment, and a mock does whatever the test author expected.
/// </para>
/// <para>
/// PORT 0 LETS THE OS CHOOSE, so tests run concurrently and on a developer's machine
/// where 8080 is already something else. The chosen port is only knowable from the
/// bound socket, which is why <see cref="ITransportServer.BoundEndPoints"/> exists.
/// </para>
/// </remarks>
internal sealed class TestServer : IAsyncDisposable
{
    private readonly ITransportServer _server;

    private TestServer(ITransportServer server, int port)
    {
        _server = server;
        Port = port;
    }

    public int Port { get; }

    public static async Task<TestServer> StartAsync(HttpDelegate pipeline, HttpLimits? limits = null)
    {
        var options = new TransportOptions();
        options.EndPoints.Clear();
        options.EndPoints.Add(new IPEndPoint(IPAddress.Loopback, 0));

        var server = TransportFactory.Create(options);
        await server.StartAsync(new Http1ConnectionHandler(pipeline, limits));

        var bound = (IPEndPoint)server.BoundEndPoints[0];
        return new TestServer(server, bound.Port);
    }

    /// <summary>Send raw bytes and read everything the server sends back.</summary>
    /// <remarks>
    /// RAW, so a test can send what a client library would refuse to: two Host
    /// headers, a Content-Length and a Transfer-Encoding together, a request line with
    /// no method. Those are the requests that matter most and the ones no HTTP client
    /// will produce.
    /// </remarks>
    public async Task<string> SendRawAsync(string request, int timeoutMs = 4000)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, Port);
        client.ReceiveTimeout = timeoutMs;

        var stream = client.GetStream();
        var bytes = Encoding.ASCII.GetBytes(request);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();

        return await ReadAllAsync(stream, timeoutMs);
    }

    /// <summary>Send several requests on ONE connection and return everything read back.</summary>
    public async Task<string> SendPipelinedAsync(string request, int timeoutMs = 4000)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, Port);
        client.ReceiveTimeout = timeoutMs;

        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        await stream.FlushAsync();

        return await ReadAllAsync(stream, timeoutMs);
    }

    /// <summary>A keep-alive conversation: send, read one response, repeat.</summary>
    public async Task<List<string>> ConverseAsync(IEnumerable<string> requests, int timeoutMs = 4000)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, Port);
        client.ReceiveTimeout = timeoutMs;

        var stream = client.GetStream();
        var responses = new List<string>();
        var buffer = new byte[64 * 1024];
        var pending = string.Empty;

        foreach (var request in requests)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
            await stream.FlushAsync();

            // Read until a complete response is in hand. "Complete" is decided by the
            // framing the server chose — a declared length, or the chunked terminator.
            while (true)
            {
                var complete = TryTakeResponse(ref pending, out var response);

                if (complete)
                {
                    responses.Add(response);
                    break;
                }

                using var timeout = new CancellationTokenSource(timeoutMs);
                int read;

                try
                {
                    read = await stream.ReadAsync(buffer, timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    responses.Add(pending + "\n<<TIMED OUT>>");
                    return responses;
                }

                if (read == 0)
                {
                    responses.Add(pending + "\n<<CLOSED>>");
                    return responses;
                }

                pending += Encoding.ASCII.GetString(buffer, 0, read);
            }
        }

        return responses;
    }

    private static bool TryTakeResponse(ref string pending, out string response)
    {
        response = string.Empty;

        var headerEnd = pending.IndexOf("\r\n\r\n", StringComparison.Ordinal);

        if (headerEnd < 0)
        {
            return false;
        }

        var headers = pending[..headerEnd];
        var bodyStart = headerEnd + 4;

        if (headers.Contains("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase))
        {
            var terminator = pending.IndexOf("0\r\n\r\n", bodyStart, StringComparison.Ordinal);

            if (terminator < 0)
            {
                return false;
            }

            response = pending[..(terminator + 5)];
            pending = pending[(terminator + 5)..];
            return true;
        }

        var length = 0;

        foreach (var line in headers.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                _ = int.TryParse(line[15..].Trim(), out length);
            }
        }

        if (pending.Length < bodyStart + length)
        {
            return false;
        }

        response = pending[..(bodyStart + length)];
        pending = pending[(bodyStart + length)..];
        return true;
    }

    private static async Task<string> ReadAllAsync(NetworkStream stream, int timeoutMs)
    {
        var builder = new StringBuilder();
        var buffer = new byte[16 * 1024];
        using var timeout = new CancellationTokenSource(timeoutMs);

        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, timeout.Token);

                if (read == 0)
                {
                    break;
                }

                builder.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }
        }
        catch (OperationCanceledException)
        {
            // A keep-alive connection stays open, so the read ends on the deadline
            // rather than on a close. Whatever arrived is the response.
        }
        catch (IOException)
        {
        }

        return builder.ToString();
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}
