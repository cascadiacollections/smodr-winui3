using System.Diagnostics;
using System.Text;
using smodr.Services;

namespace smodr.Tests.Services;

/// <summary>
///     Seeded property tests, after the extension's fast-check suite (shoutkit-browser-extension#287) and
///     shoutkit-android#383's <c>StreamPlaylistsPropertyTest</c>: bodies built from every format's tokens and the things a
///     hostile server might send, a fixed seed per property so a failure replays exactly. RADIO_PROPERTY_CASES raises
///     the run count (default 500); PLAYLIST_SEED picks another seed. Hostile 64 KiB and 1 MiB bodies bound the
///     parsers' time.
/// </summary>
[TestClass]
[TestCategory("ParserFuzz")]
public sealed class StreamPlaylistsPropertyTests
{
    private const int DefaultRuns = 500;
    private const int DefaultSeed = 287;
    private const int MaximumRandomChars = 400;
    private const int MaximumTokens = 120;
    private const int MaximumRoundTripUrls = 8;
    private const int SniffSafeChars = 500;
    private const string Bom = "\uFEFF";
    private const string LabelChars = "abcdefghijklmnopqrstuvwxyz0123456789-";

    private static readonly Uri _base = new("https://pl.example/dir/list.m3u");

    private static readonly string[] _routeUrls =
    [
        "https://pl.example/top.pls", "https://c.example/next.pls", "https://pl.example/dir/next.pls",
        "https://pl.example/top.m3u", "https://pl.example/dir/list.m3u"
    ];

    // Pieces of every format, plus what a hostile server might send.
    private static readonly string[] _tokens =
    [
        "[playlist]", "[Playlist]\r\n", "File1=", "FILE2=", "file10=", "Title1=", "#EXTM3U\n", "#EXTINF:-1,",
        "#EXT-X-STREAM-INF:", "<asx>", "<ref href=\"", "<REF HREF=", "<entryref href='", "<playlist>",
        "<trackList>", "<location>", "</location>", "<![CDATA[", "]]>", "<!--", "-->", "&amp;", "&#x", "&#",
        "&xxe;", "\"", "'", ">", "/>", "\n", "\r\n", "\r", " ", "\u0000", Bom, "http://a.example/s",
        "https://b.example/live.mp3", "https://c.example/next.pls", "http://user:pw@d.example/",
        "file:///etc/passwd", "data:audio/mpeg;base64,AA", "javascript:alert(1)", "mms://e.example/",
        "//f.example/x", "../up", "?q=1", "stream.mp3", "next.pls", "live.m3u8", "\u2028", "\u00A0"
    ];

    private static int Runs => int.TryParse(Environment.GetEnvironmentVariable("RADIO_PROPERTY_CASES"),
        out var runs) && runs > 0
        ? runs
        : DefaultRuns;

    private static int Seed => int.TryParse(Environment.GetEnvironmentVariable("PLAYLIST_SEED"), out var seed)
        ? seed
        : DefaultSeed;

    private static void ForAll(int salt, Action<Random> check)
    {
        var seed = Seed + salt;
        var random = new Random(seed);
        for (var run = 0; run < Runs; run++)
        {
            try
            {
                check(random);
            }
            catch (AssertFailedException failure)
            {
                throw new AssertFailedException($"Run {run} of seed {seed}: {failure.Message}", failure);
            }
        }
    }

    private static async Task ForAllAsync(int salt, Func<Random, Task> check)
    {
        var seed = Seed + salt;
        var random = new Random(seed);
        for (var run = 0; run < Runs; run++)
        {
            try
            {
                await check(random);
            }
            catch (AssertFailedException failure)
            {
                throw new AssertFailedException($"Run {run} of seed {seed}: {failure.Message}", failure);
            }
        }
    }

