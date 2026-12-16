using smodr.Services;
using smodr.Tests.Fixtures;

namespace smodr.Tests.Services;

/// <summary>
///     The playlist parsers, ported case for case from the browser extension's <c>test/playlist.test.mjs</c>
///     (shoutkit-browser-extension#287) and shoutkit-android#383's <c>StreamPlaylistsTest</c>, over the same fixtures.
/// </summary>
[TestClass]
public sealed class StreamPlaylistsTests
{
    private static readonly Uri _base = new("https://radio.example/playlists/live.m3u");

    private static string Fixture(string name)
    {
        return PlaylistFixture.Read(name);
    }

    private static string[] Strings(IEnumerable<Uri> urls)
    {
        return [.. urls.Select(static url => url.AbsoluteUri)];
    }

    /// <summary>Compares in order, showing both lists on a mismatch.</summary>
    private static void Expect(IEnumerable<string> actual, params string[] expected)
    {
        Assert.AreEqual(string.Join("\n", expected), string.Join("\n", actual));
    }

    private static string? Entry(string raw)
    {
        return StreamPlaylists.EntryUrl(raw, _base)?.AbsoluteUri;
    }

    // --- detection ---

    [TestMethod]
    public void NamesPlaylistsByExtensionIgnoringQueryAndCase()
    {
        Assert.AreEqual(PlaylistFormat.Pls, StreamPlaylists.FormatOf(new Uri("http://a.example/listen.pls")));
        Assert.AreEqual(PlaylistFormat.M3u, StreamPlaylists.FormatOf(new Uri("http://a.example/LIVE.M3U?x=1")));
        Assert.AreEqual(PlaylistFormat.Xspf, StreamPlaylists.FormatOf(new Uri("http://a.example/s.xspf#x")));
        Assert.AreEqual(PlaylistFormat.Asx, StreamPlaylists.FormatOf(new Uri("http://a.example/s.asx")));
        Assert.AreEqual(PlaylistFormat.Asx, StreamPlaylists.FormatOf(new Uri("http://a.example/s.wax")));
        Assert.AreEqual(PlaylistFormat.Asx, StreamPlaylists.FormatOf(new Uri("http://a.example/s.wvx")));
        Assert.IsNull(StreamPlaylists.FormatOf(new Uri("http://a.example/s.mp3")));
        Assert.IsNull(StreamPlaylists.FormatOf(new Uri("http://a.example/pls")));
        Assert.IsNull(StreamPlaylists.FormatOf(new Uri("http://a.example/x?f=a.pls")));
        // HLS is not a list here: Windows opens it as an adaptive stream.
        Assert.IsNull(StreamPlaylists.FormatOf(new Uri("http://a.example/live.m3u8")));
        Assert.AreEqual(StreamUrlKind.Hls, StreamPlaylists.KindOf(new Uri("http://a.example/live.m3u8")));
        Assert.AreEqual(StreamUrlKind.Playlist, StreamPlaylists.KindOf(new Uri("http://a.example/LISTEN.PLS")));
        Assert.AreEqual(StreamUrlKind.Direct, StreamPlaylists.KindOf(new Uri("http://a.example/stream")));
    }

    [TestMethod]
    public void NamesPlaylistsByContentType()
    {
        Assert.AreEqual(PlaylistFormat.Pls, StreamPlaylists.FormatOfContentType("audio/x-scpls"));
        Assert.AreEqual(PlaylistFormat.M3u, StreamPlaylists.FormatOfContentType("Audio/X-MpegURL; charset=utf-8"));
        Assert.AreEqual(PlaylistFormat.Xspf, StreamPlaylists.FormatOfContentType("application/xspf+xml"));
        Assert.AreEqual(PlaylistFormat.Asx, StreamPlaylists.FormatOfContentType("video/x-ms-asf"));
        Assert.IsNull(StreamPlaylists.FormatOfContentType("audio/mpeg"));
        Assert.IsNull(StreamPlaylists.FormatOfContentType(null));
    }

