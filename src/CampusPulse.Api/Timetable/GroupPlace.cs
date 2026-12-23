using CampusPulse.Domain.Timetable;

namespace CampusPulse.Api.Timetable;

/// <summary>Where a study group is in the faculty, whatever the semester: its programme, year, series, group and subgroup. The same
/// place in the other semester of an academic year is the same group of people (CampusPulse-ro/api#187).</summary>
public readonly record struct GroupPlace(Guid ProgrammeId, int Year, string Series, int Group, int Subgroup)
{
    public static GroupPlace Of(StudyGroup group) => new(group.ProgrammeId, group.Year, group.Series, group.Group, group.Subgroup);
}
