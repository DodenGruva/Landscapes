using System.Reflection;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons.Checks;

/// <summary>
/// The season display for distant fruit trees (LodFruitSeasonView, 0.5.4-dev.40) on a stand-in
/// world: a crown is drawn in the season's look only where the climate is known, keeps what was
/// seen where it is not, a dead crown and twigs from before species never move, a change remeshes
/// the section and its sides, a new calendar forgets everything, and the work stays in its budget.
/// </summary>
public static class FruitSeasonViewChecks
{
    const int DaysPerYear = 108;
    const int Foliage = 21, Wood = 50, Rock = 1;
    const byte RockFlags = 3;

    public static void Run(Check c)
    {
        var cherry = new LodFruitSeason.Traits(false, -3f, 250f, 5f, 4.5f, 11f, 9f, 0f);
        float Cold(int day) => 5f - 20f * MathF.Cos(2f * MathF.PI * (day % DaysPerYear) / DaysPerYear)
            + (GameMath.MurmurHash3Mod(day, 7, 11, 1201) - 600) / 100f;
        EnumFoliageState Truth(double now) =>
            LodFruitSeason.FoliageOf(LodFruitSeason.Replay(cherry, Cold, now, DaysPerYear, 24f));

        // A bare day and a leafy day in the third year, as the replay itself says.
        double bareDay = -1, leafyDay = -1;
        for (int d = 2 * DaysPerYear; d < 3 * DaysPerYear && (bareDay < 0 || leafyDay < 0); d++)
        {
            EnumFoliageState s = Truth(d + 0.5);
            if (s == EnumFoliageState.DormantNoLeaves && bareDay < 0) bareDay = d + 0.5;
            if (s is EnumFoliageState.Flowering or EnumFoliageState.Ripe && leafyDay < 0) leafyDay = d + 0.5;
        }
        c.True(bareDay > 0 && leafyDay > 0, $"the cold climate has a bare day ({bareDay}) and a leafy one ({leafyDay})");
        EnumFoliageState leafy = Truth(leafyDay);

        bool known = false, failing = false;
        int temperatureAsks = 0, entryAsks = 0;
        var remeshed = new List<long>();
        long key = LodWorld.SectionKey(0, 3, 5);
        long east = LodWorld.NeighborKey(key, 1, 0);
        var resident = new HashSet<long> { key, east };
        var view = new LodFruitSeasonView(
            (int x, int z, out byte t, out byte r) => { t = 100; r = 100; return known; },
            (x, y, z, t, r, day) => { temperatureAsks++; return failing ? float.NaN : Cold(day); },
            species => species == "cherry" ? cherry : null,
            (blockId, variant) =>
            {
                entryAsks++;
                return new LodPaletteEntry
                {
                    BlockId = blockId, Color = variant.GetHashCode() & 0xFFFFFF, Variant = variant,
                    Flags = LodBlockPolicy.VariantFlags(RockFlags, variant),
                };
            },
            id => id == Foliage,
            k => resident.Contains(k),
            k => remeshed.Add(k));

        var section = new LodSection();
        int rock = section.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags);
        int plain = section.FindOrAddPaletteEntry(Foliage, 0x206020, RockFlags, variant: "cherry:plain");
        int twigs = section.FindOrAddPaletteEntry(Foliage, 0x303030, LodBlockPolicy.VariantFlags(RockFlags, "twigs:e:cherry"), variant: "twigs:e:cherry");
        int dead = section.FindOrAddPaletteEntry(Foliage, 0x303030, LodBlockPolicy.VariantFlags(RockFlags, "twigs:w"), variant: "twigs:w");
        int deadLeaves = section.FindOrAddPaletteEntry(Foliage, 0x504030, RockFlags, variant: "cherry:dead");
        int trunk = section.FindOrAddPaletteEntry(Wood, 0x402010, RockFlags, variant: "cherry:plain:y");
        int other = section.FindOrAddPaletteEntry(Foliage, 0x206020, RockFlags, variant: "quince:plain");
        int[] crowns = { plain, twigs, dead, deadLeaves, trunk, other };
        for (int i = 0; i < crowns.Length; i++)
            section.SetColumn(LodSection.ColumnIndex(i, 0), new[] {
                LodSection.PackRun(crowns[i], 112, 104), LodSection.PackRun(rock, 100, 0) });

        LodPaletteEntry? Shown(int pid, long revision = 1) =>
            Show(view.ResolverFor(key, section, revision), section, pid);

        // Unknown climate (1a): what was seen stays, and nothing is asked of the game.
        view.SetCalendar(bareDay, DaysPerYear, 24f, null);
        c.True(view.ResolverFor(key, section, 1) == null, "where the climate is not known nothing is swapped");
        view.Work(1000);
        c.Eq(0, temperatureAsks, "and the game is asked for no temperature there");
        c.Eq(section.Palette[plain].Flags, FlagsAt(view, key, section, plain, LodSection.ColumnIndex(0, 0)), "the fog reads the captured crown");

        // The climate arrives: the first meshing queues the place, the work fills it in the budget.
        known = true;
        c.True(Shown(plain) == null, "until its place is worked out the captured crown shows");
        view.Work(0);
        c.Eq(0, temperatureAsks, "no time, no work");
        view.Work(1000);
        int filled = temperatureAsks;
        c.True(filled >= (int)(LodFruitSeason.ReplayYears * DaysPerYear) && filled <= (int)(LodFruitSeason.ReplayYears * DaysPerYear) + 2,
            $"a year and a half of noons, once each ({filled})");
        c.True(remeshed.Contains(key) && remeshed.Contains(east), "a crown that changes remeshes its section and its resident sides");
        c.False(remeshed.Any(k => k != key && k != east), "and nothing that is not resident");

        LodPaletteEntry? winter = Shown(plain);
        c.True(winter is { Variant: "twigs:u:cherry" } w && w.Flags == (LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed),
            $"in winter a crown captured leafy is drawn as upright twigs ({winter?.Variant})");
        c.Eq((byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed), FlagsAt(view, key, section, plain, LodSection.ColumnIndex(0, 0)),
            "and the fog passes through it");
        c.True(Shown(twigs) == null, "a crown captured bare in winter stays as it is");
        c.True(Shown(dead) == null && Shown(deadLeaves) == null, "a dead crown is never moved");
        c.True(Shown(trunk) == null, "nor the trunk");
        c.True(Shown(other) == null, "nor a species with no traits");
        c.True(Shown(rock) == null, "nor anything that is not a crown");
        c.True(view.ResolverFor(LodWorld.SectionKey(0, 9, 9), OldTwigs(), 1) == null,
            "twigs from before species stay twigs");
        int asked = entryAsks;
        Shown(plain);
        c.Eq(asked, entryAsks, "the stand-in entry is made once");
        c.True(view.ResolverFor(LodWorld.SectionKey(1, 3, 5), section, 1) == null, "coarse levels keep what was captured");

        // Spring: the bare crown leafs out, and the section is remeshed again.
        int before = temperatureAsks;
        remeshed.Clear();
        view.SetCalendar(leafyDay, DaysPerYear, 24f, null);
        view.Work(1000);
        c.True(temperatureAsks - before <= (int)Math.Ceiling(leafyDay - bareDay) + 1,
            $"moving on asks only for the new days ({temperatureAsks - before})");
        LodPaletteEntry? spring = Shown(twigs);
        c.True(spring is { } sp && sp.Variant == LodFruitTrees.VariantOf("cherry", leafy)
                && (sp.Flags & LodPaletteEntry.FlagThin) == 0,
            $"in {leafy} the twigs leaf out ({spring?.Variant})");
        c.True(remeshed.Contains(key), "and that remeshes the section");

        // The same step again changes nothing.
        remeshed.Clear();
        before = temperatureAsks;
        view.SetCalendar(leafyDay + 0.01, DaysPerYear, 24f, null);
        view.Work(1000);
        c.True(remeshed.Count == 0 && temperatureAsks == before, "within one step nothing is worked again");

        // A new calendar forgets every place.
        remeshed.Clear();
        view.SetCalendar(leafyDay, DaysPerYear, 24f, 0.5f);
        c.True(remeshed.Contains(key), "a season override remeshes what was drawn in the old one");
        c.True(Shown(twigs) == null, "and nothing is swapped until it is worked out again");

