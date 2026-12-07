using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>One student's use of Campus Virtual: who (for the usage log) and their token (never logged).</summary>
public sealed record MoodleSession(Guid UserId, string Token, long? SiteUserId = null)
{
    public override string ToString() => $"MoodleSession {{ UserId = {UserId} }}"; // never the token
}

/// <summary>Moodle no longer accepts the token (<c>invalidtoken</c>, or <c>accessexception</c> on the first call after
/// it expired): the student has to connect again.</summary>
public sealed class MoodleTokenRefusedException() : Exception("Campus Virtual refused the token.");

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
public sealed class MoodleWriteRefusedException(IReadOnlyList<string> reasons) : Exception("Campus Virtual didn't make the change.")
{
    public IReadOnlyList<string> Reasons { get; } = reasons;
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
/// <para>Every call is logged once, at Information, as the usage log (#86): the account id, the function, the outcome
/// and how long it took. Never the token, the parameters or the answer.</para>
/// <para>Like the other outside services it sets no proxy of its own (<see cref="HttpClient.DefaultProxy"/>: on the Pi,
/// <c>HTTPS_PROXY</c>, whose allow-list has <c>cv.upt.ro:443</c>).</para>
/// </summary>
public sealed partial class MoodleClient(HttpClient http, IOptions<CampusVirtualOptions> options, ILogger<MoodleClient> logger,
    CampusVirtualRateCap? rateCap = null)
{
    public const string RestPath = "webservice/rest/server.php";
    public const string UploadPath = "webservice/upload.php";

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { "wstoken", "wsfunction", "moodlewsrestformat" };
    private static readonly HashSet<string> RefusedTokenCodes = new(StringComparer.Ordinal) { "invalidtoken", "accessexception" };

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

        return await CallAsync(session, function, parameters, write: true, cancellationToken);
    }

    /// <summary>
    /// Streams one file of exactly <paramref name="length"/> bytes into the student's private draft area
    /// <paramref name="itemId"/> (<c>/webservice/upload.php</c>), with its Content-Length known so Moodle gets a plain
    /// upload. Nothing is submitted: a draft area becomes part of a submission only through
    /// <see cref="MoodleFunctions.SaveSubmission"/>. The caller has checked the file against the assignment's type and
    /// size limits. A <paramref name="content"/> shorter than <paramref name="length"/> throws
    /// <see cref="UploadTooShortException"/>; one that is longer is left with the rest unread (the caller checks).
    /// </summary>
    public async Task UploadDraftFileAsync(MoodleSession session, long itemId, string fileName, string? contentType, Stream content,
        long length, CancellationToken cancellationToken)
    {
        Allow(MoodleFunctions.DraftUpload, MoodleFunctions.Write, "write");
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
            var body = await SendAsync(new HttpRequestMessage(HttpMethod.Post, UploadPath) { Content = form }, timeout.Token,
                cancellationToken, e => outcome = e);
            if (ErrorOf(body) is { } error)
            {
                outcome = OutcomeOf(error);
                throw error;
            }

            // Moodle answers a list of the stored files; anything else stored nothing.
            if (body.ValueKind != JsonValueKind.Array || body.GetArrayLength() == 0)
            {
                outcome = "refused";
                throw new MoodleWriteRefusedException([]);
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

    private async Task<JsonElement> CallAsync(MoodleSession session, string function, MoodleParams? parameters, bool write,
        CancellationToken cancellationToken)
    {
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

        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.CallTimeoutSeconds));
            using var content = new FormUrlEncodedContent(fields);
            var body = await SendAsync(new HttpRequestMessage(HttpMethod.Post, RestPath) { Content = content }, timeout.Token,
                cancellationToken, e => outcome = e);
            if (ErrorOf(body) is { } error)
            {
                outcome = OutcomeOf(error);
                throw error;
            }

            if (write && WriteRefusal(body) is { } refused)
            {
                outcome = "refused";
                throw refused;
            }

            return body;
        }
        finally
        {
            LogCall(logger, function, session.UserId, outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    /// <summary>Sends and reads the JSON answer. Anything that isn't one is <see cref="MoodleUnavailableException"/>
    /// (<paramref name="setOutcome"/> says which); the caller's own cancellation (the client went away) propagates.</summary>
    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken timeout, CancellationToken caller,
        Action<string> setOutcome)
    {
        using (request)
        {
            try
            {
                await WaitForTurnAsync(timeout, setOutcome);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout);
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

    /// <summary>Waits for the global cap on calls to Campus Virtual (<see cref="CampusVirtualRateCap"/>): every student's
    /// calls together, so UPT's server never gets more than <c>CampusVirtual:MaxCallsPerSecond</c> from us.</summary>
    private async Task WaitForTurnAsync(CancellationToken timeout, Action<string> setOutcome)
    {
        if (rateCap is not null && !await rateCap.WaitAsync(timeout))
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
    /// file that really is JSON is not served from here: its type says so). The token travels in the query string Moodle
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
            using var request = new HttpRequestMessage(HttpMethod.Get, sitePath.TrimStart('/') + separator + "token=" + Uri.EscapeDataString(session.Token));
            if (!string.IsNullOrEmpty(range))
            {
                request.Headers.TryAddWithoutValidation("Range", range);
            }

            if (!string.IsNullOrEmpty(ifNoneMatch))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            }

            try
            {
                await WaitForTurnAsync(timeout.Token, e => outcome = e);
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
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
                    throw error;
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
        if (RefusedTokenCodes.Contains(errorCode))
        {
            return new MoodleTokenRefusedException();
        }

        var message = Text(body, "message") ?? Text(body, "error");
        return new MoodleErrorException(Slug(errorCode), message is null ? null : MoodleText.Plain(message));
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

    /// <summary>An error code as Moodle writes them (<c>invalidrecord</c>, <c>nopermissions</c>); anything else, which
    /// could carry text, is <c>unknown</c>.</summary>
    private static string Slug(string code) => ErrorCodeShape().IsMatch(code) ? code : "unknown";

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

/// <summary>
/// The global cap on CampusPulse's calls to Campus Virtual (CampusPulse-ro/api#86): every student's web service calls,
/// uploads and file fetches together take a turn here, at most <c>CampusVirtual:MaxCallsPerSecond</c> a second (a token
/// bucket refilled evenly, so a burst of a second's worth goes at once). Calls past it wait their turn, in order, within
/// their own timeout; one that can't get a turn in time fails as Campus Virtual being unavailable. In memory, per
/// process: stage and prod each have their own.
/// </summary>
public sealed class CampusVirtualRateCap : IDisposable
{
    private readonly TokenBucketRateLimiter _limiter;

    public CampusVirtualRateCap(int callsPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(callsPerSecond, 1);
        _limiter = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
        {
            TokenLimit = callsPerSecond,
            TokensPerPeriod = 1,
            ReplenishmentPeriod = TimeSpan.FromSeconds(1) / callsPerSecond,
            QueueLimit = 10_000,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            AutoReplenishment = true,
        });
    }

    /// <summary>True once the call may go; false when too many are waiting already. Cancelled by
    /// <paramref name="cancellationToken"/> (the call's timeout) while it waits.</summary>
    public async ValueTask<bool> WaitAsync(CancellationToken cancellationToken)
    {
        using var lease = await _limiter.AcquireAsync(1, cancellationToken);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
