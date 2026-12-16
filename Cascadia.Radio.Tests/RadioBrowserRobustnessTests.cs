using System.Net;
using System.Text;
using System.Text.Json;
using Cascadia.RadioBrowser;

namespace smodr.Tests;

/// <summary>Radio Browser answers seen in the wild, from the 2026-12-15 sibling round (shoutkit-android#382, shoutkit#324).</summary>
[TestClass]
public sealed class RadioBrowserRobustnessTests
{
    private const int SizeCap = 2 * 1024 * 1024;
    private const string Uuid = "9617a958-0601-11e8-ae97-52543be04c81";

    private const string Valid =
        """[{"stationuuid":"9617a958-0601-11e8-ae97-52543be04c81","name":"Radio","url_resolved":"https://radio.example/live"}]""";

    private static readonly Uri[] _servers = [new("https://one.example/"), new("https://two.example/")];

    private static readonly string[] _words =
        ["Radio", "Jazz", "KEXP", "Sólstöður", "Café", "宇多田", "FM", "Señor", "Ω", "Night", "Drive"];

    private static readonly string[] _corruptions =
    [
        """{"stationuuid":"%U","name":"Bad","url_resolved":"https://bad.example/","bitrate":"fast"}""",
        """{"stationuuid":"%U","name":"Bad","url_resolved":"https://bad.example/","votes":true}""",
        """{"stationuuid":"%U","name":"Bad","url_resolved":"https://bad.example/","clickcount":1.5}""",
        """{"stationuuid":"%U","name":"Bad","url_resolved":"https://bad.example/","bitrate":null}""",
        """{"stationuuid":"%U","name":"Bad","url_resolved":"https://bad.example/","lastcheckok":1e40}""",
        """{"stationuuid":"%U","name":42,"url_resolved":"https://bad.example/"}""",
        """{"stationuuid":"%U","name":"Bad","url_resolved":"https://bad.example/","tags":["a"]}""",
        """{"stationuuid":{},"name":"Bad","url_resolved":"https://bad.example/"}""",
        """{"stationuuid":"%U","name":"   ","url_resolved":"https://bad.example/"}""",
        """{"stationuuid":"%U","name":null,"url_resolved":"https://bad.example/"}""",
        """{"stationuuid":"%U","name":"Bad","url_resolved":null}""",
        """{"stationuuid":"%U","name":"Bad","url_resolved":"ftp://bad.example/"}""",
        "null", "\"station\"", "42", "[]", "true"
    ];

    [TestMethod]
    public async Task OneBadRecordDoesNotFailThePage()
    {
        const string page = $$"""
            [
              {"stationuuid":"{{Uuid}}","name":"First","url_resolved":"https://one.example/live","bitrate":128},
              {"stationuuid":"aaaaaaaa-0601-11e8-ae97-52543be04c81","name":"Typed","url_resolved":"https://two.example/","bitrate":"fast"},
              {"stationuuid":"bbbbbbbb-0601-11e8-ae97-52543be04c81","name":"Null number","url_resolved":"https://three.example/","votes":null},
              null,
              "station",
              {"stationuuid":"cccccccc-0601-11e8-ae97-52543be04c81","name":"Nulls","url":null,
               "url_resolved":"https://four.example/","homepage":null,"favicon":null,"tags":null,
               "countrycode":null,"state":null,"language":null,"codec":null}
            ]
            """;
        using var handler = new Handler(_ => Reply(page));
        using var http = new HttpClient(handler);

        var stations = await Client(http).GetRankedAsync();

        string[] expected = ["First", "Nulls"];
        CollectionAssert.AreEqual(expected, stations.Select(station => station.Name).ToArray());
        Assert.HasCount(1, handler.Requests, "A bad record is the record's fault, not the mirror's.");
        foreach (var text in StringFields(stations[1]))
        {
            Assert.AreEqual(string.Empty, text);
        }
    }

