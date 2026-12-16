using Microsoft.Extensions.Time.Testing;
using smodr.Services;
using smodr.Tests.Fixtures;

namespace smodr.Tests.Services;

/// <summary>
///     <see cref="PlaylistResolver" />'s limits, ported from shoutkit-android#383's <c>PlaylistResolverTest</c> and the
///     extension's <c>resolveStreams</c> cases (shoutkit-browser-extension#287) over a fake network and clock.
/// </summary>
[TestClass]
public sealed class PlaylistResolverTests
{
    private static readonly Uri _top = new("https://radio.example/listen.pls");

    private readonly FakeTimeProvider _clock = new();

    private PlaylistResolver Resolver(FakeNetwork network, int maximumEntries = PlaylistResolver.MaximumEntries)
    {
        return new PlaylistResolver(network, _clock, maximumEntries: maximumEntries);
    }

    private static PlaylistResponse.Body Body(string text, string finalUrl)
    {
        return new PlaylistResponse.Body(text, new Uri(finalUrl));
    }

    private static PlaylistResolution.Streams Streams(params string[] urls)
    {
        return new PlaylistResolution.Streams(urls.Select(static url => new Uri(url)).ToArray());
    }

    private static PlaylistResolution.Failed Failed(PlaylistFailure reason)
    {
        return new PlaylistResolution.Failed(reason);
    }

    [TestMethod]
    public async Task TurnsAPlsIntoItsStreamsAtMostFive()
    {
        var network = new FakeNetwork { [_top] = Body(PlaylistFixture.Read("somafm-groovesalad.pls"), _top.AbsoluteUri) };
        var result = (PlaylistResolution.Streams)await Resolver(network).ResolveAsync(_top);
        Assert.HasCount(PlaylistResolver.MaximumEntries, result.Urls);
        Assert.AreEqual(new Uri("https://ice1.somafm.com/groovesalad-128-mp3"), result.Urls[0]);
    }

    [TestMethod]
    public async Task AServerThatSendsAudioAtAPlaylistNameIsTheStream()
    {
        var network = new FakeNetwork { [_top] = PlaylistResponse.Media };
        Assert.AreEqual(PlaylistResolution.NotPlaylist, await Resolver(network).ResolveAsync(_top));
    }

    [TestMethod]
    public async Task AUrlThePlayerMayNotOpenIsNeverRequested()
    {
        var network = new FakeNetwork();
        foreach (var url in new[] { "file:///media/x.pls", "http://user:pw@a.example/x.pls", "mms://a.example/x.asx" })
        {
            Assert.AreEqual(PlaylistResolution.NotPlaylist, await Resolver(network).ResolveAsync(new Uri(url)), url);
        }

        Assert.IsEmpty(network.Requests);
    }

    [TestMethod]
    public async Task FollowsNestedPlaylistsTwoLevelsDeepAndNoFurther()
    {
        var network = new FakeNetwork
        {
            [new Uri("https://a.example/0.m3u")] = Body("https://a.example/1.pls", "https://a.example/0.m3u"),
            [new Uri("https://a.example/1.pls")] =
                Body("[playlist]\nFile1=https://a.example/2.xspf", "https://a.example/1.pls"),
            [new Uri("https://a.example/2.xspf")] = Body(
                "<playlist><trackList><track><location>https://a.example/3.asx</location></track>" +
                "<track><location>https://a.example/two-deep.mp3</location></track></trackList></playlist>",
                "https://a.example/2.xspf"),
            [new Uri("https://a.example/3.asx")] = Body(
                "<asx><entry><ref href=\"https://a.example/too-deep.mp3\"/></entry></asx>", "https://a.example/3.asx")
        };
        Assert.AreEqual(Streams("https://a.example/two-deep.mp3"),
            await Resolver(network).ResolveAsync(new Uri("https://a.example/0.m3u")));
        CollectionAssert.DoesNotContain(network.Requests, "https://a.example/3.asx");
    }

