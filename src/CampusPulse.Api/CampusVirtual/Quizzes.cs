using System.Globalization;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace CampusPulse.Api.CampusVirtual;

public enum CampusVirtualQuizState
{
    NotOpen,
    Open,
    Closed,
}

/// <summary>Where an attempt is taken: in the app, or on Campus Virtual (<see cref="CampusVirtualQuizAttemptReason"/>).</summary>
public enum CampusVirtualQuizAttemptMode
{
    InApp,
    CampusVirtual,
}

/// <summary>Why an attempt opens on Campus Virtual: the teacher's secure window (only when
/// <see cref="CampusVirtualQuizPolicy.SecureWindowQuizzes"/> keeps those there) or Safe Exam Browser, a question type the app
/// can't show (<see cref="UnsupportedTypes"/>), or a setting the app doesn't handle yet (<see cref="NotInAppYet"/>: an access
/// rule such as an IP address restriction, which Moodle would check against the API's address rather than the student's, or
/// certainty-based marking).</summary>
public enum CampusVirtualQuizAttemptReason
{
    SecureWindow,
    SafeExamBrowser,
    UnsupportedTypes,
    NotInAppYet,
}

/// <summary>Where a quiz with the teacher's secure window is taken (<see cref="CampusVirtualQuizPolicy"/>).</summary>
public enum CampusVirtualSecureWindowQuizzes
{
    /// <summary>In the app, the client enforcing the secure window's rules itself (<see cref="CampusVirtualQuizRestrictions"/>).</summary>
    InApp,

    /// <summary>On Campus Virtual (reason <c>secureWindow</c>).</summary>
    CampusVirtual,
}

/// <summary>
/// How the API treats the quizzes UPT's teachers protect (Sebastian's decision, 2026-12-15): every UPT quiz has Moodle's
/// secure window, so by default its attempt is taken in the app and the client enforces the window's rules itself
/// (<see cref="CampusVirtualQuizRestrictions"/>); <see cref="QuizOpenBook"/> turns those client restrictions off. Bound from the
/// <c>CampusVirtual</c> section (<c>CampusVirtual__SecureWindowQuizzes</c>, <c>CampusVirtual__QuizOpenBook</c>); the place for
/// them if an admin section is ever added. Safe Exam Browser and question types the app doesn't draw stay on Campus Virtual
/// whatever this says.
/// </summary>
public sealed class CampusVirtualQuizPolicy
{
    public CampusVirtualSecureWindowQuizzes SecureWindowQuizzes { get; set; } = CampusVirtualSecureWindowQuizzes.InApp;

    /// <summary>"Open book": the client applies no secure-window restriction in an in-app attempt.</summary>
    public bool QuizOpenBook { get; set; }
}

/// <summary>
/// What the client enforces during an in-app attempt of this quiz. <see cref="SecureWindow"/>: Moodle's secure-window rules
/// (<c>mod/quiz/module.js</c>, <c>M.mod_quiz.secure_window</c>): no context menu, no text selection or dragging, no cut, copy
/// or paste (the keys included: Ctrl/⌘+C, V, X), and the page hidden when printed; Moodle never stopped switching windows.
/// Set for a secure-window quiz taken in the app unless <see cref="OpenBook"/>: the API's open-book mode, which lifts them.
/// </summary>
public sealed record CampusVirtualQuizRestrictions(bool SecureWindow, bool OpenBook);

/// <summary>How an attempt left open when time runs out ends: submitted, a grace period to submit, or not counted.</summary>
public enum CampusVirtualQuizOverdue
{
    AutoSubmit,
    GracePeriod,
    AutoAbandon,
}

