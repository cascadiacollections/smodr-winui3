using System.Text;
using System.Text.Json;
using smodr.Models;
using smodr.Services;

namespace smodr.Tests.Services;

/// <summary>
///     Seeded property tests for a favorites backup, a file the user picked that may have come from anywhere
///     (shoutkit#329). Entries are built from the URLs, names and IDs a hostile or hand-edited file might hold, and
///     whatever a preview would add must be playable, safe to show and listed once. RADIO_PROPERTY_CASES raises the
///     run count (default 500); FAVORITES_SEED picks another seed.
/// </summary>
[TestClass]
[TestCategory("ParserFuzz")]
public sealed class FavoritesTransferPropertyTests
{
    private const int DefaultRuns = 500;
    private const int DefaultSeed = 329;
    private const int MaximumEntries = 12;

    private static readonly string[] _urls =
    [
        "https://stream.example/a", "http://stream.example/b", "HTTPS://Stream.Example/C", " https://pad.example/d ",
        "http://stream.example:8000/;", "https://user:pw@stream.example/e", "http:///no-host", "https:///no-host.png",
        "file:///etc/passwd", "file:///C:/music.mp3", "javascript:alert(1)", "JaVaScRiPt:alert(1)",
        "data:audio/mpeg;base64,AAAA", "data:image/svg+xml,<svg onload=alert(1)>", "ftp://stream.example/f",
        "mms://stream.example/g", "//stream.example/h", "/relative.mp3", "stream.example/i", @"\\server\share\a.mp3",
        "ms-appx:///Assets/logo.png", "http://[::1]/j", "http://127.0.0.1/k", "", "   ", "https://stream.example/\u0007"
    ];

    private static readonly string[] _names = ["Jazz FM", "  Padded  ", "", "   ", "Line\nbreak", "Ω Radio", "\t"];

    private static readonly string[] _ids =
        ["96062a7b-0601-11e8-ae97-52543be04c81", "9608b51d-0601-11e8-ae97-52543be04c81", "a", "A", "", "  ", "b"];

    private static int Runs => int.TryParse(Environment.GetEnvironmentVariable("RADIO_PROPERTY_CASES"),
        out var runs) && runs > 0
        ? runs
        : DefaultRuns;

    private static int Seed => int.TryParse(Environment.GetEnvironmentVariable("FAVORITES_SEED"), out var seed)
        ? seed
        : DefaultSeed;

    [TestMethod]
    public void AnyBackupAddsOnlyPlayableNamedStationsOnce()
    {
        var seed = Seed;
        var random = new Random(seed);
        for (var run = 0; run < Runs; run++)
        {
            var json = Backup(random);
            try
            {
                Check(json);
            }
            catch (AssertFailedException failure)
            {
                throw new AssertFailedException($"Run {run} of seed {seed}, backup {json}: {failure.Message}",
                    failure);
            }
        }
    }

    private static void Check(string json)
    {
        var preview = FavoritesTransfer.Preview(Encoding.UTF8.GetBytes(json), []);
        Assert.IsTrue(preview.IsValid);
        var added = preview.StationsToAdd;
        for (var index = 0; index < added.Count; index++)
        {
            var station = added[index];
            Assert.IsTrue(IsWebUrl(station.StreamUrl), $"stream {station.StreamUrl}");
            Assert.IsFalse(string.IsNullOrWhiteSpace(station.Name));
            Assert.AreEqual(station.Name.Trim(), station.Name);
            Assert.IsFalse(station.Name.Any(char.IsControl));
            Assert.IsTrue(station.ArtworkUrl.Length == 0 || IsWebUrl(station.ArtworkUrl),
                $"artwork {station.ArtworkUrl}");
            for (var other = 0; other < index; other++)
            {
                Assert.IsFalse(RadioStationIdentity.Matches(added[other], station), "listed once");
            }
        }

        // What an import would add comes back the same when exported and previewed again.
        var again = FavoritesTransfer.Preview(Encoding.UTF8.GetBytes(FavoritesTransfer.Export(added)), []);
        CollectionAssert.AreEqual(added.Select(static s => (s.Id, s.Name, s.StreamUrl, s.ArtworkUrl)).ToArray(),
            again.StationsToAdd.Select(static s => (s.Id, s.Name, s.StreamUrl, s.ArtworkUrl)).ToArray());
        Assert.AreEqual(0, again.InvalidCount);
    }

    /// <summary>http or https with a host, no login, and nothing a WinUI image or player would read as local.</summary>
    private static bool IsWebUrl(string value)
    {
        return value == value.Trim()
               && Uri.TryCreate(value, UriKind.Absolute, out var uri)
               && uri.Scheme is "http" or "https"
               && uri.Host.Length != 0
               && uri.UserInfo.Length == 0
               && !uri.IsUnc
               && !uri.IsFile;
    }

    private static string Backup(Random random)
    {
        var entries = new List<Dictionary<string, object>>();
        var count = random.Next(MaximumEntries + 1);
        for (var index = 0; index < count; index++)
        {
            var entry = new Dictionary<string, object>
            {
                ["id"] = Pick(random, _ids),
                ["name"] = Pick(random, _names),
                ["streamURL"] = Pick(random, _urls),
                ["genre"] = "jazz"
            };
            if (random.Next(2) == 0)
            {
                entry["artworkURL"] = Pick(random, _urls);
            }

            if (random.Next(2) == 0)
            {
                entry["sortIndex"] = random.Next(-2, 4);
            }

            entries.Add(entry);
        }

        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["schemaVersion"] = 1,
            ["favorites"] = entries
        });
    }

    private static string Pick(Random random, string[] values)
    {
        return values[random.Next(values.Length)];
    }
}