    [TestMethod]
    public async Task TriesAtMostFiveEntriesNestedOnesIncluded()
    {
        var network = new FakeNetwork
        {
            [_top] = Body(string.Join("\n", Enumerable.Range(0, 40).Select(static index =>
                $"https://a.example/nested-{index}.m3u")), _top.AbsoluteUri)
        };
        for (var index = 0; index < 40; index++)
        {
            var url = $"https://a.example/nested-{index}.m3u";
            network[new Uri(url)] = Body(string.Join("\n", Enumerable.Range(0, 10).Select(inner =>
                $"https://a.example/{index}-{inner}.mp3")), url);
        }

        Assert.AreEqual(Streams("https://a.example/0-0.mp3", "https://a.example/0-1.mp3", "https://a.example/0-2.mp3",
            "https://a.example/0-3.mp3"), await Resolver(network).ResolveAsync(_top));
        Assert.HasCount(2, network.Requests);
    }

    [TestMethod]
    public async Task RejectsAPlaylistThatPointsToItself()
    {
        var network = new FakeNetwork
        {
            [_top] = Body($"[playlist]\nFile1={_top}\nFile2={_top}#again\nFile3=listen.pls", _top.AbsoluteUri)
        };
        Assert.AreEqual(Failed(PlaylistFailure.NoStream), await Resolver(network).ResolveAsync(_top));
        CollectionAssert.AreEqual(new[] { _top.AbsoluteUri }, network.Requests);
    }

    [TestMethod]
    public async Task APlaylistRedirectedElsewhereIsNotFetchedAgainFromItsNewHome()
    {
        const string Moved = "https://cdn.example/listen.pls";
        var network = new FakeNetwork { [_top] = Body($"[playlist]\nFile1={Moved}", Moved) };
        Assert.AreEqual(Failed(PlaylistFailure.NoStream), await Resolver(network).ResolveAsync(_top));
        CollectionAssert.AreEqual(new[] { _top.AbsoluteUri }, network.Requests);
    }

    [TestMethod]
    public async Task StopsALoopBetweenTwoPlaylists()
    {
        var network = new FakeNetwork
        {
            [new Uri("https://a.example/a.m3u")] = Body("https://a.example/b.m3u", "https://a.example/a.m3u"),
            [new Uri("https://a.example/b.m3u")] = Body("https://a.example/a.m3u", "https://a.example/b.m3u")
        };
        Assert.AreEqual(Failed(PlaylistFailure.NoStream),
            await Resolver(network).ResolveAsync(new Uri("https://a.example/a.m3u")));
        Assert.HasCount(2, network.Requests);
    }

    [TestMethod]
    public async Task ResolvesRelativeEntriesAgainstThePlaylistsFinalUrl()
    {
        var network = new FakeNetwork { [_top] = Body("live.mp3\n/root.aac", "https://cdn.example/lists/live.m3u") };
        Assert.AreEqual(Streams("https://cdn.example/lists/live.mp3", "https://cdn.example/root.aac"),
            await Resolver(network).ResolveAsync(_top));
    }

    [TestMethod]
    public async Task PlaysThroughARelativeNestedPlaylist()
    {
        // The extension's "plays through nested playlists": a relative entry names the next list.
        var network = new FakeNetwork
        {
            [new Uri("https://radio.example/a.m3u")] = Body("nested/b.xspf", "https://radio.example/a.m3u"),
            [new Uri("https://radio.example/nested/b.xspf")] = Body(PlaylistFixture.Read("icecast-mount.xspf"),
                "https://radio.example/nested/b.xspf")
        };
        Assert.AreEqual(Streams("http://icecast.example.org:8000/jazz-cafe.ogg?type=live&quality=high",
                "https://cdn.example.org/jazz-cafe.mp3?a=1&b=2"),
            await Resolver(network).ResolveAsync(new Uri("https://radio.example/a.m3u")));
    }

    [TestMethod]
    public async Task ABodyOverTheCapIsTooLarge()
    {
        var network = new FakeNetwork { [_top] = PlaylistResponse.TooLarge };
        Assert.AreEqual(Failed(PlaylistFailure.TooLarge), await Resolver(network).ResolveAsync(_top));
    }

    [TestMethod]
    public async Task ANestedPlaylistOverTheCapIsTooLargeWhenNothingElsePlays()
    {
        var nested = new Uri("https://a.example/big.pls");
        var network = new FakeNetwork
        {
            [_top] = Body(nested.AbsoluteUri, _top.AbsoluteUri),
            [nested] = PlaylistResponse.TooLarge
        };
        Assert.AreEqual(Failed(PlaylistFailure.TooLarge), await Resolver(network).ResolveAsync(_top));
    }

