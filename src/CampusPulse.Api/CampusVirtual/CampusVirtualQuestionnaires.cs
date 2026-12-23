using System.Text.Json;
using System.Text.RegularExpressions;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A response the student submitted: its id, and when (<see cref="Submitted"/>: Moodle's own text, in the
/// student's language; <see cref="SubmittedAt"/>: the instant, when that text can be read).</summary>
public sealed record CampusVirtualQuestionnaireSubmission(long Id, string Submitted, DateTimeOffset? SubmittedAt);

/// <summary>Whether a response was sent: only <see cref="Sent"/> says that it was.</summary>
public enum CampusVirtualQuestionnaireStatus
{
    /// <summary>Saved and not sent, also when the questionnaire has closed since.</summary>
    Begun,

    /// <summary>Sent, for sure.</summary>
    Sent,

    /// <summary>Campus Virtual doesn't say, and CampusPulse didn't see it: never to be told as sent.</summary>
    Unknown,
}

/// <summary>The student's most recent response: Moodle's id (null when it didn't say), whether it was sent, and when that was (when it
/// was last saved, for one begun).</summary>
public sealed record CampusVirtualQuestionnaireLatest(long? Id, CampusVirtualQuestionnaireStatus Status, DateTimeOffset? At);

/// <summary>
/// A questionnaire: its name and intro, whether the student may answer now (<see cref="CanAnswer"/>; <see cref="Notice"/>:
/// Moodle's reason when not, such as "closed on …", "already filled"), their most recent response (<see cref="Latest"/>; null: none
/// that is known of), whether it is one begun and not sent (<see cref="InProgress"/>: answering continues it, while
/// <see cref="CanAnswer"/>), and the responses known to be sent (<see cref="Submissions"/>: listed only when the questionnaire lets
/// students read their own back). <see cref="InProgress"/> false doesn't say that something was sent: <see cref="Latest"/> does. <see cref="CvUrl"/>: the activity on Campus Virtual.
/// </summary>
public sealed record CampusVirtualQuestionnaire(long Cmid, long CourseId, string Name, string IntroHtml, bool CanAnswer, string? Notice,
    bool InProgress, IReadOnlyList<CampusVirtualQuestionnaireSubmission> Submissions, string CvUrl, CampusVirtualQuestionnaireLatest? Latest = null);

/// <summary>A page to answer: its number, whether there are pages before and after (on the last one the response is
/// submitted), Moodle's notice on it, and its questions with the answers saved so far. <see cref="End"/>: there is nothing left to
/// answer, since an answer skipped the last pages: no questions, and the response is submitted from here with no answers.</summary>
public sealed record CampusVirtualQuestionnairePage(long Cmid, int Page, bool HasPrevious, bool HasNext, string? Notice,
    IReadOnlyList<CampusVirtualQuestionnaireQuestion> Questions, bool End = false);

/// <summary>A submitted response read back: every question with its answer.</summary>
public sealed record CampusVirtualQuestionnaireReview(long Cmid, long SubmissionId, string Submitted, DateTimeOffset? SubmittedAt,
    IReadOnlyList<CampusVirtualQuestionnaireQuestion> Questions);

/// <summary>A questionnaire found for the student.</summary>
public sealed record QuestionnaireRef(long Cmid, long CourseId, string Name);

/// <summary>
/// Questionnaires through the API (CampusPulse-ro/api#103): read through <c>tool_mobile_get_content</c> with the plugin's
/// mobile handler (<see cref="MobileContent"/>'s pinned uses; <see cref="Questionnaires"/> reads its pages), written the same
/// way, each write after a fresh read of its page:
/// <list type="bullet">
/// <item>saving a page (moving on or back) sends that page's answers into the response in progress, with the response id of
/// the fresh read (never one a client sends): Moodle creates the response at the first save;</item>
/// <item>moving on and submitting need every required question answered, as Moodle's own check does; Moodle's answer is the
/// next page, or the same page with its notice (a refusal: nothing saved);</item>
/// <item>submitting is only from the last page, with the ids its submit button carries (never the user id it also shows),
/// and can't be undone: the client confirms twice (<c>confirm</c>). What the page had saved is taken out first
/// (<see cref="ClearAsync"/>), and the response is read back after it (<see cref="DifferencesAsync"/>). The start page is read again
/// after it;</item>
/// <item>one write at a time per student and questionnaire: two at once would store both their answers.</item>
/// </list>
/// A page whose template the parser doesn't know is 409 <c>campus-virtual-questionnaire-unsupported</c>: the student answers
/// on Campus Virtual.
/// </summary>
public sealed partial class CampusVirtualQuestionnaires(MoodleClient moodle, CampusPulseDbContext db, CampusVirtualFiles files, SubmissionLocks locks,
    TimeProvider time, IOptions<CampusVirtualOptions> options, ILogger<CampusVirtualQuestionnaires> logger)
{
    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.Ordinal)
    {
        "invalidrecord", "invalidcoursemodule", "invalidparameter", "requireloginerror", "nopermissions", "errorcoursecontextnotvalid",
        "invalidrecordunknown",
    };

    private string Site => options.Value.BaseUrl.TrimEnd('/');

    public string CvUrl(long cmid) => $"{Site}/mod/questionnaire/view.php?id={cmid}";

    /// <summary>The questionnaire at <paramref name="cmid"/>, or 404 (another kind of activity, hidden, or not the student's).</summary>
    public async Task<QuestionnaireRef> FindAsync(OpenConnection open, long cmid, CancellationToken cancellationToken)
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

        return cm is { } module && MoodleJson.String(module, "modname") == "questionnaire" && MoodleJson.Number(module, "course") is { } courseId
            ? new QuestionnaireRef(cmid, courseId, MoodleText.Formatted(MoodleJson.String(module, "name") ?? ""))
            : throw new CampusVirtualNotFoundException();
    }

    public async Task<CampusVirtualQuestionnaire> QuestionnaireAsync(OpenConnection open, QuestionnaireRef q, CancellationToken cancellationToken)
    {
        var readAt = time.GetUtcNow();
        var index = await IndexAsync(open, q, cancellationToken);
        var canAnswer = index.Notice is null && (index.Respond || index.Resume);
        var known = await db.CampusVirtualQuestionnaireResponses.AsNoTracking()
            .FirstOrDefaultAsync(r => r.UserId == open.Session.UserId && r.Cmid == q.Cmid, cancellationToken);
        var newest = index.Submissions.MaxBy(s => s.Id) is { } last ? new CampusVirtualQuestionnaireSubmission(last.Id, last.SubmittedText, SubmittedAt(last.SubmittedText)) : null;
        // While it can be answered, its page says which response it would go on with: the start page's own button isn't there for a
        // questionnaire whose responses students can't read.
        var begun = canAnswer ? await BegunAsync(open, q, cancellationToken) : null;
        var latest = begun is { } id ? WhileOpen(id, newest, known) : WhileClosed(index.Notice, newest, known);
        if (latest is { Status: not CampusVirtualQuestionnaireStatus.Unknown } && (begun is not null || Questionnaires.SaysAnswered(index.Notice)))
        {
            var state = latest.Status == CampusVirtualQuestionnaireStatus.Begun ? QuestionnaireResponseState.Begun : QuestionnaireResponseState.Sent;
            if (known is null || known.State != state || known.ResponseId != (latest.Id ?? 0) || (state == QuestionnaireResponseState.Begun && readAt - known.At > SeenAgain))
            {
                // What only we know of keeps its own time: it is the one the student is told.
                await RememberAsync(open, q, latest.Id ?? 0, state, newest is null && state == QuestionnaireResponseState.Sent && known is not null ? known.At : readAt,
                    cancellationToken);
            }
        }

        return new CampusVirtualQuestionnaire(q.Cmid, q.CourseId, q.Name, files.CleanHtml(open.Session.UserId, q.CourseId, index.IntroHtml), canAnswer, index.Notice,
            latest?.Status == CampusVirtualQuestionnaireStatus.Begun,
            [.. index.Submissions.Where(s => s.Id != newest!.Id || latest?.Status == CampusVirtualQuestionnaireStatus.Sent)
                .Select(s => new CampusVirtualQuestionnaireSubmission(s.Id, s.SubmittedText, SubmittedAt(s.SubmittedText)))],
            CvUrl(q.Cmid), latest);
    }

    /// <summary>How often a begun response seen again is written down again.</summary>
    private static readonly TimeSpan SeenAgain = TimeSpan.FromMinutes(1);

    /// <summary>The latest response while the questionnaire can be answered. <paramref name="begun"/>: the one its page goes on with (0: none).
    /// Moodle goes on with a begun response before it starts another, so only the newest can be one, and the rest are sent.</summary>
    private static CampusVirtualQuestionnaireLatest? WhileOpen(long begun, CampusVirtualQuestionnaireSubmission? newest, CampusVirtualQuestionnaireResponse? known)
    {
        if (begun > 0)
        {
            return new CampusVirtualQuestionnaireLatest(begun, CampusVirtualQuestionnaireStatus.Begun,
                newest?.Id == begun ? newest.SubmittedAt : known?.ResponseId == begun ? known.At : null);
        }

        if (newest is not null)
        {
            return new CampusVirtualQuestionnaireLatest(newest.Id, CampusVirtualQuestionnaireStatus.Sent, newest.SubmittedAt);
        }

        // Nothing begun, and nothing listed: none, or one that can't be read back, which only we can know of. One that was being sent is no
        // longer begun, so it was sent; when nothing had been saved before, there is no telling.
        return known switch
        {
            { State: QuestionnaireResponseState.Sent } => new CampusVirtualQuestionnaireLatest(known.ResponseId > 0 ? known.ResponseId : null, CampusVirtualQuestionnaireStatus.Sent, known.At),
            { State: QuestionnaireResponseState.Sending, ResponseId: > 0 } => new CampusVirtualQuestionnaireLatest(known.ResponseId, CampusVirtualQuestionnaireStatus.Sent, known.At),
            { } => new CampusVirtualQuestionnaireLatest(known.ResponseId > 0 ? known.ResponseId : null, CampusVirtualQuestionnaireStatus.Unknown, known.At),
            null => null,
        };
    }

    /// <summary>The latest response when the questionnaire can't be answered now (closed, answered already…): Campus Virtual then lists a
    /// begun one as a sent one, so it is what was last seen, unless it was saved again since (<see cref="CampusVirtualQuestionnaireSubmission.SubmittedAt"/>
    /// is each save's).</summary>
    private static CampusVirtualQuestionnaireLatest? WhileClosed(string? notice, CampusVirtualQuestionnaireSubmission? newest, CampusVirtualQuestionnaireResponse? known)
    {
        if (newest is null)
        {
            CampusVirtualQuestionnaireStatus? status = Questionnaires.SaysAnswered(notice) ? CampusVirtualQuestionnaireStatus.Sent : known?.State switch
            {
                QuestionnaireResponseState.Sent => CampusVirtualQuestionnaireStatus.Sent,
                QuestionnaireResponseState.Begun => CampusVirtualQuestionnaireStatus.Begun,
                QuestionnaireResponseState.Sending => CampusVirtualQuestionnaireStatus.Unknown,
                _ => null,
            };
            return status is { } s ? new CampusVirtualQuestionnaireLatest(known?.ResponseId is > 0 and var id ? id : null, s, known?.At) : null;
        }

        var same = known?.ResponseId == newest.Id;
        var sent = Questionnaires.SaysAnswered(notice) || (known?.State == QuestionnaireResponseState.Sent
            && (same || (known.ResponseId == 0 && newest.SubmittedAt is { } at && (at - known.At).Duration() <= JustSent)));
        var begun = known?.State == QuestionnaireResponseState.Begun && same && newest.SubmittedAt <= known.At;
        return new CampusVirtualQuestionnaireLatest(newest.Id, sent ? CampusVirtualQuestionnaireStatus.Sent
            : begun ? CampusVirtualQuestionnaireStatus.Begun : CampusVirtualQuestionnaireStatus.Unknown, newest.SubmittedAt);
    }

    /// <summary>How far the time Campus Virtual lists (to the minute) may be from when we sent one it gave no id for.</summary>
    private static readonly TimeSpan JustSent = TimeSpan.FromMinutes(2);

    /// <summary>The response the questionnaire's first page goes on with (0: none), or null when it can't be answered any more.</summary>
    private async Task<long?> BegunAsync(OpenConnection open, QuestionnaireRef q, CancellationToken cancellationToken)
    {
        var (html, _) = Questionnaires.Content(await moodle.ReadAsync(open.Session, MoodleFunctions.MobileContent,
            MobileContent.QuestionnairePage(q.Cmid, q.CourseId, 1), cancellationToken));
        return Questionnaires.IsIndex(html) ? null : Questionnaires.ResponseId(html);
    }

    /// <summary>Writes down what was seen or done of the student's latest response. What was seen before the last thing written down
    /// changes nothing: a read that was overtaken by a submission doesn't undo it.</summary>
    private Task<int> RememberAsync(OpenConnection open, QuestionnaireRef q, long responseId, QuestionnaireResponseState state, DateTimeOffset at,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO campus_virtual_questionnaire_responses (user_id, cmid, response_id, state, at)
            SELECT {open.Session.UserId}, {q.Cmid}, {responseId}, {state.ToString()}, {at}
            WHERE EXISTS (SELECT 1 FROM campus_virtual_connections WHERE user_id = {open.Session.UserId})
            ON CONFLICT (user_id, cmid) DO UPDATE SET response_id = EXCLUDED.response_id, state = EXCLUDED.state, at = EXCLUDED.at
            WHERE campus_virtual_questionnaire_responses.at <= EXCLUDED.at
            """, cancellationToken);

    /// <summary>Page <paramref name="page"/> with the answers saved so far. 409 when the questionnaire can't be answered now,
    /// 404 for a page it doesn't have.</summary>
    public async Task<CampusVirtualQuestionnairePage> PageAsync(OpenConnection open, QuestionnaireRef q, int page, CancellationToken cancellationToken)
    {
        var form = await ReadPageOrEndAsync(open, q, page, cancellationToken);
        await files.SaveAsync(cancellationToken);
        return Page(open, q, form);
    }

    /// <summary>Saves page <paramref name="page"/>'s answers and moves on (<paramref name="next"/>) or back. Answers the page
    /// Moodle moved to.</summary>
    public async Task<CampusVirtualQuestionnairePage> SaveAsync(OpenConnection open, QuestionnaireRef q, int page,
        IReadOnlyList<CampusVirtualQuestionnaireAnswer> answers, bool next, CancellationToken cancellationToken)
    {
        using var turn = await TurnAsync(open, q, cancellationToken);
        var before = await ReadPageOrEndAsync(open, q, page, cancellationToken);
        if (next ? !before.HasNext : !before.HasPrevious)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause(next
                ? "This is the questionnaire's last page: submit it instead."
                : "This is the questionnaire's first page."));
        }

        var (fields, problems) = QuestionnaireAnswers.Fields(before, answers, requireAll: next);
        if (problems.Count > 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput(problems));
        }

        var answer = await moodle.WriteAsync(open.Session, MoodleFunctions.MobileContent,
            MobileContent.QuestionnaireSave(q.Cmid, q.CourseId, before.ResponseId, before.Page, next, fields), cancellationToken);
        var after = PageOf(answer, q);
        // Moodle refused the page (a missing or wrongly formatted answer): the same page again, with its notice; nothing saved.
        if (after.Page == before.Page && after.Notice is { } refusal)
        {
            throw new MoodleWriteRefusedException([refusal]);
        }

        if (next && after is { HasNext: false, ResponseId: > 0 })
        {
            after = await OrEndAsync(open, q, after, CancellationToken.None);
        }

        if (after.ResponseId > 0)
        {
            await RememberAsync(open, q, after.ResponseId, QuestionnaireResponseState.Begun, time.GetUtcNow(), CancellationToken.None);
        }

        await files.SaveAsync(cancellationToken);
        return Page(open, q, after);
    }

    /// <summary>Saves the last page and submits the response; answers the questionnaire read again, or 502 <c>campus-virtual-written</c>
    /// with <c>differs</c> when Campus Virtual then shows other answers than the ones sent.</summary>
    public async Task<CampusVirtualQuestionnaire> SubmitAsync(OpenConnection open, QuestionnaireRef q, int page,
        IReadOnlyList<CampusVirtualQuestionnaireAnswer> answers, CancellationToken cancellationToken)
    {
        using var turn = await TurnAsync(open, q, cancellationToken);
        var before = await ReadPageOrEndAsync(open, q, page, cancellationToken);
        if (before.HasNext || before.Submit is not { QuestionnaireId: > 0, SurveyId: > 0 } ids)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause(
                "A questionnaire is submitted from its last page: this one has more after it."));
        }

        var (fields, problems) = QuestionnaireAnswers.Fields(before, answers, requireAll: true);
        if (problems.Count > 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput(problems));
        }

        // From here it runs to its end, also when the client goes away (each call has its own time limit): the page may be empty on Campus
        // Virtual until it is sent, and what became of it is written down.
        cancellationToken = CancellationToken.None;
        var previous = await db.CampusVirtualQuestionnaireResponses.AsNoTracking()
            .FirstOrDefaultAsync(r => r.UserId == open.Session.UserId && r.Cmid == q.Cmid, cancellationToken);
        var cleared = before.ResponseId > 0;
        if (IsEnd(before))
        {
            // Asked again: an answer may have changed since, here or on the website. It empties the last page too.
            if (await AppliesAsync(open, q, before.ResponseId, before.Page - 1, cancellationToken))
            {
                await RememberAsync(open, q, before.ResponseId, QuestionnaireResponseState.Begun, time.GetUtcNow(), cancellationToken);
                throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause(
                    "The questionnaire's last page has questions to answer now, so nothing was sent. Load it again."));
            }
        }
        else if (cleared)
        {
            await ClearAsync(open, q, before, cancellationToken);
        }

        await RememberAsync(open, q, before.ResponseId, QuestionnaireResponseState.Sending, time.GetUtcNow(), cancellationToken);

        var answer = await moodle.WriteAsync(open.Session, MoodleFunctions.MobileContent,
            MobileContent.QuestionnaireSubmit(q.Cmid, q.CourseId, ids.QuestionnaireId, ids.SurveyId, before.ResponseId, before.Page, fields),
            cancellationToken);
        // Submitted: Moodle answers its start page. Refused: the page again, with its notice.
        var (html, data) = Questionnaires.Content(answer);
        if (!Questionnaires.IsIndex(html))
        {
            var refused = Parsed(() => Questionnaires.ParsePage(html, data));
            if (cleared)
            {
                await PutBackAsync(open, q, before, fields, cancellationToken);
            }

            await NotSentAsync(open, q, before.ResponseId, previous, cancellationToken);
            throw new MoodleWriteRefusedException(refused.Notice is { } notice ? [notice] : []);
        }

        // Moodle decides whether it may be answered before it saves, and a submission it took is answered without a notice, also when it
        // was the only one allowed. With one ("closed on …"), it closed since the page was read, and nothing was sent.
        if (Parsed(() => Questionnaires.ParseIndex(html)).Notice is { } closed)
        {
            await NotSentAsync(open, q, before.ResponseId, previous, cancellationToken);
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause($"Nothing was sent. {closed}"));
        }

        await RememberAsync(open, q, before.ResponseId, QuestionnaireResponseState.Sent, time.GetUtcNow(), cancellationToken);
        var questionnaire = await QuestionnaireAsync(open, q, cancellationToken);
        var differs = await DifferencesAsync(open, q, before, fields, questionnaire, cancellationToken);
        if (differs.Count > 0)
        {
            LogDiffers(logger, q.Cmid, string.Join(", ", differs.Select(d => d.Kind)));
            throw new CampusVirtualProblemException(CampusVirtualProblems.WrittenDiffers([.. differs.Select(d => d.Id!.Value)]));
        }

        return questionnaire;
    }

    /// <summary>Nothing was sent, for sure: the response is a begun one again, or, when there was none, what was known before stands.</summary>
    private async Task NotSentAsync(OpenConnection open, QuestionnaireRef q, long responseId, CampusVirtualQuestionnaireResponse? previous, CancellationToken cancellationToken)
    {
        if (responseId > 0)
        {
            await RememberAsync(open, q, responseId, QuestionnaireResponseState.Begun, time.GetUtcNow(), cancellationToken);
            return;
        }

        var row = db.CampusVirtualQuestionnaireResponses.Where(r => r.UserId == open.Session.UserId && r.Cmid == q.Cmid);
        _ = previous is null
            ? await row.ExecuteDeleteAsync(cancellationToken)
            : await row.ExecuteUpdateAsync(u => u.SetProperty(r => r.ResponseId, previous.ResponseId).SetProperty(r => r.State, previous.State)
                .SetProperty(r => r.At, previous.At), cancellationToken);
    }

    /// <summary>The student's turn for a write to this questionnaire. The locks are the assignments' too, by their own ids: a
    /// questionnaire's is negative.</summary>
    private Task<IDisposable> TurnAsync(OpenConnection open, QuestionnaireRef q, CancellationToken cancellationToken) =>
        locks.EnterAsync(open.Session.UserId, -q.Cmid, cancellationToken);

    /// <summary>The end is what comes after the last page: Moodle renders it as a page with no questions.</summary>
    private static bool IsEnd(QuestionnairePageForm form) => form.Questions.Count == 0;

    /// <summary>
    /// <paramref name="last"/>, the last page Moodle moved to, or the end when an answer skips it (CampusPulse-ro/api#200). Its website ends
    /// there; its app function shows the last page all the same, with its required questions. When it applies, what was saved on it is put back,
    /// since asking empties it. When asking fails, the page is answered as Moodle gave it, and its answers with it.
    /// </summary>
    private async Task<QuestionnairePageForm> OrEndAsync(OpenConnection open, QuestionnaireRef q, QuestionnairePageForm last, CancellationToken cancellationToken)
    {
        try
        {
            if (!await AppliesAsync(open, q, last.ResponseId, last.Page, cancellationToken))
            {
                return End(last);
            }

            if (last.Questions.Any(f => f.Question.Answer is not null && f.Question.Kind != CampusVirtualQuestionnaireKind.Slider))
            {
                var (fields, _) = QuestionnaireAnswers.Fields(last, [.. last.Questions.Select(f => f.Question.Answer).OfType<CampusVirtualQuestionnaireAnswer>()], requireAll: false);
                await moodle.WriteAsync(open.Session, MoodleFunctions.MobileContent,
                    MobileContent.QuestionnaireSave(q.Cmid, q.CourseId, last.ResponseId, last.Page, next: false, fields), cancellationToken);
            }
        }
        catch (Exception e) when (e is MoodleUnavailableException or MoodleErrorException)
        {
            LogNotAsked(logger, q.Cmid, e.GetType().Name);
        }

        return last;
    }

    /// <summary>Whether page <paramref name="last"/> applies to the answers given so far. Nothing Moodle answers says so; a move back from one
    /// past the last page goes to the last page that applies. It is a write, and empties the last page.</summary>
    private async Task<bool> AppliesAsync(OpenConnection open, QuestionnaireRef q, long responseId, int last, CancellationToken cancellationToken)
    {
        var answer = await moodle.WriteAsync(open.Session, MoodleFunctions.MobileContent,
            MobileContent.QuestionnaireSave(q.Cmid, q.CourseId, responseId, last + 1, next: false, []), cancellationToken);
        open.Session.Writing.Begin(); // not the write the student asked for
        return PageOf(answer, q).Page >= last;
    }

    private static QuestionnairePageForm End(QuestionnairePageForm last) => last with { Page = last.Page + 1, HasPrevious = true, Notice = null, Questions = [] };

    /// <summary>A page read fresh, or the end: one past the last page, for a response begun.</summary>
    private async Task<QuestionnairePageForm> ReadPageOrEndAsync(OpenConnection open, QuestionnaireRef q, int page, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadPageAsync(open, q, page, cancellationToken);
        }
        catch (CampusVirtualNotFoundException) when (page > 2)
        {
            return await ReadPageAsync(open, q, page - 1, cancellationToken) is { HasNext: false, ResponseId: > 0 } last
                ? End(last)
                : throw new CampusVirtualNotFoundException();
        }
    }

    [LoggerMessage(EventId = 888, Level = LogLevel.Warning, Message = "Questionnaire {Cmid}: whether its last page applies couldn't be asked ({Error})")]
    private static partial void LogNotAsked(ILogger logger, long cmid, string error);

    /// <summary>
    /// Takes out what is saved on the last page, before it is submitted (CampusPulse-ro/api#198). Moodle's website replaces the page's
    /// answers when it submits (<c>questionnaire::view</c>: delete, insert, commit); its app function, the only one we can call, just
    /// inserts (<c>save_mobile_data</c>), so the old answers would be sent beside the new ones, and most of them shown instead. Only
    /// moving between pages replaces: a move back with no answers leaves the page empty. It is read again to be sure, since
    /// submitting can't be undone; a slider aside, which reads back its starting value when it has no answer.
    /// </summary>
    private async Task ClearAsync(OpenConnection open, QuestionnaireRef q, QuestionnairePageForm before, CancellationToken cancellationToken)
    {
        await moodle.WriteAsync(open.Session, MoodleFunctions.MobileContent,
            MobileContent.QuestionnaireSave(q.Cmid, q.CourseId, before.ResponseId, before.Page, next: false, []), cancellationToken);
        open.Session.Writing.Begin(); // this wasn't the write the student asked for: a failure from here on isn't "sent"
        await RememberAsync(open, q, before.ResponseId, QuestionnaireResponseState.Begun, time.GetUtcNow(), cancellationToken);
        var page = await ReadPageAsync(open, q, before.Page, cancellationToken);
        if (page.ResponseId != before.ResponseId || page.Questions.Any(f => f.Question.Answer is not null && f.Question.Kind != CampusVirtualQuestionnaireKind.Slider))
        {
            LogNotCleared(logger, q.Cmid);
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause(
                "Campus Virtual kept earlier answers on this page, so nothing was sent. Load the questionnaire again, or send it on Campus Virtual."));
        }
    }

    /// <summary>After a refused submission: the answers just sent are saved on the page, so that nothing is lost by the refusal.</summary>
    private async Task PutBackAsync(OpenConnection open, QuestionnaireRef q, QuestionnairePageForm before,
        IReadOnlyList<KeyValuePair<string, string>> fields, CancellationToken cancellationToken)
    {
        try
        {
            await moodle.WriteAsync(open.Session, MoodleFunctions.MobileContent,
                MobileContent.QuestionnaireSave(q.Cmid, q.CourseId, before.ResponseId, before.Page, next: false, fields), cancellationToken);
            open.Session.Writing.Clear(); // as before for the student: the page with their answers, not sent
        }
        catch (Exception e) when (e is MoodleUnavailableException or MoodleErrorException)
        {
            // The refusal is still what the student hears, with mayBeWritten: the page is looked at before sending again.
        }
    }

    /// <summary>The last page's questions whose answer reads back other than it was sent; none when the questionnaire doesn't let
    /// students read their answers.</summary>
    private async Task<IReadOnlyList<CampusVirtualQuestionnaireQuestion>> DifferencesAsync(OpenConnection open, QuestionnaireRef q,
        QuestionnairePageForm before, IReadOnlyList<KeyValuePair<string, string>> fields, CampusVirtualQuestionnaire after, CancellationToken cancellationToken)
    {
        var sent = before.ResponseId > 0 ? after.Submissions.FirstOrDefault(s => s.Id == before.ResponseId) : after.Submissions.MaxBy(s => s.Id);
        if (sent is null)
        {
            return [];
        }

        var (html, data) = Questionnaires.Content(await moodle.ReadAsync(open.Session, MoodleFunctions.MobileContent,
            MobileContent.QuestionnaireReview(q.Cmid, q.CourseId, sent.Id), cancellationToken));
        return Questionnaires.IsIndex(html) ? [] : QuestionnaireAnswers.Differences(before, fields, Parsed(() => Questionnaires.ParsePage(html, data)));
    }

    [LoggerMessage(EventId = 886, Level = LogLevel.Warning, Message = "Questionnaire {Cmid} was submitted, and reads back other answers than were sent: {Kinds}")]
    private static partial void LogDiffers(ILogger logger, long cmid, string kinds);

    [LoggerMessage(EventId = 887, Level = LogLevel.Warning, Message = "Questionnaire {Cmid} kept the last page's earlier answers, so it wasn't submitted")]
    private static partial void LogNotCleared(ILogger logger, long cmid);

    /// <summary>One of the student's responses read back, by an id their own start page lists (never one they can still go on with).</summary>
    public async Task<CampusVirtualQuestionnaireReview> ReviewAsync(OpenConnection open, QuestionnaireRef q, long submissionId,
        CancellationToken cancellationToken)
    {
        var questionnaire = await QuestionnaireAsync(open, q, cancellationToken);
        // One nobody knows was sent can be read too, and one begun in a questionnaire that has closed since: it is all that is left of it.
        var submission = questionnaire.Submissions.FirstOrDefault(s => s.Id == submissionId)
            ?? (questionnaire.Latest is { } latest && latest.Id == submissionId && !questionnaire.CanAnswer
                ? new CampusVirtualQuestionnaireSubmission(submissionId, "", latest.At)
                : throw new CampusVirtualNotFoundException());
        var answer = await moodle.ReadAsync(open.Session, MoodleFunctions.MobileContent, MobileContent.QuestionnaireReview(q.Cmid, q.CourseId,
            submissionId), cancellationToken);
        var (html, data) = Questionnaires.Content(answer);
        if (Questionnaires.IsIndex(html))
        {
            throw new CampusVirtualNotFoundException(); // Moodle doesn't let this student read it back
        }

        var form = Parsed(() => Questionnaires.ParsePage(html, data));
        var questions = Questions(open, q, form);
        await files.SaveAsync(cancellationToken);
        return new CampusVirtualQuestionnaireReview(q.Cmid, submissionId, submission.Submitted, submission.SubmittedAt, questions);
    }

    private async Task<QuestionnaireIndexForm> IndexAsync(OpenConnection open, QuestionnaireRef q, CancellationToken cancellationToken)
    {
        var (html, _) = Questionnaires.Content(await moodle.ReadAsync(open.Session, MoodleFunctions.MobileContent,
            MobileContent.QuestionnaireIndex(q.Cmid, q.CourseId), cancellationToken));
        return Parsed(() => Questionnaires.ParseIndex(html));
    }

    /// <summary>A page read fresh: 409 with Moodle's notice when the questionnaire can't be answered now (Moodle answers its
    /// start page), 404 for a page it doesn't have (Moodle renders one with no questions).</summary>
    private async Task<QuestionnairePageForm> ReadPageAsync(OpenConnection open, QuestionnaireRef q, int page, CancellationToken cancellationToken)
    {
        var answer = await moodle.ReadAsync(open.Session, MoodleFunctions.MobileContent, MobileContent.QuestionnairePage(q.Cmid, q.CourseId, page),
            cancellationToken);
        var form = PageOf(answer, q);
        return form.Page != page ? throw new CampusVirtualNotFoundException() : form;
    }

    private static QuestionnairePageForm PageOf(JsonElement answer, QuestionnaireRef q)
    {
        var (html, data) = Questionnaires.Content(answer);
        if (Questionnaires.IsIndex(html))
        {
            var index = Parsed(() => Questionnaires.ParseIndex(html));
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowedBecause(index.Notice
                ?? "Campus Virtual doesn't let this questionnaire be answered now."));
        }

        var form = Parsed(() => Questionnaires.ParsePage(html, data));
        // A page past the last one renders with no questions (and a submit button): there is no such page (but see OrEndAsync).
        if (form.Questions.Count == 0)
        {
            throw new CampusVirtualNotFoundException();
        }

        return form;
    }

    private static T Parsed<T>(Func<T> parse)
    {
        try
        {
            return parse();
        }
        catch (QuestionnaireFormatException)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuestionnaireUnsupported());
        }
    }

    private CampusVirtualQuestionnairePage Page(OpenConnection open, QuestionnaireRef q, QuestionnairePageForm form) =>
        new(q.Cmid, form.Page, form.HasPrevious, form.HasNext, form.Notice, Questions(open, q, form), IsEnd(form));

    /// <summary>The questions with their HTML sanitised and its images registered for the student.</summary>
    private IReadOnlyList<CampusVirtualQuestionnaireQuestion> Questions(OpenConnection open, QuestionnaireRef q, QuestionnairePageForm form)
    {
        var userId = open.Session.UserId;
        string Clean(string html) => files.CleanHtml(userId, q.CourseId, html);
        return [.. form.Questions.Select(f => f.Question with
        {
            Html = Clean(f.Question.Html),
            Options = [.. f.Question.Options.Select(o => o with { Html = Clean(o.Html) })],
            Rows = [.. f.Question.Rows.Select(r => r with { Html = Clean(r.Html) })],
        })];
    }

    /// <summary>
    /// When a response was submitted, from Moodle's text of it ("Tuesday, 8 December 2026, 16:24", or the Romanian "marți, 8
    /// decembrie 2026, 16:24"): its day, month, year and time read in Romanian time (Campus Virtual's zone). Null when the
    /// text isn't in that shape.
    /// </summary>
    public static DateTimeOffset? SubmittedAt(string text)
    {
        var m = DayMonthYearTime().Match(text);
        return m.Success && MoodleDates.Month(m.Groups["month"].Value) is { } month
            ? MoodleDates.Instant(MoodleDates.Int(m.Groups["year"].Value), month, MoodleDates.Int(m.Groups["day"].Value),
                MoodleDates.Int(m.Groups["hour"].Value), MoodleDates.Int(m.Groups["minute"].Value), m.Groups["ampm"].Value)
            : null;
    }

    [GeneratedRegex(@"(?<day>\d{1,2})\s+(?<month>\p{L}+\.?)\s+(?<year>\d{4}),?\s+(?<hour>\d{1,2}):(?<minute>\d{2})\s*(?<ampm>[AaPp][Mm])?")]
    private static partial Regex DayMonthYearTime();
}
