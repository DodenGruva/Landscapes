using System.Diagnostics;
using Vintagestory.GameContent;

namespace VintageHorizons;

/// <summary>
/// Distant fruit trees in the season's look (0.5.4-dev.40): a level-0 crown is drawn as what
/// <see cref="LodFruitSeason"/> says its tree shows today, wherever the climate there is really
/// known, and as it was last seen where it is not (owner, 2026-12-04: decisions 1a, 2, 3 and 4a).
///
/// A display, not a rewrite (Sol, round 14): the cache keeps what was seen. A rewritten section
/// would look like a newer local capture and could turn a server's refresh away, and it would
/// overwrite the last real state, which is what stays when the climate is unknown. So the swap
/// happens where a section is copied for meshing (<see cref="ResolverFor"/>, read by
/// SectionSnapshot.Of): the season's entry stands in for the captured one before anything
/// classifies it, so its look, its twig flags and the cover it gives all agree. Coarser levels
/// keep the captured crowns: a tree there is a pixel or two.
///
/// A crown the game has loaded is drawn by the game, and this level's copy of it is hidden by
/// ownership, so nothing here needs to know which chunks are loaded.
///
/// Work is the game's temperature at a tree's place for each day of the last year and a half
/// (about 160 calls the first time a place is asked about, one a day after that), shared by every
/// species in a level-0 section - one 64-block climate cell - at the height of its lowest crown,
/// and spread over frames by <see cref="Work"/>. A section asks; until its place is ready it shows
/// what was captured. One place per section, so a crown that moves or goes leaves no work behind
/// (Sol, round 16).
/// </summary>
internal sealed class LodFruitSeasonView
{
    /// <summary>Raw climate where it is really known: the client's own map regions, then memory.</summary>
    public delegate bool RealClimate(int blockX, int blockZ, out byte temperature, out byte rainfall);

    /// <summary>The game's temperature at a place at noon of a whole day, from its raw climate.</summary>
    public delegate float NoonTemperature(int blockX, int blockY, int blockZ, byte temperature, byte rainfall, int day);

    /// <summary>Height bands, in blocks: one temperature series for every tree in one.</summary>
    public const int BandBlocks = 8;

    readonly RealClimate realClimate;
    readonly NoonTemperature noon;
    readonly Func<string, LodFruitSeason.Traits?> traitsOf;
    readonly Func<int, string, LodPaletteEntry> entryOf;
    readonly Func<int, bool> isFoliage;
    readonly Func<long, bool> isResident;
    readonly Action<long> remesh;

    public bool Enabled { get; set; } = true;

    double totalDays;
    int daysPerYear = 108;
    float hoursPerDay = 24f;
    long tick = long.MinValue;   // the root's step the states are for
    string calendar = "";

    sealed class Place
    {
        public required int X, Y, Z;
        public required long Key;
        public required int Band;
        /// <summary>The step the game last failed to give a temperature in: no retry before the next.</summary>
        public long FailedTick = long.MinValue;
        public bool Known;
        public byte Temperature, Rainfall;
        public readonly Dictionary<int, float> Noon = new();
        public int FilledFrom = int.MaxValue, FilledThrough = int.MinValue;
        public readonly Dictionary<string, EnumFoliageState> States = new(StringComparer.Ordinal);
        public long StatesTick = long.MinValue;
        public readonly HashSet<string> Species = new(StringComparer.Ordinal);
        public bool Queued;
    }

    readonly Dictionary<long, Place> places = new();
    readonly Queue<Place> work = new();

    /// <summary>Places whose climate is asked again, a few each frame (<see cref="Recheck"/>).</summary>
    readonly List<Place> rechecks = new();
    int recheckAt;

    /// <summary>Places whose climate is asked again per frame.</summary>
    public const int RechecksPerFrame = 8;
    readonly Dictionary<long, (int Identity, long Revision, int Y, string[]? Species)> sectionCrowns = new();