    [TestMethod]
    public async Task RealHlsAtAPlaylistNameIsPlayedAsHlsNeverReadAsAList()
    {
        var url = new Uri("https://a.example/bbc_radio_one.m3u");
        var network = new FakeNetwork { [url] = Body(PlaylistFixture.Read("bbc-hls-master.m3u8"), url.AbsoluteUri) };
        Assert.AreEqual(PlaylistResolution.Hls, await Resolver(network).ResolveAsync(url));
    }

    [TestMethod]
    public async Task APlainM3uNamedM3u8IsReadWhenItIsAnEntry()
    {
        // The extension reads a plain M3U saved as .m3u8; here an .m3u8 entry plays as HLS without a
        // request, and a list's body is checked for #EXT-X- before it is read as a list.
        var network = new FakeNetwork { [_top] = Body(PlaylistFixture.Read("icecast-mount.m3u8"), _top.AbsoluteUri) };
        Assert.AreEqual(Streams("http://icecast.example.org:8000/jazz-cafe.ogg"),
            await Resolver(network).ResolveAsync(_top));
    }

    [TestMethod]
    public async Task HlsEntriesArePlayedWithoutARequest()
    {
        var network = new FakeNetwork
        {
            [_top] = Body("[playlist]\nFile1=https://a.example/live/master.m3u8", _top.AbsoluteUri)
        };
        Assert.AreEqual(Streams("https://a.example/live/master.m3u8"), await Resolver(network).ResolveAsync(_top));
        CollectionAssert.AreEqual(new[] { _top.AbsoluteUri }, network.Requests);
    }

    [TestMethod]
    public async Task ANestedPlaylistThatIsHlsBecomesAStream()
    {
        var nested = new Uri("https://a.example/live.m3u");
        var network = new FakeNetwork
        {
            [_top] = Body(nested.AbsoluteUri, _top.AbsoluteUri),
            [nested] = Body(PlaylistFixture.Read("bbc-hls-master.m3u8"), nested.AbsoluteUri)
        };
        Assert.AreEqual(Streams(nested.AbsoluteUri), await Resolver(network).ResolveAsync(_top));
    }

    [TestMethod]
    public async Task ANestedPlaylistThatAnswersWithAudioIsAStream()
    {
        var nested = new Uri("https://a.example/listen.m3u");
        var network = new FakeNetwork { [_top] = Body(nested.AbsoluteUri, _top.AbsoluteUri), [nested] = PlaylistResponse.Media };
        Assert.AreEqual(Streams(nested.AbsoluteUri), await Resolver(network).ResolveAsync(_top));
    }

    [TestMethod]
    public async Task AnUnreachablePlaylistOrErrorPageIsUnreachable()
    {
        Assert.AreEqual(Failed(PlaylistFailure.Unreachable), await Resolver(new FakeNetwork()).ResolveAsync(_top));
        var nested = "https://a.example/gone.pls";
        Assert.AreEqual(Failed(PlaylistFailure.Unreachable),
            await Resolver(new FakeNetwork { [_top] = Body(nested, _top.AbsoluteUri) }).ResolveAsync(_top));
    }

    [TestMethod]
    public async Task NoPlayableEntryIsNoStreamWithoutFurtherRequests()
    {
        var network = new FakeNetwork
        {
            [_top] = Body(string.Join("\n", "[playlist]", "File1=file:///etc/passwd", "File2=data:audio/mpeg;base64,AAAA",
                "File3=javascript:alert(1)", "File4=http://user:secret@radio.example/live",
                "File5=mms://radio.example/live"), _top.AbsoluteUri)
        };
        Assert.AreEqual(Failed(PlaylistFailure.NoStream), await Resolver(network).ResolveAsync(_top));
        CollectionAssert.AreEqual(new[] { _top.AbsoluteUri }, network.Requests);
    }

