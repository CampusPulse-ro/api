using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// What a student's screens would otherwise ask Campus Virtual for again and again, kept in memory for <see cref="For"/>
/// (CampusPulse-ro/api#210): per student, never shared between two, and only with the connection it was read with. Requests at the same
/// moment wait for one read. It is forgotten when the student connects or disconnects, and after every change they make (their progress in a
/// course may have moved), but messages.
/// </summary>
public sealed class CampusVirtualKept(IMemoryCache cache, TimeProvider time)
{
    public static readonly TimeSpan For = TimeSpan.FromMinutes(10);

    private sealed record Entry(Task Read, byte[] Connection, DateTimeOffset At, bool Background);

    private readonly Lock _gate = new();

    /// <summary>What was kept, or <paramref name="read"/>'s answer, kept from now on. <paramref name="fresh"/>: read again in any case. A read
    /// that fails is kept for nobody but those already waiting for it. <paramref name="read"/> isn't cancelled with the request that began it:
    /// others may be waiting too.</summary>
    public async Task<T> GetAsync<T>(OpenConnection open, bool fresh, Func<Task<T>> read, CancellationToken cancellationToken) where T : class
    {
        var key = (nameof(CampusVirtualKept), open.Session.UserId, typeof(T));
        var background = open.Session.Background;
        TaskCompletionSource<T>? mine = null;
        Task<T> answer;
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (!fresh && cache.TryGetValue(key, out Entry? kept) && kept is not null && kept.Connection.AsSpan().SequenceEqual(open.Row.Nonce) && now - kept.At < For
                && !kept.Read.IsFaulted && (kept.Read.IsCompleted || !kept.Background || background)) // a screen doesn't wait for the poller's turn
            {
                answer = (Task<T>)kept.Read;
            }
            else
            {
                mine = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                answer = mine.Task;
                cache.Set(key, new Entry(answer, open.Row.Nonce!, now, background), For);
            }
        }

        if (mine is not null)
        {
            _ = FillAsync(mine, read);
        }

        return await answer.WaitAsync(cancellationToken);
    }

    /// <summary>What is kept already, without asking, when it isn't older than <paramref name="maxAge"/> (<see cref="For"/>); null when nothing is.</summary>
    public T? Peek<T>(OpenConnection open, TimeSpan? maxAge = null) where T : class =>
        cache.TryGetValue((nameof(CampusVirtualKept), open.Session.UserId, typeof(T)), out Entry? kept) && kept is { Read.IsCompletedSuccessfully: true }
            && kept.Connection.AsSpan().SequenceEqual(open.Row.Nonce) && time.GetUtcNow() - kept.At < (maxAge ?? For) ? ((Task<T>)kept.Read).Result : null;

    /// <summary>Taken before a read that <see cref="Put"/> keeps once it is done: gone after a change of the student's (<see cref="Forget"/>).</summary>
    public object Reading(OpenConnection open)
    {
        var key = (nameof(CampusVirtualKept), open.Session.UserId, nameof(Reading));
        lock (_gate)
        {
            return cache.TryGetValue(key, out object? reading) && reading is not null ? reading : cache.Set(key, new object(), TimeSpan.FromHours(1));
        }
    }

    /// <summary>Keeps what was just read, for at most <paramref name="maxAge"/>, in place of what was. Not when the student changed something since
    /// <paramref name="reading"/> was taken: the read may be of before (api#264).</summary>
    public void Put<T>(OpenConnection open, T value, DateTimeOffset at, TimeSpan maxAge, object? reading = null) where T : class
    {
        lock (_gate)
        {
            if (reading is not null
                && !(cache.TryGetValue((nameof(CampusVirtualKept), open.Session.UserId, nameof(Reading)), out object? now) && ReferenceEquals(now, reading)))
            {
                return;
            }

            cache.Set((nameof(CampusVirtualKept), open.Session.UserId, typeof(T)), new Entry(Task.FromResult(value), open.Row.Nonce!, at, false), maxAge);
        }
    }

    /// <summary>The connection is gone or another one: nothing of it stays.</summary>
    public void ForgetAll(Guid userId)
    {
        Forget(userId);
        cache.Remove((nameof(CampusVirtualKept), userId, typeof(KeptAnnouncements)));
    }

    /// <summary>The student changed something: their courses are read again (their progress may have moved), and their sign-ups.</summary>
    public void Forget(Guid userId)
    {
        lock (_gate)
        {
            cache.Remove((nameof(CampusVirtualKept), userId, typeof(StudentCourseList)));
            cache.Remove((nameof(CampusVirtualKept), userId, typeof(StudentCourseDetails)));
            cache.Remove((nameof(CampusVirtualKept), userId, typeof(StudentInstitution)));
            cache.Remove((nameof(CampusVirtualKept), userId, typeof(KeptSignups)));
            cache.Remove((nameof(CampusVirtualKept), userId, typeof(KeptAssignments)));
            cache.Remove((nameof(CampusVirtualKept), userId, typeof(KeptHandIns)));
            cache.Remove((nameof(CampusVirtualKept), userId, nameof(Reading)));
        }
    }

    private static async Task FillAsync<T>(TaskCompletionSource<T> answer, Func<Task<T>> read)
    {
        try
        {
            answer.SetResult(await read());
        }
        catch (Exception e)
        {
            answer.SetException(e);
            _ = answer.Task.Exception; // looked at, also when the one that asked went away
        }
    }
}

