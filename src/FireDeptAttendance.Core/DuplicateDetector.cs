using System.Text.RegularExpressions;

namespace FireDeptAttendance.Core;

/// <summary>
/// Finds accidental duplicate runs (calls). Two calls are duplicates when their location
/// (<see cref="Event.Location"/>), call type (<see cref="Event.Title"/>) and set of present
/// members all match. Text is compared trimmed, case-insensitive, with internal whitespace
/// collapsed. Date, in/out-of-town and multiplier are ignored. Meetings are never checked,
/// and calls whose location and call type are both blank are skipped.
/// </summary>
public static class DuplicateDetector
{
    private static readonly Regex Ws = new(@"\s+", RegexOptions.Compiled);

    public static string Normalize(string? s) => Ws.Replace((s ?? "").Trim(), " ").ToLowerInvariant();

    /// <summary>Comparable key, or null when the call should not be checked.</summary>
    public static string? Key(string? location, string? callType, IEnumerable<long> attendees)
    {
        var loc = Normalize(location);
        var type = Normalize(callType);
        if (loc.Length == 0 && type.Length == 0) return null;
        var ids = string.Join(",", attendees.Distinct().OrderBy(i => i));
        return loc + "\u001f" + type + "\u001f" + ids;
    }

    /// <summary>
    /// Existing calls that match a call about to be saved. <paramref name="excludeId"/> is the id
    /// of the call being edited, so it never matches itself. Returns nothing for meetings.
    /// </summary>
    public static List<Event> FindMatches(Database db, string eventType, string? location, string? callType,
                                          IEnumerable<long> attendees, long? excludeId = null)
    {
        if (eventType != "call") return new();
        var key = Key(location, callType, attendees);
        if (key == null) return new();
        var present = db.PresentMembersByEvent();
        return db.GetAllEvents()
            .Where(e => e.IsCall && e.Id != excludeId &&
                        Key(e.Location, e.Title, present.GetValueOrDefault(e.Id) ?? new HashSet<long>()) == key)
            .ToList();
    }

    /// <summary>Every group of two or more duplicate calls in the database, ordered by date.</summary>
    public static List<List<Event>> FindAllGroups(Database db)
    {
        var present = db.PresentMembersByEvent();
        return db.GetAllEvents()
            .Where(e => e.IsCall)
            .Select(e => (Ev: e, Key: Key(e.Location, e.Title, present.GetValueOrDefault(e.Id) ?? new HashSet<long>())))
            .Where(t => t.Key != null)
            .GroupBy(t => t.Key!)
            .Where(g => g.Count() > 1)
            .Select(g => g.Select(t => t.Ev).OrderBy(e => e.EventDate).ThenBy(e => e.Id).ToList())
            .OrderBy(g => g[0].EventDate).ThenBy(g => g[0].Id)
            .ToList();
    }

    /// <summary>One-line description used in the warning and scan dialogs.</summary>
    public static string Describe(Event e, long attendeeCount)
    {
        var cat = e.CallCategory == "out_of_town" ? "Out-of-Town" : e.CallCategory == "in_town" ? "In-Town" : "—";
        var type = string.IsNullOrWhiteSpace(e.Title) ? "(no call type)" : e.Title.Trim();
        var loc = string.IsNullOrWhiteSpace(e.Location) ? "(no location)" : e.Location.Trim();
        return $"{DateUtil.IsoToUs(e.EventDate)}  •  {type}  •  {loc}  •  {cat}  •  {attendeeCount} attending";
    }
}
