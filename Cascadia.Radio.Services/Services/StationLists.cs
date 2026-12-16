using smodr.Models;

namespace smodr.Services;

internal static class StationLists
{
    /// <summary>
    ///     The first of each station, in order. Saved lists from older builds, hand-edited files or old directory
    ///     snapshots can repeat one, which showed it twice (and crashed Android TV's keyed lists).
    /// </summary>
    public static List<RadioStation> Distinct(IEnumerable<RadioStation> stations)
    {
        var result = new List<RadioStation>();
        foreach (var station in stations)
        {
            if (!result.Exists(kept => RadioStationIdentity.Matches(kept, station)))
            {
                result.Add(station);
            }
        }

        return result;
    }
}