    /// <summary>Sections whose crowns are remembered before the record starts again.</summary>
    const int MaxSectionsRemembered = 65536;
    readonly Dictionary<(int, string), LodPaletteEntry> entries = new();

    /// <summary>
    /// Called when a crown somewhere changes what it shows: what reads heights straight from the
    /// sections (the fog over the cached terrain) builds again.
    /// </summary>
    public Action? Changed { get; set; }

    public long TemperatureCalls { get; private set; }
    public long Swaps { get; private set; }

    /// <summary>Places replayed: one per place per step it was due.</summary>
    public long Replays { get; private set; }

    public LodFruitSeasonView(RealClimate realClimate, NoonTemperature noon,
        Func<string, LodFruitSeason.Traits?> traitsOf, Func<int, string, LodPaletteEntry> entryOf,
        Func<int, bool> isFoliage, Func<long, bool> isResident, Action<long> remesh)
    {
        this.realClimate = realClimate;
        this.noon = noon;
        this.traitsOf = traitsOf;
        this.entryOf = entryOf;
        this.isFoliage = isFoliage;
        this.isResident = isResident;
        this.remesh = remesh;
    }

    /// <summary>
    /// The calendar as it stands this frame. A change of year length, day length or season
    /// override forgets everything: every temperature was the game's answer under the old ones.
    /// </summary>
    public void SetCalendar(double nowTotalDays, int daysInYear, float hoursInDay, float? seasonOverride)
    {
        string key = daysInYear + "/" + hoursInDay + "/" + (seasonOverride?.ToString("R") ?? "-");
        if (key != calendar)
        {
            calendar = key;
            Forget(keepSections: true);
        }
        totalDays = nowTotalDays;
        daysPerYear = Math.Max(1, daysInYear);
        hoursPerDay = hoursInDay;
        long now = (long)Math.Floor(nowTotalDays / LodFruitSeason.StepDays);
        if (now == tick) return;
        tick = now;
        // A new step may move a tree on: every place is due for its states again.
        foreach (Place place in places.Values) Enqueue(place);
    }

    /// <summary>Forget every place: the climate or the looks changed under them.</summary>
    public void Reset() => Forget(keepSections: false);

    void Forget(bool keepSections)
    {
        bool showed = false;
        foreach (Place place in places.Values)
        {
            if (place.States.Count == 0) continue;
            showed = true;
            RemeshAll(place);
        }
        places.Clear();
        work.Clear();
        rechecks.Clear();
        recheckAt = 0;
        entries.Clear();
        if (!keepSections) sectionCrowns.Clear();
        if (showed) Changed?.Invoke();
    }

    /// <summary>
    /// The season's stand-in for each entry of a level-0 section about to be meshed, or null where
    /// none differs or nothing can be said yet. Owning thread: looks come from the atlas.
    /// </summary>
    public Func<LodPaletteEntry, LodPaletteEntry?>? ResolverFor(long key, LodSection section, long contentRevision)
    {
        if (!Enabled || LodWorld.KeyLevel(key) != 0) return null;
        Place? place = PlaceOf(key, section, contentRevision);
        if (place == null) return null;
        return entry => Effective(place, entry);
    }

    /// <summary>The flags an entry draws with now, for readers that take a section as it is (the fog's heights).</summary>
    public byte FlagsOf(long key, LodSection section, long contentRevision, int pid)
    {
        LodPaletteEntry entry = section.Palette[pid];
        if (!Enabled || LodWorld.KeyLevel(key) != 0 || entry.Variant == null) return entry.Flags;
        Place? place = PlaceOf(key, section, contentRevision);
        return place != null && Effective(place, entry) is LodPaletteEntry season ? season.Flags : entry.Flags;
    }

