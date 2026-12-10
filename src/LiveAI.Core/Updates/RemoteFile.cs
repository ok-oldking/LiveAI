using System.Net;
using System.Net.Http.Headers;

namespace LiveAI.Core.Updates;

/// <summary>The range update cannot be done; the caller downloads the whole package instead.</summary>
public class RangeUpdateException(string message) : Exception(message);

/// <summary>The server sent the whole file instead of the range that was asked for.</summary>
public sealed class RangesUnsupportedException(string message) : RangeUpdateException(message);

/// <summary>So much changed that fetching it piece by piece is no better than the whole package.</summary>
public sealed class TooMuchChangedException(string message) : RangeUpdateException(message);

/// <summary>A file somewhere that parts of can be read without reading the rest.</summary>
public interface IRemoteFile
{
    long Length { get; }

    /// <summary>Reads exactly <paramref name="count"/> bytes at <paramref name="offset"/>.</summary>
    Task<byte[]> ReadAsync(long offset, int count, CancellationToken token = default);

    /// <summary>Opens a stream over <paramref name="count"/> bytes at <paramref name="offset"/>.</summary>
    Task<Stream> OpenAsync(long offset, long count, CancellationToken token = default);
}

/// <summary>
/// A file on an HTTP server, read with range requests. GitHub's release downloads and MirrorChyan's
/// links answer them; a server that does not gets a <see cref="RangesUnsupportedException"/>, which
/// sends the updater back to downloading the whole package.
/// </summary>
public sealed class HttpRemoteFile : IRemoteFile
{
    private readonly HttpClient _http;
    private readonly string _url;

    private HttpRemoteFile(HttpClient http, string url, long length)
    {
        _http = http;
        _url = url;
        Length = length;
    }

    public long Length { get; }

    /// <summary>
    /// Asks for the first byte, which both tells the file's length and proves the server ranges it.
    /// </summary>
    public static async Task<HttpRemoteFile> OpenAsync(HttpClient http, string url, CancellationToken token = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        GitHubReleases.Identify(request);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw new RangesUnsupportedException($"{new Uri(url).Host} ignored a range request (HTTP {(int)response.StatusCode}).");

        var length = response.Content.Headers.ContentRange?.Length;
        if (length is null or <= 0)
            throw new RangesUnsupportedException($"{new Uri(url).Host} did not say how large the package is.");

        return new HttpRemoteFile(http, url, length.Value);
    }

    public async Task<byte[]> ReadAsync(long offset, int count, CancellationToken token = default)
    {
        await using var stream = await OpenAsync(offset, count, token).ConfigureAwait(false);
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, token).ConfigureAwait(false);
        return buffer;
    }

    public async Task<Stream> OpenAsync(long offset, long count, CancellationToken token = default)
    {
        if (offset < 0 || count <= 0 || offset + count > Length)
            throw new ArgumentOutOfRangeException(nameof(offset), $"Asked for {count} bytes at {offset} of a {Length}-byte package.");

        using var request = new HttpRequestMessage(HttpMethod.Get, _url);
        GitHubReleases.Identify(request);
        request.Headers.Range = new RangeHeaderValue(offset, offset + count - 1);
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        try
        {
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.PartialContent)
                throw new RangesUnsupportedException($"{new Uri(_url).Host} sent the whole package instead of the range asked for.");
            // Taking the stream keeps the response alive; disposing the stream ends the request.
            return new ResponseStream(response, await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Keeps the response alive for as long as its content is being read.</summary>
    private sealed class ResponseStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => inner.ReadAsync(buffer, token);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>A local file read the same way, for tests and for a package already on disk.</summary>
public sealed class LocalRemoteFile(string path) : IRemoteFile
{
    public long Length { get; } = new FileInfo(path).Length;

    public async Task<byte[]> ReadAsync(long offset, int count, CancellationToken token = default)
    {
        var buffer = new byte[count];
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        stream.Position = offset;
        await stream.ReadExactlyAsync(buffer, token).ConfigureAwait(false);
        return buffer;
    }

    public Task<Stream> OpenAsync(long offset, long count, CancellationToken token = default)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        stream.Position = offset;
        return Task.FromResult<Stream>(new WindowStream(stream, count));
    }

    /// <summary>The first <paramref name="count"/> bytes from where the stream stands.</summary>
    private sealed class WindowStream(Stream inner, long count) : Stream
    {
        private readonly long _count = count;
        private long _left = count;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _count;
        public override long Position { get => _count - _left; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int size) => Read(buffer.AsSpan(offset, size));

        public override int Read(Span<byte> buffer)
        {
            if (_left <= 0) return 0;
            var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
            _left -= read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (_left <= 0) return 0;
            var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _left)], token).ConfigureAwait(false);
            _left -= read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int size) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
