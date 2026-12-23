namespace CampusPulse.Api.CampusVirtual;

/// <summary>What a call to Campus Virtual is for, which decides whose turn comes first (<see cref="CampusVirtualTurns"/>).</summary>
public enum CampusVirtualLane
{
    /// <summary>The student waits on it having done something: saves, sends, uploads, and everything in a quiz attempt.</summary>
    Action,

    /// <summary>A screen loads.</summary>
    Reading,

    /// <summary>Nobody waits: the poller's checks.</summary>
    Background,
}

/// <summary>On an endpoint: its calls go as this lane, whatever its method (a quiz attempt's reads).</summary>
public sealed record CampusVirtualLaneMetadata(CampusVirtualLane Lane)
{
    /// <summary>A request's lane: its endpoint's own, else <see cref="CampusVirtualLane.Action"/> for a write.</summary>
    public static CampusVirtualLane Of(HttpContext http) =>
        http.GetEndpoint()?.Metadata.GetMetadata<CampusVirtualLaneMetadata>()?.Lane
        ?? (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method) ? CampusVirtualLane.Reading : CampusVirtualLane.Action);
}

/// <summary>
/// The global cap on CampusPulse's calls to Campus Virtual (CampusPulse-ro/api#86, #163): every student's web service calls,
/// uploads and file fetches together, at most <c>CampusVirtual:MaxCallsPerSecond</c> a second (refilled evenly, so a burst of
/// a second's worth goes at once). When more want to go they take turns:
/// <list type="bullet">
/// <item>between lanes by weight (<see cref="Weights"/>): while all three wait, of 13 calls 8 are actions, 4 screens, 1 the
/// background's. A lane with nothing waiting leaves its turns to the others, so none is wasted and none starves;</item>
/// <item>within a lane by student, one call each in rotation: a student with one call waiting is never behind another's
/// ten.</item>
/// </list>
/// A call waits within its own timeout. In memory, per process: stage and prod each have their own.
/// </summary>
public sealed class CampusVirtualTurns : IDisposable
{
    /// <summary>Turns while every lane waits, by <see cref="CampusVirtualLane"/>.</summary>
    public static readonly IReadOnlyList<int> Weights = [8, 4, 1];

    private const int MaxWaiting = 10_000;

    private sealed class Lane(int weight)
    {
        public double Step { get; } = 1.0 / weight;

        /// <summary>How much of its share it has used: the waiting lane that used least goes next.</summary>
        public double Used { get; set; }

        /// <summary>The students with calls waiting, in the order of their next turn.</summary>
        public Queue<Guid> Order { get; } = new();

        public Dictionary<Guid, Queue<TaskCompletionSource<bool>>> Calls { get; } = [];

        public int Waiting { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly Lane[] _lanes = [.. Weights.Select(w => new Lane(w))];
    private readonly double _perSecond;
    private readonly TimeProvider _time;
    private readonly ITimer _timer;
    private double _tokens;
    private double _used;
    private long _refilledAt;

    public CampusVirtualTurns(int callsPerSecond, TimeProvider? time = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(callsPerSecond, 1);
        _time = time ?? TimeProvider.System;
        _perSecond = _tokens = callsPerSecond;
        _refilledAt = _time.GetTimestamp();
        _timer = _time.CreateTimer(_ => Serve(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>True once <paramref name="student"/>'s call may go; false when too many are waiting already. Cancelled by
    /// <paramref name="cancellationToken"/> (the call's timeout) while it waits.</summary>
    public async ValueTask<bool> WaitAsync(Guid student, CampusVirtualLane lane, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource<bool> call;
        lock (_gate)
        {
            Refill();
            var waiting = _lanes.Sum(l => l.Waiting);
            if (waiting == 0 && _tokens >= 1)
            {
                _tokens--;
                return true;
            }

            if (waiting >= MaxWaiting)
            {
                return false;
            }

            call = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var line = _lanes[(int)lane];
            if (line.Waiting++ == 0)
            {
                line.Used = Math.Max(line.Used, _used); // an idle lane saves no turns up
            }

            if (!line.Calls.TryGetValue(student, out var calls))
            {
                line.Calls[student] = calls = new Queue<TaskCompletionSource<bool>>();
                line.Order.Enqueue(student);
            }

            calls.Enqueue(call);
            if (waiting == 0)
            {
                Schedule();
            }
        }

        await using var cancelled = cancellationToken.Register(() =>
        {
            lock (_gate)
            {
                if (call.TrySetCanceled(cancellationToken))
                {
                    _lanes[(int)lane].Waiting--; // skipped when its turn would come
                }
            }
        });
        return await call.Task;
    }

    private void Refill()
    {
        var now = _time.GetTimestamp();
        _tokens = Math.Min(_perSecond, _tokens + _time.GetElapsedTime(_refilledAt, now).TotalSeconds * _perSecond);
        _refilledAt = now;
    }

    private void Schedule() =>
        _timer.Change(TimeSpan.FromSeconds(Math.Max(0.001, (1 - _tokens) / _perSecond)), Timeout.InfiniteTimeSpan);

    private void Serve()
    {
        lock (_gate)
        {
            Refill();
            while (_tokens >= 1 && _lanes.Where(l => l.Waiting > 0).MinBy(l => l.Used) is { } lane)
            {
                if (Next(lane))
                {
                    _tokens--;
                    _used = lane.Used;
                    lane.Used += lane.Step;
                }
            }

            if (_lanes.Any(l => l.Waiting > 0))
            {
                Schedule();
            }
        }
    }

    /// <summary>Lets the next student's oldest call go; false when that student's were all cancelled meanwhile.</summary>
    private static bool Next(Lane lane)
    {
        var student = lane.Order.Dequeue();
        var calls = lane.Calls[student];
        var went = false;
        while (!went && calls.TryDequeue(out var call))
        {
            went = call.TrySetResult(true);
        }

        if (calls.Count > 0)
        {
            lane.Order.Enqueue(student);
        }
        else
        {
            lane.Calls.Remove(student);
        }

        if (went)
        {
            lane.Waiting--;
        }

        return went;
    }

    public void Dispose() => _timer.Dispose();
}
