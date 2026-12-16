using System.Net;
using System.Text;
using smodr.Services;

namespace smodr.Tests.Services;

/// <summary>
///     Seeded property tests for the ICY parser and decoder. Raise RADIO_PROPERTY_CASES to run longer;
///     a failure message names the seed and sample to replay.
/// </summary>
[TestClass]
[TestCategory("ParserFuzz")]
public sealed class IcyTrackParserPropertyTests
{
    private const string Station = "Synthetic Radio";

    private static readonly string[] _words =
    [
        "Ada", "Night", "Drive", "Sólstöður", "Café", "Hüsker", "Dü", "宇多田ヒカル", "First", "Love", "Earth",
        "Wind", "Fire", "Boom", "Pow", "Señor", "Zoë", "Tyler", "Creator", "Rock", "Roll", "Don't", "Stop", "Ω",
        "Ice", "Cold", "Mañana", "Björk", "Jóga", "Sweet", "Child", "o’", "Mine", "Ünïcode", "Ça"
    ];

    private static readonly string[] _joins = [" ", " ", " ", " & ", ", ", " + ", " / "];

    private static readonly string[] _fragments =
    [
        "StreamTitle=", "title=", "artist=", "text=", "song_spot=", "amgTrackId=", "StreamUrl=", "'", "'", "\"",
        "\"", " - ", " - ", ";", ",", " ", " ", "=", "Ada", "Song", "x", "Night Drive", "Spot Block End", "1"
    ];

    // Windows-1252 characters that live in 0x80–0x9F, the bytes where it differs from Latin-1.
    private const string Windows1252Specials = "€‚ƒ„…†‡ˆ‰Š‹ŒŽ‘’“”•–—˜™š›œžŸ";

