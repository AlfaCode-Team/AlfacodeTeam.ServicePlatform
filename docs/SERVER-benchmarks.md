# Server benchmarks

**Written for:** whoever has to decide whether to deploy this, and needs the numbers
rather than the claim.

Measured 2026-10-30 on an 8-core Apple Silicon machine, macOS 27.0, .NET 10.0.403,
Release build, loopback. Load generator: `ab` (ApacheBench 2.3) with `-k`.

Everything below is a number from a run on this machine. Where a figure is a limit of
the measurement rather than of the server, it says so.

---

## The headline, stated plainly

**This server did not beat nginx.** On the same file, the same machine and the same
load generator, nginx with 8 workers served ~11% more requests per second and used
about one seventh of the memory.

| | throughput | memory |
|---|---|---|
| nginx 1.31.7, 8 workers | **135,100 req/s** | **23 MB** (master + 8 workers) |
| this server, 1 process | **122,000 req/s** | **116 MB** (GC-tuned) / 157 MB (default) |

That is a good result for a from-scratch HTTP server — same order of magnitude as the
reference implementation, on a protocol it is easy to be ten times slower at. It is
not the result the brief asked for, and the memory gap is not closeable by tuning:
see **Why the memory gap is structural** below.

---

## Method

`ab` saturates before the server does, so a single `ab` process measures `ab`. Two
concurrent generators at `c=200` each were used for every figure in the table above;
the single-generator figures are given separately and are lower for that reason.

The .NET server was warmed with 300,000 requests before measuring. Tiered JIT
promotes hot methods over the first few hundred thousand calls, so a freshly started
process measures the interpreter tier: the same server read **77,000 req/s** cold and
**122,000 req/s** warm. Any .NET benchmark without a warmup phase is measuring
startup.

```
nginx.conf: worker_processes auto; access_log off; sendfile on; tcp_nodelay on;
            keepalive_requests 100000; open_file_cache max=1000 inactive=60s;
```

---

## Single load generator, c=200..400

`ab` is the ceiling here, not the server. Included because it is the number most
people will reproduce first.

| Endpoint | req/s | Notes |
|---|---|---|
| `/hello` (12-byte `Content-Length` body, no middleware) | 116,845 at c=300 | transport + HTTP only |
| `/api/posts` (JSON, 5 middleware composed) | 90,650 | full pipeline |
| `/` (template + layout render) | 61,215 | parsed once, rendered per request |
| `/assets/site.css` (static, memory cache) | 76,852 | |
| `/assets/site.css` (static, before the memory cache) | 39,139 | an open/read/close per request |

Zero failed requests at every level, up to c=500.

### `ab` and chunked keep-alive

`ab` cannot handle a chunked response on a keep-alive connection: it stalls and
reports `apr_pollset_poll: timeout expired`. This cost an hour of chasing a bug that
was not there — the server's chunked keep-alive is correct, verified with a
hand-written client that read 1,000 chunked responses on one connection and then
observed the announced close.

If you benchmark this server, **declare `Content-Length`** on the endpoint under test,
or use a load generator that speaks chunked.

---

## What the static-file memory cache bought

Serving a 774-byte stylesheet was doing an open, a read and a close per request, plus
renting a 64 KB pooled buffer to move 774 bytes.

| | req/s |
|---|---|
| before | 39,139 |
| after | 76,852 |

**1.96×**, for a bounded cache keyed on path + ETag. The ETag is `(mtime, size)` — the
same pair that decides a 304 — so a changed file is a cache *miss* rather than a stale
hit, and the cache can never serve bytes that disagree with the ETag the client was
given. Budget is a byte count (default 8 MB), not an entry count, because the entries
are files of wildly different sizes.

---

## Compression

`/api/large`, a 149,787-byte generated JSON array:

| | bytes on the wire |
|---|---|
| uncompressed | 149,787 |
| gzip (`CompressionLevel.Fastest`) | 16,581 |
| brotli (`CompressionLevel.Fastest`) | 5,733 |

Brotli is **26×** smaller here. The level is `Fastest` rather than `Optimal` on
purpose: this runs per request, and Optimal buys a few percent of size for several
times the CPU that is otherwise serving the next request. Pre-compressing at build
time — which `http.static` serves automatically from a `.br` or `.gz` sibling — is
strictly better where the content is a file.

---

## Memory

| | RSS |
|---|---|
| idle, before any request | 95.9 MB |
| after 150,000 requests | 101.6 MB |
| after 1,000 concurrent connections | 96.0 MB (unchanged) |
| GC-tuned (see below), warm, after 360,000 requests | 116.5 MB |
| nginx, master + 8 workers, after 180,000 requests | 23.0 MB |

**Memory is flat under load**, which is the property that actually matters for a
process meant to run for weeks: 1,000 concurrent connections moved RSS by 0.1 MB, and
150,000 requests moved it by 6 MB. There is no per-request or per-connection leak.
That is what the per-connection design buys — pooled pipe segments returned to the
pool, a request/response/context triple allocated once per connection and reset
between requests, and a bounded cache.

