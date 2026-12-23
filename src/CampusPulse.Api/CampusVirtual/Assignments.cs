using System.Text.Json;
using System.Text.Json.Serialization;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>An online text part: <see cref="WordLimit"/> when the teacher set one.</summary>
public sealed record CampusVirtualOnlineTextRules(int? WordLimit);

/// <summary>A file part: at most <see cref="MaxFiles"/> files of at most <see cref="MaxBytes"/> each (0: the site's
/// limit), of <see cref="Types"/> (extensions such as <c>.pdf</c>; empty: any). <see cref="UnknownTypes"/>: the teacher's
/// list holds a type that can't be turned into extensions, so files can't be checked and none are uploaded through the
/// API.</summary>
public sealed record CampusVirtualFileRules(int MaxFiles, long MaxBytes, IReadOnlyList<string> Types, bool UnknownTypes);

/// <summary>How an assignment is graded: <see cref="Points"/> (out of the assignment's maximum), <see cref="Scale"/> (one of a
/// scale's items, such as "Admis"), or <see cref="None"/>.</summary>
public enum CampusVirtualGrading
{
    None,
    Points,
    Scale,
}

/// <summary>An assignment and the rules a submission must follow. Times are null when not set. <see cref="Drafts"/>:
/// saving keeps a draft and "submit for grading" is a separate step; without drafts a save submits.
/// <see cref="Statement"/>: the statement the student must accept to submit, when the assignment requires one.
/// <see cref="OnlineText"/> / <see cref="Files"/>: the parts a submission has (null: not this one). <see cref="Grading"/>:
/// how the teacher grades it; <see cref="MaxGrade"/> the points it is graded out of (only for points).
/// <see cref="ExtensionDue"/>: the student's extension (until then they may still submit, whatever <see cref="DueAt"/> and
/// <see cref="CutoffAt"/> say): fresh in the assignment's detail; in the list, as the student's own read of the assignment last
/// said it, null when unknown or none (Moodle's lists don't give it; CampusPulse-ro/api#122). <see cref="GroupWork"/>: a group
/// hands in one submission together, so what is saved replaces it for everyone in the group.</summary>
public sealed record CampusVirtualAssignment(long Id, long Cmid, long CourseId, string CourseName, string Name, DateTimeOffset? OpensAt,
    DateTimeOffset? DueAt, DateTimeOffset? CutoffAt, bool Drafts, string? Statement, CampusVirtualOnlineTextRules? OnlineText,
    CampusVirtualFileRules? Files, CampusVirtualGrading Grading, double? MaxGrade, DateTimeOffset? ExtensionDue, bool GroupWork);

public enum CampusVirtualSubmissionStatus
{
    None,
    New,
    Draft,
    Submitted,
    Reopened,
}

/// <summary>A file of the student's submission. <see cref="FileId"/>: its file reference (the file proxy serves it, and a
/// save's <c>keep</c> names it to keep it).</summary>
public sealed record CampusVirtualSubmittedFile(string Name, long Bytes, string? MimeType, Guid? FileId = null);

/// <summary>Where a submitted file is on Campus Virtual: its URL as Moodle gives it, and when it changed.</summary>
public sealed record SubmittedFileSource(string? Url, DateTimeOffset? ModifiedAt);

/// <summary>Whose submission a group assignment's is, as the status says it: the student's group (<see cref="Id"/>; null: Moodle's
/// "default group", everyone who is in no group or in several), how many of its members still have to submit
/// (<see cref="WaitingFor"/>, only when the teacher wants everyone to), and whether the student has.</summary>
public sealed record SubmissionGroup(long? Id, int WaitingFor, bool SubmittedByYou);

