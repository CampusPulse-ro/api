using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CampusPulse.Api.Timetable;
using CampusPulse.Domain.CampusVirtual;
using CampusPulse.Domain.Timetable;
using CampusPulse.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>A choice (Moodle's poll) or a group choice (the plugin UPT uses for lab slots: joining an option puts the
/// student in that course group).</summary>
public enum CampusVirtualChoiceKind
{
    Choice,
    Group,
}

public enum CampusVirtualChoiceState
{
    Open,
    NotOpen,
    Closed,
}

/// <summary>A weekday and time read from an option's name ("[DSA] - Tuesday 18:00 - 20:00", "Marți 16-18");
/// <see cref="EndsAt"/> null when the name gives only the start.</summary>
public sealed record CampusVirtualSlot(DayOfWeek Day, TimeOnly? StartsAt, TimeOnly? EndsAt);

/// <summary>A class of the student's timetable at the same time as a slot (another course's).</summary>
public sealed record CampusVirtualSlotClash(string Subject, IReadOnlyList<ActivityKind> Kinds, TimeOnly StartsAt, TimeOnly EndsAt, string? Room);

/// <summary>An option. <see cref="Capacity"/>: its limit (null: none); <see cref="Taken"/>: answers so far, when Moodle
/// shows them; <see cref="Full"/>: no place left (it can't be chosen unless already the student's); <see cref="Clashes"/>:
/// the student's other classes at that time, when the name gives a time and the student has a timetable.</summary>
public sealed record CampusVirtualChoiceOption(long Id, string Text, long? GroupId, int? Capacity, int? Taken, bool Full, bool Chosen,
    CampusVirtualSlot? Slot, IReadOnlyList<CampusVirtualSlotClash> Clashes);

/// <summary>
/// A choice or group choice and the student's answer (CampusPulse-ro/api#86). <see cref="AllowMultiple"/> is null for a group
/// choice (the API joins one group). <see cref="AllowUpdate"/>: whether the answer can be changed or withdrawn later; null for a
/// group choice when Campus Virtual didn't say, so that it may be final (Moodle's own check is the last one there). <see cref="CanAnswer"/>/<see cref="CanRemove"/>: what the API would send now (<see cref="Reason"/>
/// why not).
/// </summary>
public sealed record CampusVirtualChoice(long Cmid, long Id, long CourseId, CampusVirtualChoiceKind Kind, string Name, string IntroHtml,
    DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, CampusVirtualChoiceState State, bool? AllowMultiple, bool? AllowUpdate, bool Answered,
    bool CanAnswer, bool CanRemove, CampusVirtualNotEditable? Reason, IReadOnlyList<CampusVirtualChoiceOption> Options, string CvUrl,
    bool Watched = false);

/// <summary>The options the student picks: one, or several where the choice allows it.</summary>
public sealed record CampusVirtualChoiceAnswer(IReadOnlyList<long> OptionIds);

/// <summary>An open or upcoming sign-up (choice or group choice) in one of the student's courses; <see cref="Chosen"/>:
/// the student's answer (option names), for open ones; <see cref="Watched"/>: the student asked to be told when it opens
/// (a <c>signupOpens</c> watch, api#101).</summary>
public sealed record CampusVirtualSignup(long Cmid, long CourseId, string CourseName, CampusVirtualChoiceKind Kind, string Name,
    DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, CampusVirtualChoiceState State, IReadOnlyList<string> Chosen, bool Watched = false);

/// <summary>Open sign-ups first (the soonest closing first), then upcoming ones (the soonest opening first).</summary>
public sealed record CampusVirtualSignups(IReadOnlyList<CampusVirtualSignup> Items, DateTimeOffset AsOf);

/// <summary>The sign-ups of all the student's courses as last read (CampusPulse-ro/api#219). <see cref="Asked"/>: the courses that were asked;
/// <see cref="Enrolled"/>: all they were in.</summary>
public sealed record KeptSignups(IReadOnlyList<CampusVirtualSignup> Items, IReadOnlySet<long> Asked, IReadOnlySet<long> Enrolled, DateTimeOffset AsOf);

/// <summary>Reading UPT's lab-slot names.</summary>
public static partial class ChoiceSlots
{
    private static readonly Dictionary<string, DayOfWeek> Days = new(StringComparer.Ordinal)
    {
        ["monday"] = DayOfWeek.Monday,
        ["mon"] = DayOfWeek.Monday,
        ["luni"] = DayOfWeek.Monday,
        ["tuesday"] = DayOfWeek.Tuesday,
        ["tue"] = DayOfWeek.Tuesday,
        ["tues"] = DayOfWeek.Tuesday,
        ["marti"] = DayOfWeek.Tuesday,
        ["wednesday"] = DayOfWeek.Wednesday,
        ["wed"] = DayOfWeek.Wednesday,
        ["miercuri"] = DayOfWeek.Wednesday,
        ["thursday"] = DayOfWeek.Thursday,
        ["thu"] = DayOfWeek.Thursday,
        ["thur"] = DayOfWeek.Thursday,
        ["thurs"] = DayOfWeek.Thursday,
        ["joi"] = DayOfWeek.Thursday,
        ["friday"] = DayOfWeek.Friday,
        ["fri"] = DayOfWeek.Friday,
        ["vineri"] = DayOfWeek.Friday,
        ["saturday"] = DayOfWeek.Saturday,
        ["sambata"] = DayOfWeek.Saturday,
        ["sunday"] = DayOfWeek.Sunday,
        ["duminica"] = DayOfWeek.Sunday,
    };

    /// <summary>The weekday and time an option's name gives, or null without a weekday. The time is read after the
    /// weekday, so a group number before it ("Grupa 2-3 Marți 16-18") isn't taken for one.</summary>
    public static CampusVirtualSlot? Parse(string text)
    {
        var folded = CourseNames.Fold(text);
        var day = DayName().Match(folded);
        if (!day.Success || !Days.TryGetValue(day.Value, out var weekday))
        {
            return null;
        }

        var rest = folded[(day.Index + day.Length)..];
        if (TimeRange().Match(rest) is { Success: true } range && Time(range, 1) is { } start && Time(range, 3) is { } end && end > start)
        {
            return new CampusVirtualSlot(weekday, start, end);
        }

        return SingleTime().Match(rest) is { Success: true } single && Time(single, 1) is { } at
            ? new CampusVirtualSlot(weekday, at, null)
            : new CampusVirtualSlot(weekday, null, null);
    }

    private static TimeOnly? Time(Match match, int hourGroup)
    {
        var hour = int.Parse(match.Groups[hourGroup].ValueSpan, CultureInfo.InvariantCulture);
        var minutes = match.Groups[hourGroup + 1].Success ? int.Parse(match.Groups[hourGroup + 1].ValueSpan, CultureInfo.InvariantCulture) : 0;
        return hour is >= 0 and <= 23 && minutes is >= 0 and <= 59 ? new TimeOnly(hour, minutes) : null;
    }

    /// <summary>The student's classes of other courses at a slot's time, in the coming two weeks of their timetable.</summary>
    public static IReadOnlyList<CampusVirtualSlotClash> Clashes(CampusVirtualSlot? slot, IReadOnlyList<OccurrenceResponse> timetable, long courseId)
    {
        if (slot is not { StartsAt: { } start })
        {
            return [];
        }

        var end = slot.EndsAt ?? start.AddHours(2);
        return [.. timetable.Where(o => o.Date.DayOfWeek == slot.Day && o.StartsAt < end && start < o.EndsAt
                && CampusVirtualCourses.CourseIdOf(o.CampusVirtualUrl) != courseId)
            .Select(o => new CampusVirtualSlotClash(o.Subject, o.Kinds, o.StartsAt, o.EndsAt, o.Room))
            .DistinctBy(c => (c.Subject, c.StartsAt, c.EndsAt)).OrderBy(c => c.StartsAt)];
    }

    [GeneratedRegex(@"\b(monday|tuesday|wednesday|thursday|friday|saturday|sunday|mon|tues?|wed|thu(?:rs?)?|fri|luni|marti|miercuri|joi|vineri|sambata|duminica)\b")]
    private static partial Regex DayName();

    [GeneratedRegex(@"\b(\d{1,2})(?:[:.](\d{2}))?\s*(?:-|–|—|to|pana la)\s*(\d{1,2})(?:[:.](\d{2}))?\b")]
    private static partial Regex TimeRange();

    [GeneratedRegex(@"\b(\d{1,2})[:.](\d{2})\b")]
    private static partial Regex SingleTime();
}

/// <summary>An activity behind a choice endpoint: its course module, instance, course, kind, and Moodle's settings (a
/// choice's) or its course-contents module (a group choice's: name, description, dates).</summary>
public sealed record ChoiceRef(long Cmid, long Id, long CourseId, CampusVirtualChoiceKind Kind, JsonElement Source);

/// <summary>
/// Choices and group choices through the API (CampusPulse-ro/api#86): one with its options and the student's answer,
/// answering and withdrawing (checked against a fresh read first: open, the options there, not full, as many as allowed,
/// updates allowed), and the open and upcoming sign-ups of the student's courses.
/// </summary>
public sealed class CampusVirtualChoices(MoodleClient moodle, CampusVirtualCourseLists lists, CampusVirtualKept kept, CampusVirtualFiles files, TimeProvider time, IOptions<CampusVirtualOptions> options,
    TimetableCache timetable, CampusPulseDbContext db, IMemoryCache cache)
{
    /// <summary>How long a group choice's <c>allowUpdate</c> is kept, for every student who opens it: a teacher's setting, and at an
    /// opening everyone reads the choice every few seconds.</summary>
    private static readonly TimeSpan SettingKept = TimeSpan.FromMinutes(10);

    /// <summary>How long the groups that are a group choice's options are kept, for every student: whose groups they are is asked each time.</summary>
    private static readonly TimeSpan OptionsKept = TimeSpan.FromHours(6);

    private static readonly HashSet<string> NotFoundCodes = new(StringComparer.Ordinal)
    {
        "invalidrecord", "invalidcoursemodule", "invalidparameter", "requireloginerror", "nopermissions", "errorcoursecontextnotvalid",
    };

    private string Site => options.Value.BaseUrl.TrimEnd('/');

    /// <summary>The choice or group choice at <paramref name="cmid"/>, or 404.</summary>
    public async Task<ChoiceRef> FindAsync(OpenConnection open, long cmid, CancellationToken cancellationToken)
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

        if (cm is not { } module || MoodleJson.Number(module, "course") is not { } courseId || MoodleJson.Number(module, "instance") is not { } instance)
        {
            throw new CampusVirtualNotFoundException();
        }

        switch (MoodleJson.String(module, "modname"))
        {
            case "choice":
                var choices = await moodle.ReadAsync(open.Session, MoodleFunctions.ChoicesByCourses, new MoodleParams().AddList("courseids", [courseId]),
                    cancellationToken);
                var settings = MoodleJson.Array(choices, "choices").FirstOrDefault(c => MoodleJson.Number(c, "coursemodule") == cmid);
                return settings.ValueKind == JsonValueKind.Object
                    ? new ChoiceRef(cmid, MoodleJson.Number(settings, "id") ?? instance, courseId, CampusVirtualChoiceKind.Choice, settings)
                    : throw new CampusVirtualNotFoundException();
            case "choicegroup":
                var contents = await moodle.ReadAsync(open.Session, MoodleFunctions.CourseContents, new MoodleParams().Add("courseid", courseId)
                    .Add("options[0][name]", "cmid").Add("options[0][value]", cmid), cancellationToken);
                var found = (contents.ValueKind == JsonValueKind.Array ? contents.EnumerateArray() : Enumerable.Empty<JsonElement>())
                    .SelectMany(s => MoodleJson.Array(s, "modules")).FirstOrDefault(m => MoodleJson.Number(m, "id") == cmid);
                return found.ValueKind == JsonValueKind.Object
                    ? new ChoiceRef(cmid, instance, courseId, CampusVirtualChoiceKind.Group, found)
                    : throw new CampusVirtualNotFoundException(); // hidden from the student
            default:
                throw new CampusVirtualNotFoundException();
        }
    }

    /// <summary>The choice with its options and the student's answer, and <c>watched</c> (a <c>signupOpens</c> watch).</summary>
    public async Task<CampusVirtualChoice> ChoiceAsync(OpenConnection open, ChoiceRef choice, StudentTimetableChoices? student,
        CancellationToken cancellationToken) =>
        await ReadChoiceAsync(open, choice, student, cancellationToken) with
        {
            Watched = (await WatchedAsync(open.Session.UserId, [choice.Cmid], cancellationToken)).Count > 0,
        };

    /// <summary>Of <paramref name="cmids"/>, those the student watches for their opening (asked for).</summary>
    private async Task<HashSet<long>> WatchedAsync(Guid userId, IReadOnlyCollection<long> cmids, CancellationToken cancellationToken) =>
        (await db.CampusVirtualWatches.AsNoTracking()
            .Where(w => w.UserId == userId && w.Kind == CampusVirtualWatchKind.SignupOpens && w.Asked && cmids.Contains(w.Cmid)).Select(w => w.Cmid)
            .ToListAsync(cancellationToken)).ToHashSet();

    private async Task<CampusVirtualChoice> ReadChoiceAsync(OpenConnection open, ChoiceRef choice, StudentTimetableChoices? student,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var classes = await TimetableAsync(student, cancellationToken);
        var session = open.Session;
        if (choice.Kind == CampusVirtualChoiceKind.Group)
        {
            var dates = Dates(choice.Source);
            var state = StateOf(dates.Opens, dates.Closes, now);
            var body = await moodle.ReadChoiceGroupOptionsAsync(session, choice.Id, open.Row.MoodleUserId, cancellationToken);
            var groupOptions = MoodleJson.Array(body, "options").Select(o => GroupOption(o, classes, choice.CourseId)).OfType<CampusVirtualChoiceOption>()
                .ToList();
            var answered = groupOptions.Any(o => o.Chosen);
            var mayUpdate = await AllowUpdateAsync(session, choice, cancellationToken);
            var (canAnswer, canRemove, reason) = Allowed(state, answered, mayUpdate, groupOptions);
            var description = files.CleanHtml(session.UserId, choice.CourseId, MoodleJson.String(choice.Source, "description"));
            await files.SaveAsync(cancellationToken);
            return new CampusVirtualChoice(choice.Cmid, choice.Id, choice.CourseId, choice.Kind,
                MoodleText.Formatted(MoodleJson.String(choice.Source, "name") ?? ""), description, dates.Opens, dates.Closes, state,
                null, mayUpdate, answered, canAnswer, canRemove, reason, groupOptions, ModuleUrl("choicegroup", choice.Cmid));
        }

        var settings = choice.Source;
        var opens = MoodleJson.Time(settings, "timeopen");
        var closes = MoodleJson.Time(settings, "timeclose");
        var choiceState = StateOf(opens, closes, now);
        var allowUpdate = MoodleJson.Bool(settings, "allowupdate") == true;
        var limited = MoodleJson.Bool(settings, "limitanswers") == true;
        var optionsBody = await moodle.ReadAsync(session, MoodleFunctions.ChoiceOptions, new MoodleParams().Add("choiceid", choice.Id), cancellationToken);
        var raw = MoodleJson.Array(optionsBody, "options").ToList();
        List<CampusVirtualChoiceOption> list;
        if (raw.Count > 0)
        {
            list = [.. raw.Select(o => ChoiceOption(o, limited, classes, choice.CourseId)).OfType<CampusVirtualChoiceOption>()];
        }
        else
        {
            // A closed (or not yet open) choice lists no options; its results still name them and the student's answer.
            var results = await moodle.ReadAsync(session, MoodleFunctions.ChoiceResults, new MoodleParams().Add("choiceid", choice.Id), cancellationToken);
            var mine = MoodleJson.Array(results, "userresponse").Select(r => MoodleJson.Number(r, "optionid")).OfType<long>().ToHashSet();
            list = [.. MoodleJson.Array(results, "options").Where(o => MoodleJson.Number(o, "id") is not null).Select(o =>
            {
                var text = MoodleText.Formatted(MoodleJson.String(o, "text") ?? "");
                var slot = ChoiceSlots.Parse(text);
                return new CampusVirtualChoiceOption(MoodleJson.Number(o, "id")!.Value, text, null,
                    limited ? (int?)MoodleJson.Number(o, "maxanswer") : null, (int?)MoodleJson.Number(o, "numberofuser"), false,
                    mine.Contains(MoodleJson.Number(o, "id")!.Value), slot, ChoiceSlots.Clashes(slot, classes, choice.CourseId));
            })];
        }

        var isAnswered = list.Any(o => o.Chosen);
        var (can, remove, why) = Allowed(choiceState, isAnswered, allowUpdate, list);
        var intro = files.CleanHtml(session.UserId, choice.CourseId, MoodleJson.String(settings, "intro"));
        await files.SaveAsync(cancellationToken);
        return new CampusVirtualChoice(choice.Cmid, choice.Id, choice.CourseId, choice.Kind, MoodleText.Formatted(MoodleJson.String(settings, "name") ?? ""),
            intro, opens, closes, choiceState, MoodleJson.Bool(settings, "allowmultiple") == true, allowUpdate, isAnswered, can, remove, why, list,
            ModuleUrl("choice", choice.Cmid));
    }

    private static CampusVirtualChoiceOption? ChoiceOption(JsonElement o, bool limited, IReadOnlyList<OccurrenceResponse> classes, long courseId)
    {
        if (MoodleJson.Number(o, "id") is not { } id)
        {
            return null;
        }

        var text = MoodleText.Formatted(MoodleJson.String(o, "text") ?? "");
        var capacity = limited ? (int?)MoodleJson.Number(o, "maxanswers") : null;
        var taken = (int?)MoodleJson.Number(o, "countanswers");
        var chosen = MoodleJson.Bool(o, "checked") == true;
        var slot = ChoiceSlots.Parse(text);
        return new CampusVirtualChoiceOption(id, text, null, capacity, taken, !chosen && MoodleJson.Bool(o, "disabled") == true, chosen, slot,
            ChoiceSlots.Clashes(slot, classes, courseId));
    }

    private static CampusVirtualChoiceOption? GroupOption(JsonElement o, IReadOnlyList<OccurrenceResponse> classes, long courseId)
    {
        if (MoodleJson.Number(o, "id") is not { } id)
        {
            return null;
        }

        var chosen = MoodleJson.Bool(o, "checked") == true;
        var capacity = (int?)MoodleJson.Number(o, "maxanswers");
        var taken = (int?)MoodleJson.Number(o, "countanswers");
        var full = !chosen && MoodleJson.Bool(o, "disabled") == true;
        var text = MoodleText.Formatted(MoodleJson.String(o, "name") ?? "");
        if (full && text.EndsWith(')') && text.LastIndexOf(" (", StringComparison.Ordinal) is var at and > 0)
        {
            text = text[..at]; // the plugin appends "(Full)", in the student's language
        }

        var slot = ChoiceSlots.Parse(text);
        return new CampusVirtualChoiceOption(id, text, MoodleJson.Number(o, "groupid"), capacity is > 0 ? capacity : null, taken, full, chosen, slot,
            ChoiceSlots.Clashes(slot, classes, courseId));
    }

    /// <summary>Whether a group choice's answer may be changed, as its view in the official app says it; null when it doesn't (another
    /// version of the plugin, no answer): the choice itself is still shown.</summary>
    private async Task<bool?> AllowUpdateAsync(MoodleSession session, ChoiceRef choice, CancellationToken cancellationToken)
    {
        var key = (nameof(CampusVirtualChoices), choice.Cmid);
        if (cache.TryGetValue(key, out bool? kept))
        {
            return kept;
        }

        try
        {
            var (_, data) = Questionnaires.Content(await moodle.ReadAsync(session, MoodleFunctions.MobileContent,
                MobileContent.ChoiceGroupView(choice.Cmid, choice.CourseId), cancellationToken));
            bool? allowed = !data.TryGetValue("allowupdate", out var value) ? null : value.ToString() switch
            {
                "1" => true,
                "0" => false,
                _ => null,
            };
            return cache.Set(key, allowed, SettingKept);
        }
        catch (Exception e) when (e is MoodleErrorException or QuestionnaireFormatException)
        {
            return cache.Set<bool?>(key, null, SettingKept);
        }
        catch (MoodleUnavailableException)
        {
            return null;
        }
    }

    private static (bool CanAnswer, bool CanRemove, CampusVirtualNotEditable? Reason) Allowed(CampusVirtualChoiceState state, bool answered,
        bool? allowUpdate, IReadOnlyList<CampusVirtualChoiceOption> options)
    {
        if (state != CampusVirtualChoiceState.Open)
        {
            return (false, false, state == CampusVirtualChoiceState.NotOpen ? CampusVirtualNotEditable.NotOpen : CampusVirtualNotEditable.Closed);
        }

        if (answered && allowUpdate == false)
        {
            return (false, false, CampusVirtualNotEditable.Submitted);
        }

        return (options.Any(o => !o.Full), answered, null);
    }

    public static CampusVirtualChoiceState StateOf(DateTimeOffset? opens, DateTimeOffset? closes, DateTimeOffset now) =>
        opens is { } o && now < o ? CampusVirtualChoiceState.NotOpen
        : closes is { } c && now > c ? CampusVirtualChoiceState.Closed
        : CampusVirtualChoiceState.Open;

    /// <summary>A choice's or group choice's name and window, from what <see cref="FindAsync"/> read (no further call).</summary>
    public static (string Name, DateTimeOffset? Opens, DateTimeOffset? Closes) WindowOf(ChoiceRef choice)
    {
        var name = MoodleText.Formatted(MoodleJson.String(choice.Source, "name") ?? "");
        var (opens, closes) = choice.Kind == CampusVirtualChoiceKind.Group ? Dates(choice.Source)
            : (MoodleJson.Time(choice.Source, "timeopen"), MoodleJson.Time(choice.Source, "timeclose"));
        return (name, opens, closes);
    }

    /// <summary>A group choice's window from its course-contents module (the plugin's own dates).</summary>
    private static (DateTimeOffset? Opens, DateTimeOffset? Closes) Dates(JsonElement module)
    {
        var dates = MoodleJson.Array(module, "dates").ToList();
        DateTimeOffset? Of(string kind) => dates.Where(d => MoodleJson.String(d, "dataid") == kind).Select(d => MoodleJson.Time(d, "timestamp"))
            .FirstOrDefault(t => t is not null);
        return (Of("timeopen"), Of("timeclose"));
    }

    private async Task<IReadOnlyList<OccurrenceResponse>> TimetableAsync(StudentTimetableChoices? student, CancellationToken cancellationToken)
    {
        if (student is null)
        {
            return [];
        }

        var today = RomanianTime.Today(time);
        return (await timetable.GetAsync(cancellationToken)).ForStudent(student, today, today.AddDays(13));
    }

    /// <summary>
    /// Answers the choice with <paramref name="optionIds"/>, after a fresh read says it is open, the options are there and
    /// not full (unless already the student's), as many as it takes, and an answer may be changed. Moodle's own refusals
    /// come back as problems: a place taken meanwhile 409 <c>campus-virtual-choice-full</c>. Answers the choice read again.
    /// </summary>
    public async Task<(CampusVirtualChoice? Choice, ChoiceRefusal? Refusal)> AnswerAsync(OpenConnection open, long cmid, IReadOnlyList<long> optionIds,
        StudentTimetableChoices? student, CancellationToken cancellationToken)
    {
        var choice = await FindAsync(open, cmid, cancellationToken);
        var before = await ChoiceAsync(open, choice, student, cancellationToken);
        var ids = optionIds.Distinct().ToList();
        if (!before.CanAnswer)
        {
            return (null, ChoiceRefusal.NotAllowed(before.Reason ?? CampusVirtualNotEditable.NotAllowed));
        }

        if (ids.Count == 0)
        {
            return (null, ChoiceRefusal.Input(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Empty)));
        }

        if (ids.Count > 1 && before.AllowMultiple != true)
        {
            return (null, ChoiceRefusal.Input(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.TooMany, Max: 1)));
        }

        if (ids.Any(id => before.Options.All(o => o.Id != id)))
        {
            return (null, ChoiceRefusal.Input(new CampusVirtualInputProblem(CampusVirtualInputProblemKind.Option)));
        }

        if (before.Options.FirstOrDefault(o => ids.Contains(o.Id) && o.Full) is { } full)
        {
            return (null, ChoiceRefusal.FullOption(full.Id));
        }

        try
        {
            if (choice.Kind == CampusVirtualChoiceKind.Group)
            {
                await moodle.WriteAsync(open.Session, MoodleFunctions.SubmitChoiceGroup, new MoodleParams().Add("choicegroupid", choice.Id)
                    .Add("data[0][name]", "responses").Add("data[0][value]", ids[0]), cancellationToken);
            }
            else
            {
                var answer = await moodle.WriteAsync(open.Session, MoodleFunctions.SubmitChoice, new MoodleParams().Add("choiceid", choice.Id)
                    .AddList("responses", ids), cancellationToken);
                if (!MoodleJson.Array(answer, "answers").Any())
                {
                    throw new MoodleWriteRefusedException([]);
                }
            }
        }
        catch (MoodleErrorException e) when (ChoiceRefusal.Of(e, ids) is { } refusal)
        {
            return (null, refusal);
        }

        return (await ChoiceAsync(open, choice, student, cancellationToken), null);
    }

    /// <summary>Withdraws the student's answer, after a fresh read says it is open, answered, and may be changed.</summary>
    public async Task<(CampusVirtualChoice? Choice, ChoiceRefusal? Refusal)> RemoveAsync(OpenConnection open, long cmid,
        StudentTimetableChoices? student, CancellationToken cancellationToken)
    {
        var choice = await FindAsync(open, cmid, cancellationToken);
        var before = await ChoiceAsync(open, choice, student, cancellationToken);
        if (!before.CanRemove)
        {
            return (null, ChoiceRefusal.NotAllowed(before.Reason ?? CampusVirtualNotEditable.NotAllowed));
        }

        try
        {
            await moodle.WriteAsync(open.Session, choice.Kind == CampusVirtualChoiceKind.Group ? MoodleFunctions.DeleteChoiceGroup : MoodleFunctions.DeleteChoice,
                new MoodleParams().Add(choice.Kind == CampusVirtualChoiceKind.Group ? "choicegroupid" : "choiceid", choice.Id), cancellationToken);
        }
        catch (MoodleErrorException e) when (ChoiceRefusal.Of(e, []) is { } refusal)
        {
            return (null, refusal);
        }

        return (await ChoiceAsync(open, choice, student, cancellationToken), null);
    }

    // --- sign-ups ---

    /// <summary>The open and upcoming choices and group choices of the student's current courses (or of
    /// <paramref name="courseId"/>), with the student's answer to the open ones. <paramref name="fresh"/> false: as read in the last ten
    /// minutes, open or not by now's clock. Those of earlier years of study are current too: nobody leaves them on Campus Virtual, and some
    /// students repeat them. Free places aren't here: <see cref="ChoiceAsync"/> reads them, always now.</summary>
    public async Task<CampusVirtualSignups> SignupsAsync(OpenConnection open, long? courseId, bool fresh, CancellationToken cancellationToken)
    {
        var read = (fresh ? null : Kept(open, courseId)) ?? await ReadSignupsAsync(open, courseId, cancellationToken);
        var now = time.GetUtcNow();
        var items = read.Items.Where(i => courseId is null || i.CourseId == courseId).Select(i => i with { State = StateOf(i.OpensAt, i.ClosesAt, now) })
            .Where(i => i.State != CampusVirtualChoiceState.Closed).ToList();
        var watched = await WatchedAsync(open.Session.UserId, [.. items.Select(i => i.Cmid)], cancellationToken);
        return new CampusVirtualSignups([.. items.Select(i => i with { Watched = watched.Contains(i.Cmid) })
            .OrderBy(i => i.State == CampusVirtualChoiceState.Open ? 0 : 1)
            .ThenBy(i => i.State == CampusVirtualChoiceState.Open ? i.ClosesAt ?? DateTimeOffset.MaxValue : i.OpensAt ?? DateTimeOffset.MaxValue)
            .ThenBy(i => i.Name, StringComparer.Ordinal)], read.AsOf);
    }

    /// <summary>The kept copy, when it can answer: not for a course it didn't ask, nor when the student has enrolled in one since.</summary>
    private KeptSignups? Kept(OpenConnection open, long? courseId) => kept.Peek<KeptSignups>(open) is { } copy
        && (courseId is { } wanted ? copy.Asked.Contains(wanted) : kept.Peek<StudentCourseList>(open) is not { } list || list.Courses.All(c => copy.Enrolled.Contains(c.Id)))
            ? copy : null;

    private async Task<KeptSignups> ReadSignupsAsync(OpenConnection open, long? courseId, CancellationToken cancellationToken)
    {
        var reading = kept.Reading(open);
        var now = time.GetUtcNow();
        var asOf = CampusVirtualCourses.Truncated(now);
        var enrolled = courseId is { } wanted
            ? [await lists.FindAsync(open, wanted, fresh: false, cancellationToken) ?? throw new CampusVirtualNotFoundException()]
            : await lists.CoursesAsync(open, fresh: false, cancellationToken);
        var courses = enrolled.Where(c => courseId is not null || c.EndsAt is not { } end || end > now).ToDictionary(c => c.Id, c => c.FullName);

        var items = new List<CampusVirtualSignup>();
        if (courses.Count > 0)
        {
            await AddChoicesAsync(open, courses, items, now, cancellationToken);
            await AddGroupChoicesAsync(open, courses, items, now, cancellationToken);
        }

        var read = new KeptSignups(items, courses.Keys.ToHashSet(), enrolled.Select(c => c.Id).ToHashSet(), asOf);
        if (courseId is null)
        {
            kept.Put(open, read, asOf, CampusVirtualKept.For, reading);
        }

        return read;
    }

    private async Task AddChoicesAsync(OpenConnection open, Dictionary<long, string> courses, List<CampusVirtualSignup> items, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var choices = await moodle.ReadAsync(open.Session, MoodleFunctions.ChoicesByCourses, new MoodleParams().AddList("courseids", courses.Keys),
            cancellationToken);
        foreach (var c in MoodleJson.Array(choices, "choices"))
        {
            if (MoodleJson.Number(c, "coursemodule") is not { } cmid || MoodleJson.Number(c, "id") is not { } id
                || MoodleJson.Number(c, "course") is not { } course || !courses.TryGetValue(course, out var courseName))
            {
                continue;
            }

            var (opens, closes) = (MoodleJson.Time(c, "timeopen"), MoodleJson.Time(c, "timeclose"));
            var state = StateOf(opens, closes, now);
            if (state == CampusVirtualChoiceState.Closed)
            {
                continue;
            }

            IReadOnlyList<string> chosen = [];
            if (state == CampusVirtualChoiceState.Open)
            {
                var body = await moodle.ReadAsync(open.Session, MoodleFunctions.ChoiceOptions, new MoodleParams().Add("choiceid", id), cancellationToken);
                chosen = [.. MoodleJson.Array(body, "options").Where(o => MoodleJson.Bool(o, "checked") == true)
                    .Select(o => MoodleText.Formatted(MoodleJson.String(o, "text") ?? ""))];
            }

            items.Add(new CampusVirtualSignup(cmid, course, courseName, CampusVirtualChoiceKind.Choice, MoodleText.Formatted(MoodleJson.String(c, "name") ?? ""),
                opens, closes, state, chosen));
        }
    }

    /// <summary>Group choices have no list function: each course's contents, group choices only. The student's pick of one is the course group
    /// they are in among its options (the plugin's own rule), so one call has them all.</summary>
    private async Task AddGroupChoicesAsync(OpenConnection open, Dictionary<long, string> courses, List<CampusVirtualSignup> items, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ILookup<long, (long Id, string Name)>? groups = null;
        foreach (var (course, courseName) in courses)
        {
            JsonElement contents;
            try
            {
                contents = await moodle.ReadAsync(open.Session, MoodleFunctions.CourseContents, new MoodleParams().Add("courseid", course)
                    .Add("options[0][name]", "modname").Add("options[0][value]", "choicegroup")
                    .Add("options[1][name]", "excludecontents").Add("options[1][value]", true), cancellationToken);
            }
            catch (MoodleErrorException e) when (NotFoundCodes.Contains(e.ErrorCode))
            {
                continue; // no access any more
            }

            var found = (contents.ValueKind == JsonValueKind.Array ? contents.EnumerateArray() : Enumerable.Empty<JsonElement>())
                .SelectMany(s => MoodleJson.Array(s, "modules")).Where(m => MoodleJson.String(m, "modname") == "choicegroup"
                    && MoodleJson.Number(m, "visible") != 0 && MoodleJson.Bool(m, "uservisible") != false
                    && MoodleJson.Number(m, "id") is not null && MoodleJson.Number(m, "instance") is not null)
                .Select(m => (Module: m, Instance: MoodleJson.Number(m, "instance")!.Value, When: Dates(m)))
                .Select(m => (m.Module, m.Instance, m.When.Opens, m.When.Closes, State: StateOf(m.When.Opens, m.When.Closes, now)))
                .Where(m => m.State != CampusVirtualChoiceState.Closed).ToList();
            var openNow = found.Where(m => m.State == CampusVirtualChoiceState.Open).Select(m => m.Instance).ToList();
            var picks = new Dictionary<long, IReadOnlyList<string>>();
            if (openNow.Count > 0)
            {
                groups ??= await GroupsAsync(open, cancellationToken);
                picks = await PicksAsync(open, course, openNow, [.. groups[course]], cancellationToken);
            }

            items.AddRange(found.Select(m => new CampusVirtualSignup(MoodleJson.Number(m.Module, "id")!.Value, course, courseName, CampusVirtualChoiceKind.Group,
                MoodleText.Formatted(MoodleJson.String(m.Module, "name") ?? ""), m.Opens, m.Closes, m.State, picks.GetValueOrDefault(m.Instance) ?? [])));
        }
    }

    /// <summary>The course groups the student is in, by course.</summary>
    private async Task<ILookup<long, (long Id, string Name)>> GroupsAsync(OpenConnection open, CancellationToken cancellationToken) =>
        MoodleJson.Array(await moodle.ReadAsync(open.Session, MoodleFunctions.UserGroups, new MoodleParams().Add("courseid", 0).Add("userid", open.Row.MoodleUserId),
                cancellationToken), "groups")
            .Where(g => MoodleJson.Number(g, "id") is not null && MoodleJson.Number(g, "courseid") is not null)
            .ToLookup(g => MoodleJson.Number(g, "courseid")!.Value, g => (MoodleJson.Number(g, "id")!.Value, MoodleText.Formatted(MoodleJson.String(g, "name") ?? "")));

    /// <summary>What the student picked in each of a course's group choices: <paramref name="mine"/> among its options. A group of theirs that is no
    /// option of any was perhaps added to one since its options were read: those are read again, once for that group.</summary>
    private async Task<Dictionary<long, IReadOnlyList<string>>> PicksAsync(OpenConnection open, long course, IReadOnlyList<long> instances,
        IReadOnlyList<(long Id, string Name)> mine, CancellationToken cancellationToken)
    {
        if (mine.Count == 0)
        {
            return [];
        }

        var options = new Dictionary<long, IReadOnlySet<long>>();
        var old = new List<long>();
        foreach (var instance in instances)
        {
            if (cache.TryGetValue(("campus-virtual group choice options", instance), out IReadOnlySet<long>? known) && known is not null)
            {
                options[instance] = known;
                old.Add(instance);
            }
            else
            {
                options[instance] = await OptionGroupsAsync(open, instance, cancellationToken);
            }
        }

        var otherKey = ("campus-virtual groups that are no options", course);
        var other = cache.TryGetValue(otherKey, out IReadOnlySet<long>? seen) && seen is not null ? seen : new HashSet<long>();
        bool Stray(long group) => !other.Contains(group) && !options.Values.Any(o => o.Contains(group));
        if (mine.Any(g => Stray(g.Id)))
        {
            foreach (var instance in old)
            {
                options[instance] = await OptionGroupsAsync(open, instance, cancellationToken);
            }

            cache.Set(otherKey, (IReadOnlySet<long>)new HashSet<long>(other.Concat(mine.Select(g => g.Id).Where(Stray))), OptionsKept);
        }

        return options.ToDictionary(o => o.Key, o => (IReadOnlyList<string>)[.. mine.Where(g => o.Value.Contains(g.Id)).Select(g => g.Name)]);
    }

    /// <summary>The course groups that are a group choice's options, kept for every student: only their ids, no name, count or pick. What a student
    /// sees comes from their own reads: the sign-ups from their course's contents, the group's name from the list of their groups.</summary>
    private async Task<IReadOnlySet<long>> OptionGroupsAsync(OpenConnection open, long instance, CancellationToken cancellationToken) =>
        cache.Set(("campus-virtual group choice options", instance), (IReadOnlySet<long>)MoodleJson.Array(
            await moodle.ReadChoiceGroupOptionsAsync(open.Session, instance, open.Row.MoodleUserId, cancellationToken), "options")
            .Select(o => MoodleJson.Number(o, "groupid")).OfType<long>().ToHashSet(), OptionsKept);

    private string ModuleUrl(string modName, long cmid) => $"{Site}/mod/{modName}/view.php?id={cmid}";
}

