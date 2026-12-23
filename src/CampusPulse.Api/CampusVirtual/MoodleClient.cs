using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>One student's use of Campus Virtual: who (for the usage log) and their token (never logged).
/// <see cref="Background"/>: the poller's or the watches' use, nobody looking: <see cref="MoodleClient"/> then refuses every
/// write and every read with a side effect (<see cref="MoodleFunctions.SideEffectReads"/>).
/// <see cref="Lane"/>: its calls' turn (<see cref="CampusVirtualTurns"/>) when it isn't the request's own.
/// <see cref="Writing"/>: how far its latest write got. <see cref="NotAfter"/>: a call whose turn comes at that time or later isn't sent
/// (<see cref="MoodleTooLateException"/>).</summary>
public sealed record MoodleSession(Guid UserId, string Token, long? SiteUserId = null, bool Background = false, CampusVirtualLane? Lane = null)
{
    public DateTimeOffset? NotAfter { get; init; }

    public CampusVirtualWriting Writing { get; } = new();

    public override string ToString() => $"MoodleSession {{ UserId = {UserId} }}"; // never the token
}

/// <summary>Moodle no longer accepts the token (<c>invalidtoken</c>): the student has to connect again. An
/// <c>accessexception</c> alone doesn't say so (<see cref="MoodleClient"/> asks once more).</summary>
public sealed class MoodleTokenRefusedException() : Exception("Campus Virtual refused the token.");

/// <summary>The call's turn came after <see cref="MoodleSession.NotAfter"/>: it wasn't sent.</summary>
public sealed class MoodleTooLateException() : Exception("The call would have come too late, so it wasn't sent.");

/// <summary>No answer from Campus Virtual, or not a Moodle answer: unreachable, timed out, an HTTP error, not JSON.
/// <see cref="Reason"/> is short and has no content in it.</summary>
public sealed class MoodleUnavailableException(string reason, Exception? inner = null)
    : Exception($"Campus Virtual couldn't be used: {reason}.", inner)
{
    public string Reason { get; } = reason;
}

/// <summary>Moodle answered with an error (<c>errorcode</c>, <c>exception</c>): <see cref="ErrorCode"/> is its slug,
/// <see cref="MoodleMessage"/> its message for people (the student's own data: never logged).</summary>
public sealed class MoodleErrorException(string errorCode, string? moodleMessage) : Exception($"Campus Virtual error: {errorCode}.")
{
    public string ErrorCode { get; } = errorCode;

    public string? MoodleMessage { get; } = moodleMessage;
}

/// <summary>Moodle answered a write but didn't make the change: <c>status: false</c>, or warnings (their texts, as
/// plain text).</summary>
public sealed class MoodleWriteRefusedException(IReadOnlyList<string> reasons, bool changed = false) : Exception("Campus Virtual didn't make the change.")
{
    public IReadOnlyList<string> Reasons { get; } = reasons;

    /// <summary>Moodle refused, yet what was there may have changed (it saves a submission part by part): it must be read again.</summary>
    public bool Changed { get; } = changed;
}

/// <summary>A file sent for upload ended before the size it was declared with.</summary>
public sealed class UploadTooShortException(string fileName) : IOException($"{fileName} is shorter than declared.")
{
    public string FileName { get; } = fileName;
}

