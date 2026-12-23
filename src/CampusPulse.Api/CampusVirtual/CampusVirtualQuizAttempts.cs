using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// The in-app quiz attempt (CampusPulse-ro/api#86, UX spec 06 §6.4), for quizzes whose attempt isn't taken on Campus Virtual
/// (<see cref="QuizRules.AttemptMode"/>: no Safe Exam Browser, every question type drawn; a secure window as the
/// <see cref="CampusVirtualQuizPolicy"/> says, the client enforcing its rules). Every write is
/// checked against a fresh read of the questions it touches (the attempt in progress, the page the student may see, each
/// answer one its question takes, the sequence check the answer was given on), sent only then, and the questions are read
/// again from Campus Virtual and returned. A refusal from that read sends nothing (<see cref="CampusVirtualProblemException"/>).
/// <para>A quiz password is kept, encrypted, for the attempt's life (<see cref="CampusVirtualQuizPasswords"/>) and sent with
/// every call; it goes when the attempt ends. Flags go through <c>core_question_update_flag</c> only. A sequential attempt only
/// moves forward, one page at a time, through <c>mod_quiz_view_attempt</c>, the one <c>*_view_*</c> call allowed.
/// Finishing can't be undone: only with the client's explicit confirmation, or once Moodle's end of a timed attempt has
/// passed.</para>
/// </summary>
public sealed partial class CampusVirtualQuizAttempts(MoodleClient moodle, CampusVirtualQuizzes quizzes, CampusVirtualFiles files,
    CampusVirtualQuizPasswords passwords, IMemoryCache cache, TimeProvider time, ILogger<CampusVirtualQuizAttempts> logger,
    Microsoft.Extensions.Options.IOptions<CampusVirtualQuizPolicy> policy)
{
    /// <summary>The most answers one write takes.</summary>
    public const int MaxAnswers = 200;

    /// <summary>The longest quiz password taken (Moodle's own field is 255 characters).</summary>
    public const int MaxPasswordChars = 255;

    /// <summary>How long a quiz's settings are reused between calls of an attempt (they don't change while it runs; Moodle
    /// checks its own rules at every call anyway).</summary>
    public static readonly TimeSpan QuizCacheTime = TimeSpan.FromMinutes(2);

    /// <summary>How early a <c>timeUp</c> finish may come before Moodle's end (clocks and the request's own time).</summary>
    public static readonly TimeSpan TimeUpTolerance = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.Ordinal)
    {
        "invalidrecord", "invalidrecordunknown", "invalidattemptid", "notyourattempt", "invalidpagenumber", "invalidcoursemodule",
    };

    /// <summary>A page as Moodle answered it: the attempt's record, the page, the next one (null after the last), and each
    /// question with its parsed HTML.</summary>
    private sealed record PageRead(JsonElement Attempt, int Page, int? NextPage, IReadOnlyList<ReadQuestion> Questions);

    /// <summary>A question as Moodle answered it, its HTML parsed, and when it last changed: Moodle's last action on it (null
    /// while it has none: Moodle makes a question's first step when its page is first shown, so a read can't tell more).</summary>
    private sealed record ReadQuestion(JsonElement Raw, ParsedQuizQuestion Parsed, DateTimeOffset? SavedAt);

    /// <summary>The quiz at <paramref name="cmid"/> (<see cref="CampusVirtualQuizzes.FindAsync"/>), its settings kept for
    /// <see cref="QuizCacheTime"/> for this student.</summary>
    public async Task<QuizRef> QuizAsync(OpenConnection open, long cmid, CancellationToken cancellationToken)
    {
        var key = ("campus-virtual quiz", open.Session.UserId, cmid);
        if (cache.TryGetValue(key, out QuizRef? known) && known is not null)
        {
            return known;
        }

        var quiz = await quizzes.FindAsync(open, cmid, cancellationToken);
        cache.Set(key, quiz, QuizCacheTime);
        return quiz;
    }

    /// <summary>
    /// Starts the student's attempt, or continues the one in progress (<see cref="CampusVirtualQuizAttemptStart.New"/> says
    /// which), and answers its current page. Refused before anything is sent when the attempt is taken on Campus Virtual (409
    /// <c>campus-virtual-quiz-not-in-app</c>), when Moodle says no attempt may start now (409
    /// <c>campus-virtual-quiz-not-allowed</c>, <c>cannotStart</c>, with Moodle's reasons), and when the quiz has a password and
    /// none came (409 <c>campus-virtual-quiz-password-needed</c>). A new attempt starts only with <paramref name="confirm"/>
    /// (the student confirmed it; else 400 <c>campus-virtual-invalid-input</c>, <c>confirm</c>). A password Moodle refuses is
    /// 422 <c>campus-virtual-quiz-password-wrong</c>, and nothing starts.
    /// </summary>
    public async Task<CampusVirtualQuizAttemptStart> StartAsync(OpenConnection open, QuizRef quiz, string? password, bool confirm,
        CancellationToken cancellationToken)
    {
        var session = open.Session;
        var access = await moodle.ReadAsync(session, MoodleFunctions.QuizAccessInformation, Quiz(quiz), cancellationToken);
        var active = MoodleJson.Array(access, "activerulenames").Select(r => r.GetString()).OfType<string>().ToList();
        var rules = QuizRules.Rules(quiz.Settings, active);
        var (reason, unsupported) = QuizRules.AttemptMode(rules, active, await quizzes.QuestionTypesAsync(open, quiz, cancellationToken), policy.Value);
        if (reason is { } why)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuizNotInApp(why, unsupported));
        }

        // A password only for a quiz that has one (Moodle would ignore any other, and the API would keep it for nothing).
        password = rules.Password && !string.IsNullOrEmpty(password) ? password : null;
        if (password is { Length: > MaxPasswordChars })
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput(
                [new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooLong, Name: "password", Max: MaxPasswordChars)]));
        }

        if (await OpenAttemptAsync(open, quiz, cancellationToken) is { } current)
        {
            return await ContinueAsync(open, quiz, current, rules, password, cancellationToken);
        }

        var prevent = MoodleJson.Array(access, "preventaccessreasons")
            .Concat(MoodleJson.Array(await moodle.ReadAsync(session, MoodleFunctions.QuizAttemptAccessInformation, Quiz(quiz), cancellationToken),
                "preventnewattemptreasons"))
            .Select(r => MoodleText.Plain(r.GetString() ?? "")).Where(r => r.Length > 0).Distinct().ToList();
        if (MoodleJson.Bool(access, "canattempt") != true || prevent.Count > 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuizNotAllowed(CampusVirtualQuizRefusal.CannotStart, prevent));
        }

        if (rules.Password && password is null)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuizPasswordNeeded());
        }

        // A new attempt starts its timer and uses one of the quiz's attempts: only once the student confirmed it.
        if (!confirm)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Confirm)]));
        }

        JsonElement? started = null;
        try
        {
            var parameters = Quiz(quiz);
            AddPassword(parameters, password);
            started = await moodle.WriteAsync(session, MoodleFunctions.QuizStartAttempt, parameters, cancellationToken);
        }
        catch (MoodleErrorException e) when (e.ErrorCode == MoodleClient.QuizPreflightFailed)
        {
            throw new CampusVirtualProblemException(password is null ? CampusVirtualProblems.QuizPasswordNeeded() : CampusVirtualProblems.QuizPasswordWrong());
        }
        catch (MoodleErrorException e) when (e.ErrorCode is "attemptstillinprogress" or "stateoverdue")
        {
            // Another device started one meanwhile: continue that one.
        }

        if (started is null)
        {
            return await OpenAttemptAsync(open, quiz, cancellationToken) is { } raced
                ? await ContinueAsync(open, quiz, raced, rules, password, cancellationToken)
                : throw new MoodleWriteRefusedException([]);
        }

        if (MoodleJson.Object(started.Value, "attempt") is not { } attempt || MoodleJson.Number(attempt, "id") is not { } id)
        {
            throw new MoodleWriteRefusedException([]); // Moodle answered no attempt (and no warning to say why)
        }

        LogAttempt(logger, "started", session.UserId);
        if (password is not null)
        {
            await KeepPasswordAsync(open, quiz, attempt, password, cancellationToken);
        }

        var first = await ReadPageAsync(open, quiz, id, (int)(MoodleJson.Number(attempt, "currentpage") ?? 0), password, givenNow: false,
            cancellationToken);
        return new CampusVirtualQuizAttemptStart(true, await PageAsync(open, quiz, first, cancellationToken));
    }

    /// <summary>Continues the attempt in progress (this device's, another's, or one started on Campus Virtual), with the
    /// password Moodle asks for (given now, else kept).</summary>
    private async Task<CampusVirtualQuizAttemptStart> ContinueAsync(OpenConnection open, QuizRef quiz, JsonElement current, CampusVirtualQuizRules rules,
        string? password, CancellationToken cancellationToken)
    {
        var attemptId = MoodleJson.Number(current, "id")!.Value;
        if (QuizRules.AttemptStateOf(MoodleJson.String(current, "state")) == CampusVirtualQuizAttemptState.Overdue)
        {
            return new CampusVirtualQuizAttemptStart(false, OverduePage(quiz, current));
        }

        var kept = password ?? await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        if (rules.Password && kept is null)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuizPasswordNeeded());
        }

        var page = (int)(MoodleJson.Number(current, "currentpage") ?? 0);
        var read = await ReadPageAsync(open, quiz, attemptId, page, kept, givenNow: password is not null, cancellationToken);
        if (password is not null)
        {
            await KeepPasswordAsync(open, quiz, read.Attempt, password, cancellationToken);
        }

        LogAttempt(logger, "continued", open.Session.UserId);
        return new CampusVirtualQuizAttemptStart(false, await PageAsync(open, quiz, read, cancellationToken));
    }

    /// <summary>A page of the attempt (<paramref name="page"/> null: the current one). An attempt in its grace period answers
    /// its state with no questions (it can only be submitted).</summary>
    public async Task<CampusVirtualQuizAttemptPage> PageAsync(OpenConnection open, QuizRef quiz, long attemptId, int? page,
        CancellationToken cancellationToken)
    {
        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        if (page is null)
        {
            var record = await AttemptRecordAsync(open, quiz, attemptId, cancellationToken);
            if (QuizRules.AttemptStateOf(MoodleJson.String(record, "state")) == CampusVirtualQuizAttemptState.Overdue)
            {
                return OverduePage(quiz, record);
            }

            page = (int)(MoodleJson.Number(record, "currentpage") ?? 0);
        }

        try
        {
            var read = await ReadPageAsync(open, quiz, attemptId, page.Value, password, false, cancellationToken);
            if (Sequential(quiz) && MoodleJson.Number(read.Attempt, "currentpage") != page)
            {
                // Moodle lets the page after the current one be read (without its questions' content); the API shows the
                // current page only, as the teacher's setting says.
                throw Refused(CampusVirtualQuizRefusal.NotThisPage);
            }

            return await PageAsync(open, quiz, read, cancellationToken);
        }
        catch (CampusVirtualProblemException e) when (Refusal(e) == CampusVirtualQuizRefusal.Overdue)
        {
            return OverduePage(quiz, await AttemptRecordAsync(open, quiz, attemptId, cancellationToken));
        }
    }

    /// <summary>
    /// Saves answers (Moodle's autosave: nothing graded) to questions of pages the student may see: all in free navigation,
    /// the current one in a sequential quiz (Moodle's save would take any page; the API doesn't). Each answer is checked
    /// against a fresh read of its page; the pages are read again after.
    /// </summary>
    public async Task<CampusVirtualQuizAttemptUpdate> SaveAsync(OpenConnection open, QuizRef quiz, long attemptId,
        IReadOnlyList<CampusVirtualQuizAnswer> answers, CancellationToken cancellationToken)
    {
        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        var reads = await ReadPagesOfAsync(open, quiz, attemptId, answers.Select(a => a.Slot), password, cancellationToken);
        var data = Data(reads, answers, includeSeen: false);
        if (data.Count > 0)
        {
            await WriteAsync(open, attemptId, MoodleFunctions.QuizSaveAttempt, Attempt(attemptId).AddData(data).AddPassword(password), password, cancellationToken);
        }

        return await UpdateAsync(open, quiz, attemptId, reads.Select(r => r.Page), password, cancellationToken);
    }

    /// <summary>A sequential quiz's next page: the current page's answers submitted, then the attempt moved forward one page
    /// (only from the page before <paramref name="page"/>: there is no way back).</summary>
    public async Task<CampusVirtualQuizAttemptPage> NextPageAsync(OpenConnection open, QuizRef quiz, long attemptId, int page,
        IReadOnlyList<CampusVirtualQuizAnswer> answers, CancellationToken cancellationToken)
    {
        if (!Sequential(quiz))
        {
            throw Refused(CampusVirtualQuizRefusal.NotSequential);
        }

        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        var record = await AttemptRecordAsync(open, quiz, attemptId, cancellationToken);
        RequireInProgress(record);
        var current = (int)(MoodleJson.Number(record, "currentpage") ?? 0);
        if (page != current + 1 || page >= QuizLayout.Pages(MoodleJson.String(record, "layout")).Count)
        {
            throw Refused(CampusVirtualQuizRefusal.NotThisPage);
        }

        var read = await ReadPageAsync(open, quiz, attemptId, current, password, false, cancellationToken);
        if (answers.Any(a => read.Questions.All(q => (int)(MoodleJson.Number(q.Raw, "slot") ?? 0) != a.Slot)))
        {
            throw Refused(CampusVirtualQuizRefusal.NotThisPage);
        }

        var data = Data([read], answers, includeSeen: true);
        if (data.Count > 0)
        {
            await ProcessAsync(open, attemptId, data, finish: false, timeUp: false, password, cancellationToken);
        }

        try
        {
            await moodle.MoveQuizAttemptForwardAsync(open.Session, attemptId, page, Password(password), cancellationToken);
        }
        catch (MoodleErrorException e)
        {
            throw await TranslateAsync(open, attemptId, e, password, givenNow: false);
        }
        return await PageAsync(open, quiz, await ReadPageAsync(open, quiz, attemptId, page, password, false, cancellationToken), cancellationToken);
    }

    /// <summary>An interactive or immediate-feedback question's Check: its answer submitted for grading, when its fresh read
    /// shows the Check button.</summary>
    public async Task<CampusVirtualQuizAttemptUpdate> CheckAsync(OpenConnection open, QuizRef quiz, long attemptId, CampusVirtualQuizAnswer answer,
        CancellationToken cancellationToken)
    {
        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        var reads = await ReadPagesOfAsync(open, quiz, attemptId, [answer.Slot], password, cancellationToken);
        var question = Question(reads, answer.Slot);
        CheckSequence([(question, answer)]);
        if (question.Parsed.Form is not { CanCheck: true } form)
        {
            throw Refused(CampusVirtualQuizRefusal.NoCheck);
        }

        var data = Data(reads, [answer], includeSeen: false).ToList();
        if (data.Count == 0)
        {
            data.Add(QuizAnswers.SequenceCheck(form));
        }

        data.Add(new(form.Field("-submit"), "1"));
        await ProcessAsync(open, attemptId, data, finish: false, timeUp: false, password, cancellationToken);
        return await UpdateAsync(open, quiz, attemptId, reads.Select(r => r.Page), password, cancellationToken);
    }

    /// <summary>An interactive question's Try again, when its fresh read shows the button.</summary>
    public async Task<CampusVirtualQuizAttemptUpdate> TryAgainAsync(OpenConnection open, QuizRef quiz, long attemptId, QuizTryAgainRequest request,
        CancellationToken cancellationToken)
    {
        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        var reads = await ReadPagesOfAsync(open, quiz, attemptId, [request.Slot], password, cancellationToken);
        var question = Question(reads, request.Slot);
        CheckSequence([(question, new CampusVirtualQuizAnswer(request.Slot, request.SequenceCheck))]);
        if (question.Parsed.Form is not { CanTryAgain: true } form)
        {
            throw Refused(CampusVirtualQuizRefusal.NoTryAgain);
        }

        await ProcessAsync(open, attemptId, [QuizAnswers.SequenceCheck(form), new(form.Field("-tryagain"), "1")], finish: false, timeUp: false,
            password, cancellationToken);
        return await UpdateAsync(open, quiz, attemptId, reads.Select(r => r.Page), password, cancellationToken);
    }

    /// <summary>Flags or unflags a question the student can see, with the key Moodle put in its HTML.</summary>
    public async Task<CampusVirtualQuizAttemptUpdate> FlagAsync(OpenConnection open, QuizRef quiz, long attemptId, int slot, bool flagged,
        CancellationToken cancellationToken)
    {
        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        var reads = await ReadPagesOfAsync(open, quiz, attemptId, [slot], password, cancellationToken);
        if (Question(reads, slot).Parsed.Form?.Flag is not { } flag)
        {
            throw Refused(CampusVirtualQuizRefusal.QuestionClosed);
        }

        await WriteAsync(open, attemptId, MoodleFunctions.UpdateQuestionFlag, new MoodleParams().Add("qubaid", flag.QubaId)
            .Add("questionid", flag.QuestionId).Add("qaid", flag.QaId).Add("slot", flag.Slot).Add("checksum", flag.Checksum)
            .Add("newstate", flagged), password, cancellationToken);
        return await UpdateAsync(open, quiz, attemptId, reads.Select(r => r.Page), password, cancellationToken);
    }

    /// <summary>Every question of the attempt with its state and flag (works in the grace period too).</summary>
    public async Task<CampusVirtualQuizAttemptSummary> SummaryAsync(OpenConnection open, QuizRef quiz, long attemptId, CancellationToken cancellationToken)
    {
        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        var record = await AttemptRecordAsync(open, quiz, attemptId, cancellationToken);
        RequireOpen(record);
        JsonElement summary;
        try
        {
            summary = await moodle.ReadAsync(open.Session, MoodleFunctions.QuizAttemptSummary, Attempt(attemptId).AddPassword(password), cancellationToken);
        }
        catch (MoodleErrorException e)
        {
            throw await TranslateAsync(open, attemptId, e, password, givenNow: false);
        }

        var questions = MoodleJson.Array(summary, "questions").Select(q => new CampusVirtualQuizSummaryQuestion(
            (int)(MoodleJson.Number(q, "slot") ?? 0), MoodleJson.String(q, "questionnumber"), MoodleJson.String(q, "type") ?? "",
            (int)(MoodleJson.Number(q, "page") ?? 0), StateOf(q), MoodleJson.Bool(q, "flagged") == true, MoodleJson.Bool(q, "blockedbyprevious") == true))
            .OrderBy(q => q.Slot).ToList();
        var real = questions.Where(q => q.State != CampusVirtualQuestionState.Info).ToList();
        return new CampusVirtualQuizAttemptSummary(Info(quiz, record), questions, real.Count(q => q.State == CampusVirtualQuestionState.NotAnswered),
            real.Count(q => q.Flagged));
    }

    /// <summary>
    /// Finishes the attempt: with <see cref="FinishQuizAttemptRequest.Confirm"/> (the client's second confirmation), or with
    /// <see cref="FinishQuizAttemptRequest.TimeUp"/> once Moodle's end has passed (as the quiz's overdue rule says: submitted,
    /// a grace period begun, or not counted). The last answers go in the same call. An attempt already finished answers its
    /// result and sends nothing (a retry after a lost answer). The password goes once it ended.
    /// </summary>
    public async Task<CampusVirtualQuizAttemptFinish> FinishAsync(OpenConnection open, QuizRef quiz, long attemptId, FinishQuizAttemptRequest request,
        CancellationToken cancellationToken)
    {
        var userId = open.Session.UserId;
        var record = await AttemptRecordAsync(open, quiz, attemptId, cancellationToken);
        var state = QuizRules.AttemptStateOf(MoodleJson.String(record, "state"));
        if (state is CampusVirtualQuizAttemptState.Finished or CampusVirtualQuizAttemptState.Abandoned)
        {
            await passwords.DropAsync(userId, attemptId, cancellationToken);
            return new CampusVirtualQuizAttemptFinish(attemptId, state.Value, await quizzes.QuizAsync(open, quiz, cancellationToken));
        }

        var overdueRule = QuizRules.OverdueOf(MoodleJson.String(quiz.Settings, "overduehandling"));
        if (!request.Confirm)
        {
            if (!request.TimeUp)
            {
                throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Confirm)]));
            }

            // Moodle's own deadline: the attempt's end while in progress, its grace period's end once overdue.
            var endsAt = MoodleJson.Time(record, "timecheckstate") ?? QuizRules.EndOf(quiz.Settings, MoodleJson.Time(record, "timestart"));
            if (endsAt is not { } end || time.GetUtcNow() < end - TimeUpTolerance)
            {
                throw Refused(CampusVirtualQuizRefusal.TimeNotUp);
            }
        }

        var password = await passwords.FindAsync(userId, attemptId, cancellationToken);
        IReadOnlyList<KeyValuePair<string, string>> data = [];
        if (request.Answers is { Count: > 0 } answers)
        {
            if (state == CampusVirtualQuizAttemptState.Overdue)
            {
                throw Refused(CampusVirtualQuizRefusal.Overdue); // in the grace period answers can't change: only submit
            }

            try
            {
                data = Data(await ReadPagesOfAsync(open, quiz, attemptId, answers.Select(a => a.Slot), password, cancellationToken), answers, includeSeen: false);
            }
            catch (CampusVirtualProblemException e) when (request.TimeUp && Refusal(e) is CampusVirtualQuizRefusal.NotInProgress or CampusVirtualQuizRefusal.Overdue)
            {
                // Time ran out: Moodle's read already ended the attempt as the quiz says (submitted with what it last saved, or
                // its grace period begun). Its result, nothing more sent.
                var ended = await quizzes.QuizAsync(open, quiz, cancellationToken);
                var now = ended.Attempts.FirstOrDefault(a => a.Id == attemptId)?.State ?? CampusVirtualQuizAttemptState.Finished;
                if (now is CampusVirtualQuizAttemptState.Finished or CampusVirtualQuizAttemptState.Abandoned)
                {
                    await passwords.DropAsync(userId, attemptId, CancellationToken.None);
                }

                return new CampusVirtualQuizAttemptFinish(attemptId, now, ended);
            }
        }

        // Time up without the student's confirmation: a grace period begins where the quiz has one, else Moodle ends it.
        var finish = request.Confirm || overdueRule != CampusVirtualQuizOverdue.GracePeriod;
        var answer = await ProcessAsync(open, attemptId, data, finish, request.TimeUp, password, cancellationToken);
        var after = QuizRules.AttemptStateOf(MoodleJson.String(answer, "state")) ?? CampusVirtualQuizAttemptState.Finished;
        if (after is CampusVirtualQuizAttemptState.Finished or CampusVirtualQuizAttemptState.Abandoned)
        {
            await passwords.DropAsync(userId, attemptId, CancellationToken.None);
        }

        LogAttempt(logger, request.Confirm ? "finished" : "timed out " + after.ToString().ToLowerInvariant(), userId);
        var panel = await quizzes.QuizAsync(open, quiz, cancellationToken);
        return new CampusVirtualQuizAttemptFinish(attemptId, panel.Attempts.FirstOrDefault(a => a.Id == attemptId)?.State ?? after, panel);
    }

    /// <summary>
    /// The fields to save an essay's attachments: <paramref name="draftItemId"/> holds the files it keeps and the new ones (the
    /// caller filled it), with <paramref name="text"/> (null: the essay's text as stored). Checked against a fresh read of the
    /// question (an essay taking attachments, not closed, the sequence check); the files against its rules by the caller
    /// (<see cref="EssayForAttachmentsAsync"/>).
    /// </summary>
    public async Task<CampusVirtualQuizAttemptUpdate> SaveAttachmentsAsync(OpenConnection open, QuizRef quiz, long attemptId, int slot, int sequenceCheck,
        long draftItemId, string? text, CancellationToken cancellationToken)
    {
        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        var reads = await ReadPagesOfAsync(open, quiz, attemptId, [slot], password, cancellationToken);
        var found = Question(reads, slot);
        CheckSequence([(found, new CampusVirtualQuizAnswer(slot, sequenceCheck))]);
        var question = found.Parsed;
        if (question.Input is not { Kind: CampusVirtualQuizInputKind.Essay, ReadOnly: false, Essay.Attachments: not null })
        {
            throw Refused(CampusVirtualQuizRefusal.QuestionClosed);
        }

        var (fields, problem) = QuizAnswers.Essay(question, question.Form!, question.Input!.Essay!, slot, text,
            draftItemId.ToString(CultureInfo.InvariantCulture));
        if (problem is not null)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput([problem]));
        }

        await WriteAsync(open, attemptId, MoodleFunctions.QuizSaveAttempt,
            Attempt(attemptId).AddData([QuizAnswers.SequenceCheck(question.Form!), .. fields]).AddPassword(password), password, cancellationToken);
        return await UpdateAsync(open, quiz, attemptId, reads.Select(r => r.Page), password, cancellationToken);
    }

    /// <summary>The essay at <paramref name="slot"/> as a fresh read shows it, for an attachments save: refused unless it takes
    /// attachments and an answer now, and its sequence check is <paramref name="sequenceCheck"/>.</summary>
    public async Task<CampusVirtualQuizQuestion> EssayForAttachmentsAsync(OpenConnection open, QuizRef quiz, long attemptId, int slot, int sequenceCheck,
        CancellationToken cancellationToken)
    {
        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        var reads = await ReadPagesOfAsync(open, quiz, attemptId, [slot], password, cancellationToken);
        var question = Question(reads, slot);
        CheckSequence([(question, new CampusVirtualQuizAnswer(slot, sequenceCheck))]);
        if (question.Parsed.Input is not { Kind: CampusVirtualQuizInputKind.Essay, ReadOnly: false, Essay.Attachments: not null })
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput(
                [new CampusVirtualInputProblem(CampusVirtualInputProblemKind.NoAttachments, Slot: slot)]));
        }

        var model = Model(open, quiz, question);
        await files.SaveAsync(cancellationToken);
        return model;
    }

    // --- Reading ---

    private static MoodleParams Quiz(QuizRef quiz) => new MoodleParams().Add("quizid", quiz.Id);

    private static bool Sequential(QuizRef quiz) => MoodleJson.String(quiz.Settings, "navmethod") == "sequential";

    private static MoodleParams Attempt(long attemptId) => new MoodleParams().Add("attemptid", attemptId);

    private static MoodleParams? Password(string? password) => password is null ? null : new MoodleParams().AddPassword(password);

    private static void AddPassword(MoodleParams parameters, string? password) => parameters.AddPassword(password);

    /// <summary>The student's own attempts at the quiz, as Moodle lists them.</summary>
    private async Task<IReadOnlyList<JsonElement>> AttemptsAsync(OpenConnection open, QuizRef quiz, CancellationToken cancellationToken) =>
        [.. MoodleJson.Array(await moodle.ReadAsync(open.Session, MoodleFunctions.QuizUserAttempts, Quiz(quiz).Add("userid", open.Row.MoodleUserId)
            .Add("status", "all").Add("includepreviews", false), cancellationToken), "attempts")];

    private async Task<JsonElement?> OpenAttemptAsync(OpenConnection open, QuizRef quiz, CancellationToken cancellationToken) =>
        (await AttemptsAsync(open, quiz, cancellationToken)).Cast<JsonElement?>().FirstOrDefault(a =>
            QuizRules.AttemptStateOf(MoodleJson.String(a!.Value, "state")) is CampusVirtualQuizAttemptState.InProgress or CampusVirtualQuizAttemptState.Overdue);

    /// <summary>The attempt's record (state, current page, layout, deadline): 404 when it isn't the student's attempt at this
    /// quiz.</summary>
    private async Task<JsonElement> AttemptRecordAsync(OpenConnection open, QuizRef quiz, long attemptId, CancellationToken cancellationToken) =>
        (await AttemptsAsync(open, quiz, cancellationToken)).Cast<JsonElement?>().FirstOrDefault(a => MoodleJson.Number(a!.Value, "id") == attemptId)
        ?? throw new CampusVirtualNotFoundException();

    private static void RequireInProgress(JsonElement record)
    {
        RequireOpen(record);
        if (QuizRules.AttemptStateOf(MoodleJson.String(record, "state")) == CampusVirtualQuizAttemptState.Overdue)
        {
            throw Refused(CampusVirtualQuizRefusal.Overdue);
        }
    }

    private static void RequireOpen(JsonElement record)
    {
        if (QuizRules.AttemptStateOf(MoodleJson.String(record, "state")) is not (CampusVirtualQuizAttemptState.InProgress or CampusVirtualQuizAttemptState.Overdue))
        {
            throw Refused(CampusVirtualQuizRefusal.NotInProgress);
        }
    }

    /// <summary>A page of the attempt from Moodle, its questions parsed. Moodle's refusals become the API's:
    /// out of sequence (<c>notThisPage</c>), closed (<c>notInProgress</c>), in its grace period (<c>overdue</c>), a password it
    /// didn't take (<c>password-needed</c>, or <c>password-wrong</c> for one <paramref name="givenNow"/>).</summary>
    private async Task<PageRead> ReadPageAsync(OpenConnection open, QuizRef quiz, long attemptId, int page, string? password, bool givenNow,
        CancellationToken cancellationToken)
    {
        JsonElement body;
        try
        {
            body = await moodle.ReadAsync(open.Session, MoodleFunctions.QuizAttemptData, Attempt(attemptId).Add("page", page).AddPassword(password),
                cancellationToken);
        }
        catch (MoodleErrorException e)
        {
            throw await TranslateAsync(open, attemptId, e, password, givenNow);
        }

        if (MoodleJson.Object(body, "attempt") is not { } attempt || MoodleJson.Number(attempt, "quiz") != quiz.Id
            || MoodleJson.Number(attempt, "id") != attemptId)
        {
            throw new CampusVirtualNotFoundException();
        }

        var questions = MoodleJson.Array(body, "questions").Select(q => new ReadQuestion(q, QuizQuestionHtml.Parse(MoodleJson.String(q, "type") ?? "",
            MoodleJson.String(q, "html") ?? "", MoodleJson.String(q, "settings"),
            html => files.CleanHtml(open.Session.UserId, quiz.CourseId, html, keepGaps: true)), MoodleJson.Time(q, "lastactiontime"))).ToList();
        var next = MoodleJson.Number(body, "nextpage") is { } n and >= 0 ? (int)n : (int?)null;
        return new PageRead(attempt, page, next, questions);
    }

    /// <summary>Reads the pages holding <paramref name="slots"/> (the attempt's layout from its first read): each must be a page
    /// the student may see now (Moodle refuses the others in a sequential quiz), the attempt in progress.</summary>
    private async Task<IReadOnlyList<PageRead>> ReadPagesOfAsync(OpenConnection open, QuizRef quiz, long attemptId, IEnumerable<int> slots,
        string? password, CancellationToken cancellationToken)
    {
        var wanted = slots.ToList();
        if (wanted.Count is 0 or > MaxAnswers || wanted.Distinct().Count() != wanted.Count)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput(
                [new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Answer, Name: "answers", Max: MaxAnswers)]));
        }

        var layout = await LayoutAsync(open, quiz, attemptId, cancellationToken);
        var pages = new SortedSet<int>();
        foreach (var slot in wanted)
        {
            pages.Add(QuizLayout.PageOf(layout, slot) ?? throw new CampusVirtualNotFoundException());
        }

        var reads = new List<PageRead>();
        foreach (var page in pages)
        {
            var read = await ReadPageAsync(open, quiz, attemptId, page, password, false, cancellationToken);
            if (Sequential(quiz) && MoodleJson.Number(read.Attempt, "currentpage") != page)
            {
                // Moodle lets the page after the current one be read, and its save would take any page: the API takes the
                // current page only, as the teacher's setting says.
                throw Refused(CampusVirtualQuizRefusal.NotThisPage);
            }

            reads.Add(read);
        }

        return reads;
    }

    /// <summary>The attempt's pages of slots (it never changes once started), kept for the student's attempt.</summary>
    private async Task<IReadOnlyList<IReadOnlyList<int>>> LayoutAsync(OpenConnection open, QuizRef quiz, long attemptId, CancellationToken cancellationToken)
    {
        var key = ("campus-virtual quiz layout", open.Session.UserId, quiz.Id, attemptId);
        if (cache.TryGetValue(key, out IReadOnlyList<IReadOnlyList<int>>? known) && known is not null)
        {
            return known;
        }

        var layout = QuizLayout.Pages(MoodleJson.String(await AttemptRecordAsync(open, quiz, attemptId, cancellationToken), "layout"));
        cache.Set(key, layout, TimeSpan.FromHours(1));
        return layout;
    }

    private static ReadQuestion Question(IReadOnlyList<PageRead> reads, int slot) =>
        reads.SelectMany(r => r.Questions).FirstOrDefault(q => MoodleJson.Number(q.Raw, "slot") == slot) ?? throw new CampusVirtualNotFoundException();

    /// <summary>Each answer's sequence check (and its <c>savedAt</c>, when given) against the fresh read: any question saved
    /// since is 409 <c>campus-virtual-quiz-changed</c>.</summary>
    private static void CheckSequence(IEnumerable<(ReadQuestion Question, CampusVirtualQuizAnswer Answer)> pairs)
    {
        var changed = pairs.Where(p => p.Question.Parsed.Form is not { } form || form.SequenceCheck != p.Answer.SequenceCheck
                || (p.Answer.SavedAt is { } seen && p.Question.SavedAt is { } saved && saved > seen))
            .Select(p => p.Answer.Slot).Order().ToList();
        if (changed.Count > 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuizChanged(changed));
        }
    }

    /// <summary>The fields for <paramref name="answers"/> (each with its question's sequence check), after checking every one
    /// against its question in <paramref name="reads"/>: changed since (409), closed (409), or not fitting it (400, every
    /// problem at once). <paramref name="includeSeen"/>: a sequential page's descriptions marked seen too.</summary>
    private static IReadOnlyList<KeyValuePair<string, string>> Data(IReadOnlyList<PageRead> reads, IReadOnlyList<CampusVirtualQuizAnswer> answers,
        bool includeSeen)
    {
        var pairs = answers.Select(a => (Question: Question(reads, a.Slot), Answer: a)).ToList();
        CheckSequence(pairs);
        var closed = pairs.Where(p => (p.Question.Parsed.Input is not { ReadOnly: false } && p.Question.Parsed.Input?.Kind != CampusVirtualQuizInputKind.None)
                || MoodleJson.Bool(p.Question.Raw, "blockedbyprevious") == true)
            .Select(p => p.Answer.Slot).ToList();
        if (closed.Count > 0)
        {
            throw Refused(CampusVirtualQuizRefusal.QuestionClosed);
        }

        var data = new List<KeyValuePair<string, string>>();
        var problems = new List<CampusVirtualInputProblem>();
        foreach (var (question, answer) in pairs)
        {
            var (fields, problem) = QuizAnswers.Fields(question.Parsed, answer);
            if (problem is not null)
            {
                problems.Add(problem);
            }
            else if (fields.Count > 0)
            {
                data.Add(QuizAnswers.SequenceCheck(question.Parsed.Form!));
                data.AddRange(fields);
            }
        }

        if (problems.Count > 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput(problems));
        }

        if (includeSeen)
        {
            foreach (var (_, parsed, _) in reads.SelectMany(r => r.Questions).Where(q => q.Parsed.Input?.Kind == CampusVirtualQuizInputKind.None))
            {
                if (QuizAnswers.Seen(parsed).ToList() is { Count: > 0 } seen)
                {
                    data.Add(QuizAnswers.SequenceCheck(parsed.Form!));
                    data.AddRange(seen);
                }
            }
        }

        return data;
    }

    /// <summary>A write of the attempt, Moodle's refusal translated as a read's.</summary>
    private async Task<JsonElement> WriteAsync(OpenConnection open, long attemptId, string function, MoodleParams parameters, string? password,
        CancellationToken cancellationToken)
    {
        try
        {
            return await moodle.WriteAsync(open.Session, function, parameters, cancellationToken);
        }
        catch (MoodleErrorException e)
        {
            throw await TranslateAsync(open, attemptId, e, password, givenNow: false);
        }
    }

    /// <summary><c>mod_quiz_process_attempt</c> with the answers' fields: its answer (the attempt's new state).</summary>
    private async Task<JsonElement> ProcessAsync(OpenConnection open, long attemptId, IReadOnlyList<KeyValuePair<string, string>> data, bool finish,
        bool timeUp, string? password, CancellationToken cancellationToken)
    {
        try
        {
            return await moodle.WriteAsync(open.Session, MoodleFunctions.QuizProcessAttempt, Attempt(attemptId).Add("finishattempt", finish)
                .Add("timeup", timeUp).AddData(data).AddPassword(password), cancellationToken);
        }
        catch (MoodleErrorException e)
        {
            throw await TranslateAsync(open, attemptId, e, password, givenNow: false);
        }
    }

    /// <summary>Moodle's refusal of an attempt call as the API's (or the error as it is).</summary>
    private async Task<Exception> TranslateAsync(OpenConnection open, long attemptId, MoodleErrorException e, string? password, bool givenNow)
    {
        switch (e.ErrorCode)
        {
            case MoodleClient.QuizPreflightFailed:
                if (password is not null && !givenNow)
                {
                    // The kept password stopped working (the teacher changed it): forget it, ask again.
                    await passwords.DropAsync(open.Session.UserId, attemptId, CancellationToken.None);
                }

                return new CampusVirtualProblemException(givenNow ? CampusVirtualProblems.QuizPasswordWrong() : CampusVirtualProblems.QuizPasswordNeeded());
            case MoodleClient.QuizOutOfSequence:
                return Refused(CampusVirtualQuizRefusal.NotThisPage);
            case "attemptalreadyclosed" or "attempterror":
                await passwords.DropAsync(open.Session.UserId, attemptId, CancellationToken.None);
                return Refused(CampusVirtualQuizRefusal.NotInProgress);
            case "stateoverdue":
                return Refused(CampusVirtualQuizRefusal.Overdue);
            case "submissionoutofsequencefriendlymessage":
                return new CampusVirtualProblemException(CampusVirtualProblems.QuizChanged([]));
            default:
                return NotFoundCodes.Contains(e.ErrorCode) ? new CampusVirtualNotFoundException() : e;
        }
    }

    private static CampusVirtualProblemException Refused(CampusVirtualQuizRefusal refusal) =>
        new(CampusVirtualProblems.QuizNotAllowed(refusal));

    private static CampusVirtualQuizRefusal? Refusal(CampusVirtualProblemException e) =>
        e.Problem.ProblemDetails.Extensions.TryGetValue("refusal", out var value) && value is CampusVirtualQuizRefusal refusal ? refusal : null;

    // --- Answering ---

    /// <summary>Keeps a password Moodle just took for the attempt, until the attempt's end.</summary>
    private Task KeepPasswordAsync(OpenConnection open, QuizRef quiz, JsonElement attempt, string password, CancellationToken cancellationToken)
    {
        var grace = QuizRules.OverdueOf(MoodleJson.String(quiz.Settings, "overduehandling")) == CampusVirtualQuizOverdue.GracePeriod
            ? TimeSpan.FromSeconds(MoodleJson.Number(quiz.Settings, "graceperiod") ?? 0)
            : TimeSpan.Zero;
        return passwords.StoreAsync(open.Session.UserId, MoodleJson.Number(attempt, "id")!.Value, password,
            MoodleJson.Time(attempt, "timecheckstate") ?? QuizRules.EndOf(quiz.Settings, MoodleJson.Time(attempt, "timestart")), grace, cancellationToken);
    }

    /// <summary>The attempt and the pages read again after a write.</summary>
    private async Task<CampusVirtualQuizAttemptUpdate> UpdateAsync(OpenConnection open, QuizRef quiz, long attemptId, IEnumerable<int> pages,
        string? password, CancellationToken cancellationToken)
    {
        var reads = new List<PageRead>();
        foreach (var page in pages.Distinct())
        {
            reads.Add(await ReadPageAsync(open, quiz, attemptId, page, password, false, cancellationToken));
        }

        var questions = reads.SelectMany(r => r.Questions).Select(q => Model(open, quiz, q)).OrderBy(q => q.Slot).ToList();
        await files.SaveAsync(cancellationToken);
        return new CampusVirtualQuizAttemptUpdate(Info(quiz, reads[0].Attempt), questions);
    }

    private async Task<CampusVirtualQuizAttemptPage> PageAsync(OpenConnection open, QuizRef quiz, PageRead read, CancellationToken cancellationToken)
    {
        var questions = read.Questions.Select(q => Model(open, quiz, q)).ToList();
        await files.SaveAsync(cancellationToken);
        return new CampusVirtualQuizAttemptPage(Info(quiz, read.Attempt), read.Page, read.NextPage, questions);
    }

    /// <summary>An attempt in its grace period: its state and the grace's end, no questions (Moodle closes the pages; the
    /// attempt can only be submitted).</summary>
    private CampusVirtualQuizAttemptPage OverduePage(QuizRef quiz, JsonElement record) =>
        new(Info(quiz, record), (int)(MoodleJson.Number(record, "currentpage") ?? 0), null, []);

    private CampusVirtualQuizAttemptInfo Info(QuizRef quiz, JsonElement attempt)
    {
        var state = QuizRules.AttemptStateOf(MoodleJson.String(attempt, "state")) ?? CampusVirtualQuizAttemptState.InProgress;
        var started = MoodleJson.Time(attempt, "timestart");
        var check = MoodleJson.Time(attempt, "timecheckstate");
        var end = state == CampusVirtualQuizAttemptState.InProgress ? check ?? QuizRules.EndOf(quiz.Settings, started) : QuizRules.EndOf(quiz.Settings, started);
        var pages = QuizLayout.Pages(MoodleJson.String(attempt, "layout"));
        return new CampusVirtualQuizAttemptInfo(MoodleJson.Number(attempt, "id") ?? 0, quiz.Id, (int)(MoodleJson.Number(attempt, "attempt") ?? 0), state,
            started, end, state == CampusVirtualQuizAttemptState.Overdue ? QuizRules.GraceEndOf(quiz.Settings, started, check) : null, MoodleJson.Number(quiz.Settings, "timelimit") is > 0,
            QuizRules.OverdueOf(MoodleJson.String(quiz.Settings, "overduehandling")), MoodleJson.String(quiz.Settings, "navmethod") == "sequential",
            pages.Count, (int)(MoodleJson.Number(attempt, "currentpage") ?? 0), time.GetUtcNow());
    }

    /// <summary>A question as clients get it; an essay's attachments registered for the file proxy.</summary>
    private CampusVirtualQuizQuestion Model(OpenConnection open, QuizRef quiz, ReadQuestion question)
    {
        var (raw, parsed, savedAt) = question;
        var input = parsed.Input;
        if (input?.Essay is { } essay)
        {
            var attached = MoodleJson.Array(raw, "responsefileareas").Where(a => MoodleJson.String(a, "area") == "attachments")
                .SelectMany(a => MoodleJson.Array(a, "files"))
                .Select(f => MoodleJson.String(f, "fileurl") is { } url
                    ? files.Register(open.Session.UserId, quiz.CourseId, url, MoodleJson.String(f, "filename"), MoodleJson.String(f, "mimetype"),
                        MoodleJson.Number(f, "filesize"), MoodleJson.Time(f, "timemodified"))
                    : null)
                .OfType<CampusVirtualFileRef>().ToList();
            input = input with { Essay = essay with { Files = attached } };
        }

        return new CampusVirtualQuizQuestion((int)(MoodleJson.Number(raw, "slot") ?? 0), MoodleJson.String(raw, "questionnumber"),
            MoodleJson.String(raw, "type") ?? "", (int)(MoodleJson.Number(raw, "page") ?? 0), StateOf(raw), MoodleJson.Real(raw, "mark"),
            MoodleJson.Real(raw, "maxmark"), MoodleJson.Bool(raw, "flagged") == true, parsed.Form?.SequenceCheck ?? (int)(MoodleJson.Number(raw, "sequencecheck") ?? 0),
            savedAt, MoodleJson.Bool(raw, "blockedbyprevious") == true, parsed.Html,
            MoodleJson.Bool(raw, "blockedbyprevious") == true ? null : input, parsed.ValidationError, parsed.FeedbackHtml, parsed.RightAnswerHtml,
            parsed.Form?.CanCheck == true, parsed.Form?.CanTryAgain == true, parsed.TriesLeft);
    }

    /// <summary>A question's state: Moodle's own when the quiz shows correctness now, else from its state class (answered,
    /// not answered, needs grading); a description has none.</summary>
    internal static CampusVirtualQuestionState StateOf(JsonElement question) =>
        MoodleJson.String(question, "state") is { } state ? QuizRules.QuestionStateOf(state)
        : MoodleJson.String(question, "stateclass") switch
        {
            null => CampusVirtualQuestionState.Info,
            "notyetanswered" or "notanswered" => CampusVirtualQuestionState.NotAnswered,
            "requiresgrading" => CampusVirtualQuestionState.NeedsGrading,
            "correct" => CampusVirtualQuestionState.Correct,
            "partiallycorrect" => CampusVirtualQuestionState.Partial,
            "incorrect" => CampusVirtualQuestionState.Incorrect,
            _ => CampusVirtualQuestionState.Answered,
        };

    [LoggerMessage(EventId = 880, Level = LogLevel.Information, Message = "Campus Virtual quiz attempt {What} for {UserId}")]
    private static partial void LogAttempt(ILogger logger, string what, Guid userId);
}

