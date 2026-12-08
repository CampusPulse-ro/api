using System.Globalization;
using CampusPulse.Api.Timetable;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// Dates and times that only come as Moodle's text, in the student's language (a plugin's app template gives no timestamp):
/// "Tuesday, 8 December 2026, 16:24", "marți, 8 decembrie 2026, 16:24", "Tue 8 Dec 2026 4:34PM". Read in Romanian time
/// (Campus Virtual's zone); null when the text isn't in a known shape (another language, another format), never a guess.
/// </summary>
public static class MoodleDates
{
    private static readonly Dictionary<string, int> Months = new(StringComparer.Ordinal)
    {
        ["january"] = 1,
        ["february"] = 2,
        ["march"] = 3,
        ["april"] = 4,
        ["may"] = 5,
        ["june"] = 6,
        ["july"] = 7,
        ["august"] = 8,
        ["september"] = 9,
        ["october"] = 10,
        ["november"] = 11,
        ["december"] = 12,
        ["jan"] = 1,
        ["feb"] = 2,
        ["mar"] = 3,
        ["apr"] = 4,
        ["jun"] = 6,
        ["jul"] = 7,
        ["aug"] = 8,
        ["sep"] = 9,
        ["sept"] = 9,
        ["oct"] = 10,
        ["nov"] = 11,
        ["dec"] = 12,
        ["ianuarie"] = 1,
        ["februarie"] = 2,
        ["martie"] = 3,
        ["aprilie"] = 4,
        ["mai"] = 5,
        ["iunie"] = 6,
        ["iulie"] = 7,
        ["septembrie"] = 9,
        ["octombrie"] = 10,
        ["noiembrie"] = 11,
        ["decembrie"] = 12,
        ["ian"] = 1,
        ["iun"] = 6,
        ["iul"] = 7,
        ["noi"] = 11,
    };

    /// <summary>A month's number from its English or Romanian name, full or short, any case, with or without a dot.</summary>
    public static int? Month(string name) => Months.TryGetValue(name.ToLowerInvariant().TrimEnd('.'), out var month) ? month : null;

    /// <summary>The instant of a day and a clock time in Romania; <paramref name="meridiem"/> "am"/"pm" or empty (24-hour).
    /// Null for a date or time that doesn't exist.</summary>
    public static DateTimeOffset? Instant(int year, int month, int day, int hour, int minute, string meridiem)
    {
        hour = meridiem.ToLowerInvariant() switch
        {
            "am" => hour % 12,
            "pm" => (hour % 12) + 12,
            _ => hour,
        };
        try
        {
            return RomanianTime.Instant(new DateOnly(year, month, day), new TimeOnly(hour, minute));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    internal static int Int(string digits) => int.Parse(digits, CultureInfo.InvariantCulture);
}