    [TestMethod]
    public void TellsMediaTypesFromPlaylistAndPageTypes()
    {
        Assert.IsTrue(StreamPlaylists.IsMediaContentType("audio/mpeg"));
        Assert.IsTrue(StreamPlaylists.IsMediaContentType("application/ogg"));
        Assert.IsFalse(StreamPlaylists.IsMediaContentType("audio/x-mpegurl"));
        Assert.IsFalse(StreamPlaylists.IsMediaContentType("video/x-ms-asf"));
        Assert.IsFalse(StreamPlaylists.IsMediaContentType("text/plain"));
        Assert.IsFalse(StreamPlaylists.IsMediaContentType(null));
        Assert.IsTrue(StreamPlaylists.IsHtmlContentType("Text/HTML; charset=utf-8"));
    }

    [TestMethod]
    public void SendsAudioFilesStraightToThePlayer()
    {
        Assert.IsFalse(StreamPlaylists.MayBeUnnamedPlaylist(new Uri("https://a.example/live.mp3")));
        Assert.IsFalse(StreamPlaylists.MayBeUnnamedPlaylist(new Uri("https://a.example/live.AAC?x=1")));
        Assert.IsTrue(StreamPlaylists.MayBeUnnamedPlaylist(new Uri("https://a.example/stream")));
        // Named playlists are read before playing, and HLS plays as HLS: neither needs the check.
        Assert.IsFalse(StreamPlaylists.MayBeUnnamedPlaylist(new Uri("https://a.example/listen.pls")));
        Assert.IsFalse(StreamPlaylists.MayBeUnnamedPlaylist(new Uri("https://a.example/live.m3u8")));
    }

    [TestMethod]
    public void ReadsTheFormatFromTheBodyNotTheName()
    {
        Assert.AreEqual(PlaylistFormat.Pls, PlaylistParsers.SniffFormat("[playlist]\nFile1=x"));
        Assert.AreEqual(PlaylistFormat.M3u, PlaylistParsers.SniffFormat("\uFEFF  #EXTM3U\n"));
        Assert.AreEqual(PlaylistFormat.Asx, PlaylistParsers.SniffFormat("<asx version=\"3.0\">"));
        Assert.AreEqual(PlaylistFormat.Xspf, PlaylistParsers.SniffFormat("<?xml?><playlist>"));
        Assert.AreEqual(PlaylistFormat.Pls, PlaylistParsers.SniffFormat("File1=http://x"));
        Assert.AreEqual(PlaylistFormat.M3u, PlaylistParsers.SniffFormat("http://x"));
    }

    // --- PLS ---

    [TestMethod]
    public void ReadsASomaFmPlaylistInOrder()
    {
        Expect(PlaylistParsers.ParsePls(Fixture("somafm-groovesalad.pls")),
            "https://ice1.somafm.com/groovesalad-128-mp3", "https://ice2.somafm.com/groovesalad-128-mp3", "https://ice4.somafm.com/groovesalad-128-mp3", "https://ice5.somafm.com/groovesalad-128-mp3", "https://ice6.somafm.com/groovesalad-128-mp3");
    }

    [TestMethod]
    public void ReadsMixedCaseKeysCrlfAndOutOfOrderNumbers()
    {
        Expect(PlaylistParsers.ParsePls(Fixture("shoutcast-tunein.pls")),
            "http://203.0.113.10:8000/;stream.nsv", "http://203.0.113.20:8010/stream", "http://203.0.113.30:8000/");
    }

    [TestMethod]
    public void IgnoresTitlesLengthsAndBlankEntries()
    {
        Expect(PlaylistParsers.ParsePls("[playlist]\nTitle1=http://not.example/\nFile1=\nFile2= x "),
            "x");
    }

    // --- M3U ---

