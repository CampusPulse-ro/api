using Microsoft.AspNetCore.Http.HttpResults;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>The problems of <c>/me/campus-virtual/*</c> (CampusPulse-ro/api#86), each with its stable type.</summary>
public static class CampusVirtualProblems
{
    public static ProblemHttpResult NotConfigured() => Problems.Of(StatusCodes.Status503ServiceUnavailable, "campus-virtual-not-configured",
        "Campus Virtual isn't available", "This server has no key to keep Campus Virtual connections with.");

    public static ProblemHttpResult NotConnected() => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-not-connected",
        "Connect Campus Virtual", "Campus Virtual isn't connected to this account (never, or it was disconnected): connect it (the launch "
        + "flow, then PUT /me/campus-virtual).");

    public static ProblemHttpResult Reconnect() => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-reconnect",
        "Campus Virtual access expired", "Campus Virtual no longer accepts this account's connection (its access expires after 12 weeks): "
        + "connect again (the launch flow, then PUT /me/campus-virtual).");

    public static ProblemHttpResult TokenInvalid() => Problems.Of(StatusCodes.Status422UnprocessableEntity, "campus-virtual-token-invalid",
        "Not a Campus Virtual token", "The token isn't one Campus Virtual accepts: run the launch flow again.");

    public static ProblemHttpResult NeedsUpt() => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-needs-upt",
        "Link UPT first", "Campus Virtual can be connected only to an account with its UPT account linked.");

    public static ProblemHttpResult WrongAccount() => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-wrong-account",
        "Another Campus Virtual account", "This token belongs to a Campus Virtual account that isn't the UPT account linked to this "
        + "account. Sign in to Campus Virtual with the linked UPT account and connect again.");

    public static ProblemHttpResult Unavailable() => Problems.Of(StatusCodes.Status502BadGateway, "campus-virtual-unavailable",
        "Campus Virtual can't be reached", "Campus Virtual didn't answer, or not as Moodle does. Try again later.");

    /// <summary>On any problem of a request whose write, or an earlier one of its writes, may be on Campus Virtual.</summary>
    public const string MayBeWritten = "mayBeWritten";

    /// <summary>Campus Virtual didn't answer a write: it may have made it (<c>mayBeWritten</c>).</summary>
    public static ProblemHttpResult WriteUnknown() => Problems.Of(StatusCodes.Status502BadGateway, "campus-virtual-unavailable",
        "Campus Virtual can't be reached", "Campus Virtual didn't answer, so this may have been saved or not. Look before you send it again.",
        new Dictionary<string, object?> { [MayBeWritten] = true });

    /// <summary>The write was made; reading the page again after it failed.</summary>
    public static ProblemHttpResult Written() => Problems.Of(StatusCodes.Status502BadGateway, "campus-virtual-written",
        "Saved, but not read again", "Campus Virtual took it, but couldn't be read again just now. Don't send it again: load it again.");

    /// <summary>The write was made, and reading it back shows other answers than were sent, for these questions.</summary>
    public static ProblemHttpResult WrittenDiffers(IReadOnlyList<long> questionIds) => Problems.Of(StatusCodes.Status502BadGateway, "campus-virtual-written",
        "Sent, but not as you answered", $"Campus Virtual took it, but shows something else for {(questionIds.Count == 1 ? "one of your answers" : $"{questionIds.Count} of your answers")}. "
        + "It can't be sent again: check it on Campus Virtual, and tell your teacher if it matters.", new Dictionary<string, object?> { ["differs"] = questionIds });

    public static ProblemHttpResult Error(MoodleErrorException e) => Problems.Of(StatusCodes.Status502BadGateway, "campus-virtual-error",
        "Campus Virtual refused the request", e.MoodleMessage, new Dictionary<string, object?> { ["moodleError"] = e.ErrorCode });

    public static ProblemHttpResult ReviewUnavailable() => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-review-unavailable",
        "The review isn't open", "The quiz's review options don't show this attempt's review now.");

    public static ProblemHttpResult CannotBlockStaff() => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-cannot-block-staff",
        "Teaching staff can't be blocked", "Campus Virtual lets teaching staff message anyone, so blocking them changes nothing; nothing was sent.");

    public static ProblemHttpResult NotAllowed(CampusVirtualNotEditable? reason) => Problems.Of(StatusCodes.Status409Conflict,
        "campus-virtual-not-allowed", "Campus Virtual doesn't allow this now",
        "A fresh read of Campus Virtual says it wouldn't accept this change, so nothing was sent.",
        reason is null ? null : new Dictionary<string, object?> { ["reason"] = reason });

    public static ProblemHttpResult SubmissionChanged() => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-submission-changed",
        "Changed somewhere else", "The submission changed since it was read (another device, or Campus Virtual in a browser): read it "
        + "again. Nothing was sent.");

    /// <summary>409 <c>campus-virtual-not-allowed</c> with Moodle's own reason (a questionnaire closed, answered already) or
    /// the API's (a page that can't move that way).</summary>
    public static ProblemHttpResult NotAllowedBecause(string detail) => Problems.Of(StatusCodes.Status409Conflict,
        "campus-virtual-not-allowed", "Campus Virtual doesn't allow this now", detail);

    public static ProblemHttpResult QuestionnaireUnsupported() => Problems.Of(StatusCodes.Status409Conflict,
        "campus-virtual-questionnaire-unsupported", "Answered on Campus Virtual",
        "This questionnaire has a page CampusPulse can't show (a question type or layout it doesn't know): answer it on Campus Virtual.");

    public static ProblemHttpResult FeedbackUnsupported() => Problems.Of(StatusCodes.Status409Conflict,
        "campus-virtual-feedback-unsupported", "Answered on Campus Virtual",
        "This feedback activity has an item CampusPulse doesn't know (a captcha, another plugin's item): answer it on Campus Virtual.");

    public static ProblemHttpResult AttendanceUnsupported() => Problems.Of(StatusCodes.Status409Conflict,
        "campus-virtual-attendance-unsupported", "Opened on Campus Virtual",
        "This attendance's page isn't one CampusPulse can read (another version of the plugin): open it on Campus Virtual.");

    public static ProblemHttpResult InvalidInput(IReadOnlyList<CampusVirtualInputProblem> problems) => Problems.Of(
        StatusCodes.Status400BadRequest, "campus-virtual-invalid-input", "Not accepted by the activity's rules",
        "What was sent breaks the activity's rules (inputProblems), so nothing was written.",
        new Dictionary<string, object?> { ["inputProblems"] = problems });

    public static ProblemHttpResult ChoiceFull(long? optionId) => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-choice-full",
        "That option is full", "Its last place was taken first: choose another.",
        optionId is { } id ? new Dictionary<string, object?> { ["optionId"] = id } : null);

    public static ProblemHttpResult NoAccess(bool historyAvailable) => Problems.Of(StatusCodes.Status410Gone, "campus-virtual-no-access",
        "No access on Campus Virtual", historyAvailable
            ? "Campus Virtual no longer gives this student access to the course; what CampusPulse kept is in GET /me/campus-virtual/history/{courseId}."
            : "Campus Virtual doesn't give this student access to the course, and CampusPulse kept nothing of it.",
        new Dictionary<string, object?> { ["historyAvailable"] = historyAvailable });

    public static ProblemHttpResult LinkExpired() => Problems.Of(StatusCodes.Status403Forbidden, "campus-virtual-link-expired",
        "This file link has expired",
        "File links work for a few minutes: ask for a new one (POST /me/campus-virtual/files/{fileId}/link, or …/preview/link for a preview).");

    /// <summary>404 without a type of its own: an activity, file or kept course this student doesn't have.</summary>
    public static ProblemHttpResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found",
        detail: "Campus Virtual has no such thing for this student, or CampusPulse doesn't.");

    public static ProblemHttpResult QuizNotInApp(CampusVirtualQuizAttemptReason reason, IReadOnlyList<string> unsupportedTypes) => Problems.Of(
        StatusCodes.Status409Conflict, "campus-virtual-quiz-not-in-app", "Taken on Campus Virtual",
        "This quiz's attempt is taken on Campus Virtual (attemptReason), so nothing was sent.",
        new Dictionary<string, object?> { ["attemptReason"] = reason, ["unsupportedTypes"] = unsupportedTypes });

    public static ProblemHttpResult QuizNotAllowed(CampusVirtualQuizRefusal refusal, IReadOnlyList<string>? preventReasons = null) => Problems.Of(
        StatusCodes.Status409Conflict, "campus-virtual-quiz-not-allowed", "Not now in this attempt",
        preventReasons is { Count: > 0 } ? string.Join(" ", preventReasons) : "A fresh read says Campus Virtual wouldn't take this now, so nothing was sent.",
        preventReasons is null
            ? new Dictionary<string, object?> { ["refusal"] = refusal }
            : new Dictionary<string, object?> { ["refusal"] = refusal, ["preventReasons"] = preventReasons });

    /// <summary>The attempt's end is seconds away, or has passed and it waits for its hand-in: Moodle would end it at any other call.</summary>
    public static ProblemHttpResult QuizHandIn(DateTimeOffset endsAt, bool filesKept = false) => Problems.Of(
        StatusCodes.Status409Conflict, "campus-virtual-quiz-hand-in", "Hand the attempt in",
        "The attempt ends at endsAt, and Campus Virtual would end it at any other request, without the last answers. Nothing was saved now: keep the "
        + "answers and hand them in at endsAt with finish, timeUp: true.",
        new Dictionary<string, object?> { ["endsAt"] = endsAt, ["filesKept"] = filesKept });

    public static ProblemHttpResult QuizPasswordNeeded() => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-quiz-password-needed",
        "The quiz password is needed", "This quiz has a password: start (or continue) the attempt with it.");

    public static ProblemHttpResult QuizPasswordWrong() => Problems.Of(StatusCodes.Status422UnprocessableEntity, "campus-virtual-quiz-password-wrong",
        "That password isn't right", "Campus Virtual didn't accept the quiz password; nothing was started.");

    public static ProblemHttpResult QuizChanged(IReadOnlyList<int> slots) => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-quiz-changed",
        "Changed somewhere else", "These questions were saved somewhere else since they were read (another device, or Campus Virtual in a "
        + "browser): read them again. Nothing was sent.", new Dictionary<string, object?> { ["slots"] = slots });

    public static ProblemHttpResult WriteRefused(MoodleWriteRefusedException e) => Problems.Of(StatusCodes.Status422UnprocessableEntity,
        "campus-virtual-write-refused", "Campus Virtual didn't make the change",
        string.Join(" ", e.Reasons.Where(r => r.Length > 0)) is { Length: > 0 } detail ? detail : null,
        e.Changed ? new Dictionary<string, object?> { ["reasons"] = e.Reasons, ["changed"] = true } : new Dictionary<string, object?> { ["reasons"] = e.Reasons });
}

/// <summary>A problem found deep inside a Campus Virtual request (a quiz attempt's fresh read refusing it):
/// <see cref="CampusVirtualEndpoints.UseAsync{T}"/> answers it as it is.</summary>
public sealed class CampusVirtualProblemException(ProblemHttpResult problem) : Exception(problem.ProblemDetails.Title)
{
    public ProblemHttpResult Problem { get; } = problem;
}