    /// <summary>Every dialect the parser claims to read gives back exactly the artist and title it was built from.</summary>
    [TestMethod]
    [DataRow(20261215)]
    [DataRow(8675309)]
    public void EveryDialectRoundTripsArtistAndTitle(int seed)
    {
        var random = new Random(seed);
        for (var sample = 0; sample < PropertyCases(4000); sample++)
        {
            var artist = Phrase(random, 1);
            var title = Phrase(random, 1);
            var id = random.Next(1, 99_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var dialect = random.Next(10);
            string? expectedArtist = artist;
            var raw = dialect switch
            {
                0 => $"StreamTitle='{artist} - {title}';",
                1 => $"StreamTitle='{artist} - {title}';StreamUrl='';",
                2 => $"StreamTitle={artist} - {title};",
                3 => $"title=\"{title}\",artist=\"{artist}\"",
                4 => $"title=\"{title}\",artist={artist}",
                5 => $"artist={artist};title={title}",
                6 => $"text=\"{artist} - {title}\" song_spot=\"M\" MediaBaseId=\"{id}\"",
                7 => $"StreamTitle=' - text=\"{artist} - {title}\" amgTrackId=\"{id}\"';",
                8 => $"TrackId={id},length=180,text={artist} - {title}",
                _ => null
            };
            if (raw is null)
            {
                // An empty artist (" - Title") needs a title that reads as a song on its own.
                title = Phrase(random, 2);
                expectedArtist = null;
                raw = $"StreamTitle=' - {title}';";
            }

            var track = IcyTrackParser.Parse(raw, Station);

            Assert.IsNotNull(track, $"Seed {seed}, sample {sample}: {raw}");
            Assert.AreEqual(title, track.Title, $"Seed {seed}, sample {sample}: {raw}");
            Assert.AreEqual(expectedArtist, track.Artist, $"Seed {seed}, sample {sample}: {raw}");
        }
    }

    /// <summary>Whatever the token soup, a published track never carries leftover <c>key='</c> or <c>key="</c> text.</summary>
    [TestMethod]
    [DataRow(20261215)]
    [DataRow(4242)]
    public void TokenSoupNeverPublishesKeyValueText(int seed)
    {
        var random = new Random(seed);
        var builder = new StringBuilder();
        for (var sample = 0; sample < PropertyCases(20_000); sample++)
        {
            builder.Clear();
            for (var token = random.Next(1, 14); token > 0; token--)
            {
                builder.Append(_fragments[random.Next(_fragments.Length)]);
            }

            var raw = builder.ToString();
            if (IcyTrackParser.Parse(raw, Station) is not { } track)
            {
                continue;
            }

            foreach (var value in new[] { track.Title, track.Artist })
            {
                Assert.IsFalse(value?.Contains("='", StringComparison.Ordinal) == true
                               || value?.Contains("=\"", StringComparison.Ordinal) == true,
                    $"Seed {seed}, sample {sample}: {raw} -> {track}");
            }
        }
    }

    /// <summary>
    ///     Metadata encoded as UTF-8 or Windows-1252 (the Latin-1 superset legacy encoders send) decodes to the
    ///     text that was sent, block by block, and parses to the same song.
    /// </summary>
    [TestMethod]
    [DataRow(20261215)]
    [DataRow(1252)]
    public async Task Utf8AndWindows1252BlocksDecodeToTheSentText(int seed)
    {
        var random = new Random(seed);
        var sent = new List<(string Artist, string Title, string Metadata)>();
        var body = new List<byte>();
        for (var sample = 0; sample < PropertyCases(500); sample++)
        {
            var artist = LegacyPhrase(random);
            // Ending on a non-ASCII letter makes the Windows-1252 bytes invalid UTF-8, so the fallback must run.
            var title = $"{LegacyPhrase(random)} Café";
            var metadata = $"StreamTitle='{artist} - {title}';";
            sent.Add((artist, title, metadata));
            AddBlock(body, random.Next(2) == 0 ? Encoding.UTF8.GetBytes(metadata) : Windows1252(metadata));
        }

        using var handler = new StubHandler([.. body]);
        using var client = new HttpClient(handler);
        var received = new List<string>();
        await new IcyMetadataStreamReader(client).ListenAsync(new Uri("https://example.com/live"), received.Add);

        Assert.HasCount(sent.Count, received);
        for (var index = 0; index < sent.Count; index++)
        {
            Assert.AreEqual(sent[index].Metadata, received[index], $"Seed {seed}, block {index}");
            var track = IcyTrackParser.Parse(received[index], Station);
            Assert.AreEqual(sent[index].Title, track?.Title, $"Seed {seed}, block {index}");
            Assert.AreEqual(sent[index].Artist, track?.Artist, $"Seed {seed}, block {index}");
        }
    }

    private static int PropertyCases(int fallback)
    {
        return int.TryParse(Environment.GetEnvironmentVariable("RADIO_PROPERTY_CASES"), out var cases) && cases > 0
            ? cases
            : fallback;
    }

    private static string Phrase(Random random, int minimumWords)
    {
        var builder = new StringBuilder(_words[random.Next(_words.Length)]);
        for (var count = random.Next(minimumWords, 4); count > 1; count--)
        {
            builder.Append(_joins[random.Next(_joins.Length)]).Append(_words[random.Next(_words.Length)]);
        }

        return builder.ToString();
    }

    private static string LegacyPhrase(Random random)
    {
        var builder = new StringBuilder();
        for (var length = random.Next(3, 24); length > 0; length--)
        {
            var pick = random.Next(10);
            builder.Append(pick switch
            {
                < 5 => (char)random.Next('a', 'z' + 1),
                5 => (char)random.Next('A', 'Z' + 1),
                6 => ' ',
                7 => (char)random.Next(0xC0, 0x100),
                8 => (char)random.Next(0xA1, 0xC0),
                _ => Windows1252Specials[random.Next(Windows1252Specials.Length)]
            });
        }

        // No ASCII hyphen is generated, so the text never contains the " - " separator.
        var phrase = builder.ToString().Trim();
        return phrase.Length == 0 ? "Ada" : phrase;
    }

    private static byte[] Windows1252(string text)
    {
        var bytes = new byte[text.Length];
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            bytes[index] = Windows1252Specials.Contains(character, StringComparison.Ordinal)
                ? Windows1252Byte(character)
                : character <= 0xFF && character is not (>= '\u0080' and <= '\u009F')
                    ? (byte)character
                    : throw new ArgumentException($"Not Windows-1252: U+{(int)character:X4}", nameof(text));
        }

        return bytes;
    }

    private static byte Windows1252Byte(char character)
    {
        // Assigned 0x80–0x9F code points; 0x81, 0x8D, 0x8F, 0x90 and 0x9D are unassigned.
        const string table =
            "€\0‚ƒ„…†‡ˆ‰Š‹Œ\0Ž\0"
            + "\0‘’“”•–—˜™š›œ\0žŸ";
        return (byte)(0x80 + table.IndexOf(character, StringComparison.Ordinal));
    }

    private static void AddBlock(List<byte> body, byte[] metadata)
    {
        body.AddRange(new byte[4]);
        var blocks = (metadata.Length + 15) / 16;
        body.Add((byte)blocks);
        body.AddRange(metadata);
        body.AddRange(new byte[(blocks * 16) - metadata.Length]);
    }

    private sealed class StubHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            response.Headers.TryAddWithoutValidation("icy-metaint", "4");
            return Task.FromResult(response);
        }
    }
}