    [TestMethod]
    public void ParsersNeverThrowAndReturnNonEmptyEntries()
    {
        ForAll(1, random =>
        {
            var text = HostileBody(random);
            foreach (var format in Enum.GetValues<PlaylistFormat>())
            {
                foreach (var entry in PlaylistParsers.Parse(text, format))
                {
                    Assert.AreNotEqual(0, entry.Length, $"{format} entry in {Quoted(text)}");
                }
            }

            Assert.IsTrue(PlaylistParsers.ParsePls(text).All(static entry => entry == entry.Trim()), "PLS trimmed");
            Assert.IsTrue(PlaylistParsers.ParseM3u(text).All(static entry => entry == entry.Trim()), "M3U trimmed");
        });
    }

    [TestMethod]
    public void OnlyPlayableCredentialFreeHttpUrlsComeOut()
    {
        ForAll(2, random =>
        {
            var text = HostileBody(random);
            var entries = StreamPlaylists.Entries(text, _base);
            if (entries.IsHls)
            {
                Assert.IsEmpty(entries.Urls);
            }

            Assert.IsLessThanOrEqualTo(StreamPlaylists.MaximumParsedEntries, entries.Urls.Count);
            Assert.HasCount(entries.Urls.Count, entries.Urls.Select(static url => url.AbsoluteUri).Distinct());
            foreach (var url in entries.Urls)
            {
                Assert.IsTrue(url.Scheme is "http" or "https", url.AbsoluteUri);
                Assert.AreEqual(string.Empty, url.UserInfo, url.AbsoluteUri);
                Assert.IsLessThanOrEqualTo(StreamPlaylists.MaximumEntryLength, url.AbsoluteUri.Length);
                Assert.IsTrue(StreamPlaylists.IsPlayableStreamUrl(new Uri(url.AbsoluteUri)), url.AbsoluteUri);
            }
        });
    }

    [TestMethod]
    public void ABomAndCrlfLineEndingsChangeNothing()
    {
        ForAll(3, random =>
        {
            // Short enough that CRLF keeps it inside the 1 KiB the format is sniffed from.
            var text = HostileBody(random).Replace("\r", string.Empty, StringComparison.Ordinal);
            text = (text.StartsWith(Bom, StringComparison.Ordinal) ? text[1..] : text);
            text = text[..Math.Min(text.Length, SniffSafeChars)];
            var plain = Describe(StreamPlaylists.Entries(text, _base));
            Assert.AreEqual(plain, Describe(StreamPlaylists.Entries(Bom + text, _base)), "with a BOM");
            Assert.AreEqual(plain, Describe(StreamPlaylists.Entries(
                text.Replace("\n", "\r\n", StringComparison.Ordinal), _base)), "with CRLF");
        });
    }

    [TestMethod]
    public void RoundTripsGeneratedPlaylistsInEveryFormat()
    {
        ForAll(4, random =>
        {
            var urls = Enumerable.Range(0, random.Next(1, MaximumRoundTripUrls + 1)).Select(_ => WebUrl(random))
                .ToArray();
            string[] plsLines =
            [
                "[playlist]", $"NumberOfEntries={urls.Length}",
                .. urls.Select(static (url, index) => $"File{index + 1}={url}")
            ];
            string[] m3uLines = ["#EXTM3U", .. urls.SelectMany(static url => (string[])["#EXTINF:-1,x", url])];
            var pls = string.Join("\r\n", plsLines);
            var m3u = string.Join("\n", m3uLines);
            var xspf = "<playlist><trackList>" +
                       string.Concat(urls.Select(static url => $"<track><location>{Xml(url)}</location></track>")) +
                       "</trackList></playlist>";
            var asx = "<asx>" + string.Concat(urls.Select(static url => $"<entry><ref href=\"{Xml(url)}\"/></entry>")) +
                      "</asx>";
            CollectionAssert.AreEqual(urls, PlaylistParsers.ParsePls(pls).ToArray());
            CollectionAssert.AreEqual(urls, PlaylistParsers.ParseM3u(m3u).ToArray());
            CollectionAssert.AreEqual(urls, PlaylistParsers.ParseXspf(xspf).ToArray());
            CollectionAssert.AreEqual(urls, PlaylistParsers.ParseAsx(asx).ToArray());
            foreach (var (format, text) in new[]
                     {
                         (PlaylistFormat.Pls, pls), (PlaylistFormat.M3u, m3u), (PlaylistFormat.Xspf, xspf),
                         (PlaylistFormat.Asx, asx)
                     })
            {
                Assert.AreEqual(format, PlaylistParsers.SniffFormat(text), text);
                CollectionAssert.AreEqual(urls.Distinct().ToArray(),
                    StreamPlaylists.Entries(text, _base).Urls.Select(static url => url.AbsoluteUri).ToArray(), text);
            }
        });
    }

