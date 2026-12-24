using System.Globalization;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// One question's answer, as an attempt's writes take it (UX spec 06 §6.4–6.6). <see cref="Slot"/> and
/// <see cref="SequenceCheck"/> (the question's, from the read the answer was given on) are always there; the rest by the
/// question's <see cref="CampusVirtualQuizInput.Kind"/>:
/// <list type="bullet">
/// <item><c>oneChoice</c>: <see cref="Choice"/>, an option's value; null clears the choice (only where the question offers
/// "Clear my choice").</item>
/// <item><c>severalChoices</c>: <see cref="Choices"/>, the values ticked (none: an empty list).</item>
/// <item><c>text</c>: <see cref="Text"/> (null: empty), <see cref="Unit"/> one of the question's units.</item>
/// <item><c>essay</c>: <see cref="Text"/>, HTML for the editor and plain text otherwise; null leaves it as it is (an essay that takes
/// files only has none: empty is null there).</item>
/// <item><c>matching</c>: <see cref="Parts"/>, each stem's id → [the option's value] (none: not chosen).</item>
/// <item><c>ordering</c>: <see cref="Order"/>, every item's key in the student's order (null keeps the order shown, which
/// Moodle counts as the answer).</item>
/// <item><c>gaps</c>: <see cref="Parts"/>, each gap's id → its values: the text, the option's value, the drag choice's
/// value, the ticked checkboxes' values; an empty list leaves it empty.</item>
/// </list>
/// An answer replaces the question's whole response. <see cref="SavedAt"/>: the question's <c>savedAt</c> on that read, null
/// when it had none; when the question was saved since (another device, Campus Virtual in a browser), nothing is sent and the
/// write answers 409 <c>campus-virtual-quiz-changed</c>. <see cref="TypedAt"/>: when the student gave this answer (the last key, tap or
/// drop), on the attempt's <c>serverTime</c> clock. With it the last answer given counts, however late it arrives: the question was
/// "saved since" only if it was answered elsewhere after that moment, and neither <see cref="SavedAt"/> nor the sequence check decides. An answer
/// that was sent before and got no reply is no "elsewhere" then. Send the time it was typed, never the time it is sent: one still to come counts as
/// now, one from before the attempt as none.
/// </summary>
public sealed record CampusVirtualQuizAnswer(int Slot, int SequenceCheck, string? Choice = null, IReadOnlyList<string>? Choices = null,
    string? Text = null, string? Unit = null, IReadOnlyDictionary<string, IReadOnlyList<string>>? Parts = null, IReadOnlyList<string>? Order = null,
    DateTimeOffset? SavedAt = null, DateTimeOffset? TypedAt = null);

/// <summary>
/// A question of an attempt in progress. <see cref="Html"/>: its text, sanitised, with each gap's place
/// (<c>&lt;span data-cp-gap="…"&gt;</c>); <see cref="Input"/>: its controls as data (null for a question the student can't see
/// yet, or one blocked until the previous one is answered: <see cref="BlockedByPrevious"/>). <see cref="SequenceCheck"/>: what
/// an answer to it sends back. <see cref="SavedAt"/>: when it last changed on Campus Virtual (null: not yet); an answer sends it
/// back to have a save made elsewhere since caught (409 <c>campus-virtual-quiz-changed</c>). After a Check
/// (interactive or immediate feedback), <see cref="State"/> and <see cref="Mark"/> say how it went, with
/// <see cref="FeedbackHtml"/> and <see cref="RightAnswerHtml"/> as the quiz shows them; <see cref="CanCheck"/>,
/// <see cref="CanTryAgain"/> and <see cref="TriesLeft"/> say what comes next. <see cref="ValidationError"/>: Moodle's message
/// for an answer it can't take as it is ("Please enter a number"), in the student's language.
/// </summary>
public sealed record CampusVirtualQuizQuestion(int Slot, string? Number, string Type, int Page, CampusVirtualQuestionState State, double? Mark,
    double? MaxMark, bool Flagged, int SequenceCheck, DateTimeOffset? SavedAt, bool BlockedByPrevious, string Html, CampusVirtualQuizInput? Input,
    string? ValidationError, string? FeedbackHtml, string? RightAnswerHtml, bool CanCheck, bool CanTryAgain, int? TriesLeft);

