using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A quiz found by its course module: its course and its settings as Moodle lists them.</summary>
public sealed record QuizRef(long Cmid, long Id, long CourseId, JsonElement Settings);

/// <summary>
/// Quizzes through the API (CampusPulse-ro/api#86, UX spec 06): the quiz panel's data and a finished attempt's review. Reads
/// only; the in-app attempt is <see cref="CampusVirtualQuizAttempts"/>. Nothing here views an attempt (no <c>*_view_*</c>
/// function, so no view is logged and no completion changes). Where an attempt is taken follows the teacher's settings: the
/// secure window and Safe Exam Browser keep it on Campus Virtual (Sebastian's decision, 2026-12-07).
/// </summary>
public sealed class CampusVirtualQuizzes(MoodleClient moodle, CampusVirtualFiles files, TimeProvider time, IOptions<CampusVirtualOptions> options,
    CampusPulseDbContext db, IOptions<CampusVirtualQuizPolicy> policy, IMemoryCache cache)
{
    /// <summary>How long a quiz's rules are kept after the last read that said them.</summary>
    private static readonly TimeSpan RulesKeptFor = TimeSpan.FromDays(7);

    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.Ordinal)
    {
        "invalidrecord", "invalidcoursemodule", "invalidparameter", "requireloginerror", "nopermissions", "errorcoursecontextnotvalid",
        "invalidrecordunknown",
    };

    private string Site => options.Value.BaseUrl.TrimEnd('/');

    /// <summary>The quiz at <paramref name="cmid"/>, or 404 (another kind of activity, hidden, or not the student's).</summary>
    public async Task<QuizRef> FindAsync(OpenConnection open, long cmid, CancellationToken cancellationToken)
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

        if (cm is not { } module || MoodleJson.String(module, "modname") != "quiz" || MoodleJson.Number(module, "course") is not { } courseId)
        {
            throw new CampusVirtualNotFoundException();
        }

        var quizzes = await moodle.ReadAsync(open.Session, MoodleFunctions.QuizzesByCourses, new MoodleParams().AddList("courseids", [courseId]),
            cancellationToken);
        var settings = MoodleJson.Array(quizzes, "quizzes").FirstOrDefault(q => MoodleJson.Number(q, "coursemodule") == cmid);
        return settings.ValueKind == JsonValueKind.Object && MoodleJson.Number(settings, "id") is { } id
            ? new QuizRef(cmid, id, courseId, WithRules(cmid, settings))
            : throw new CampusVirtualNotFoundException();
    }

    /// <summary>
    /// A quiz's settings with the rules it had before it closed (CampusPulse-ro/api#277). Moodle stops saying them once a student has no access any more: at
    /// the closing, or in a quiz with a grace period when that is over. An attempt can still be handed in for a moment then, and what its end
    /// means is in them. They are the same for every student (an override changes times, attempts and the password only), so any student's
    /// read before the closing is kept, in memory: after a restart of the API they are not known, as Moodle has them.
    /// </summary>
    private JsonElement WithRules(long cmid, JsonElement settings)
    {
        string[] names = ["overduehandling", "graceperiod", "navmethod"];
        var key = ("campus-virtual quiz rules", cmid);
        if (MoodleJson.String(settings, names[0]) is not null)
        {
            cache.Set(key, names.Where(n => settings.TryGetProperty(n, out _)).ToDictionary(n => n, n => settings.GetProperty(n).Clone()), RulesKeptFor);
            return settings;
        }

        // Before it opens they are hidden too, and may still change.
        if (MoodleJson.Time(settings, "timeopen") > time.GetUtcNow() || !cache.TryGetValue(key, out Dictionary<string, JsonElement>? kept) || kept is null)
        {
            return settings;
        }

        var whole = JsonObject.Create(settings)!;
        foreach (var (name, value) in kept)
        {
            whole[name] = JsonValue.Create(value);
        }

        return JsonSerializer.SerializeToElement(whole);
    }

    private static MoodleParams Quiz(QuizRef quiz) => new MoodleParams().Add("quizid", quiz.Id);

    /// <summary>The question types the quiz uses.</summary>
    public async Task<IReadOnlyList<string>> QuestionTypesAsync(OpenConnection open, QuizRef quiz, CancellationToken cancellationToken) =>
        [.. MoodleJson.Array(await moodle.ReadAsync(open.Session, MoodleFunctions.QuizRequiredQtypes, Quiz(quiz), cancellationToken), "questiontypes")
            .Select(t => t.GetString()).OfType<string>()];

    public async Task<CampusVirtualQuiz> QuizAsync(OpenConnection open, QuizRef quiz, CancellationToken cancellationToken)
    {
        var session = open.Session;
        var settings = quiz.Settings;
        var now = time.GetUtcNow();
        var opens = MoodleJson.Time(settings, "timeopen");
        var closes = MoodleJson.Time(settings, "timeclose");
        var state = QuizRules.StateOf(opens, closes, now);

        var access = await moodle.ReadAsync(session, MoodleFunctions.QuizAccessInformation, Quiz(quiz), cancellationToken);
        var active = MoodleJson.Array(access, "activerulenames").Select(r => r.GetString()).OfType<string>().ToList();
        var rules = QuizRules.Rules(settings, active);
        var raw = await moodle.ReadAsync(session, MoodleFunctions.QuizUserAttempts, Quiz(quiz).Add("userid", open.Row.MoodleUserId)
            .Add("status", "all").Add("includepreviews", false), cancellationToken);
        var prevent = MoodleJson.Array(access, "preventaccessreasons")
            .Concat(MoodleJson.Array(await NewAttemptAsync(open, quiz, raw, cancellationToken), "preventnewattemptreasons"))
            .Select(r => MoodleText.Plain(r.GetString() ?? "")).Where(r => r.Length > 0).Distinct().ToList();
        var canStart = MoodleJson.Bool(access, "canattempt") == true && prevent.Count == 0;

        var (reason, unsupported) = QuizRules.AttemptMode(rules, active, await QuestionTypesAsync(open, quiz, cancellationToken), policy.Value);

        var maxGrade = MoodleJson.Real(settings, "grade");
        var sumGrades = MoodleJson.Real(settings, "sumgrades");
        var canReview = MoodleJson.Bool(access, "canreviewmyattempts") == true;
        var reviewBits = (int?)MoodleJson.Number(settings, "reviewattempt");
        var attempts = MoodleJson.Array(raw, "attempts").Select(a =>
        {
            if (MoodleJson.Number(a, "id") is not { } id || QuizRules.AttemptStateOf(MoodleJson.String(a, "state")) is not { } attemptState)
            {
                return null;
            }

            var ends = QuizRules.DeadlineOf(settings, a);
            var finished = attemptState is CampusVirtualQuizAttemptState.Finished ? MoodleJson.Time(a, "timefinish") : null;
            var (reviewNow, reviewOpens) = QuizRules.Review(reviewBits, canReview, finished, closes, now);
            return new CampusVirtualQuizAttempt(id, (int)(MoodleJson.Number(a, "attempt") ?? 0), attemptState, MoodleJson.Time(a, "timestart"), finished,
                Scaled(MoodleJson.Real(a, "sumgrades"), sumGrades, maxGrade), reviewNow, reviewOpens, ends,
                ends is { } end && QuizRules.IsEnding(end, attemptState == CampusVirtualQuizAttemptState.Overdue, time.GetUtcNow(), QuizRules.EndingMargin));
        }).OfType<CampusVirtualQuizAttempt>().OrderBy(a => a.Number).ToList();

        var best = await moodle.ReadAsync(session, MoodleFunctions.QuizBestGrade, Quiz(quiz).Add("userid", open.Row.MoodleUserId), cancellationToken);
        var bestGrade = MoodleJson.Bool(best, "hasgrade") == true ? MoodleJson.Real(best, "grade") : null;
        string? feedback = null;
        if (bestGrade is { } grade && MoodleJson.Number(settings, "hasfeedback") is null or > 0)
        {
            var answer = await moodle.ReadAsync(session, MoodleFunctions.QuizFeedbackForGrade,
                Quiz(quiz).Add("grade", grade.ToString(CultureInfo.InvariantCulture)), cancellationToken);
            feedback = MoodleJson.String(answer, "feedbacktext") is { } text ? files.CleanHtml(session.UserId, quiz.CourseId, text) : null;
        }

        var intro = files.CleanHtml(session.UserId, quiz.CourseId, MoodleJson.String(settings, "intro"));
        await files.SaveAsync(cancellationToken);
        var watched = await db.CampusVirtualWatches.AsNoTracking().AnyAsync(w => w.UserId == session.UserId && w.Kind == CampusVirtualWatchKind.QuizOpens
            && w.Cmid == quiz.Cmid && w.Asked, cancellationToken);
        return new CampusVirtualQuiz(quiz.Cmid, quiz.Id, quiz.CourseId, MoodleText.Formatted(MoodleJson.String(settings, "name") ?? ""), intro, opens, closes,
            state, maxGrade, rules, reason is null ? CampusVirtualQuizAttemptMode.InApp : CampusVirtualQuizAttemptMode.CampusVirtual, reason, unsupported,
            canStart, prevent, [.. MoodleJson.Array(access, "accessrules").Select(r => MoodleText.Plain(r.GetString() ?? "")).Where(r => r.Length > 0)],
            attempts, bestGrade, string.IsNullOrEmpty(feedback) ? null : feedback, $"{Site}/mod/quiz/view.php?id={quiz.Cmid}",
            QuizRules.RestrictionsOf(rules, reason, policy.Value), watched);
    }

    /// <summary>What Moodle says of starting another attempt. That call looks at the open attempt's time too, and would end it: it isn't made
    /// while one waits for its hand-in (<see cref="QuizRules.IsEnding"/>), when no other could start anyway.</summary>
    private async Task<JsonElement> NewAttemptAsync(OpenConnection open, QuizRef quiz, JsonElement attempts, CancellationToken cancellationToken)
    {
        var deadlines = MoodleJson.Array(attempts, "attempts")
            .Select(a => (Ends: QuizRules.DeadlineOf(quiz.Settings, a), Overdue: QuizRules.AttemptStateOf(MoodleJson.String(a, "state")) == CampusVirtualQuizAttemptState.Overdue))
            .Where(a => a.Ends is not null).ToList();
        var now = time.GetUtcNow();
        if (deadlines.Any(a => QuizRules.IsEnding(a.Ends!.Value, a.Overdue, now, QuizRules.EndingMargin)))
        {
            return default;
        }

        try
        {
            return await moodle.ReadAsync(open.Session with { NotAfter = deadlines.Where(a => a.Ends > now).Min(a => a.Ends) - QuizRules.EndingMargin },
                MoodleFunctions.QuizAttemptAccessInformation, Quiz(quiz), cancellationToken);
        }
        catch (MoodleTooLateException)
        {
            return default;
        }
    }

    private static double? Scaled(double? sum, double? quizSum, double? maxGrade) =>
        sum is { } s && quizSum is > 0 && maxGrade is { } max ? Math.Round(s / quizSum.Value * max, 2) : null;

    /// <summary>A finished attempt's review (404 for an attempt that isn't this quiz's; 409 <c>campus-virtual-not-allowed</c>
    /// when the review isn't open).</summary>
    public async Task<CampusVirtualQuizReview?> ReviewAsync(OpenConnection open, QuizRef quiz, long attemptId, CancellationToken cancellationToken)
    {
        var session = open.Session;
        JsonElement body;
        try
        {
            body = await moodle.ReadAsync(session, MoodleFunctions.QuizAttemptReview, new MoodleParams().Add("attemptid", attemptId).Add("page", -1),
                cancellationToken);
        }
        catch (MoodleErrorException e) when (e.ErrorCode is "noreview" or "noreviewattempt" or "noreviewuntil" or "attemptclosed")
        {
            return null;
        }
        catch (MoodleErrorException e) when (NotFoundCodes.Contains(e.ErrorCode) || e.ErrorCode is "notyourattempt" or "invalidattemptid")
        {
            throw new CampusVirtualNotFoundException();
        }

        if (MoodleJson.Object(body, "attempt") is not { } attempt || MoodleJson.Number(attempt, "quiz") != quiz.Id)
        {
            throw new CampusVirtualNotFoundException();
        }

        var maxGrade = MoodleJson.Real(quiz.Settings, "grade");
        var questions = new List<CampusVirtualQuizReviewQuestion>();
        foreach (var q in MoodleJson.Array(body, "questions"))
        {
            var type = MoodleJson.String(q, "type") ?? "";
            var (text, response, feedback, rightAnswer) = QuizReviewHtml.Parse(type, MoodleJson.String(q, "html") ?? "",
                html => files.CleanHtml(session.UserId, quiz.CourseId, html, keepControls: true));
            var attachments = MoodleJson.Array(q, "responsefileareas").SelectMany(area => MoodleJson.Array(area, "files"))
                .Select(f => MoodleJson.String(f, "fileurl") is { } url
                    ? files.Register(session.UserId, quiz.CourseId, url, MoodleJson.String(f, "filename"), MoodleJson.String(f, "mimetype"),
                        MoodleJson.Number(f, "filesize"), MoodleJson.Time(f, "timemodified"))
                    : null)
                .OfType<CampusVirtualFileRef>().ToList();
            var number = MoodleJson.String(q, "questionnumber") ?? (MoodleJson.Number(q, "number") is { } n ? n.ToString(CultureInfo.InvariantCulture) : null);
            questions.Add(new CampusVirtualQuizReviewQuestion((int)(MoodleJson.Number(q, "slot") ?? 0), number, type, (int)(MoodleJson.Number(q, "page") ?? 0),
                QuizRules.QuestionStateOf(MoodleJson.String(q, "state")), MoodleJson.Real(q, "mark"), MoodleJson.Real(q, "maxmark") ?? 0,
                MoodleJson.Bool(q, "flagged") == true, text, response, feedback, rightAnswer, attachments));
        }

        await files.SaveAsync(cancellationToken);
        // Moodle gives the attempt's grade unrounded (1.2173913…): as the quiz shows it, to its decimal points.
        var decimals = (int)Math.Clamp(MoodleJson.Number(quiz.Settings, "decimalpoints") ?? 2, 0, 5);
        var grade = MoodleJson.Real(body, "grade") is { } raw ? Math.Round(raw, decimals)
            : Scaled(MoodleJson.Real(attempt, "sumgrades"), MoodleJson.Real(quiz.Settings, "sumgrades"), maxGrade);
        return new CampusVirtualQuizReview(quiz.Cmid, attemptId, (int)(MoodleJson.Number(attempt, "attempt") ?? 0), MoodleJson.Time(attempt, "timestart"),
            MoodleJson.Time(attempt, "timefinish"), grade, maxGrade, [.. questions.OrderBy(q => q.Slot)]);
    }
}
