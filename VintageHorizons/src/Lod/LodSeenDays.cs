namespace VintageHorizons;

/// <summary>
/// The in-game day each look in a cached chunk column was last seen by this client
/// (0.5.4-dev.42): a capture of a loaded chunk is a sighting, and what it captured is what the game
/// was drawing that day. Kept beside the sections, never inside them, so no section format, network
/// message or server changes, and saved in the cache's own SeenDay table (LodStore).
///
/// Keyed by the vanilla chunk column (a level-0 section and its quadrant, <see cref="QuadrantOf"/>),
/// because that is what the game loads and the client captures together: two trees seen together
/// share a day, and a tree in a column never seen is never dated by one that was (Sol, round 20).
/// Each sighting names the exact runs it was seen in (<see cref="RunsOf"/>), so a run a copy from
/// elsewhere changed or brought in is not taken as seen, while the runs it left alone keep their
/// day (Sol, rounds 22-24): positions stand in for trees, with no tree ids.
///
/// Today only living fruit tree crowns are stamped, so a tree drawn when its chunk is let go carries
/// on from what was seen (LodFruitSeasonView; owner, 2026-12-05). The owner asked for the record to
/// be ready to stamp all terrain later: a caller that wants that stamps <see cref="WholeColumn"/>,
/// naming no runs, on every sighting, and nothing here changes.
/// </summary>
public sealed class LodSeenDays
{
    /// <summary>The look that stands for a whole chunk column.</summary>
    public const string WholeColumn = "";

    /// <summary>
    /// One sighting: the day, and the runs it was seen in, sorted (<see cref="RunKey"/>); none for
    /// a sighting bound to no runs.
    /// </summary>
    public readonly record struct Sighting(double Day, ulong[] Runs)
    {
        public bool Same(Sighting other) => Day == other.Day && Runs.AsSpan().SequenceEqual(other.Runs);

        /// <summary>Whether this run, in this column, was seen.</summary>
        public bool Holds(int column, ulong run) => Array.BinarySearch(Runs, RunKey(column, run)) >= 0;
    }

    readonly Dictionary<(long Key, int Quadrant), Dictionary<string, Sighting>> days = new();
    readonly HashSet<(long Key, int Quadrant)> wholeColumnKeys = new();
    readonly HashSet<(long Key, int Quadrant)> fruitColumnKeys = new();

    public int ColumnCount => days.Count;
    public int WholeColumnCount => wholeColumnKeys.Count;
    public int FruitColumnCount => fruitColumnKeys.Count;

    public int LookCount
    {
        get
        {
            int n = 0;
            foreach (var looks in days.Values) n += looks.Count;
            return n;
        }
    }

    /// <summary>Every chunk column holding a sighting, as (section, quadrant).</summary>
    public IEnumerable<(long Key, int Quadrant)> Columns => days.Keys;

    /// <summary>Chunk columns holding a <see cref="WholeColumn"/> terrain snow sighting.</summary>
    public IEnumerable<(long Key, int Quadrant)> WholeColumns => wholeColumnKeys;

    /// <summary>Chunk columns holding at least one fruit-tree crown sighting.</summary>
    public IEnumerable<(long Key, int Quadrant)> FruitColumns => fruitColumnKeys;

    /// <summary>Whether anything in a chunk column was ever seen.</summary>
    public bool HasColumn(long key, int quadrant) => days.ContainsKey((key, quadrant));

    /// <summary>
    /// Whether this chunk column holds any living fruit-tree crown sighting (excluding
    /// <see cref="WholeColumn"/> terrain snow sightings so urgent fruit recapture stays scoped to trees).
    /// </summary>
    public bool HasFruitSighting(long key, int quadrant) => fruitColumnKeys.Contains((key, quadrant));

    /// <summary>
    /// Whether this chunk column has a fresh whole-column sighting within <paramref name="holdDays"/>
    /// of <paramref name="nowDay"/>. Future-dated sightings (after a clock rewind) and sightings older
    /// than <paramref name="holdDays"/> (after a forward jump or elapsed time) both return false.
    /// </summary>
    public bool HasFreshWholeColumn(long key, int quadrant, double nowDay, double holdDays) =>
        !double.IsNaN(nowDay)
        && TryGet(key, quadrant, WholeColumn, out Sighting held)
        && nowDay >= held.Day
        && nowDay - held.Day <= holdDays;

