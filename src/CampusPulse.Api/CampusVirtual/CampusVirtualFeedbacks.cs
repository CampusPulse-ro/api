using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// A feedback activity (Moodle's survey: mod_feedback): its name and intro, whether answers are <see cref="Anonymous"/> and
/// whether it may be answered again (<see cref="MultipleSubmit"/>), its window, whether the student may answer now
/// (<see cref="CanAnswer"/>; <see cref="Reason"/> why not: not open, closed, submitted, not allowed), whether they have
/// submitted (<see cref="SubmittedAt"/>: when, unless it is anonymous) and whether answers are saved on its pages
/// (<see cref="InProgress"/>: answering continues them). Moodle doesn't give a student their submitted answers back.
/// </summary>
public sealed record CampusVirtualFeedback(long Cmid, long Id, long CourseId, string Name, string IntroHtml, bool Anonymous, bool MultipleSubmit,
    DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, bool CanAnswer, CampusVirtualNotEditable? Reason, bool Submitted, DateTimeOffset? SubmittedAt,
    bool InProgress, string CvUrl);

/// <summary>A page to answer (from 1): whether there are pages before and after it (the last one is submitted, not moved on
/// from), and its items with the answers saved so far. Items that depend on an earlier answer appear once it is saved.</summary>
public sealed record CampusVirtualFeedbackPage(long Cmid, int Page, bool HasPrevious, bool HasNext, IReadOnlyList<CampusVirtualFeedbackItem> Items);

/// <summary>A submitted feedback activity read again, and the page Moodle shows after submitting (sanitised).</summary>
public sealed record CampusVirtualFeedbackSubmitted(CampusVirtualFeedback Feedback, string MessageHtml);

/// <summary>A feedback activity found for the student: its course module, instance, course and settings.</summary>
public sealed record FeedbackRef(long Cmid, long Id, long CourseId, JsonElement Settings);

