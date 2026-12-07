using Microsoft.AspNetCore.Http.HttpResults;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>The problems of <c>/me/campus-virtual/*</c> (CampusPulse-ro/api#86), each with its stable type.</summary>
public static class CampusVirtualProblems
{
    public static ProblemHttpResult NotConfigured() => Problems.Of(StatusCodes.Status503ServiceUnavailable, "campus-virtual-not-configured",
        "Campus Virtual isn't available", "This server has no key to keep Campus Virtual connections with.");

    public static ProblemHttpResult Reconnect() => Problems.Of(StatusCodes.Status409Conflict, "campus-virtual-reconnect",
        "Connect Campus Virtual", "There is no usable Campus Virtual connection: it was never made, was removed, or Campus Virtual no "
        + "longer accepts it (tokens expire after 12 weeks). Connect again (the launch flow, then PUT /me/campus-virtual).");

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

    public static ProblemHttpResult NotAllowed(CampusVirtualNotEditable? reason) => Problems.Of(StatusCodes.Status409Conflict,
        "campus-virtual-not-allowed", "Campus Virtual doesn't allow this now",
        "A fresh read of Campus Virtual says it wouldn't accept this change, so nothing was sent.",
        reason is null ? null : new Dictionary<string, object?> { ["reason"] = reason });

    public static ProblemHttpResult InvalidInput(IReadOnlyList<CampusVirtualInputProblem> problems) => Problems.Of(
        StatusCodes.Status400BadRequest, "campus-virtual-invalid-input", "Not accepted by the activity's rules",
        "What was sent breaks the activity's rules (inputProblems), so nothing was written.",
        new Dictionary<string, object?> { ["inputProblems"] = problems });

    public static ProblemHttpResult WriteRefused(MoodleWriteRefusedException e) => Problems.Of(StatusCodes.Status422UnprocessableEntity,
        "campus-virtual-write-refused", "Campus Virtual didn't make the change",
        string.Join(" ", e.Reasons.Where(r => r.Length > 0)) is { Length: > 0 } detail ? detail : null,
        new Dictionary<string, object?> { ["reasons"] = e.Reasons });
}