    /// <summary>
    /// Remove all <see cref="WholeColumn"/> sightings in memory (for example on a calendar jump or
    /// season override so recently visited chunks flip immediately). Returns the affected columns
    /// so the caller can remove them from persistent storage as well.
    /// </summary>
    public List<(long Key, int Quadrant)> ClearWholeColumnSightings()
    {
        var cleared = new List<(long Key, int Quadrant)>(wholeColumnKeys.Count);
        foreach (var col in wholeColumnKeys.ToArray())
        {
            if (days.TryGetValue(col, out var looks) && looks.Remove(WholeColumn) && looks.Count == 0)
                days.Remove(col);
            cleared.Add(col);
        }
        wholeColumnKeys.Clear();
        return cleared;
    }

    /// <summary>The looks seen in a chunk column, with their sightings.</summary>
    public IEnumerable<KeyValuePair<string, Sighting>> LooksIn(long key, int quadrant) =>
        days.TryGetValue((key, quadrant), out var looks) ? looks : Enumerable.Empty<KeyValuePair<string, Sighting>>();

    /// <summary>A chunk column's quadrant in its level-0 section: x half, plus two for the z half.</summary>
    public static int QuadrantOf(int chunkX, int chunkZ) => (chunkX & 1) + 2 * (chunkZ & 1);

    /// <summary>The quadrant a level-0 column index lies in.</summary>
    public static int QuadrantOfColumn(int column)
    {
        const int half = LodSection.GridSize / 2;
        return (column % LodSection.GridSize >= half ? 1 : 0) + (column / LodSection.GridSize >= half ? 2 : 0);
    }

    /// <summary>
    /// A run by where it stands: its column, top and bottom, without its palette id, so a palette
    /// rebuilt in another order keeps it.
    /// </summary>
    public static ulong RunKey(int column, ulong run) => ((ulong)(uint)column << 28) | (run & 0xFFFFFFFUL);

    /// <summary>Where one palette entry stands in one quadrant: its runs' keys, sorted.</summary>
    public static ulong[] RunsOf(LodSection section, int quadrant, int pid)
    {
        List<ulong>? found = null;
        const int half = LodSection.GridSize / 2;
        int x0 = (quadrant & 1) * half, z0 = (quadrant >> 1) * half;
        for (int z = z0; z < z0 + half; z++)
        {
            for (int x = x0; x < x0 + half; x++)
            {
                int column = LodSection.ColumnIndex(x, z);
                foreach (ulong run in section.ColumnRuns(column))
                    if (LodSection.RunPaletteId(run) == pid) (found ??= new List<ulong>()).Add(RunKey(column, run));
            }
        }
        if (found == null) return Array.Empty<ulong>();
        found.Sort();
        return found.ToArray();
    }