/// <summary>The student's own submission (a group assignment's: their group's), as Moodle reports it
/// (<c>mod_assign_get_submission_status</c>). The online
/// text is <see cref="TextHtml"/> as Moodle stores it, and <see cref="Text"/> as plain text for editing.
/// <see cref="SubmissionId"/>: Moodle's id of it (the group's, for a team assignment), which its comments hang off.
/// <see cref="Sources"/>: where each of <see cref="Files"/> is (same order), to register and copy them.
/// <see cref="Feedback"/>: the teacher's grade and feedback as Moodle shows them to the student (null: none shown);
/// <see cref="PreviousAttempts"/>: the earlier attempts of a reopened assignment, newest first.
/// <see cref="TextHasFiles"/>: Moodle keeps files with the online text (images pasted on the website). <see cref="Group"/>: whose
/// it is on a group assignment.</summary>
public sealed record SubmissionState(CampusVirtualSubmissionStatus Status, bool CanEdit, bool CanSubmit, bool Locked, bool Graded,
    string? GradingStatus, DateTimeOffset? ModifiedAt, DateTimeOffset? ExtensionDueAt, string TextHtml, string Text,
    IReadOnlyList<CampusVirtualSubmittedFile> Files, long? SubmissionId = null, IReadOnlyList<SubmittedFileSource>? Sources = null,
    FeedbackSource? Feedback = null, IReadOnlyList<PreviousAttemptSource>? PreviousAttempts = null, bool TextHasFiles = false,
    SubmissionGroup? Group = null)
{
    /// <summary>True when this isn't the version a client showed (<paramref name="seen"/>, its <c>modifiedAt</c>; null: it showed
    /// none): a save based on it would replace work the student didn't see. An empty record Moodle made since (opening the page
    /// on the website makes one) has nothing to replace.</summary>
    public bool ChangedSince(DateTimeOffset? seen) => ModifiedAt != seen
        && (seen is not null || Text.Length > 0 || Files.Count > 0 || TextHasEmbeddedFiles);

    /// <summary>The text shows something plain text can't, so changing it from here would lose it.</summary>
    public bool TextHasEmbeddedFiles => TextHasFiles || MoodleText.HasEmbeddedFiles(TextHtml);

    /// <summary>The text has formatting, which changing it from here loses.</summary>
    public bool TextHasFormatting => MoodleText.HasFormatting(TextHtml);
}

/// <summary>Why the submission can't be edited now.</summary>
public enum CampusVirtualNotEditable
{
    NotOpen,
    Closed,
    Submitted,
    Locked,
    NothingToSubmit,
    NotAllowed,

    /// <summary>CampusPulse can't do it safely, so it is done on Campus Virtual: a group assignment, or a database's required
    /// file, picture or location field.</summary>
    NeedsCampusVirtual,
}

/// <summary>What the student may do now: <see cref="Edit"/> (save text or files), <see cref="SubmitForGrading"/> (a draft
/// with drafts on), and <see cref="Reason"/> why not edit.</summary>
public sealed record CampusVirtualActions(bool Edit, bool SubmitForGrading, CampusVirtualNotEditable? Reason);

public enum CampusVirtualInputProblemKind
{
    /// <summary>Nothing to save: no text and no files (a database entry: no field filled in).</summary>
    Empty,

    /// <summary>The text has more words than the assignment allows (<c>words</c>, <c>limit</c>).</summary>
    TooManyWords,

    /// <summary>The assignment's accepted types can't be checked, so no file is uploaded through the API.</summary>
    TypesUnknown,

    /// <summary>More files than the assignment takes (<c>max</c>).</summary>
    TooMany,

    /// <summary>A file over the assignment's size limit (<c>name</c>, <c>maxBytes</c>).</summary>
    TooBig,

    /// <summary>A file of a type the assignment doesn't accept (<c>name</c>, <c>types</c>).</summary>
    WrongType,

    /// <summary>The assignment requires accepting its statement (<c>acceptStatement</c>).</summary>
    Statement,

    /// <summary>The stored text has images or other media (pasted on the website), which changing it from here would drop: it is
    /// changed on Campus Virtual only. Changing the files alone keeps it as it is.</summary>
    EmbeddedFiles,