    [TestMethod]
    public async Task PaddedUrlsAndIdsAreTrimmed()
    {
        const string page = $$"""
            [
              {"stationuuid":" {{Uuid}}\n","name":" Padded ","url":" https://radio.example/a ",
               "url_resolved":"\thttps://radio.example/live "},
              {"stationuuid":"{{Uuid}}","name":"Duplicate","url_resolved":"https://radio.example/other"}
            ]
            """;
        using var handler = new Handler(_ => Reply(page));
        using var http = new HttpClient(handler);

        var station = (await Client(http).GetRankedAsync()).Single();

        Assert.AreEqual(Uuid, station.StationUuid);
        Assert.AreEqual("Padded", station.Name);
        Assert.AreEqual("https://radio.example/a", station.Url);
        Assert.AreEqual("https://radio.example/live", station.ResolvedUrl);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   \r\n")]
    [DataRow("<!DOCTYPE html><html><body>Welcome to nginx!</body></html>")]
    [DataRow("﻿<html>Moved</html>")]
    [DataRow("OK")]
    [DataRow("""[{"stationuuid":"x","name":""")]
    [DataRow("""{"error":"rate limited"}""")]
    public async Task NonListSuccessBodiesFailOver(string body)
    {
        using var handler = new Handler(request => Reply(request.RequestUri!.Host == "one.example" ? body : Valid));
        using var http = new HttpClient(handler);

        Assert.HasCount(1, await Client(http).GetRankedAsync());
        Assert.HasCount(2, handler.Requests);
    }

    [TestMethod]
    [DataRow(SizeCap + 1, true)]
    [DataRow(SizeCap + 1, false)]
    public async Task OversizedBodiesFailOver(int size, bool declareLength)
    {
        using var handler = new Handler(request => request.RequestUri!.Host == "one.example"
            ? Padded(Valid, size, declareLength)
            : Reply(Valid));
        using var http = new HttpClient(handler);

        Assert.HasCount(1, await Client(http).GetRankedAsync());
        Assert.HasCount(2, handler.Requests);
    }

    [TestMethod]
    public async Task BodyExactlyAtTheCapIsRead()
    {
        using var handler = new Handler(_ => Padded(Valid, SizeCap, false));
        using var http = new HttpClient(handler);

        Assert.HasCount(1, await Client(http).GetRankedAsync());
        Assert.HasCount(1, handler.Requests);
    }

    [TestMethod]
    public async Task FacetsSkipBadAndNamelessEntries()
    {
        const string facets = """
            [{"name":"US","stationcount":3},{"name":null,"stationcount":1},{"name":"DE","stationcount":"many"},
             null,{"name":"  ","stationcount":2},{"stationcount":4},{"name":" JP ","stationcount":5}]
            """;
        using var handler = new Handler(_ => Reply(facets));
        using var http = new HttpClient(handler);

        var values = await Client(http).GetValuesAsync(DirectoryFacet.CountryCodes);

        string[] expected = ["US", "JP"];
        CollectionAssert.AreEqual(expected, values.Select(value => value.Name).ToArray());
        Assert.AreEqual(5, values[1].StationCount);
        Assert.HasCount(1, handler.Requests);
    }

    [TestMethod]
    public async Task ClockSetBackRefreshesDiscoveredMirrors()
    {
        var clock = new WallClock(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var calls = 0;
        var provider = new DnsMirrorProvider(_ => Task.FromResult<IReadOnlyList<Uri>>(
            [new Uri($"https://mirror{Interlocked.Increment(ref calls)}.api.radio-browser.info/")]), clock);

        Assert.AreEqual("mirror1.api.radio-browser.info", (await provider.GetServersAsync()).Single().Host);
        clock.Now -= TimeSpan.FromDays(1);
        Assert.AreEqual("mirror2.api.radio-browser.info", (await provider.GetServersAsync()).Single().Host);
        clock.Now += TimeSpan.FromHours(5);
        Assert.AreEqual("mirror2.api.radio-browser.info", (await provider.GetServersAsync()).Single().Host);
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public async Task ClockSetBackEndsTheDiscoveryFailureBackoff()
    {
        var clock = new WallClock(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var calls = 0;
        var provider = new DnsMirrorProvider(_ => Interlocked.Increment(ref calls) == 1
            ? Task.FromException<IReadOnlyList<Uri>>(new IOException())
            : Task.FromResult<IReadOnlyList<Uri>>([new Uri("https://de1.api.radio-browser.info/")]), clock);

        Assert.AreEqual("all.api.radio-browser.info", (await provider.GetServersAsync()).Single().Host);
        clock.Now -= TimeSpan.FromHours(2);
        Assert.AreEqual("de1.api.radio-browser.info", (await provider.GetServersAsync()).Single().Host);
    }

    /// <summary>
    ///     Seeded property: a page mixing valid stations with every corruption above yields exactly the valid
    ///     stations, trimmed, deduplicated and in order, from the first mirror. Raise RADIO_PROPERTY_CASES to fuzz longer.
    /// </summary>
    [TestMethod]
    [TestCategory("ParserFuzz")]
    [DataRow(20261215)]
    [DataRow(8675309)]
    public async Task MixedPagesYieldExactlyTheValidStations(int seed)
    {
        var random = new Random(seed);
        var cases = PropertyCases(300);
        string? page = null;
        using var handler = new Handler(_ => Reply(page!));
        using var http = new HttpClient(handler);
        var client = Client(http);
        for (var sample = 0; sample < cases; sample++)
        {
            var records = new List<string>();
            var expected = new List<(string Uuid, string Name, string Url)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var limit = random.Next(1, 101);
            for (var index = random.Next(0, 40); index > 0; index--)
            {
                var bytes = new byte[16];
                random.NextBytes(bytes);
                var uuid = new Guid(bytes).ToString("D");
                if (seen.Count > 0 && random.Next(8) == 0)
                {
                    uuid = seen.First();
                }

                if (random.Next(3) == 0)
                {
                    records.Add(_corruptions[random.Next(_corruptions.Length)].Replace("%U", uuid, StringComparison.Ordinal));
                    continue;
                }

                var name = string.Join(' ', Enumerable.Range(0, random.Next(1, 4)).Select(_ => _words[random.Next(_words.Length)]));
                var url = $"https://stream{random.Next(1000)}.example/{name.Length}";
                records.Add(JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["stationuuid"] = Pad(random, uuid),
                    ["name"] = Pad(random, name),
                    ["url_resolved"] = Pad(random, url),
                    ["bitrate"] = random.Next(0, 321),
                    ["tags"] = random.Next(2) == 0 ? "jazz,blues" : ""
                }));
                if (seen.Add(uuid) && expected.Count < limit)
                {
                    expected.Add((uuid, name, url));
                }
            }

            page = "[" + string.Join(',', records) + "]";
            var before = handler.Requests.Count;
            var stations = await client.GetRankedAsync(limit: limit);

            Assert.AreEqual(before + 1, handler.Requests.Count, $"Seed {seed}, sample {sample} failed over: {page}");
            CollectionAssert.AreEqual(expected,
                stations.Select(station => (station.StationUuid, station.Name, station.ResolvedUrl)).ToList(),
                $"Seed {seed}, sample {sample}: {page}");
        }
    }

    private static int PropertyCases(int fallback)
    {
        return int.TryParse(Environment.GetEnvironmentVariable("RADIO_PROPERTY_CASES"), out var cases) && cases > 0
            ? cases
            : fallback;
    }

    private static string Pad(Random random, string value)
    {
        string[] padding = ["", "", " ", "\t", "\n", "  "];
        return padding[random.Next(padding.Length)] + value + padding[random.Next(padding.Length)];
    }

    private static IEnumerable<string> StringFields(Station station)
    {
        return
        [
            station.Url, station.Homepage, station.Favicon, station.Tags, station.CountryCode, station.State,
            station.Language, station.Codec
        ];
    }

    private static RadioBrowserClient Client(HttpClient http)
    {
        return new RadioBrowserClient(http, new Mirrors(_servers), new ClientOptions { UserAgent = "Consumer/1.0" });
    }

    private static HttpResponseMessage Reply(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    private static HttpResponseMessage Padded(string json, int size, bool declareLength)
    {
        var bytes = new byte[size];
        Array.Fill(bytes, (byte)' ');
        Encoding.UTF8.GetBytes(json, bytes);
        var content = new StreamContent(new MemoryStream(bytes, false));
        if (declareLength)
        {
            content.Headers.ContentLength = size;
        }
        else
        {
            content.Headers.ContentLength = null;
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class Mirrors(IReadOnlyList<Uri> servers) : IMirrorProvider
    {
        public Task<IReadOnlyList<Uri>> GetServersAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(servers);
        }
    }

    private sealed class WallClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow()
        {
            return Now;
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }
}
