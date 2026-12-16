using System.Net;
using System.Net.Http.Headers;
using System.Text;
using smodr.Services;

namespace smodr.Tests.Services;

/// <summary>
///     <see cref="HttpPlaylistSource" /> judges a response before reading it, and reads no more than the cap. Ported
///     from shoutkit-android#383's <c>OkHttpPlaylistSourceTest</c> and the extension's fetch cases, over an
///     <see cref="HttpMessageHandler" /> fake: nothing here touches the network.
/// </summary>
[TestClass]
public sealed class HttpPlaylistSourceTests
{
    private static readonly Uri _url = new("https://radio.example/listen.pls");

    private static async Task<PlaylistResponse> FetchAsync(Func<HttpRequestMessage, HttpResponseMessage> respond,
        Uri? url = null)
    {
        using var handler = new FakeHandler(respond);
        using var client = new HttpClient(handler);
        return await new HttpPlaylistSource(client, "test").FetchAsync(url ?? _url, CancellationToken.None);
    }

    private static HttpResponseMessage Text(HttpRequestMessage request, string text, string? type = "audio/x-scpls",
        HttpStatusCode status = HttpStatusCode.OK)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        if (type is not null)
        {
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        }

        return new HttpResponseMessage(status) { Content = content, RequestMessage = request };
    }

    private static HttpResponseMessage Endless(HttpRequestMessage request, EndlessStream body, string type,
        long? contentLength = null)
    {
        var content = new StreamContent(body);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        content.Headers.ContentLength = contentLength;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request };
    }

    [TestMethod]
    public async Task APlaylistBodyComesBackWithItsFinalUrl()
    {
        var moved = new Uri("https://cdn.example/listen.pls");
        var result = await FetchAsync(request =>
        {
            Assert.AreEqual("test", request.Headers.UserAgent.ToString());
            // What a redirect-following handler leaves on the response.
            request.RequestUri = moved;
            return Text(request, "[playlist]\nFile1=https://a.example/s");
        });
        Assert.AreEqual(new PlaylistResponse.Body("[playlist]\nFile1=https://a.example/s", moved), result);
    }

    [TestMethod]
    public async Task AFinalUrlThePlayerMayNotOpenIsNotUsedAsTheBase()
    {
        var result = await FetchAsync(request =>
        {
            request.RequestUri = new Uri("ftp://cdn.example/listen.pls");
            return Text(request, "live.mp3");
        });
        Assert.AreEqual(_url, ((PlaylistResponse.Body)result).FinalUrl);
    }

    [TestMethod]
    public async Task AudioIsTheStreamItselfAndIsNotRead()
    {
        using var endless = new EndlessStream(0);
        Assert.AreEqual(PlaylistResponse.Media, await FetchAsync(request => Endless(request, endless, "audio/mpeg")));
        Assert.AreEqual(0L, endless.Served);
        Assert.IsTrue(endless.Closed);
    }

    [TestMethod]
    public async Task BinaryFirstBytesAreAMislabelledStream()
    {
        using var endless = new EndlessStream(0);
        Assert.AreEqual(PlaylistResponse.Media,
            await FetchAsync(request => Endless(request, endless, "application/octet-stream")));
        Assert.IsLessThanOrEqualTo(StreamPlaylists.MaximumBytes + 1L, endless.Served);
        Assert.IsTrue(endless.Closed);
    }

    [TestMethod]
    public async Task APlaylistNamedUrlThatTurnsOutToBeAudioIsAStream()
    {
        // The extension's '\u0000ID3' body under application/octet-stream.
        using var endless = new EndlessStream(Encoding.UTF8.GetBytes("\u0000ID3"));
        Assert.AreEqual(PlaylistResponse.Media,
            await FetchAsync(request => Endless(request, endless, "application/octet-stream")));
    }

    [TestMethod]
    public async Task AnEndlessTextBodyStopsAtTheCap()
    {
        using var endless = new EndlessStream((byte)'x');
        Assert.AreEqual(PlaylistResponse.TooLarge,
            await FetchAsync(request => Endless(request, endless, "audio/x-mpegurl")));
        Assert.IsLessThanOrEqualTo(StreamPlaylists.MaximumBytes + EndlessStream.Chunk, endless.Served);
        Assert.IsTrue(endless.Closed);
    }

    [TestMethod]
    public async Task ADeclaredContentLengthOverTheCapIsRefusedWithoutReading()
    {
        using var endless = new EndlessStream((byte)'x');
        Assert.AreEqual(PlaylistResponse.TooLarge, await FetchAsync(request =>
            Endless(request, endless, "audio/x-scpls", StreamPlaylists.MaximumBytes + 1L)));
        Assert.AreEqual(0L, endless.Served);
    }

    [TestMethod]
    public async Task ErrorsPagesAndRefusalsAreUnreachable()
    {
        Assert.AreEqual(PlaylistResponse.Unreachable,
            await FetchAsync(request => Text(request, "File1=https://a.example/s", status: HttpStatusCode.NotFound)));
        Assert.AreEqual(PlaylistResponse.Unreachable,
            await FetchAsync(request => Text(request, "<html>Login</html>", "text/html")));
        Assert.AreEqual(PlaylistResponse.Unreachable,
            await FetchAsync(_ => throw new HttpRequestException("reset https://radio.example/listen.pls")));
        Assert.AreEqual(PlaylistResponse.Unreachable,
            await FetchAsync(_ => throw new InvalidOperationException("never"), new Uri("mms://a.example/x.asx")));
        Assert.AreEqual(PlaylistResponse.Unreachable,
            await FetchAsync(_ => throw new InvalidOperationException("never"),
                new Uri("https://user:pw@a.example/x.pls")));
    }

    [TestMethod]
    public async Task APlaylistTypeWinsOverAnHtmlLookingBody()
    {
        const string Asx = "<ASX><ENTRY><REF HREF=\"https://a.example/s\"/></ENTRY></ASX>";
        Assert.AreEqual(new PlaylistResponse.Body(Asx, _url),
            await FetchAsync(request => Text(request, Asx, "video/x-ms-asf")));
    }

    [TestMethod]
    public async Task TheDeadlineEndsAStalledBody()
    {
        using var handler = new FakeHandler(request =>
        {
            var content = new StreamContent(new StalledStream());
            content.Headers.ContentType = MediaTypeHeaderValue.Parse("audio/x-scpls");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request };
        });
        using var client = new HttpClient(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        Assert.AreEqual(PlaylistResponse.Unreachable,
            await new HttpPlaylistSource(client).FetchAsync(_url, deadline.Token));
    }

    [TestMethod]
    public async Task AResolverOverHttpResolvesNestedRelativeEntries()
    {
        using var handler = new FakeHandler(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://radio.example/a.m3u" => Text(request, "nested/b.pls", "audio/x-mpegurl"),
            "https://radio.example/nested/b.pls" => Text(request,
                "[playlist]\r\nFile1=https://dead.example/s\r\nFile2=https://ok.example/s.mp3\r\n"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request }
        });
        using var client = new HttpClient(handler);
        var resolution = await new PlaylistResolver(new HttpPlaylistSource(client))
            .ResolveAsync(new Uri("https://radio.example/a.m3u"));
        CollectionAssert.AreEqual(new[] { new Uri("https://dead.example/s"), new Uri("https://ok.example/s.mp3") },
            ((PlaylistResolution.Streams)resolution).Urls.ToArray());
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(respond(request));
        }
    }

    /// <summary>Serves its pattern forever, counting what was read and whether it was closed.</summary>
    private sealed class EndlessStream(byte[] pattern) : Stream
    {
        public const long Chunk = 8192;
        private long _position;

        public EndlessStream(byte fill) : this([fill]) { }

        public long Served { get; private set; }
        public bool Closed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var length = (int)Math.Min(count, Chunk);
            for (var index = 0; index < length; index++)
            {
                buffer[offset + index] = pattern[(int)(_position++ % pattern.Length)];
            }

            Served += length;
            return length;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var length = (int)Math.Min(buffer.Length, Chunk);
            var span = buffer.Span;
            for (var index = 0; index < length; index++)
            {
                span[index] = pattern[(int)(_position++ % pattern.Length)];
            }

            Served += length;
            return ValueTask.FromResult(length);
        }

        protected override void Dispose(bool disposing)
        {
            Closed = true;
            base.Dispose(disposing);
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>A body whose bytes never come; only cancellation ends a read.</summary>
    private sealed class StalledStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }
    }
}
