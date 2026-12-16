using System.Net;
using System.Text;
using smodr.Services;

namespace smodr.Tests.Services;

[TestClass]
public sealed class IcyMetadataProbeTests
{
    [TestMethod]
    public async Task ReadsFirstMetadataBlockAndRequestsIcy()
    {
        const string metadata = "StreamTitle='Artist - Song';";
        var encoded = Encoding.UTF8.GetBytes(metadata);
        var blocks = (encoded.Length + 15) / 16;
        var body = new byte[4 + 1 + (blocks * 16)];
        encoded.CopyTo(body, 5);
        body[4] = (byte)blocks;
        using var handler = new StubHandler(request =>
        {
            Assert.AreEqual("1", request.Headers.GetValues("Icy-MetaData").Single());
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            response.Headers.TryAddWithoutValidation("icy-metaint", "4");
            return response;
        });
        using var client = new HttpClient(handler, false);
        var result = await new IcyMetadataProbe(client).ProbeAsync(new Uri("https://example.com/live"));
        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual(metadata, result.RawMetadata);
    }

    [TestMethod]
    public async Task SkipsEmptyPrerollAndFindsLaterSongTitle()
    {
        var body = new List<byte>();
        AddBlock(body, "StreamTitle='';StreamUrl='';adw_ad='true';");
        // KEXP's live preroll has placed the first actual song at block 55.
        for (var index = 0; index < 53; index++)
        {
            AddBlock(body, null);
        }

        AddBlock(body, "StreamTitle='Alice in Chains - Brother';StreamUrl='Sap';");
        using var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([.. body]) };
            response.Headers.TryAddWithoutValidation("icy-metaint", "4");
            return response;
        });
        using var client = new HttpClient(handler, false);

        var result = await new IcyMetadataProbe(client).ProbeAsync(new Uri("https://example.com/live"));

        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual("StreamTitle='Alice in Chains - Brother';StreamUrl='Sap';", result.RawMetadata);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PreservesAccentsAndSkipsAlreadyDamagedCues(bool latin1)
    {
        const string metadata = "StreamTitle='Hüsker Dü - Ice Cold Ice';";
        var body = new List<byte>();
        AddBlock(body, "StreamTitle='H\uFFFDsker D\uFFFD - Ice Cold Ice';");
        AddBlock(body, metadata, latin1 ? Encoding.Latin1 : Encoding.UTF8);
        using var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([.. body]) };
            response.Headers.TryAddWithoutValidation("icy-metaint", "4");
            return response;
        });
        using var client = new HttpClient(handler);
        var result = await new IcyMetadataProbe(client).ProbeAsync(new Uri("https://example.com/live"));
        Assert.AreEqual(metadata, result.RawMetadata);
    }

    [TestMethod]
    public async Task WindowsBroadcasterPunctuationIsNotTreatedAsDamage()
    {
        // Windows-1252 bytes 0x92 (’) and 0x96 (–). Latin-1 maps them to U+0092 and U+0096, which are
        // C1 control characters, so the cue used to be rejected as damaged. Latin1.GetBytes writes them back.
        var body = new List<byte>();
        AddBlock(body, "StreamTitle='Guns N\u0092 Roses - Sweet Child o\u0092 Mine \u0096 Live';", Encoding.Latin1);
        using var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([.. body]) };
            response.Headers.TryAddWithoutValidation("icy-metaint", "4");
            return response;
        });
        using var client = new HttpClient(handler);

        var result = await new IcyMetadataProbe(client).ProbeAsync(new Uri("https://example.com/live"));

        Assert.AreEqual("StreamTitle='Guns N’ Roses - Sweet Child o’ Mine – Live';", result.RawMetadata);
        var track = IcyTrackParser.Parse(result.RawMetadata, "Rock Radio");
        Assert.IsNotNull(track);
        Assert.AreEqual("Guns N’ Roses", track.Artist);
        Assert.AreEqual("Sweet Child o’ Mine – Live", track.Title);
    }

    [TestMethod]
    public async Task StreamEndingInsideMetadataBlockKeepsEarlierDamagedCue()
    {
        const string damaged = "StreamTitle='H\uFFFDsker D\uFFFD - Ice Cold Ice';";
        var body = new List<byte>();
        AddBlock(body, damaged);
        body.AddRange(new byte[4]);
        body.Add(2);
        body.AddRange(Encoding.UTF8.GetBytes("StreamTitle='"));
        using var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([.. body]) };
            response.Headers.TryAddWithoutValidation("icy-metaint", "4");
            return response;
        });
        using var client = new HttpClient(handler);

        var result = await new IcyMetadataProbe(client).ProbeAsync(new Uri("https://example.com/live"));

        Assert.IsTrue(result.IsSupported);
        Assert.AreEqual(damaged, result.RawMetadata);
    }

    private static void AddBlock(List<byte> body, string? metadata, Encoding? encoding = null)
    {
        body.AddRange(new byte[4]);
        var bytes = (encoding ?? Encoding.UTF8).GetBytes(metadata ?? string.Empty);
        var blocks = (bytes.Length + 15) / 16;
        body.Add((byte)blocks);
        body.AddRange(bytes);
        body.AddRange(new byte[(blocks * 16) - bytes.Length]);
    }

    [TestMethod]
    public async Task UnsupportedStreamDoesNotReadBody()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3])
        });
        using var client = new HttpClient(handler, false);
        var result = await new IcyMetadataProbe(client).ProbeAsync(new Uri("https://example.com/live"));
        Assert.IsFalse(result.IsSupported);
        Assert.IsNull(result.RawMetadata);
    }

    [TestMethod]
    public async Task OversizedIntervalIsRejected()
    {
        using var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            response.Headers.TryAddWithoutValidation("icy-metaint", "99999999");
            return response;
        });
        using var client = new HttpClient(handler, false);
        var result = await new IcyMetadataProbe(client).ProbeAsync(new Uri("https://example.com/live"));
        Assert.IsFalse(result.IsSupported);
    }

    [TestMethod]
    [DataRow("+16")]
    [DataRow("-16")]
    [DataRow("0x10")]
    [DataRow("1.6e1")]
    [DataRow("16.0")]
    [DataRow("0b10000")]
    [DataRow("\u0661\u0666")]
    [DataRow("\uFF11\uFF16")]
    [DataRow("0000000000000016")]
    [DataRow("1 6")]
    [DataRow("")]
    public async Task OnlyOneToFifteenPlainDigitsAreAnInterval(string value)
    {
        // The rule of shoutkit#328, shoutkit-android#384 and the extension's #290: anything else means no metadata,
        // so no audio bytes are read as a title.
        Assert.IsFalse((await ProbeWithIntervalsAsync(value)).IsSupported);
    }

    [TestMethod]
    [DataRow("16")]
    [DataRow("000000000000016")]
    public async Task PlainDigitsAreAnInterval(string value)
    {
        Assert.IsTrue((await ProbeWithIntervalsAsync(value)).IsSupported);
    }

    [TestMethod]
    public async Task HeadersThatDisagreeAreNotAnInterval()
    {
        Assert.IsFalse((await ProbeWithIntervalsAsync("16", "32")).IsSupported);
        Assert.IsTrue((await ProbeWithIntervalsAsync("16", "16")).IsSupported);
    }

    private static async Task<IcyProbeResult> ProbeWithIntervalsAsync(params string[] values)
    {
        using var handler = new StubHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[17]) };
            foreach (var value in values)
            {
                response.Headers.TryAddWithoutValidation("icy-metaint", value);
            }

            return response;
        });
        using var client = new HttpClient(handler, false);
        return await new IcyMetadataProbe(client).ProbeAsync(new Uri("https://example.com/live"));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(respond(request));
        }
    }
}