/// <summary>
/// A quiz's rules, as codes for the clients' words. Null where Moodle doesn't say (it hides most settings while a quiz is
/// closed or not open yet): nothing is guessed. <see cref="TimeLimitSeconds"/> 0: none. <see cref="AttemptsAllowed"/> 0:
/// unlimited. <see cref="Behaviour"/>: Moodle's (<c>deferredfeedback</c>, <c>interactive</c>, <c>immediatefeedback</c>…).
/// </summary>
public sealed record CampusVirtualQuizRules(int? TimeLimitSeconds, int? AttemptsAllowed, bool Password, bool SecureWindow, bool SafeExamBrowser,
    bool? Sequential, int? QuestionsPerPage, CampusVirtualQuizOverdue? Overdue, int? GraceSeconds, string? Behaviour);

public enum CampusVirtualQuizAttemptState
{
    InProgress,
    Overdue,
    Finished,
    Abandoned,
}

/// <summary>One of the student's attempts. <see cref="Grade"/>: out of the quiz's grade, when Moodle shows it.
/// <see cref="ReviewAvailable"/>: the review can be read now (null: unknown, Moodle hides the quiz's review settings while
/// it is closed: try it); <see cref="ReviewOpensAt"/>: when it will be, if later. <see cref="EndsAt"/>, of an open attempt: when its time
/// is up, or its grace period ends once it is overdue (null: nothing ends it). <see cref="HandIn"/>: its end is seconds away, or has passed and
/// nobody handed it in. It can't be continued then, only handed in: any other call about it is 409 <c>campus-virtual-quiz-hand-in</c>.</summary>
public sealed record CampusVirtualQuizAttempt(long Id, int Number, CampusVirtualQuizAttemptState State, DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt, double? Grade, bool? ReviewAvailable, DateTimeOffset? ReviewOpensAt, DateTimeOffset? EndsAt = null, bool HandIn = false);

/// <summary>
/// A quiz for its panel (UX spec 06): window, rules, where an attempt is taken (<see cref="AttemptMode"/>, with
/// <see cref="Reason"/> and the <see cref="UnsupportedTypes"/>), whether the student may start one now (else Moodle's own
/// <see cref="PreventReasons"/>, in the student's language), the attempts, the best grade and the teacher's feedback for it.
/// <see cref="AccessRules"/>: Moodle's own sentences for the rules ("Time limit: 10 min"). <see cref="CvUrl"/>: the quiz's
/// page on Campus Virtual (where an attempt not taken in the app is). <see cref="Restrictions"/>: what the client enforces
/// during an in-app attempt (the secure window's rules). <see cref="Watched"/>: the student asked to be told when it opens (a
/// <c>quizOpens</c> watch, api#101). <see cref="AttemptEnds"/>: always true. It says that this API keeps an attempt's last answers at its end:
/// only the hand-in goes out then (409 <c>campus-virtual-quiz-hand-in</c>), and a finish always says what was left out. An API without the
/// field ends attempts by looking at them, so clients take an attempt themselves only when it is there (else on Campus Virtual).
/// </summary>
public sealed record CampusVirtualQuiz(long Cmid, long Id, long CourseId, string Name, string IntroHtml, DateTimeOffset? OpensAt,
    DateTimeOffset? ClosesAt, CampusVirtualQuizState State, double? MaxGrade, CampusVirtualQuizRules Rules, CampusVirtualQuizAttemptMode AttemptMode,
    CampusVirtualQuizAttemptReason? Reason, IReadOnlyList<string> UnsupportedTypes, bool CanStart, IReadOnlyList<string> PreventReasons,
    IReadOnlyList<string> AccessRules, IReadOnlyList<CampusVirtualQuizAttempt> Attempts, double? BestGrade, string? OverallFeedbackHtml, string CvUrl,
    CampusVirtualQuizRestrictions Restrictions, bool Watched = false, bool AttemptEnds = true);

/// <summary>A question's state after the attempt, from Moodle's own (<c>gradedright</c>, <c>needsgrading</c>…);
/// <see cref="Info"/> for a description, which has none.</summary>
public enum CampusVirtualQuestionState
{
    Correct,
    Partial,
    Incorrect,
    NeedsGrading,
    Answered,
    NotAnswered,
    Info,
}