/// <summary>A course the student is enrolled in, as their own list says it.</summary>
public sealed record StudentCourse(long Id, string ShortName, string FullName, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, double? Progress);

/// <summary>The student's courses, in Campus Virtual's order.</summary>
public sealed record StudentCourseList(IReadOnlyList<StudentCourse> Courses);

public sealed record StudentInstitution(string? Value);

public sealed record CourseContact(long Id, string Name);

/// <summary>What the course itself says: its category, its text (addresses of teachers are looked for in it) and its teaching staff.</summary>
public sealed record CourseDetails(long Id, string ShortName, string FullName, string? CategoryName, string? Summary, IReadOnlyList<CourseContact> Contacts);

/// <summary>The details of the student's courses. <see cref="NoAccess"/>: those they are enrolled in and can't open; only names come back.</summary>
public sealed record StudentCourseDetails(IReadOnlyList<CourseDetails> Courses, IReadOnlySet<long> NoAccess);

/// <summary>
/// The student's courses, for every screen that needs them (CampusPulse-ro/api#210): read once and kept ten minutes
/// (<see cref="CampusVirtualKept"/>). <b>A kept list never says no:</b> it decides neither whether a change is allowed nor that a course isn't
/// the student's (<see cref="FindAsync"/> reads again first).
/// </summary>
public sealed class CampusVirtualCourseLists(MoodleClient moodle, CampusVirtualKept kept)
{
    public async Task<IReadOnlyList<StudentCourse>> CoursesAsync(OpenConnection open, bool fresh, CancellationToken cancellationToken) =>
        (await kept.GetAsync(open, fresh, () => ReadAsync(open), cancellationToken)).Courses;

    /// <summary>The course, when the student is enrolled in it: read again before saying that they aren't.</summary>
    public async Task<StudentCourse?> FindAsync(OpenConnection open, long courseId, bool fresh, CancellationToken cancellationToken) =>
        (await CoursesAsync(open, fresh, cancellationToken)).FirstOrDefault(c => c.Id == courseId)
            ?? (fresh ? null : (await CoursesAsync(open, fresh: true, cancellationToken)).FirstOrDefault(c => c.Id == courseId));

