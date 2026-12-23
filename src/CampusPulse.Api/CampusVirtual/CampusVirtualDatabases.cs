using System.Text.Json;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// A database (mod_data: entries students add, such as a project gallery): its name and intro, its fields, whether the
/// student may add an entry now (<see cref="CanAdd"/>; <see cref="Reason"/> why not: not open, closed, not allowed (no
/// right or the most entries reached), or needsCampusVirtual: a required field CampusPulse can't fill), whether new entries
/// wait for a teacher's approval, the student's own entries (<see cref="MyEntries"/>, at most <see cref="MaxEntries"/>), the
/// entries they must still add (<see cref="EntriesToAdd"/>) and before they see others' (<see cref="EntriesBeforeViewing"/>),
/// and the window for adding (<see cref="OpensAt"/>, <see cref="ClosesAt"/>).
/// </summary>
public sealed record CampusVirtualDatabase(long Cmid, long Id, long CourseId, string Name, string IntroHtml,
    IReadOnlyList<CampusVirtualDatabaseField> Fields, bool CanAdd, CampusVirtualNotEditable? Reason, bool NeedsApproval, int MyEntries, int? MaxEntries,
    int EntriesToAdd, int EntriesBeforeViewing, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, string CvUrl);

/// <summary>A page (from 1) of the entries the student may see, newest first as Moodle lists them, and how many there are.</summary>
public sealed record CampusVirtualDatabaseEntries(long Cmid, int Page, int PerPage, int Total, IReadOnlyList<CampusVirtualDatabaseEntry> Entries);

/// <summary>A database found for the student: its course module, instance, course and settings.</summary>
public sealed record DatabaseRef(long Cmid, long Id, long CourseId, JsonElement Settings);