    [TestMethod]
    public async Task GivesUpOnceTheDeadlineHasPassed()
    {
        var network = new FakeNetwork();
        for (var index = 0; index < 5; index++)
        {
            var url = $"https://a.example/{index}.m3u";
            network[new Uri(url)] = Body($"https://a.example/{index + 1}.m3u\nhttps://a.example/s{index}.mp3", url);
        }

        network.OnFetch = () => _clock.Advance(PlaylistResolver.DefaultTimeout / 2);
        // The second request ends at the deadline; nothing it found is walked.
        Assert.AreEqual(Failed(PlaylistFailure.Unreachable),
            await Resolver(network).ResolveAsync(new Uri("https://a.example/0.m3u")));
        Assert.HasCount(2, network.Requests);
    }

    [TestMethod]
    public async Task EntriesFoundBeforeTheDeadlineAreKept()
    {
        var nested = new Uri("https://a.example/slow.pls");
        var network = new FakeNetwork
        {
            [_top] = Body($"https://a.example/s.mp3\n{nested}", _top.AbsoluteUri),
            [nested] = PlaylistResponse.Unreachable
        };
        network.OnFetch = () => _clock.Advance(PlaylistResolver.DefaultTimeout / 2);
        Assert.AreEqual(Streams("https://a.example/s.mp3"), await Resolver(network).ResolveAsync(_top));
    }

    [TestMethod]
    public async Task GivesUpOnAPlaylistThatNeverAnswersEvenIfTheSourceIgnoresCancellation()
    {
        var source = new HangingSource();
        var resolver = new PlaylistResolver(source, timeout: TimeSpan.FromMilliseconds(30));
        var started = DateTime.UtcNow;
        Assert.AreEqual(Failed(PlaylistFailure.Unreachable), await resolver.ResolveAsync(_top));
        Assert.IsLessThan(TimeSpan.FromSeconds(5), DateTime.UtcNow - started);
    }

    [TestMethod]
    public async Task ACancelledResolutionStopsBetweenRequests()
    {
        using var cancellation = new CancellationTokenSource();
        var network = new FakeNetwork { [_top] = Body("https://a.example/a.pls", _top.AbsoluteUri) };
        network.OnFetch = cancellation.Cancel;
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Resolver(network).ResolveAsync(_top, cancellation.Token));
        CollectionAssert.AreEqual(new[] { _top.AbsoluteUri }, network.Requests);
    }

    [TestMethod]
    public async Task CandidatesFallBackToTheStationUrlAndReadAnUnreachableListAgain()
    {
        var unreachable = StreamCandidates.FromResolution(_top,
            await Resolver(new FakeNetwork()).ResolveAsync(_top));
        Assert.AreEqual(_top, unreachable.Current);
        Assert.IsTrue(unreachable.IsProvisional);
        Assert.IsFalse(unreachable.IsFromPlaylist);
        var empty = StreamCandidates.FromResolution(_top, Failed(PlaylistFailure.NoStream));
        Assert.IsFalse(empty.IsProvisional);
        var streams = StreamCandidates.FromResolution(_top, Streams("https://a.example/1", "https://a.example/2"));
        Assert.IsTrue(streams.IsFromPlaylist);
        Assert.HasCount(2, streams.Urls);
    }

    /// <summary>Serves its routes; an unknown URL is unreachable. Every request is recorded.</summary>
    private sealed class FakeNetwork : IPlaylistSource
    {
        private readonly Dictionary<string, PlaylistResponse> _routes = new(StringComparer.Ordinal);
        public List<string> Requests { get; } = [];
        public Action OnFetch { get; set; } = static () => { };

        public PlaylistResponse this[Uri url]
        {
            set => _routes[url.AbsoluteUri] = value;
        }

        public Task<PlaylistResponse> FetchAsync(Uri url, CancellationToken cancellationToken)
        {
            Requests.Add(url.AbsoluteUri);
            OnFetch();
            return Task.FromResult(_routes.GetValueOrDefault(url.AbsoluteUri, PlaylistResponse.Unreachable));
        }
    }

    /// <summary>A source whose answer never comes, and which ignores its token.</summary>
    private sealed class HangingSource : IPlaylistSource
    {
        public Task<PlaylistResponse> FetchAsync(Uri url, CancellationToken cancellationToken)
        {
            return new TaskCompletionSource<PlaylistResponse>().Task;
        }
    }
}