    [TestMethod]
    public async Task ResolutionOverAnyNetworkStaysWithinItsLimits()
    {
        await ForAllAsync(5, async random =>
        {
            var routes = RandomNetwork(random);
            var requests = new List<string>();
            var resolver = new PlaylistResolver(new RouteSource(routes, requests));
            var url = new Uri(_routeUrls[random.Next(2) * 3]);
            var result = await resolver.ResolveAsync(url);
            Assert.IsLessThanOrEqualTo(1 + PlaylistResolver.MaximumEntries, requests.Count);
            if (result is not PlaylistResolution.Streams streams)
            {
                return;
            }

            Assert.IsGreaterThanOrEqualTo(1, streams.Urls.Count);
            Assert.IsLessThanOrEqualTo(PlaylistResolver.MaximumEntries, streams.Urls.Count);
            foreach (var stream in streams.Urls)
            {
                Assert.IsTrue(StreamPlaylists.IsPlayableStreamUrl(stream), stream.AbsoluteUri);
                // A playlist is only played as such when its server answered it with audio or HLS.
                if (StreamPlaylists.KindOf(stream) == StreamUrlKind.Playlist)
                {
                    Assert.IsTrue(routes.ContainsKey(stream.AbsoluteUri), stream.AbsoluteUri);
                }
            }
        });
    }

    /// <summary>
    ///     A capped body of one pattern repeated: every parser and the entry rules must stay linear. The bounds are
    ///     loose for a CI runner; a quadratic scan of a 64 KiB tag-start body takes seconds.
    /// </summary>
    [TestMethod]
    [DataRow(64 * 1024, 500)]
    [DataRow(1024 * 1024, 2000)]
    public void ParseACappedBodyOfAdversarialRepeatsInBoundedTime(int size, int maximumMilliseconds)
    {
        string[] patterns =
        [
            "<ref ", "<REF HREF=", "<entryref ", "<location>", "<location ", "</location ", "<!--", "<trackList",
            "File1=", "file1 ", "&#x1;", "&amp", "#EXT-X-", new string('a', 31) + "\n", "\r", "<asx <ref href=",
            "<ref href=\"", "<ref href='x' ", "https://a.example/\n", " "
        ];
        // Warm the JIT once, so the first pattern is not charged for it.
        StreamPlaylists.Entries(string.Concat(patterns), _base);
        foreach (var pattern in patterns)
        {
            var text = string.Concat(Enumerable.Repeat(pattern, (size / pattern.Length) + 1))[..size];
            foreach (var format in Enum.GetValues<PlaylistFormat>())
            {
                var started = Stopwatch.GetTimestamp();
                PlaylistParsers.Parse(text, format);
                Assert.IsLessThan(maximumMilliseconds, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    $"{format} on {Quoted(pattern)} x {size}");
            }

            var entriesStarted = Stopwatch.GetTimestamp();
            StreamPlaylists.Entries(text, _base);
            PlaylistParsers.IsHls(text);
            PlaylistParsers.SniffFormat(text);
            Assert.IsLessThan(maximumMilliseconds, Stopwatch.GetElapsedTime(entriesStarted).TotalMilliseconds,
                $"entries on {Quoted(pattern)} x {size}");
        }
    }

