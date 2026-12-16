using System.Text;

namespace smodr.Tests.Fixtures;

/// <summary>
///     The browser extension's playlist fixtures (shoutkit-browser-extension#287), byte for byte: CRLF and a BOM
///     included, kept by the <c>* -text</c> rule beside them. Decoded as UTF-8 without dropping the BOM, as the
///     Android and iOS ports read them.
/// </summary>
internal static class PlaylistFixture
{
    public static string Read(string name)
    {
        return Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures",
            "Playlists", name)));
    }
}
