namespace VintageHorizons.Silhouette;

/// <summary>
/// A position waiting for a preview, or for the existence check before one. <c>Retries</c> is 1
/// after a first expiry. <c>Drops</c> counts previews of it the engine is known to have dropped.
/// <c>Checked</c>: its "missing" answer has been re-checked once, so reopening after a pause does
/// not check it again; this holds for the candidate's lifetime (a slow generator could otherwise
/// keep it cycling between check and queue).
/// </summary>
public readonly record struct LodPreviewCandidate(int Cx, int Cz, int Retries = 0, bool Checked = false,
    int Drops = 0);

/// <summary>One preview handed to the engine and not yet answered.</summary>
public readonly record struct LodPreviewAttempt(int Cx, int Cz, long Attempt, int Retries, long IssuedMs,
    int Drops = 0);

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

    /// <summary>
    /// Proven drops of one candidate that are retried at once. Reaching this many counts as one
    /// failure, like an expiry: a first failure is retried once after <see cref="ExpiryMs"/>, a
    /// second lets the position go, so a request the engine keeps refusing cannot cycle forever.
    /// </summary>
    public const int MaxDrops = 3;

    readonly Queue<LodPreviewCandidate> pending = new();
    readonly Dictionary<long, LodPreviewAttempt> inFlight = new();

    public int PendingCount => pending.Count;
    public int InFlightCount => inFlight.Count;
    public IEnumerable<LodPreviewAttempt> InFlight => inFlight.Values;

    public int Retried { get; private set; }
    public int GivenUp { get; private set; }
    public int Dropped { get; private set; }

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
        attempt = new LodPreviewAttempt(next.Cx, next.Cz, attemptNumber, next.Retries, nowMs, next.Drops);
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
    /// <paramref name="retry"/>, to be checked again (<c>Retries</c> 1, drop count kept); a second
    /// is terminal and added to <paramref name="givenUp"/>. Every retired attempt number goes to
    /// <paramref name="retired"/>.
    /// </summary>
    public int Expire(long nowMs, List<LodPreviewCandidate> retry, List<(int Cx, int Cz)> givenUp,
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
                retry.Add(new LodPreviewCandidate(attempt.Cx, attempt.Cz, Retries: 1, Checked: true,
                    Drops: attempt.Drops));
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

    /// <summary>
    /// Attempt <paramref name="landedAttempt"/> came back, so every older attempt still in flight
    /// was dropped by the engine: its preview queue has one consumer, and every callback reaches
    /// the builder through the same first-in, first-out main-thread queue (decompiled 1.22.0 and
    /// 1.22.7). Each such attempt is retired: a candidate under <see cref="MaxDrops"/> goes to
    /// <paramref name="retry"/> (checked for existence again at once by the builder); one reaching
    /// it is a failure, like an expiry: the first time it goes to <paramref name="retryLater"/>
    /// (<c>Retries</c> 1, drops reset, checked again after <see cref="ExpiryMs"/>), the second
    /// time to <paramref name="givenUp"/>. Every retired attempt number goes to <paramref name="retired"/>.
    /// </summary>
    public int TakeDropped(long landedAttempt, List<LodPreviewCandidate> retry, List<LodPreviewCandidate> retryLater,
        List<(int Cx, int Cz)> givenUp, List<long> retired)
    {
        List<long>? dropped = null;
        foreach (KeyValuePair<long, LodPreviewAttempt> entry in inFlight)
            if (entry.Value.Attempt < landedAttempt) (dropped ??= new()).Add(entry.Key);
        if (dropped == null) return 0;
        foreach (long key in dropped)
        {
            LodPreviewAttempt attempt = inFlight[key];
            inFlight.Remove(key);
            retired.Add(attempt.Attempt);
            Dropped++;
            if (attempt.Drops + 1 < MaxDrops)
            {
                retry.Add(new LodPreviewCandidate(attempt.Cx, attempt.Cz, attempt.Retries, Checked: true,
                    Drops: attempt.Drops + 1));
            }
            else if (attempt.Retries == 0)
            {
                retryLater.Add(new LodPreviewCandidate(attempt.Cx, attempt.Cz, Retries: 1, Checked: true));
                Retried++;
            }
            else
            {
                givenUp.Add((attempt.Cx, attempt.Cz));
                GivenUp++;
            }
        }
        return dropped.Count;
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
