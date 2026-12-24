namespace CampusPulse.Api;

/// <summary>A ProblemDetails <c>type</c> the API sends: the value, the statuses it comes with, and what it means.</summary>
public sealed record ProblemTypeInfo(string Type, IReadOnlyList<int> Statuses, string Meaning);

/// <summary>
/// Every ProblemDetails <c>type</c> the API sends, for the contract (<c>ProblemType</c> in /openapi/v1.json, #79). Our
/// own are stable slugs a client switches on. A problem written without one gets ASP.NET's link to its status's section
/// of RFC 9110 (a 404 "No such deadline", a 500, a 504): those are listed too, so the enum is the whole truth.
/// <c>ProblemTypesTests</c> fails when the code sends a type missing here, or this lists one the code no longer sends.
/// </summary>
public static class ProblemTypes
{
    private const string Rfc9110 = "https://tools.ietf.org/html/rfc9110#section-";

    public static readonly IReadOnlyList<ProblemTypeInfo> All =
    [
        // Any endpoint.
        new("invalid-request", [400], "The request doesn't match the contract: a body that is missing, isn't JSON or lacks a required "
            + "field, or a query parameter of the wrong type."),
        new("body-too-large", [413], "The request body is over the size limit (this API only takes small JSON bodies)."),
        new("rate-limited", [429], "Too many requests from this client (or one test notification a minute): wait Retry-After seconds."),
        new("account-gone", [404], "The token is valid but its account doesn't exist (deleted, maybe on another device): sign out."),

        // Sign-in and sessions.
        new("sign-in-unavailable", [503], "This server can't issue sessions (no signing key)."),
        new("refresh-invalid", [401], "The refresh token is unknown, expired, revoked or already used: sign out."),
        new("session-ended", [401], "The student ended this session, here or from another device: do what a sign-out does."),
        new("microsoft-unavailable", [503], "UPT sign-in isn't configured, or Microsoft's keys can't be loaded."),
        new("microsoft-token-invalid", [422], "The Microsoft token isn't a UPT access token for this app."),
        new("upt-previously-linked", [409], "The student unlinked this UPT account from an account: offer to reconnect it or make a new "
            + "one. Carries emailHint."),
        new("nothing-to-reconnect", [409], "The UPT account is linked, or was never unlinked: sign in with it instead."),
        new("account-uses-another-email", [409], "An account's email was changed away from this address. Carries emailHint and "
            + "uptLinked."),

        // Email codes.
        new("invalid-email", [400], "Not a plain email address."),
        new("invalid-code", [400], "The code is wrong, expired or used (the attempt counts). At /me/email/change/verify it is the new "
            + "address's code, with wrongCodes."),
        new("code-burned", [400], "The 5th wrong attempt: the code can't be used any more, ask for a new one."),
        new("invalid-current-code", [400], "At /me/email/change/verify: the current address's code is wrong, expired or used. With "
            + "wrongCodes."),
        new("current-code-burned", [400], "At /me/email/change/verify: the current address's code is burned. With wrongCodes."),
        new("current-code-required", [400], "At /me/email/change/verify: the account has no UPT linked, so currentCode is needed."),
        new("too-many-codes", [429], "Too many codes for this address: wait Retry-After seconds."),
        new("email-unavailable", [503], "No email can be sent: no sender, or sending failed (the code was withdrawn)."),

        // The account's sign-in methods and email.
        new("identity-in-use", [409], "That UPT account belongs to another CampusPulse account."),
        new("already-linked", [409], "The account has another UPT account linked."),
        new("last-sign-in-method", [409], "The account has no verified email, so UPT can't be unlinked."),
        new("session-unknown", [409], "The access token doesn't say which session it belongs to: refresh, then ask again."),
        new("link-code-required", [409], "Linking a UPT account needs a code from the account's email (emailHint)."),
        new("link-code-not-needed", [409], "UPT can be linked without a code, or is linked already."),
        new("unlink-code-required", [409], "The account's email changed recently: unlinking UPT needs a code from the address it had before (emailHint)."),
        new("unlink-code-not-needed", [409], "UPT can be unlinked without a code, or isn't linked."),
        new("unlink-too-soon", [409], "The account's email was added recently and there is no earlier address to send a code to: UPT can be unlinked from availableAt."),
        new("email-already-verified", [409], "The account has an email: change it with /me/email/change/*."),
        new("no-email", [409], "The account has no email to change: add one with /me/email/start."),
        new("email-unchanged", [409], "The address is the account's email already."),
        new("email-in-use", [409], "Another account signs in with this address."),
        new("email-changed", [409], "The account's email changed since the codes were sent: start again."),

        // Deadlines.
        new("invalid-deadline", [400], "A deadline field is out of range (title 1-200, course ≤ 200, notes ≤ 2000, dueAt 2000-2099)."),
        new("deadline-limit", [409], "The student has the most deadlines allowed."),

        // Campus Virtual (CampusPulse-ro/api#86).
        new("campus-virtual-not-configured", [503], "This server can't keep Campus Virtual connections (no key)."),
        new("campus-virtual-not-connected", [409], "Campus Virtual isn't connected (never, or the student disconnected it or unlinked UPT): "
            + "offer \"Connect\" (the launch flow, then PUT /me/campus-virtual)."),
        new("campus-virtual-reconnect", [409], "Campus Virtual refused the connection's token (it expired; the token is dropped): offer "
            + "\"Your access expired, connect again\" (the launch flow, then PUT /me/campus-virtual)."),
        new("campus-virtual-token-invalid", [422], "PUT /me/campus-virtual: not a token, or one Campus Virtual refuses."),
        new("campus-virtual-needs-upt", [409], "PUT /me/campus-virtual: the account has no UPT account linked: link it first."),
        new("campus-virtual-wrong-account", [409], "PUT /me/campus-virtual: the token's Campus Virtual account isn't the linked UPT account."),
        new("campus-virtual-unavailable", [502], "Campus Virtual can't be reached, or didn't answer as Moodle does. With mayBeWritten: true it "
            + "didn't answer a write, which it may have made: look before sending it again. Without it, nothing was written. "
            + "Any problem has mayBeWritten when an earlier write of the same request was made (a quiz page's answers, then the move)."),
        new("campus-virtual-written", [502], "The write was made; only reading the page again after it failed. Never send it again: show it as "
            + "done, and load the page again. With differs (question ids), a questionnaire was submitted and Campus Virtual shows other answers "
            + "than were sent for those questions: say so, with detail, instead of \"sent\"."),
        new("campus-virtual-error", [502], "Campus Virtual answered with an error: its code in moodleError, its message in detail."),
        new("campus-virtual-not-allowed", [409], "A fresh read says Campus Virtual wouldn't accept this write, so nothing was sent; reason says "
            + "why when it is known (not open, closed, submitted or answered, locked, or needsCampusVirtual: a part only Campus Virtual can "
            + "send)."),
        new("campus-virtual-choice-full", [409], "A choice option filled before the answer arrived (optionId, when one option was asked for): "
            + "choose another."),
        new("campus-virtual-review-unavailable", [409], "A quiz attempt's review isn't open now (the quiz's review options; the "
            + "quiz's attempts say whether and when it opens: reviewAvailable, reviewOpensAt)."),
        new("campus-virtual-cannot-block-staff", [409], "PUT /me/campus-virtual/people/{userId}/block: the person is teaching staff, "
            + "whom Campus Virtual never blocks (they may message anyone); nothing was sent."),
        new("campus-virtual-invalid-input", [400], "What was sent breaks the activity's rules (inputProblems), so nothing was written."),
        new("campus-virtual-write-refused", [422], "Campus Virtual answered the write but didn't make it: its reasons in reasons."),
        new("campus-virtual-no-access", [410], "Campus Virtual no longer gives this student access to the course (UPT unenrols past years); "
            + "historyAvailable: CampusPulse kept it (GET /me/campus-virtual/history/{courseId})."),
        new("campus-virtual-link-expired", [403], "A file link (GET /campus-virtual/files/{fileId}?exp=&sig=, or …/preview?…) is past its "
            + "expiry: ask for a new one (POST /me/campus-virtual/files/{fileId}/link, or …/preview/link)."),
        new("campus-virtual-quiz-not-in-app", [409], "The quiz's attempt is taken on Campus Virtual (attemptReason: Safe Exam Browser, a "
            + "question type the app doesn't draw (unsupportedTypes), a rule it doesn't handle, or the secure window where this server keeps "
            + "those on Campus Virtual); nothing was sent."),
        new("campus-virtual-quiz-not-allowed", [409], "A fresh read says Moodle wouldn't take this in the attempt now, so nothing was sent: "
            + "refusal says why (preventReasons: Moodle's own sentences when an attempt can't start)."),
        new("campus-virtual-quiz-password-needed", [409], "The quiz has a password and none is kept for this attempt: ask the student, then "
            + "POST /me/campus-virtual/quizzes/{cmid}/attempts with it (it continues the attempt)."),
        new("campus-virtual-quiz-password-wrong", [422], "Moodle didn't accept the quiz password; nothing was started."),
        new("conversion-unsupported", [422], "The office-file converter doesn't take this file: reason type (not one it converts), tooBig (over "
            + "50 MB) or passwordProtected. Offer the download."),
        new("conversion-failed", [422], "LibreOffice couldn't convert the file (reason load, crash or timeout); tried again once LibreOffice "
            + "changes. Offer the download."),
        new("conversion-unavailable", [503], "The converter can't be used right now: reason off (not running), busy (it stayed busy too "
            + "long), source (Campus Virtual didn't give the file), error (ours) or full (no room for students' own files). Offer the "
            + "download; asking again later starts afresh."),
        new("campus-virtual-watch-refused", [409], "POST /me/campus-virtual/watches: nothing to watch: reason open (it is open already), "
            + "closed, or limit (as many watches as allowed)."),
        new("conversion-limit", [429], "The student has as many files waiting (reason pending) or of their own kept (kept) as allowed: "
            + "wait Retry-After seconds."),
        new("campus-virtual-attendance-unsupported", [409], "An attendance page CampusPulse can't read (another plugin version): open it on "
            + "Campus Virtual."),
        new("campus-virtual-questionnaire-unsupported", [409], "A questionnaire page CampusPulse can't show (a question type or layout it "
            + "doesn't know): open the questionnaire on Campus Virtual."),
        new("campus-virtual-feedback-unsupported", [409], "A feedback activity page with an item CampusPulse doesn't know (a captcha, "
            + "another plugin's item): answer it on Campus Virtual."),
        new("campus-virtual-submission-changed", [409], "The submission isn't the version the client showed (modifiedAt), or changed while its "
            + "files were uploaded: read it again. Nothing was sent."),
        new("campus-virtual-quiz-hand-in", [409], "The attempt ends at endsAt, seconds away or already past, and any other request would end it without its last answers. "
            + "Nothing was saved. Keep the answers, wait for endsAt, then finish with timeUp: true and the answers not known to be saved (in a grace period: "
            + "with confirm). filesKept: these files go in with it."),
        new("campus-virtual-quiz-changed", [409], "These questions (slots) changed since the read the answers were given on (another device "
            + "or Campus Virtual in a browser saved them): read them again; nothing was sent."),

        // Problems written without a type of their own: ASP.NET links the status's section of RFC 9110. Read title and
        // detail for which one.
        new(Rfc9110 + "15.5.1", [400], "A 400 without a type of its own (a study group, subject offer, reminder time, push token or date "
            + "range that isn't valid; a list of file ids to link that is empty or too long)."),
        new(Rfc9110 + "15.5.5", [404], "A 404 without a type of its own (no such deadline, subject, room or study group; no timetable; no "
            + "such Campus Virtual assignment, activity, file or kept course, questionnaire or feedback page, submission or database; a file "
            + "link that isn't one this server signed)."),
        new(Rfc9110 + "15.6.1", [500], "An unexpected error (logged with requestId)."),
        new(Rfc9110 + "15.6.3", [502], "The push service couldn't be reached; or, from nginx in front of the API, the API is restarting "
            + "(a deploy) or can't be reached: try again after Retry-After seconds."),
        new(Rfc9110 + "15.6.5", [504], "The request took too long and was cancelled (or nginx in front of the API gave up waiting)."),
    ];
}