    private static Dictionary<string, PlaylistResponse> RandomNetwork(Random random)
    {
        var routes = new Dictionary<string, PlaylistResponse>(StringComparer.Ordinal);
        foreach (var url in _routeUrls)
        {
            if (random.Next(2) == 0)
            {
                continue;
            }

            routes[url] = random.Next(6) switch
            {
                0 => PlaylistResponse.Media,
                1 => PlaylistResponse.TooLarge,
                2 => PlaylistResponse.Unreachable,
                _ => new PlaylistResponse.Body(HostileBody(random),
                    new Uri(random.Next(2) == 0 ? url : _routeUrls[random.Next(_routeUrls.Length)]))
            };
        }

        return routes;
    }

    private static string Describe(PlaylistEntries entries)
    {
        return entries.IsHls + ":" + string.Join("|", entries.Urls.Select(static url => url.AbsoluteUri));
    }

    private static string HostileBody(Random random)
    {
        switch (random.Next(3))
        {
            case 0:
                return RandomString(random, random.Next(MaximumRandomChars), false);
            case 1:
                return RandomString(random, random.Next(MaximumRandomChars / 2), true);
            default:
                var builder = new StringBuilder();
                for (var count = random.Next(MaximumTokens); count > 0; count--)
                {
                    builder.Append(random.Next(4) == 0
                        ? RandomString(random, random.Next(8), false)
                        : _tokens[random.Next(_tokens.Length)]);
                }

                return builder.ToString();
        }
    }

    private static string RandomString(Random random, int length, bool unicode)
    {
        var builder = new StringBuilder(length);
        for (var index = 0; index < length; index++)
        {
            if (unicode && random.Next(4) == 0)
            {
                var code = random.Next(0x80, 0x10FFFF);
                builder.Append(char.ConvertFromUtf32(code is >= 0xD800 and <= 0xDFFF ? 0x2028 : code));
            }
            else
            {
                builder.Append((char)random.Next(0, 0x80));
            }
        }

        return builder.ToString();
    }

    private static string WebUrl(Random random)
    {
        // A host label may not start or end with '-'; System.Uri refuses one that does.
        var host = string.Join(".", Enumerable.Range(0, random.Next(1, 3)).Select(_ => "h" + Label(random) + "0")) + "." +
                   new[] { "com", "org", "fm" }[random.Next(3)];
        var port = random.Next(4) == 0 ? $":{random.Next(1, 65536)}" : string.Empty;
        var path = string.Join("/", Enumerable.Range(0, random.Next(0, 4)).Select(_ => Label(random)));
        var query = random.Next(2) == 0 ? $"?a={Label(random)}&b={random.Next(100)}" : string.Empty;
        return new Uri($"{(random.Next(2) == 0 ? "http" : "https")}://{host}{port}/{path}{query}").AbsoluteUri;
    }

    private static string Label(Random random)
    {
        return string.Concat(Enumerable.Range(0, random.Next(1, 10)).Select(_ => LabelChars[random.Next(LabelChars.Length)]));
    }

    private static string Xml(string value)
    {
        return value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);
    }

    private static string Quoted(string value)
    {
        return "\"" + value[..Math.Min(value.Length, 40)].Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal) + "\"";
    }

    private sealed class RouteSource(Dictionary<string, PlaylistResponse> routes, List<string> requests)
        : IPlaylistSource
    {
        public Task<PlaylistResponse> FetchAsync(Uri url, CancellationToken cancellationToken)
        {
            requests.Add(url.AbsoluteUri);
            return Task.FromResult(routes.GetValueOrDefault(url.AbsoluteUri, PlaylistResponse.Unreachable));
        }
    }
}