    /// <summary>What a captured crown entry shows in its place's season, or null to keep it.</summary>
    LodPaletteEntry? Effective(Place place, LodPaletteEntry entry)
    {
        if (!TryCrown(entry, out string species, out EnumFoliageState captured, out int direction)) return null;
        if (!place.States.TryGetValue(species, out EnumFoliageState season)) return null;
        string variant = season == EnumFoliageState.DormantNoLeaves
            ? LodFruitTwigs.VariantOf(direction, species)
            : LodFruitTrees.VariantOf(species, season);
        // By the variant, not the state: a crown captured "cherry:bare" before twigs is bare and
        // still drawn as leaves (Sol, round 15).
        if (string.Equals(variant, entry.Variant, StringComparison.Ordinal)) return null;
        if (!entries.TryGetValue((entry.BlockId, variant), out LodPaletteEntry swapped))
            entries[(entry.BlockId, variant)] = swapped = entryOf(entry.BlockId, variant);
        Swaps++;
        return swapped;
    }

    /// <summary>
    /// A living crown the season may move: a leafy species variant on a foliage block, or twigs
    /// that name their species. Dead crowns, twigs from before species, wood and anything else are
    /// kept as captured. A crown captured leafy has no direction, so its twigs stand upright (4a).
    /// </summary>
    bool TryCrown(LodPaletteEntry entry, out string species, out EnumFoliageState state, out int direction)
    {
        species = "";
        state = EnumFoliageState.Plain;
        direction = 0;
        string? variant = entry.Variant;
        if (variant == null || entry.BlockId <= 0 || !isFoliage(entry.BlockId)) return false;
        if (LodFruitTwigs.IsTwigs(variant))
        {
            string? named = LodFruitTwigs.SpeciesOf(variant);
            if (named == null) return false;
            species = named;
            state = EnumFoliageState.DormantNoLeaves;
            direction = LodFruitTwigs.DirectionOf(variant);
            return true;
        }
        if (LodFruitTrees.AxisOf(variant) != '\0' || !LodFruitTrees.TryParse(variant, out species, out state)) return false;
        return state != EnumFoliageState.Dead;
    }

    /// <summary>
    /// The place a section's crowns take their season from: its centre's climate cell, at the
    /// height of its lowest crown (the game samples at the root). Null where it holds none, or
    /// where the climate is not really known (1a: they keep what was seen).
    /// </summary>
    Place? PlaceOf(long key, LodSection section, long contentRevision)
    {
        // What a section holds is read once per content revision of that section object: the fog
        // asks for every run, and a cleared world starts its revisions again at zero. The palette
        // first: most terrain holds no fruit tree, and its runs are never read (Sol, round 15).
        int identity = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(section);
        if (!sectionCrowns.TryGetValue(key, out var crowns) || crowns.Revision != contentRevision
            || crowns.Identity != identity)
        {
            if (sectionCrowns.Count >= MaxSectionsRemembered) sectionCrowns.Clear();
            string[]? held = SpeciesIn(section);
            sectionCrowns[key] = crowns = (identity, contentRevision, held == null ? int.MaxValue : LowestCrown(section), held);
        }
        if (crowns.Species == null || crowns.Y == int.MaxValue)
        {
            // Its last crown is gone: so is its place, and whatever it was working on.
            if (places.Remove(key, out Place? gone)) Withdraw(gone);
            return null;
        }
        int band = Math.Max(0, crowns.Y) / BandBlocks;
        if (!places.TryGetValue(key, out Place? place) || place.Band != band)
        {
            // New, or its lowest crown moved to another height: a fresh place replaces the old.
            int x = LodWorld.KeySx(key) * LodSection.SectionBlocks + LodSection.SectionBlocks / 2;
            int z = LodWorld.KeySz(key) * LodSection.SectionBlocks + LodSection.SectionBlocks / 2;
            if (place != null) Withdraw(place);
            place = new Place { X = x, Y = band * BandBlocks, Z = z, Key = key, Band = band };
            places[key] = place;
            rechecks.Add(place);
            Recheck(place);
        }
        bool newSpecies = false;
        foreach (string s in crowns.Species) newSpecies |= place.Species.Add(s);
        if (newSpecies)
        {
            // A species this place has not replayed yet: its section shows what was captured
            // until the next turn of the work queue says what it should be.
            place.StatesTick = long.MinValue;
            Enqueue(place);
        }
        return place.Known ? place : null;
    }