/// <summary>How a question's response is given: one or several of the <see cref="CampusVirtualQuizResponse.Choices"/>, a
/// text (a word, a number with its unit), an essay, matches (a choice per stem), an order, or, for a type the app doesn't
/// draw yet, Moodle's own HTML (sanitised, read-only).</summary>
public enum CampusVirtualQuizResponseKind
{
    None,
    OneChoice,
    SeveralChoices,
    Text,
    Essay,
    Matching,
    Ordering,
    Html,
}

/// <summary>A choice: its label as the teacher numbered it ("a. ", "1. ", or none), its HTML, whether the student chose it,
/// and whether Moodle marks it right or wrong (null: not shown).</summary>
public sealed record CampusVirtualQuizChoice(string Label, string Html, bool Selected, bool? Correct);

/// <summary>A row of a matching question: the stem, the options, the one the student chose (null: none), and whether
/// Moodle marks it right.</summary>
public sealed record CampusVirtualQuizMatch(string StemHtml, IReadOnlyList<string> Options, string? Chosen, bool? Correct);

/// <summary>The student's response, by <see cref="Kind"/>; only that kind's fields are set.</summary>
public sealed record CampusVirtualQuizResponse(CampusVirtualQuizResponseKind Kind, IReadOnlyList<CampusVirtualQuizChoice>? Choices = null,
    string? Text = null, string? Unit = null, string? EssayHtml = null, IReadOnlyList<CampusVirtualQuizMatch>? Matches = null,
    IReadOnlyList<string>? Order = null, string? Html = null);

/// <summary>One question of a reviewed attempt. <see cref="Number"/>: as Moodle numbers it ("1"; "i" for a description).
/// <see cref="Mark"/> null: not graded or not shown. <see cref="FeedbackHtml"/>: the feedback the teacher wrote for the
/// response and for the question; <see cref="RightAnswerHtml"/>: Moodle's "The correct answer is …", when the review shows
/// it. <see cref="Files"/>: the student's attachments (essay).</summary>
public sealed record CampusVirtualQuizReviewQuestion(int Slot, string? Number, string Type, int Page, CampusVirtualQuestionState State, double? Mark,
    double MaxMark, bool Flagged, string QuestionHtml, CampusVirtualQuizResponse Response, string FeedbackHtml, string? RightAnswerHtml,
    IReadOnlyList<CampusVirtualFileRef> Files);

/// <summary>A finished attempt's review, as the quiz's review options allow (UX spec 06 §6.3).</summary>
public sealed record CampusVirtualQuizReview(long Cmid, long AttemptId, int Number, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
    double? Grade, double? MaxGrade, IReadOnlyList<CampusVirtualQuizReviewQuestion> Questions);

