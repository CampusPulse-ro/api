using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CampusPulse.Api.CampusVirtual;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace CampusPulse.Api.Tests;

/// <summary>
/// Stands in for Campus Virtual (Moodle 5.2's REST web service and draft upload), answering as cv.upt.ro does: errors as
/// HTTP 200 with <c>{exception, errorcode, message}</c>, the bare list of warnings of the assignment writes. It keeps a
/// small state of its own (the student's submission, completions) so writes show on the next read, and records every
/// call (never asserting on the token except where a test checks which one was sent).
/// </summary>
public sealed class FakeMoodle : HttpMessageHandler
{
    public sealed record Call(string Path, string Function, string? Token, IReadOnlyDictionary<string, string> Fields,
        IReadOnlyList<UploadedFile> Files);

    public sealed record UploadedFile(string FieldName, string FileName, string? ContentType, byte[] Bytes);

    private readonly List<Call> _calls = [];

    /// <summary>Moodle's time: the app's clock, once an app has this Moodle.</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>The tokens Moodle accepts, and the account each belongs to.</summary>
    public Dictionary<string, (long UserId, string Username, string FullName)> Tokens { get; } = new(StringComparer.Ordinal);

    /// <summary>Moodle user id → the email its own record gives (null: none). Default: the username at student.upt.ro, as
    /// cv.upt.ro's records have the student's UPT address.</summary>
    public Dictionary<long, string?> Emails { get; } = [];

    /// <summary>Moodle user id → its cohort code (<c>institution</c>) in its own record.</summary>
    public Dictionary<long, string> Institutions { get; } = [];

    /// <summary>Function → an answer from its fields (recorded fixtures), consulted before the built-in ones; null falls
    /// through.</summary>
    public Dictionary<string, Func<IReadOnlyDictionary<string, string>, JsonNode?>> Answers { get; } = new(StringComparer.Ordinal);

    /// <summary>Functions answered with a JSON <c>null</c>, as Moodle answers one that returns nothing.</summary>
    public HashSet<string> NullAnswers { get; } = new(StringComparer.Ordinal);

    /// <summary>Site path of a file (<c>/webservice/pluginfile.php/…</c>, its query included) → its bytes and type.</summary>
    public Dictionary<string, (byte[] Bytes, string ContentType)> FileBytes { get; } = new(StringComparer.Ordinal);

    /// <summary>When set, answers a call before the defaults (null: use the default).</summary>
    public Func<Call, HttpResponseMessage?>? Override { get; set; }

    public JsonNode Events { get; set; } = new JsonObject { ["events"] = new JsonArray(), ["firstid"] = 0, ["lastid"] = 0 };

    /// <summary>Course id → the activities' completion statuses (as Moodle answers them).</summary>
    public Dictionary<long, JsonArray> Completion { get; } = [];

    /// <summary>Course id → its assignments (as <c>mod_assign_get_assignments</c> lists them).</summary>
    public Dictionary<long, (string FullName, JsonArray Assignments)> Courses { get; } = [];

    /// <summary>Assignment id → the student's submission: status, online text (HTML), files.</summary>
    public Dictionary<long, Submission> Submissions { get; } = [];

    /// <summary>Assignments the student never opened: the first status read answers without a submission.</summary>
    public HashSet<long> NeverOpened { get; } = [];

    /// <summary>Draft area id → the files uploaded into it.</summary>
    public Dictionary<long, List<UploadedFile>> Drafts { get; } = [];

    /// <summary>Expo's push API, which the app's clients reach through this handler too (every message accepted by
    /// default).</summary>
    public StubPushHandler Expo { get; } = new();

    /// <summary>UPT's staff pages (cs.upt.ro, www.aut.upt.ro) by absolute URL: their HTML, or a status of their own.</summary>
    public Dictionary<string, (HttpStatusCode Status, string Html)> WebPages { get; } = new(StringComparer.Ordinal);

    /// <summary>The staff page addresses asked for, in order.</summary>
    public List<string> WebPagesAsked { get; } = [];

    private long _nextItemId = 600000000;

    public sealed class Submission
    {
        public string Status { get; set; } = "new";
        public bool CanEdit { get; set; } = true;
        public bool CanSubmit { get; set; } = true;
        public bool Locked { get; set; }

