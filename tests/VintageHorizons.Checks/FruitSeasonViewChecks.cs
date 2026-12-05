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
            view.ResolverFor(key, section, revision) is { } resolve ? resolve(section.Palette[pid]) : null;

        // Unknown climate (1a): what was seen stays, and nothing is asked of the game.
        view.SetCalendar(bareDay, DaysPerYear, 24f, null);
        c.True(view.ResolverFor(key, section, 1) == null, "where the climate is not known nothing is swapped");
        view.Work(1000);
        c.Eq(0, temperatureAsks, "and the game is asked for no temperature there");
        c.Eq(section.Palette[plain].Flags, view.FlagsOf(key, section, 1, plain), "the fog reads the captured crown");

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
        c.Eq((byte)(LodPaletteEntry.FlagThin | LodPaletteEntry.FlagCrossed), view.FlagsOf(key, section, 1, plain),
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
            view.ResolverFor(key, section, 1) is { } resolve ? resolve(section.Palette[pid]) : null;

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
        c.True(view.ResolverFor(a, treeA, 4)?.Invoke(treeA.Palette[1]) == null, "and shows what was captured");
        c.True(view.ResolverFor(b, treeB, 1)?.Invoke(treeB.Palette[1]) is { Variant: "twigs:u:cherry" },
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
        c.True(view.ResolverFor(key, Crowns(104, 120), 1) is { } shown
                && shown(Crowns(104, 120).Palette[1]) is { Variant: "twigs:u:cherry" },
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

    static LodSection OldTwigs()
    {
        var s = new LodSection();
        int pid = s.FindOrAddPaletteEntry(Foliage, 0x303030, LodBlockPolicy.VariantFlags(RockFlags, "twigs:u"), variant: "twigs:u");
        s.SetColumn(0, new[] { LodSection.PackRun(pid, 112, 104) });
        return s;
    }
}