/// <summary>Quiz settings and review rules as Moodle defines them.</summary>
public static class QuizRules
{
    /// <summary>The question types the in-app attempt draws (UX spec 06 §6.6; <see cref="QuizQuestionHtml"/>): every one the
    /// lab has, but the two drag onto an image.</summary>
    public static readonly IReadOnlySet<string> InAppTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "description", "multichoice", "truefalse", "shortanswer", "numerical", "calculated", "calculatedsimple", "calculatedmulti", "essay",
        "match", "randomsamatch", "multianswer", "ordering", "gapselect", "ddwtos",
    };

    /// <summary>The access rules the in-app attempt handles: dates, attempts, a delay between them, a time limit, a password
    /// (kept for the attempt), the mobile app's offline-attempts rule; the secure window too when the policy takes such quizzes
    /// in the app (<see cref="SecureWindowRule"/>). Safe Exam Browser sends the attempt to Campus Virtual; any other rule (an IP
    /// address restriction, a plugin's) too.</summary>
    public static readonly IReadOnlySet<string> InAppRules = new HashSet<string>(StringComparer.Ordinal)
    {
        "quizaccess_openclosedate", "quizaccess_numattempts", "quizaccess_delaybetweenattempts", "quizaccess_timelimit", "quizaccess_password",
        "quizaccess_offlineattempts",
    };

    /// <summary>Moodle's secure-window access rule (it adds the browser's restrictions on the website; it never refuses an
    /// attempt, so the web service starts one).</summary>
    public const string SecureWindowRule = "quizaccess_securewindow";

    /// <summary>The question behaviours the in-app attempt handles (certainty-based marking adds a control it doesn't draw).</summary>
    public static readonly IReadOnlySet<string> InAppBehaviours = new HashSet<string>(StringComparer.Ordinal)
    {
        "deferredfeedback", "interactive", "immediatefeedback", "adaptive", "adaptivenopenalty",
    };

    /// <summary>Where the quiz's attempt is taken: in the app (a null reason), or on Campus Virtual and why, with the question
    /// types the app doesn't draw. A secure-window quiz is taken in the app unless <paramref name="policy"/> keeps those on
    /// Campus Virtual (Sebastian's decision, 2026-12-15, reversing the 2026-12-07 one); Safe Exam Browser never is.</summary>
    public static (CampusVirtualQuizAttemptReason? Reason, IReadOnlyList<string> UnsupportedTypes) AttemptMode(CampusVirtualQuizRules rules,
        IReadOnlyCollection<string> activeRules, IEnumerable<string> questionTypes, CampusVirtualQuizPolicy policy)
    {
        var secureInApp = policy.SecureWindowQuizzes == CampusVirtualSecureWindowQuizzes.InApp;
        var unsupported = questionTypes.Where(t => !InAppTypes.Contains(t)).Distinct().Order(StringComparer.Ordinal).ToList();
        CampusVirtualQuizAttemptReason? reason = rules.SafeExamBrowser ? CampusVirtualQuizAttemptReason.SafeExamBrowser
            : rules.SecureWindow && !secureInApp ? CampusVirtualQuizAttemptReason.SecureWindow
            : unsupported.Count > 0 ? CampusVirtualQuizAttemptReason.UnsupportedTypes
            : activeRules.Any(r => !InAppRules.Contains(r) && !(secureInApp && r == SecureWindowRule))
                || (rules.Behaviour is { } b && !InAppBehaviours.Contains(b))
                ? CampusVirtualQuizAttemptReason.NotInAppYet
                : null;
        return (reason, unsupported);
    }

    /// <summary>What the client enforces in this quiz's in-app attempt: the secure window's rules for a secure-window quiz
    /// taken in the app, unless the policy is "open book" (which <see cref="CampusVirtualQuizRestrictions.OpenBook"/> always
    /// reports).</summary>
    public static CampusVirtualQuizRestrictions RestrictionsOf(CampusVirtualQuizRules rules, CampusVirtualQuizAttemptReason? reason,
        CampusVirtualQuizPolicy policy) =>
        new(rules.SecureWindow && reason is null && !policy.QuizOpenBook, policy.QuizOpenBook);

    /// <summary>When Moodle ends an attempt started at <paramref name="started"/>: its time limit or the quiz's close, the
    /// earlier (null: neither).</summary>
    public static DateTimeOffset? EndOf(JsonElement quiz, DateTimeOffset? started)
    {
        var limit = MoodleJson.Number(quiz, "timelimit") is > 0 and var seconds && started is { } s ? s.AddSeconds(seconds) : (DateTimeOffset?)null;
        var close = MoodleJson.Time(quiz, "timeclose");
        return limit is { } l && close is { } c ? (l < c ? l : c) : limit ?? close;
    }

    /// <summary>When an overdue attempt's grace period ends: <see cref="EndOf"/> plus the quiz's grace period, or Moodle's own next check
    /// of it (<paramref name="check"/>, <c>timecheckstate</c>) when that is later. Moodle puts the time of the read that made the attempt
    /// overdue there, and the grace period's end only at a later read (CampusPulse-ro/api#214).</summary>
    public static DateTimeOffset? GraceEndOf(JsonElement quiz, DateTimeOffset? started, DateTimeOffset? check) =>
        EndOf(quiz, started)?.AddSeconds(MoodleJson.Number(quiz, "graceperiod") ?? 0) is { } end && !(check > end) ? end : check;

    /// <summary>
    /// How long before an attempt's end nothing may look at it any more. Moodle ends an attempt at the first call that looks at it after its
    /// time (a page, a save, the summary, even the quiz's own card), without the answers still on their way, and in a quiz that doesn't count
    /// late attempts not at all. A call sent before that moment has this long to reach Moodle.
    /// </summary>
    public static readonly TimeSpan EndingMargin = TimeSpan.FromSeconds(8);

    /// <summary>The same for reading back what was just saved: Moodle has just shown how fast it answers.</summary>
    public static readonly TimeSpan ReadBackMargin = TimeSpan.FromSeconds(5);

    /// <summary>How long after its end Moodle still takes an attempt's last answers (its <c>graceperiodmin</c>, a minute unless
    /// the site changed it), and an overdue one's submission.</summary>
    public static readonly TimeSpan LastAnswersTime = TimeSpan.FromMinutes(1);

    /// <summary>How long after its end an attempt still waits for its hand-in, when nothing else ended it: a hand-in is better than Moodle
    /// ending it by itself (its own task does within a minute or two of <see cref="LastAnswersTime"/>).</summary>
    public static readonly TimeSpan HandInTime = TimeSpan.FromMinutes(5);

    /// <summary>When Moodle ends the open attempt <paramref name="attempt"/> as it stands: its time, or its grace period's end once it is
    /// overdue. Null: nothing ends it, or it has ended.</summary>
    public static DateTimeOffset? DeadlineOf(JsonElement quiz, JsonElement attempt)
    {
        var (started, check) = (MoodleJson.Time(attempt, "timestart"), MoodleJson.Time(attempt, "timecheckstate"));
        return AttemptStateOf(MoodleJson.String(attempt, "state")) switch
        {
            CampusVirtualQuizAttemptState.InProgress => check ?? EndOf(quiz, started),
            CampusVirtualQuizAttemptState.Overdue => GraceEndOf(quiz, started, check),
            _ => null,
        };
    }

    /// <summary>Whether an attempt that ends at <paramref name="deadline"/> (<see cref="DeadlineOf"/>) may only be handed in now.</summary>
    public static bool IsEnding(DateTimeOffset deadline, bool overdue, DateTimeOffset now, TimeSpan margin) =>
        now >= deadline - margin && now < deadline + (overdue ? LastAnswersTime : HandInTime);

    // Moodle's review option bits (mod/quiz display_options): when each review setting applies.
    public const int During = 0x10000;
    public const int ImmediatelyAfter = 0x01000;
    public const int LaterWhileOpen = 0x00100;
    public const int AfterClose = 0x00010;

    /// <summary>Moodle's own window for "immediately after the attempt".</summary>
    public static readonly TimeSpan ImmediatelyAfterWindow = TimeSpan.FromMinutes(2);

    public static CampusVirtualQuizState StateOf(DateTimeOffset? opens, DateTimeOffset? closes, DateTimeOffset now) =>
        opens is { } o && now < o ? CampusVirtualQuizState.NotOpen
        : closes is { } c && now >= c ? CampusVirtualQuizState.Closed
        : CampusVirtualQuizState.Open;

    /// <summary>Whether a finished attempt's review is open now under <paramref name="reviewAttempt"/> (the quiz's
    /// <c>reviewattempt</c> bits; null when Moodle hides them), and when it opens if later (after the quiz closes).</summary>
    public static (bool? Now, DateTimeOffset? OpensAt) Review(int? reviewAttempt, bool canReview, DateTimeOffset? finishedAt, DateTimeOffset? closes,
        DateTimeOffset now)
    {
        if (!canReview || finishedAt is not { } finished)
        {
            return (false, null);
        }

        if (reviewAttempt is not { } bits)
        {
            return (null, null);
        }

        var when = closes is { } c && now >= c ? AfterClose
            : now < finished + ImmediatelyAfterWindow ? ImmediatelyAfter
            : LaterWhileOpen;
        if ((bits & when) != 0)
        {
            return (true, null);
        }

        return (false, when != AfterClose && (bits & AfterClose) != 0 ? closes : null);
    }

    public static CampusVirtualQuizAttemptState? AttemptStateOf(string? state) => state switch
    {
        "inprogress" => CampusVirtualQuizAttemptState.InProgress,
        "overdue" => CampusVirtualQuizAttemptState.Overdue,
        "finished" => CampusVirtualQuizAttemptState.Finished,
        "abandoned" => CampusVirtualQuizAttemptState.Abandoned,
        _ => null,
    };

    public static CampusVirtualQuizOverdue? OverdueOf(string? handling) => handling switch
    {
        "autosubmit" => CampusVirtualQuizOverdue.AutoSubmit,
        "graceperiod" => CampusVirtualQuizOverdue.GracePeriod,
        "autoabandon" => CampusVirtualQuizOverdue.AutoAbandon,
        _ => null,
    };

    /// <summary>The quiz's rules from its settings (as <c>mod_quiz_get_quizzes_by_courses</c> gives them) and its active
    /// access rules (<c>activerulenames</c>, which Moodle gives even while it hides the settings).</summary>
    public static CampusVirtualQuizRules Rules(JsonElement quiz, IReadOnlyCollection<string> activeRules)
    {
        var nav = MoodleJson.String(quiz, "navmethod");
        var overdue = OverdueOf(MoodleJson.String(quiz, "overduehandling"));
        return new CampusVirtualQuizRules(
            (int?)MoodleJson.Number(quiz, "timelimit"),
            (int?)MoodleJson.Number(quiz, "attempts"),
            activeRules.Contains("quizaccess_password"),
            activeRules.Contains("quizaccess_securewindow") || MoodleJson.String(quiz, "browsersecurity") == "securewindow",
            activeRules.Contains("quizaccess_seb"),
            nav is null ? null : nav == "sequential",
            (int?)MoodleJson.Number(quiz, "questionsperpage"),
            overdue,
            overdue == CampusVirtualQuizOverdue.GracePeriod ? (int?)MoodleJson.Number(quiz, "graceperiod") : null,
            MoodleJson.String(quiz, "preferredbehaviour"));
    }

    public static CampusVirtualQuestionState QuestionStateOf(string? state) => state switch
    {
        "gradedright" or "mangrright" => CampusVirtualQuestionState.Correct,
        "gradedpartial" or "mangrpartial" => CampusVirtualQuestionState.Partial,
        "gradedwrong" or "mangrwrong" => CampusVirtualQuestionState.Incorrect,
        "needsgrading" => CampusVirtualQuestionState.NeedsGrading,
        "complete" or "invalid" => CampusVirtualQuestionState.Answered,
        "gaveup" or "mangaveup" or "todo" or "notyetanswered" => CampusVirtualQuestionState.NotAnswered,
        null or "" => CampusVirtualQuestionState.Info,
        _ => CampusVirtualQuestionState.Answered,
    };
}

