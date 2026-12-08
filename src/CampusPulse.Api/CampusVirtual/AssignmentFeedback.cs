using System.Text.Json;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The teacher's feedback on one attempt of an assignment, as the student sees it on Campus Virtual: the grade
/// (<see cref="Grade"/>: Moodle's own text, "7,25 / 10,00" or a scale's item such as "Admis"; <see cref="GradeValue"/>: its
/// raw numbers), when it was graded, the feedback comments (<see cref="CommentsHtml"/>: sanitised, their images through the
/// file proxy), the annotated PDF (<see cref="AnnotatedPdf"/>: the teacher's notes drawn on the student's submission) and
/// feedback files, as file references the file proxy and file links serve. <see cref="Other"/>: any other feedback plugin
/// a site may have, by its name, text and files.
/// </summary>
public sealed record CampusVirtualAssignmentFeedback(string? Grade, CampusVirtualGradeValue? GradeValue, DateTimeOffset? GradedAt,
    string CommentsHtml, CampusVirtualFileRef? AnnotatedPdf, IReadOnlyList<CampusVirtualFileRef> Files,
    IReadOnlyList<CampusVirtualFeedbackPart> Other);

/// <summary>A feedback plugin the API has no name for: what Moodle shows of it (its text, sanitised, and its files).</summary>
public sealed record CampusVirtualFeedbackPart(string Type, string Name, string Html, IReadOnlyList<CampusVirtualFileRef> Files);

/// <summary>An earlier attempt at an assignment the teacher reopened: what the student handed in (<see cref="Text"/> as
/// plain text, <see cref="Files"/> as file references) and the teacher's feedback on it.</summary>
public sealed record CampusVirtualPreviousAttempt(int Number, CampusVirtualSubmissionStatus Status, DateTimeOffset? ModifiedAt, string Text,
    IReadOnlyList<CampusVirtualSubmittedFile> Files, CampusVirtualAssignmentFeedback? Feedback);

/// <summary>A file of an assignment's feedback or of an earlier attempt, as Moodle lists it.</summary>
public sealed record FeedbackFileSource(string Url, string Name, long? Bytes, string? MimeType, DateTimeOffset? ModifiedAt);

/// <summary>A feedback plugin the API has no name for, as Moodle lists it.</summary>
public sealed record FeedbackPartSource(string Type, string Name, string Html, IReadOnlyList<FeedbackFileSource> Files);

/// <summary>The feedback on one attempt as Moodle lists it, before its files are registered for the student and its HTML
/// sanitised. <see cref="GradeDisplay"/>: Moodle's text for the grade (HTML); <see cref="Grade"/>: the attempt's own raw grade
/// (assignment's record, not the gradebook's).</summary>
public sealed record FeedbackSource(string? GradeDisplay, double? Grade, DateTimeOffset? GradedAt, string CommentsHtml,
    FeedbackFileSource? AnnotatedPdf, IReadOnlyList<FeedbackFileSource> Files, IReadOnlyList<FeedbackPartSource> Other);

/// <summary>An earlier attempt as Moodle lists it (<c>previousattempts</c>).</summary>
public sealed record PreviousAttemptSource(int Number, CampusVirtualSubmissionStatus Status, DateTimeOffset? ModifiedAt, string TextHtml,
    IReadOnlyList<FeedbackFileSource> Files, FeedbackSource? Feedback);