/// <summary>
/// An attempt in progress, as of <see cref="ServerTime"/> (the API's clock: time the timer by it, never the device's).
/// <see cref="EndsAt"/>: when Moodle ends it (the time limit, or the quiz's close; null: nothing ends it). A timed quiz
/// (<see cref="Timed"/>) shows its timer all along; otherwise Moodle shows it only in the last hour before the close.
/// <see cref="Overdue"/>: what happens at <see cref="EndsAt"/> (the quiz's rule); in a grace period the state is
/// <c>overdue</c> and <see cref="GraceEndsAt"/> is the last moment to submit. <see cref="Sequential"/>: pages only go forward
/// (<c>POST …/pages/{page}</c>), from <see cref="CurrentPage"/>.
/// </summary>
public sealed record CampusVirtualQuizAttemptInfo(long Id, long QuizId, int Number, CampusVirtualQuizAttemptState State, DateTimeOffset? StartedAt,
    DateTimeOffset? EndsAt, DateTimeOffset? GraceEndsAt, bool Timed, CampusVirtualQuizOverdue? Overdue, bool Sequential, int PageCount, int CurrentPage,
    DateTimeOffset ServerTime);

/// <summary>A page of an attempt: its questions in order (several when the quiz puts several on a page), and the next page
/// (null after the last).</summary>
public sealed record CampusVirtualQuizAttemptPage(CampusVirtualQuizAttemptInfo Attempt, int Page, int? NextPage,
    IReadOnlyList<CampusVirtualQuizQuestion> Questions);

/// <summary>The answer of <c>POST /me/campus-virtual/quizzes/{cmid}/attempts</c>: <see cref="New"/> when this request
/// started the attempt, false when it continued the one already in progress; its current page.</summary>
public sealed record CampusVirtualQuizAttemptStart(bool New, CampusVirtualQuizAttemptPage Page);

/// <summary>An attempt after a write (answers saved, a Check, Try again, a flag, attachments): the questions it touched,
/// read again from Campus Virtual.</summary>
public sealed record CampusVirtualQuizAttemptUpdate(CampusVirtualQuizAttemptInfo Attempt, IReadOnlyList<CampusVirtualQuizQuestion> Questions);

/// <summary>A question in the attempt's summary (the question map): its state, whether flagged, and its page.</summary>
public sealed record CampusVirtualQuizSummaryQuestion(int Slot, string? Number, string Type, int Page, CampusVirtualQuestionState State,
    bool Flagged, bool BlockedByPrevious);

/// <summary>Every question of an attempt before it is finished, and how many aren't answered or are flagged (descriptions
/// not counted).</summary>
public sealed record CampusVirtualQuizAttemptSummary(CampusVirtualQuizAttemptInfo Attempt, IReadOnlyList<CampusVirtualQuizSummaryQuestion> Questions,
    int NotAnswered, int Flagged);

/// <summary>A finished attempt: its state (<c>finished</c>, or <c>abandoned</c> past its grace period), and the quiz read
/// again (its attempts with the grade and review as the quiz shows them now). <see cref="LeftOut"/>: the slots of the
/// request's answers, and of files that waited for the hand-in, that didn't get in (answered elsewhere later, closed, or too late), for
/// the client to tell the student; always there, empty when everything got in. Never <c>inProgress</c>: an attempt that goes on is 409
/// <c>timeNotUp</c>.</summary>
public sealed record CampusVirtualQuizAttemptFinish(long AttemptId, CampusVirtualQuizAttemptState State, CampusVirtualQuiz Quiz,
    IReadOnlyList<int> LeftOut);

/// <summary>Body of <c>POST …/quizzes/{cmid}/attempts</c>: the quiz password, for a quiz that has one (Moodle checks it on
/// every call of the attempt, so the API keeps it, encrypted, until the attempt ends). Starting an attempt starts its timer
/// and uses one of the quiz's attempts (UPT's quizzes often allow one): <see cref="Confirm"/> must be true for a new one,
/// set by the client after the student confirmed it. Continuing the attempt in progress needs none.</summary>
public sealed record StartQuizAttemptRequest(string? Password = null, bool Confirm = false);

