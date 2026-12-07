using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>What a course's short name (or, failing that, its category) says: UPT names every academic course
/// <c>S&lt;sem&gt;-&lt;L|M&gt;-&lt;FAC&gt;-&lt;PROG&gt;&lt;year&gt;-[&lt;sub&gt;-][O-]&lt;CODE&gt;</c> (313 of 313 parse, audit §3).
/// <see cref="Academic"/> false: a faculty or administration course (news, consultations, practice, thesis).</summary>
public sealed record CampusVirtualCourseCode(bool Academic, int? Year, int? Semester, string? Level, string? Faculty, string? Programme,
    string? Subgroup, bool Elective, string? Code);

/// <summary>The parts a course's sections are grouped into: section 0 (<see cref="Info"/>), then the course part and the
/// lab, seminar, project and exam parts, and what nothing classified (<see cref="Other"/>).</summary>
public enum CampusVirtualPart
{
    Info,
    Course,
    Lab,
    Seminar,
    Project,
    Exam,
    Other,
}

/// <summary>
/// Reading UPT's names (CampusPulse-ro/api#86): course short names and categories (the study year), the student's cohort
/// code, the academic term, and section and item names (the course part vs the lab part). Measured on cv.upt.ro
/// (<c>moodle-audit.md</c> §3, §4) and the test lab. Names are compared without diacritics and case.
/// </summary>
public static partial class CourseNames
{
    public static CampusVirtualCourseCode Parse(string shortName, string? categoryName)
    {
        var m = ShortNamePattern().Match(shortName.Trim());
        if (m.Success)
        {
            return new CampusVirtualCourseCode(true, int.Parse(m.Groups["year"].ValueSpan, CultureInfo.InvariantCulture),
                int.Parse(m.Groups["sem"].ValueSpan, CultureInfo.InvariantCulture), m.Groups["level"].Value, m.Groups["fac"].Value,
                m.Groups["prog"].Value, m.Groups["sub"].Success ? m.Groups["sub"].Value : null, m.Groups["opt"].Success,
                m.Groups["code"].Value);
        }

        if (categoryName is not null && YearOfCategory(categoryName) is { } year)
        {
            return new CampusVirtualCourseCode(true, year, null, null, null, null, null, false, null);
        }

        return new CampusVirtualCourseCode(false, null, null, null, null, null, null, false, null);
    }

    /// <summary>The year at the end of a category name: <c>L-AC-CTIEN-4</c>, <c>L-IEE-EE-3-COMUNE</c>,
    /// <c>L-MPT-IM-3 - Comune</c>, <c>L-ETCTI-IETCTI-1-A</c>, or a Master's Roman <c>… - II</c>.</summary>
    public static int? YearOfCategory(string categoryName)
    {
        var name = categoryName.Trim();
        if (CategoryYear().Match(name) is { Success: true } m)
        {
            return int.Parse(m.Groups["year"].ValueSpan, CultureInfo.InvariantCulture);
        }

        return CategoryRoman().Match(name) is { Success: true } r
            ? r.Groups["roman"].Value switch
            {
                "I" => 1,
                "II" => 2,
                "III" => 3,
                "IV" => 4,
                _ => null,
            }
            : null;
    }

    /// <summary>The academic year (its first calendar year) and semester on <paramref name="today"/> (Romanian date):
    /// semester 1 from September to February, semester 2 from 1 March (until the next September).</summary>
    public static (int StartYear, int Semester) Term(DateOnly today) => today.Month switch
    {
        >= 9 => (today.Year, 1),
        <= 2 => (today.Year - 1, 1),
        _ => (today.Year - 1, 2),
    };

    /// <summary>The academic year as UPT writes it: <c>2026-2027</c>.</summary>
    public static string AcademicYear(int startYear) => $"{startYear}-{startYear + 1}";

    /// <summary>The academic year a course with this start date belongs to.</summary>
    public static int? StartYearOf(DateTimeOffset? startDate) =>
        startDate is { } start ? Term(Timetable.RomanianTime.DateOf(start)).StartYear : null;

    /// <summary>The student's study year from their profile's cohort code (<c>institution</c>, <c>l_ac_ctien_2023</c> = the
    /// programme and the year the cohort started), in the academic year starting <paramref name="startYear"/>.</summary>
    public static int? YearOfCohort(string? institution, int startYear) =>
        institution is not null && CohortPattern().Match(institution.Trim().ToLowerInvariant()) is { Success: true } m
        && startYear - int.Parse(m.Groups["cohort"].ValueSpan, CultureInfo.InvariantCulture) + 1 is var year and >= 1 and <= 6
            ? year
            : null;