/// <summary>
/// The teacher's feedback in <c>mod_assign_get_submission_status</c> (CampusPulse-ro/api#103), measured on the lab Moodle
/// (5.2.3, cv.upt.ro's build) and checked against cv.upt.ro's answers:
/// <list type="bullet">
/// <item><c>feedback</c> is there only when Moodle shows the student a grade or feedback (a grade hidden in the gradebook,
/// or not yet released through a marking workflow, isn't). Its <c>gradefordisplay</c> is the gradebook's grade as Moodle
/// writes it ("7,25&amp;nbsp;/&amp;nbsp;10,00", a scale's item, an override or a late penalty included); its <c>grade</c>
/// (the attempt's own record) and <c>plugins</c> only when the latest attempt has a grade record: a reopened assignment
/// shows the gradebook's grade (the last graded attempt's) with neither.</item>
/// <item><c>comments</c>: the feedback comments, HTML whose images are web service file URLs (the proxy's).</item>
/// <item><c>editpdf</c> lists nine file areas. Only <c>download</c> is feedback: the PDF Moodle makes when the teacher saves
/// a grade with annotations, the notes drawn on the student's submission. <c>combined</c> and <c>partial</c> are the
/// student's own files combined, <c>pages</c> and <c>readonlypages</c> their page images without the notes (made when the
/// teacher merely opens the annotator: cv.upt.ro has such grades with no annotated PDF), <c>stamps</c> the stamp images.
/// No web service gives the annotations themselves.</item>
/// <item><c>file</c>: the feedback files (<c>feedback_files</c>). <c>offline</c> (the teacher's grading worksheet) shows the
/// student nothing.</item>
/// <item><c>previousattempts</c>, newest first: each earlier attempt's submission and its own grade record, with
/// <c>gradefordisplay</c> and its feedback plugins.</item>
/// </list>
/// Reading the status logs "feedback viewed" on Campus Virtual when there is a grade, as opening the assignment there does.
/// </summary>
public static class AssignmentFeedback
{
    /// <summary>The latest attempt's feedback (<c>feedback</c>), or null when Moodle shows none.</summary>
    public static FeedbackSource? ParseLatest(JsonElement body)
    {
        if (MoodleJson.Object(body, "feedback") is not { } feedback)
        {
            return null;
        }

        var grade = MoodleJson.Object(feedback, "grade");
        return Parse(MoodleJson.Array(feedback, "plugins"), MoodleJson.String(feedback, "gradefordisplay"),
            grade is { } g ? RawGrade(g) : null, MoodleJson.Time(feedback, "gradeddate") ?? (grade is { } t ? MoodleJson.Time(t, "timemodified") : null));
    }

    /// <summary>The earlier attempts (<c>previousattempts</c>), newest first as Moodle lists them.</summary>
    public static IReadOnlyList<PreviousAttemptSource> ParsePrevious(JsonElement body) =>
    [
        .. MoodleJson.Array(body, "previousattempts").Select(attempt =>
        {
            var submission = MoodleJson.Object(attempt, "submission") ?? default;
            var (textHtml, files) = Assignments.SubmittedParts(submission);
            var grade = MoodleJson.Object(attempt, "grade");
            var feedback = grade is { } g
                ? Parse(MoodleJson.Array(attempt, "feedbackplugins"), MoodleJson.String(g, "gradefordisplay"), RawGrade(g), MoodleJson.Time(g, "timemodified"))
                : null;
            return new PreviousAttemptSource((int)Math.Clamp(MoodleJson.Number(attempt, "attemptnumber") ?? 0, 0, int.MaxValue),
                Assignments.StatusOf(submission), MoodleJson.Time(submission, "timemodified"), textHtml,
                [.. files.Select(FileOf).OfType<FeedbackFileSource>()], feedback);
        }),
    ];

    /// <summary>The attempt's own grade (<c>grade.grade</c>, "7.25000"); Moodle's -1 means not graded.</summary>
    private static double? RawGrade(JsonElement grade) => MoodleJson.Real(grade, "grade") is { } value and >= 0 ? value : null;

    private static FeedbackSource? Parse(IEnumerable<JsonElement> plugins, string? display, double? grade, DateTimeOffset? gradedAt)
    {
        var comments = "";
        FeedbackFileSource? annotated = null;
        var files = new List<FeedbackFileSource>();
        var other = new List<FeedbackPartSource>();
        foreach (var plugin in plugins)
        {
            var type = MoodleJson.String(plugin, "type") ?? "";
            switch (type)
            {
                case "comments":
                    comments = string.Concat(MoodleJson.Array(plugin, "editorfields").Select(f => MoodleJson.String(f, "text") ?? ""));
                    break;
                case "editpdf":
                    annotated ??= AreaFiles(plugin, "download").FirstOrDefault();
                    break;
                case "file":
                    files.AddRange(AreaFiles(plugin, "feedback_files"));
                    break;
                case "offline":
                    break;
                default:
                    var html = string.Concat(MoodleJson.Array(plugin, "editorfields").Select(f => MoodleJson.String(f, "text") ?? ""));
                    var own = MoodleJson.Array(plugin, "fileareas").SelectMany(a => MoodleJson.Array(a, "files")).Select(FileOf)
                        .OfType<FeedbackFileSource>().ToList();
                    if (html.Trim().Length > 0 || own.Count > 0)
                    {
                        other.Add(new FeedbackPartSource(type, MoodleText.Plain(MoodleJson.String(plugin, "name") ?? type), html, own));
                    }

                    break;
            }
        }

        var shown = display is not null && MoodleText.Formatted(display).Length > 0;
        return !shown && grade is null && comments.Trim().Length == 0 && annotated is null && files.Count == 0 && other.Count == 0
            ? null
            : new FeedbackSource(shown ? display : null, grade, gradedAt, comments, annotated, files, other);
    }