/// <summary>Body of <c>PUT …/attempts/{attemptId}/answers</c>: answers to questions of any page the student may see.</summary>
public sealed record SaveQuizAnswersRequest(IReadOnlyList<CampusVirtualQuizAnswer> Answers);

/// <summary>Body of <c>POST …/attempts/{attemptId}/pages/{page}</c>: the current page's answers, submitted before moving on.</summary>
public sealed record NextQuizPageRequest(IReadOnlyList<CampusVirtualQuizAnswer>? Answers = null);

/// <summary>Body of <c>POST …/attempts/{attemptId}/try-again</c>: the question to answer again, with its sequence check.</summary>
public sealed record QuizTryAgainRequest(int Slot, int SequenceCheck);

/// <summary>Body of <c>PUT …/attempts/{attemptId}/flags/{slot}</c>.</summary>
public sealed record QuizFlagRequest(bool Flagged);

/// <summary>
/// Body of <c>POST …/attempts/{attemptId}/finish</c>. Finishing can't be undone: <see cref="Confirm"/> must be true, set by
/// the client after its second confirmation step. <see cref="TimeUp"/>: the timer ran out (no confirmation): accepted only
/// once Moodle's end of the attempt has passed, and it does what the quiz's overdue rule says (submit, start the grace
/// period, or not count it). <see cref="Answers"/>: the last answers, saved in the same call. With <see cref="TimeUp"/>, Campus
/// Virtual takes them for about a minute after the end, as long as nothing has read the attempt since: send this before any
/// other request about the attempt. Both together: submitted by the student in the last seconds. An answer it can't take any more (saved elsewhere since, or closed) is left out, and the
/// attempt ends all the same. <see cref="FilesKept"/>: the slots whose files were answered <c>filesKept: true</c>; they go in
/// without it, and with it <c>leftOut</c> names them also when the API restarted meanwhile and has them no more.
/// </summary>
public sealed record FinishQuizAttemptRequest(bool Confirm = false, bool TimeUp = false, IReadOnlyList<CampusVirtualQuizAnswer>? Answers = null,
    IReadOnlyList<int>? FilesKept = null);

/// <summary>Why a quiz attempt's write (or start) isn't done now, from a fresh read: nothing was sent.</summary>
public enum CampusVirtualQuizRefusal
{
    /// <summary>Moodle doesn't let the student start an attempt now (<c>preventReasons</c>: its own sentences).</summary>
    CannotStart,

    /// <summary>The attempt is finished or abandoned.</summary>
    NotInProgress,

    /// <summary>The attempt is in its grace period: it can only be submitted.</summary>
    Overdue,

    /// <summary>A sequential quiz: only the current page can be read or answered, and only the next one moved to.</summary>
    NotThisPage,

    /// <summary>Free navigation: pages aren't moved through, they are read (<c>GET …?page=</c>).</summary>
    NotSequential,

    /// <summary>The question has no Check now.</summary>
    NoCheck,

    /// <summary>The question has no Try again now.</summary>
    NoTryAgain,

    /// <summary>The question takes no answer now (checked, or blocked until the previous one is answered).</summary>
    QuestionClosed,

    /// <summary>A finish with <c>timeUp</c> before Moodle's end of the attempt (<c>endsAt</c>): it goes on, and wasn't handed in.</summary>
    TimeNotUp,
}

/// <summary>
/// Turns an answer into the fields Moodle's attempt takes (lab fixtures <c>quiz-questions/</c>, "What to post"), checked
/// against the question as a fresh read shows it: every value one of its own, texts within their bounds. An answer always
/// carries the question's whole response (Moodle replaces it), its sequence check, and an essay's draft areas (without them
/// Moodle drops the essay's text and its attachments: measured on the lab). Never <c>:flagged</c>.
/// </summary>
public static class QuizAnswers
{
    /// <summary>A short answer, a number, a blank of a cloze.</summary>
    public const int MaxTextChars = 10_000;

    /// <summary>An essay's text.</summary>
    public const int MaxEssayChars = SubmissionForm.MaxTextChars;

