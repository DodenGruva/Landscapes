namespace VintageHorizons.Net;

/// <summary>
/// What the client half tells the server half, in the same process, about the singleplayer pause
/// menu: whether the player has paused, since when, and whether "Load Terrain while Paused" is on.
/// The server's pause pump (<see cref="PausedDirectImportPump"/>) reads it to tell a player's pause
/// from the other reasons the integrated server suspends itself (an autosave, shutdown), and hands
/// back an import-progress snapshot, because network messages do not move while the game is paused.
///
/// Lock-free: every field is written with a volatile or interlocked write and read the same way.
/// Meaningless on a dedicated server or a client of a remote one, where the pump never installs.
/// </summary>
public static class LodSingleplayerPauseBridge
{
    /// <summary>
    /// How long after the player pauses before the pump may work. The engine suspends its server
    /// for an autosave before it raises <c>Saving</c>; requiring the player's pause to be this old
    /// keeps the pump out of that window and out of the instant of a pause/unpause flicker.
    /// </summary>
    internal const long PauseSettleGraceMs = 100;

    static volatile bool loadWhilePaused = true;
    static volatile bool clientPaused;
    static long pausedSinceMs;
    static AssistImportStatus? pausedStatus;

    /// <summary>The client's "Load Terrain while Paused" setting.</summary>
    public static bool ClientLoadWhilePaused => loadWhilePaused;

    /// <summary>Whether the singleplayer pause menu is open.</summary>
    public static bool ClientPaused => clientPaused;

    /// <summary>When the current pause began, on <see cref="Environment.TickCount64"/>.</summary>
    public static long PausedSinceMs => Volatile.Read(ref pausedSinceMs);

    public static void SetLoadWhilePaused(bool on) => loadWhilePaused = on;

    /// <summary>
    /// The client paused or resumed. A repeated pause keeps its first moment; resuming drops any
    /// progress snapshot not yet taken, so a stale one never overwrites the network's.
    /// </summary>
    public static void SetClientPaused(bool paused, long nowMs)
    {
        if (paused)
        {
            if (clientPaused) return;
            // Clear any snapshot from an earlier pause before raising the flag.
            Interlocked.Exchange(ref pausedStatus, null);
            // The moment first, then the flag: a reader that sees the flag sees this moment or a later one.
            Volatile.Write(ref pausedSinceMs, nowMs);
            clientPaused = true;
            return;
        }
        clientPaused = false;
        Interlocked.Exchange(ref pausedStatus, null);
    }

    /// <summary>
    /// Whether the pause pump may work at <paramref name="nowMs"/> (<see cref="Environment.TickCount64"/>):
    /// the player has the setting on, is paused, and has been for the settle grace. A clock that
    /// reads earlier than the pause moment never passes.
    /// </summary>
    public static bool CanPumpPausedImport(long nowMs)
    {
        if (!loadWhilePaused || !clientPaused) return false;
        long since = Volatile.Read(ref pausedSinceMs);
        return nowMs >= since && nowMs - since >= PauseSettleGraceMs;
    }

    /// <summary>The server's latest paused progress, replacing any not yet taken; null clears it.</summary>
    public static void PublishPausedImportStatus(AssistImportStatus? status) =>
        Interlocked.Exchange(ref pausedStatus, status);

    /// <summary>Takes the latest paused progress, once.</summary>
    public static bool TryTakePausedImportStatus(out AssistImportStatus? status)
    {
        status = Interlocked.Exchange(ref pausedStatus, null);
        return status != null;
    }

    /// <summary>The client left the world: not paused, nothing waiting, the setting back at its default.</summary>
    public static void Reset()
    {
        clientPaused = false;
        Volatile.Write(ref pausedSinceMs, 0);
        Interlocked.Exchange(ref pausedStatus, null);
        loadWhilePaused = true;
    }
}