        /// <summary>The online text as Moodle stores it: its own files as <c>@@PLUGINFILE@@/name</c>.</summary>
        public string TextHtml { get; set; } = "";

        /// <summary>The files Moodle keeps with the online text (images pasted on the website).</summary>
        public List<string> TextFiles { get; set; } = [];
        public List<(string Name, long Bytes)> Files { get; set; } = [];

        /// <summary>When it was last changed (Unix seconds); every save and submit moves it on.</summary>
        public long ModifiedAt { get; set; } = 1764100000;

        /// <summary>On a group assignment: the group's record (<c>teamsubmission</c>), this one being the student's own.</summary>
        public Submission? Team { get; set; }

        /// <summary>The student's group (null: the "default group"), and who in it still has to submit.</summary>
        public (long? Id, long[] Waiting) Group { get; set; } = (null, []);

        /// <summary>The student's extension (Unix seconds), as <c>lastattempt.extensionduedate</c>.</summary>
        public long? ExtensionDue { get; set; }
    }

    public IReadOnlyList<Call> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    /// <summary>The Moodle release it says it runs (the lab's).</summary>
    public string? Release { get; set; } = "5.2.3 (Build: 20260914)";

    public IEnumerable<string> Functions => Calls.Select(c => c.Function);

    public IEnumerable<Call> CallsOf(string function) => Calls.Where(c => c.Function == function);