    /// <summary>The fields to post for <paramref name="answer"/> (empty: nothing to send for it, as a description or an
    /// essay left as it is), or the problem with it.</summary>
    public static (IReadOnlyList<KeyValuePair<string, string>> Fields, CampusVirtualInputProblem? Problem) Fields(ParsedQuizQuestion question,
        CampusVirtualQuizAnswer answer)
    {
        if (question.Input is not { } input || question.Form is not { } form)
        {
            return ([], Wrong(answer.Slot, null));
        }

        var fields = new List<KeyValuePair<string, string>>();
        void Add(string local, string value) => fields.Add(new(form.Field(local), value));
        string? Field(string key) => form.Fields.GetValueOrDefault(key);
        CampusVirtualInputProblem? problem = null;
        switch (input.Kind)
        {
            case CampusVirtualQuizInputKind.None:
                return ([], null);

            case CampusVirtualQuizInputKind.OneChoice:
                if (answer.Choice is null)
                {
                    if (input.CanClear == true)
                    {
                        Add(Field(QuizQuestionForm.Answer)!, "-1");
                    }
                    else if (input.Options!.Any(o => o.Selected))
                    {
                        problem = Wrong(answer.Slot, "choice"); // Moodle has no way to clear it
                    }
                    else
                    {
                        return ([], null);
                    }
                }
                else if (input.Options!.Any(o => o.Value == answer.Choice) && Field(QuizQuestionForm.Answer) is { } choiceField)
                {
                    Add(choiceField, answer.Choice);
                }
                else
                {
                    problem = Wrong(answer.Slot, "choice");
                }

                break;

            case CampusVirtualQuizInputKind.SeveralChoices:
                var ticked = answer.Choices ?? [];
                if (ticked.Any(v => input.Options!.All(o => o.Value != v)))
                {
                    problem = Wrong(answer.Slot, "choices");
                    break;
                }

                foreach (var option in input.Options!)
                {
                    Add(Field(QuizQuestionForm.ChoiceKey(option.Value))!, ticked.Contains(option.Value) ? "1" : "0");
                }

                break;

            case CampusVirtualQuizInputKind.Text:
                var text = answer.Text ?? "";
                if (text.Length > MaxTextChars)
                {
                    problem = new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooLong, Max: MaxTextChars, Slot: answer.Slot);
                    break;
                }

                if (answer.Unit is not null && (input.Units is null || !input.Units.Contains(answer.Unit)))
                {
                    problem = Wrong(answer.Slot, "unit");
                    break;
                }

                Add(Field(QuizQuestionForm.Answer)!, text);
                if (Field(QuizQuestionForm.Unit) is { } unitField && answer.Unit is not null)
                {
                    Add(unitField, answer.Unit);
                }

                break;

            case CampusVirtualQuizInputKind.Essay:
                return Essay(question, form, input.Essay!, answer.Slot, answer.Text, form.Hidden.GetValueOrDefault("attachments"));

            case CampusVirtualQuizInputKind.Matching:
                var parts = answer.Parts ?? new Dictionary<string, IReadOnlyList<string>>();
                if (parts.Keys.FirstOrDefault(id => input.Stems!.All(s => s.Id != id)) is { } unknownStem)
                {
                    problem = Wrong(answer.Slot, unknownStem);
                    break;
                }

                foreach (var stem in input.Stems!)
                {
                    var values = parts.GetValueOrDefault(stem.Id) ?? [];
                    if (values.Count > 1 || values.Any(v => input.Options!.All(o => o.Value != v)))
                    {
                        problem = Wrong(answer.Slot, stem.Id);
                        break;
                    }

                    Add(Field(QuizQuestionForm.PartKey(stem.Id))!, values.Count == 1 ? values[0] : "0");
                }

                break;

            case CampusVirtualQuizInputKind.Ordering:
                var keys = input.Items!.Select(i => i.Key).ToList();
                var order = answer.Order ?? keys;
                if (order.Count != keys.Count || order.Distinct().Count() != keys.Count || order.Any(k => !keys.Contains(k)))
                {
                    problem = Wrong(answer.Slot, "order");
                    break;
                }

                Add(Field(QuizQuestionForm.Answer)!, string.Join(',', order));
                break;

            case CampusVirtualQuizInputKind.Gaps:
                problem = Gaps(input, form, answer, Add);
                break;
        }