/// <summary>
/// Reads a question of a reviewed attempt out of Moodle's question HTML (lab fixtures <c>quiz/mod_quiz_get_attempt_review</c>
/// and <c>quiz-questions/</c>): the question text, the student's response as data for the types the app draws, the
/// feedback and the right answer. Moodle's scripts, flags, hidden fields and icons never reach the client; a type the app
/// doesn't draw yet comes as its formulation, sanitised and read-only.
/// </summary>
public static class QuizReviewHtml
{
    private static readonly HtmlParser Parser = new();

    /// <summary>The question's parts. <paramref name="clean"/> sanitises an HTML fragment for the student (images through
    /// the file proxy).</summary>
    public static (string QuestionHtml, CampusVirtualQuizResponse Response, string FeedbackHtml, string? RightAnswerHtml) Parse(string type,
        string html, Func<string, string> clean)
    {
        var document = Parser.ParseDocument(html);
        var question = document.QuerySelector(".que") ?? document.Body!;
        if (type == "ddwtos")
        {
            ShowPlacedWords(question);
        }

        foreach (var noise in question.QuerySelectorAll("script, .info, .questionflag, .accesshide, .visually-hidden, input[type=hidden], i.icon, img.icon"))
        {
            noise.Remove();
        }

        var outcome = question.QuerySelector(".outcome");
        var feedback = string.Concat(outcome?.QuerySelectorAll(".specificfeedback, .generalfeedback").Select(f => f.InnerHtml) ?? []);
        var rightAnswer = outcome?.QuerySelector(".rightanswer")?.InnerHtml;
        // Per-choice feedback sits by its choice; Moodle repeats it in the outcome only for some types.
        var response = Response(type, question, clean);

        var text = question.QuerySelector(".qtext");
        if (text is not null)
        {
            foreach (var control in text.QuerySelectorAll(".ablock, input, select, textarea, label"))
            {
                // A blank inside the text (short answer) is the response, shown apart.
                control.Remove();
            }
        }

        return (clean(text?.InnerHtml ?? ""), response, clean(feedback), rightAnswer is null ? null : clean(rightAnswer));
    }