    [TestMethod]
    public void ReadsAOneLinePlaylist()
    {
        Expect(PlaylistParsers.ParseM3u(Fixture("radiofeeds.m3u")),
            "http://stream.live.vc.bbcmedia.co.uk/bbc_radio_fourfm");
    }

    [TestMethod]
    public void ReadsExtendedM3uWithABomCrlfAndComments()
    {
        Expect(PlaylistParsers.ParseM3u(Fixture("extended.m3u")),
            "https://stream.radio.example.net/examplefm.aac", "http://backup.radio.example.net:8000/examplefm", "mms://legacy.radio.example.net/examplefm");
    }

    [TestMethod]
    public void TellsRealHlsFromAPlainM3uSavedAsM3u8()
    {
        Assert.IsTrue(PlaylistParsers.IsHls(Fixture("bbc-hls-master.m3u8")));
        Assert.IsFalse(PlaylistParsers.IsHls(Fixture("icecast-mount.m3u8")));
        Assert.IsFalse(PlaylistParsers.IsHls(Fixture("extended.m3u")));
        Assert.IsTrue(PlaylistParsers.IsHls("#EXTM3U\r\n  #ext-x-version:3\r\n"));
    }

    // --- XSPF ---

    [TestMethod]
    public void ReadsAnIcecastMountsTracksNotThePlaylistsOwnLocation()
    {
        Expect(PlaylistParsers.ParseXspf(Fixture("icecast-mount.xspf")),
            "http://icecast.example.org:8000/jazz-cafe.ogg?type=live&quality=high", "https://cdn.example.org/jazz-cafe.mp3?a=1&b=2");
    }

    [TestMethod]
    public void ExpandsNoDtdEntity()
    {
        Expect(PlaylistParsers.ParseXspf(Fixture("xxe.xspf")),
            "&xxe;", "&lol2;", "file:///etc/passwd", "https://safe.example.org/live.mp3");
        Expect(Strings(StreamPlaylists.Entries(Fixture("xxe.xspf"), new Uri("https://pl.example/x.xspf")).Urls),
            "https://safe.example.org/live.mp3");
    }

    [TestMethod]
    public void DecodesOnlyPredefinedAndNumericEntities()
    {
        Assert.AreEqual("a&béA<&nbsp;&#0;&#xD800;",
            PlaylistParsers.DecodeXmlText("a&amp;b&#233;&#x41;&lt;&nbsp;&#0;&#xD800;"));
        Assert.AreEqual("📻&#99999999;", PlaylistParsers.DecodeXmlText("&#x1F4FB;&#99999999;"));
    }

    [TestMethod]
    public void StopsAtAnUnclosedLocation()
    {
        Expect(PlaylistParsers.ParseXspf("<trackList><location>http://a.example/1</location><location>x"),
            "http://a.example/1");
    }

    // --- ASX ---

    [TestMethod]
    public void ReadsRefAndEntryRefInAnyCaseSkippingComments()
    {
        Expect(PlaylistParsers.ParseAsx(Fixture("windows-media.asx")),
            "mms://wm.example.com/classical", "http://wm.example.com/classical?MSWMExt=.asf&id=7", "http://wm2.example.com/classical", "http://wm.example.com/more.asx");
    }

    [TestMethod]
    public void ReadsAsxTagsAsTheExtensionsExpressionDoes()
    {
        // A tag start inside a matched tag is not a tag; a tag whose attributes run past
        // 2000 characters is skipped, and the next one is still read.
        const string Nested = "<ref href=\"https://outer.example/y\" title=\"<ref href=https://inner.example/x\">";
        Expect(PlaylistParsers.ParseAsx(Nested),
            "https://outer.example/y");
        var tooLong = "<ref href=\"https://a.example/1\" " + new string('x', 2100) + ">" +
                      "<REF HREF=https://b.example/2>";
        Expect(PlaylistParsers.ParseAsx(tooLong),
            "https://b.example/2");
        Assert.IsEmpty(PlaylistParsers.ParseAsx("<ref href=\"https://a.example/unclosed\""));
    }