    /// <summary>
    /// Ask a place's climate again. Arriving or changing, it is worked out afresh; lost, the place
    /// shows what was seen again (1a). Cheap: the live map region, then memory.
    /// </summary>
    void Recheck(Place place)
    {
        bool known = realClimate(place.X, place.Z, out byte t, out byte r);
        if (!known)
        {
            if (place.Known) Unknown(place);
            return;
        }
        if (place.Known && t == place.Temperature && r == place.Rainfall) return;
        place.Known = true;
        place.Temperature = t;
        place.Rainfall = r;
        place.Noon.Clear();
        place.FilledFrom = int.MaxValue;
        place.FilledThrough = int.MinValue;
        place.StatesTick = long.MinValue;
        place.FailedTick = long.MinValue;
        Enqueue(place);
    }

    /// <summary>
    /// A place let go while its season was showing: its section and sides are drawn again, and the
    /// fog reads again, as when its climate is lost. A section's own edit dirties its sides only
    /// where their shared edge changed, and the crowns left may show another season (Sol, round 17).
    /// </summary>
    void Withdraw(Place place)
    {
        if (place.States.Count == 0) return;
        place.States.Clear();
        RemeshAll(place);
        Changed?.Invoke();
    }

    /// <summary>A place with no climate now: what was seen shows again.</summary>
    void Unknown(Place place)
    {
        place.Known = false;
        place.Noon.Clear();
        place.FilledFrom = int.MaxValue;
        place.FilledThrough = int.MinValue;
        place.StatesTick = long.MinValue;
        if (place.States.Count == 0) return;
        place.States.Clear();
        RemeshAll(place);
        Changed?.Invoke();
    }

    /// <summary>
    /// Whether a place is still the one its section holds and the section is resident. One that is
    /// not is let go, and comes back when its section is meshed again.
    /// </summary>
    bool Active(Place place)
    {
        if (!places.TryGetValue(place.Key, out Place? held) || !ReferenceEquals(held, place)) return false;
        if (isResident(place.Key)) return true;
        places.Remove(place.Key);
        return false;
    }

    /// <summary>The species of the living crowns in a section, or null where it holds none.</summary>
    string[]? SpeciesIn(LodSection section)
    {
        HashSet<string>? species = null;
        foreach (LodPaletteEntry e in section.Palette)
            if (TryCrown(e, out string s, out _, out _)) (species ??= new HashSet<string>(StringComparer.Ordinal)).Add(s);
        return species?.ToArray();
    }

    int LowestCrown(LodSection section)
    {
        int lowest = int.MaxValue;
        for (int column = 0; column < LodSection.GridSize * LodSection.GridSize; column++)
        {
            foreach (ulong run in section.ColumnRuns(column))
            {
                int pid = LodSection.RunPaletteId(run);
                if ((uint)pid < (uint)section.Palette.Count && TryCrown(section.Palette[pid], out _, out _, out _))
                    lowest = Math.Min(lowest, LodSection.RunYBottom(run));
            }
        }
        return lowest;
    }

    void Enqueue(Place place)
    {
        if (place.Queued || !place.Known || place.FailedTick == tick) return;
        place.Queued = true;
        work.Enqueue(place);
    }

