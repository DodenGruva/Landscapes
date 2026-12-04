namespace VintageHorizons.Silhouette;

/// <summary>
/// A position waiting for a preview, or for the existence check before one. <c>Retries</c> is 1
/// after a first expiry. <c>Checked</c>: its "missing" answer was taken after the latest pause, so
/// reopening does not check it again (a slow generator could otherwise re-check it forever).
/// </summary>
public readonly record struct LodPreviewCandidate(int Cx, int Cz, int Retries = 0, bool Checked = false);

/// <summary>One preview handed to the engine and not yet answered.</summary>
public readonly record struct LodPreviewAttempt(int Cx, int Cz, long Attempt, int Retries, long IssuedMs);

/// <summary>
/// The silhouette builder's preview candidates: those waiting to be submitted and those the
/// engine holds. Main thread only.
///
/// Each submission carries its own attempt number (the builder uses the admission sequence), so
/// a callback for an attempt that expired or was replaced lands nothing (it still tells admission
/// the generator answered). A preview the
/// engine never answers is handed back once after <see cref="ExpiryMs"/> for the builder to check
/// again (the player may have explored it meanwhile), tile claim kept; a second expiry is terminal
/// and handed back for the builder to release, so the position can be discovered again. Nothing waiting is dropped when admission pauses.
/// Pure, so the fast tier drives it.
/// </summary>
public sealed class LodPreviewQueue
{
    /// <summary>A preview unanswered this long is given up on (and retried once).</summary>
    public const long ExpiryMs = 300_000;

    readonly Queue<LodPreviewCandidate> pending = new();
    readonly Dictionary<long, LodPreviewAttempt> inFlight = new();

    public int PendingCount => pending.Count;
    public int InFlightCount => inFlight.Count;
    public IEnumerable<LodPreviewAttempt> InFlight => inFlight.Values;

    public int Retried { get; private set; }
    public int GivenUp { get; private set; }

    static long Key(int cx, int cz) => ((long)cx << 32) | (uint)cz;

    public void Enqueue(LodPreviewCandidate candidate) => pending.Enqueue(candidate);

    /// <summary>
    /// Submit the oldest waiting candidate: record it as in flight under <paramref name="attemptNumber"/>,
    /// which the caller takes only when <see cref="PendingCount"/> is above zero.
    /// </summary>
    public bool TryIssueNext(long nowMs, long attemptNumber, out LodPreviewAttempt attempt)
    {
        if (!pending.TryDequeue(out LodPreviewCandidate next))
        {
            attempt = default;
            return false;
        }
        attempt = new LodPreviewAttempt(next.Cx, next.Cz, attemptNumber, next.Retries, nowMs);
        inFlight[Key(next.Cx, next.Cz)] = attempt;
        return true;
    }

    /// <summary>True when this callback belongs to the attempt still in flight at that column.</summary>
    public bool TryLand(int cx, int cz, long attemptNumber)
    {
        long key = Key(cx, cz);
        if (!inFlight.TryGetValue(key, out LodPreviewAttempt held) || held.Attempt != attemptNumber) return false;
        inFlight.Remove(key);
        return true;
    }

    /// <summary>
    /// Retire attempts older than <see cref="ExpiryMs"/>. A first expiry is added to
    /// <paramref name="retry"/>, to be checked again and re-queued with <c>retries: 1</c>; a second
    /// is terminal and added to <paramref name="givenUp"/>. Every retired attempt number goes to
    /// <paramref name="retired"/>.
    /// </summary>
    public int Expire(long nowMs, List<(int Cx, int Cz)> retry, List<(int Cx, int Cz)> givenUp,
        List<long>? retired = null)
    {
        List<long>? stale = null;
        foreach (KeyValuePair<long, LodPreviewAttempt> entry in inFlight)
            if (nowMs - entry.Value.IssuedMs > ExpiryMs) (stale ??= new()).Add(entry.Key);
        if (stale == null) return 0;
        foreach (long key in stale)
        {
            LodPreviewAttempt attempt = inFlight[key];
            inFlight.Remove(key);
            retired?.Add(attempt.Attempt);
            if (attempt.Retries == 0)
            {
                retry.Add((attempt.Cx, attempt.Cz));
                Retried++;
            }
            else
            {
                givenUp.Add((attempt.Cx, attempt.Cz));
                GivenUp++;
            }
        }
        return stale.Count;
    }

    /// <summary>Empty the waiting queue into <paramref name="released"/>; in-flight attempts stay.</summary>
    public void DrainPending(List<(int Cx, int Cz)> released)
    {
        while (pending.TryDequeue(out LodPreviewCandidate next)) released.Add((next.Cx, next.Cz));
    }

    /// <summary>
    /// Move every waiting candidate not yet checked since a pause into <paramref name="recheck"/>,
    /// marked as checked; the rest keep their order in the queue.
    /// </summary>
    public void TakeUnchecked(List<LodPreviewCandidate> recheck)
    {
        for (int i = pending.Count; i > 0; i--)
        {
            LodPreviewCandidate next = pending.Dequeue();
            if (next.Checked) pending.Enqueue(next);
            else recheck.Add(next with { Checked = true });
        }
    }
}
