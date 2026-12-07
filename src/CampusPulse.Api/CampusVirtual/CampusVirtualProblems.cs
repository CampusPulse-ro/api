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
        "This file link has expired", "File links work for a few minutes: ask for a new one (POST /me/campus-virtual/files/{fileId}/link).");

    /// <summary>404 without a type of its own: an activity, file or kept course this student doesn't have.</summary>
    public static ProblemHttpResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found",
        detail: "Campus Virtual has no such thing for this student, or CampusPulse doesn't.");

    public static ProblemHttpResult WriteRefused(MoodleWriteRefusedException e) => Problems.Of(StatusCodes.Status422UnprocessableEntity,
        "campus-virtual-write-refused", "Campus Virtual didn't make the change",
        string.Join(" ", e.Reasons.Where(r => r.Length > 0)) is { Length: > 0 } detail ? detail : null,
        new Dictionary<string, object?> { ["reasons"] = e.Reasons });
}
