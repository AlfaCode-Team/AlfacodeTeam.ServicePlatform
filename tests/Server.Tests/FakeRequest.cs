using System.IO.Pipelines;
using Hkm.Plugin.Http.Api.Contracts;

namespace ServerTests;

/// <summary>
/// An <see cref="IHttpRequest"/> built from named header values.
/// </summary>
/// <remarks>
/// For the handshake tests, which are about reading headers and nothing else. The
/// protocol-level behaviour is tested over a real socket in
/// <see cref="Unit.HttpProtocolTests"/> — a fake that answers whatever the test
/// expected cannot find a framing bug.
/// </remarks>
internal sealed class FakeRequest : IHttpRequest
{
    private readonly HeaderDictionary _headers = new(8);
    private bool _built;

    public string? Upgrade { get; init; }

    public string? Connection { get; init; }

    public string? Key { get; init; } = "dGhlIHNhbXBsZSBub25jZQ==";

    public string? Version { get; init; } = "13";

    public string? Origin { get; init; }

    public string? Protocols { get; init; }

    public string Method { get; init; } = "GET";

    public string RawTarget => "/ws";

    public string Path => "/ws";

    public string QueryString => string.Empty;

    public string Protocol => "HTTP/1.1";

    public HeaderDictionary Headers
    {
        get
        {
            if (_built)
            {
                return _headers;
            }

            _built = true;

            Set("Upgrade", Upgrade);
            Set("Connection", Connection);
            Set("Sec-WebSocket-Key", Key);
            Set("Sec-WebSocket-Version", Version);
            Set("Origin", Origin);
            Set("Sec-WebSocket-Protocol", Protocols);

            return _headers;
        }
    }

    public PipeReader Body => throw new NotSupportedException("The handshake tests do not read a body.");

    public bool HasBody => false;

    public long? ContentLength => null;

    public string? ContentType => null;

    public string Host => "test";

    public bool IsSecure => false;

    public IReadOnlyDictionary<string, string> Query { get; } =
        new Dictionary<string, string>(0, StringComparer.Ordinal);

    public ValueTask<string> ReadBodyAsStringAsync(int maxBytes = 1024 * 1024, CancellationToken cancellationToken = default) =>
        new(string.Empty);

    private void Set(string name, string? value)
    {
        if (value is not null)
        {
            _headers.Add(name, value);
        }
    }
}