### GC tuning, which is free

```
DOTNET_gcServer=0  DOTNET_gcConcurrent=0  DOTNET_GCConserveMemory=9
DOTNET_GCHeapHardLimit=0x4000000
```

**157 MB → 116.5 MB, with no throughput cost** (122,800 req/s tuned vs 122,000
untuned — within noise). Worth setting on any deployment of this.

### Why the memory gap is structural

nginx is a C program whose resident size is its own code plus its buffers: ~2 MB per
worker. This is a .NET program, and its floor is the CLR, the JIT, the type system
metadata and the GC heap — ~95 MB before a single request is served. The server's own
per-request cost is small (6 MB across 150,000 requests), so there is nothing left to
optimise: **the gap is the runtime, not the code.**

Two things would move it, and both have a cost worth knowing:

- **NativeAOT** would remove the JIT and most of the metadata, plausibly reaching
  20–40 MB. It is **incompatible with this kernel as written**: modules are loaded and
  handlers invoked by reflection, which the trimmer cannot see. Making it work means a
  source generator for module registration — a real piece of work, not a flag.
- **`PublishReadyToRun`** would remove the cold-start penalty (the 77k → 122k warmup
  gap) without breaking reflection. It does not reduce steady-state memory much.

If a deployment's constraint is memory per instance, nginx in front of this server for
static files is the honest architecture, and that is also what the plugin split allows:
leave `http.static` out and the static-file code is not in the process.

---

## Correctness verified alongside the throughput

Benchmarks on a server that answers wrongly are meaningless, so each of these was
checked against the running server, not only in the test suite:

- keep-alive: 1,000 requests on one connection, then an **announced** `Connection: close`
- pipelining: a POST body read, then a GET on the same connection parsed from the right byte
- chunked: byte-exact 1 MB round trip, and a 1 MB `Content-Length` round trip
- HEAD: headers present, body absent
- conditional requests: ETag → 304 with no body and no `Content-Length`
- ranges: `206` with `Content-Range`, suffix ranges, `416` past the end, multi-range answered whole
- pre-compressed static: `.gz` sibling served with `Vary` and the **same** ETag as the plain file
- WebSockets: handshake, text, binary, ping/pong handled internally, fragment reassembly,
  a 40 KB message spanning read segments, close handshake with the code echoed
- WebSocket protocol violations: 7 cases, each refused with the right close code
  (1002 unmasked / reserved bits / non-minimal length / fragmented control / orphan
  continuation, 1007 invalid UTF-8, 1009 oversized frame)
- request smuggling: `CL`+`TE`, two `Host` headers, space before colon, obs-fold — all 400
- traversal: `..%2F..%2F` → 400; a sibling-prefix directory unreachable
- limits: 413 on an oversized declared body, 414 on a long request line, 431 on too many headers
- slow loris: a connection that sends a partial header and stops is closed

`dotnet run --project tests/Server.Tests` — 125 tests, all passing, several of them
regression tests for bugs found during this work and named as such.

TLS was verified the same way, against a real handshake rather than a stand-in: a
request served and reported as secure, the negotiated version and ALPN reaching the
handler, keep-alive across three requests on one handshake, a 600 KB body byte-exact
(the multi-segment path, where `SslStream` has no vectored write and each pipe
segment becomes its own TLS record), SNI capture and per-host certificate selection
with one-label wildcard matching, both schemes served on one port by first-byte
sniffing, a plaintext probe refused without taking the listener down, and a
connection that completes no handshake being closed rather than held.

---

## What has not been measured

Stated so that nothing here is read as covering it:

- **TLS is not benchmarked.** There IS a TLS plugin now (`net.tls`), and every number
  above is still plaintext HTTP — none of them was re-measured over TLS. Expect the
  picture to change in two distinct ways, and do not infer either from the figures
  above: a handshake per *new* connection (asymmetric crypto, on the order of
  hundreds of microseconds, which dominates a benchmark of short connections and
  disappears on a keep-alive one), and a per-byte symmetric cost on every request.
  Memory also rises: TLS adds a SECOND set of pipes per connection — encrypted bytes
  land in the transport's buffers, decrypted bytes in the TLS layer's — so the
  per-connection buffer budget roughly doubles.
- **No HTTP/2 or HTTP/3.** HTTP/1.1 only. A browser loading forty assets over HTTP/2
  behaves quite differently from this benchmark.
- **Loopback only.** No real network, so no packet loss, no RTT, no congestion
  control. Real latency figures need a real link.
- **One file size.** 774 bytes. Large-file serving (where `sendfile` matters and nginx
  has a structural advantage) was not measured.
- **Not profiled.** No allocation profiler or CPU sampler was run; the design
  decisions are reasoned from what the source provably allocates, and the numbers
  above are end-to-end throughput.
- **One machine, one OS.** macOS on Apple Silicon. Linux `epoll` behaviour under high
  connection counts is where a server like this is normally deployed and was not
  tested.
