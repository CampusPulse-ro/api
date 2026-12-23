namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// How far a request's latest write to Campus Virtual got (CampusPulse-ro/api#176), kept by <see cref="MoodleClient"/>, so that a
/// failure after it is answered for what it is: the write was made and only reading the page again failed
/// (<see cref="Made"/>: <c>campus-virtual-written</c>), or Campus Virtual didn't answer the write itself, so nobody knows
/// (<see cref="Unknown"/>). Shared by a session's copies.
/// </summary>
public sealed class CampusVirtualWriting
{
    /// <summary>How long the page may take to be read again once a write was made: enough for a slow Campus Virtual, and the answer
    /// still comes before nginx or a client gives up.</summary>
    public static readonly TimeSpan ReadAgain = TimeSpan.FromSeconds(25);

    private long _madeAt;

    /// <summary>A write was sent, and Campus Virtual hasn't said what became of it.</summary>
    public bool Unknown { get; private set; }

    /// <summary>The latest write was made.</summary>
    public bool Made { get; private set; }

    /// <summary>Nothing is written, as far as the student is concerned: a new write begins, one was refused, or it was only opening
    /// something.</summary>
    public void Clear() => (Unknown, Made) = (false, false);

    public void Sent() => Unknown = true;

    public void Done() => (Unknown, Made, _madeAt) = (false, true, System.Diagnostics.Stopwatch.GetTimestamp());

    /// <summary>The time a call may take: <paramref name="limit"/>, or what is left of <see cref="ReadAgain"/> after a write.</summary>
    public TimeSpan TimeFor(TimeSpan limit)
    {
        var left = Made ? ReadAgain - System.Diagnostics.Stopwatch.GetElapsedTime(_madeAt) : limit;
        return left < TimeSpan.Zero ? TimeSpan.Zero : left < limit ? left : limit;
    }
}