    /// <summary>A text with its tags closed as in the review ("a list&lt;ul&gt;" ends the paragraph).</summary>
    internal static string AsParsed(string html) => Parser.ParseDocument(html).Body!.InnerHtml;

    private static bool? CorrectOf(IElement element) =>
        element.ClassList.Contains("correct") ? true
        : element.ClassList.Contains("incorrect") || element.ClassList.Contains("partiallycorrect") ? false
        : null;

    /// <summary>
    /// Puts the words the student dragged into their gaps. Moodle sends each gap empty with the word's number in a hidden
    /// field and moves the words there by script, so without it the review is a sentence with blanks. Each gap becomes
    /// what the review of a "select missing words" question has, a disabled select with the student's word (none: left
    /// empty). The words to choose from, a tray on Moodle's page, would only be loose words under the sentence.
    /// </summary>
    private static void ShowPlacedWords(IElement question)
    {
        var words = question.QuerySelectorAll(".answercontainer span.draghome").ToList();
        foreach (var gap in question.QuerySelectorAll(".qtext span.drop").ToList())
        {
            var place = QuizQuestionHtml.NumberedClass(gap, "place");
            var group = QuizQuestionHtml.NumberedClass(gap, "group");
            var placed = question.QuerySelectorAll("input.placeinput").FirstOrDefault(i => QuizQuestionHtml.NumberedClass(i, "place") == place)
                ?.GetAttribute("value");
            var word = int.TryParse(placed, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? words.Find(w => QuizQuestionHtml.NumberedClass(w, "choice") == number && QuizQuestionHtml.NumberedClass(w, "group") == group)
                : null;
            if (word is not null && string.IsNullOrWhiteSpace(word.TextContent))
            {
                // A picture or another word without text: a select's option can't hold it.
                gap.InnerHtml = word.InnerHtml;
                continue;
            }

            var select = question.Owner!.CreateElement("select");
            select.SetAttribute("disabled", "disabled");
            if (word is not null)
            {
                var option = question.Owner.CreateElement("option");
                option.SetAttribute("selected", "selected");
                option.TextContent = word.TextContent.Trim();
                select.AppendChild(option);
            }

            gap.Replace(select);
        }

        foreach (var tray in question.QuerySelectorAll(".answercontainer"))
        {
            tray.Remove();
        }
    }

    private static CampusVirtualQuizResponse Response(string type, IElement question, Func<string, string> clean)
    {
        switch (type)
        {
            case "description":
                return new CampusVirtualQuizResponse(CampusVirtualQuizResponseKind.None);
            case "multichoice" or "truefalse" or "calculatedmulti":
                {
                    var rows = question.QuerySelectorAll(".answer > div").Where(r => r.QuerySelector("input[type=radio], input[type=checkbox]") is not null).ToList();
                    var several = rows.Any(r => r.QuerySelector("input[type=checkbox]") is not null);
                    var choices = rows.Select(r =>
                    {
                        var input = r.QuerySelector("input[type=radio], input[type=checkbox]")!;
                        var label = r.QuerySelector("[data-region=answer-label]") ?? r.QuerySelector("label");
                        var labelText = QuizQuestionHtml.AnswerNumber(label);
                        foreach (var specific in r.QuerySelectorAll(".specificfeedback"))
                        {
                            specific.Remove();
                        }

                        var content = label?.QuerySelector(".flex-fill") ?? label;
                        return new CampusVirtualQuizChoice(labelText, clean(content?.InnerHtml ?? ""), input.HasAttribute("checked"), CorrectOf(r));
                    }).ToList();
                    return new CampusVirtualQuizResponse(several ? CampusVirtualQuizResponseKind.SeveralChoices : CampusVirtualQuizResponseKind.OneChoice,
                        Choices: choices);
                }

            case "shortanswer" or "numerical" or "calculated" or "calculatedsimple":
                {
                    var input = question.QuerySelector("input[type=text]");
                    var unit = question.QuerySelector("select[name$=unit] option[selected]")?.TextContent.Trim()
                        ?? question.QuerySelector("input[type=radio][name$=unit][checked]")?.GetAttribute("value");
                    return new CampusVirtualQuizResponse(CampusVirtualQuizResponseKind.Text, Text: input?.GetAttribute("value") ?? "", Unit: unit);
                }

            case "essay":
                {
                    var answer = question.QuerySelector(".qtype_essay_response");
                    return new CampusVirtualQuizResponse(CampusVirtualQuizResponseKind.Essay, EssayHtml: clean(answer?.InnerHtml ?? ""));
                }

            case "match" or "randomsamatch":
                {
                    var matches = question.QuerySelectorAll("table.answer tr").Select(row =>
                    {
                        var select = row.QuerySelector("select");
                        var control = row.QuerySelector("td.control");
                        var options = select?.QuerySelectorAll("option").Where(o => o.GetAttribute("value") is { Length: > 0 } v && v != "0")
                            .Select(o => o.TextContent.Trim()).ToList() ?? [];
                        var chosen = select?.QuerySelector("option[selected]") is { } selected && selected.GetAttribute("value") is { Length: > 0 } value && value != "0"
                            ? selected.TextContent.Trim()
                            : null;
                        return new CampusVirtualQuizMatch(clean(row.QuerySelector("td.text")?.InnerHtml ?? ""), options, chosen,
                            control is null ? null : CorrectOf(control));
                    }).ToList();
                    return new CampusVirtualQuizResponse(CampusVirtualQuizResponseKind.Matching, Matches: matches);
                }

            case "ordering":
                {
                    var order = question.QuerySelectorAll(".sortablelist li").Select(li =>
                        (li.QuerySelector("[data-itemcontent]") ?? li).TextContent.Trim()).ToList();
                    return new CampusVirtualQuizResponse(CampusVirtualQuizResponseKind.Ordering, Order: order);
                }

            default:
                {
                    var formulation = question.QuerySelector(".formulation");
                    return new CampusVirtualQuizResponse(CampusVirtualQuizResponseKind.Html, Html: clean(formulation?.InnerHtml ?? ""));
                }
        }
    }
}