    /// <summary>
    /// Fill temperatures and replay the trees of queued places for up to <paramref name="budgetMs"/>.
    /// A place whose crowns now show something else remeshes its sections and their sides.
    /// </summary>
    public void Work(double budgetMs)
    {
        if (!Enabled || tick == long.MinValue) return;
        var clock = Stopwatch.StartNew();

        // A few places' climate again each frame: it arrives, changes or goes as the player moves.
        for (int n = 0; n < RechecksPerFrame && rechecks.Count > 0; n++)
        {
            if (clock.Elapsed.TotalMilliseconds >= budgetMs) return;
            if (recheckAt >= rechecks.Count) recheckAt = 0;
            Place place = rechecks[recheckAt];
            if (!Active(place))
            {
                rechecks[recheckAt] = rechecks[^1];
                rechecks.RemoveAt(rechecks.Count - 1);
                continue;
            }
            Recheck(place);
            recheckAt++;
        }

        while (work.Count > 0)
        {
            if (clock.Elapsed.TotalMilliseconds >= budgetMs) return;
            Place place = work.Peek();
            if (!place.Known || !Active(place))
            {
                work.Dequeue();
                place.Queued = false;
                continue;
            }
            int from = (int)Math.Floor(Math.Max(0.0, totalDays - LodFruitSeason.ReplayYears * daysPerYear));
            int through = (int)Math.Floor(totalDays);

            // Days the replay no longer reads are dropped; the ones it does are asked once each.
            if (place.FilledFrom < from)
            {
                for (int d = place.FilledFrom; d < from && d <= place.FilledThrough; d++) place.Noon.Remove(d);
                place.FilledFrom = from;
            }
            if (place.FilledThrough < from - 1 || place.FilledFrom > from)
            {
                place.Noon.Clear();
                place.FilledFrom = from;
                place.FilledThrough = from - 1;
            }
            bool failed = false;
            while (place.FilledThrough < through)
            {
                if (clock.Elapsed.TotalMilliseconds >= budgetMs) return;
                int day = place.FilledThrough + 1;
                float t = noon(place.X, place.Y, place.Z, place.Temperature, place.Rainfall, day);
                TemperatureCalls++;
                if (float.IsNaN(t)) { failed = true; break; }
                place.Noon[day] = t;
                place.FilledThrough = day;
            }

            if (failed)
            {
                // The game would not answer: this place shows what was seen until the next step,
                // keeping the days it did answer, so a failing place cannot take every frame's
                // budget asking for the same history again (Sol, round 16).
                work.Dequeue();
                place.Queued = false;
                place.FailedTick = tick;
                place.StatesTick = long.MinValue;
                if (place.States.Count > 0)
                {
                    place.States.Clear();
                    RemeshAll(place);
                    Changed?.Invoke();
                }
                continue;
            }
            if (place.StatesTick == tick)
            {
                work.Dequeue();
                place.Queued = false;
                continue;
            }
            // The replay is the larger part: it waits for the next frame rather than overrun.
            if (clock.Elapsed.TotalMilliseconds >= budgetMs) return;
            work.Dequeue();
            place.Queued = false;
            place.StatesTick = tick;
            Replays++;
            bool changed = false;
            foreach (string species in place.Species)
            {
                if (traitsOf(species) is not LodFruitSeason.Traits traits) continue;
                EnumFoliageState state = LodFruitSeason.FoliageOf(LodFruitSeason.Replay(traits,
                    day => place.Noon.TryGetValue(day, out float t) ? t : 0f,
                    totalDays, daysPerYear, hoursPerDay));
                if (place.States.TryGetValue(species, out EnumFoliageState was) && was == state) continue;
                place.States[species] = state;
                changed = true;
            }
            if (changed)
            {
                RemeshAll(place);
                Changed?.Invoke();
            }
        }
    }

    void RemeshAll(Place place)
    {
        if (!isResident(place.Key)) return;
        remesh(place.Key);
        for (int d = 0; d < 4; d++)
        {
            long side = LodWorld.NeighborKey(place.Key, d == 0 ? -1 : d == 1 ? 1 : 0, d == 2 ? -1 : d == 3 ? 1 : 0);
            if (isResident(side)) remesh(side);
        }
    }

    /// <summary>Places held, and how many of them have a climate and a season.</summary>
    public (int Places, int Known, int Seasoned, int Queued) Counts() =>
        (places.Count, places.Values.Count(p => p.Known), places.Values.Count(p => p.States.Count > 0), work.Count);
}
