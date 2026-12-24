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
/// <para><b>Near an attempt's end, only its hand-in goes out.</b> Moodle ends an attempt at the first call that looks at it after its time,
/// without the last answers. So every call that looks at it has a last moment (<see cref="BeforeEndAsync"/>), checked again once it has
/// its turn; from then on the answer is 409 <c>campus-virtual-quiz-hand-in</c>, and only <see cref="FinishAsync"/> sends anything, the answers first.</para>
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

    /// <summary>What the last read of a question said that its last answer needs once the time is up (<see cref="LastAnswers"/>).
    /// <see cref="Files"/>: an essay's attachments. <see cref="ReadAt"/>: when that was.</summary>
    private sealed record KnownQuestion(ParsedQuizQuestion Parsed, DateTimeOffset? SavedAt, bool Answered, bool Blocked, IReadOnlyList<CampusVirtualFileRef> Files,
        DateTimeOffset ReadAt);

    /// <summary>What the API itself last wrote of a question: when the student gave that answer (null: the client didn't say), from when to
    /// when it was being written (null: no answer came), and what. <see cref="HandIn"/>: with the hand-in, which Moodle also takes without the
    /// answers when it is late.</summary>
    private sealed record OwnSave(DateTimeOffset? TypedAt, DateTimeOffset From, DateTimeOffset? To, string What, bool HandIn);

    /// <summary>An essay's files that arrived when the attempt could only be handed in, its end being <see cref="EndsAt"/>: in <see cref="DraftItemId"/>,
    /// they go with it. No longer once the attempt goes on (<see cref="KeepAttempt"/>) or other files were saved (api#256).</summary>
    private sealed record WaitingFiles(long DraftItemId, string? Text, int SequenceCheck, DateTimeOffset EndsAt);

    /// <summary>One of the last answers, as it goes out, and when its question was last read. <see cref="Files"/>: with the files that waited.</summary>
    private sealed record LastAnswer(int Slot, DateTimeOffset? TypedAt, IReadOnlyList<KeyValuePair<string, string>> Fields, DateTimeOffset ReadAt, bool Files = false);

    /// <summary>What a hand-in left in a question: the client's answer (<see cref="Said"/>; null: it had none), when it was given, and whether
    /// files that waited went with it.</summary>
    private sealed record TakenAnswer(string? Answer, DateTimeOffset? TypedAt, bool Files);

    /// <summary>What an answer says, whenever it was given and whatever its question was like then.</summary>
    private static string Said(CampusVirtualQuizAnswer answer) => JsonSerializer.Serialize(answer with { SequenceCheck = 0, SavedAt = null, TypedAt = null });

    /// <summary>How far Moodle's clock may be from the API's when a save is recognised as the API's own.</summary>
    private static readonly TimeSpan ClocksApart = TimeSpan.FromSeconds(5);

    /// <summary>How long a write that got no answer may still have been made.</summary>
    private static readonly TimeSpan UnansweredWrite = TimeSpan.FromMinutes(2);

    /// <summary>How long a question's last read is kept: longer than any quiz goes without a save of it.</summary>
    private static readonly TimeSpan KnownQuestionTime = TimeSpan.FromHours(6);

    private static (string, Guid, long, int) KnownKey(Guid userId, long attemptId, int slot) => ("campus-virtual quiz question", userId, attemptId, slot);

    private static (string, Guid, long, int) OwnKey(Guid userId, long attemptId, int slot) => ("campus-virtual quiz own save", userId, attemptId, slot);

    private static (string, Guid, long) FilesKey(Guid userId, long attemptId) => ("campus-virtual quiz waiting files", userId, attemptId);

    private static (string, Guid, long) AttemptKey(Guid userId, long attemptId) => ("campus-virtual quiz attempt", userId, attemptId);

    /// <summary>An attempt as last read: its state, when it began, and when Moodle ends it (<see cref="QuizRules.DeadlineOf"/>).</summary>
    private sealed record KnownAttempt(bool Overdue, DateTimeOffset? StartedAt, DateTimeOffset? EndsAt);

    /// <summary>Answers as they go out: every field, and which of them are whose.</summary>
    private sealed record AnswerFields(IReadOnlyList<KeyValuePair<string, string>> Fields, IReadOnlyList<LastAnswer> Saves);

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

        KeepAttempt(open, quiz, attempt);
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
        KeepAttempt(open, quiz, current);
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
        var data = Data(open, attemptId, reads, answers, includeSeen: false);
        if (data.Fields.Count > 0)
        {
            await SavingAsync(open, attemptId, data.Saves, () => WriteAsync(open, quiz, attemptId, MoodleFunctions.QuizSaveAttempt,
                Attempt(attemptId).AddData(data.Fields).AddPassword(password), password, cancellationToken));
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

        var data = Data(open, attemptId, [read], answers, includeSeen: true);
        if (data.Fields.Count > 0)
        {
            await SavingAsync(open, attemptId, data.Saves,
                () => ProcessAsync(open, quiz, attemptId, data.Fields, finish: false, timeUp: false, password, cancellationToken));
        }

        try
        {
            await BeforeEndAsync(open, quiz, attemptId, QuizRules.EndingMargin,
                session => moodle.MoveQuizAttemptForwardAsync(session, attemptId, page, Password(password), cancellationToken), cancellationToken);
        }
        catch (MoodleErrorException e)
        {
            throw await TranslateAsync(open, attemptId, e, password, givenNow: false);
        }

        return await PageAsync(open, quiz, await ReadBackAsync(open, quiz, attemptId, page, password, cancellationToken), cancellationToken);
    }

    /// <summary>An interactive or immediate-feedback question's Check: its answer submitted for grading, when its fresh read
    /// shows the Check button.</summary>
    public async Task<CampusVirtualQuizAttemptUpdate> CheckAsync(OpenConnection open, QuizRef quiz, long attemptId, CampusVirtualQuizAnswer answer,
        CancellationToken cancellationToken)
    {
        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        var reads = await ReadPagesOfAsync(open, quiz, attemptId, [answer.Slot], password, cancellationToken);
        var question = Question(reads, answer.Slot);
        CheckSequence(open, attemptId, [(question, answer)]);
        if (question.Parsed.Form is not { CanCheck: true } form)
        {
            throw Refused(CampusVirtualQuizRefusal.NoCheck);
        }

        var (fields, saves) = Data(open, attemptId, reads, [answer], includeSeen: false);
        var data = fields.ToList();
        if (data.Count == 0)
        {
            data.Add(QuizAnswers.SequenceCheck(form));
        }

        data.Add(new(form.Field("-submit"), "1"));
        await SavingAsync(open, attemptId, saves, () => ProcessAsync(open, quiz, attemptId, data, finish: false, timeUp: false, password, cancellationToken));
        return await UpdateAsync(open, quiz, attemptId, reads.Select(r => r.Page), password, cancellationToken);
    }

    /// <summary>An interactive question's Try again, when its fresh read shows the button.</summary>
    public async Task<CampusVirtualQuizAttemptUpdate> TryAgainAsync(OpenConnection open, QuizRef quiz, long attemptId, QuizTryAgainRequest request,
        CancellationToken cancellationToken)
    {
        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        var reads = await ReadPagesOfAsync(open, quiz, attemptId, [request.Slot], password, cancellationToken);
        var question = Question(reads, request.Slot);
        CheckSequence(question, request.Slot, request.SequenceCheck);
        if (question.Parsed.Form is not { CanTryAgain: true } form)
        {
            throw Refused(CampusVirtualQuizRefusal.NoTryAgain);
        }

        await ProcessAsync(open, quiz, attemptId, [QuizAnswers.SequenceCheck(form), new(form.Field("-tryagain"), "1")], finish: false, timeUp: false,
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

        await WriteAsync(open, quiz, attemptId, MoodleFunctions.UpdateQuestionFlag, new MoodleParams().Add("qubaid", flag.QubaId)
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
            summary = await BeforeEndAsync(open, quiz, attemptId, QuizRules.EndingMargin, session => moodle.ReadAsync(session, MoodleFunctions.QuizAttemptSummary,
                Attempt(attemptId).AddPassword(password), cancellationToken), cancellationToken);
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
    /// <para>Once the time is up, or about to be (<see cref="QuizRules.EndingMargin"/>), nothing looks at the attempt before the answers are
    /// sent: Moodle ends an attempt at the first look after its time (submitted without them, or not counted at all), but takes the answers
    /// themselves for a while longer (<c>graceperiodmin</c>, a minute), as from its own page. An answer it can't take any more is left out, so
    /// that the attempt ends all the same (<see cref="HandInAsync"/>).</para>
    /// <para>It never answers <c>inProgress</c>: an attempt that Moodle keeps going, its clock being behind, is asked again, and then 409
    /// <c>timeNotUp</c>.</para>
    /// </summary>
    public async Task<CampusVirtualQuizAttemptFinish> FinishAsync(OpenConnection open, QuizRef quiz, long attemptId, FinishQuizAttemptRequest request,
        CancellationToken cancellationToken)
    {
        var userId = open.Session.UserId;
        var takenKey = ("campus-virtual quiz answers taken", userId, attemptId);
        var record = await AttemptRecordAsync(open, quiz, attemptId, cancellationToken);
        var state = QuizRules.AttemptStateOf(MoodleJson.String(record, "state"));
        if (state is CampusVirtualQuizAttemptState.Finished or CampusVirtualQuizAttemptState.Abandoned)
        {
            await passwords.DropAsync(userId, attemptId, cancellationToken);
            return await ResultAsync(state.Value);
        }

        // Moodle's own deadline: the attempt's end while in progress, its grace period's end once overdue.
        var endsAt = QuizRules.DeadlineOf(quiz.Settings, record);
        var overdue = state == CampusVirtualQuizAttemptState.Overdue;
        if (!request.Confirm)
        {
            if (!request.TimeUp)
            {
                throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput([new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Confirm)]));
            }

            if (overdue)
            {
                return await ResultAsync(CampusVirtualQuizAttemptState.Overdue); // its time was up before: the grace period runs
            }

            if (endsAt is not { } end || time.GetUtcNow() < end - TimeUpTolerance)
            {
                throw TimeNotUp(endsAt);
            }
        }

        if (overdue && !request.TimeUp && request.Answers is { Count: > 0 })
        {
            throw Refused(CampusVirtualQuizRefusal.Overdue); // in the grace period answers can't change: only submit
        }

        // Time up without the student's confirmation: a grace period begins where the quiz has one, else Moodle ends it.
        var finish = request.Confirm || QuizRules.OverdueOf(MoodleJson.String(quiz.Settings, "overduehandling")) != CampusVirtualQuizOverdue.GracePeriod;
        var password = await passwords.FindAsync(userId, attemptId, cancellationToken);
        IReadOnlyList<LastAnswer> answers = [];
        IReadOnlyList<int> there = [];
        var last = overdue || request.TimeUp || time.GetUtcNow() >= endsAt - QuizRules.EndingMargin;
        if (!last && request.Answers is { Count: > 0 } given)
        {
            try
            {
                var reads = await ReadPagesOfAsync(open, quiz, attemptId, given.Select(a => a.Slot), password, cancellationToken);
                answers = Data(open, attemptId, reads, given, includeSeen: false).Saves;
                there = [.. given.Select(a => a.Slot).Except(answers.Select(a => a.Slot))]; // nothing to send for them, as an essay left as it is
            }
            catch (CampusVirtualProblemException e) when (IsHandIn(e))
            {
                last = true; // the reads took too long: as any last answers
            }
        }

        if (last && !overdue)
        {
            (answers, there) = LastAnswers(userId, record, request.Answers ?? [], Sequential(quiz));
            if (!finish && endsAt - time.GetUtcNow() is { } early && early > TimeSpan.Zero)
            {
                await Task.Delay(early, time, cancellationToken); // Moodle begins a grace period only once the time is up
            }
        }

        CampusVirtualQuizAttemptState? after;
        try
        {
            // With time left a question changed elsewhere is the student's to look at (409); at the end the rest goes in without it.
            (after, var sent) = await HandInAsync(open, quiz, attemptId, last ? HandInTries([.. answers.OrderBy(a => a.ReadAt)]) : [answers], finish,
                request.TimeUp, password, endsAt + QuizRules.LastAnswersTime, cancellationToken);
            Keep(time.GetUtcNow() > endsAt + QuizRules.LastAnswersTime ? [] : sent); // later Moodle ends the attempt without them
            for (var again = 0; after == CampusVirtualQuizAttemptState.InProgress; again++)
            {
                // Its clock is behind ours. The answers are in: only the end is missing.
                if (again == 3)
                {
                    throw TimeNotUp(endsAt);
                }

                await Task.Delay(TimeSpan.FromSeconds(2), time, cancellationToken);
                (after, _) = await HandInAsync(open, quiz, attemptId, [[]], finish, request.TimeUp, password, null, cancellationToken);
            }
        }
        catch (CampusVirtualProblemException e) when (last && Refusal(e) is CampusVirtualQuizRefusal.NotInProgress or CampusVirtualQuizRefusal.Overdue)
        {
            // Moodle ended it meanwhile, or began its grace period: that is the result.
            after = null;
            Keep([]);
        }

        LogAttempt(logger, (request.Confirm ? "finished" : "timed out") + (after is { } s ? " " + s.ToString().ToLowerInvariant() : ""), userId);
        return await ResultAsync(after ?? CampusVirtualQuizAttemptState.Finished, read: true);

        // Kept for a retry after a lost answer, and for another device, which find the attempt ended.
        void Keep(IReadOnlyList<LastAnswer> sent)
        {
            var taken = new Dictionary<int, TakenAnswer>(Taken());
            foreach (var slot in there.Union(sent.Select(s => s.Slot)))
            {
                var answer = request.Answers?.FirstOrDefault(a => a.Slot == slot);
                taken[slot] = new(answer is null ? null : Said(answer), TypedAt(userId, attemptId, answer?.TypedAt), sent.Any(s => s.Slot == slot && s.Files));
            }

            cache.Set(takenKey, taken, QuizCacheTime * 5);
        }

        IReadOnlyDictionary<int, TakenAnswer> Taken() =>
            cache.TryGetValue(takenKey, out Dictionary<int, TakenAnswer>? taken) && taken is not null ? taken : new Dictionary<int, TakenAnswer>();

        async Task<CampusVirtualQuizAttemptFinish> ResultAsync(CampusVirtualQuizAttemptState known, bool read = false)
        {
            var panel = await quizzes.QuizAsync(open, quiz, cancellationToken);
            var card = panel.Attempts.FirstOrDefault(a => a.Id == attemptId);
            var now = (read ? card?.State : null) ?? known;
            if (now is CampusVirtualQuizAttemptState.Finished or CampusVirtualQuizAttemptState.Abandoned)
            {
                await passwords.DropAsync(userId, attemptId, CancellationToken.None);
            }

            // By answer, not by question: another device's may be there. An answer isn't missing because its reply was: it was handed in, or
            // one given later was; it was saved before the end; or the review shows it.
            var taken = Taken();
            var missing = (request.Answers ?? []).Where(a => !(taken.TryGetValue(a.Slot, out var had)
                && (had.Answer == Said(a) || had.TypedAt >= TypedAt(userId, attemptId, a.TypedAt))) && !Saved(userId, attemptId, a)).ToList();
            if (missing.Count > 0 && now == CampusVirtualQuizAttemptState.Finished && card?.ReviewAvailable != false)
            {
                missing = await NotInReviewAsync(open, attemptId, missing, cancellationToken);
            }

            return new CampusVirtualQuizAttemptFinish(attemptId, now, panel,
                [.. missing.Select(a => a.Slot).Union(Waiting(userId, attemptId).Keys.Union(request.FilesKept ?? []).Where(s => taken.GetValueOrDefault(s)?.Files != true)).Order()]);
        }
    }

    /// <summary>Whether the API itself saved, before the hand-in, <paramref name="answer"/> as it is (and nothing it read since came after), or one that
    /// the student gave later, on another device: they replaced this one themselves.</summary>
    private bool Saved(Guid userId, long attemptId, CampusVirtualQuizAnswer answer) =>
        Own(userId, attemptId, answer.Slot) is { To: { } written, HandIn: false } save
        && (save.TypedAt >= TypedAt(userId, attemptId, answer.TypedAt)
            || (Known(userId, attemptId, answer.Slot) is { } known && QuizAnswers.Fields(known.Parsed, answer) is { Problem: null, Fields: { Count: > 0 } fields }
                && save.What == What(fields) && !(known.SavedAt > written + ClocksApart)));

    /// <summary>Those of <paramref name="answers"/> that the finished attempt's review doesn't show as given; all of them when it can't be read
    /// (api#256).</summary>
    private async Task<List<CampusVirtualQuizAnswer>> NotInReviewAsync(OpenConnection open, long attemptId, List<CampusVirtualQuizAnswer> answers,
        CancellationToken cancellationToken)
    {
        try
        {
            var review = await moodle.ReadAsync(open.Session, MoodleFunctions.QuizAttemptReview, Attempt(attemptId).Add("page", -1), cancellationToken);
            var questions = MoodleJson.Array(review, "questions").ToList();
            return [.. answers.Where(a => !questions.Any(q => MoodleJson.Number(q, "slot") == a.Slot
                && QuizAnswers.IsGiven(MoodleJson.String(q, "type") ?? "", MoodleJson.String(q, "html") ?? "", MoodleJson.String(q, "settings"), a)))];
        }
        catch (Exception e) when (e is MoodleErrorException or MoodleUnavailableException)
        {
            return answers;
        }
    }

    /// <summary>
    /// The hand-in, with the first of <paramref name="tries"/> that Moodle takes. It refuses all the answers when one question was submitted
    /// somewhere else since the API last read it, and doesn't say which; nothing changed then, and reading would end the attempt
    /// (<see cref="HandInTries"/>). After <paramref name="until"/> only a try with none is left.
    /// </summary>
    private async Task<(CampusVirtualQuizAttemptState? State, IReadOnlyList<LastAnswer> Taken)> HandInAsync(OpenConnection open, QuizRef quiz, long attemptId,
        IEnumerable<IReadOnlyList<LastAnswer>> tries, bool finish, bool timeUp, string? password, DateTimeOffset? until, CancellationToken cancellationToken)
    {
        Exception? refused = null;
        foreach (var some in tries)
        {
            if (refused is not null && some.Count > 0 && time.GetUtcNow() >= until)
            {
                continue;
            }

            try
            {
                var body = await SavingAsync(open, attemptId, some, () => ProcessAsync(open, quiz, attemptId, [.. some.SelectMany(a => a.Fields)], finish, timeUp,
                    password, cancellationToken, handIn: true), handIn: true);
                return (QuizRules.AttemptStateOf(MoodleJson.String(body, "state")), some);
            }
            catch (Exception e) when (some.Count > 0 && (e is MoodleErrorException { ErrorCode: "errorprocessingresponses" }
                || e is CampusVirtualProblemException { Problem.ProblemDetails.Type: "campus-virtual-quiz-changed" }))
            {
                refused = e;
                LogRefusedAnswers(logger, some.Count, open.Session.UserId);
            }
        }

        throw refused!;
    }

    /// <summary>The last answers as <see cref="HandInAsync"/> tries them: all; all but one (one group of them, when there are many); all but
    /// the ones read longest ago, since a change made elsewhere is newer than their read; none, so that the attempt ends all the same.
    /// <paramref name="answers"/>: the one read longest ago first.</summary>
    public static IEnumerable<IReadOnlyList<T>> HandInTries<T>(IReadOnlyList<T> answers)
    {
        const int Groups = 8;
        yield return answers;
        if (answers.Count == 0)
        {
            yield break;
        }

        var groups = answers.Chunk((answers.Count + Groups - 1) / Groups).ToList();
        for (var i = 0; i < groups.Count && groups.Count > 1; i++)
        {
            yield return [.. groups.Where((_, g) => g != i).SelectMany(g => g)];
        }

        for (var i = 2; i < groups.Count; i++)
        {
            yield return [.. groups.Skip(i).SelectMany(g => g)];
        }

        yield return [];
    }

    /// <summary>
    /// The fields to save an essay's attachments: <paramref name="draftItemId"/> holds the files it keeps and the new ones (the
    /// caller filled it), with <paramref name="text"/> (null: the essay's text as stored; <paramref name="typedAt"/>: when it was typed).
    /// Checked against a fresh read of the question (an essay taking attachments, not closed, the sequence check); the files against its
    /// rules by the caller (<see cref="EssayForAttachmentsAsync"/>). When the attempt can only be handed in by now, the files wait for that:
    /// 409 <c>campus-virtual-quiz-hand-in</c>, <c>filesKept</c>.
    /// </summary>
    public async Task<CampusVirtualQuizAttemptUpdate> SaveAttachmentsAsync(OpenConnection open, QuizRef quiz, long attemptId, int slot, int sequenceCheck,
        long draftItemId, string? text, DateTimeOffset? typedAt, CancellationToken cancellationToken)
    {
        var userId = open.Session.UserId;
        var password = await passwords.FindAsync(userId, attemptId, cancellationToken);
        var earlier = Waiting(userId, attemptId).GetValueOrDefault(slot);
        try
        {
            var reads = await ReadPagesOfAsync(open, quiz, attemptId, [slot], password, cancellationToken);
            var found = Question(reads, slot);
            CheckSequence(found, slot, sequenceCheck);
            var fields = EssayFields(found.Parsed, slot, text, draftItemId);
            await SavingAsync(open, attemptId, [new LastAnswer(slot, typedAt, fields, time.GetUtcNow())], () => WriteAsync(open, quiz, attemptId,
                MoodleFunctions.QuizSaveAttempt, Attempt(attemptId).AddData(fields).AddPassword(password), password, cancellationToken));
            Wait(userId, attemptId, new(Waiting(userId, attemptId).Where(w => w.Key != slot || w.Value != earlier))); // these are newer
            return await UpdateAsync(open, quiz, attemptId, reads.Select(r => r.Page), password, cancellationToken);
        }
        catch (CampusVirtualProblemException e) when (IsHandIn(e)
            && Known(userId, attemptId, slot) is { Parsed.Form: { } form } && form.SequenceCheck == sequenceCheck)
        {
            var endsAt = (DateTimeOffset)e.Problem.ProblemDetails.Extensions["endsAt"]!;
            Wait(userId, attemptId, new(Waiting(userId, attemptId)) { [slot] = new(draftItemId, text, sequenceCheck, endsAt) });
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuizHandIn(endsAt, filesKept: true));
        }
    }

    private static List<KeyValuePair<string, string>> EssayFields(ParsedQuizQuestion question, int slot, string? text, long draftItemId)
    {
        if (question.Input is not { Kind: CampusVirtualQuizInputKind.Essay, ReadOnly: false, Essay: { Attachments: not null } essay })
        {
            throw Refused(CampusVirtualQuizRefusal.QuestionClosed);
        }

        var (fields, problem) = QuizAnswers.Essay(question, question.Form!, essay, slot, text, draftItemId.ToString(CultureInfo.InvariantCulture));
        return problem is null ? [QuizAnswers.SequenceCheck(question.Form!), .. fields]
            : throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput([problem]));
    }

    private IReadOnlyDictionary<int, WaitingFiles> Waiting(Guid userId, long attemptId) =>
        cache.TryGetValue(FilesKey(userId, attemptId), out Dictionary<int, WaitingFiles>? files) && files is not null ? files : new Dictionary<int, WaitingFiles>();

    private void Wait(Guid userId, long attemptId, Dictionary<int, WaitingFiles> files)
    {
        if (files.Count > 0)
        {
            cache.Set(FilesKey(userId, attemptId), files, QuizCacheTime * 5);
        }
        else
        {
            cache.Remove(FilesKey(userId, attemptId));
        }
    }

    /// <summary>The essay at <paramref name="slot"/> for an attachments save, from a fresh read, or as last read when the attempt can only be
    /// handed in by now: refused unless it takes attachments and an answer now, and its sequence check is
    /// <paramref name="sequenceCheck"/>.</summary>
    public async Task<CampusVirtualQuizEssay> EssayForAttachmentsAsync(OpenConnection open, QuizRef quiz, long attemptId, int slot, int sequenceCheck,
        CancellationToken cancellationToken)
    {
        var password = await passwords.FindAsync(open.Session.UserId, attemptId, cancellationToken);
        ParsedQuizQuestion question;
        IReadOnlyList<CampusVirtualFileRef> attached;
        try
        {
            var found = Question(await ReadPagesOfAsync(open, quiz, attemptId, [slot], password, cancellationToken), slot);
            (question, attached) = (found.Parsed, Attached(open, quiz, found.Raw));
            await files.SaveAsync(cancellationToken);
        }
        catch (CampusVirtualProblemException e) when (IsHandIn(e)
            && Known(open.Session.UserId, attemptId, slot) is not null)
        {
            var known = Known(open.Session.UserId, attemptId, slot)!;
            (question, attached) = (known.Parsed, known.Files);
        }

        if (question.Form?.SequenceCheck != sequenceCheck)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuizChanged([slot]));
        }

        return question.Input is { Kind: CampusVirtualQuizInputKind.Essay, ReadOnly: false, Essay: { Attachments: not null } essay }
            ? essay with { Files = attached }
            : throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput(
                [new CampusVirtualInputProblem(CampusVirtualInputProblemKind.NoAttachments, Slot: slot)]));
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
    private async Task<JsonElement> AttemptRecordAsync(OpenConnection open, QuizRef quiz, long attemptId, CancellationToken cancellationToken)
    {
        var record = (await AttemptsAsync(open, quiz, cancellationToken)).Cast<JsonElement?>().FirstOrDefault(a => MoodleJson.Number(a!.Value, "id") == attemptId)
            ?? throw new CampusVirtualNotFoundException();
        KeepAttempt(open, quiz, record);
        return record;
    }

    /// <summary>Keeps when Moodle ends <paramref name="attempt"/>, as this read says it (a teacher may give more time: files that waited for the
    /// earlier end don't any more, since the student goes on from what Campus Virtual has).</summary>
    private KnownAttempt KeepAttempt(OpenConnection open, QuizRef quiz, JsonElement attempt)
    {
        var (userId, attemptId) = (open.Session.UserId, MoodleJson.Number(attempt, "id") ?? 0);
        var state = QuizRules.AttemptStateOf(MoodleJson.String(attempt, "state"));
        var known = new KnownAttempt(state == CampusVirtualQuizAttemptState.Overdue, MoodleJson.Time(attempt, "timestart"), QuizRules.DeadlineOf(quiz.Settings, attempt));
        if (state == CampusVirtualQuizAttemptState.InProgress && Waiting(userId, attemptId) is { Count: > 0 } waiting
            && waiting.Values.Any(w => !(known.EndsAt <= w.EndsAt)))
        {
            Wait(userId, attemptId, new(waiting.Where(w => known.EndsAt <= w.Value.EndsAt)));
        }

        return cache.Set(AttemptKey(userId, attemptId), known, KnownQuestionTime);
    }

    /// <summary>
    /// A call that looks at the attempt, sent only if it reaches Moodle <paramref name="margin"/> before the attempt's end, turn included. Later
    /// it would end the attempt without its last answers: 409 <c>campus-virtual-quiz-hand-in</c>, and nothing is sent, until the attempt was handed in or
    /// has ended by itself (<see cref="QuizRules.IsEnding"/>). Before saying so the student's list of attempts is read again, which ends none:
    /// the time may have been extended.
    /// </summary>
    private async Task<JsonElement> BeforeEndAsync(OpenConnection open, QuizRef quiz, long attemptId, TimeSpan margin,
        Func<MoodleSession, Task<JsonElement>> call, CancellationToken cancellationToken)
    {
        if (!cache.TryGetValue(AttemptKey(open.Session.UserId, attemptId), out KnownAttempt? known) || known is null || time.GetUtcNow() >= known.EndsAt - margin)
        {
            known = KeepAttempt(open, quiz, await AttemptRecordAsync(open, quiz, attemptId, cancellationToken));
        }

        if (known.EndsAt is { } end && QuizRules.IsEnding(end, known.Overdue, time.GetUtcNow(), margin))
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuizHandIn(end));
        }

        try
        {
            return await call(time.GetUtcNow() < known.EndsAt ? open.Session with { NotAfter = known.EndsAt - margin } : open.Session);
        }
        catch (MoodleTooLateException)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuizHandIn(known.EndsAt!.Value));
        }
    }

    /// <summary>A page read again after a write. When that would come too near the attempt's end, the write was made all the same: 502
    /// <c>campus-virtual-written</c>.</summary>
    private async Task<PageRead> ReadBackAsync(OpenConnection open, QuizRef quiz, long attemptId, int page, string? password, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadPageAsync(open, quiz, attemptId, page, password, false, cancellationToken, QuizRules.ReadBackMargin);
        }
        catch (CampusVirtualProblemException e) when (IsHandIn(e) && open.Session.Writing.Made)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.Written());
        }
    }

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
        CancellationToken cancellationToken, TimeSpan? margin = null)
    {
        JsonElement body;
        try
        {
            body = await BeforeEndAsync(open, quiz, attemptId, margin ?? QuizRules.EndingMargin, session => moodle.ReadAsync(session, MoodleFunctions.QuizAttemptData,
                Attempt(attemptId).Add("page", page).AddPassword(password), cancellationToken), cancellationToken);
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

        KeepAttempt(open, quiz, attempt);
        var readAt = time.GetUtcNow();
        var questions = MoodleJson.Array(body, "questions").Select(q => new ReadQuestion(q, QuizQuestionHtml.Parse(MoodleJson.String(q, "type") ?? "",
            MoodleJson.String(q, "html") ?? "", MoodleJson.String(q, "settings"),
            html => files.CleanHtml(open.Session.UserId, quiz.CourseId, html, keepGaps: true)), MoodleJson.Time(q, "lastactiontime"))).ToList();
        foreach (var (raw, parsed, savedAt) in questions)
        {
            // Without the texts, which its last answer doesn't need.
            cache.Set(KnownKey(open.Session.UserId, attemptId, (int)(MoodleJson.Number(raw, "slot") ?? 0)),
                new KnownQuestion(parsed with { Html = "", FeedbackHtml = null, RightAnswerHtml = null }, savedAt, Answered(raw),
                    MoodleJson.Bool(raw, "blockedbyprevious") == true, parsed.Input?.Essay is null ? [] : Attached(open, quiz, raw), readAt), KnownQuestionTime);
        }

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

        var record = await AttemptRecordAsync(open, quiz, attemptId, cancellationToken);
        var layout = QuizLayout.Pages(MoodleJson.String(record, "layout"));
        cache.Set(key, layout, TimeSpan.FromHours(1));
        return layout;
    }

    private static ReadQuestion Question(IReadOnlyList<PageRead> reads, int slot) =>
        reads.SelectMany(r => r.Questions).FirstOrDefault(q => MoodleJson.Number(q.Raw, "slot") == slot) ?? throw new CampusVirtualNotFoundException();

    private KnownQuestion? Known(Guid userId, long attemptId, int slot) =>
        cache.TryGetValue(KnownKey(userId, attemptId, slot), out KnownQuestion? known) ? known : null;

    /// <summary>
    /// The last answers once the attempt can only be handed in, from each question as the API last read it (at the answer's own
    /// read, or a save since): no read now, which would end the attempt before they arrive. Files that arrived too late to be saved by
    /// themselves go with them. Left out, so that the attempt ends whatever they are: an answer to a question answered later
    /// elsewhere, closed, not on a sequential attempt's current page, one that doesn't fit, or one of a question the API hasn't read
    /// (it restarted meanwhile). <c>There</c>: those that the API has already saved as they are.
    /// </summary>
    private (IReadOnlyList<LastAnswer> Answers, IReadOnlyList<int> There) LastAnswers(Guid userId, JsonElement record, IReadOnlyList<CampusVirtualQuizAnswer> answers,
        bool sequential)
    {
        var attemptId = MoodleJson.Number(record, "id") ?? 0;
        var layout = QuizLayout.Pages(MoodleJson.String(record, "layout"));
        var given = answers.DistinctBy(a => a.Slot).Take(MaxAnswers).ToDictionary(a => a.Slot);
        var waiting = Waiting(userId, attemptId);
        var (last, there) = (new List<LastAnswer>(), new List<int>());
        foreach (var slot in given.Keys.Union(waiting.Keys))
        {
            if (Known(userId, attemptId, slot) is not { Blocked: false, Parsed: { Input.ReadOnly: false, Form: { } form } question } known
                || (sequential && QuizLayout.PageOf(layout, slot) != MoodleJson.Number(record, "currentpage")))
            {
                continue;
            }

            var answer = given.GetValueOrDefault(slot);
            var files = waiting.GetValueOrDefault(slot);
            var fields = new List<KeyValuePair<string, string>>();
            var waits = false;
            if (answer is not null && !Changed(userId, attemptId, question, known.SavedAt, known.Answered, answer))
            {
                var (own, problem) = QuizAnswers.Fields(question, answer);
                fields.AddRange(problem is null ? own : []);
            }

            if (files is not null && files.SequenceCheck == form.SequenceCheck && question.Input.Essay is { } essay)
            {
                // The text as answered last, else as it came with the files.
                var (own, problem) = QuizAnswers.Essay(question, form, essay, slot, fields.Count > 0 ? answer!.Text : files.Text,
                    files.DraftItemId.ToString(CultureInfo.InvariantCulture));
                (fields, waits) = problem is null ? ([.. own], true) : (fields, false);
            }

            if (fields.Count == 0)
            {
                continue;
            }

            fields.Insert(0, QuizAnswers.SequenceCheck(form));
            if (files is null && Own(userId, attemptId, slot) is { To: { } written } save && save.What == What(fields) && !(known.SavedAt > written + ClocksApart))
            {
                there.Add(slot);
            }
            else
            {
                last.Add(new LastAnswer(slot, answer?.TypedAt, fields, known.ReadAt, waits));
            }
        }

        return (last, there);
    }

    /// <summary>
    /// Whether a question was answered elsewhere since <paramref name="answer"/>. With its <c>typedAt</c>: after the student gave this answer,
    /// the last one given counts, whichever came first. Else since its read: its sequence check moved on, or its <c>savedAt</c> did.
    /// Without one the question had never been saved then. A time alone doesn't tell (Moodle gives an untouched question one when its
    /// page is first shown), an answer does.
    /// </summary>
    private bool Changed(Guid userId, long attemptId, ParsedQuizQuestion question, DateTimeOffset? savedAt, bool answered, CampusVirtualQuizAnswer answer) =>
        question.Form is not { } form
        || (TypedAt(userId, attemptId, answer.TypedAt) is { } typed ? answered && GivenAt(userId, attemptId, answer.Slot, savedAt) > typed
            : form.SequenceCheck != answer.SequenceCheck || (answer.SavedAt is { } seen ? savedAt > seen : answered && savedAt is not null));

    /// <summary>When the student gave an answer, as the client says it on the API's clock. A client can be wrong about that clock: a time still to
    /// come is now (it would win over every later answer), and one from before the attempt says nothing (null).</summary>
    private DateTimeOffset? TypedAt(Guid userId, long attemptId, DateTimeOffset? said)
    {
        var now = time.GetUtcNow();
        return said > now ? now : cache.TryGetValue(AttemptKey(userId, attemptId), out KnownAttempt? attempt) && said < attempt?.StartedAt ? null : said;
    }

    private OwnSave? Own(Guid userId, long attemptId, int slot) => cache.TryGetValue(OwnKey(userId, attemptId, slot), out OwnSave? own) ? own : null;

    /// <summary>When the student gave the answer that Moodle has since <paramref name="savedAt"/>: as the client said it, when the API saved it;
    /// else that time itself (it was answered on Campus Virtual).</summary>
    private DateTimeOffset? GivenAt(Guid userId, long attemptId, int slot, DateTimeOffset? savedAt) =>
        Own(userId, attemptId, slot) is { TypedAt: { } typed } own && savedAt >= own.From - ClocksApart
            && savedAt <= (own.To ?? own.From + UnansweredWrite) + ClocksApart ? typed : savedAt;

    /// <summary>What an answer says, without what changes from one read to the next: the sequence check and an essay's draft areas.</summary>
    private static string What(IEnumerable<KeyValuePair<string, string>> fields) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join('\0', fields.Where(f => !f.Key.EndsWith("_:sequencecheck", StringComparison.Ordinal) && !f.Key.EndsWith(":itemid", StringComparison.Ordinal)
                && !f.Key.EndsWith("_attachments", StringComparison.Ordinal)).Select(f => f.Key + "\0" + f.Value)))));

    /// <summary>A write of answers, remembered as the API's own (<see cref="GivenAt"/>), also when no answer comes; not when it is refused.</summary>
    private async Task<JsonElement> SavingAsync(OpenConnection open, long attemptId, IReadOnlyList<LastAnswer> saves, Func<Task<JsonElement>> write,
        bool handIn = false)
    {
        var userId = open.Session.UserId;
        var from = time.GetUtcNow();
        var before = saves.Select(s => Own(userId, attemptId, s.Slot)).ToList();
        void Keep(DateTimeOffset? to)
        {
            foreach (var save in saves)
            {
                cache.Set(OwnKey(userId, attemptId, save.Slot), new OwnSave(TypedAt(userId, attemptId, save.TypedAt), from, to, What(save.Fields), handIn), KnownQuestionTime);
            }
        }

        Keep(null);
        try
        {
            var body = await write();
            Keep(time.GetUtcNow());
            return body;
        }
        catch (Exception e) when (e is not MoodleUnavailableException and not OperationCanceledException)
        {
            for (var i = 0; i < saves.Count; i++)
            {
                if (before[i] is { } earlier)
                {
                    cache.Set(OwnKey(userId, attemptId, saves[i].Slot), earlier, KnownQuestionTime);
                }
                else
                {
                    cache.Remove(OwnKey(userId, attemptId, saves[i].Slot));
                }
            }

            throw;
        }
    }

    /// <summary>A write that carries no answer's <c>savedAt</c> (Try again, an essay's files): the question's sequence check
    /// against the fresh read.</summary>
    private static void CheckSequence(ReadQuestion question, int slot, int sequenceCheck)
    {
        if (question.Parsed.Form?.SequenceCheck != sequenceCheck)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuizChanged([slot]));
        }
    }

    /// <summary>Each answer against the fresh read (<see cref="Changed"/>): any question answered elsewhere since is 409
    /// <c>campus-virtual-quiz-changed</c>.</summary>
    private void CheckSequence(OpenConnection open, long attemptId, IEnumerable<(ReadQuestion Question, CampusVirtualQuizAnswer Answer)> pairs)
    {
        var changed = pairs.Where(p => Changed(open.Session.UserId, attemptId, p.Question.Parsed, p.Question.SavedAt, Answered(p.Question.Raw), p.Answer))
            .Select(p => p.Answer.Slot).Order().ToList();
        if (changed.Count > 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.QuizChanged(changed));
        }
    }

    /// <summary>The fields for <paramref name="answers"/> (each with its question's sequence check), after checking every one
    /// against its question in <paramref name="reads"/>: changed since (409), closed (409), or not fitting it (400, every
    /// problem at once). <paramref name="includeSeen"/>: a sequential page's descriptions marked seen too.</summary>
    private AnswerFields Data(OpenConnection open, long attemptId, IReadOnlyList<PageRead> reads, IReadOnlyList<CampusVirtualQuizAnswer> answers,
        bool includeSeen)
    {
        var pairs = answers.Select(a => (Question: Question(reads, a.Slot), Answer: a)).ToList();
        CheckSequence(open, attemptId, pairs);
        var closed = pairs.Where(p => (p.Question.Parsed.Input is not { ReadOnly: false } && p.Question.Parsed.Input?.Kind != CampusVirtualQuizInputKind.None)
                || MoodleJson.Bool(p.Question.Raw, "blockedbyprevious") == true)
            .Select(p => p.Answer.Slot).ToList();
        if (closed.Count > 0)
        {
            throw Refused(CampusVirtualQuizRefusal.QuestionClosed);
        }

        var saves = new List<LastAnswer>();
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
                saves.Add(new LastAnswer(answer.Slot, answer.TypedAt, [QuizAnswers.SequenceCheck(question.Parsed.Form!), .. fields], time.GetUtcNow()));
            }
        }

        if (problems.Count > 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput(problems));
        }

        var data = saves.SelectMany(s => s.Fields).ToList();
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

        return new AnswerFields(data, saves);
    }

    /// <summary>A write of the attempt, Moodle's refusal translated as a read's.</summary>
    private async Task<JsonElement> WriteAsync(OpenConnection open, QuizRef quiz, long attemptId, string function, MoodleParams parameters, string? password,
        CancellationToken cancellationToken)
    {
        try
        {
            return await BeforeEndAsync(open, quiz, attemptId, QuizRules.EndingMargin, session => moodle.WriteAsync(session, function, parameters, cancellationToken),
                cancellationToken);
        }
        catch (MoodleErrorException e)
        {
            throw await TranslateAsync(open, attemptId, e, password, givenNow: false);
        }
    }

    /// <summary><c>mod_quiz_process_attempt</c> with the answers' fields: its answer (the attempt's new state). <paramref name="handIn"/>: the
    /// one call that may come at the attempt's end and after it (Moodle takes the answers before it looks at the time).</summary>
    private async Task<JsonElement> ProcessAsync(OpenConnection open, QuizRef quiz, long attemptId, IReadOnlyList<KeyValuePair<string, string>> data, bool finish,
        bool timeUp, string? password, CancellationToken cancellationToken, bool handIn = false)
    {
        try
        {
            Task<JsonElement> Send(MoodleSession session) => moodle.WriteAsync(session, MoodleFunctions.QuizProcessAttempt, Attempt(attemptId)
                .Add("finishattempt", finish).Add("timeup", timeUp).AddData(data).AddPassword(password), cancellationToken);
            return handIn ? await Send(open.Session) : await BeforeEndAsync(open, quiz, attemptId, QuizRules.EndingMargin, Send, cancellationToken);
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

    private static CampusVirtualProblemException TimeNotUp(DateTimeOffset? endsAt)
    {
        var problem = CampusVirtualProblems.QuizNotAllowed(CampusVirtualQuizRefusal.TimeNotUp);
        problem.ProblemDetails.Extensions["endsAt"] = endsAt;
        return new CampusVirtualProblemException(problem);
    }

    private static bool IsHandIn(CampusVirtualProblemException e) => e.Problem.ProblemDetails.Type == "campus-virtual-quiz-hand-in";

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
            reads.Add(await ReadBackAsync(open, quiz, attemptId, page, password, cancellationToken));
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
            // Only a grace period makes an attempt overdue, whether or not Moodle still says the quiz's rule.
            QuizRules.OverdueOf(MoodleJson.String(quiz.Settings, "overduehandling")) ?? (state == CampusVirtualQuizAttemptState.Overdue ? CampusVirtualQuizOverdue.GracePeriod : null),
            MoodleJson.String(quiz.Settings, "navmethod") == "sequential",
            pages.Count, (int)(MoodleJson.Number(attempt, "currentpage") ?? 0), time.GetUtcNow());
    }

    /// <summary>A question as clients get it; an essay's attachments registered for the file proxy.</summary>
    private CampusVirtualQuizQuestion Model(OpenConnection open, QuizRef quiz, ReadQuestion question)
    {
        var (raw, parsed, savedAt) = question;
        var input = parsed.Input;
        if (input?.Essay is { } essay)
        {
            input = input with { Essay = essay with { Files = Attached(open, quiz, raw) } };
        }

        return new CampusVirtualQuizQuestion((int)(MoodleJson.Number(raw, "slot") ?? 0), MoodleJson.String(raw, "questionnumber"),
            MoodleJson.String(raw, "type") ?? "", (int)(MoodleJson.Number(raw, "page") ?? 0), StateOf(raw), MoodleJson.Real(raw, "mark"),
            MoodleJson.Real(raw, "maxmark"), MoodleJson.Bool(raw, "flagged") == true, parsed.Form?.SequenceCheck ?? (int)(MoodleJson.Number(raw, "sequencecheck") ?? 0),
            savedAt, MoodleJson.Bool(raw, "blockedbyprevious") == true, parsed.Html,
            MoodleJson.Bool(raw, "blockedbyprevious") == true ? null : input, parsed.ValidationError, parsed.FeedbackHtml, parsed.RightAnswerHtml,
            parsed.Form?.CanCheck == true, parsed.Form?.CanTryAgain == true, parsed.TriesLeft);
    }

    /// <summary>An essay's attachments, registered for the file proxy.</summary>
    private List<CampusVirtualFileRef> Attached(OpenConnection open, QuizRef quiz, JsonElement question) =>
        [.. MoodleJson.Array(question, "responsefileareas").Where(a => MoodleJson.String(a, "area") == "attachments")
            .SelectMany(a => MoodleJson.Array(a, "files"))
            .Select(f => MoodleJson.String(f, "fileurl") is { } url
                ? files.Register(open.Session.UserId, quiz.CourseId, url, MoodleJson.String(f, "filename"), MoodleJson.String(f, "mimetype"),
                    MoodleJson.Number(f, "filesize"), MoodleJson.Time(f, "timemodified"))
                : null)
            .OfType<CampusVirtualFileRef>()];

    /// <summary>Whether Moodle has an answer to the question.</summary>
    private static bool Answered(JsonElement question) =>
        StateOf(question) is not (CampusVirtualQuestionState.NotAnswered or CampusVirtualQuestionState.Info);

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

    [LoggerMessage(EventId = 881, Level = LogLevel.Warning, Message = "Campus Virtual refused {Count} last answers of a quiz attempt together, trying fewer, for {UserId}")]
    private static partial void LogRefusedAnswers(ILogger logger, int count, Guid userId);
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