    /// <summary>The runs both sorted lists hold.</summary>
    public static ulong[] Common(ulong[] a, ulong[] b)
    {
        var both = new List<ulong>();
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j]) { both.Add(a[i]); i++; j++; }
            else if (a[i] < b[j]) i++;
            else j++;
        }
        return both.Count == a.Length ? a : both.ToArray();
    }

    /// <summary>Record a sighting. True when what it holds changed (and so needs saving).</summary>
    public bool Stamp(long key, int quadrant, string look, double day, ulong[] runs)
    {
        if (double.IsNaN(day) || double.IsInfinity(day)) return false;
        if (!days.TryGetValue((key, quadrant), out var looks))
            days[(key, quadrant)] = looks = new Dictionary<string, Sighting>(StringComparer.Ordinal);
        var sighting = new Sighting(day, runs);
        if (looks.TryGetValue(look, out Sighting held) && held.Same(sighting)) return false;
        looks[look] = sighting;
        if (look == WholeColumn) wholeColumnKeys.Add((key, quadrant));
        else fruitColumnKeys.Add((key, quadrant));
        return true;
    }

    /// <summary>
    /// A sighting as captures report them: stamped when the look is new, stands in other runs, the
    /// clock went back, or its day is at least <paramref name="interval"/> old. Standing by a tree
    /// so writes once per interval rather than once per capture. True when stamped.
    ///
    /// <paramref name="now"/> is the calendar's day as the capture is applied; NaN takes any older
    /// day as the clock going back. A capture is never dated after it: one queued before the clock
    /// was turned back would otherwise date a sighting in the future (Sol, round 29). One read
    /// before a later sighting of some of the same runs (the loaded refresh runs ahead of the
    /// captures waiting to be applied) keeps that later day, with its own runs, unless the clock
    /// itself went back (Sol, rounds 28-29).
    /// </summary>
    public bool Sight(long key, int quadrant, string look, double day, ulong[] runs, double interval,
        double now = double.NaN)
    {
        if (!double.IsNaN(now) && day > now) day = now;
        if (TryGet(key, quadrant, look, out Sighting held))
        {
            if (day < held.Day && !double.IsNaN(now) && now >= held.Day
                && (look == WholeColumn || Common(held.Runs, runs).Length > 0))
                day = held.Day;
            if (held.Runs.AsSpan().SequenceEqual(runs) && day >= held.Day && day - held.Day < interval) return false;
        }
        return Stamp(key, quadrant, look, day, runs);
    }

    /// <summary>The last sighting of a look in a chunk column, if it was ever seen.</summary>
    public bool TryGet(long key, int quadrant, string look, out Sighting sighting)
    {
        sighting = default;
        return days.TryGetValue((key, quadrant), out var looks) && looks.TryGetValue(look, out sighting);
    }

    /// <summary>The sighting of a look in a chunk column, or null (LodFruitSeasonView's question).</summary>
    public Sighting? Of(long key, int quadrant, string look) =>
        TryGet(key, quadrant, look, out Sighting held) ? held : null;

    /// <summary>Forget a look's sighting in a chunk column. True when there was one.</summary>
    public bool Forget(long key, int quadrant, string look)
    {
        var col = (key, quadrant);
        if (!days.TryGetValue(col, out var looks) || !looks.Remove(look)) return false;
        if (look == WholeColumn)
        {
            wholeColumnKeys.Remove(col);
        }
        else
        {
            bool stillFruit = false;
            foreach (string k in looks.Keys)
                if (k != WholeColumn) { stillFruit = true; break; }
            if (!stillFruit) fruitColumnKeys.Remove(col);
        }
        if (looks.Count == 0) days.Remove(col);
        return true;
    }

    /// <summary>Take in what the cache remembers, as the store reads it at world start.</summary>
    public void Load(IEnumerable<(long Key, int Quadrant, string Look, double Day, ulong[] Runs)> rows,
        double nowDay = double.NaN, double wholeColumnHoldDays = double.NaN,
        Action<long, int, string, double, ulong[]>? deleteExpired = null)
    {
        bool prune = !double.IsNaN(nowDay) && !double.IsNaN(wholeColumnHoldDays);
        foreach (var (key, quadrant, look, day, runs) in rows)
        {
            if (prune && look == WholeColumn && (nowDay < day || nowDay - day > wholeColumnHoldDays))
            {
                deleteExpired?.Invoke(key, quadrant, look, double.NaN, Array.Empty<ulong>());
                continue;
            }
            Stamp(key, quadrant, look, day, runs);
        }
    }

    /// <summary>
    /// Prune expired or future-dated <see cref="WholeColumn"/> sightings in memory and optionally
    /// queue SQLite deletions, keeping startup load and refresh scans bounded.
    /// </summary>
    public int PruneExpiredWholeColumns(double nowDay, double holdDays,
        Action<long, int, string, double, ulong[]>? deleteExpired = null)
    {
        if (double.IsNaN(nowDay) || double.IsNaN(holdDays)) return 0;
        int pruned = 0;
        foreach (var (key, quadrant) in wholeColumnKeys.ToArray())
        {
            if (!TryGet(key, quadrant, WholeColumn, out Sighting held)) continue;
            if (nowDay >= held.Day && nowDay - held.Day <= holdDays) continue;
            Forget(key, quadrant, WholeColumn);
            deleteExpired?.Invoke(key, quadrant, WholeColumn, double.NaN, Array.Empty<ulong>());
            pruned++;
        }
        return pruned;
    }

    public void Clear()
    {
        days.Clear();
        wholeColumnKeys.Clear();
        fruitColumnKeys.Clear();
    }

    /// <summary>Runs as the store keeps them: eight bytes each, little-endian.</summary>
    public static byte[] Pack(ulong[] runs)
    {
        var bytes = new byte[runs.Length * 8];
        for (int i = 0; i < runs.Length; i++) BitConverter.TryWriteBytes(bytes.AsSpan(i * 8), runs[i]);
        if (!BitConverter.IsLittleEndian)
            for (int i = 0; i < runs.Length; i++) bytes.AsSpan(i * 8, 8).Reverse();
        return bytes;
    }

    /// <summary>Runs from the store; a damaged blob is read as no runs.</summary>
    public static ulong[] Unpack(byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0 || bytes.Length % 8 != 0) return Array.Empty<ulong>();
        var runs = new ulong[bytes.Length / 8];
        for (int i = 0; i < runs.Length; i++)
            runs[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(i * 8));
        Array.Sort(runs);
        return runs;
    }
}

