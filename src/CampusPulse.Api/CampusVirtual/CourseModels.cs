using System.Text.Json.Serialization;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>Where a course stands for the student: <see cref="Active"/>; <see cref="NoAccess"/> (Campus Virtual says
/// "No access rights" and CampusPulse kept nothing); <see cref="History"/> (no access, but CampusPulse kept its structure
/// and grades: read-only).</summary>
public enum CampusVirtualCourseAccess
{
    Active,
    NoAccess,
    History,
}

/// <summary>A courses-list group: the student's own year (<see cref="YourYear"/>, one group per semester), another year
/// they are in, faculty and administration courses, or a past academic year CampusPulse kept.</summary>
public enum CampusVirtualCourseGroupKind
{
    YourYear,
    OtherYear,
    Faculty,
    Past,
}

/// <summary>A semester of the student's own year compared with today's: this one, the next one (semester 2 during
/// semester 1), or an earlier one (semester 1 during semester 2).</summary>
public enum CampusVirtualSemesterState
{
    Current,
    Upcoming,
    Earlier,
}

/// <summary>A course in the list. <see cref="Code"/>: what its short name says (study year, semester, elective…).
/// <see cref="Staff"/>: the course's contacts by name. <see cref="Progress"/>: Campus Virtual's completion percentage,
/// when it tracks one. <see cref="NextDueAt"/> and <see cref="DueCount"/>: the soonest open deadline and how many fall in
/// the next 14 days. <see cref="NewCount"/>: items added or changed since the student's last visit (from what CampusPulse
/// kept; 0 before the course page was opened once). <see cref="LastVisitAt"/>: when the student last left the course page
/// (<c>POST …/visits</c>; "new since Tuesday"), null before the first.</summary>
public sealed record CampusVirtualCourseSummary(long Id, string ShortName, string FullName, CampusVirtualCourseCode Code,
    string? CategoryName, DateTimeOffset? StartDate, CampusVirtualCourseAccess Access, IReadOnlyList<string> Staff, double? Progress,
    DateTimeOffset? NextDueAt, int DueCount, int NewCount, string CvUrl, DateTimeOffset? LastVisitAt = null, CampusVirtualCourseCounts? Counts = null);

/// <summary>"5 of 7 handed in": the course's assignments and how many the student submitted for grading; its graded
/// quizzes and how many they finished an attempt of. Kept by the poller (assignments every 6 hours and after a save
/// through the API, quizzes with the grades); null until it first counted.</summary>
public sealed record CampusVirtualCourseCounts(int? Assignments, int? HandedIn, int? Quizzes, int? Attempted, DateTimeOffset? CountedAt);

/// <summary>One group of the courses list, in the order the list shows them. <see cref="Year"/> for year groups,
/// <see cref="Semester"/> and <see cref="SemesterState"/> for the student's own year, <see cref="AcademicYear"/> for past
/// years (<c>2025-2026</c>).</summary>
public sealed record CampusVirtualCourseGroup(CampusVirtualCourseGroupKind Kind, int? Year, int? Semester,
    CampusVirtualSemesterState? SemesterState, string? AcademicYear, IReadOnlyList<CampusVirtualCourseSummary> Courses);

/// <summary>Body of <c>GET /me/campus-virtual/courses</c>: the academic year and semester today, the student's study year
/// (null when neither their profile nor their courses say it; then no group is <c>yourYear</c>), and the groups.</summary>
public sealed record CampusVirtualCourseList(string AcademicYear, int Semester, int? StudentYear, IReadOnlyList<CampusVirtualCourseGroup> Groups);

/// <summary>A role from the student's timetable for this course, when one person matches its teacher unambiguously.</summary>
public enum CampusVirtualStaffRole
{
    Lecture,
    Lab,
    Seminar,
    Project,
}

/// <summary>A teaching person of the course. <see cref="Roles"/>: from the student's timetable (empty: "Teaching staff",
/// never a guess). <see cref="CanMessage"/> / <see cref="RequiresContact"/>: Campus Virtual messaging.
/// <see cref="Online"/>: only when they show it. <see cref="Photo"/>: through the file proxy, null without one.</summary>
public sealed record CampusVirtualStaffMember(long Id, string FullName, IReadOnlyList<CampusVirtualStaffRole> Roles, bool CanMessage,
    bool RequiresContact, bool? Online, CampusVirtualFileRef? Photo);

/// <summary>Body of <c>GET /me/campus-virtual/courses/{courseId}</c>: the header and the staff.</summary>
public sealed record CampusVirtualCourseDetail(long Id, string ShortName, string FullName, CampusVirtualCourseCode Code,
    string? CategoryName, DateTimeOffset? StartDate, string SummaryHtml, CampusVirtualFileRef? Image,
    IReadOnlyList<CampusVirtualStaffMember> Staff, string CvUrl, long? NewsForumCmid = null);

/// <summary>How a course's contents are arranged: grouped by part (<see cref="Parts"/>: it has a lecture-type section
/// and a lab-, seminar- or project-type one), by week as the teacher does (<see cref="Weeks"/>), or as on Campus Virtual
/// (<see cref="Plain"/>).</summary>
public enum CampusVirtualContentsMode
{
    Parts,
    Weeks,
    Plain,
}

/// <summary>Where an item's or a section's part came from: its section's name, its own name, the student's re-tag, or
/// nothing (<see cref="None"/>: it is in Other).</summary>
public enum CampusVirtualPartSource
{
    Section,
    Item,
    Student,
    None,
}

/// <summary>A date an activity shows ("Opened", "Due"): Campus Virtual's label and the instant.</summary>
public sealed record CampusVirtualItemDate(string Label, DateTimeOffset At, string? Kind = null);

/// <summary>A link item's target: the address, its domain, the service in words when known (<c>youtube</c>,
/// <c>sharepoint</c>, <c>onedrive</c>, <c>teams</c>, <c>google</c>, <c>dropbox</c>, <c>zoom</c>), and an embed address
/// for YouTube.</summary>
public sealed record CampusVirtualLink(string Url, string Domain, string? Service, string? EmbedUrl);

/// <summary>
/// An item of a course section. <see cref="Part"/> (mode <c>parts</c>) and its <see cref="PartSource"/>;
/// <see cref="MovedFrom"/>: the section it is in on Campus Virtual when its own name moved it to another part;
/// <see cref="KindChip"/> (mode <c>weeks</c>): Lecture, Lab… from its name. <see cref="Available"/> false: restricted,
/// <see cref="Restriction"/> says why in plain text. <see cref="Done"/>: completion, where Campus Virtual tracks it
/// (null: not tracked). <see cref="Files"/> for files and folders, <see cref="Link"/> for URLs, <see cref="Html"/> for
/// labels (sanitised, files through the proxy), <see cref="Subsection"/> for a Moodle 5 subsection (nested).
/// </summary>
public sealed record CampusVirtualItem(long Cmid, string ModName, string Name, CampusVirtualPart? Part, CampusVirtualPartSource? PartSource,
    string? MovedFrom, CampusVirtualPart? KindChip, bool Available, string? Restriction, bool IsNew, bool? Done,
    IReadOnlyList<CampusVirtualItemDate> Dates, IReadOnlyList<CampusVirtualFileRef> Files, CampusVirtualLink? Link, string? Html,
    CampusVirtualSection? Subsection, string CvUrl);

/// <summary>A course section, in the teacher's order. <see cref="Part"/>: the section's own part (mode <c>parts</c>),
/// <see cref="Retagged"/>: the student set it. <see cref="IsNew"/>: it holds new items.</summary>
public sealed record CampusVirtualSection(long Id, int Number, string Name, string SummaryHtml, CampusVirtualPart? Part,
    CampusVirtualPartSource? PartSource, bool Retagged, bool IsNew, IReadOnlyList<CampusVirtualItem> Items);

/// <summary>A part and how many items it holds (mode <c>parts</c>), in the order the parts are shown.</summary>
public sealed record CampusVirtualPartCount(CampusVirtualPart Part, int Count);

/// <summary>Body of <c>GET /me/campus-virtual/courses/{courseId}/contents</c> (and the kept copy in history): the mode,
/// the parts with their counts (mode <c>parts</c>; Other always listed when it holds anything), and the sections. Hidden
/// sections and items are left out, empty sections too unless they have a summary.</summary>
public sealed record CampusVirtualContents(long CourseId, CampusVirtualContentsMode Mode, IReadOnlyList<CampusVirtualPartCount> Parts,
    IReadOnlyList<CampusVirtualSection> Sections, DateTimeOffset TakenAt);

/// <summary>Body of <c>PUT /me/campus-virtual/courses/{courseId}/section-parts</c>, and its answer: the student's re-tags,
/// section id → part (an empty map resets them).</summary>
public sealed record CampusVirtualSectionParts(IReadOnlyDictionary<string, CampusVirtualPart> Parts);

/// <summary>A grade: the raw value (null: not graded yet), its range and percentage, from Campus Virtual's numbers, never
/// its formatted strings. <see cref="Text"/>: Moodle's own text for the grade when the item isn't graded in numbers (a
/// scale's item such as "Admis", a letter), to show instead of the numbers (a scale's are its items' positions: "2 / 2");
/// null for points and while not graded.</summary>
public sealed record CampusVirtualGradeValue(double? Grade, double Min, double Max, double? Percentage, string? Text);

/// <summary>A grade item. <see cref="Kind"/>: Campus Virtual's item type (<c>mod</c>, <c>manual</c>…),
/// <see cref="Module"/> and <see cref="Cmid"/> for an activity's. <see cref="FeedbackHtml"/>: sanitised.
/// <see cref="IsNew"/>: graded or changed since the student's last visit to the course.</summary>
public sealed record CampusVirtualGradeItem(long Id, string Name, string Kind, string? Module, long? Cmid, CampusVirtualGradeValue Value,
    string FeedbackHtml, bool Locked, DateTimeOffset? GradedAt, bool IsNew, DateTimeOffset? SubmittedAt = null);

/// <summary>A grade category: its name (null for the course's own top category), its subtotal when it has one, and its
/// items.</summary>
public sealed record CampusVirtualGradeCategory(long Id, string? Name, CampusVirtualGradeValue? Total, IReadOnlyList<CampusVirtualGradeItem> Items);

/// <summary>Body of <c>GET /me/campus-virtual/courses/{courseId}/grades</c>. <see cref="Available"/> false: the course
/// shows no grades to students (administration courses). <see cref="CourseTotal"/>: Campus Virtual's course total, which
/// may not count everything (the student's final grade is in UPT's records): show it last and quiet.</summary>
public sealed record CampusVirtualGrades(long CourseId, bool Available, IReadOnlyList<CampusVirtualGradeCategory> Categories,
    CampusVirtualGradeValue? CourseTotal, DateTimeOffset TakenAt);

/// <summary>Body of <c>GET /me/campus-virtual/activities/{cmid}</c>: any activity's common facts, and what the API can
/// show of its kind: a page's HTML, a file's or folder's files, a link, a label's HTML. Assignments, quizzes, forums…
/// have endpoints of their own; an activity CampusPulse can't show opens on Campus Virtual (<see cref="CvUrl"/>).</summary>
public sealed record CampusVirtualActivity(long Cmid, long CourseId, string ModName, string Name, bool Available, string? Restriction,
    IReadOnlyList<CampusVirtualItemDate> Dates, string DescriptionHtml, string? PageHtml, IReadOnlyList<CampusVirtualFileRef> Files,
    CampusVirtualLink? Link, string CvUrl);

/// <summary>What a search result is.</summary>
public enum CampusVirtualSearchKind
{
    Course,
    Section,
    Activity,
    File,
    Label,
}

/// <summary>A search result: what it is, its name, its course and section, the activity (<see cref="Cmid"/>) or file
/// (<see cref="FileId"/>) it opens, and for labels a short excerpt.</summary>
public sealed record CampusVirtualSearchResult(CampusVirtualSearchKind Kind, string Name, long CourseId, string CourseName, string? SectionName,
    long? Cmid, string? ModName, Guid? FileId, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Excerpt);

/// <summary>Body of <c>GET /me/campus-virtual/search</c>: the results (at most 50), and whether there were more.</summary>
public sealed record CampusVirtualSearchResults(string Query, IReadOnlyList<CampusVirtualSearchResult> Results, bool More);

/// <summary>A course CampusPulse kept after Campus Virtual stopped giving access.</summary>
public sealed record CampusVirtualKeptCourse(long Id, string ShortName, string FullName, CampusVirtualCourseCode Code, DateTimeOffset? KeptAt,
    DateTimeOffset? AccessLostAt);

/// <summary>An academic year of kept courses.</summary>
public sealed record CampusVirtualHistoryYear(string AcademicYear, IReadOnlyList<CampusVirtualKeptCourse> Courses);

/// <summary>Body of <c>GET /me/campus-virtual/history</c>: past years, newest first.</summary>
public sealed record CampusVirtualHistory(IReadOnlyList<CampusVirtualHistoryYear> Years);

/// <summary>Body of <c>GET /me/campus-virtual/history/{courseId}</c>: what CampusPulse kept of a course, read-only.
/// Files open only if the device saved them (their bytes were never kept).</summary>
public sealed record CampusVirtualKeptCourseDetail(CampusVirtualKeptCourse Course, CampusVirtualContents? Contents, CampusVirtualGrades? Grades);
