namespace CampusPulse.Api.CampusVirtual;

/// <summary>
/// One change at a time per submission: a save or a "submit for grading" waits for the one before it to end, so its own fresh
/// read shows what that one did, and two can't overtake each other (a phone's upload that waited and one from a laptop). In
/// memory: one process serves an environment.
/// </summary>
public sealed class SubmissionLocks
{
    private sealed class Turn
    {
        public SemaphoreSlim Free { get; } = new(1, 1);

        /// <summary>Holding it or waiting for it; the entry goes with the last one.</summary>
        public int Users { get; set; }
    }

    private readonly Dictionary<(Guid UserId, long AssignmentId), Turn> _turns = [];

    /// <summary>Waits for the turn; disposing the result ends it.</summary>
    public async Task<IDisposable> EnterAsync(Guid userId, long assignmentId, CancellationToken cancellationToken)
    {
        var key = (userId, assignmentId);
        Turn turn;
        lock (_turns)
        {
            turn = _turns.TryGetValue(key, out var found) ? found : _turns[key] = new Turn();
            turn.Users++;
        }

        try
        {
            await turn.Free.WaitAsync(cancellationToken);
        }
        catch
        {
            Leave(key, turn);
            throw;
        }

        return new Held(() =>
        {
            turn.Free.Release();
            Leave(key, turn);
        });
    }

    private void Leave((Guid, long) key, Turn turn)
    {
        lock (_turns)
        {
            if (--turn.Users == 0)
            {
                _turns.Remove(key);
            }
        }
    }

    private sealed class Held(Action leave) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                leave();
            }
        }
    }
}