        // The game stops answering: what was seen comes back.
        failing = true;
        view.Work(1000);
        c.True(Shown(twigs) == null && Shown(plain) == null, "where the game gives no temperature the captured crowns show");

        // A cleared world starts its revisions again: another section object under the same key and
        // revision is read afresh, not taken from what the old one held.
        failing = false;
        view.Reset();
        view.SetCalendar(bareDay, DaysPerYear, 24f, null);
        Shown(plain);
        view.Work(1000);
        c.True(Shown(plain) is { Variant: "twigs:u:cherry" }, "the place is worked out again after a reset");
        c.True(view.ResolverFor(key, OldTwigs(), 1) == null, "a new section under the same key and revision is read afresh");

        view.Reset();
        c.Eq(0, view.Counts().Places, "a reset forgets every place");
        Lifecycle(c, cherry, Cold, bareDay);
        Places(c, cherry, Cold, bareDay);
        Withdrawn(c, cherry, Cold, bareDay);
        Sightings(c, cherry, Cold, bareDay);
        WarmBare(c, cherry, Cold, bareDay);
        ColumnQueue(c);
        Superseded(c);
        PerTree(c, cherry, Cold, bareDay);
        PartialAndShared(c);
        SightingWiring(c);
        UnchangedRecapture(c);
    }

    /// <summary>
    /// What happens to a place between meshings (Sol, round 15): climate that arrives, changes or
    /// goes redraws a crown with no new snapshot; a place whose sections are gone takes no more
    /// work; no budget, no replay; an old "cherry:bare" crown is drawn as twigs.
    /// </summary>
    static void Lifecycle(Check c, LodFruitSeason.Traits cherry, Func<int, float> cold, double bareDay)
    {
        bool known = false;
        byte climateT = 100;
        int asks = 0, changes = 0;
        var remeshed = new List<long>();
        long key = LodWorld.SectionKey(0, 7, 2);
        var resident = new HashSet<long> { key };
        var view = new LodFruitSeasonView(
            (int x, int z, out byte t, out byte r) => { t = climateT; r = 100; return known; },
            (x, y, z, t, r, day) => { asks++; return cold(day) + (t - 100); },
            species => species == "cherry" ? cherry : null,
            (blockId, variant) => new LodPaletteEntry
            {
                BlockId = blockId, Variant = variant, Flags = LodBlockPolicy.VariantFlags(RockFlags, variant),
            },
            id => id == Foliage,
            k => resident.Contains(k),
            k => remeshed.Add(k)) { Changed = () => changes++ };

        var section = new LodSection();
        int rock = section.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags);
        int bare = section.FindOrAddPaletteEntry(Foliage, 0x303030, RockFlags, variant: "cherry:bare");
        int plain = section.FindOrAddPaletteEntry(Foliage, 0x206020, RockFlags, variant: "cherry:plain");
        section.SetColumn(0, new[] { LodSection.PackRun(bare, 112, 104), LodSection.PackRun(rock, 100, 0) });
        section.SetColumn(1, new[] { LodSection.PackRun(plain, 112, 104), LodSection.PackRun(rock, 100, 0) });
        LodPaletteEntry? Shown(int pid) =>
            Show(view.ResolverFor(key, section, 1), section, pid);

        view.SetCalendar(bareDay, DaysPerYear, 24f, null);
        c.True(Shown(plain) == null, "lifecycle: no climate, the captured crown");
        view.Work(1000);
        c.Eq(0, asks, "lifecycle: and no work");

        known = true;
        view.Work(1000);
        c.True(asks > 100 && remeshed.Contains(key) && changes > 0,
            $"climate that arrives is worked out and redrawn with no new meshing ({asks} noons, {changes} changes)");
        c.True(Shown(plain) is { Variant: "twigs:u:cherry" }, "and the crown is bare");
        c.True(Shown(bare) is { Variant: "twigs:u:cherry" }, "a crown captured as \"cherry:bare\" before twigs is drawn as twigs");

        int before = asks;
        climateT = 130;
        view.Work(1000);
        c.True(asks - before > 100, $"climate that changes is asked for afresh ({asks - before} noons)");

        remeshed.Clear();
        known = false;
        view.Work(1000);
        c.True(remeshed.Contains(key) && Shown(plain) == null, "climate that goes brings back what was seen");

        known = true;
        climateT = 100;
        view.Work(1000);
        c.True(Shown(plain) is { Variant: "twigs:u:cherry" }, "and comes back with it");

        remeshed.Clear();
        view.SetCalendar(bareDay + 1, DaysPerYear, 24f, null);
        before = asks;
        view.Work(0);
        c.True(asks == before && remeshed.Count == 0, "no budget, no noon and no replay");
        view.Work(1000);
        view.SetCalendar(bareDay + 1.4, DaysPerYear, 24f, null);   // a new step on a day already asked
        before = asks;
        remeshed.Clear();
        long replays = view.Replays;
        view.Work(0);
        c.True(asks == before && view.Replays == replays, "a step with every noon in hand still waits for time to replay");
        view.Work(1000);
        c.True(view.Replays > replays, "and replays once there is time");

        resident.Clear();
        view.SetCalendar(bareDay + 2, DaysPerYear, 24f, null);
        view.Work(1000);
        c.True(asks == before && view.Counts().Places == 0, "a place whose sections are gone takes no more work and is let go");
    }

    /// <summary>
    /// One place per section (Sol, round 16): a crown that moves to another height replaces its
    /// place, one that goes takes its place with it, and a place the game cannot answer for waits
    /// for the next step, keeping the days it did answer, while the others carry on.
    /// </summary>
    static void Places(Check c, LodFruitSeason.Traits cherry, Func<int, float> cold, double bareDay)
    {
        int asks = 0, failingAsks = 0, lastY = -1;
        int failingX = int.MinValue, failFromDay = int.MaxValue;
        long a = LodWorld.SectionKey(0, 10, 10), b = LodWorld.SectionKey(0, 20, 10);
        var resident = new HashSet<long> { a, b };
        var view = new LodFruitSeasonView(
            (int x, int z, out byte t, out byte r) => { t = 100; r = 100; return true; },
            (x, y, z, t, r, day) =>
            {
                asks++;
                lastY = y;
                if (x != failingX) return cold(day);
                failingAsks++;
                return day >= failFromDay ? float.NaN : cold(day);
            },
            species => species == "cherry" ? cherry : null,
            (blockId, variant) => new LodPaletteEntry
            {
                BlockId = blockId, Variant = variant, Flags = LodBlockPolicy.VariantFlags(RockFlags, variant),
            },
            id => id == Foliage,
            k => resident.Contains(k),
            _ => { });

        LodSection Tree(int bottom)
        {
            var s = new LodSection();
            int rock = s.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags);
            int plain = s.FindOrAddPaletteEntry(Foliage, 0x206020, RockFlags, variant: "cherry:plain");
            s.SetColumn(0, new[] { LodSection.PackRun(plain, bottom + 8, bottom), LodSection.PackRun(rock, 100, 0) });
            return s;
        }
        LodSection Bare()
        {
            var s = new LodSection();
            s.SetColumn(0, new[] { LodSection.PackRun(s.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags), 100, 0) });
            return s;
        }

        view.SetCalendar(bareDay, DaysPerYear, 24f, null);
        view.ResolverFor(a, Tree(104), 1);
        view.Work(1000);
        c.Eq(1, view.Counts().Places, "places: one for the section");
        view.ResolverFor(a, Tree(112), 2);
        c.Eq(1, view.Counts().Places, "a crown that moves to another height replaces its place");
        view.Work(1000);
        c.Eq(112, lastY, "and its temperatures are asked at the new height");
        view.ResolverFor(a, Bare(), 3);
        c.Eq(0, view.Counts().Places, "one whose last crown goes takes its place with it");
        int before = asks;
        view.SetCalendar(bareDay + 1, DaysPerYear, 24f, null);
        view.Work(1000);
        c.Eq(before, asks, "and nothing is asked for it again");

        // A: the game fails on the last day; B: healthy.
        failingX = LodWorld.KeySx(a) * LodSection.SectionBlocks + LodSection.SectionBlocks / 2;
        failFromDay = (int)Math.Floor(bareDay + 1);
        LodSection treeA = Tree(104), treeB = Tree(104);
        view.ResolverFor(a, treeA, 4);
        view.ResolverFor(b, treeB, 1);
        view.Work(1000);
        int firstFill = failingAsks;
        c.True(firstFill > 100, $"the failing place asked for its history once ({firstFill})");
        c.True(Show(view.ResolverFor(a, treeA, 4), treeA, 1) == null, "and shows what was captured");
        c.True(Show(view.ResolverFor(b, treeB, 1), treeB, 1) is { Variant: "twigs:u:cherry" },
            "while the healthy place shows its season");
        for (int i = 0; i < 4; i++) view.Work(1000);
        c.Eq(firstFill, failingAsks, "the failing place is not asked again within the step");
        LodSection withPear = Tree(104);
        int pear = withPear.FindOrAddPaletteEntry(Foliage, 0x206020, RockFlags, variant: "pear:plain");
        withPear.SetColumn(1, new[] { LodSection.PackRun(pear, 112, 104) });
        view.ResolverFor(a, withPear, 5);
        view.Work(1000);
        c.Eq(firstFill, failingAsks, "not even for a species newly seen there");

        long replays = view.Replays;
        view.SetCalendar(bareDay + 1.4, DaysPerYear, 24f, null);
        view.Work(1000);
        c.True(failingAsks - firstFill <= 2, $"on the next step it asks only for what it lacks ({failingAsks - firstFill})");
        c.True(view.Replays > replays, "and the healthy place replays as usual");
    }

    /// <summary>
    /// A place replaced or let go while its season showed redraws its sides and the fog, with the
    /// climate still unknown after, so no later replay can do it instead (Sol, round 17).
    /// </summary>
    static void Withdrawn(Check c, LodFruitSeason.Traits cherry, Func<int, float> cold, double bareDay)
    {
        bool known = true;
        int changes = 0;
        var remeshed = new List<long>();
        long key = LodWorld.SectionKey(0, 4, 4);
        long east = LodWorld.NeighborKey(key, 1, 0);
        var resident = new HashSet<long> { key, east };
        var view = new LodFruitSeasonView(
            (int x, int z, out byte t, out byte r) => { t = 100; r = 100; return known; },
            (x, y, z, t, r, day) => cold(day),
            species => species == "cherry" ? cherry : null,
            (blockId, variant) => new LodPaletteEntry
            {
                BlockId = blockId, Variant = variant, Flags = LodBlockPolicy.VariantFlags(RockFlags, variant),
            },
            id => id == Foliage,
            k => resident.Contains(k),
            k => remeshed.Add(k)) { Changed = () => changes++ };

        // An interior crown (column 31, optional) and one on the east edge (column 63) that stays.
        LodSection Crowns(int? interior, int edge)
        {
            var s = new LodSection();
            int rock = s.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags);
            int plain = s.FindOrAddPaletteEntry(Foliage, 0x206020, RockFlags, variant: "cherry:plain");
            if (interior is int y)
                s.SetColumn(LodSection.ColumnIndex(31, 0), new[] { LodSection.PackRun(plain, y + 8, y), LodSection.PackRun(rock, 100, 0) });
            s.SetColumn(LodSection.ColumnIndex(63, 0), new[] { LodSection.PackRun(plain, edge + 8, edge), LodSection.PackRun(rock, 100, 0) });
            return s;
        }

        view.SetCalendar(bareDay, DaysPerYear, 24f, null);
        view.ResolverFor(key, Crowns(104, 120), 1);
        view.Work(1000);
        c.True(Show(view.ResolverFor(key, Crowns(104, 120), 1), Crowns(104, 120), 1) is { Variant: "twigs:u:cherry" },
            "withdrawn: the crowns show their season");

        // The interior crown is cut, the edge crown stays, the band moves, the climate is gone.
        known = false;
        remeshed.Clear();
        int before = changes;
        c.True(view.ResolverFor(key, Crowns(null, 120), 2) == null, "a replaced place with no climate shows what was seen");
        c.True(remeshed.Contains(east) && changes > before, "and its sides and the fog are drawn again");

        // Seasoned again, then its last crown goes.
        known = true;
        view.ResolverFor(key, Crowns(null, 120), 2);
        view.Work(1000);
        remeshed.Clear();
        before = changes;
        var bare = new LodSection();
        bare.SetColumn(0, new[] { LodSection.PackRun(bare.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags), 100, 0) });
        view.ResolverFor(key, bare, 3);
        c.True(remeshed.Contains(east) && changes > before, "a place let go with its last crown redraws its sides and the fog too");
    }

    /// <summary>
    /// A crown this client saw carries on from what it saw (0.5.4-dev.42; owner, 2026-12-05:
    /// walking away from a tree must never change it). Seen in blossom on a day the season's
    /// estimate says bare, it stays in blossom when its column is let go, through the hold and as
    /// long as the game's own root would keep it, then moves on as the seeded replay says. A crown
    /// of the same look in a chunk column never seen takes the estimate, and so does one whose runs
    /// a server copy replaced (Sol, round 20). A column the game keeps loaded is seen for as long as
    /// it stays loaded, so however long the player stays, the hold starts when they leave.
    /// </summary>
    static void Sightings(Check c, LodFruitSeason.Traits cherry, Func<int, float> cold, double bareDay)
    {
        var seen = new LodSeenDays();
        var remeshed = new List<long>();
        long key = LodWorld.SectionKey(0, 12, 12);
        var resident = new HashSet<long> { key };
        var view = new LodFruitSeasonView(
            (int x, int z, out byte t, out byte r) => { t = 100; r = 100; return true; },
            (x, y, z, t, r, day) => cold(day),
            species => species == "cherry" ? cherry : null,
            (blockId, variant) => new LodPaletteEntry
            {
                BlockId = blockId, Variant = variant, Flags = LodBlockPolicy.VariantFlags(RockFlags, variant),
            },
            id => id == Foliage,
            k => resident.Contains(k),
            k => remeshed.Add(k),
            seen.Of);
        Func<int, bool> foliage = id => id == Foliage;

        // One section, two blooming cherries: one in the first chunk column (quadrant 0), one in
        // the second (quadrant 1), x 40.
        var section = new LodSection();
        int rock = section.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags);
        int bloom = section.FindOrAddPaletteEntry(Foliage, 0xF0C0D0, RockFlags, variant: "cherry:flowering");
        section.SetColumn(LodSection.ColumnIndex(5, 5), new[] { LodSection.PackRun(bloom, 112, 104), LodSection.PackRun(rock, 100, 0) });
        section.SetColumn(LodSection.ColumnIndex(40, 5), new[] { LodSection.PackRun(bloom, 112, 104), LodSection.PackRun(rock, 100, 0) });
        long revision = 1;
        string? Shown(int quadrant)
        {
            LodPaletteEntry captured = section.Palette[bloom];
            return Show(view.ResolverFor(key, section, revision), section, bloom,
                    quadrant == 0 ? LodSection.ColumnIndex(5, 5) : LodSection.ColumnIndex(40, 5)) is LodPaletteEntry e
                ? e.Variant : captured.Variant;
        }
        void At(double day)
        {
            view.SetCalendar(day, DaysPerYear, 24f, null);
            Shown(0);
            view.Work(1000);
        }
        (int Count, bool Unloaded) loaded = (0, true);
        bool Refresh(double day)
        {
            var moved = LodSightings.Refresh(seen, k => k == key ? section : null, (cx, cz) => !loaded.Unloaded
                    && cx == LodWorld.KeySx(key) * 2 && cz == LodWorld.KeySz(key) * 2, day, foliage, null);
            foreach (long k in moved) view.Restamped(k);
            return moved.Count > 0;
        }

        // The near tree is captured in blossom, in the middle of a cold winter.
        c.True(LodSightings.Note(seen, key, LodSeenDays.QuadrantOf(24, 24), section, bareDay, foliage, LodFruitSeason.StepDays, null),
            "sightings: a capture stamps the crowns of its own chunk column");
        c.False(seen.TryGet(key, 1, "cherry:flowering", out _), "and not the same look in the column beside it");
        At(bareDay);
        c.Eq("cherry:flowering", Shown(0), "a tree seen in blossom is drawn in blossom the moment its column is let go");
        c.Eq("twigs:u:cherry", Shown(1), "the same look in a column never seen takes the season's estimate");

        // The drawing copy keeps them apart: the second column's runs point at a copy shown as twigs.
        var snapshot = SectionSnapshot.Of(section, seasonal: view.ResolverFor(key, section, revision));
        int nearPid = LodSection.RunPaletteId(snapshot.Runs[snapshot.ColumnStart[LodSection.ColumnIndex(5, 5)]]);
        int farPid = LodSection.RunPaletteId(snapshot.Runs[snapshot.ColumnStart[LodSection.ColumnIndex(40, 5)]]);
        c.True(nearPid == bloom && farPid >= section.Palette.Count
                && (snapshot.PaletteFlags[farPid] & LodPaletteEntry.FlagThin) != 0
                && (snapshot.PaletteFlags[nearPid] & LodPaletteEntry.FlagThin) == 0,
            $"the drawing copy draws the near crown in blossom and the far one as twigs (pids {nearPid}, {farPid})");
        c.True(ReferenceEquals(SectionSnapshot.Of(section).Runs, section.Runs) && section.Runs[section.ColumnStart[LodSection.ColumnIndex(40, 5)]]
                == LodSection.PackRun(bloom, 112, 104),
            "and the section itself is never changed");

        bool held = true;
        for (int step = 1; step < 10; step++)
        {
            At(bareDay + step * LodFruitSeasonView.SeenHoldDays / 10.0);
            held &= Shown(0) == "cherry:flowering";
        }
        c.True(held, "it keeps its blossom through the hold after the sighting");

        bool follows = true, movedOn = false;
        string first = "";
        for (double day = bareDay + LodFruitSeasonView.SeenHoldDays + 0.01; day < bareDay + 40; day += 1.0 / 3.0)
        {
            At(day);
            EnumFoliageState expected = LodFruitSeason.FoliageOf(LodFruitSeason.Replay(cherry, cold, day, DaysPerYear, 24f,
                new LodFruitSeason.Seen(EnumFoliageState.Flowering, bareDay)));
            string want = expected == EnumFoliageState.DormantNoLeaves ? "twigs:u:cherry" : LodFruitTrees.VariantOf("cherry", expected);
            string? got = Shown(0);
            if (got != want && follows) { follows = false; first = $" (day {day:F2}: {got}, replay {want})"; }
            movedOn |= got != "cherry:flowering";
        }
        c.True(follows, "past the hold it carries on as the seeded replay says" + first);
        c.True(movedOn, "and moves on from the blossom in time");

        // Seen again in blossom while the game keeps the column loaded: however long the player
        // stays, the cached copy shows what the game draws, and leaving starts the hold.
        double back = bareDay + 41;
        c.True(LodSightings.Note(seen, key, 0, section, back, foliage,
                LodFruitSeason.StepDays, null), "a sighting past the interval is stamped");
        remeshed.Clear();
        view.Restamped(key);
        c.True(remeshed.Contains(key), "a section whose season was showing is drawn again when its looks are seen again");
        At(back + 0.05);
        c.Eq("cherry:flowering", Shown(0), "a fresh sighting shows at once");
        c.False(LodSightings.Note(seen, key, 0, section, back + 0.1, foliage,
                LodFruitSeason.StepDays, null), "one within the step keeps the day before");
        loaded = (0, false);
        bool stayed = true;
        for (double day = back + 1.0 / 3.0; day < back + 6; day += 1.0 / 3.0)
        {
            Refresh(day);
            At(day);
            stayed &= Shown(0) == "cherry:flowering";
        }
        c.True(stayed, "while the column stays loaded, five days and more, the cached tree keeps what the game draws");
        double left = back + 6;
        loaded = (0, true);
        c.False(Refresh(left), "a column let go is not seen again");
        bool kept = true;
        for (int step = 0; step < 6; step++)
        {
            At(left + step * LodFruitSeasonView.SeenHoldDays / 6.0);
            kept &= Shown(0) == "cherry:flowering";
        }
        c.True(kept, "leaving after days by the tree, it keeps its blossom through the hold from the leaving");

        // A server copy replaces the near column with other runs: no longer what was seen.
        section.SetColumn(LodSection.ColumnIndex(5, 5), new[] { LodSection.PackRun(bloom, 116, 106), LodSection.PackRun(rock, 100, 0) });
        revision = 2;
        At(bareDay);
        c.Eq("twigs:u:cherry", Shown(0), "a column a server copy replaced takes the estimate, not the old sighting");
        // A server copy brings in a look never seen here; the column stays loaded and is refreshed.
        int ripe = section.FindOrAddPaletteEntry(Foliage, 0xC02020, RockFlags, variant: "cherry:ripe");
        section.SetColumn(LodSection.ColumnIndex(7, 5), new[] { LodSection.PackRun(ripe, 112, 104), LodSection.PackRun(rock, 100, 0) });
        loaded = (0, false);
        seen.TryGet(key, 0, "cherry:flowering", out var before);
        c.False(Refresh(before.Day + 1), "a loaded refresh renews no sighting whose runs a server copy replaced");
        c.False(seen.TryGet(key, 0, "cherry:ripe", out _), "and makes none for a look a server copy brought in");
        c.True(seen.TryGet(key, 0, "cherry:flowering", out var stale) && stale == before,
            "the replaced sighting keeps its old day, unused");
        loaded = (0, true);

        // The tree grows while the player stands by it: the next capture, even within the step,
        // binds the sighting to the new runs, or the grown tree would read as never seen.
        double grown = bareDay + 60;
        c.True(LodSightings.Note(seen, key, 0, section, grown, foliage, LodFruitSeason.StepDays, null), "sightings: seen again");
        section.SetColumn(LodSection.ColumnIndex(6, 5), new[] { LodSection.PackRun(bloom, 113, 105), LodSection.PackRun(rock, 100, 0) });
        revision = 3;
        c.True(LodSightings.Note(seen, key, 0, section, grown + 0.05, foliage, LodFruitSeason.StepDays, null),
            "a tree that grew is stamped again within the step");
        c.True(seen.TryGet(key, 0, "cherry:flowering", out var grownSighting)
                && grownSighting.Runs.AsSpan().SequenceEqual(LodSeenDays.RunsOf(section, 0, bloom)),
            "and its sighting names its new runs");

        c.True(LodSightings.Note(seen, key, 0, section, grown - 10, foliage, LodFruitSeason.StepDays, null)
                && seen.TryGet(key, 0, "cherry:flowering", out var back10) && back10.Day == grown - 10,
            "a sighting from a clock turned back is stamped, however recent the last");

        // The loaded refresh runs ahead of the captures waiting to be applied: one read before it
        // is older than the sighting it renewed, and must not take the day back (Sol, round 28).
        double renewed = grown + 1;
        loaded = (0, false);
        bool renewedNow = Refresh(renewed);
        loaded = (0, true);
        c.True(renewedNow && seen.TryGet(key, 0, "cherry:flowering", out var fresh) && fresh.Day == renewed,
            "late capture: the loaded refresh renews the sighting");
        c.False(LodSightings.Note(seen, key, 0, section, renewed - 0.9, foliage, LodFruitSeason.StepDays, null,
                now: renewed + 0.01),
            "a capture read before the refresh, applied after it, stamps nothing");
        c.True(seen.TryGet(key, 0, "cherry:flowering", out var lateKept) && lateKept.Day == renewed,
            "and the sighting keeps the refresh's day");
        c.True(LodSightings.Note(seen, key, 0, section, renewed - 0.9, foliage, LodFruitSeason.StepDays, null,
                    now: renewed - 0.85)
                && seen.TryGet(key, 0, "cherry:flowering", out var rewound) && rewound.Day == renewed - 0.9,
            "while the same capture with the calendar itself turned back is stamped");

        // A late capture that keeps the crown and adds another of the same look: the kept crown
        // must keep the refresh's day, and what is saved is that day (Sol, round 29).
        loaded = (0, false);
        Refresh(renewed + 1);
        loaded = (0, true);
        section.SetColumn(LodSection.ColumnIndex(7, 5), new[] { LodSection.PackRun(bloom, 113, 105), LodSection.PackRun(rock, 100, 0) });
        double savedDay = double.NaN;
        c.True(LodSightings.Note(seen, key, 0, section, renewed + 0.2, foliage, LodFruitSeason.StepDays,
                    (_, _, _, d, _) => savedDay = d, now: renewed + 1.01)
                && seen.TryGet(key, 0, "cherry:flowering", out var widened) && widened.Day == renewed + 1
                && widened.Runs.AsSpan().SequenceEqual(LodSeenDays.RunsOf(section, 0, bloom)),
            "a late capture adding a crown takes its runs and keeps the later day");
        c.Eq(renewed + 1, savedDay, "and saves the day it kept");

        // A capture queued before the clock was turned back is dated no later than the calendar.
        c.True(LodSightings.Note(seen, key, 0, section, renewed + 100, foliage, LodFruitSeason.StepDays, null,
                    now: 10.01)
                && seen.TryGet(key, 0, "cherry:flowering", out var future) && future.Day == 10.01,
            "a capture from before the clock went back is dated today, not in the future");

        // The clock turned back while the column stays loaded: the refresh brings the sighting back
        // with it, or it would sit in the future and hold its look past its hold (Sol, round 30).
        c.True(LodSightings.Note(seen, key, 0, section, renewed + 5, foliage, LodFruitSeason.StepDays, null, now: renewed + 5),
            "rewind: seen on a later day");
        loaded = (0, false);
        bool rewoundRefresh = Refresh(renewed - 5);
        loaded = (0, true);
        c.True(rewoundRefresh && seen.TryGet(key, 0, "cherry:flowering", out var afterRewind) && afterRewind.Day == renewed - 5,
            "a loaded refresh after the clock went back renews the sighting to today");
    }

    /// <summary>
    /// Seen bare on a warm day: the replay, taking it as chilled, would have it in blossom at the
    /// next step, perhaps before its real tree. The hold keeps it bare until a day has passed.
    /// </summary>
    static void WarmBare(Check c, LodFruitSeason.Traits cherry, Func<int, float> cold, double bareDay)
    {
        var seen = new LodSeenDays();
        long twigKey = LodWorld.SectionKey(0, 16, 12);
        var view = new LodFruitSeasonView(
            (int x, int z, out byte t, out byte r) => { t = 100; r = 100; return true; },
            (x, y, z, t, r, day) => cold(day),
            species => species == "cherry" ? cherry : null,
            (blockId, variant) => new LodPaletteEntry
            {
                BlockId = blockId, Variant = variant, Flags = LodBlockPolicy.VariantFlags(RockFlags, variant),
            },
            id => id == Foliage, k => k == twigKey, _ => { }, seen.Of);
        double warm = -1;
        for (int d = (int)bareDay; d < bareDay + DaysPerYear && warm < 0; d++)
            if (cold(d) >= 16f && cold(d + 1) >= 16f) warm = d + 0.05;
        c.True(warm > 0, $"warm bare: the cold climate has a warm day ({warm:F2})");
        var twigSection = new LodSection();
        int ground = twigSection.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags);
        int twigs = twigSection.FindOrAddPaletteEntry(Foliage, 0x303030, LodBlockPolicy.VariantFlags(RockFlags, "twigs:n:cherry"),
            variant: "twigs:n:cherry");
        twigSection.SetColumn(0, new[] { LodSection.PackRun(twigs, 112, 104), LodSection.PackRun(ground, 100, 0) });
        LodSightings.Note(seen, twigKey, 0, twigSection, warm, id => id == Foliage, 0, null);
        string? Twigs() =>
            Show(view.ResolverFor(twigKey, twigSection, 1), twigSection, twigs) is LodPaletteEntry e
                ? e.Variant : "twigs:n:cherry";
        bool bare = true;
        for (int step = 0; step < 6; step++)
        {
            view.SetCalendar(warm + step * LodFruitSeasonView.SeenHoldDays / 6.0, DaysPerYear, 24f, null);
            Twigs();
            view.Work(1000);
            bare &= Twigs() == "twigs:n:cherry";
        }
        c.True(bare, "a tree seen bare on a warm day stays bare through the hold");
        view.SetCalendar(warm + LodFruitSeasonView.SeenHoldDays + 0.05, DaysPerYear, 24f, null);
        Twigs();
        view.Work(1000);
        c.Eq("cherry:flowering", Twigs(), "and blossoms once it is over, as a chilled tree does on a warm day");
    }

    /// <summary>
    /// A capture of trees already cached, through the pipeline's own apply step: ReplaceColumns drops
    /// every column it finds unchanged, and dev.42 read the columns a capture saw after it, so such
    /// a capture reported none and no tree was ever seen (owner's report, 2026-12-05; Sol, round 29).
    /// </summary>
    static void UnchangedRecapture(Check c)
    {
        const int Rock = 1, Crown = 2;
        var pipeline = new LodPipeline(FruitTreeStateWatchChecks.FakeApi.Create(Vintagestory.API.Common.EnumAppSide.Client),
            new CaptureLogger(), (_, _, _, _) => (0, 0));
        int calls = 0, observed = 0;
        var reported = new List<(int, string)>();
        pipeline.CaptureObserved = (_, _, _, _, looks, captured) =>
        {
            calls++;
            observed = captured.Count(read => read);
            reported.Clear();
            reported.AddRange(looks);
        };
        long key = LodWorld.SectionKey(0, 0, 0);
        int crownColumn = LodSection.ColumnIndex(5, 5);
        CaptureResult Capture()
        {
            var batch = new ulong[]?[LodSection.GridSize * LodSection.GridSize];
            for (int z = 0; z < 32; z++)
                for (int x = 0; x < 32; x++)
                    batch[LodSection.ColumnIndex(x, z)] = new[] { LodSection.PackRun(Rock, 100, 0) };
            batch[crownColumn] = new[] { LodSection.PackRun(Crown, 113, 105), LodSection.PackRun(Rock, 100, 0) };
            return new CaptureResult
            {
                SectionKey = key,
                Cx = 0,
                Cz = 0,
                SnowStateObserved = true,
                ObservedDay = 5,
                RunsByColumn = batch,
                RunVariants = new Dictionary<int, string> { [LodChiselStandIn.RunKey(crownColumn, 113)] = "cherry:flowering" },
            };
        }
        MethodInfo apply = typeof(LodPipeline).GetMethod("ApplyOneCaptureResult", BindingFlags.NonPublic | BindingFlags.Instance)!;
        apply.Invoke(pipeline, new object[] { Capture() });
        c.True(calls == 1 && observed == 32 * 32, "unchanged recapture: a first capture reports its whole chunk column");
        long revision = pipeline.World.ContentRevision(key);
        apply.Invoke(pipeline, new object[] { Capture() });
        c.Eq(revision, pipeline.World.ContentRevision(key), "unchanged recapture: the same capture again changes no terrain");
        c.True(calls == 2 && observed == 32 * 32,
            "but still reports every column it read, so its trees are seen (dev.42 reported none)");
        c.True(reported.Contains((Crown, "cherry:flowering")), "and the crown it read");
    }

    /// <summary>
    /// Where sightings come from and go (0.5.4-dev.42), read from the source as there is no harness
    /// for the whole pipeline: only a capture of loaded chunks is a sighting, with the day its
    /// chunks were read and its chunk column; the client stamps them, refreshes loaded columns once
    /// a step, saves them, and loads the record before the first meshing of a world.
    /// </summary>
    static void SightingWiring(Check c)
    {
        string Source(params string[] parts) => File.ReadAllText(Path.Combine(
            new[] { GameAssemblies.RepoRoot, "VintageHorizons", "src" }.Concat(parts).ToArray()));
        string pipeline = Source("Lod", "LodPipeline.cs");
        int observedJob = pipeline.IndexOf("SnowStateObserved = true,", StringComparison.Ordinal);
        c.True(observedJob > 0 && pipeline.IndexOf("ObservedDay = api.World.Calendar?.TotalDays ?? double.NaN,", observedJob,
                StringComparison.Ordinal) is int day && day > observedJob && day - observedJob < 200
                && pipeline.Split("ObservedDay =").Length == 2,
            "sighting wiring: only the capture of loaded chunks carries the day it was read");
        c.True(pipeline.Contains("if (result.SnowStateObserved) observedLooks.Add((blockId, variant));", StringComparison.Ordinal)
                && pipeline.Contains("try { CaptureObserved?.Invoke(result.SectionKey, result.Cx, result.Cz, result.ObservedDay, observedLooks, observedColumns); }",
                    StringComparison.Ordinal)
                && pipeline.Contains("for (int col = 0; col < observedColumns.Length; col++) observedColumns[col] = batch[col] != null;", StringComparison.Ordinal),
            "and only such a capture reports its looks, with its chunk column");
        // ReplaceColumns empties the slot of a column it finds unchanged, so the columns read must
        // be taken before it: read after it, a capture of trees already cached never stamped one
        // (dev.42, owner's report 2026-12-05).
        int fill = pipeline.IndexOf("observedColumns[col] = batch[col] != null;", StringComparison.Ordinal);
        int replace = pipeline.IndexOf("int touchedEdges = section.ReplaceColumns(batch, out bool contentChanged);", StringComparison.Ordinal);
        c.True(fill > 0 && replace > fill && replace - fill < 800
                && pipeline.Split("observedColumns[col] = batch[col] != null;").Length == 2,
            "the columns a capture read are taken before ReplaceColumns drops the unchanged ones");
        var again = new LodSection();
        var first = new ulong[]?[LodSection.GridSize * LodSection.GridSize];
        first[5] = new[] { LodSection.PackRun(0, 10, 1) };
        again.ReplaceColumns(first, out _);
        var second = new ulong[]?[LodSection.GridSize * LodSection.GridSize];
        second[5] = new[] { LodSection.PackRun(0, 10, 1) };
        again.ReplaceColumns(second, out bool changedAgain);
        c.True(!changedAgain && second[5] == null,
            "(ReplaceColumns does drop a column read again unchanged, which is why the order matters)");
        string mod = Source("VintageHorizonsModSystem.cs");
        c.True(mod.Contains("pipeline.CaptureObserved = NoteSighting;", StringComparison.Ordinal)
                && mod.Contains("LodSightings.Note(seenDays, key, quadrant, section, day,", StringComparison.Ordinal)
                && mod.Contains("IsFruitFoliageId, LodFruitSeason.StepDays, SaveSighting, column => captured[column],", StringComparison.Ordinal)
                && mod.Contains("capi?.World.Calendar?.TotalDays ?? double.NaN", StringComparison.Ordinal)
                && mod.Contains("int quadrant = LodSeenDays.QuadrantOf(chunkX, chunkZ);", StringComparison.Ordinal)
                && mod.Contains("pipeline.StorageThread?.SaveSeenDay(key, quadrant, look, day, runs);", StringComparison.Ordinal),
            "the client stamps a capture's crowns in its own column, once per step, and saves them");
        c.True(mod.Contains("(cx, cz) => blocks.GetMapChunk(cx, cz) != null,", StringComparison.Ordinal)
                && mod.Contains("        ReportFillIn();\n        RefreshSightings();", StringComparison.Ordinal)
                    | mod.Contains("        ReportFillIn();\r\n        RefreshSightings();", StringComparison.Ordinal),
            "and every game tick checks whether a step has passed, to see loaded columns again");
        c.True(mod.Contains("urgent: seenDays.HasFruitSighting(key, LodSeenDays.QuadrantOf(chunkCoord.X, chunkCoord.Z)));", StringComparison.Ordinal),
            "a changed chunk column with a seen fruit tree is captured ahead of the rest (and whole-column snow sightings do not promote non-fruit chunks)");
        c.True(pipeline.Contains("ForeignContentChanged?.Invoke(result.Key, held);", StringComparison.Ordinal)
                && pipeline.Contains("ForeignContentChanged?.Invoke(result.Key, section);", StringComparison.Ordinal)
                && mod.Contains("if (LodSightings.Validate(seenDays, key, section, IsFruitFoliageId, SaveSighting))", StringComparison.Ordinal),
            "a copy from elsewhere that changes or becomes a section checks its sightings");
        int open = mod.IndexOf("pipeline.Open(\"ModData/dodenslandscapes\");", StringComparison.Ordinal);
        int load = mod.IndexOf("seenDays.Load(pipeline.LoadSeenDays());", StringComparison.Ordinal);
        c.True(open > 0 && load > open && load - open < 1500, "the record is loaded as the world's cache opens");
        string thread = Source("Storage", "LodStorageThread.cs");
        int shutdown = thread.IndexOf("// Shutting down: never drop queued work", StringComparison.Ordinal);
        c.True(shutdown > 0 && thread.IndexOf("WriteSeenDays();", shutdown, StringComparison.Ordinal) > shutdown,
            "sightings still queued are written when the world closes");

        c.True(LodFruitSeasonView.IsLivingCrown("cherry:flowering") && LodFruitSeasonView.IsLivingCrown("twigs:e:cherry")
                && LodFruitSeasonView.IsLivingCrown("cherry:bare"),
            "a leafy, blooming or bare living crown is a sighting");
        c.False(LodFruitSeasonView.IsLivingCrown("cherry:dead") || LodFruitSeasonView.IsLivingCrown("twigs:e")
                || LodFruitSeasonView.IsLivingCrown("cherry:plain:y") || LodFruitSeasonView.IsLivingCrown("wet:game:water")
                || LodFruitSeasonView.IsLivingCrown(null),
            "a dead crown, old twigs, wood and anything else are not");
        c.True(LodSeenDays.QuadrantOf(24, 24) == 0 && LodSeenDays.QuadrantOf(25, 24) == 1 && LodSeenDays.QuadrantOf(24, 25) == 2
                && LodSeenDays.QuadrantOfColumn(LodSection.ColumnIndex(40, 5)) == 1
                && LodSeenDays.QuadrantOfColumn(LodSection.ColumnIndex(5, 40)) == 2
                && LodSeenDays.QuadrantOfColumn(LodSection.ColumnIndex(63, 63)) == 3,
            "a chunk column's quadrant and a column's agree");
    }

    /// <summary>
    /// The capture queue (LodColumnQueue, 0.5.4-dev.42): a column with a seen fruit tree that
    /// changes goes ahead of the backlog, and a column queued both ways is captured once, at the
    /// earlier place.
    /// </summary>
    static void ColumnQueue(Check c)
    {
        var queue = new LodColumnQueue();
        for (long k = 1; k <= 5; k++) queue.Add(k, false);
        queue.Add(9, true);
        queue.Add(3, true);
        var order = new List<long>();
        while (queue.TryTake(out long k)) order.Add(k);
        c.Eq("9,3,1,2,4,5", string.Join(",", order), "column queue: urgent columns first, each captured once");
        c.Eq(0, queue.Count, "and none left");
        queue.Add(7, false);
        queue.Add(7, false);
        c.True(queue.Contains(7) && queue.Count == 1, "a column queued twice waits once");
        queue.Clear();
        c.False(queue.TryTake(out _), "a cleared queue holds nothing");

        // Repeated urgent notices for one column (Sol, round 22): one live entry, not thousands.
        queue.Add(42, false);
        for (int i = 0; i < 16384; i++) queue.Add(42, true);
        c.True(queue.Count == 1 && queue.Entries == 1, $"a column noticed urgent again and again is held once ({queue.Entries})");
        queue.Clear();

        // Taken, then queued again: an entry left from before must not pull it ahead of earlier work.
        queue.Add(1, false);
        queue.Add(2, false);
        queue.Add(1, true);
        c.True(queue.TryTake(out long promoted) && promoted == 1, "a promoted column goes first");
        queue.Add(1, false);
        order.Clear();
        while (queue.TryTake(out long k)) order.Add(k);
        c.Eq("2,1", string.Join(",", order), "and queued again it waits behind what was already waiting");

        // Promoted and taken again and again while another column waits (Sol, round 23).
        queue.Add(5, false);
        for (int i = 0; i < 16384; i++)
        {
            queue.Add(6, false);
            queue.Add(6, true);
            queue.TryTake(out _);
        }
        c.True(queue.Count == 1 && queue.Entries == 1 && queue.Contains(5),
            $"promotions across takes leave nothing behind ({queue.Entries} held for {queue.Count} waiting)");
    }

    /// <summary>
    /// A capture forgets what its column no longer holds (Sol, round 22): blossom seen, then ripe
    /// fruit seen where it was, then a server copy with blossom at the same place again. The old
    /// blossom sighting is gone, so no refresh renews it and the blossom takes the estimate. A
    /// capture that finds no crown at all forgets them all.
    /// </summary>
    static void Superseded(Check c)
    {
        var seen = new LodSeenDays();
        long key = LodWorld.SectionKey(0, 30, 30);
        Func<int, bool> foliage = id => id == Foliage;
        var section = new LodSection();
        int rock = section.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags);
        int bloom = section.FindOrAddPaletteEntry(Foliage, 0xF0C0D0, RockFlags, variant: "cherry:flowering");
        int ripe = section.FindOrAddPaletteEntry(Foliage, 0xC02020, RockFlags, variant: "cherry:ripe");
        void Crown(int pid) => section.SetColumn(LodSection.ColumnIndex(3, 3),
            new[] { LodSection.PackRun(pid, 112, 104), LodSection.PackRun(rock, 100, 0) });
        var saved = new List<(string Look, double Day)>();
        Action<long, int, string, double, ulong[]> save = (_, _, look, day, _) => saved.Add((look, day));

        Crown(bloom);
        LodSightings.Note(seen, key, 0, section, 10, foliage, 1.0 / 3.0, save);
        Crown(ripe);
        LodSightings.Note(seen, key, 0, section, 20, foliage, 1.0 / 3.0, save);
        c.False(seen.TryGet(key, 0, "cherry:flowering", out _), "superseded: a capture forgets the look its column no longer holds");
        c.True(saved.Any(r => r.Look == "cherry:flowering" && double.IsNaN(r.Day)), "and the cache forgets it too");
        Crown(bloom);   // a server copy brings the blossom back at the same place
        LodSightings.Refresh(seen, k => k == key ? section : null, (_, _) => true, 21, foliage, save);
        c.False(seen.TryGet(key, 0, "cherry:flowering", out _),
            "so the imported blossom is never taken as seen, however loaded the column");
        c.True(seen.TryGet(key, 0, "cherry:ripe", out var kept) && kept.Day == 20, "and the ripe sighting is not renewed over it");

        // Two server copies, no capture between (Sol, round 23): blossom seen, a copy makes it
        // ripe, another brings the blossom back where it was. The first copy forgets the blossom,
        // so the second cannot revive it.
        long other = LodWorld.SectionKey(0, 31, 30);
        Crown(bloom);
        LodSightings.Note(seen, other, 0, section, 10, foliage, 1.0 / 3.0, save);
        Crown(ripe);
        saved.Clear();
        c.True(LodSightings.Validate(seen, other, section, foliage, save), "a server copy that changes a seen crown forgets its sighting");
        c.True(saved.Any(r => r.Look == "cherry:flowering" && double.IsNaN(r.Day)), "and the cache forgets it too");
        Crown(bloom);
        c.False(LodSightings.Validate(seen, other, section, foliage, save), "a second copy with the old runs finds nothing to forget");
        LodSightings.Refresh(seen, k => k == other ? section : null, (_, _) => true, 21, foliage, save);
        c.False(seen.TryGet(key: other, 0, "cherry:flowering", out _), "and no loaded refresh revives the old sighting");
        Crown(bloom);
        LodSightings.Note(seen, other, 0, section, 30, foliage, 1.0 / 3.0, save);
        c.False(LodSightings.Validate(seen, other, section, foliage, save), "a copy that leaves a seen crown as it was keeps its sighting");

        section.SetColumn(LodSection.ColumnIndex(3, 3), new[] { LodSection.PackRun(rock, 100, 0) });
        c.True(LodSightings.Note(seen, key, 0, section, 25, foliage, 1.0 / 3.0, save),
            "a capture that finds no crown changes the record");
        c.False(seen.HasColumn(key, 0), "and forgets every sighting in its column");
        seen.Stamp(key, 0, LodSeenDays.WholeColumn, 25, Array.Empty<ulong>());
        LodSightings.Note(seen, key, 0, section, 26, foliage, 1.0 / 3.0, save);
        c.True(seen.TryGet(key, 0, LodSeenDays.WholeColumn, out _), "a whole-column sighting is left for its own caller");
    }

    /// <summary>
    /// Per tree within a chunk column (Sol, round 24): two cherries seen in blossom side by side; a
    /// server copy turns one ripe and leaves the other's runs alone, and brings in a third blossom
    /// elsewhere in the column. With the calendar stopped in the hold on a winter day, the one left
    /// alone still shows its blossom; the changed one and the newcomer were never seen and take the
    /// estimate.
    /// </summary>
    static void PerTree(Check c, LodFruitSeason.Traits cherry, Func<int, float> cold, double bareDay)
    {
        var seen = new LodSeenDays();
        long key = LodWorld.SectionKey(0, 40, 40);
        Func<int, bool> foliage = id => id == Foliage;
        var view = new LodFruitSeasonView(
            (int x, int z, out byte t, out byte r) => { t = 100; r = 100; return true; },
            (x, y, z, t, r, day) => cold(day),
            species => species == "cherry" ? cherry : null,
            (blockId, variant) => new LodPaletteEntry
            {
                BlockId = blockId, Variant = variant, Flags = LodBlockPolicy.VariantFlags(RockFlags, variant),
            },
            id => id == Foliage, k => k == key, _ => { }, seen.Of);
        var section = new LodSection();
        int rock = section.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags);
        int bloom = section.FindOrAddPaletteEntry(Foliage, 0xF0C0D0, RockFlags, variant: "cherry:flowering");
        int ripe = section.FindOrAddPaletteEntry(Foliage, 0xC02020, RockFlags, variant: "cherry:ripe");
        int left = LodSection.ColumnIndex(4, 4), changed = LodSection.ColumnIndex(10, 4), newcomer = LodSection.ColumnIndex(20, 20);
        void Crown(int column, int pid) => section.SetColumn(column,
            new[] { LodSection.PackRun(pid, 112, 104), LodSection.PackRun(rock, 100, 0) });
        Crown(left, bloom);
        Crown(changed, bloom);
        LodSightings.Note(seen, key, 0, section, bareDay, foliage, 1.0 / 3.0, null);

        Crown(changed, ripe);     // the server copy
        Crown(newcomer, bloom);
        c.True(LodSightings.Validate(seen, key, section, foliage, null), "per tree: a server copy that changes one crown changes the record");
        c.True(seen.TryGet(key, 0, "cherry:flowering", out var kept) && kept.Day == bareDay
                && kept.Runs.Length == 1 && kept.Holds(left, RunOf(section, bloom, left)),
            "the crown it left alone keeps its sighting and its day, alone");
        c.False(kept.Holds(newcomer, RunOf(section, bloom, newcomer)), "the newcomer of the same look is not in it");
        LodSightings.Refresh(seen, k => k == key ? section : null, (_, _) => true, bareDay + 0.5, foliage, null);
        c.True(seen.TryGet(key, 0, "cherry:flowering", out var renewed) && renewed.Runs.Length == 1,
            "and a loaded refresh renews only that crown, never the newcomer");

        view.SetCalendar(bareDay + 0.5, DaysPerYear, 24f, null);
        Show(view.ResolverFor(key, section, 2), section, bloom, left);
        view.Work(1000);
        ISeasonalLooks? looks = view.ResolverFor(key, section, 2);
        c.True(Show(looks, section, bloom, left) == null, "in the hold, the crown left alone shows its blossom");
        c.Eq("twigs:u:cherry", Show(looks, section, bloom, newcomer)?.Variant, "the newcomer takes the winter estimate");
        c.Eq("twigs:u:cherry", Show(looks, section, ripe, changed)?.Variant, "and so does the crown the copy changed");

        var snapshot = SectionSnapshot.Of(section, seasonal: looks);
        int leftPid = LodSection.RunPaletteId(snapshot.Runs[snapshot.ColumnStart[left]]);
        int newPid = LodSection.RunPaletteId(snapshot.Runs[snapshot.ColumnStart[newcomer]]);
        c.True(leftPid != newPid && (snapshot.PaletteFlags[leftPid] & LodPaletteEntry.FlagThin) == 0
                && (snapshot.PaletteFlags[newPid] & LodPaletteEntry.FlagThin) != 0,
            "the drawing copy keeps the two blossoms of one column apart");
    }

    /// <summary>
    /// A capture that could not read every column (Sol, round 25): it changes no sighting in the
    /// columns it did not read, and stamps nothing new; only one that read the whole column does.
    /// Two foliage blocks showing one look are one look: an unrelated edit keeps both sighted.
    /// </summary>
    static void PartialAndShared(Check c)
    {
        var seen = new LodSeenDays();
        long key = LodWorld.SectionKey(0, 50, 50);
        const int Foliage2 = 22;
        Func<int, bool> foliage = id => id == Foliage || id == Foliage2;
        var section = new LodSection();
        int rock = section.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags);
        int ripe = section.FindOrAddPaletteEntry(Foliage, 0xC02020, RockFlags, variant: "cherry:ripe");
        int bloom = section.FindOrAddPaletteEntry(Foliage, 0xF0C0D0, RockFlags, variant: "cherry:flowering");
        int a = LodSection.ColumnIndex(2, 2), b = LodSection.ColumnIndex(9, 9), unread = LodSection.ColumnIndex(30, 30);
        void Put(int column, int pid) => section.SetColumn(column,
            new[] { LodSection.PackRun(pid, 112, 104), LodSection.PackRun(rock, 100, 0) });
        Put(a, ripe);
        c.True(LodSightings.Note(seen, key, 0, section, 10, foliage, 1.0 / 3.0, null), "partial: a whole capture stamps");

        // A server copy brings a blossom into column b; then a capture reads every column but a and b.
        Put(b, bloom);
        Func<int, bool> allBut = column => column != a && column != b && column != unread;
        c.False(LodSightings.Note(seen, key, 0, section, 20, foliage, 1.0 / 3.0, null, allBut),
            "a capture that did not read the crowns' columns changes nothing");
        c.True(seen.TryGet(key, 0, "cherry:ripe", out var ripeHeld) && ripeHeld.Day == 10, "the ripe crown it did not read keeps its sighting");
        c.False(seen.TryGet(key, 0, "cherry:flowering", out _), "and the blossom it did not read is not taken as seen");

        // Whatever stands in a column it did not read, the capture leaves that column's sighting be:
        // only what it read is its evidence.
        Put(a, rock);
        c.False(LodSightings.Note(seen, key, 0, section, 20.5, foliage, 1.0 / 3.0, null, allBut),
            "a capture changes no sighting in a column it did not read, whatever stands there now");
        c.True(seen.TryGet(key, 0, "cherry:ripe", out _), "so the ripe crown's sighting stays for a capture that reads it");

        // A partial capture that did read column a, where the ripe crown is gone.
        Put(a, rock);
        Func<int, bool> allButUnread = column => column != unread;
        c.True(LodSightings.Note(seen, key, 0, section, 21, foliage, 1.0 / 3.0, null, allButUnread),
            "a partial capture that read a crown's column sees it gone");
        c.False(seen.TryGet(key, 0, "cherry:ripe", out _), "and forgets it");
        c.False(seen.TryGet(key, 0, "cherry:flowering", out _), "while stamping nothing new");
        c.True(LodSightings.Complete(0, null) && !LodSightings.Complete(0, allButUnread) && LodSightings.Complete(1, allButUnread),
            "a capture is complete for a quadrant only where it read every column of it");

        // Two foliage block definitions with one look.
        int other = section.FindOrAddPaletteEntry(Foliage2, 0xF0C0D0, RockFlags, variant: "cherry:flowering");
        Put(a, other);
        c.True(LodSightings.Note(seen, key, 0, section, 30, foliage, 1.0 / 3.0, null), "shared: a whole capture stamps");
        c.True(seen.TryGet(key, 0, "cherry:flowering", out var both) && both.Runs.Length == 2,
            "one look on two foliage blocks is one sighting of both crowns");
        section.SetColumn(LodSection.ColumnIndex(12, 2), new[] { LodSection.PackRun(rock, 101, 0) });
        c.False(LodSightings.Validate(seen, key, section, foliage, null), "an unrelated edit from elsewhere changes nothing");
        c.True(seen.TryGet(key, 0, "cherry:flowering", out var still) && still.Runs.Length == 2, "and both stay seen");

        // Axis-less fruit wood carries a plain crown's very variant (Sol, round 26): in either
        // palette order, both plain crowns on two foliage blocks are stamped, and the wood is not.
        foreach (bool woodFirst in new[] { true, false })
        {
            var order = new LodSeenDays();
            var mixed = new LodSection();
            int ground = mixed.FindOrAddPaletteEntry(Rock, 0x808080, RockFlags);
            int wood = -1, plainA, plainB;
            if (woodFirst) wood = mixed.FindOrAddPaletteEntry(Wood, 0x402010, RockFlags, variant: "cherry:plain");
            plainA = mixed.FindOrAddPaletteEntry(Foliage, 0x206020, RockFlags, variant: "cherry:plain");
            plainB = mixed.FindOrAddPaletteEntry(Foliage2, 0x206020, RockFlags, variant: "cherry:plain");
            if (!woodFirst) wood = mixed.FindOrAddPaletteEntry(Wood, 0x402010, RockFlags, variant: "cherry:plain");
            mixed.SetColumn(LodSection.ColumnIndex(1, 1), new[] { LodSection.PackRun(wood, 104, 100), LodSection.PackRun(ground, 100, 0) });
            mixed.SetColumn(LodSection.ColumnIndex(2, 1), new[] { LodSection.PackRun(plainA, 112, 104), LodSection.PackRun(ground, 100, 0) });
            mixed.SetColumn(LodSection.ColumnIndex(3, 1), new[] { LodSection.PackRun(plainB, 112, 104), LodSection.PackRun(ground, 100, 0) });
            LodSightings.Note(order, key, 0, mixed, 40, foliage, 1.0 / 3.0, null);
            c.True(order.TryGet(key, 0, "cherry:plain", out var plain) && plain.Runs.Length == 2
                    && plain.Holds(LodSection.ColumnIndex(2, 1), RunOf(mixed, plainA, LodSection.ColumnIndex(2, 1)))
                    && plain.Holds(LodSection.ColumnIndex(3, 1), RunOf(mixed, plainB, LodSection.ColumnIndex(3, 1)))
                    && !plain.Holds(LodSection.ColumnIndex(1, 1), RunOf(mixed, wood, LodSection.ColumnIndex(1, 1))),
                $"plain crowns are stamped and the wood beside them is not, wood {(woodFirst ? "first" : "last")} in the palette");
        }
    }

    /// <summary>
    /// What an entry of a section is drawn as at a column, through the season's looks, as the
    /// snapshot asks: the slot of its run there, then the look for that slot. Null to keep it.
    /// The first column it stands in when none is named.
    /// </summary>
    static LodPaletteEntry? Show(ISeasonalLooks? looks, LodSection s, int pid, int column = -1)
    {
        if (looks == null) return null;
        if (column < 0) column = FirstColumnOf(s, pid);
        ulong run = RunOf(s, pid, column);
        return looks.Resolve(s.Palette[pid], looks.SlotOf(s.Palette[pid], column, run));
    }

    static int FirstColumnOf(LodSection s, int pid)
    {
        for (int column = 0; column < LodSection.GridSize * LodSection.GridSize; column++)
            foreach (ulong run in s.ColumnRuns(column))
                if (LodSection.RunPaletteId(run) == pid) return column;
        throw new InvalidOperationException($"palette entry {pid} stands nowhere");
    }

    static byte FlagsAt(LodFruitSeasonView view, long key, LodSection s, int pid, int column) =>
        view.FlagsOf(key, s, 1, pid, column, RunOf(s, pid, column));

    static ulong RunOf(LodSection s, int pid, int column)
    {
        foreach (ulong run in s.ColumnRuns(column))
            if (LodSection.RunPaletteId(run) == pid) return run;
        throw new InvalidOperationException($"palette entry {pid} does not stand in column {column}");
    }

    static LodSection OldTwigs()
    {
        var s = new LodSection();
        int pid = s.FindOrAddPaletteEntry(Foliage, 0x303030, LodBlockPolicy.VariantFlags(RockFlags, "twigs:u"), variant: "twigs:u");
        s.SetColumn(0, new[] { LodSection.PackRun(pid, 112, 104) });
        return s;
    }
}