/// <summary>
/// Databases through the API (CampusPulse-ro/api#103): the database and its fields, its entries a page at a time (files
/// through the file proxy), and adding the student's entry (<see cref="DatabaseActivities"/>): after a fresh read says they
/// may (adding allowed and open, not read-only, no required field CampusPulse can't fill) and every value fits its field.
/// The entry is read again after it is added.
/// </summary>
public sealed class CampusVirtualDatabases(MoodleClient moodle, CampusVirtualFiles files, TimeProvider time, IOptions<CampusVirtualOptions> options)
{
    /// <summary>Entries per page.</summary>
    public const int PerPage = 20;

    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.Ordinal)
    {
        "invalidrecord", "invalidcoursemodule", "invalidparameter", "requireloginerror", "nopermissions", "errorcoursecontextnotvalid",
    };

    private string Site => options.Value.BaseUrl.TrimEnd('/');

    public string CvUrl(long cmid) => $"{Site}/mod/data/view.php?id={cmid}";

    /// <summary>The database at <paramref name="cmid"/>, or 404 (another kind of activity, hidden, or not the student's).</summary>
    public async Task<DatabaseRef> FindAsync(OpenConnection open, long cmid, CancellationToken cancellationToken)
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

        if (cm is not { } module || MoodleJson.String(module, "modname") != "data" || MoodleJson.Number(module, "course") is not { } courseId)
        {
            throw new CampusVirtualNotFoundException();
        }

        var all = await moodle.ReadAsync(open.Session, MoodleFunctions.DatabasesByCourses, new MoodleParams().AddList("courseids", [courseId]),
            cancellationToken);
        var settings = MoodleJson.Array(all, "databases").FirstOrDefault(d => MoodleJson.Number(d, "coursemodule") == cmid);
        return settings.ValueKind == JsonValueKind.Object && MoodleJson.Number(settings, "id") is { } id
            ? new DatabaseRef(cmid, id, courseId, settings)
            : throw new CampusVirtualNotFoundException();
    }

    public async Task<CampusVirtualDatabase> DatabaseAsync(OpenConnection open, DatabaseRef d, CancellationToken cancellationToken)
    {
        var s = d.Settings;
        var access = await moodle.ReadAsync(open.Session, MoodleFunctions.DatabaseAccess, Of(d), cancellationToken);
        var fields = await FieldsAsync(open, d, cancellationToken);
        var opens = MoodleJson.Time(s, "timeavailablefrom");
        CampusVirtualNotEditable? reason =
            MoodleJson.Bool(access, "timeavailable") != true
                ? opens is { } from && time.GetUtcNow() < from ? CampusVirtualNotEditable.NotOpen : CampusVirtualNotEditable.Closed
            : MoodleJson.Bool(access, "inreadonlyperiod") == true ? CampusVirtualNotEditable.Closed
            : MoodleJson.Bool(access, "canaddentry") != true || fields.Count == 0 ? CampusVirtualNotEditable.NotAllowed
            : fields.Any(f => f.Required && !f.CanFill) ? CampusVirtualNotEditable.NeedsCampusVirtual
            : null;
        var intro = files.CleanHtml(open.Session.UserId, d.CourseId, MoodleJson.String(s, "intro"));
        await files.SaveAsync(cancellationToken);
        return new CampusVirtualDatabase(d.Cmid, d.Id, d.CourseId, MoodleText.Formatted(MoodleJson.String(s, "name") ?? ""), intro, fields,
            reason is null, reason, MoodleJson.Bool(s, "approval") == true, Count(access, "numentries"),
            MoodleJson.Number(s, "maxentries") is { } max and > 0 ? (int)Math.Min(max, int.MaxValue) : null, Count(access, "entrieslefttoadd"),
            Count(access, "entrieslefttoview"), opens, MoodleJson.Time(s, "timeavailableto"), CvUrl(d.Cmid));
    }

    /// <summary>Page <paramref name="page"/> (from 1) of the entries the student may see.</summary>
    public async Task<CampusVirtualDatabaseEntries> EntriesAsync(OpenConnection open, DatabaseRef d, int page, CancellationToken cancellationToken)
    {
        var fields = await FieldsAsync(open, d, cancellationToken);
        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.DatabaseEntries, Of(d).Add("returncontents", true).Add("page", page - 1)
            .Add("perpage", PerPage), cancellationToken);
        var entries = MoodleJson.Array(body, "entries").Select(e => Entry(open, d, e, fields)).ToList();
        await files.SaveAsync(cancellationToken);
        return new CampusVirtualDatabaseEntries(d.Cmid, page, PerPage, Count(body, "totalcount"), entries);
    }

    /// <summary>Adds the student's entry, when a fresh read says they may and every value fits its field. Answers the entry
    /// read again.</summary>
    public async Task<CampusVirtualDatabaseEntry> AddAsync(OpenConnection open, DatabaseRef d, IReadOnlyList<CampusVirtualDatabaseValueInput> values,
        CancellationToken cancellationToken)
    {
        var database = await DatabaseAsync(open, d, cancellationToken);
        if (!database.CanAdd)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowed(database.Reason));
        }

        var (data, problems) = DatabaseActivities.Data(database.Fields, values);
        if (problems.Count > 0)
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.InvalidInput(problems));
        }

        var parameters = Of(d);
        for (var i = 0; i < data.Count; i++)
        {
            parameters.Add($"data[{i}][fieldid]", data[i].FieldId);
            if (data[i].Subfield is { } subfield)
            {
                parameters.Add($"data[{i}][subfield]", subfield);
            }

            parameters.Add($"data[{i}][value]", data[i].Json);
        }

        JsonElement answer;
        try
        {
            answer = await moodle.WriteAsync(open.Session, MoodleFunctions.DatabaseAddEntry, parameters, cancellationToken);
        }
        catch (MoodleErrorException e) when (e.ErrorCode is "noaccess" or "nopermissiontoaddentry" or "notopenyet" or "expired")
        {
            throw new CampusVirtualProblemException(CampusVirtualProblems.NotAllowed(e.ErrorCode switch
            {
                "notopenyet" => CampusVirtualNotEditable.NotOpen,
                "expired" => CampusVirtualNotEditable.Closed,
                _ => CampusVirtualNotEditable.NotAllowed,
            }));
        }

        var notifications = MoodleJson.Array(answer, "generalnotifications").Select(n => n.ValueKind == JsonValueKind.String ? n.GetString()! : "")
            .Concat(MoodleJson.Array(answer, "fieldnotifications").Select(n =>
                $"{MoodleText.Formatted(MoodleJson.String(n, "fieldname") ?? "")}: {MoodleText.Formatted(MoodleJson.String(n, "notification") ?? "")}"))
            .Where(n => n.Trim().Length > 0).ToList();
        if (MoodleJson.Number(answer, "newentryid") is not (> 0 and var entryId) || notifications.Count > 0)
        {
            throw new MoodleWriteRefusedException(notifications);
        }

        var read = await moodle.ReadAsync(open.Session, MoodleFunctions.DatabaseEntry, new MoodleParams().Add("entryid", entryId)
            .Add("returncontents", true), cancellationToken);
        var entry = MoodleJson.Object(read, "entry") is { } added ? Entry(open, d, added, database.Fields)
            : throw new MoodleUnavailableException("the entry it made wasn't given");
        await files.SaveAsync(cancellationToken);
        return entry;
    }

    private async Task<IReadOnlyList<CampusVirtualDatabaseField>> FieldsAsync(OpenConnection open, DatabaseRef d, CancellationToken cancellationToken) =>
        DatabaseActivities.ParseFields(await moodle.ReadAsync(open.Session, MoodleFunctions.DatabaseFields, Of(d), cancellationToken));

    private CampusVirtualDatabaseEntry Entry(OpenConnection open, DatabaseRef d, JsonElement entry, IReadOnlyList<CampusVirtualDatabaseField> fields)
    {
        var userId = open.Session.UserId;
        return DatabaseActivities.ParseEntry(entry, fields, open.Row.MoodleUserId, MoodleJson.Bool(d.Settings, "approval") == true,
            f => MoodleJson.String(f, "fileurl") is { } url
                ? files.Register(userId, d.CourseId, url, MoodleJson.String(f, "filename"), MoodleJson.String(f, "mimetype"), MoodleJson.Number(f, "filesize"),
                    MoodleJson.Time(f, "timemodified"))
                : null,
            html => files.CleanHtml(userId, d.CourseId, html));
    }

    private static int Count(JsonElement body, string name) => (int)Math.Clamp(MoodleJson.Number(body, name) ?? 0, 0, int.MaxValue);

    private static MoodleParams Of(DatabaseRef d) => new MoodleParams().Add("databaseid", d.Id);
}