/// <summary>
/// Feedback activities through the API (CampusPulse-ro/api#103), from mod_feedback's web service functions:
/// <list type="bullet">
/// <item>a page is Moodle's own (<c>mod_feedback_get_page_items</c> leaves out items whose dependency the saved answers don't
/// meet), with the answers saved so far;</item>
/// <item>Moodle moves on only to a later page with items to show, and <i>submits</i> when there is none. So a page counts as
/// the last when no later page has items, read fresh before every save: moving on from it is refused, and submitting it needs
/// <c>confirm</c> (it can't be undone);</item>
/// <item>every answer is checked against its item first (options, ranges, lengths, required items when moving on): Moodle
/// refuses such a page without a word.</item>
/// </list>
/// Every write follows a fresh read of the student's access (open, not empty, not submitted unless it takes several).
/// </summary>
public sealed class CampusVirtualFeedbacks(MoodleClient moodle, CampusVirtualFiles files, TimeProvider time, IOptions<CampusVirtualOptions> options)
{
    /// <summary>How many pages after the one read are looked at to find the next one with items.</summary>
    private const int MaxPagesAhead = 50;

    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.Ordinal)
    {
        "invalidrecord", "invalidcoursemodule", "invalidparameter", "requireloginerror", "nopermissions", "errorcoursecontextnotvalid",
    };

    private string Site => options.Value.BaseUrl.TrimEnd('/');

    public string CvUrl(long cmid) => $"{Site}/mod/feedback/view.php?id={cmid}";

    /// <summary>The feedback activity at <paramref name="cmid"/>, or 404 (another kind of activity, hidden, or not the
    /// student's).</summary>
    public async Task<FeedbackRef> FindAsync(OpenConnection open, long cmid, CancellationToken cancellationToken)
    {
        JsonElement? cm;
        try
        {
            cm = MoodleJson.Object(await moodle.ReadAsync(open.Session, MoodleFunctions.CourseModule, new MoodleParams().Add("cmid", cmid),
                cancellationToken), "cm");
        }
        catch (MoodleErrorException e) when (NotFoundCodes.Contains(e.ErrorCode))
        {
            throw new CampusVirtualNotFoundException();
        }

        if (cm is not { } module || MoodleJson.String(module, "modname") != "feedback" || MoodleJson.Number(module, "course") is not { } courseId)
        {
            throw new CampusVirtualNotFoundException();
        }

        var all = await moodle.ReadAsync(open.Session, MoodleFunctions.FeedbacksByCourses, new MoodleParams().AddList("courseids", [courseId]),
            cancellationToken);
        var settings = MoodleJson.Array(all, "feedbacks").FirstOrDefault(f => MoodleJson.Number(f, "coursemodule") == cmid);
        return settings.ValueKind == JsonValueKind.Object && MoodleJson.Number(settings, "id") is { } id
            ? new FeedbackRef(cmid, id, courseId, settings)
            : throw new CampusVirtualNotFoundException();
    }

    public async Task<CampusVirtualFeedback> FeedbackAsync(OpenConnection open, FeedbackRef f, CancellationToken cancellationToken)
    {
        var s = f.Settings;
        var anonymous = MoodleJson.Number(s, "anonymous") == 1; // 1 anonymous, 2 with names
        var (canAnswer, reason, submitted) = await AccessAsync(open, f, cancellationToken);
        DateTimeOffset? submittedAt = null;
        if (submitted && !anonymous)
        {
            try
            {
                var last = await moodle.ReadAsync(open.Session, MoodleFunctions.FeedbackLastCompleted, Of(f), cancellationToken);
                submittedAt = MoodleJson.Object(last, "completed") is { } completed ? MoodleJson.Time(completed, "timemodified") : null;
            }
            catch (MoodleErrorException)
            {
                // None kept (an anonymous answer, or one Moodle no longer finds): the time stays unknown.
            }
        }

        var unfinished = await moodle.ReadAsync(open.Session, MoodleFunctions.FeedbackUnfinished, Of(f), cancellationToken);
        var intro = files.CleanHtml(open.Session.UserId, f.CourseId, MoodleJson.String(s, "intro"));
        await files.SaveAsync(cancellationToken);
        return new CampusVirtualFeedback(f.Cmid, f.Id, f.CourseId, MoodleText.Formatted(MoodleJson.String(s, "name") ?? ""), intro, anonymous,
            MoodleJson.Bool(s, "multiple_submit") == true, MoodleJson.Time(s, "timeopen"), MoodleJson.Time(s, "timeclose"), canAnswer, reason,
            submitted, submittedAt, FeedbackActivities.Saved(unfinished).Count > 0, CvUrl(f.Cmid));
    }

    /// <summary>Page <paramref name="page"/> (from 1) with the answers saved so far. 409 when the activity can't be answered
    /// now, 404 for a page it doesn't have.</summary>
    public async Task<CampusVirtualFeedbackPage> PageAsync(OpenConnection open, FeedbackRef f, int page, CancellationToken cancellationToken)
    {
        await EnsureAnswerableAsync(open, f, cancellationToken);
        var form = await ReadPageAsync(open, f, page, cancellationToken);
        await files.SaveAsync(cancellationToken);
        return form;
    }

    /// <summary>Saves page <paramref name="page"/>'s answers and moves on (<paramref name="next"/>: every required item
    /// answered, and a later page with items) or back. Answers the page Moodle moved to.</summary>
    public async Task<CampusVirtualFeedbackPage> SaveAsync(OpenConnection open, FeedbackRef f, int page, IReadOnlyList<CampusVirtualFeedbackAnswer> answers,
        bool next, CancellationToken cancellationToken)
    {
        await EnsureAnswerableAsync(open, f, cancellationToken);
        var before = await ReadFormAsync(open, f, page, cancellationToken);
        if (next ? !before.Page.HasNext : !before.Page.HasPrevious)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause(next
                ? "This is the feedback's last page: submit it instead."
                : "This is the feedback's first page."));
        }

        var (jumpTo, completed, _) = await ProcessAsync(open, f, before, answers, next, cancellationToken);
        if (completed)
        {
            // Another device's answers left no later page to show between the fresh read and the save: Moodle submitted.
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause(
                "Campus Virtual took this page as the last one and submitted the feedback (the answers that decide which pages follow had changed)."));
        }

        var moved = await ReadPageAsync(open, f, jumpTo + 1, cancellationToken);
        await files.SaveAsync(cancellationToken);
        return moved;
    }

    /// <summary>Saves the last page and submits the answers (the client confirmed twice). Answers the activity read again with
    /// the page Moodle shows after submitting.</summary>
    public async Task<CampusVirtualFeedbackSubmitted> SubmitAsync(OpenConnection open, FeedbackRef f, int page,
        IReadOnlyList<CampusVirtualFeedbackAnswer> answers, CancellationToken cancellationToken)
    {
        await EnsureAnswerableAsync(open, f, cancellationToken);
        var before = await ReadFormAsync(open, f, page, cancellationToken);
        if (before.Page.HasNext)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause(
                "A feedback is submitted from its last page: this one has more after it."));
        }

        var (jumpTo, completed, message) = await ProcessAsync(open, f, before, answers, next: true, cancellationToken);
        if (!completed)
        {
            // A later page has items now (another device saved the answers they depend on): Moodle saved this page and moved on.
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause(
                $"Campus Virtual saved this page and moved on to page {jumpTo + 1} instead of submitting: answer it there."));
        }

        var feedback = await FeedbackAsync(open, f, cancellationToken);
        var html = files.CleanHtml(open.Session.UserId, f.CourseId, message);
        await files.SaveAsync(cancellationToken);
        return new CampusVirtualFeedbackSubmitted(feedback, html);
    }

    /// <summary>The student's access now: may they answer, why not, have they submitted.</summary>
    private async Task<(bool CanAnswer, CampusVirtualNotEditable? Reason, bool Submitted)> AccessAsync(OpenConnection open, FeedbackRef f,
        CancellationToken cancellationToken)
    {
        var access = await moodle.ReadAsync(open.Session, MoodleFunctions.FeedbackAccess, Of(f), cancellationToken);
        var submitted = MoodleJson.Bool(access, "isalreadysubmitted") == true;
        CampusVirtualNotEditable? reason =
            MoodleJson.Bool(access, "isopen") != true
                ? MoodleJson.Time(f.Settings, "timeopen") is { } opens && time.GetUtcNow() < opens ? CampusVirtualNotEditable.NotOpen : CampusVirtualNotEditable.Closed
            : MoodleJson.Bool(access, "isempty") == true || MoodleJson.Bool(access, "cancomplete") != true ? CampusVirtualNotEditable.NotAllowed
            : MoodleJson.Bool(access, "cansubmit") != true ? (submitted ? CampusVirtualNotEditable.Submitted : CampusVirtualNotEditable.NotAllowed)
            : null;
        return (reason is null, reason, submitted);
    }

    private async Task EnsureAnswerableAsync(OpenConnection open, FeedbackRef f, CancellationToken cancellationToken)
    {
        var (canAnswer, reason, _) = await AccessAsync(open, f, cancellationToken);
        if (!canAnswer)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowed(reason));
        }
    }

    /// <summary>A page read fresh, as the student sees it.</summary>
    private async Task<CampusVirtualFeedbackPage> ReadPageAsync(OpenConnection open, FeedbackRef f, int page, CancellationToken cancellationToken) =>
        (await ReadFormAsync(open, f, page, cancellationToken)).Page;

    /// <summary>
    /// Page <paramref name="page"/> read fresh with its items' forms: the answers saved so far, and whether a later page has
    /// items (Moodle's own <c>hasnextpage</c> counts pages whose items are all hidden; moving on skips them, and from the last
    /// page with items Moodle submits). 404 for a page past the end or with nothing to show and nothing after it.
    /// </summary>
    private async Task<(CampusVirtualFeedbackPage Page, IReadOnlyList<FeedbackItemForm> Forms)> ReadFormAsync(OpenConnection open, FeedbackRef f,
        int page, CancellationToken cancellationToken)
    {
        var body = await ItemsAsync(open, f, page - 1, cancellationToken);
        var saved = FeedbackActivities.Saved(await moodle.ReadAsync(open.Session, MoodleFunctions.FeedbackUnfinished, Of(f), cancellationToken));
        IReadOnlyList<FeedbackItemForm> forms;
        try
        {
            forms = FeedbackActivities.ParseItems(body, saved, MoodleJson.Bool(f.Settings, "autonumbering") == true);
        }
        catch (FeedbackFormatException)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.FeedbackUnsupported());
        }

        var more = MoodleJson.Bool(body, "hasnextpage") == true;
        if (forms.Count == 0 && !more)
        {
            throw new CampusVirtualNotFoundException();
        }

        var hasNext = false;
        for (var later = page; more && later < page + MaxPagesAhead; later++)
        {
            var next = await ItemsAsync(open, f, later, cancellationToken);
            if (MoodleJson.Array(next, "items").Any())
            {
                hasNext = true;
                break;
            }

            more = MoodleJson.Bool(next, "hasnextpage") == true;
        }

        var userId = open.Session.UserId;
        var items = forms.Select(form => form.Item.Html is { } html ? form.Item with { Html = files.CleanHtml(userId, f.CourseId, html) } : form.Item)
            .ToList();
        return (new CampusVirtualFeedbackPage(f.Cmid, page, MoodleJson.Bool(body, "hasprevpage") == true, hasNext, items), forms);
    }

    private Task<JsonElement> ItemsAsync(OpenConnection open, FeedbackRef f, int moodlePage, CancellationToken cancellationToken) =>
        moodle.ReadAsync(open.Session, MoodleFunctions.FeedbackPageItems, Of(f).Add("page", moodlePage), cancellationToken);

    /// <summary>
    /// Checks the answers against the page read fresh and sends them (<c>mod_feedback_process_page</c>): Moodle's answer is
    /// the page it moved to (from 0) and whether it submitted. A page Moodle didn't take (no page to go to, not submitted) is
    /// 422; its errors for a closed or submitted activity are 409.
    /// </summary>
    private async Task<(int JumpTo, bool Completed, string? Message)> ProcessAsync(OpenConnection open, FeedbackRef f,
        (CampusVirtualFeedbackPage Page, IReadOnlyList<FeedbackItemForm> Forms) before, IReadOnlyList<CampusVirtualFeedbackAnswer> answers, bool next,
        CancellationToken cancellationToken)
    {
        var (fields, problems) = FeedbackActivities.Fields(before.Forms, answers, requireAll: next);
        if (problems.Count > 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput(problems));
        }

        var parameters = Of(f).Add("page", before.Page.Page - 1).Add("goprevious", !next);
        for (var i = 0; i < fields.Count; i++)
        {
            parameters.Add($"responses[{i}][name]", fields[i].Key).Add($"responses[{i}][value]", fields[i].Value);
        }

        JsonElement answer;
        try
        {
            answer = await moodle.WriteAsync(open.Session, MoodleFunctions.FeedbackProcessPage, parameters, cancellationToken);
        }
        catch (MoodleErrorException e) when (e.ErrorCode is "feedback_is_not_open" or "this_feedback_is_already_submitted" or "no_items_available_yet")
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowed(e.ErrorCode switch
            {
                "feedback_is_not_open" => CampusVirtualNotEditable.Closed,
                "this_feedback_is_already_submitted" => CampusVirtualNotEditable.Submitted,
                _ => CampusVirtualNotEditable.NotAllowed,
            }));
        }

        var completed = MoodleJson.Bool(answer, "completed") == true;
        var jumpTo = MoodleJson.Number(answer, "jumpto");
        if (!completed && jumpTo is not (>= 0 and < int.MaxValue))
        {
            throw new MoodleWriteRefusedException(["Campus Virtual didn't take this page (an answer it requires, or one outside its limits)."]);
        }

        return ((int)(jumpTo ?? 0), completed, MoodleJson.String(answer, "completionpagecontents"));
    }

    private static MoodleParams Of(FeedbackRef f) => new MoodleParams().Add("feedbackid", f.Id);
}
