namespace VintageHorizons.Silhouette;

/// <summary>What one builder tick changed about preview admission.</summary>
public enum LodAdmissionEvent
{
    /// <summary>Nothing to report.</summary>
    None,

    /// <summary>The generator went silent on work it owes: new previews and probes wait.</summary>
    Paused,

    /// <summary>The cooldown ended with nothing heard: submit one recovery existence check.</summary>
    CheckDue,

    /// <summary>The recovery check went unanswered for the silence window: the next cooldown doubles.</summary>
    CheckTimedOut,

    /// <summary>The generator was heard from and the cooldown is over: admission is open again.</summary>
    Reopened,
}

/// <summary>
/// Decides when the silhouette builder may hand new work to the engine's world-generation thread.
///
/// Every probe and preview is served by that one thread, one preview per thread tick, after which
/// the tick runs up to 30 column-generation steps (15 on Linux). On a heavy modpack or a slow
/// machine a step can take most of a second, so a tick that is working normally can last longer
/// than 20 s (decompiled 1.22.7, <c>ServerSystemSupplyChunks.OnSeparateThreadTick</c>). Until
/// 0.5.4-dev.31 a 20 s silence stopped previews for the whole session; players with large mod
/// lists saw "the world generator stopped answering" at every login. Silence now only pauses new
/// work. Nothing outstanding is cancelled, and the builder keeps its planned work.
///
/// Every request is tracked by the sequence number <see cref="Issued"/> gives it, and silence
/// counts from the latest answer while any request is still outstanding. Requests outstanding when
/// admission reopens after a pause are exempt from then on: the generator has shown it is
/// answering, so those may have been dropped (G273: a preview dequeued in the first chunk-thread
/// tick after a pause gets no callback), and the builder retries them after their expiry instead
/// of letting them hold admission shut. A long gap between the builder's own ticks (a save, a hitch, the game paused) restarts the
/// count instead of charging it to the generator.
///
/// A pause lasts a cooldown (30 s, doubled for each failed recovery check, up to 10 min; back to
/// 30 s after 5 min open). Any answer during the pause, late or stale, shows the thread is alive,
/// and admission reopens when the cooldown ends. If nothing was heard by then, the builder sends
/// one existence check; existence checks are drained every chunk-thread tick and have no pause
/// gate, so either answer proves the thread is turning over. At most one check is outstanding,
/// and one that times out is charged once. Pure, so the fast tier drives it with a fake clock.
/// </summary>
public sealed class LodPreviewAdmission
{
    /// <summary>Silence on owed work that pauses admission.</summary>
    public const long SilenceMs = 20_000;

    /// <summary>A gap between builder ticks longer than this restarts the silence count.</summary>
    public const long TickGapMs = 5_000;

    public const long BaseCooldownMs = 30_000;
    public const long MaxCooldownMs = 600_000;

    /// <summary>Open this long and failed recoveries are forgotten.</summary>
    public const long ForgiveAfterOpenMs = 300_000;

    long quietSinceMs;
    long lastTickMs;
    bool ticked;
    long issueSequence;
    long exemptThrough;
    readonly HashSet<long> outstanding = new();
    long checkSequence;
    bool heard;
    long cooldownEndsMs;
    long checkIssuedMs;
    bool checkCharged;
    long openSinceMs;

    public bool IsOpen { get; private set; } = true;

    /// <summary>A recovery check has been submitted and not answered.</summary>
    public bool CheckOutstanding { get; private set; }

    public int Pauses { get; private set; }
    public int Reopens { get; private set; }
    public int ChecksSent { get; private set; }
    public int ChecksTimedOut { get; private set; }

    /// <summary>Failed recovery checks since admission was last open for a while.</summary>
    public int FailedRecoveries { get; private set; }

    /// <summary>When the silence that caused the latest pause began.</summary>
    public long SilentSinceMs { get; private set; }

    public long PausedAtMs { get; private set; }

    public long CooldownMs => Math.Min(MaxCooldownMs, BaseCooldownMs << Math.Min(FailedRecoveries, 5));

    /// <summary>Requests handed to the engine and neither answered nor retired.</summary>
    public int OutstandingCount => outstanding.Count;

    /// <summary>A probe, preview or check is handed to the engine: its sequence number.</summary>
    public long Issued()
    {
        outstanding.Add(++issueSequence);
        return issueSequence;
    }

    /// <summary>
    /// A request came back. Any answer, even to a request already retired, shows the generator
    /// is answering.
    /// </summary>
    public void Answered(long sequence, long nowMs)
    {
        outstanding.Remove(sequence);
        quietSinceMs = nowMs;
        if (!IsOpen) heard = true;
    }

    /// <summary>The builder stopped waiting for a request (its preview expired).</summary>
    public void Retired(long sequence) => outstanding.Remove(sequence);

    /// <summary>The builder sent the check a <see cref="LodAdmissionEvent.CheckDue"/> asked for.</summary>
    public long CheckSubmitted(long nowMs)
    {
        checkSequence = Issued();
        CheckOutstanding = true;
        checkIssuedMs = nowMs;
        checkCharged = false;
        ChecksSent++;
        return checkSequence;
    }

    public void CheckAnswered(long nowMs)
    {
        CheckOutstanding = false;
        Answered(checkSequence, nowMs);
    }

    bool Owed()
    {
        foreach (long sequence in outstanding)
            if (sequence > exemptThrough) return true;
        return false;
    }

    /// <summary>Once per builder tick.</summary>
    public LodAdmissionEvent Tick(long nowMs)
    {
        bool onTime = ticked && nowMs - lastTickMs <= TickGapMs;
        ticked = true;
        lastTickMs = nowMs;

        if (IsOpen)
        {
            if (FailedRecoveries > 0 && nowMs - openSinceMs >= ForgiveAfterOpenMs) FailedRecoveries = 0;
            if (!Owed() || !onTime)
            {
                quietSinceMs = nowMs;
                return LodAdmissionEvent.None;
            }
            if (nowMs - quietSinceMs < SilenceMs) return LodAdmissionEvent.None;
            IsOpen = false;
            heard = false;
            SilentSinceMs = quietSinceMs;
            PausedAtMs = nowMs;
            cooldownEndsMs = nowMs + CooldownMs;
            Pauses++;
            return LodAdmissionEvent.Paused;
        }

        // The builder itself was not running: the check's clock restarts rather than charging it.
        if (!onTime && CheckOutstanding) checkIssuedMs = nowMs;
        if (nowMs < cooldownEndsMs) return LodAdmissionEvent.None;
        if (heard)
        {
            // What is still out now may have been dropped; it no longer holds admission shut.
            exemptThrough = issueSequence;
            IsOpen = true;
            openSinceMs = nowMs;
            quietSinceMs = nowMs;
            Reopens++;
            return LodAdmissionEvent.Reopened;
        }
        if (!CheckOutstanding) return LodAdmissionEvent.CheckDue;
        if (checkCharged || nowMs - checkIssuedMs < SilenceMs) return LodAdmissionEvent.None;
        checkCharged = true;
        ChecksTimedOut++;
        FailedRecoveries++;
        cooldownEndsMs = nowMs + CooldownMs;
        return LodAdmissionEvent.CheckTimedOut;
    }
}