/// <summary>
/// Sightings of fruit tree crowns (0.5.4-dev.42): what a capture of loaded chunks saw, what a copy
/// from elsewhere left standing, and the chunk columns still loaded, which are seen as long as they
/// stay loaded, so a crown's hold after its sighting starts when the game lets its column go, not
/// at its last capture (Sol, round 20). A look's runs are gathered across every fruit foliage block
/// that shows it, so two block definitions sharing a look are one look here (Sol, round 25).
/// </summary>
public static class LodSightings
{
    /// <summary>Where a look stands in a quadrant, on every fruit foliage block that shows it: run keys, sorted.</summary>
    public static ulong[] RunsOfLook(LodSection section, int quadrant, string look, Func<int, bool> isFoliage)
    {
        ulong[]? all = null;
        for (int pid = 0; pid < section.Palette.Count; pid++)
        {
            LodPaletteEntry e = section.Palette[pid];
            if (!string.Equals(e.Variant, look, StringComparison.Ordinal) || !isFoliage(e.BlockId)) continue;
            ulong[] here = LodSeenDays.RunsOf(section, quadrant, pid);
            if (here.Length == 0) continue;
            if (all == null) all = here;
            else
            {
                var merged = new ulong[all.Length + here.Length];
                all.CopyTo(merged, 0);
                here.CopyTo(merged, all.Length);
                Array.Sort(merged);
                all = merged;
            }
        }
        return all ?? Array.Empty<ulong>();
    }

    /// <summary>The column a run key stands in.</summary>
    public static int ColumnOf(ulong runKey) => (int)(runKey >> 28);

    /// <summary>Whether a capture read every column of a quadrant.</summary>
    public static bool Complete(int quadrant, Func<int, bool>? captured)
    {
        if (captured == null) return true;
        const int half = LodSection.GridSize / 2;
        int x0 = (quadrant & 1) * half, z0 = (quadrant >> 1) * half;
        for (int z = z0; z < z0 + half; z++)
            for (int x = x0; x < x0 + half; x++)
                if (!captured(LodSection.ColumnIndex(x, z))) return false;
        return true;
    }

    /// <summary>
    /// A capture of one chunk column. In the columns it read, each sighting held there keeps only
    /// the runs that still stand with its look; one with none left is forgotten, so an old sighting
    /// can never be renewed by a copy that brings its look back (Sol, round 22). Runs in columns it
    /// could not read are left as they were. Only a capture that read the whole column stamps:
    /// each living crown look there, with every run it stands in, on this day (Sol, round 25).
    /// <paramref name="captured"/> null means every column was read; <paramref name="now"/> is the
    /// calendar's day when it is applied (<see cref="LodSeenDays.Sight"/>). Calls <paramref name="save"/>
    /// for each change, with a NaN day for each forgotten; true when anything changed.
    /// </summary>
    public static bool Note(LodSeenDays seen, long key, int quadrant, LodSection section, double day,
        Func<int, bool> isFoliage, double interval, Action<long, int, string, double, ulong[]>? save,
        Func<int, bool>? captured = null, double now = double.NaN)
    {
        if (double.IsNaN(day)) return false;
        bool changed = false;
        foreach (var (look, held) in seen.LooksIn(key, quadrant).ToArray())
        {
            if (look == LodSeenDays.WholeColumn || held.Runs.Length == 0) continue;
            ulong[] stillThere = RunsOfLook(section, quadrant, look, isFoliage);
            var kept = new List<ulong>(held.Runs.Length);
            foreach (ulong run in held.Runs)
                if ((captured != null && !captured(ColumnOf(run))) || Array.BinarySearch(stillThere, run) >= 0) kept.Add(run);
            if (kept.Count == held.Runs.Length) continue;
            if (kept.Count == 0)
            {
                seen.Forget(key, quadrant, look);
                save?.Invoke(key, quadrant, look, double.NaN, Array.Empty<ulong>());
            }
            else
            {
                ulong[] still = kept.ToArray();
                seen.Stamp(key, quadrant, look, held.Day, still);
                save?.Invoke(key, quadrant, look, held.Day, still);
            }
            changed = true;
        }
        if (!Complete(quadrant, captured)) return changed;

        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (LodPaletteEntry entry in section.Palette)
        {
            // Foliage first: a fruit tree's axis-less wood carries the same variant as a plain crown,
            // and must not mark the look done before the crown is reached (Sol, round 26).
            if (entry.Variant == null || !isFoliage(entry.BlockId)
                || !LodFruitSeasonView.IsLivingCrown(entry.Variant) || !done.Add(entry.Variant)) continue;
            ulong[] runs = RunsOfLook(section, quadrant, entry.Variant, isFoliage);
            if (runs.Length == 0 || !seen.Sight(key, quadrant, entry.Variant, day, runs, interval, now)) continue;
            // The day Sight stamped, which may not be the capture's: what is saved is what is drawn.
            seen.TryGet(key, quadrant, entry.Variant, out LodSeenDays.Sighting stamped);
            save?.Invoke(key, quadrant, entry.Variant, stamped.Day, runs);
            changed = true;
        }
        return changed;
    }