    /// <summary>A file's bytes don't match the size it was declared with (<c>name</c>).</summary>
    SizeMismatch,

    /// <summary>A new discussion needs a subject of 1 to 255 characters (<c>max</c>).</summary>
    Subject,

    /// <summary>The forum takes no attachments from the student (none allowed, or the capability is off).</summary>
    NoAttachments,

    /// <summary>A forum with groups: <c>groupId</c> must be one of the groups the student may post to.</summary>
    Group,

    /// <summary>A choice answer names an option the choice doesn't have.</summary>
    Option,

    /// <summary><c>keep</c> names a file that isn't in the submission (any more).</summary>
    UnknownFile,

    /// <summary>Two files of the new set have the same name (<c>name</c>), kept or new.</summary>
    Duplicate,

    /// <summary>The text is longer than it may be (<c>max</c> characters; a feedback item's <c>questionId</c>, a database
    /// field's <c>fieldId</c>).</summary>
    TooLong,

    /// <summary>A quiz answer doesn't fit its question (<c>slot</c>; <c>name</c>: the gap, stem or field it is about): a choice,
    /// unit or option the question doesn't have, an order that isn't every item once, an answer to a question that takes
    /// none. For a questionnaire, <c>questionId</c> (and <c>name</c>: <c>value</c>, <c>values</c>, <c>rows</c>, <c>other</c>,
    /// <c>question</c>): a value the question doesn't offer, a number or date that isn't one, a slider outside its range or
    /// step, a question not on the page or answered twice. For a feedback activity, <c>questionId</c> is the item's id
    /// (<c>name</c>: <c>value</c>, <c>values</c>, <c>question</c>; a number outside the item's range is a <c>value</c>). For a
    /// database entry, <c>fieldId</c> (<c>name</c>: <c>value</c>, <c>values</c>, <c>field</c>: a field the entry can't take, or
    /// given twice).</summary>
    Answer,

    /// <summary>Finishing a quiz attempt, submitting a questionnaire or a feedback activity, or adding a database entry needs
    /// <c>confirm: true</c> (the client's second confirmation step).</summary>
    Confirm,

    /// <summary>A questionnaire question or feedback item that needs an answer has none (<c>questionId</c>), or a database's
    /// required field (<c>fieldId</c>).</summary>
    Required,

    /// <summary>The attendance session asks for its password and none was given.</summary>
    Password,
}

/// <summary>Why something the student wants to send breaks the activity's rules; checked before anything is
/// written.</summary>
public sealed record CampusVirtualInputProblem(
    CampusVirtualInputProblemKind Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Words = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Limit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Max = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? MaxBytes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Types = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Slot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? QuestionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? FieldId = null);

/// <summary>A file the student wants to submit: its name and size, declared before its bytes arrive.</summary>
public sealed record PickedFile(string Name, long Bytes);

/// <summary>
/// Assignments on Campus Virtual, ported from mobile's <c>assign.ts</c> (CampusPulse-ro/api#86) with the same rules:
/// parsing Moodle's answers, deciding what the student may do, checking what they want to send, and building the write
/// calls' parameters. Measured on Moodle 5.2 (cv.upt.ro's version), and the reason for each check here:
/// <list type="bullet">
/// <item>the word limit is enforced by Moodle (after the files were already replaced), but file type, count and size are NOT through the web service (a .txt was
/// stored in a PDF-only assignment): the API checks them before uploading;</item>
/// <item>saving files replaces the whole set; saving without <c>files_filemanager</c> keeps the files;</item>
/// <item>but saving without the online text fails (<c>dmlwriteexception</c>) when the assignment has one: Moodle saves
/// every enabled part, and a missing text counts as an empty one. A files-only save sends the stored text back exactly
/// as it is, with the images pasted into it (<see cref="KeepTextFiles"/>);</item>
/// <item>submitting for grading without the required statement fails; after it, <c>canedit</c> is false;</item>
/// <item><c>mod_assign_save_submission</c> and <c>mod_assign_submit_for_grading</c> answer with a list of warnings, empty
/// on success. Warning messages are HTML, escaped.</item>
/// </list>
/// </summary>
public static class Assignments
{
    /// <summary>Every assignment of <c>mod_assign_get_assignments</c> (<c>courses[].assignments[]</c>), with its
    /// course.</summary>
    public static IReadOnlyList<CampusVirtualAssignment> Parse(JsonElement body) =>
        [.. MoodleJson.Array(body, "courses").SelectMany(course => MoodleJson.Array(course, "assignments")
            .Select(raw => ParseOne(raw, course)).OfType<CampusVirtualAssignment>())];