    private static IEnumerable<FeedbackFileSource> AreaFiles(JsonElement plugin, string area) =>
        MoodleJson.Array(plugin, "fileareas").Where(a => MoodleJson.String(a, "area") == area)
            .SelectMany(a => MoodleJson.Array(a, "files")).Select(FileOf).OfType<FeedbackFileSource>();

    private static FeedbackFileSource? FileOf(JsonElement file) =>
        MoodleJson.String(file, "fileurl") is { } url
            ? new FeedbackFileSource(url, MoodleJson.String(file, "filename") ?? "", MoodleJson.Number(file, "filesize"),
                MoodleJson.String(file, "mimetype"), MoodleJson.Time(file, "timemodified"))
            : null;

    /// <summary>
    /// The latest attempt's feedback for the student: files registered for them (<paramref name="files"/>), HTML sanitised,
    /// the grade's numbers from the gradebook (<paramref name="gradebook"/>, the same item the course's grades show: an
    /// override or a penalty included), so they always agree with <see cref="CampusVirtualAssignmentFeedback.Grade"/>.
    /// </summary>
    public static CampusVirtualAssignmentFeedback? Resolve(FeedbackSource? source, CampusVirtualAssignment rules, CampusVirtualGradeValue? gradebook,
        CampusVirtualFiles files, Guid userId) =>
        source is null ? null : Build(source, rules, source.GradeDisplay is null ? null : gradebook, files, userId);

    /// <summary>An earlier attempt for the student. Its grade's numbers are the attempt's own record (the gradebook holds only the
    /// latest), out of the assignment's points; a scale's item has only its text.</summary>
    public static CampusVirtualPreviousAttempt ResolveAttempt(PreviousAttemptSource source, CampusVirtualAssignment rules, CampusVirtualFiles files,
        Guid userId)
    {
        var value = source.Feedback?.Grade is { } grade && rules is { Grading: CampusVirtualGrading.Points, MaxGrade: { } max and > 0 }
            ? new CampusVirtualGradeValue(grade, 0, max, Math.Round(grade / max * 100, 2), null)
            : null;
        var submitted = source.Files.Select(f => new CampusVirtualSubmittedFile(f.Name, f.Bytes ?? 0, f.MimeType,
                files.Register(userId, rules.CourseId, f.Url, f.Name, f.MimeType, f.Bytes, f.ModifiedAt)?.FileId))
            .ToList();
        return new CampusVirtualPreviousAttempt(source.Number, source.Status, source.ModifiedAt, MoodleText.HtmlToText(source.TextHtml), submitted,
            source.Feedback is { } feedback ? Build(feedback, rules, value, files, userId) : null);
    }

    private static CampusVirtualAssignmentFeedback Build(FeedbackSource source, CampusVirtualAssignment rules, CampusVirtualGradeValue? value,
        CampusVirtualFiles files, Guid userId)
    {
        CampusVirtualFileRef? Ref(FeedbackFileSource file) =>
            files.Register(userId, rules.CourseId, file.Url, file.Name, file.MimeType, file.Bytes, file.ModifiedAt);
        return new CampusVirtualAssignmentFeedback(source.GradeDisplay is { } display ? MoodleText.Formatted(display) : null, value, source.GradedAt,
            files.CleanHtml(userId, rules.CourseId, source.CommentsHtml), source.AnnotatedPdf is { } pdf ? Ref(pdf) : null,
            [.. source.Files.Select(Ref).OfType<CampusVirtualFileRef>()],
            [
                .. source.Other.Select(part => new CampusVirtualFeedbackPart(part.Type, part.Name, files.CleanHtml(userId, rules.CourseId, part.Html),
                    [.. part.Files.Select(Ref).OfType<CampusVirtualFileRef>()])),
            ]);
    }

    /// <summary>The assignment's item in a course's grade report (<c>gradereport_user_get_grade_items</c>), as the course's
    /// grades give it; null when the report has no such item for the student (hidden, or none).</summary>
    public static CampusVirtualGradeValue? GradebookValue(JsonElement report, CampusVirtualAssignment rules) =>
        MoodleJson.Array(MoodleJson.Array(report, "usergrades").FirstOrDefault(), "gradeitems")
            .Where(i => MoodleJson.String(i, "itemmodule") == "assign" && MoodleJson.Number(i, "iteminstance") == rules.Id
                && (MoodleJson.Number(i, "itemnumber") ?? 0) == 0 && MoodleJson.Bool(i, "gradeishidden") != true)
            .Select(Grades.ValueOf).Cast<CampusVirtualGradeValue?>().FirstOrDefault();
}
