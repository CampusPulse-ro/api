using System.Globalization;
using System.Text.RegularExpressions;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The only uses of <c>tool_mobile_get_content</c> (<see cref="MoodleFunctions.MobileContent"/>; CampusPulse-ro/api#103).
/// That function runs a plugin's own mobile method (<c>\&lt;component&gt;\output\mobile::&lt;method&gt;</c>) with any
/// arguments, and some of those methods write, so the function name alone says nothing. Each use here is an exact
/// (component, method) pair with its argument names and values pinned, and is a read or a write by what it does on
/// Campus Virtual; <see cref="MoodleClient"/> runs <see cref="Check"/> on every call and refuses anything else before it goes
/// out:
/// <list type="bullet">
/// <item>never a <c>userid</c>: UPT's questionnaire (5.0.3) takes the user from it, so another student's response could be
/// written or read;</item>
/// <item>a questionnaire's response id (<c>rid</c>) and a submitted response's id (<c>submissionid</c>) only as Moodle gave
/// them to the student in a fresh read (the callers' rule: UPT's version doesn't check that they are the student's own);</item>
/// <item>answers only as the questionnaire's own field names (<c>response_&lt;type&gt;_&lt;question&gt;[_&lt;choice&gt;]</c>);</item>
/// <item><c>appversioncode</c> fixed: it picks the plugin's current app templates, which the parser reads.</item>
/// </list>
/// Measured on the lab Moodle with UPT's plugin versions: the questionnaire's reads log nothing but the web service call (no
/// view, no completion, no last access); saving a page creates or updates the student's response in progress; submitting
/// completes it (<c>attempt_submitted</c>, completion, the grade). Attendance's view is a write (see
/// <see cref="AttendanceView"/>); its self-marking form is a read.
/// </summary>
public static partial class MobileContent
{
    /// <summary>The app version the templates are asked for: 4.4 and later get the plugins' current templates.</summary>
    public const string AppVersionCode = "44000";

    public const string Questionnaire = "mod_questionnaire";
    public const string Attendance = "mod_attendance";
    public const string ChoiceGroup = "mod_choicegroup";
    private const string View = "mobile_view_activity";
    private const string CourseView = "mobile_course_view";
    private const string UserForm = "mobile_user_form";

    /// <summary>The longest session password sent.</summary>
    public const int MaxPasswordChars = 255;

    /// <summary>The longest answer value sent (an essay, as HTML).</summary>
    public const int MaxValueChars = 65_536;

    /// <summary>The most answer fields one page sends.</summary>
    public const int MaxFields = 1000;

    // --- questionnaire (mod_questionnaire, mobile_view_activity) ---

    /// <summary>A questionnaire's start page (read): the notice when it can't be answered now, whether a response is in
    /// progress, the student's submitted responses.</summary>
    public static MoodleParams QuestionnaireIndex(long cmid, long courseId) =>
        Build(Questionnaire, View, [("cmid", Id(cmid)), ("courseid", Id(courseId)), ("appversioncode", AppVersionCode)]);

    /// <summary>A page of the questionnaire with the student's response in progress (read). Moodle's <c>respond</c> and
    /// <c>resume</c> do the same: the page of the latest saved response, or a blank one.</summary>
    public static MoodleParams QuestionnairePage(long cmid, long courseId, int page) =>
        Build(Questionnaire, View, [("cmid", Id(cmid)), ("courseid", Id(courseId)), ("action", "resume"), ("pagenum", Page(page)),
            ("appversioncode", AppVersionCode)]);

    /// <summary>One of the student's submitted responses (read), by an id their own start page listed.</summary>
    public static MoodleParams QuestionnaireReview(long cmid, long courseId, long submissionId) =>
        Build(Questionnaire, View, [("cmid", Id(cmid)), ("courseid", Id(courseId)), ("action", "review"), ("submissionid", Id(submissionId)),
            ("appversioncode", AppVersionCode)]);

    /// <summary>Saves the answers of page <paramref name="page"/> into the student's response in progress (a write: it creates
    /// the response the first time) and moves to the next page or back (<paramref name="next"/>). <paramref name="rid"/>: the
    /// response id of a fresh read of that page (0: none yet).</summary>
    public static MoodleParams QuestionnaireSave(long cmid, long courseId, long rid, int page, bool next,
        IReadOnlyList<KeyValuePair<string, string>> fields) =>
        Build(Questionnaire, View, [("cmid", Id(cmid)), ("courseid", Id(courseId)), ("rid", Rid(rid)), ("completeq", "1"),
            ("action", next ? "nextpage" : "previouspage"), ("pagenum", Page(page)), ("appversioncode", AppVersionCode),
            .. fields.Select(f => (f.Key, f.Value))]);

    /// <summary>Saves the last page and submits the response (a write; it can't be undone). The ids come from a fresh read of
    /// that page (its submit button's arguments), never the user id it also shows.</summary>
    public static MoodleParams QuestionnaireSubmit(long cmid, long courseId, long questionnaireId, long surveyId, long rid, int page,
        IReadOnlyList<KeyValuePair<string, string>> fields) =>
        Build(Questionnaire, View, [("questionnaireid", Id(questionnaireId)), ("surveyid", Id(surveyId)), ("cmid", Id(cmid)),
            ("courseid", Id(courseId)), ("pagenum", Page(page)), ("completed", "0"), ("rid", Rid(rid)), ("submit", "1"), ("action", "submit"),
            ("appversioncode", AppVersionCode), .. fields.Select(f => (f.Key, f.Value))]);

    // --- group choice (mod_choicegroup) ---

    /// <summary>A group choice as the official app opens it (a read; it records no view): the only place that says whether an
    /// answer may be changed later (its <c>otherdata</c>'s <c>allowupdate</c>).</summary>
    public static MoodleParams ChoiceGroupView(long cmid, long courseId) =>
        Build(ChoiceGroup, CourseView, [("cmid", Id(cmid)), ("courseid", Id(courseId)), ("appversioncode", AppVersionCode)]);

    // --- attendance (mod_attendance) ---

    /// <summary>
    /// The student's attendance as the official app opens it: the sessions from a few hours ago to a day ahead (each with
    /// its status, or the way to mark it) and the summary. A <b>write</b>: for a session in progress that the teacher set to
    /// assign a status on opening (no password), Moodle records it now (measured on the lab: from the caller's address, the
    /// grade updated, and then the call fails with a coding error because the plugin's event lacks the session).
    /// </summary>
    public static MoodleParams AttendanceView(long cmid, long courseId) =>
        Build(Attendance, View, [("cmid", Id(cmid)), ("courseid", Id(courseId))]);

    /// <summary>A session's self-marking form (read): the statuses the student may choose, whether a password is needed, or
    /// why it can't be marked.</summary>
    public static MoodleParams AttendanceForm(long cmid, long courseId, long sessionId) =>
        Build(Attendance, UserForm, [("cmid", Id(cmid)), ("courseid", Id(courseId)), ("sessid", Id(sessionId)), ("appversioncode", AppVersionCode)]);

    /// <summary>Marks the student in a session with a status of its form (a write), with the session's password when it
    /// has one. Moodle answers the view again.</summary>
    public static MoodleParams AttendanceMark(long cmid, long courseId, long sessionId, long statusId, string? password)
    {
        List<(string, string)> args = [("cmid", Id(cmid)), ("courseid", Id(courseId)), ("sessid", Id(sessionId)), ("status", Id(statusId))];
        if (password is not null)
        {
            args.Add(("studentpass", password));
        }

        return Build(Attendance, View, args);
    }

    private static string Id(long id) => id > 0 ? id.ToString(CultureInfo.InvariantCulture) : throw new ArgumentOutOfRangeException(nameof(id));

    private static string Rid(long rid) => rid >= 0 ? rid.ToString(CultureInfo.InvariantCulture) : throw new ArgumentOutOfRangeException(nameof(rid));

    private static string Page(int page) => page >= 1 ? page.ToString(CultureInfo.InvariantCulture) : throw new ArgumentOutOfRangeException(nameof(page));

    private static MoodleParams Build(string component, string method, IEnumerable<(string Name, string Value)> args)
    {
        var parameters = new MoodleParams().Add("component", component).Add("method", method);
        var i = 0;
        foreach (var (name, value) in args)
        {
            parameters.Add($"args[{i}][name]", name).Add($"args[{i}][value]", value);
            i++;
        }

        return parameters;
    }

    /// <summary>
    /// Whether a call of <c>tool_mobile_get_content</c> is one of the uses above, as a read (<paramref name="write"/> false)
    /// or a write. Throws when it isn't: another component or method, an argument the use doesn't take (a <c>userid</c>
    /// above all), a value of the wrong shape, an argument given twice, or a write sent as a read and the reverse.
    /// </summary>
    public static void Check(MoodleParams? parameters, bool write)
    {
        var pairs = parameters?.Pairs ?? [];
        if (pairs is not [{ Key: "component", Value: var component }, { Key: "method", Value: var method }, ..])
        {
            throw Refused("component and method come first");
        }

        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 2; i < pairs.Count; i += 2)
        {
            var n = (i - 2) / 2;
            if (i + 1 >= pairs.Count || pairs[i].Key != $"args[{n}][name]" || pairs[i + 1].Key != $"args[{n}][value]")
            {
                throw Refused("arguments come as args[n][name] and args[n][value], in order");
            }

            if (!args.TryAdd(pairs[i].Value, pairs[i + 1].Value))
            {
                throw Refused($"{pairs[i].Value} is given twice");
            }
        }

        var (isWrite, allowed) = (component, method) switch
        {
            (Questionnaire, View) => QuestionnaireUse(args),
            // The view always writes (an automatic status), marking too; never a teacher's statusNN fields or anything else.
            (Attendance, View) when args.ContainsKey("sessid") => Exactly(args, true,
                args.ContainsKey("studentpass") ? ["cmid", "courseid", "sessid", "status", "studentpass"] : ["cmid", "courseid", "sessid", "status"]),
            (Attendance, View) => Exactly(args, true, ["cmid", "courseid"]),
            (ChoiceGroup, CourseView) => Exactly(args, false, ["cmid", "courseid", "appversioncode"]),
            (Attendance, UserForm) => Exactly(args, false, ["cmid", "courseid", "sessid", "appversioncode"]),
            _ => throw Refused($"{component} {method} is not a use CampusPulse makes"),
        };
        if (isWrite != write)
        {
            throw Refused(isWrite ? "this use writes: only through WriteAsync" : "this use reads: only through ReadAsync");
        }

        foreach (var (name, value) in args)
        {
            if (!allowed.Contains(name) && !(isWrite && ResponseField().IsMatch(name)))
            {
                throw Refused($"the argument {name} isn't taken here");
            }

            var ok = name switch
            {
                "cmid" or "courseid" or "submissionid" or "questionnaireid" or "surveyid" or "sessid" or "status" => PositiveId().IsMatch(value),
                "studentpass" => value.Length is > 0 and <= MaxPasswordChars,
                "rid" => Number().IsMatch(value),
                "pagenum" => PositiveId().IsMatch(value) && value.Length <= 4,
                "appversioncode" => value == AppVersionCode,
                "completeq" or "submit" => value == "1",
                "completed" => value == "0",
                "action" => true, // checked by the use
                _ => value.Length <= MaxValueChars,
            };
            if (!ok)
            {
                throw Refused($"the argument {name} has a value it can't take");
            }
        }

        if (args.Count > MaxFields + 12)
        {
            throw Refused("too many fields");
        }
    }

    private static (bool Write, HashSet<string> Allowed) QuestionnaireUse(IReadOnlyDictionary<string, string> args)
    {
        string[] always = ["cmid", "courseid", "appversioncode"];
        if (!always.All(args.ContainsKey))
        {
            throw Refused("cmid, courseid and appversioncode are always sent");
        }

        return args.GetValueOrDefault("action") switch
        {
            null => (false, new HashSet<string>(always, StringComparer.Ordinal)),
            "resume" => Exactly(args, false, [.. always, "action", "pagenum"]),
            "review" => Exactly(args, false, [.. always, "action", "submissionid"]),
            "nextpage" or "previouspage" => Required(args, true, [.. always, "action", "rid", "completeq", "pagenum"]),
            "submit" => Required(args, true, [.. always, "action", "rid", "pagenum", "questionnaireid", "surveyid", "completed", "submit"]),
            var other => throw Refused($"the action {other} isn't one CampusPulse sends"),
        };
    }

    /// <summary>A use that takes exactly its arguments (the reads, and attendance's writes).</summary>
    private static (bool, HashSet<string>) Exactly(IReadOnlyDictionary<string, string> args, bool write, HashSet<string> names) =>
        args.Keys.All(names.Contains) && names.All(args.ContainsKey) ? (write, names) : throw Refused("this use takes exactly its own arguments");

    /// <summary>A write takes all of its arguments, and answer fields besides.</summary>
    private static (bool, HashSet<string>) Required(IReadOnlyDictionary<string, string> args, bool write, HashSet<string> names) =>
        names.All(args.ContainsKey) ? (write, names) : throw Refused("a write takes every one of its own arguments");

    private static InvalidOperationException Refused(string why) =>
        new($"{MoodleFunctions.MobileContent} is allowed only for the uses in {nameof(MobileContent)}: {why}.");

    /// <summary>A questionnaire answer field: <c>response_&lt;type&gt;_&lt;question&gt;</c>, a choice's
    /// (<c>_&lt;choice&gt;</c>) or an "other" choice's text (<c>_o&lt;choice&gt;</c>).</summary>
    [GeneratedRegex(@"^response_[0-9]{1,3}_[0-9]{1,10}(_o?[0-9]{1,10})?$")]
    public static partial Regex ResponseField();

    [GeneratedRegex("^[1-9][0-9]{0,17}$")]
    private static partial Regex PositiveId();

    [GeneratedRegex("^(0|[1-9][0-9]{0,17})$")]
    private static partial Regex Number();
}