    /// <summary>A part's file name as PHP's multipart parser takes it, so as Moodle stores it: the raw <c>filename="…"</c>
    /// parameter, never RFC 2047-decoded (an encoded name is stored literally), <c>filename*</c> ignored.</summary>
    public static string? PhpFileName(string? contentDisposition) =>
        contentDisposition is not null
        && System.Text.RegularExpressions.Regex.Match(contentDisposition, @";\s*filename=""([^""]*)""") is { Success: true } match
            ? match.Groups[1].Value
            : null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.Host is "cs.upt.ro" or "www.aut.upt.ro")
        {
            lock (WebPagesAsked)
            {
                WebPagesAsked.Add(request.RequestUri.AbsoluteUri);
            }

            return WebPages.TryGetValue(request.RequestUri.AbsoluteUri, out var page)
                ? new HttpResponseMessage(page.Status) { Content = new StringContent(page.Html, System.Text.Encoding.UTF8, "text/html") }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>Not found</html>", System.Text.Encoding.UTF8, "text/html") };
        }

        if (request.RequestUri!.Host == "exp.host")
        {
            using var expo = new HttpMessageInvoker(Expo, disposeHandler: false);
            return await expo.SendAsync(request, cancellationToken);
        }

        var path = request.RequestUri!.AbsolutePath;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = new List<UploadedFile>();
        var mediaType = request.Content?.Headers.ContentType?.MediaType;
        if (mediaType == "application/x-www-form-urlencoded")
        {
            foreach (var (key, value) in QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken)))
            {
                fields[key] = value.ToString();
            }
        }
        else if (mediaType == "multipart/form-data")
        {
            var boundary = HeaderUtilities.RemoveQuotes(MediaTypeHeaderValue.Parse(request.Content!.Headers.ContentType!.ToString()).Boundary).Value!;
            var reader = new MultipartReader(boundary, await request.Content.ReadAsStreamAsync(cancellationToken));
            while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
            {
                var disposition = ContentDispositionHeaderValue.Parse(section.ContentDisposition);
                using var buffer = new MemoryStream();
                await section.Body.CopyToAsync(buffer, cancellationToken);
                var name = HeaderUtilities.RemoveQuotes(disposition.Name).Value!;
                if (PhpFileName(section.ContentDisposition) is { } fileName)
                {
                    files.Add(new UploadedFile(name, fileName, section.ContentType, buffer.ToArray()));
                }
                else
                {
                    fields[name] = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
                }
            }
        }

        if (path.StartsWith("/webservice/pluginfile.php/", StringComparison.Ordinal))
        {
            return PluginFile(request);
        }

        var function = path.EndsWith("/webservice/upload.php", StringComparison.Ordinal) ? "upload"
            : fields.GetValueOrDefault("wsfunction") ?? "";
        var token = function == "upload" ? fields.GetValueOrDefault("token") : fields.GetValueOrDefault("wstoken");
        var call = new Call(path, function, token, fields, files);
        lock (_calls)
        {
            _calls.Add(call);
        }

        if (Override?.Invoke(call) is { } overridden)
        {
            return overridden;
        }

        if (token is null || !Tokens.TryGetValue(token, out var account))
        {
            return function == "upload"
                ? Json(new { error = "Invalid token - token not found", errorcode = "invalidtoken" })
                : Json(new { exception = "moodle_exception", errorcode = "invalidtoken", message = "Invalid token - token not found" });
        }

        if (NullAnswers.Contains(function))
        {
            // Functions that return nothing answer a JSON null (core_message_mark_all_conversation_messages_as_read).
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("null", System.Text.Encoding.UTF8, "application/json") };
        }

        if (Answers.TryGetValue(function, out var answer) && answer(fields) is { } recorded)
        {
            return Json(recorded);
        }

        return function switch
        {
            "upload" => Upload(call),
            "core_webservice_get_site_info" => Json(new
            {
                sitename = "Campus Virtual",
                username = account.Username,
                firstname = account.FullName.Split(' ').Last(),
                lastname = account.FullName.Split(' ').First(),
                fullname = account.FullName,
                lang = "ro",
                userid = account.UserId,
                siteurl = "https://cv.test",
                userpictureurl = "https://cv.test/theme/image.php/cv26/core/1/u/f1",
                functions = new[] { new { name = "core_webservice_get_site_info", version = "2026042003.00" } },
                downloadfiles = 1,
                uploadfiles = 1,
                release = Release,
                version = "2026042003.00",
                usermaxuploadfilesize = 104857600,
                userquota = 104857600,
                userissiteadmin = false,
                siteid = 1,
                sitecalendartype = "gregorian",
                usercalendartype = "gregorian",
                theme = "cv26",
                limitconcurrentlogins = 0,
                policyagreed = 1,
            }),
            "core_user_get_users_by_field" => UsersById(fields, account),
            "core_calendar_get_action_events_by_timesort" => Json(Events),
            "core_completion_get_activities_completion_status" => Completion.TryGetValue(long.Parse(fields["courseid"]), out var statuses)
                ? Json(new JsonObject { ["statuses"] = statuses.DeepClone(), ["warnings"] = new JsonArray() })
                : Json(new { exception = "require_login_exception", errorcode = "requireloginerror", message = "Course or activity not accessible. (Not enrolled)" }),
            "core_completion_update_activity_completion_status_manually" => UpdateCompletion(fields),
            "mod_assign_get_assignments" => Assignments(fields),
            "mod_assign_get_submission_status" => SubmissionStatus(long.Parse(fields["assignid"])),
            "core_files_get_unused_draft_itemid" => Json(new
            {
                component = "user",
                contextid = 5,
                userid = account.UserId.ToString(),
                filearea = "draft",
                itemid = Interlocked.Increment(ref _nextItemId),
                warnings = Array.Empty<object>()
            }),
            "mod_assign_save_submission" => Save(fields),
            "mod_assign_submit_for_grading" => SubmitForGrading(fields),
            _ => Json(new { exception = "dml_missing_record_exception", errorcode = "invalidrecord", message = "Can't find data record in database table external_functions." }),
        };
    }

    /// <summary><c>/webservice/pluginfile.php</c> as Moodle answers it (fixtures/files): the token in the query, a refused one
    /// as HTTP 200 with a JSON body; Range (206 with <c>Content-Range</c>), <c>ETag</c> and <c>If-None-Match</c> (304).</summary>
    private HttpResponseMessage PluginFile(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        var query = QueryHelpers.ParseQuery(uri.Query);
        var token = query.TryGetValue("token", out var t) ? t.ToString() : null;
        var sitePath = uri.AbsolutePath + string.Concat(uri.Query.TrimStart('?').Split('&').Where(p => !p.StartsWith("token=", StringComparison.Ordinal))
            .Select((p, i) => (i == 0 ? "?" : "&") + p));
        var call = new Call(uri.AbsolutePath, "webservice_pluginfile", token, new Dictionary<string, string> { ["path"] = sitePath }, []);
        lock (_calls)
        {
            _calls.Add(call);
        }

        if (Override?.Invoke(call) is { } overridden)
        {
            return overridden;
        }

        if (token is null || !Tokens.ContainsKey(token))
        {
            return Json(new { error = "Invalid token - token not found", errorcode = "invalidtoken", stacktrace = (string?)null });
        }

        if (!FileBytes.TryGetValue(sitePath, out var file))
        {
            // As Moodle answers it: a 404 with its error as JSON (no Content-Disposition).
            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = JsonContent.Create(new { error = "Ne pare rău, fișierul solicitat nu a putut fi găsit", errorcode = "filenotfound", stacktrace = (string?)null }),
            };
        }

        var etag = $"\"{Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(file.Bytes))}\"";
        if (request.Headers.TryGetValues("If-None-Match", out var match) && match.Contains(etag))
        {
            var notModified = new HttpResponseMessage(HttpStatusCode.NotModified);
            notModified.Headers.TryAddWithoutValidation("ETag", etag);
            return notModified;
        }

        var (status, from, to) = (HttpStatusCode.OK, 0L, file.Bytes.LongLength - 1);
        if (request.Headers.Range?.Ranges.FirstOrDefault() is { } range)
        {
            (status, from, to) = (HttpStatusCode.PartialContent, range.From ?? file.Bytes.LongLength - range.To!.Value,
                range.From is null ? file.Bytes.LongLength - 1 : Math.Min(range.To ?? long.MaxValue, file.Bytes.LongLength - 1));
        }

        var content = new ByteArrayContent(file.Bytes, (int)from, (int)(to - from + 1));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(file.ContentType);
        content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("inline") { FileName = "\"mangled.bin\"" };
        content.Headers.LastModified = new DateTimeOffset(2026, 12, 7, 14, 39, 20, TimeSpan.Zero);
        if (status == HttpStatusCode.PartialContent)
        {
            content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, file.Bytes.LongLength);
        }

        var response = new HttpResponseMessage(status) { Content = content };
        response.Headers.TryAddWithoutValidation("ETag", etag);
        response.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
        return response;
    }

    // The client factory disposes handlers it rotates out; this one outlives them.
    protected override void Dispose(bool disposing)
    {
    }

    /// <summary>A number of the state, however it was put there (an int or a long).</summary>
    private static long Long(JsonNode? node) => long.Parse(node!.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);

    public static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private HttpResponseMessage Upload(Call call)
    {
        var itemId = long.Parse(call.Fields["itemid"]);
        var file = Assert.Single(call.Files);
        lock (Drafts)
        {
            if (!Drafts.TryGetValue(itemId, out var area))
            {
                Drafts[itemId] = area = [];
            }

            // As upload.php: the name cleaned, and a second file with it left out, said in the same 200.
            file = file with { FileName = MoodleText.FileName(file.FileName) };
            if (area.Any(f => f.FileName == file.FileName))
            {
                return Json(new[] { new { avscantime = 0, filename = file.FileName, filepath = "/tmp/php", size = file.Bytes.Length,
                    errortype = "filenameexist", error = $"File name already exists: {file.FileName}" } });
            }

            area.Add(file);
        }

        return Json(new[] { new { component = "user", contextid = 5, userid = "3", filearea = "draft", filename = file.FileName,
            filepath = "/", itemid = itemId, license = "unknown", author = "Test Student", source = "" } });
    }

    /// <summary><c>core_user_get_users_by_field</c> by id, as Moodle 5.2 answers it for the user's own record (the email
    /// left out when there is none).</summary>
    private HttpResponseMessage UsersById(IReadOnlyDictionary<string, string> fields, (long UserId, string Username, string FullName) caller)
    {
        Assert.Equal("id", fields["field"]);
        var id = long.Parse(fields["values[0]"], System.Globalization.CultureInfo.InvariantCulture);
        var users = new JsonArray();
        foreach (var (userId, username, fullName) in (caller.UserId == id ? [caller] : Tokens.Values.Where(a => a.UserId == id)).Take(1))
        {
            var user = new JsonObject
            {
                ["id"] = userId,
                ["username"] = username,
                ["firstname"] = fullName.Split(' ').Last(),
                ["lastname"] = fullName.Split(' ').First(),
                ["fullname"] = fullName,
                ["department"] = "",
                ["firstaccess"] = 1757000000,
                ["lastaccess"] = 1765000000,
                ["auth"] = "manual",
                ["suspended"] = false,
                ["confirmed"] = true,
                ["lang"] = "ro",
                ["theme"] = "",
                ["timezone"] = "99",
                ["mailformat"] = 1,
                ["profileimageurlsmall"] = "https://cv.test/theme/image.php/cv26/core/1/u/f2",
                ["profileimageurl"] = "https://cv.test/theme/image.php/cv26/core/1/u/f1",
            };
            if (Institutions.TryGetValue(userId, out var institution))
            {
                user["institution"] = institution;
            }

            var email = Emails.TryGetValue(userId, out var set) ? set : $"{username}@student.upt.ro";
            if (email is not null)
            {
                user["email"] = email;
            }

            users.Add(user);
        }

        return Json(users);
    }

    private HttpResponseMessage UpdateCompletion(IReadOnlyDictionary<string, string> fields)
    {
        var cmid = long.Parse(fields["cmid"]);
        foreach (var statuses in Completion.Values)
        {
            if (statuses.OfType<JsonObject>().FirstOrDefault(s => Long(s["cmid"]) == cmid) is { } status)
            {
                status["state"] = fields["completed"] == "1" ? 1 : 0;
                return Json(new { status = true, warnings = Array.Empty<object>() });
            }
        }

        return Json(new { exception = "moodle_exception", errorcode = "invalidrecord", message = "Can't find data record" });
    }

    private HttpResponseMessage Assignments(IReadOnlyDictionary<string, string> fields)
    {
        var wanted = fields.Where(f => f.Key.StartsWith("courseids[", StringComparison.Ordinal)).Select(f => long.Parse(f.Value)).ToHashSet();
        var courses = new JsonArray();
        var warnings = new JsonArray();
        foreach (var id in wanted.Count > 0 ? wanted : Courses.Keys.ToHashSet())
        {
            if (Courses.TryGetValue(id, out var course))
            {
                courses.Add(new JsonObject
                {
                    ["id"] = id,
                    ["fullname"] = course.FullName,
                    ["shortname"] = "C" + id,
                    ["timemodified"] = 1764000000,
                    ["assignments"] = course.Assignments.DeepClone(),
                });
            }
            else
            {
                warnings.Add(new JsonObject { ["item"] = "course", ["itemid"] = id, ["warningcode"] = "1", ["message"] = "No access rights in course context" });
            }
        }

        return Json(new JsonObject { ["courses"] = courses, ["warnings"] = warnings });
    }

    private HttpResponseMessage SubmissionStatus(long assignmentId)
    {
        if (NeverOpened.Remove(assignmentId))
        {
            // As Moodle answers the first read of an assignment the student never opened: no submission yet (it makes one
            // meanwhile, which the next read shows).
            return Json(new JsonObject
            {
                ["lastattempt"] = new JsonObject
                {
                    ["submissiongroupmemberswhoneedtosubmit"] = new JsonArray(),
                    ["submissionsenabled"] = true,
                    ["locked"] = false,
                    ["graded"] = false,
                    ["canedit"] = true,
                    ["caneditowner"] = true,
                    ["cansubmit"] = false,
                    ["extensionduedate"] = null,
                    ["timelimit"] = 0,
                    ["blindmarking"] = false,
                    ["gradingstatus"] = "notgraded",
                    ["usergroups"] = new JsonArray(),
                },
                ["warnings"] = new JsonArray(),
            });
        }

        var s = Submissions.TryGetValue(assignmentId, out var found) ? found : Submissions[assignmentId] = new Submission();
        var answer = new JsonObject
        {
            ["lastattempt"] = new JsonObject
            {
                ["submission"] = Record(s, assignmentId, assignmentId * 10, null),
                ["submissiongroupmemberswhoneedtosubmit"] = new JsonArray([.. s.Group.Waiting.Select(w => (JsonNode)w)]),
                ["submissionsenabled"] = true,
                ["locked"] = s.Locked,
                ["graded"] = false,
                ["canedit"] = s.CanEdit,
                ["caneditowner"] = s.CanEdit,
                ["cansubmit"] = s.CanSubmit,
                ["extensionduedate"] = s.ExtensionDue,
                ["timelimit"] = 0,
                ["blindmarking"] = false,
                ["gradingstatus"] = "notgraded",
                ["usergroups"] = new JsonArray(),
            },
            ["warnings"] = new JsonArray(),
        };
        if (s.Team is { } team)
        {
            answer["lastattempt"]!["teamsubmission"] = Record(team, assignmentId, assignmentId * 10 + 1, s.Group.Id ?? 0);
            if (s.Group.Id is { } group)
            {
                answer["lastattempt"]!["submissiongroup"] = group; // absent for the default group (measured)
            }
        }

        return Json(answer);
    }

    private static JsonObject Record(Submission s, long assignmentId, long id, long? group) => new JsonObject
    {
        ["id"] = id,
        ["userid"] = group is null ? 3 : 0,
        ["attemptnumber"] = 0,
        ["timecreated"] = 1764000000,
        ["timemodified"] = s.ModifiedAt,
        ["status"] = s.Status,
        ["groupid"] = group ?? 0,
        ["assignment"] = assignmentId,
        ["latest"] = 1,
        ["plugins"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "file",
                    ["name"] = "File submissions",
                    ["fileareas"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["area"] = "submission_files",
                            ["files"] = new JsonArray([.. s.Files.Select(f => (JsonNode)new JsonObject
                            {
                                ["filename"] = f.Name,
                                ["filepath"] = "/",
                                ["filesize"] = f.Bytes,
                                ["fileurl"] = "https://cv.test" + SubmittedFilePath(assignmentId, f.Name),
                                ["timemodified"] = 1764100000,
                                ["mimetype"] = f.Name.EndsWith(".pdf", StringComparison.Ordinal) ? "application/pdf" : "text/plain",
                                ["isexternalfile"] = false,
                            })]),
                        },
                    },
                },
                new JsonObject
                {
                    ["type"] = "onlinetext",
                    ["name"] = "Online text",
                    ["fileareas"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["area"] = "submissions_onlinetext",
                            ["files"] = new JsonArray([.. s.TextFiles.Select(f => (JsonNode)new JsonObject
                            {
                                ["filename"] = f, ["filepath"] = "/", ["filesize"] = 10, ["fileurl"] = TextFileBase(assignmentId) + f,
                                ["timemodified"] = 1764100000, ["mimetype"] = "image/png", ["isexternalfile"] = false,
                            })]),
                        },
                    },
                    ["editorfields"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["name"] = "onlinetext", ["description"] = "Online text", ["format"] = 1,
                            // Moodle's web service never gives the stored marker (measured): it writes the files' address.
                            ["text"] = s.TextHtml.Replace("@@PLUGINFILE@@/", TextFileBase(assignmentId), StringComparison.Ordinal),
                        },
                    },
                },
            },
    };

    /// <summary>As Moodle 5.2 does it (measured on the test Moodle): the word limit is enforced, the file rules aren't; a
    /// save with files_filemanager replaces the files, one without keeps them; an assignment with an online text needs
    /// its text in every save.</summary>
    private HttpResponseMessage Save(IReadOnlyDictionary<string, string> fields)
    {
        var id = long.Parse(fields["assignmentid"]);
        var rules = Courses.Values.SelectMany(c => c.Assignments.OfType<JsonObject>()).First(a => Long(a["id"]) == id);
        var configs = rules["configs"]!.AsArray().OfType<JsonObject>().ToList();
        string? Config(string plugin, string name) => configs.FirstOrDefault(c => (string?)c["plugin"] == plugin && (string?)c["name"] == name)?["value"]?.GetValue<string>();
        var s = Submissions.TryGetValue(id, out var found) ? found : Submissions[id] = new Submission();
        if (Config("onlinetext", "enabled") == "1")
        {
            if (!fields.TryGetValue("plugindata[onlinetext_editor][text]", out var text))
            {
                return Json(new { exception = "dml_write_exception", errorcode = "dmlwriteexception", message = "Error writing to database" });
            }

            if (Config("onlinetext", "wordlimitenabled") == "1" && int.Parse(Config("onlinetext", "wordlimit")!) is var limit
                && MoodleText.CountWords(text) > limit)
            {
                ReplaceFiles(); // refused, yet the files are saved: the parts are saved one by one (measured)
                return Json(new[] { new { item = $"The word limit for this assignment is {limit} words.", itemid = id, warningcode = "couldnotsavesubmission", message = "Could not save submission." } });
            }

            s.TextHtml = text;
            var textItem = long.Parse(fields["plugindata[onlinetext_editor][itemid]"], System.Globalization.CultureInfo.InvariantCulture);
            if (textItem != -1)
            {
                s.TextFiles = [.. Drafts.GetValueOrDefault(textItem, []).Select(f => f.FileName)]; // the area replaces the text's files
            }
        }

        ReplaceFiles();
        s.Status = (string?)rules["submissiondrafts"]?.ToString() == "1" ? "draft" : "submitted";
        s.ModifiedAt += 60;
        return Json(Array.Empty<object>());

        void ReplaceFiles()
        {
            if (fields.TryGetValue("plugindata[files_filemanager]", out var item))
            {
                var saved = Drafts.GetValueOrDefault(long.Parse(item), []);
                s.Files = [.. saved.Select(f => (f.FileName, (long)f.Bytes.Length))];
                foreach (var file in saved)
                {
                    FileBytes[SubmittedFilePath(id, file.FileName)] = (file.Bytes, file.ContentType ?? "application/octet-stream");
                }
            }
        }
    }

    private static string TextFileBase(long assignmentId) =>
        $"https://cv.test/webservice/pluginfile.php/5/assignsubmission_onlinetext/submissions_onlinetext/{assignmentId * 10}/";

    /// <summary>Where a submitted file is served (its name encoded as Moodle does in the URLs it gives).</summary>
    public static string SubmittedFilePath(long assignmentId, string name) =>
        $"/webservice/pluginfile.php/5/assignsubmission_file/submission_files/{assignmentId * 10}/{Uri.EscapeDataString(name)}";

    private HttpResponseMessage SubmitForGrading(IReadOnlyDictionary<string, string> fields)
    {
        var id = long.Parse(fields["assignmentid"]);
        var rules = Courses.Values.SelectMany(c => c.Assignments.OfType<JsonObject>()).First(a => Long(a["id"]) == id);
        if (Long(rules["requiresubmissionstatement"]) == 1 && fields.GetValueOrDefault("acceptsubmissionstatement") != "1")
        {
            return Json(new[] { new { item = "You must accept the submission statement.", itemid = id, warningcode = "couldnotsubmitforgrading", message = "Could not submit assignment for grading" } });
        }

        var s = Submissions[id];
        s.Status = "submitted";
        s.ModifiedAt += 60;
        s.CanEdit = false;
        s.CanSubmit = false;
        return Json(Array.Empty<object>());
    }

    /// <summary>An assignment as <c>mod_assign_get_assignments</c> lists it.</summary>
    public static JsonObject Assignment(long id, long cmid, long course, string name, bool onlineText = false, int? wordLimit = null,
        bool files = false, int maxFiles = 1, long maxBytes = 0, string fileTypes = "", bool drafts = true, bool statement = false,
        long? opens = null, long? due = null, long? cutoff = null, double grade = 10, bool group = false)
    {
        JsonObject Config(string plugin, string configName, string value) =>
            new() { ["plugin"] = plugin, ["subtype"] = "assignsubmission", ["name"] = configName, ["value"] = value };
        return new JsonObject
        {
            ["id"] = id,
            ["cmid"] = cmid,
            ["course"] = course,
            ["name"] = name,
            ["nosubmissions"] = 0,
            ["submissiondrafts"] = drafts ? 1 : 0,
            ["sendnotifications"] = 0,
            ["duedate"] = due ?? 0,
            ["allowsubmissionsfromdate"] = opens ?? 0,
            ["cutoffdate"] = cutoff ?? 0,
            ["grade"] = grade,
            ["teamsubmission"] = group ? 1 : 0,
            ["requiresubmissionstatement"] = statement ? 1 : 0,
            ["submissionstatement"] = statement ? "This submission is my own work, except where I have acknowledged the use of the works of other people." : "",
            ["configs"] = new JsonArray
            {
                Config("onlinetext", "enabled", onlineText ? "1" : "0"),
                Config("onlinetext", "wordlimit", (wordLimit ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Config("onlinetext", "wordlimitenabled", wordLimit is null ? "0" : "1"),
                Config("file", "enabled", files ? "1" : "0"),
                Config("file", "maxfilesubmissions", maxFiles.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Config("file", "maxsubmissionsizebytes", maxBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Config("file", "filetypeslist", fileTypes),
                Config("comments", "enabled", "1"),
            },
            ["intro"] = "<p>Write it.</p>",
            ["introformat"] = 1,
        };
    }
}