    private static CampusVirtualAssignment? ParseOne(JsonElement raw, JsonElement course)
    {
        if (MoodleJson.Number(raw, "id") is not { } id || MoodleJson.Number(raw, "cmid") is not { } cmid)
        {
            return null;
        }

        var configs = MoodleJson.Array(raw, "configs").ToList();
        string? Config(string plugin, string name) => configs.FirstOrDefault(c => MoodleJson.String(c, "subtype") == "assignsubmission"
            && MoodleJson.String(c, "plugin") == plugin && MoodleJson.String(c, "name") == name) is { ValueKind: JsonValueKind.Object } found
            && found.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        bool On(string plugin) => Config(plugin, "enabled") == "1";
        static long Positive(string? text) => long.TryParse(text, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;

        var wordLimit = Positive(Config("onlinetext", "wordlimit"));
        var courseName = MoodleText.Plain(MoodleJson.String(course, "fullname") ?? "");
        if (courseName.Length == 0)
        {
            courseName = MoodleText.Plain(MoodleJson.String(course, "shortname") ?? "");
        }

        CampusVirtualFileRules? files = null;
        if (On("file"))
        {
            var (types, unknown) = FileTypes(Config("file", "filetypeslist") ?? "");
            var maxFiles = (int)Math.Min(int.MaxValue, Positive(Config("file", "maxfilesubmissions")));
            files = new CampusVirtualFileRules(maxFiles > 0 ? maxFiles : 1, Positive(Config("file", "maxsubmissionsizebytes")), types, unknown);
        }

        // grade: the points it is graded out of; a negative number is a scale's id, 0 no grade (Moodle's GRADE_TYPE_*).
        var grade = MoodleJson.Real(raw, "grade") ?? 0;
        return new CampusVirtualAssignment(id, cmid, MoodleJson.Number(raw, "course") ?? 0, courseName,
            MoodleText.Plain(MoodleJson.String(raw, "name") ?? ""),
            MoodleJson.Time(raw, "allowsubmissionsfromdate"), MoodleJson.Time(raw, "duedate"), MoodleJson.Time(raw, "cutoffdate"),
            MoodleJson.Number(raw, "submissiondrafts") == 1,
            MoodleJson.Number(raw, "requiresubmissionstatement") == 1 ? MoodleText.Plain(MoodleJson.String(raw, "submissionstatement") ?? "") : null,
            On("onlinetext")
                ? new CampusVirtualOnlineTextRules(Config("onlinetext", "wordlimitenabled") == "1" && wordLimit > 0
                    ? (int)Math.Min(int.MaxValue, wordLimit)
                    : null)
                : null,
            files,
            grade > 0 ? CampusVirtualGrading.Points : grade < 0 ? CampusVirtualGrading.Scale : CampusVirtualGrading.None,
            grade > 0 ? grade : null, null, MoodleJson.Number(raw, "teamsubmission") == 1);
    }

    /// <summary>Moodle's type groups (<c>core_filetypes</c>), only the common ones and only the extensions of each that
    /// Moodle lists: a group missing here makes the list unknown (no uploads through the API), never "any".</summary>
    private static readonly Dictionary<string, string[]> TypeGroups = new(StringComparer.Ordinal)
    {
        ["document"] = [".doc", ".docx", ".epub", ".gdoc", ".odm", ".odt", ".oth", ".ott", ".pdf", ".rtf"],
        ["image"] = [".bmp", ".gif", ".ico", ".jpe", ".jpeg", ".jpg", ".png", ".svg", ".svgz", ".tif", ".tiff", ".webp"],
        ["web_image"] = [".gif", ".jpe", ".jpeg", ".jpg", ".png", ".svg", ".svgz", ".webp"],
        ["audio"] = [".aac", ".aif", ".aifc", ".aiff", ".flac", ".m4a", ".mp3", ".oga", ".ogg", ".wav", ".wma"],
        ["video"] = [".3gp", ".avi", ".flv", ".m4v", ".mov", ".mp4", ".mpeg", ".mpg", ".ogv", ".webm", ".wmv"],
        ["archive"] = [".7z", ".gz", ".gzip", ".rar", ".tar", ".tgz", ".zip"],
        ["spreadsheet"] = [".csv", ".ods", ".ots", ".xls", ".xlsm", ".xlsx"],
        ["presentation"] = [".odp", ".otp", ".pps", ".ppsx", ".ppt", ".pptm", ".pptx"],
    };

    private static readonly Dictionary<string, string[]> MimeExtensions = new(StringComparer.Ordinal)
    {
        ["application/pdf"] = [".pdf"],
        ["application/zip"] = [".zip"],
        ["application/msword"] = [".doc"],
        ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"] = [".docx"],
        ["application/vnd.openxmlformats-officedocument.presentationml.presentation"] = [".pptx"],
        ["application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"] = [".xlsx"],
        ["image/jpeg"] = [".jpe", ".jpeg", ".jpg"],
        ["image/png"] = [".png"],
        ["text/plain"] = [".txt"],
    };

    private static readonly char[] TypeSeparators = [' ', '\t', '\r', '\n', ',', ';'];

    /// <summary>Moodle's accepted-types list (extensions, groups, MIME types) as extensions.</summary>
    public static (IReadOnlyList<string> Types, bool Unknown) FileTypes(string list)
    {
        var types = new List<string>();
        var unknown = false;
        foreach (var token in list.Split(TypeSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Select(t => t.ToLowerInvariant()))
        {
            if (token == "*")
            {
                return ([], false);
            }

            var known = token.StartsWith('.') ? [token] : TypeGroups.GetValueOrDefault(token) ?? MimeExtensions.GetValueOrDefault(token);
            if (known is null)
            {
                unknown = true;
                continue;
            }

            foreach (var type in known.Where(t => !types.Contains(t)))
            {
                types.Add(type);
            }
        }

        return (types, unknown);
    }

    /// <summary><c>mod_assign_get_submission_status</c> for the student's own submission. On a group assignment the work, its status
    /// and its comments are the group's (<c>lastattempt.teamsubmission</c>, there once anyone has started); the student's own
    /// record beside it only says whether they submitted (measured on the lab, CampusPulse-ro/api#161).</summary>
    public static SubmissionState ParseSubmission(JsonElement body)
    {
        var last = MoodleJson.Object(body, "lastattempt") ?? default;
        var own = MoodleJson.Object(last, "submission") ?? default;
        var team = MoodleJson.Object(last, "teamsubmission");
        var submission = team ?? own;
        var (textHtml, raw) = SubmittedParts(submission);
        var files = raw.Select(f => new CampusVirtualSubmittedFile(MoodleJson.String(f, "filename") ?? "", MoodleJson.Number(f, "filesize") ?? 0,
                MoodleJson.String(f, "mimetype")))
            .ToList();
        var sources = raw.Select(f => new SubmittedFileSource(MoodleJson.String(f, "fileurl"), MoodleJson.Time(f, "timemodified"))).ToList();
        return new SubmissionState(StatusOf(submission), MoodleJson.Bool(last, "canedit") == true, MoodleJson.Bool(last, "cansubmit") == true,
            MoodleJson.Bool(last, "locked") == true, MoodleJson.Bool(last, "graded") == true, MoodleJson.String(last, "gradingstatus"),
            MoodleJson.Time(submission, "timemodified"), MoodleJson.Time(last, "extensionduedate"), textHtml, MoodleText.HtmlToText(textHtml),
            files, MoodleJson.Number(submission, "id"), sources, AssignmentFeedback.ParseLatest(body), AssignmentFeedback.ParsePrevious(body),
            FilesOf(submission, "onlinetext").Any(),
            team is null && MoodleJson.Number(last, "submissiongroup") is null ? null : new SubmissionGroup(MoodleJson.Number(last, "submissiongroup"),
                MoodleJson.Array(last, "submissiongroupmemberswhoneedtosubmit").Count(), StatusOf(own) == CampusVirtualSubmissionStatus.Submitted));
    }

    private static IEnumerable<JsonElement> FilesOf(JsonElement submission, string plugin) =>
        MoodleJson.Array(submission, "plugins").Where(p => MoodleJson.String(p, "type") == plugin).Take(1)
            .SelectMany(p => MoodleJson.Array(p, "fileareas")).SelectMany(area => MoodleJson.Array(area, "files"));

    /// <summary>A submission's online text (HTML as stored) and its files as Moodle lists them.</summary>
    internal static (string TextHtml, IReadOnlyList<JsonElement> Files) SubmittedParts(JsonElement submission)
    {
        var plugins = MoodleJson.Array(submission, "plugins").ToList();
        var textHtml = string.Concat(plugins.Where(p => MoodleJson.String(p, "type") == "onlinetext").Take(1)
            .SelectMany(p => MoodleJson.Array(p, "editorfields")).Select(f => MoodleJson.String(f, "text") ?? ""));
        return (textHtml, FilesOf(submission, "file").ToList());
    }

    internal static CampusVirtualSubmissionStatus StatusOf(JsonElement submission) => MoodleJson.String(submission, "status") switch
    {
        "new" => CampusVirtualSubmissionStatus.New,
        "draft" => CampusVirtualSubmissionStatus.Draft,
        "submitted" => CampusVirtualSubmissionStatus.Submitted,
        "reopened" => CampusVirtualSubmissionStatus.Reopened,
        _ => CampusVirtualSubmissionStatus.None,
    };

    /// <summary>What the student may do now, from Moodle's own answer (<c>canedit</c>, <c>cansubmit</c>) plus the dates
    /// and settings, so the API never sends a write Moodle would refuse.</summary>
    public static CampusVirtualActions Allowed(CampusVirtualAssignment rules, SubmissionState state, DateTimeOffset now)
    {
        var submitForGrading = rules.Drafts && state.CanSubmit && state.Status == CampusVirtualSubmissionStatus.Draft && !state.Locked
            && !rules.GroupWork;
        CampusVirtualNotEditable? reason = null;
        if (rules.OnlineText is null && rules.Files is null)
        {
            reason = CampusVirtualNotEditable.NothingToSubmit;
        }
        else if (state.Locked)
        {
            reason = CampusVirtualNotEditable.Locked;
        }
        else if (rules.OpensAt is { } opens && now < opens)
        {
            reason = CampusVirtualNotEditable.NotOpen;
        }
        else if (rules.CutoffAt is { } cutoff && now > cutoff && (state.ExtensionDueAt is not { } extension || now > extension))
        {
            // As Moodle's submissions_open: an extension moves the cut-off only when it is later.
            reason = CampusVirtualNotEditable.Closed;
        }
        else if (!state.CanEdit)
        {
            reason = state.Status == CampusVirtualSubmissionStatus.Submitted ? CampusVirtualNotEditable.Submitted : CampusVirtualNotEditable.NotAllowed;
        }
        else if (rules.GroupWork)
        {
            // Shown, never saved from here: Moodle's web service saves whatever is there meanwhile (it has no "only if nothing
            // changed", as its own form does), so a teammate's work saved a moment before would be replaced (#147, #161).
            reason = CampusVirtualNotEditable.NeedsCampusVirtual;
        }

        return new CampusVirtualActions(reason is null, submitForGrading, reason);
    }

    /// <summary>The text to send (HTML or plain) against the word limit. Moodle checks it too, but too late: it refuses the text
    /// and still replaces the files (measured, CampusPulse-ro/api#159).</summary>
    public static CampusVirtualInputProblem? CheckText(string text, CampusVirtualAssignment rules)
    {
        if (rules.OnlineText?.WordLimit is not { } limit)
        {
            return null;
        }

        var words = MoodleText.CountWords(text);
        return words > limit ? new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooManyWords, Words: words, Limit: limit) : null;
    }

    /// <summary>Type, size and count, which Moodle's web service doesn't check (measured).</summary>
    public static IReadOnlyList<CampusVirtualInputProblem> CheckFiles(IReadOnlyList<PickedFile> files, CampusVirtualAssignment rules) =>
        rules.Files is { } limits ? CheckFiles(files, limits) : [];

    /// <summary>Type, size and count against <paramref name="limits"/> (an assignment's, a quiz essay's attachments').</summary>
    public static IReadOnlyList<CampusVirtualInputProblem> CheckFiles(IReadOnlyList<PickedFile> files, CampusVirtualFileRules limits)
    {
        if (files.Count > 0 && limits.UnknownTypes)
        {
            return [new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TypesUnknown)];
        }

        var problems = new List<CampusVirtualInputProblem>();
        if (files.Count > limits.MaxFiles)
        {
            problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooMany, Max: limits.MaxFiles));
        }

        foreach (var file in files)
        {
            var dot = file.Name.LastIndexOf('.');
            var extension = dot >= 0 ? file.Name[dot..].ToLowerInvariant() : "";
            if (limits.Types.Count > 0 && !limits.Types.Contains(extension))
            {
                problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.WrongType, Name: file.Name, Types: limits.Types));
            }

            if (limits.MaxBytes > 0 && file.Bytes > limits.MaxBytes)
            {
                problems.Add(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooBig, Name: file.Name, MaxBytes: limits.MaxBytes));
            }
        }

        return problems;
    }

    /// <summary>The online text's draft area in a save: Moodle's "leave the text's files as they are" (<c>IGNORE_FILE_MERGE</c>,
    /// made for apps). Any other area replaces them: images pasted on the website and not in it are deleted for good (measured on
    /// the lab, CampusPulse-ro/api#153).</summary>
    public const long KeepTextFiles = -1;

    /// <summary><c>mod_assign_save_submission</c>'s parameters. <paramref name="textHtml"/> sets the online text, as Moodle stores
    /// it (<see cref="MoodleText.Stored"/>), and leaves its files; <paramref name="filesItemId"/> (a draft area) replaces the
    /// submitted files, and leaving it out keeps them.</summary>
    public static MoodleParams SaveParams(CampusVirtualAssignment rules, string? textHtml, long? filesItemId)
    {
        var parameters = new MoodleParams().Add("assignmentid", rules.Id);
        if (rules.OnlineText is not null && textHtml is not null)
        {
            parameters.Add("plugindata[onlinetext_editor][text]", textHtml)
                .Add("plugindata[onlinetext_editor][format]", 1) // FORMAT_HTML
                .Add("plugindata[onlinetext_editor][itemid]", KeepTextFiles);
        }

        if (rules.Files is not null && filesItemId is { } filesItem)
        {
            parameters.Add("plugindata[files_filemanager]", filesItem);
        }

        return parameters;
    }

    public static MoodleParams SubmitForGradingParams(CampusVirtualAssignment rules, bool acceptStatement) =>
        new MoodleParams().Add("assignmentid", rules.Id).Add("acceptsubmissionstatement", acceptStatement);
}