/// <summary>Why a choice write wasn't sent, or what Moodle answered instead of making it.</summary>
public sealed record ChoiceRefusal(CampusVirtualNotEditable? Reason, bool Full, long? FullOptionId, CampusVirtualInputProblem? Problem)
{
    public static ChoiceRefusal Input(CampusVirtualInputProblem problem) => new(null, false, null, problem);

    public static ChoiceRefusal NotAllowed(CampusVirtualNotEditable reason) => new(reason, false, null, null);

    public static ChoiceRefusal FullOption(long? optionId) => new(null, true, optionId, null);

    /// <summary>The problem the API answers.</summary>
    public Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult ToProblem() =>
        Problem is { } input ? CampusVirtualProblems.InvalidInput([input])
        : Full ? CampusVirtualProblems.ChoiceFull(FullOptionId)
        : CampusVirtualProblems.NotAllowed(Reason);

    /// <summary>Moodle's refusals of a choice write (lab fixtures <c>choice/</c>, <c>plugins/</c>), as problems; null for any
    /// other error.</summary>
    public static ChoiceRefusal? Of(MoodleErrorException e, IReadOnlyList<long> optionIds) => e.ErrorCode switch
    {
        "choicefull" or "choicegroupfull" => FullOption(optionIds.Count == 1 ? optionIds[0] : null),
        "expired" => NotAllowed(CampusVirtualNotEditable.Closed),
        "notopenyet" => NotAllowed(CampusVirtualNotEditable.NotOpen),
        "missingrequiredcapability" or "multiplenotallowederror" => NotAllowed(CampusVirtualNotEditable.NotAllowed),
        _ => null,
    };
}