/// <summary>An attempt's layout (<c>attempt.layout</c>: slots in order, <c>0</c> ending each page) as pages of slots.</summary>
public static class QuizLayout
{
    public static IReadOnlyList<IReadOnlyList<int>> Pages(string? layout)
    {
        var pages = new List<IReadOnlyList<int>>();
        var page = new List<int>();
        foreach (var part in (layout ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var slot))
            {
                continue;
            }

            if (slot == 0)
            {
                pages.Add(page);
                page = [];
            }
            else
            {
                page.Add(slot);
            }
        }

        if (page.Count > 0)
        {
            pages.Add(page);
        }

        return pages;
    }

    public static int? PageOf(IReadOnlyList<IReadOnlyList<int>> pages, int slot)
    {
        for (var i = 0; i < pages.Count; i++)
        {
            if (pages[i].Contains(slot))
            {
                return i;
            }
        }

        return null;
    }
}

/// <summary>Quiz attempt parameters in Moodle's form encoding.</summary>
public static class QuizParams
{
    /// <summary>The answers' fields as <c>data[i][name]</c> / <c>data[i][value]</c>.</summary>
    public static MoodleParams AddData(this MoodleParams parameters, IEnumerable<KeyValuePair<string, string>> data)
    {
        var i = 0;
        foreach (var (name, value) in data)
        {
            var index = i++.ToString(CultureInfo.InvariantCulture);
            parameters.Add($"data[{index}][name]", name).Add($"data[{index}][value]", value);
        }

        return parameters;
    }

    /// <summary>The quiz password as Moodle's preflight data (nothing without one).</summary>
    public static MoodleParams AddPassword(this MoodleParams parameters, string? password) =>
        password is null ? parameters : parameters.Add("preflightdata[0][name]", "quizpassword").Add("preflightdata[0][value]", password);
}