        return problem is null ? (fields, null) : ([], problem);
    }

    /// <summary>The fields of an essay: <paramref name="text"/> (null: the stored one, as Moodle has it), its format, and its
    /// draft areas, <paramref name="attachments"/> being the one with the files it keeps (a save without it drops them).</summary>
    public static (IReadOnlyList<KeyValuePair<string, string>> Fields, CampusVirtualInputProblem? Problem) Essay(ParsedQuizQuestion question,
        QuizQuestionForm form, CampusVirtualQuizEssay essay, int slot, string? text, string? attachments)
    {
        if (essay.Format == CampusVirtualQuizEssayFormat.None)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                return ([], Wrong(slot, "text"));
            }

            text = null; // files only: an empty text is none
        }

        if (text is not null && text.Length > MaxEssayChars)
        {
            return ([], new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooLong, Max: MaxEssayChars, Slot: slot));
        }

        if (text is not null && essay.TextHasEmbeddedFiles && text != essay.Text)
        {
            return ([], new CampusVirtualInputProblem(CampusVirtualInputProblemKind.EmbeddedFiles, Slot: slot));
        }

        var unchanged = text is null || (essay.TextHasEmbeddedFiles && text == essay.Text);
        if (unchanged && attachments == form.Hidden.GetValueOrDefault("attachments"))
        {
            return ([], null); // nothing changes
        }

        var fields = new List<KeyValuePair<string, string>>();
        if (form.Fields.ContainsKey(QuizQuestionForm.Answer))
        {
            // The stored text, as Moodle rendered it for the fresh read (with its own draft area for any images in it).
            fields.Add(new(form.Field(QuizQuestionForm.Answer), unchanged ? question.StoredEssayText ?? "" : text!));
        }

        foreach (var hidden in new[] { "answerformat", "answer:itemid" })
        {
            if (form.Hidden.TryGetValue(hidden, out var value))
            {
                fields.Add(new(form.Field(hidden), value));
            }
        }

        if (attachments is not null)
        {
            fields.Add(new(form.Field("attachments"), attachments));
        }

        return (fields, null);
    }

    private static CampusVirtualInputProblem? Gaps(CampusVirtualQuizInput input, QuizQuestionForm form, CampusVirtualQuizAnswer answer,
        Action<string, string> add)
    {
        var parts = answer.Parts ?? new Dictionary<string, IReadOnlyList<string>>();
        if (parts.Keys.FirstOrDefault(id => input.Gaps!.All(g => g.Id != id)) is { } unknown)
        {
            return Wrong(answer.Slot, unknown);
        }

        foreach (var gap in input.Gaps!)
        {
            var values = parts.GetValueOrDefault(gap.Id) ?? [];
            if (values.Count > (gap.Kind == CampusVirtualQuizGapKind.Checkbox ? gap.Options.Count : 1) || values.Distinct().Count() != values.Count)
            {
                return Wrong(answer.Slot, gap.Id);
            }

            var field = form.Fields.GetValueOrDefault(QuizQuestionForm.PartKey(gap.Id));
            switch (gap.Kind)
            {
                case CampusVirtualQuizGapKind.Text:
                    if (values.Count == 1 && values[0].Length > MaxTextChars)
                    {
                        return new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooLong, Name: gap.Id, Max: MaxTextChars, Slot: answer.Slot);
                    }

                    add(field!, values.Count == 1 ? values[0] : "");
                    break;

                case CampusVirtualQuizGapKind.Select or CampusVirtualQuizGapKind.Radio:
                    if (values.Any(v => gap.Options.All(o => o.Value != v)))
                    {
                        return Wrong(answer.Slot, gap.Id);
                    }

                    // An empty select posts "" (its blank option); an empty radio group posts nothing.
                    if (values.Count == 1 || gap.Kind == CampusVirtualQuizGapKind.Select)
                    {
                        add(field!, values.Count == 1 ? values[0] : "");
                    }

                    break;

                case CampusVirtualQuizGapKind.Checkbox:
                    if (values.Any(v => gap.Options.All(o => o.Value != v)))
                    {
                        return Wrong(answer.Slot, gap.Id);
                    }

                    foreach (var value in values)
                    {
                        add(form.Fields[QuizQuestionForm.PartChoiceKey(gap.Id, value)], "1");
                    }

                    break;

                case CampusVirtualQuizGapKind.Drop:
                    if (values.Any(v => input.DragChoices?.Any(c => c.Value == v && c.Group == gap.Group) != true))
                    {
                        return Wrong(answer.Slot, gap.Id);
                    }

                    add(field!, values.Count == 1 ? values[0] : "0");
                    break;
            }
        }

        return null;
    }

    /// <summary>An answer that doesn't fit its question: <paramref name="part"/> says where (a gap's or stem's id, or
    /// <c>choice</c>, <c>choices</c>, <c>unit</c>, <c>order</c>, <c>text</c>).</summary>
    private static CampusVirtualInputProblem Wrong(int slot, string? part) =>
        new(CampusVirtualInputProblemKind.Answer, Name: part, Slot: slot);

    /// <summary>Whether a question of a finished attempt, as its review shows it, holds <paramref name="answer"/>: the same fields would be posted for
    /// what it shows. An essay by its words, since the review shows it formatted; one with a picture can't be told (false).</summary>
    public static bool IsGiven(string type, string html, string? settings, CampusVirtualQuizAnswer answer)
    {
        if (type == "essay")
        {
            var shown = QuizReviewHtml.Parse(type, html, h => h).Response;
            return answer.Text is not { } text || (!text.Contains("<img", StringComparison.OrdinalIgnoreCase)
                && Words(shown.EssayHtml is { } essay ? MoodleText.HtmlToText(essay) : shown.Text ?? "") is var words
                && (words == Words(MoodleText.HtmlToText(QuizReviewHtml.AsParsed(text))) || words == Words(text)));
        }

        var question = QuizQuestionHtml.Parse(type, html, settings, h => h);
        return Held(question.Input, answer.Slot) is { } held && Fields(question, held) is { Problem: null, Fields: var now }
            && Fields(question, answer) is { Problem: null, Fields: var given }
            && now.Select(f => (f.Key, f.Value.Trim())).SequenceEqual(given.Select(f => (f.Key, f.Value.Trim())));
    }

    private static string Words(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The answer a question holds, as its controls show it; null for one that takes none, and for an essay.</summary>
    private static CampusVirtualQuizAnswer? Held(CampusVirtualQuizInput? input, int slot) => input?.Kind switch
    {
        CampusVirtualQuizInputKind.OneChoice => new(slot, 0, Choice: input.Options!.FirstOrDefault(o => o.Selected)?.Value),
        CampusVirtualQuizInputKind.SeveralChoices => new(slot, 0, Choices: [.. input.Options!.Where(o => o.Selected).Select(o => o.Value)]),
        CampusVirtualQuizInputKind.Text => new(slot, 0, Text: input.Text, Unit: input.Unit),
        CampusVirtualQuizInputKind.Matching => new(slot, 0, Parts: input.Stems!.Where(s => s.Value is not null).ToDictionary(s => s.Id, s => (IReadOnlyList<string>)[s.Value!])),
        CampusVirtualQuizInputKind.Ordering => new(slot, 0, Order: [.. input.Items!.Select(i => i.Key)]),
        CampusVirtualQuizInputKind.Gaps => new(slot, 0, Parts: input.Gaps!.ToDictionary(g => g.Id, g => g.Values)),
        _ => null,
    };

    /// <summary>A sequential page's description items, marked seen when the page is submitted (as Moodle's own page does).</summary>
    public static IEnumerable<KeyValuePair<string, string>> Seen(ParsedQuizQuestion question) =>
        question.Form is { } form && form.Hidden.TryGetValue("-seen", out var seen)
            ? [new(form.Field("-seen"), seen)]
            : [];

    public static KeyValuePair<string, string> SequenceCheck(QuizQuestionForm form) =>
        new(form.Field(":sequencecheck"), form.SequenceCheck.ToString(CultureInfo.InvariantCulture));
}