/// <summary>
/// Calls Campus Virtual (Moodle's REST web service at <c>CampusVirtual:BaseUrl</c>, <c>https://cv.upt.ro</c> by default)
/// with a student's token, only through the allow-lists in <see cref="MoodleFunctions"/>: a function on neither list, or
/// a write called as a read, throws before anything goes out. Moodle reports errors as HTTP 200 with
/// <c>{exception, errorcode, message}</c>; those become <see cref="MoodleErrorException"/>, or
/// <see cref="MoodleTokenRefusedException"/> for a token it no longer accepts. Reads keep their <c>warnings</c> (a list
/// answer warns about courses it skipped, as mobile always read it); writes treat <c>status: false</c> and any warning as
/// a failure (<see cref="MoodleWriteRefusedException"/>).
/// <para><c>accessexception</c> is Moodle's answer to an expired token (which it deletes at that moment) and also when the web
/// service is off, or doesn't have that function: the token is asked about once (<see cref="AccessRefusedAsync"/>), so a
/// change of the site's settings doesn't cost every student their connection (CampusPulse-ro/api#157).</para>
/// <para>Every call is logged once, at Information, as the usage log (#86): the account id, the function, the outcome
/// and how long it took. Never the token, the parameters or the answer.</para>
/// <para><b>A write that has begun is finished</b> (CampusPulse-ro/api#176): neither the request's time limit, which ends there, nor
/// the client going away cuts it off; its own time limit does. The reads after it have <see cref="CampusVirtualWriting.ReadAgain"/>
/// together.</para>
/// <para>Like the other outside services it sets no proxy of its own (<see cref="HttpClient.DefaultProxy"/>: on the Pi,
/// <c>HTTPS_PROXY</c>, whose allow-list has <c>cv.upt.ro:443</c>).</para>
/// </summary>
public sealed partial class MoodleClient(HttpClient http, IOptions<CampusVirtualOptions> options, ILogger<MoodleClient> logger,
    CampusVirtualTurns? turns = null, IHttpClientFactory? clients = null, IHttpContextAccessor? request = null, CampusVirtualKept? kept = null,
    TimeProvider? time = null)
{
    /// <summary>The client downloads go out with: connections of their own, so large files never hold the ones calls need.</summary>
    public const string Downloads = "campus-virtual-downloads";

    public const string RestPath = "webservice/rest/server.php";
    public const string UploadPath = "webservice/upload.php";

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { "wstoken", "wsfunction", "moodlewsrestformat" };
    private const string InvalidToken = "invalidtoken";
    private const string AccessException = "accessexception";

    /// <summary>A read (<see cref="MoodleFunctions.Read"/>): Moodle's answer, or an exception as above.</summary>
    public async Task<JsonElement> ReadAsync(MoodleSession session, string function, MoodleParams? parameters,
        CancellationToken cancellationToken)
    {
        Allow(function, MoodleFunctions.Read, "read");
        if (function == MoodleFunctions.OwnUser && !IsOneUserById(parameters))
        {
            throw new InvalidOperationException($"{function} is allowed only as field=id with one user id (the token's own).");
        }

        if (function == MoodleFunctions.ChoiceGroupOptions && parameters?.Pairs is not [{ Key: "choicegroupid" }, { Key: "userid" }])
        {
            throw new InvalidOperationException($"{function} is allowed only through {nameof(ReadChoiceGroupOptionsAsync)} (the token's own user).");
        }

        if (function == MoodleFunctions.ActivityAllowedGroups && parameters?.Pairs is not [{ Key: "cmid" }])
        {
            throw new InvalidOperationException($"{function} is allowed only with cmid (Moodle then answers for the token's own user).");
        }

        if (function == MoodleFunctions.Comments && !IsSubmissionCommentArea(parameters, ""))
        {
            throw new InvalidOperationException($"{function} is allowed only for assignment submission comments.");
        }

        CheckQuizAttemptCall(function, parameters);
        if (function == MoodleFunctions.MobileContent)
        {
            MobileContent.Check(parameters, write: false);
        }

        return await CallAsync(session, function, parameters, write: false, cancellationToken);
    }

    /// <summary>A group choice's options for the token's own Moodle account (<paramref name="siteUserId"/>, from
    /// <c>core_webservice_get_site_info</c>): the only way <see cref="MoodleFunctions.ChoiceGroupOptions"/> goes out.</summary>
    public Task<JsonElement> ReadChoiceGroupOptionsAsync(MoodleSession session, long choiceGroupId, long siteUserId,
        CancellationToken cancellationToken) =>
        ReadAsync(session, MoodleFunctions.ChoiceGroupOptions, new MoodleParams().Add("choicegroupid", choiceGroupId).Add("userid", siteUserId),
            cancellationToken);

    /// <summary>The parameters of the submission-comments area: <c>component</c> <c>assignsubmission_comments</c> and
    /// <c>area</c> <c>submission_comments</c> (each comment's own, with <paramref name="prefix"/>), at module level.</summary>
    private static bool IsSubmissionCommentArea(MoodleParams? parameters, string prefix)
    {
        var fields = parameters?.Pairs.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(p => prefix.Length == 0 ? p.Key : p.Key[prefix.Length..].TrimEnd(']'), p => p.Value, StringComparer.Ordinal);
        return fields is not null && fields.GetValueOrDefault("component") == "assignsubmission_comments"
            && fields.GetValueOrDefault("area") == "submission_comments" && fields.GetValueOrDefault("contextlevel") == "module";
    }

    /// <summary>The email of the token's own Moodle account (<paramref name="siteUserId"/>, from
    /// <c>core_webservice_get_site_info</c>), or null when Moodle doesn't give one.</summary>
    public async Task<string?> ReadOwnEmailAsync(MoodleSession session, long siteUserId, CancellationToken cancellationToken) =>
        await ReadOwnUserAsync(session, siteUserId, cancellationToken) is { } user && MoodleJson.String(user, "email") is { } email
        && email.Trim().Length > 0
            ? email.Trim()
            : null;

    /// <summary>The token's own Moodle account's record (<paramref name="siteUserId"/>), or null when Moodle gives none.</summary>
    public async Task<JsonElement?> ReadOwnUserAsync(MoodleSession session, long siteUserId, CancellationToken cancellationToken)
    {
        var users = await ReadAsync(session, MoodleFunctions.OwnUser,
            new MoodleParams().Add("field", "id").AddList("values", [siteUserId]), cancellationToken);
        return users.ValueKind == JsonValueKind.Array
            && users.EnumerateArray().FirstOrDefault(u => MoodleJson.Number(u, "id") == siteUserId) is { ValueKind: JsonValueKind.Object } user
                ? user
                : null;
    }

    /// <summary><c>field=id</c> and exactly one positive id: the only shape <see cref="MoodleFunctions.OwnUser"/> goes out
    /// in.</summary>
    private static bool IsOneUserById(MoodleParams? parameters) =>
        parameters?.Pairs is [{ Key: "field", Value: "id" }, { Key: "values[0]", Value: var id }]
        && long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0;

    /// <summary>A write (<see cref="MoodleFunctions.Write"/>): Moodle's answer when it made the change; any warning or
    /// <c>status: false</c> throws <see cref="MoodleWriteRefusedException"/>. Only after the caller checked, from a fresh
    /// read, that Moodle allows it and the input fits.</summary>
    public async Task<JsonElement> WriteAsync(MoodleSession session, string function, MoodleParams parameters,
        CancellationToken cancellationToken)
    {
        Allow(function, MoodleFunctions.Write, "write");
        if (function == MoodleFunctions.AddComments
            && (parameters.Pairs.Any(p => !p.Key.StartsWith("comments[0][", StringComparison.Ordinal)) || !IsSubmissionCommentArea(parameters, "comments[0][")))
        {
            throw new InvalidOperationException($"{function} is allowed only for one comment on an assignment submission.");
        }

        if (function == MoodleFunctions.QuizViewAttempt)
        {
            throw new InvalidOperationException($"{function} is allowed only through {nameof(MoveQuizAttemptForwardAsync)}.");
        }

        CheckQuizAttemptCall(function, parameters);
        if (function == MoodleFunctions.MobileContent)
        {
            MobileContent.Check(parameters, write: true);
        }

        CheckActivityWrite(function, parameters);
        return await CallAsync(session, function, parameters, write: true, cancellationToken);
    }

    /// <summary>
    /// Moves the student's sequential quiz attempt <paramref name="attemptId"/> to <paramref name="page"/>
    /// (<see cref="MoodleFunctions.QuizViewAttempt"/>, the one <c>*_view_*</c> call allowed: nothing else moves a sequential
    /// attempt's current page). Only after a fresh read showed the attempt on the page before <paramref name="page"/>, so a
    /// sequential attempt only ever moves forward, one page at a time; <paramref name="parameters"/> carries the quiz password
    /// when the quiz has one.
    /// </summary>
    public Task<JsonElement> MoveQuizAttemptForwardAsync(MoodleSession session, long attemptId, int page, MoodleParams? password,
        CancellationToken cancellationToken)
    {
        Allow(MoodleFunctions.QuizViewAttempt, MoodleFunctions.Write, "write");
        var parameters = new MoodleParams().Add("attemptid", attemptId).Add("page", page);
        foreach (var pair in password?.Pairs ?? [])
        {
            parameters.Add(pair.Key, pair.Value);
        }

        CheckQuizAttemptCall(MoodleFunctions.QuizViewAttempt, parameters);
        return CallAsync(session, MoodleFunctions.QuizViewAttempt, parameters, write: true, cancellationToken);
    }

    /// <summary>The parameters each quiz attempt function may go out with: its ids, the quiz password as the only preflight
    /// data, and answers only as a question's own fields (<c>q&lt;usage&gt;:&lt;slot&gt;_…</c>, never <c>:flagged</c>: flags go
    /// through <see cref="MoodleFunctions.UpdateQuestionFlag"/> alone). Never <c>forcenew</c>, never a page's redo or any other
    /// form field Moodle reads from a whole page post.</summary>
    private static void CheckQuizAttemptCall(string function, MoodleParams? parameters)
    {
        string[]? fixedKeys = function switch
        {
            MoodleFunctions.QuizStartAttempt => ["quizid"],
            MoodleFunctions.QuizAttemptData or MoodleFunctions.QuizViewAttempt => ["attemptid", "page"],
            MoodleFunctions.QuizAttemptSummary => ["attemptid"],
            MoodleFunctions.QuizSaveAttempt => ["attemptid"],
            MoodleFunctions.QuizProcessAttempt => ["attemptid", "finishattempt", "timeup"],
            MoodleFunctions.UpdateQuestionFlag => ["qubaid", "questionid", "qaid", "slot", "checksum", "newstate"],
            _ => null,
        };
        if (fixedKeys is null)
        {
            return;
        }

        var pairs = parameters?.Pairs ?? [];
        var keys = pairs.Select(p => p.Key).ToList();
        var takesData = function is MoodleFunctions.QuizSaveAttempt or MoodleFunctions.QuizProcessAttempt;
        var takesPassword = function != MoodleFunctions.UpdateQuestionFlag;
        var ok = fixedKeys.All(k => keys.Count(x => x == k) == 1);
        var data = 0;
        foreach (var (key, value) in pairs)
        {
            if (fixedKeys.Contains(key, StringComparer.Ordinal))
            {
                continue;
            }

            if (takesPassword && ((key == "preflightdata[0][name]" && value == "quizpassword") || key == "preflightdata[0][value]"))
            {
                continue;
            }

            if (takesData && QuizDataKey().Match(key) is { Success: true } match)
            {
                // data[i][name] is a question field (never its flag); data[i][value] follows its own name.
                ok &= match.Groups[2].Value == "name"
                    ? QuizFieldName().IsMatch(value) && match.Groups[1].Value == data.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : keys.Contains($"data[{match.Groups[1].Value}][name]");
                data += match.Groups[2].Value == "name" ? 1 : 0;
                continue;
            }

            ok = false;
        }

        if (!ok || keys.Contains("preflightdata[0][name]") != keys.Contains("preflightdata[0][value]"))
        {
            throw new InvalidOperationException($"{function} is allowed only with its ids, the quiz password and the questions' own fields.");
        }
    }

    [GeneratedRegex(@"^data\[(\d+)\]\[(name|value)\]$")]
    private static partial Regex QuizDataKey();

    /// <summary>The parameters a feedback page save and a database entry may go out with (CampusPulse-ro/api#103): their own ids
    /// (each once), and the items' or fields' values in Moodle's list form, numbered from 0 in order. A feedback answer's name is
    /// an item's field; a database value names its field by number, and a part of it (<c>subfield</c>) only among the parts the
    /// API fills. Never a course (a site feedback's), a group, or anything else.</summary>
    private static void CheckActivityWrite(string function, MoodleParams parameters)
    {
        (string[] Ids, string List)? rule = function switch
        {
            MoodleFunctions.FeedbackProcessPage => (["feedbackid", "page", "goprevious"], "responses"),
            MoodleFunctions.DatabaseAddEntry => (["databaseid"], "data"),
            _ => null,
        };
        if (rule is null)
        {
            return;
        }

        var (ids, list) = rule.Value;

        var feedback = function == MoodleFunctions.FeedbackProcessPage;
        var ok = ids.All(k => parameters.Pairs.Count(p => p.Key == k) == 1 && IdValue().IsMatch(parameters.Pairs.First(p => p.Key == k).Value));
        var next = 0;
        foreach (var (key, value) in parameters.Pairs.Where(p => !ids.Contains(p.Key)))
        {
            var m = ListKey().Match(key);
            if (!ok || !m.Success || m.Groups[1].Value != list || !int.TryParse(m.Groups[2].ValueSpan, out var index) || index > next)
            {
                ok = false;
                break;
            }

            ok = (m.Groups[3].Value, feedback) switch
            {
                ("name", true) => FeedbackResponseName().IsMatch(value),
                ("value", _) => true,
                ("fieldid", false) => IdValue().IsMatch(value),
                ("subfield", false) => value is "" or "content1" or "itemid" or "day" or "month" or "year",
                _ => false,
            };
            if (index == next && m.Groups[3].Value is "name" or "fieldid")
            {
                next++;
            }
        }

        if (!ok)
        {
            throw new InvalidOperationException($"{function} is allowed only with its own ids and the items' values.");
        }
    }

    [GeneratedRegex(@"^(responses|data)\[(\d{1,4})\]\[(name|value|fieldid|subfield)\]$")]
    private static partial Regex ListKey();

    [GeneratedRegex(@"^[0-9]{1,10}$")]
    private static partial Regex IdValue();

    /// <summary>A feedback item's field: <c>multichoice_12</c>, a checkbox <c>multichoice_12[3]</c>, <c>numeric_8</c>…</summary>
    [GeneratedRegex(@"^(multichoice|multichoicerated|numeric|textfield|textarea)_[0-9]{1,10}(\[[0-9]{1,3}\])?$")]
    private static partial Regex FeedbackResponseName();

    /// <summary>A question's own field (<c>q99:2_answer</c>, <c>q99:2_:sequencecheck</c>, <c>q99:9_answer:itemid</c>,
    /// <c>q104:1_-submit</c>), never its flag.</summary>
    [GeneratedRegex(@"^q\d+:\d+_(?!:flagged$)[A-Za-z0-9_:\-]{1,64}$")]
    private static partial Regex QuizFieldName();

    /// <summary>
    /// Streams one file of exactly <paramref name="length"/> bytes into the student's private draft area
    /// <paramref name="itemId"/> (<c>/webservice/upload.php</c>), with its Content-Length known so Moodle gets a plain
    /// upload. Nothing is submitted: a draft area becomes part of a submission only through
    /// <see cref="MoodleFunctions.SaveSubmission"/>. The caller has checked the file against the assignment's type and
    /// size limits. It is stored under <see cref="MoodleText.FileName"/>; a file Moodle leaves out (one with that name is there
    /// already, it is over the site's limit) throws <see cref="MoodleWriteRefusedException"/> with its reason, so nothing is saved
    /// without it. A <paramref name="content"/> shorter than <paramref name="length"/> throws
    /// <see cref="UploadTooShortException"/>; one that is longer is left with the rest unread (the caller checks).
    /// </summary>
    public async Task UploadDraftFileAsync(MoodleSession session, long itemId, string fileName, string? contentType, Stream content,
        long length, CancellationToken cancellationToken)
    {
        fileName = MoodleText.FileName(fileName);
        Allow(MoodleFunctions.DraftUpload, MoodleFunctions.Write, "write");
        CheckBackground(session, MoodleFunctions.DraftUpload, write: true);
        session.Writing.Begin(); // a draft is nothing written yet
        // The file's name goes as raw UTF-8 in filename="…", as browsers send it: Moodle (PHP) reads only that parameter,
        // and stores the RFC 2047 form .NET writes for any non-ASCII name (=?utf-8?B?…?=) literally (found on the lab).
        using var form = new MultipartContent("form-data")
        {
            HeaderEncodingSelector = (header, _) => header == "Content-Disposition" ? Encoding.UTF8 : null,
        };
        form.Add(FormField("token", session.Token));
        form.Add(FormField("filearea", "draft"));
        form.Add(FormField("itemid", itemId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var file = new ExactLengthContent(content, length, fileName);
        file.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out var type) ? type : new MediaTypeHeaderValue("application/octet-stream");
        file.Headers.TryAddWithoutValidation("Content-Disposition", $"form-data; name=\"file_1\"; filename=\"{MultipartFileName(fileName)}\"");
        form.Add(file);

        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.UploadTimeoutSeconds));
            var body = await SendAsync(session, new HttpRequestMessage(HttpMethod.Post, UploadPath) { Content = form }, timeout.Token,
                cancellationToken, e => outcome = e);
            if (ErrorOf(body) is { } error)
            {
                outcome = OutcomeOf(error);
                throw error is MoodleErrorException { ErrorCode: AccessException } refusal
                    ? await AccessRefusedAsync(session, refusal, cancellationToken)
                    : error;
            }

            // Moodle answers a list of the stored files; anything else stored nothing.
            if (body.ValueKind != JsonValueKind.Array || body.GetArrayLength() == 0)
            {
                outcome = "refused";
                throw new MoodleWriteRefusedException([]);
            }

            // A file it didn't store comes in that same list, with an error instead (upload.php; measured).
            var errors = body.EnumerateArray().Where(f => Text(f, "error") is not null || Text(f, "errortype") is not null).ToList();
            if (errors.Count > 0)
            {
                outcome = "refused " + (Text(errors[0], "errortype") is { } reason && ErrorCodeShape().IsMatch(reason) ? reason : "unknown");
                throw new MoodleWriteRefusedException([.. errors.Select(e => MoodleText.Plain(Text(e, "error") ?? ""))]);
            }
        }
        catch (Exception e) when (TooShort(e) is { } tooShort)
        {
            outcome = "too-short";
            throw tooShort;
        }
        finally
        {
            LogCall(logger, MoodleFunctions.DraftUpload, session.UserId, outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private static StringContent FormField(string name, string value)
    {
        var field = new StringContent(value);
        field.Headers.TryAddWithoutValidation("Content-Disposition", $"form-data; name=\"{name}\"");
        return field;
    }

    /// <summary>A file name for a multipart <c>filename="…"</c>, as browsers write it (the HTML form encoding): UTF-8 as
    /// it is, with <c>"</c>, CR and LF percent-encoded.</summary>
    public static string MultipartFileName(string name) =>
        name.Replace("\"", "%22", StringComparison.Ordinal).Replace("\r", "%0D", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal);

    private static UploadTooShortException? TooShort(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is UploadTooShortException tooShort)
            {
                return tooShort;
            }
        }

        return null;
    }

    /// <summary>Nobody is looking at a background session (the poller, the watches): it never writes, and never makes a read
    /// that records something on Campus Virtual for the student (CampusPulse-ro/api#112).</summary>
    private static void CheckBackground(MoodleSession session, string function, bool write)
    {
        if (session.Background && (write || MoodleFunctions.SideEffectReads.ContainsKey(function)))
        {
            throw new InvalidOperationException(write
                ? $"{function} is a write: never from the background."
                : $"{function} {MoodleFunctions.SideEffectReads[function]}: only from the student's own request, never from the background.");
        }
    }

    private static void Allow(string function, IReadOnlySet<string> list, string listName)
    {
        // Checked at every call: the lists are the contract with the student, and a function can't be smuggled past them.
        if (!list.Contains(function))
        {
            throw new InvalidOperationException($"{function} is not on the Campus Virtual {listName} allow-list.");
        }

        if (MoodleFunctions.IsNever(function))
        {
            throw new InvalidOperationException($"{function} is never allowed.");
        }
    }

    /// <summary>What an <c>accessexception</c> means, by asking who the token is once: <see cref="MoodleTokenRefusedException"/>
    /// when Moodle doesn't know it (any more), <paramref name="refusal"/> itself when the token works (that function isn't open to
    /// it), <see cref="MoodleUnavailableException"/> when nothing is (the web service is off).</summary>
    private async Task<Exception> AccessRefusedAsync(MoodleSession session, MoodleErrorException refusal, CancellationToken cancellationToken)
    {
        try
        {
            await CallAsync(session, MoodleFunctions.SiteInfo, null, write: false, cancellationToken, ask: false);
            return refusal;
        }
        catch (Exception e) when (e is MoodleTokenRefusedException or MoodleUnavailableException)
        {
            return e;
        }
        catch (MoodleErrorException e)
        {
            return new MoodleUnavailableException("access refused", e);
        }
    }

    private async Task<JsonElement> CallAsync(MoodleSession session, string function, MoodleParams? parameters, bool write,
        CancellationToken cancellationToken, bool ask = true)
    {
        CheckBackground(session, function, write);
        // Functions that act as a user take that user's id: only ever the token's own (MoodleFunctions.ActingUser).
        if (MoodleFunctions.ActingUser.TryGetValue(function, out var own)
            && (session.SiteUserId is not { } me || parameters?.Pairs.FirstOrDefault(p => p.Key == own).Value
                != me.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        {
            throw new InvalidOperationException($"{function} is allowed only with {own} = the token's own user.");
        }

        var fields = new List<KeyValuePair<string, string>>();
        foreach (var pair in parameters?.Pairs ?? [])
        {
            if (Reserved.Contains(pair.Key) || Reserved.Any(r => pair.Key.StartsWith(r + "[", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"{pair.Key} can't be passed as a parameter.");
            }

            fields.Add(pair);
        }

        fields.Add(new("wstoken", session.Token));
        fields.Add(new("wsfunction", function));
        fields.Add(new("moodlewsrestformat", "json"));

        if (write)
        {
            cancellationToken.ThrowIfCancellationRequested();
            request?.HttpContext?.Features.Get<IHttpRequestTimeoutFeature>()?.DisableTimeout();
            session.Writing.Begin();
            cancellationToken = CancellationToken.None;
        }

        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(session.Writing.TimeFor(TimeSpan.FromSeconds(options.Value.CallTimeoutSeconds)));
            using var content = new FormUrlEncodedContent(fields);
            var body = await SendAsync(session, new HttpRequestMessage(HttpMethod.Post, RestPath) { Content = content }, timeout.Token,
                cancellationToken, e => outcome = e, write);
            if (write)
            {
                session.Writing.Answered();
            }

            if (ErrorOf(body) is { } error)
            {
                outcome = OutcomeOf(error);
                throw ask && error is MoodleErrorException { ErrorCode: AccessException } refusal
                    ? await AccessRefusedAsync(session, refusal, cancellationToken)
                    : error;
            }

            if (write && WriteRefusal(body) is { } refused)
            {
                outcome = "refused";
                throw refused;
            }

            if (write)
            {
                session.Writing.Done();
            }

            return body;
        }
        finally
        {
            LogCall(logger, function, session.UserId, outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (write && !function.StartsWith("core_message_", StringComparison.Ordinal))
            {
                kept?.Forget(session.UserId); // made or not known: their progress may have moved
            }
        }
    }

    /// <summary>Sends and reads the JSON answer. Anything that isn't one is <see cref="MoodleUnavailableException"/>
    /// (<paramref name="setOutcome"/> says which); the caller's own cancellation (the client went away) propagates.</summary>
    private async Task<JsonElement> SendAsync(MoodleSession session, HttpRequestMessage message, CancellationToken timeout,
        CancellationToken caller, Action<string> setOutcome, bool write = false)
    {
        using (message)
        {
            try
            {
                await WaitForTurnAsync(session, timeout, setOutcome);
                if (session.NotAfter is { } last && (time ?? TimeProvider.System).GetUtcNow() >= last)
                {
                    setOutcome("not sent, too late");
                    throw new MoodleTooLateException();
                }

                if (write)
                {
                    session.Writing.Sent();
                }

                using var response = await http.SendAsync(message, HttpCompletionOption.ResponseContentRead, timeout);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    var status = (int)response.StatusCode;
                    setOutcome($"http-{status}");
                    throw new MoodleUnavailableException($"HTTP {status}");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(timeout);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout);
                return document.RootElement.Clone();
            }
            catch (JsonException e)
            {
                setOutcome("not-json");
                throw new MoodleUnavailableException("not a Moodle answer", e);
            }
            catch (OperationCanceledException e) when (!caller.IsCancellationRequested)
            {
                setOutcome("timeout");
                throw new MoodleUnavailableException("timed out", e);
            }
            catch (OperationCanceledException)
            {
                setOutcome("cancelled");
                throw;
            }
            catch (HttpRequestException e) when (TooShort(e) is null)
            {
                setOutcome("unreachable");
                throw new MoodleUnavailableException("unreachable", e);
            }
        }
    }

    /// <summary>The lane of this session's calls: its own, the background's, or the request's.</summary>
    private CampusVirtualLane LaneOf(MoodleSession session) =>
        session.Lane ?? (session.Background ? CampusVirtualLane.Background
            : request?.HttpContext is { } context ? CampusVirtualLaneMetadata.Of(context) : CampusVirtualLane.Reading);

    /// <summary>Waits for this call's turn (<see cref="CampusVirtualTurns"/>): every student's calls together, so UPT's server
    /// never gets more than <c>CampusVirtual:MaxCallsPerSecond</c> from us.</summary>
    private async Task WaitForTurnAsync(MoodleSession session, CancellationToken timeout, Action<string> setOutcome)
    {
        if (turns is not null && !await turns.WaitAsync(session.UserId, LaneOf(session), timeout))
        {
            setOutcome("busy");
            throw new MoodleUnavailableException("too many calls waiting");
        }
    }

    /// <summary>
    /// Fetches a Campus Virtual file (<c>/webservice/pluginfile.php/…</c>, <paramref name="sitePath"/> relative to the site,
    /// as <see cref="CampusVirtualFiles"/> keeps it) with the student's token, passing <paramref name="range"/> and
    /// <paramref name="ifNoneMatch"/> through. Only after the headers arrive: the caller streams the body and disposes the
    /// answer. Campus Virtual answers a refused token with HTTP 200 and a JSON body, so a JSON answer is read as one (a
    /// file that really is JSON is not served from here: its type says so). An answer that doesn't name the file, as Moodle's always do,
    /// isn't the file (a page of the web server's or a proxy's): Campus Virtual can't be reached. The token travels in the query string Moodle
    /// requires; this client logs no URLs (<see cref="CampusVirtualSetup"/>), and the usage line names no file.
    /// </summary>
    public async Task<HttpResponseMessage> GetFileAsync(MoodleSession session, string sitePath, string? range, string? ifNoneMatch,
        CancellationToken cancellationToken)
    {
        Allow(MoodleFunctions.FileDownload, MoodleFunctions.Read, "read");
        if (!CampusVirtualFiles.IsPluginFilePath(sitePath))
        {
            throw new InvalidOperationException("Only /webservice/pluginfile.php/ paths are fetched.");
        }

        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";
        HttpResponseMessage? response = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.CallTimeoutSeconds));
            var separator = sitePath.Contains('?', StringComparison.Ordinal) ? '&' : '?';
            using var message = new HttpRequestMessage(HttpMethod.Get, sitePath.TrimStart('/') + separator + "token=" + Uri.EscapeDataString(session.Token));
            if (!string.IsNullOrEmpty(range))
            {
                message.Headers.TryAddWithoutValidation("Range", range);
            }

            if (!string.IsNullOrEmpty(ifNoneMatch))
            {
                message.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            }

            try
            {
                await WaitForTurnAsync(session, timeout.Token, e => outcome = e);
                // A file a save copies (the student waits on it) goes with the calls, never behind other people's downloads.
                var client = LaneOf(session) == CampusVirtualLane.Action || clients is null ? http : clients.CreateClient(Downloads);
                response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            }
            catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                outcome = outcome == "busy" ? outcome : "timeout";
                throw new MoodleUnavailableException("timed out", e);
            }
            catch (HttpRequestException e)
            {
                outcome = "unreachable";
                throw new MoodleUnavailableException("unreachable", e);
            }

            var status = (int)response.StatusCode;
            // Moodle answers an error as JSON without a Content-Disposition (HTTP 200 for a refused token, 404 for a missing
            // file); a file always comes with one, a course's own .json too (measured on the lab, 2026-12-07). So only an
            // answer without it, shaped as Moodle's error ({errorcode, error | exception}), is an error.
            if (response.Content.Headers.ContentType?.MediaType is "application/json" && response.Content.Headers.ContentDisposition is null
                && status is 200 or 404)
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
                JsonElement body;
                try
                {
                    body = JsonDocument.Parse(bytes).RootElement.Clone();
                }
                catch (JsonException e)
                {
                    outcome = "not-json";
                    throw new MoodleUnavailableException("not a Moodle answer", e);
                }

                if (ErrorOf(body) is { } error)
                {
                    outcome = OutcomeOf(error);
                    throw error is MoodleErrorException { ErrorCode: AccessException } refusal
                        ? await AccessRefusedAsync(session, refusal, cancellationToken)
                        : error;
                }

                // Not an error after all: the file, from the bytes already read.
                var file = new ByteArrayContent(bytes);
                foreach (var header in response.Content.Headers)
                {
                    file.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                response.Content = file;
            }

            if (status is not (200 or 206 or 304))
            {
                outcome = $"http-{status}";
                throw status is >= 400 and < 500
                    ? new MoodleErrorException(status == 404 ? "filenotfound" : $"http_{status}", null)
                    : new MoodleUnavailableException($"HTTP {status}");
            }

            // By the header's presence: a name with diacritics comes as raw bytes, which .NET doesn't parse. Only Flash files have none.
            if (status is 200 or 206 && !response.Content.Headers.Contains("Content-Disposition")
                && response.Content.Headers.ContentType?.MediaType is not "application/x-shockwave-flash")
            {
                outcome = "not-a-file";
                throw new MoodleUnavailableException("not a file");
            }

            var answer = response;
            response = null; // the caller owns it now
            return answer;
        }
        finally
        {
            response?.Dispose();
            LogCall(logger, MoodleFunctions.FileDownload, session.UserId, outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    /// <summary>Moodle's error answer as an exception, or null when it isn't one. Errors come as HTTP 200 with
    /// <c>errorcode</c> (and <c>exception</c>, <c>message</c>; upload.php: <c>error</c>).</summary>
    private static Exception? ErrorOf(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !(body.TryGetProperty("errorcode", out _) || body.TryGetProperty("exception", out _)))
        {
            return null;
        }

        var errorCode = body.TryGetProperty("errorcode", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : "unknown";
        if (errorCode == InvalidToken)
        {
            return new MoodleTokenRefusedException();
        }

        var message = Text(body, "message") ?? Text(body, "error");
        return new MoodleErrorException(Slug(errorCode, message), message is null ? null : MoodleText.Plain(message));
    }

    private static string OutcomeOf(Exception error) => error switch
    {
        MoodleTokenRefusedException => "token-refused",
        MoodleErrorException e => "error " + e.ErrorCode,
        _ => "error",
    };

    /// <summary>A write's answer that means it wasn't made: a bare list of warnings (<c>mod_assign_save_submission</c>,
    /// <c>_submit_for_grading</c>, <c>core_comment_delete_comments</c>), or <c>{status: false}</c> / warnings. A bare list
    /// of what was made (<c>core_comment_add_comments</c> answers the new comments) is a success.</summary>
    private static MoodleWriteRefusedException? WriteRefusal(JsonElement body)
    {
        // A function that returns nothing (core_message_mark_all_conversation_messages_as_read) answers null: done.
        if (body.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (body.ValueKind == JsonValueKind.Array)
        {
            var listed = body.EnumerateArray().Where(IsWarning).ToList();
            return listed.Count == 0 ? null : new MoodleWriteRefusedException([.. listed.Select(WarningText)]);
        }

        if (body.ValueKind != JsonValueKind.Object)
        {
            return new MoodleWriteRefusedException([]);
        }

        var warnings = body.TryGetProperty("warnings", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(WarningText).ToList()
            : [];
        var failed = body.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.False;
        return failed || warnings.Count > 0 ? new MoodleWriteRefusedException(warnings) : null;
    }

    /// <summary>A Moodle warning (<c>warningcode</c>, or an <c>item</c> and <c>message</c> without an <c>id</c>), not a
    /// record that was made.</summary>
    private static bool IsWarning(JsonElement element) =>
        element.ValueKind != JsonValueKind.Object || element.TryGetProperty("warningcode", out _)
        || (!element.TryGetProperty("id", out _) && (element.TryGetProperty("item", out _) || element.TryGetProperty("message", out _)));

    /// <summary>A warning as text for the student: Moodle's <c>item</c> holds the reason (escaped HTML), <c>message</c> a
    /// summary; <c>item</c> is sometimes only "User id: 3, Assignment id: 1 Notices:", then the message.</summary>
    private static string WarningText(JsonElement warning)
    {
        if (warning.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        var item = MoodleText.Plain(Text(warning, "item") ?? "");
        var message = MoodleText.Plain(Text(warning, "message") ?? "");
        if (item.Length > 0 && !item.StartsWith("User id: ", StringComparison.Ordinal))
        {
            return item;
        }

        return message.Length > 0 ? message : Text(warning, "warningcode") ?? "";
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>
    /// An error code as Moodle writes them (<c>invalidrecord</c>, <c>nopermissions</c>). The quiz throws a few with a sentence
    /// for a code (measured on the lab): <c>Out of sequence access</c> and <c>Invalid page number</c> get slugs of their own,
    /// and a failed preflight check (the quiz password: Moodle throws the access rule's own message, in the student's
    /// language, as the code of a <c>quiz</c> exception, so its message is <c>quiz/&lt;that sentence&gt;</c>) is
    /// <see cref="QuizPreflightFailed"/>. Anything else, which could carry text, is <c>unknown</c>.
    /// </summary>
    private static string Slug(string code, string? message) =>
        ErrorCodeShape().IsMatch(code) ? code
        : code == "Out of sequence access" ? QuizOutOfSequence
        : code == "Invalid page number" ? "invalidpagenumber"
        : message is not null && message.StartsWith("quiz/", StringComparison.Ordinal) ? QuizPreflightFailed
        : "unknown";

    /// <summary>The slug of Moodle's "Out of sequence access": a page of a sequential attempt that isn't the current one.</summary>
    public const string QuizOutOfSequence = "outofsequenceaccess";

    /// <summary>The slug of a quiz's failed preflight check: the quiz password was wrong or missing.</summary>
    public const string QuizPreflightFailed = "quizpreflightfailed";

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex ErrorCodeShape();

    [LoggerMessage(EventId = 860, Level = LogLevel.Information,
        Message = "Campus Virtual {Function} for {UserId}: {Outcome} in {ElapsedMs:0} ms")]
    private static partial void LogCall(ILogger logger, string function, Guid userId, string outcome, double elapsedMs);

    /// <summary>Exactly <c>length</c> bytes of a stream, with that length known up front (Content-Length).</summary>
    private sealed class ExactLengthContent(Stream source, long length, string fileName) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var buffer = new byte[81920];
            var left = length;
            while (left > 0)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), cancellationToken);
                if (read == 0)
                {
                    throw new UploadTooShortException(fileName);
                }

                await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                left -= read;
            }
        }

        protected override bool TryComputeLength(out long computed)
        {
            computed = length;
            return true;
        }
    }
}

/// <summary>Parameters of a Moodle call, in Moodle's form encoding: a list as <c>name[0]=…&amp;name[1]=…</c>, a boolean
/// as 1 or 0.</summary>
public sealed class MoodleParams
{
    private readonly List<KeyValuePair<string, string>> _pairs = [];

    public IReadOnlyList<KeyValuePair<string, string>> Pairs => _pairs;

    public MoodleParams Add(string name, string value)
    {
        _pairs.Add(new(name, value));
        return this;
    }

    public MoodleParams Add(string name, long value) => Add(name, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public MoodleParams Add(string name, bool value) => Add(name, value ? "1" : "0");

    public MoodleParams AddList(string name, IEnumerable<long> values)
    {
        var i = 0;
        foreach (var value in values)
        {
            Add($"{name}[{i++}]", value);
        }

        return this;
    }
}