    /// <summary>A section's part from its name: the course part (lecture, course, curs), lab, seminar, project or exam;
    /// null when it says none. The first kind named wins ("Lab Tests" is a lab section).</summary>
    public static CampusVirtualPart? PartOfSection(string name) => FirstKind(Fold(name), SectionCourse());

    /// <summary>An item's part from its own name, stricter than a section's: "course" or "curs" counts only with a number
    /// ("Curs 3"), since "Course rules" is about the whole course. Generic words (assignment, materials) say nothing.</summary>
    public static CampusVirtualPart? PartOfItem(string name) => FirstKind(Fold(name), ItemCourse());

    /// <summary>A section named after a week ("Week 3", "Săptămâna 3") or a date range, as Moodle's weekly format names
    /// them ("1 March - 7 March").</summary>
    public static bool IsWeek(string name)
    {
        var folded = Fold(name);
        return WeekName().IsMatch(folded) || DateRangeName().IsMatch(folded);
    }

    /// <summary>A name without diacritics, in lower case, for comparing and searching ("Măsurări" → "masurari").</summary>
    public static string Fold(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var folded = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                folded.Append(char.ToLowerInvariant(c));
            }
        }

        return folded.ToString().Normalize(NormalizationForm.FormC);
    }

    private static CampusVirtualPart? FirstKind(string folded, Regex course)
    {
        (int At, CampusVirtualPart Part)? first = null;
        foreach (var (pattern, part) in new[]
                 {
                     (course, CampusVirtualPart.Course), (Lab(), CampusVirtualPart.Lab), (Seminar(), CampusVirtualPart.Seminar),
                     (Project(), CampusVirtualPart.Project), (Exam(), CampusVirtualPart.Exam),
                 })
        {
            if (pattern.Match(folded) is { Success: true } m && (first is null || m.Index < first.Value.At))
            {
                first = (m.Index, part);
            }
        }

        return first?.Part;
    }

    [GeneratedRegex(@"^S(?<sem>1|2|12)-(?<level>[LM])-(?<fac>[A-Za-z]+)-(?<prog>[A-Za-z]+(?:-[A-Za-z]+)*?)-?(?<year>[1-6])(?:-(?<sub>(?!O-)[A-Z]))?-(?<opt>O-)?(?<code>.+)$")]
    private static partial Regex ShortNamePattern();

    [GeneratedRegex(@"-\s*(?<year>[1-6])(?:\s*-\s*(?:comune|[a-z]))?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex CategoryYear();

    [GeneratedRegex(@"\s-\s*(?<roman>I{1,3}|IV)\s*$")]
    private static partial Regex CategoryRoman();

    [GeneratedRegex(@"^[lm]_[a-z]+_[a-z]+_(?<cohort>\d{4})$")]
    private static partial Regex CohortPattern();

    [GeneratedRegex(@"\b(?:lecture\w*|curs|cursul|cursuri\w*|course|courses)\b")]
    private static partial Regex SectionCourse();

    [GeneratedRegex(@"\blecture\w*\b|\b(?:curs|cursul|course)\s*\d+")]
    private static partial Regex ItemCourse();

    [GeneratedRegex(@"\blab(?:s|orator\w*)?\b|\blab\d+")]
    private static partial Regex Lab();

    [GeneratedRegex(@"\bseminar\w*\b")]
    private static partial Regex Seminar();

    [GeneratedRegex(@"\b(?:project\w*|proiect\w*)\b")]
    private static partial Regex Project();

    [GeneratedRegex(@"\b(?:exam\w*|examen\w*|evaluare\w*|evaluation\w*|colocvi\w*)\b")]
    private static partial Regex Exam();

    [GeneratedRegex(@"^(?:week|saptamana|sapt\.?|w)\s*\d+")]
    private static partial Regex WeekName();

    [GeneratedRegex(@"^\d{1,2}\s+\p{L}+\.?(?:\s+\d{4})?\s*-\s*\d{1,2}\s+\p{L}+\.?(?:\s+\d{4})?$")]
    private static partial Regex DateRangeName();
}
