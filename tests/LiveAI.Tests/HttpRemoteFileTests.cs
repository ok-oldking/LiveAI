using System.Net;
using System.Net.Http.Headers;
using LiveAI.Core.Updates;

namespace LiveAI.Tests;

/// <summary>
/// Reading parts of a package over HTTP, and what happens on a server that will not do it.
/// </summary>
public class HttpRemoteFileTests
{
    private static readonly byte[] Body = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();

    /// <summary>A server that answers range requests, as GitHub's downloads and MirrorChyan do.</summary>
    private sealed class RangingServer : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var range = request.Headers.Range?.Ranges.FirstOrDefault();
            if (range?.From is not { } from) return Task.FromResult(Whole());

            var to = (int)Math.Min(range.To ?? Body.Length - 1, Body.Length - 1);
            var slice = Body[(int)from..(to + 1)];
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(slice) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, Body.Length);
            return Task.FromResult(response);
        }

        private static HttpResponseMessage Whole() =>
            new(HttpStatusCode.OK) { Content = new ByteArrayContent(Body) };
    }

    /// <summary>A server that ignores Range and sends the whole file.</summary>
    private sealed class PlainServer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Body) });
    }

    [Fact]
    public async Task A_range_is_read_without_the_rest_of_the_file()
    {
        var server = new RangingServer();
        using var http = new HttpClient(server);

        var file = await HttpRemoteFile.OpenAsync(http, "https://example.invalid/LiveAI-v1.0.0-full.zip");
        Assert.Equal(Body.Length, file.Length);

        var middle = await file.ReadAsync(100, 10);
        Assert.Equal(Body[100..110], middle);
        // One request to open the file, one for the read: nothing else was downloaded.
        Assert.Equal(2, server.Requests);
    }

    [Fact]
    public async Task A_server_that_ignores_ranges_says_so_instead_of_pretending()
    {
        using var http = new HttpClient(new PlainServer());

        // Not "the first byte is the whole file": the updater has to know to download the package instead.
        await Assert.ThrowsAsync<RangesUnsupportedException>(() =>
            HttpRemoteFile.OpenAsync(http, "https://example.invalid/LiveAI-v1.0.0-full.zip"));
    }

    [Fact]
    public async Task Reading_past_the_end_is_refused_before_a_request_is_made()
    {
        using var http = new HttpClient(new RangingServer());
        var file = await HttpRemoteFile.OpenAsync(http, "https://example.invalid/LiveAI-v1.0.0-full.zip");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => file.ReadAsync(900, 200));
    }
}
