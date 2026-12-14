namespace VintageHorizons;

/// <summary>
/// Which chunk columns the live game has touched this session: loaded, marked dirty, edited,
/// changed season, queued for a live capture or submitted to a world-generation job (plan
/// phase 3). Sticky on purpose - a column keeps its live revision after it unloads - because
/// the game commits a column's <c>chunk</c> and <c>mapchunk</c> rows in separate transactions,
/// unloading included, so no snapshot of the savegame can prove an unloading column's rows
/// agree. A direct import never publishes a column the live game has touched; the next sweep or
/// audit sees whatever the game finally wrote.
///
/// Reset only when the world changes (<see cref="Reset"/>, keyed to the pipeline's world epoch).
/// Thread-safe: the live events that touch columns are not all raised on the server thread,
/// and the import worker asks between reading and decoding.
/// </summary>
public sealed class LodLiveColumnOwnership
{
    readonly object gate = new();
    readonly Dictionary<long, long> touched = new();
    long nextRevision;
    long epoch;

    /// <summary>The world epoch the touches belong to (<see cref="LodPipeline.WorldEpoch"/>).</summary>
    public long WorldEpoch
    {
        get { lock (gate) return epoch; }
    }

    /// <summary>Columns touched live this session.</summary>
    public int Count
    {
        get { lock (gate) return touched.Count; }
    }

    /// <summary>Every live touch since the last reset, duplicates included.</summary>
    public long Touches
    {
        get { lock (gate) return nextRevision; }
    }

    static long Key(int cx, int cz) => ((long)cz << 32) | (uint)cx;

    /// <summary>Forget everything: a new world, or the pipeline closed.</summary>
    public void Reset(long worldEpoch)
    {
        lock (gate)
        {
            touched.Clear();
            nextRevision = 0;
            epoch = worldEpoch;
        }
    }

    /// <summary>The live game touched this column. Returns its new live revision, never 0.</summary>
    public long Touch(int cx, int cz)
    {
        lock (gate)
        {
            long revision = ++nextRevision;
            touched[Key(cx, cz)] = revision;
            return revision;
        }
    }

    /// <summary>Whether the live game has touched this column this session.</summary>
    public bool IsLiveOwned(int cx, int cz)
    {
        lock (gate) return touched.ContainsKey(Key(cx, cz));
    }

    /// <summary>The column's live revision, or 0 when the live game has not touched it.</summary>
    public long LiveRevision(int cx, int cz)
    {
        lock (gate) return touched.GetValueOrDefault(Key(cx, cz));
    }

    /// <summary>
    /// Whether work for this column, issued for <paramref name="worldEpoch"/> while the column had
    /// live revision <paramref name="expectedRevision"/>, may still be published.
    /// </summary>
    public bool StillDormant(long worldEpoch, int cx, int cz, long expectedRevision = 0)
    {
        lock (gate) return epoch == worldEpoch && touched.GetValueOrDefault(Key(cx, cz)) == expectedRevision;
    }

    /// <summary>
    /// Runs <paramref name="publish"/> under the ownership lock, serializing the final dormancy
    /// check and level-0 terrain publication against cross-thread <see cref="Touch"/> calls.
    /// </summary>
    public void WithPublishLock(Action publish)
    {
        lock (gate) publish();
    }
}