    [TestMethod]
    public void KeepsOnlyHttpEntries()
    {
        Expect(Strings(StreamPlaylists.Entries(Fixture("windows-media.asx"), new Uri("http://wm.example.com/x.asx")).Urls),
            "http://wm.example.com/classical?MSWMExt=.asf&id=7", "http://wm2.example.com/classical", "http://wm.example.com/more.asx");
    }

    // --- entries ---

    [TestMethod]
    public void AppliesTheStreamUrlRules()
    {
        Assert.AreEqual("https://a.example/s", Entry("https://a.example/s"));
        foreach (var refused in new[]
                 {
                     "file:///etc/passwd", "data:audio/mpeg;base64,AAAA", "javascript:alert(1)", "JaVaScRiPt:alert(1)",
                     "http://user:pw@a.example/s", "mms://a.example/s", "rtsp://a.example/s", "content://media/s",
                     "http://"
                 })
        {
            Assert.IsNull(Entry(refused), refused);
        }
    }

    [TestMethod]
    public void ResolvesRelativePathsAgainstThePlaylistOnlyWhenTheyLookLikePaths()
    {
        Assert.AreEqual("https://radio.example/playlists/stream.mp3", Entry("stream.mp3"));
        Assert.AreEqual("https://radio.example/live", Entry("/live"));
        Assert.AreEqual("https://radio.example/up", Entry("../up"));
        Assert.AreEqual("https://cdn.example/live", Entry("//cdn.example/live"));
        // As on iOS: a bare word is the last line of an error page, not a path.
        foreach (var refused in new[] { "&xxe;", "File1=http://a.example/", "<html>", "two words", "?q=1", "a b", "error" })
        {
            Assert.IsNull(Entry(refused), refused);
        }

        Assert.IsNull(StreamPlaylists.EntryUrl("stream.mp3", null));
    }

    [TestMethod]
    public void RefusesOverlongEntries()
    {
        Assert.IsNull(Entry("https://a.example/" + new string('a', StreamPlaylists.MaximumEntryLength)));
    }

    [TestMethod]
    public void DropsDuplicatesAndRefusesHlsBodies()
    {
        var entries = StreamPlaylists.Entries("http://a.example/1\nhttp://a.example/1\nhttp://a.example/2", _base);
        Assert.IsFalse(entries.IsHls);
        Expect(Strings(entries.Urls),
            "http://a.example/1", "http://a.example/2");
        var hls = StreamPlaylists.Entries(Fixture("bbc-hls-master.m3u8"), _base);
        Assert.IsTrue(hls.IsHls);
        Assert.IsEmpty(hls.Urls);
    }

    [TestMethod]
    public void KeepsAtMostAHundredEntriesFromOneBody()
    {
        var body = string.Join("\n", Enumerable.Range(1, 500).Select(static index => $"https://a.example/{index}"));
        Assert.HasCount(StreamPlaylists.MaximumParsedEntries, StreamPlaylists.Entries(body, _base).Urls);
    }

    [TestMethod]
    public void AnHtmlErrorPageYieldsNothing()
    {
        Assert.IsEmpty(StreamPlaylists.Entries("<html><body>404 Not Found</body></html>", _base).Urls);
    }

    [TestMethod]
    public void KeysIgnoreTheFragmentOnly()
    {
        Assert.AreEqual(StreamPlaylists.KeyOf(new Uri("https://a.example/l.pls")),
            StreamPlaylists.KeyOf(new Uri("https://a.example/l.pls#again")));
        Assert.AreNotEqual(StreamPlaylists.KeyOf(new Uri("https://a.example/l.pls?a=1")),
            StreamPlaylists.KeyOf(new Uri("https://a.example/l.pls")));
    }
}