    /// <summary>The details of every course on the student's list as it is kept: <paramref name="fresh"/> goes with a list just read fresh.</summary>
    public Task<StudentCourseDetails> DetailsAsync(OpenConnection open, bool fresh, CancellationToken cancellationToken) =>
        kept.GetAsync(open, fresh, async () => await ReadDetailsAsync(open, await CoursesAsync(open, fresh: false, CancellationToken.None)), cancellationToken);

    /// <summary>What the student's own profile says of their faculty and cohort; null when it says nothing.</summary>
    public async Task<string?> InstitutionAsync(OpenConnection open, bool fresh, CancellationToken cancellationToken) =>
        (await kept.GetAsync(open, fresh, async () => new StudentInstitution(await moodle.ReadOwnUserAsync(open.Session, open.Row.MoodleUserId, CancellationToken.None) is { } me
            ? MoodleJson.String(me, "institution") : null), cancellationToken)).Value;

    /// <summary>A course's teaching staff: from the details when they are kept, else its own read.</summary>
    public async Task<IReadOnlySet<long>> StaffAsync(OpenConnection open, long courseId, CancellationToken cancellationToken)
    {
        var course = kept.Peek<StudentCourseDetails>(open)?.Courses.FirstOrDefault(c => c.Id == courseId)
            ?? Details(await moodle.ReadAsync(open.Session, MoodleFunctions.CoursesByField, new MoodleParams().Add("field", "id").Add("value", courseId),
                cancellationToken)).Courses.FirstOrDefault(c => c.Id == courseId);
        return (course?.Contacts ?? []).Select(c => c.Id).ToHashSet();
    }

    private async Task<StudentCourseList> ReadAsync(OpenConnection open)
    {
        var body = await moodle.ReadAsync(open.Session, MoodleFunctions.UsersCourses, new MoodleParams().Add("userid", open.Row.MoodleUserId), CancellationToken.None);
        return new StudentCourseList([.. (body.ValueKind == JsonValueKind.Array ? body.EnumerateArray() : Enumerable.Empty<JsonElement>())
            .Where(c => MoodleJson.Number(c, "id") is not null)
            .Select(c => new StudentCourse(MoodleJson.Number(c, "id")!.Value, MoodleJson.String(c, "shortname") ?? "", MoodleText.Formatted(MoodleJson.String(c, "fullname") ?? ""),
                MoodleJson.Time(c, "startdate"), MoodleJson.Time(c, "enddate"),
                c.TryGetProperty("progress", out var p) && p.ValueKind == JsonValueKind.Number ? Math.Round(p.GetDouble(), 1) : null))]);
    }

    private async Task<StudentCourseDetails> ReadDetailsAsync(OpenConnection open, IReadOnlyList<StudentCourse> courses) => courses.Count == 0
        ? new StudentCourseDetails([], new HashSet<long>())
        : Details(await moodle.ReadAsync(open.Session, MoodleFunctions.CoursesByField, new MoodleParams().Add("field", "ids")
            .Add("value", string.Join(',', courses.Select(c => c.Id))), CancellationToken.None));

    private static StudentCourseDetails Details(JsonElement body) => new(
        [.. MoodleJson.Array(body, "courses").Where(c => MoodleJson.Number(c, "id") is not null).Select(c => new CourseDetails(MoodleJson.Number(c, "id")!.Value,
            MoodleJson.String(c, "shortname") ?? "", MoodleText.Formatted(MoodleJson.String(c, "fullname") ?? ""), MoodleJson.String(c, "categoryname"),
            MoodleJson.String(c, "summary"), [.. MoodleJson.Array(c, "contacts").Where(x => MoodleJson.Number(x, "id") is not null)
                .Select(x => new CourseContact(MoodleJson.Number(x, "id")!.Value, MoodleText.Formatted(MoodleJson.String(x, "fullname") ?? "")))]))],
        // "No access rights in course context": only the names come back.
        MoodleJson.Array(body, "warnings").Where(w => MoodleJson.String(w, "item") == "course").Select(w => MoodleJson.Number(w, "itemid")).OfType<long>().ToHashSet());
}