    /// <summary>The runs a sighting names that still stand there with its look.</summary>
    static ulong[] Standing(LodSection section, int quadrant, string look, ulong[] held, Func<int, bool> isFoliage) =>
        LodSeenDays.Common(held, RunsOfLook(section, quadrant, look, isFoliage));

    /// <summary>
    /// A copy from elsewhere changed a section: each sighting there keeps only the runs that still
    /// stand with its look, on its own day, and one with none left is forgotten. A crown the copy
    /// left alone keeps its sighting; one it changed or brought in is not seen, and a later copy
    /// that brings the old runs back cannot revive it (Sol, rounds 23-24). True when any changed.
    /// </summary>
    public static bool Validate(LodSeenDays seen, long key, LodSection section, Func<int, bool> isFoliage,
        Action<long, int, string, double, ulong[]>? save)
    {
        bool changed = false;
        for (int quadrant = 0; quadrant < 4; quadrant++)
        {
            if (!seen.HasColumn(key, quadrant)) continue;
            foreach (var (look, held) in seen.LooksIn(key, quadrant).ToArray())
            {
                if (held.Runs.Length == 0) continue;
                ulong[] standing = Standing(section, quadrant, look, held.Runs, isFoliage);
                if (standing.Length == held.Runs.Length) continue;
                if (standing.Length == 0)
                {
                    seen.Forget(key, quadrant, look);
                    save?.Invoke(key, quadrant, look, double.NaN, Array.Empty<ulong>());
                }
                else
                {
                    seen.Stamp(key, quadrant, look, held.Day, standing);
                    save?.Invoke(key, quadrant, look, held.Day, standing);
                }
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// Every sighted chunk column the game still has loaded is seen again today: its crowns are
    /// recaptured whenever they change, so what is cached there is what the game draws. Only the
    /// runs a sighting already names, where they still stand, are renewed: a run a copy from
    /// elsewhere brought in was never seen here, and only a capture makes or widens a sighting (Sol,
    /// round 21). Returns the sections whose sightings moved.
    /// </summary>
    public static HashSet<long> Refresh(LodSeenDays seen, Func<long, LodSection?> sectionOf,
        Func<int, int, bool> columnLoaded, double day, Func<int, bool> isFoliage,
        Action<long, int, string, double, ulong[]>? save)
    {
        var moved = new HashSet<long>();
        if (double.IsNaN(day)) return moved;
        foreach (var (key, quadrant) in seen.FruitColumns.ToArray())
        {
            if (LodWorld.KeyLevel(key) != 0) continue;
            int chunkX = LodWorld.KeySx(key) * 2 + (quadrant & 1);
            int chunkZ = LodWorld.KeySz(key) * 2 + (quadrant >> 1);
            if (!columnLoaded(chunkX, chunkZ) || sectionOf(key) is not LodSection section) continue;
            foreach (var (look, held) in seen.LooksIn(key, quadrant).ToArray())
            {
                // The calendar's own day, so after the clock went back it renews too: a sighting
                // left in the future would hold its look until the clock caught up (Sol, round 30).
                if (held.Runs.Length == 0 || day == held.Day) continue;
                ulong[] standing = Standing(section, quadrant, look, held.Runs, isFoliage);
                if (standing.Length == 0 || !seen.Stamp(key, quadrant, look, day, standing)) continue;
                save?.Invoke(key, quadrant, look, day, standing);
                moved.Add(key);
            }
        }
        return moved;
    }

    /// <summary>
    /// Record a whole-column terrain snow sighting for a complete local capture. Skipped if the
    /// capture was partial or taken before a calendar jump (<paramref name="allowFreshStamp"/> false).
    /// </summary>
    public static bool NoteWholeColumn(LodSeenDays seen, long key, int quadrant, double day,
        double interval, Action<long, int, string, double, ulong[]>? save,
        Func<int, bool>? captured = null, double now = double.NaN, bool allowFreshStamp = true)
    {
        if (!allowFreshStamp || double.IsNaN(day) || !Complete(quadrant, captured)) return false;
        if (!seen.Sight(key, quadrant, LodSeenDays.WholeColumn, day, Array.Empty<ulong>(), interval, now))
            return false;
        seen.TryGet(key, quadrant, LodSeenDays.WholeColumn, out LodSeenDays.Sighting stamped);
        save?.Invoke(key, quadrant, LodSeenDays.WholeColumn, stamped.Day, Array.Empty<ulong>());
        return true;
    }

    /// <summary>
    /// Stamp a complete whole-column snow sighting when <paramref name="allowFreshStamp"/> is true,
    /// removing any deferred pre-settle entry only when stamping succeeds so a partial post-settle
    /// recapture cannot drop a queued complete pre-settle hold. When withheld solely because the
    /// initial join calendar has not settled (<paramref name="deferIfWithheld"/>), queues the
    /// complete quadrant for <see cref="FlushPendingWholeColumns"/>.
    /// </summary>
    public static bool NoteOrDeferWholeColumn(LodSeenDays seen, HashSet<(long Key, int Quadrant)> pending,
        long key, int quadrant, double day, double interval,
        Action<long, int, string, double, ulong[]>? save,
        Func<int, bool>? captured, double now, bool allowFreshStamp, bool deferIfWithheld)
    {
        if (allowFreshStamp)
        {
            if (!NoteWholeColumn(seen, key, quadrant, day, interval, save, captured, now, allowFreshStamp: true))
                return false;
            pending.Remove((key, quadrant));
            return true;
        }
        if (deferIfWithheld)
            DeferWholeColumn(pending, key, quadrant, captured);
        return false;
    }

    /// <summary>
    /// Queue a complete level-0 chunk quadrant whose capture arrived before the initial join
    /// calendar baseline settled so it receives a whole-column snow hold at the settled day once
    /// the baseline settles (rather than stamping a provisional day-0 clock or losing the walk-away
    /// hold on spawn chunks).
    /// </summary>
    public static bool DeferWholeColumn(HashSet<(long Key, int Quadrant)> pending, long key,
        int quadrant, Func<int, bool>? captured = null)
    {
        if (LodWorld.KeyLevel(key) != 0 || quadrant < 0 || quadrant > 3
            || !Complete(quadrant, captured))
            return false;
        return pending.Add((key, quadrant));
    }

    /// <summary>
    /// Remove any deferred pre-settle quadrants touched by a foreign copy before the calendar
    /// settled so an overwritten quadrant is never stamped as locally observed.
    /// </summary>
    public static bool DropPendingWholeColumns(HashSet<(long Key, int Quadrant)> pending, long key,
        byte quadrantMask = 0x0F)
    {
        if (pending.Count == 0) return false;
        bool dropped = false;
        for (int q = 0; q < 4; q++)
        {
            if ((quadrantMask & (1 << q)) != 0 && pending.Remove((key, q)))
                dropped = true;
        }
        return dropped;
    }

    /// <summary>
    /// Drain deferred pre-settle quadrants once the calendar baseline has settled, stamping every
    /// quadrant whose chunk column is still loaded at the settled <paramref name="day"/>.
    /// Returns the level-0 section keys whose freshness changed.
    /// </summary>
    public static HashSet<long> FlushPendingWholeColumns(HashSet<(long Key, int Quadrant)> pending,
        LodSeenDays seen, Func<int, int, bool> columnLoaded, double day, double interval,
        Action<long, int, string, double, ulong[]>? save)
    {
        var stamped = new HashSet<long>();
        if (pending.Count == 0 || double.IsNaN(day)) return stamped;
        var batch = pending.ToArray();
        pending.Clear();
        foreach (var (key, quadrant) in batch)
        {
            if (LodWorld.KeyLevel(key) != 0) continue;
            int chunkX = LodWorld.KeySx(key) * 2 + (quadrant & 1);
            int chunkZ = LodWorld.KeySz(key) * 2 + (quadrant >> 1);
            if (!columnLoaded(chunkX, chunkZ)) continue;
            if (NoteWholeColumn(seen, key, quadrant, day, interval, save,
                    captured: null, now: day, allowFreshStamp: true))
                stamped.Add(key);
        }
        return stamped;
    }

    /// <summary>
    /// Hold window for local whole-column snow sightings: 1 full game day beyond the worst-case
    /// <see cref="LodFruitSeason.StepDays"/> renewal interval so walking away from a loaded chunk
    /// always preserves at least one full game day of its observed snow state.
    /// </summary>
    public const double WholeColumnHoldDays = LodFruitSeasonView.SeenHoldDays + LodFruitSeason.StepDays;

    /// <summary>
    /// Remove <see cref="WholeColumn"/> sightings in the quadrants named by
    /// <paramref name="quadrantMask"/> (4-bit mask, default all 4 quadrants) when a foreign server
    /// copy overwrites columns in an L0 section, leaving untouched sibling quadrants intact.
    /// Returns true if any quadrant hold was removed.
    /// </summary>
    public static bool InvalidateWholeColumn(LodSeenDays seen, long key,
        Action<long, int, string, double, ulong[]>? save, byte quadrantMask = 0x0F)
    {
        bool changed = false;
        for (int q = 0; q < 4; q++)
        {
            if ((quadrantMask & (1 << q)) == 0) continue;
            if (!seen.Forget(key, q, LodSeenDays.WholeColumn)) continue;
            save?.Invoke(key, q, LodSeenDays.WholeColumn, double.NaN, Array.Empty<ulong>());
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Renew whole-column snow sightings for chunk columns the game still has loaded whenever
    /// <paramref name="day"/> advances past the stored timestamp (caller already gates once per
    /// <see cref="LodFruitSeason.StepDays"/>, so a loaded chunk is never skipped off-boundary),
    /// and prune unloaded sightings that have expired past <paramref name="holdDays"/> (or are
    /// future-dated after a rewind) so in-memory and SQLite storage stay bounded.
    /// Returns the level-0 section keys whose freshness state changed.
    /// </summary>
    public static HashSet<long> RefreshWholeColumn(LodSeenDays seen, Func<int, int, bool> columnLoaded,
        double day, double holdDays, Action<long, int, string, double, ulong[]>? save)
    {
        var moved = new HashSet<long>();
        if (double.IsNaN(day)) return moved;
        foreach (var (key, quadrant) in seen.WholeColumns.ToArray())
        {
            if (LodWorld.KeyLevel(key) != 0) continue;
            if (!seen.TryGet(key, quadrant, LodSeenDays.WholeColumn, out LodSeenDays.Sighting held))
                continue;
            int chunkX = LodWorld.KeySx(key) * 2 + (quadrant & 1);
            int chunkZ = LodWorld.KeySz(key) * 2 + (quadrant >> 1);
            if (columnLoaded(chunkX, chunkZ))
            {
                if (day <= held.Day) continue;
                if (!seen.Stamp(key, quadrant, LodSeenDays.WholeColumn, day, Array.Empty<ulong>())) continue;
                save?.Invoke(key, quadrant, LodSeenDays.WholeColumn, day, Array.Empty<ulong>());
                moved.Add(key);
            }
            else if (day < held.Day || day - held.Day > holdDays)
            {
                seen.Forget(key, quadrant, LodSeenDays.WholeColumn);
                save?.Invoke(key, quadrant, LodSeenDays.WholeColumn, double.NaN, Array.Empty<ulong>());
                moved.Add(key);
            }
        }
        return moved;
    }
}
