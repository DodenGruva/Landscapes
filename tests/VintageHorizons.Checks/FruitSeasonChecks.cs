using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using Func = System.Func<int, float>;

namespace VintageHorizons.Checks;

/// <summary>
/// The season replay for distant fruit trees (LodFruitSeason, 0.5.4-dev.40) against the game's
/// own root: the installed game's <c>FruitTreeRootBH.onRootTick</c> runs on a stand-in world that
/// answers the calendar and the temperature, beside the replay given the same traits and the same
/// days, and the two must agree on every day of the year. Then what that means for a tree: bare
/// through a cold winter and in blossom after it, never bare where it does not freeze, and an
/// evergreen in bloom near its time of year.
/// </summary>
public static class FruitSeasonChecks
{
    const int DaysPerYear = 108;   // the game's default: twelve months of nine days
    const float HoursPerDay = 24f;

    public static void Run(Check c)
    {
        var cherry = new LodFruitSeason.Traits(false, -3f, 250f, 5f, 4.5f, 11f, 9f, 0f);
        var mango = new LodFruitSeason.Traits(true, 0f, 0f, 0f, 4.5f, 50f, 10f, 0.2f);

        // A year's noon temperatures: coldest at the turn of the year, warmest half a year on, with
        // a day's weather of up to 6 degrees either way, so every threshold is crossed closely.
        Func Climate(float mean, float swing) =>
            day => mean - swing * MathF.Cos(2f * MathF.PI * (day % DaysPerYear) / DaysPerYear)
                + (GameMath.MurmurHash3Mod(day, 7, 11, 1201) - 600) / 100f;

        Func cold = Climate(5f, 20f), mild = Climate(14f, 10f), tropical = Climate(24f, 5f);

        AgreesWithTheGame(c, "a cherry through cold winters", cherry, cold);
        AgreesWithTheGame(c, "a cherry where it never freezes", cherry, mild);
        AgreesWithTheGame(c, "a mango in the tropics", mango, tropical);

        var cherryYear = Year(cherry, cold);
        c.True(cherryYear.Take(DaysPerYear / 6).Count(s => s == EnumFoliageState.DormantNoLeaves) > DaysPerYear / 12,
            "a cherry in a cold place stands bare through midwinter");
        c.True(cherryYear.Contains(EnumFoliageState.Flowering) && cherryYear.Contains(EnumFoliageState.Ripe),
            "and blossoms and ripens in the warm part of the year");
        int firstBloom = cherryYear.IndexOf(EnumFoliageState.Flowering);
        int lastBare = cherryYear.LastIndexOf(EnumFoliageState.DormantNoLeaves);
        c.True(firstBloom > 0 && firstBloom < DaysPerYear / 2 && cherryYear.Take(firstBloom).Contains(EnumFoliageState.DormantNoLeaves),
            $"its blossom follows the winter (bare until day {cherryYear.IndexOf(EnumFoliageState.Plain)}, "
            + $"bloom from day {firstBloom}, bare again from day {lastBare})");

        var mildYear = Year(cherry, mild);
        c.False(mildYear.Contains(EnumFoliageState.DormantNoLeaves), "where it never freezes a cherry is never bare");

        var mangoYear = Year(mango, tropical);
        c.False(mangoYear.Contains(EnumFoliageState.DormantNoLeaves), "an evergreen is never bare");
        int bloom = mangoYear.IndexOf(EnumFoliageState.Flowering);
        c.True(bloom >= 0 && Math.Abs(bloom / (double)DaysPerYear - 0.2) <= 0.125 + 1.0 / DaysPerYear,
            $"and blossoms near its time of year (day {bloom} of {DaysPerYear})");

        // Carried on from what was seen (0.5.4-dev.42): the game's root started in the seen state on
        // the seen day, against the replay given the same, for every look and through the year.
        foreach (EnumFoliageState look in new[] { EnumFoliageState.DormantNoLeaves, EnumFoliageState.Plain,
                     EnumFoliageState.Flowering, EnumFoliageState.Fruiting, EnumFoliageState.Ripe })
        {
            for (int month = 0; month < 12; month++)
            {
                double seenDay = 2 * DaysPerYear + month * 9 + 1.0 / 3.0;
                SeededAgreesWithTheGame(c, $"a cherry seen {look} in month {month + 1}", cherry, cold, look, seenDay);
            }
        }
        SeededAgreesWithTheGame(c, "a mango seen in flower", mango, tropical, EnumFoliageState.Flowering, 2 * DaysPerYear + 30);

        bool kept = true;
        foreach (EnumFoliageState look in Enum.GetValues<EnumFoliageState>())
        {
            if (look == EnumFoliageState.Dead) continue;
            var seen = new LodFruitSeason.Seen(look, 250.2);
            foreach (double after in new[] { 0.0, 0.1, 0.33 })
            {
                EnumFoliageState shown = LodFruitSeason.FoliageOf(
                    LodFruitSeason.Replay(cherry, cold, 250.2 + after, DaysPerYear, HoursPerDay, seen));
                kept &= shown == LodFruitSeason.FoliageOf(LodFruitSeason.RootStateOf(look));
            }
            kept &= LodFruitSeason.FoliageOf(LodFruitSeason.Replay(cherry, cold, 240, DaysPerYear, HoursPerDay, seen))
                == LodFruitSeason.FoliageOf(LodFruitSeason.RootStateOf(look));
        }
        c.True(kept, "a crown is drawn as it was seen until the next step after it, and as seen when the clock is behind");
        // Seen bare, it is taken as chilled: on the first warm day (15 degrees, short of the 20 that
        // wakes an unchilled tree into plain leaf) it blossoms, as nearly every real tree would.
        Func spring = day => day < 400 ? 2f : 16f;
        c.Eq(EnumFruitTreeState.DormantVernalized, LodFruitSeason.RootStateOf(EnumFoliageState.DormantNoLeaves),
            "a crown seen bare starts chilled");
        c.Eq(EnumFoliageState.Flowering, LodFruitSeason.FoliageOf(LodFruitSeason.Replay(cherry, spring, 401,
                DaysPerYear, HoursPerDay, new LodFruitSeason.Seen(EnumFoliageState.DormantNoLeaves, 390))),
            "and blossoms on the first warm day after");
        c.Eq(EnumFoliageState.Plain, LodFruitSeason.FoliageOf(LodFruitSeason.RootStateOf(EnumFoliageState.Plain)),
            "a crown seen in leaf starts in leaf");
        c.Eq(LodFruitSeason.Replay(cherry, cold, 500, DaysPerYear, HoursPerDay),
            LodFruitSeason.Replay(cherry, cold, 500, DaysPerYear, HoursPerDay, new LodFruitSeason.Seen(EnumFoliageState.Flowering, 300)),
            "one seen longer ago than the replay reaches is replayed whole");

        c.Eq(EnumFoliageState.DormantNoLeaves, LodFruitSeason.FoliageOf(EnumFruitTreeState.DormantVernalized),
            "a chilled dormant tree is bare, as the game draws it");
        c.Eq(EnumFoliageState.Plain, LodFruitSeason.FoliageOf(EnumFruitTreeState.EnterDormancy),
            "one entering dormancy still wears its leaves");
    }

    /// <summary>What the replay says the crown shows on each day of the third year.</summary>
    static List<EnumFoliageState> Year(LodFruitSeason.Traits traits, Func temperature)
    {
        var year = new List<EnumFoliageState>();
        for (int day = 2 * DaysPerYear; day < 3 * DaysPerYear; day++)
            year.Add(LodFruitSeason.FoliageOf(LodFruitSeason.Replay(traits, temperature, day + 0.5, DaysPerYear, HoursPerDay)));
        return year;
    }

    /// <summary>
    /// The game's root and the replay, started together, stepped to the same day: the same state
    /// on every day of the first year and a half. Past that the replay starts later than the root,
    /// and must have forgotten the difference.
    /// </summary>
    static void AgreesWithTheGame(Check c, string name, LodFruitSeason.Traits traits, Func temperature)
    {
        MethodInfo? tick = typeof(FruitTreeRootBH).GetMethod("onRootTick", BindingFlags.Instance | BindingFlags.NonPublic);
        c.True(tick != null, "the installed game still has the fruit tree root's tick");
        if (tick == null) return;

        var world = new SeasonWorld { Temperature = temperature };
        var trunk = new BlockEntityFruitTreeBranch { Pos = new BlockPos(100, 120, 100), TreeType = "x" };
        var root = new FruitTreeRootBH(trunk, null!) { Api = SeasonWorld.Api(world) };
        trunk.Api = root.Api;
        var props = new FruitTreeProperties
        {
            CycleType = traits.Evergreen ? EnumTreeCycleType.Evergreen : EnumTreeCycleType.Deciduous,
            EnterDormancyTemp = traits.EnterDormancyTemp,
            VernalizationHours = traits.VernalizationHours,
            VernalizationTemp = traits.VernalizationTemp,
            FloweringDays = traits.FloweringDays,
            FruitingDays = traits.FruitingDays,
            RipeDays = traits.RipeDays,
            BlossomAtYearRel = traits.BlossomAtYearRel,
            DieBelowTemp = -1000f,                  // the replay never predicts death
            vernalizedHours = traits.VernalizationHours + 1,
            State = EnumFruitTreeState.Empty,
        };
        root.propsByType["x"] = props;

        int disagree = 0, late = 0, lateDays = 0;
        string first = "";
        int last = 3 * DaysPerYear;
        for (int day = 1; day <= last; day++)
        {
            world.TotalDays = day;
            tick.Invoke(root, new object[] { 1f });
            EnumFruitTreeState ours = LodFruitSeason.Replay(traits, temperature, day, DaysPerYear, HoursPerDay);
            bool same = ours == props.State;
            if (day <= LodFruitSeason.ReplayYears * DaysPerYear)
            {
                if (!same && disagree++ == 0) first = $" (first on day {day}: game {props.State}, replay {ours})";
            }
            else
            {
                lateDays++;
                if (!same) late++;
            }
        }
        c.Eq(0, disagree, $"{name}: the replay is the game's root, day by day{first}");
        c.True(late <= lateDays / 50, $"{name}: starting a year and a half back forgets the start ({late} of {lateDays} later days differ)");
    }

    /// <summary>
    /// The game's root put in the state a crown was seen in, on the day it was seen (its last tick,
    /// its last change and its last check all then), stepped day by day beside the seeded replay
    /// for as long as the replay keeps the seed: the same state every day.
    /// </summary>
    static void SeededAgreesWithTheGame(Check c, string name, LodFruitSeason.Traits traits, Func temperature,
        EnumFoliageState look, double seenDay)
    {
        MethodInfo? tick = typeof(FruitTreeRootBH).GetMethod("onRootTick", BindingFlags.Instance | BindingFlags.NonPublic);
        if (tick == null) { c.True(false, "the installed game still has the fruit tree root's tick"); return; }

        var world = new SeasonWorld { Temperature = temperature };
        var trunk = new BlockEntityFruitTreeBranch { Pos = new BlockPos(100, 120, 100), TreeType = "x" };
        var root = new FruitTreeRootBH(trunk, null!) { Api = SeasonWorld.Api(world), LastRootTickTotalDays = seenDay };
        trunk.Api = root.Api;
        var props = new FruitTreeProperties
        {
            CycleType = traits.Evergreen ? EnumTreeCycleType.Evergreen : EnumTreeCycleType.Deciduous,
            EnterDormancyTemp = traits.EnterDormancyTemp,
            VernalizationHours = traits.VernalizationHours,
            VernalizationTemp = traits.VernalizationTemp,
            FloweringDays = traits.FloweringDays,
            FruitingDays = traits.FruitingDays,
            RipeDays = traits.RipeDays,
            BlossomAtYearRel = traits.BlossomAtYearRel,
            DieBelowTemp = -1000f,
            vernalizedHours = traits.VernalizationHours + 1,
            State = LodFruitSeason.RootStateOf(look),
            lastStateChangeTotalDays = seenDay,
            lastCheckAtTotalDays = seenDay,
        };
        root.propsByType["x"] = props;

        var seen = new LodFruitSeason.Seen(look, seenDay);
        int disagree = 0;
        string first = "";
        int last = (int)(seenDay + LodFruitSeason.ReplayYears * DaysPerYear) - 1;
        for (int day = (int)seenDay + 1; day <= last; day++)
        {
            world.TotalDays = day;
            tick.Invoke(root, new object[] { 1f });
            EnumFruitTreeState ours = LodFruitSeason.Replay(traits, temperature, day, DaysPerYear, HoursPerDay, seen);
            if (ours != props.State && disagree++ == 0) first = $" (first on day {day}: game {props.State}, replay {ours})";
        }
        c.Eq(0, disagree, $"{name}: carried on as the game's root carries on{first}");
    }

    /// <summary>
    /// A stand-in world for one fruit tree root: the calendar the check sets, and noon
    /// temperatures from a function of the day. Everything else answers its default.
    /// </summary>
    public sealed class SeasonWorld
    {
        public double TotalDays;
        public Func Temperature = _ => 0f;

        public static ICoreAPI Api(SeasonWorld world) => Proxy.Make<ICoreAPI>(world);

        public class Proxy : DispatchProxy
        {
            SeasonWorld world = null!;

            public static T Make<T>(SeasonWorld world)
            {
                T made = DispatchProxy.Create<T, Proxy>();
                ((Proxy)(object)made!).world = world;
                return made;
            }

            static object MakeOf(Type type, SeasonWorld world) => typeof(Proxy).GetMethod(nameof(Make))!
                .MakeGenericMethod(type).Invoke(null, new object[] { world })!;

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                Type? result = method?.ReturnType;
                switch (method?.Name)
                {
                    case "get_Side": return EnumAppSide.Server;
                    case "get_TotalDays": return world.TotalDays;
                    case "get_DaysPerYear": return DaysPerYear;
                    case "get_HoursPerDay": return HoursPerDay;
                    case "GetClimateAt":
                        // The root asks once for the tree's climate, then for each day's noon.
                        double when = args != null && args.Length > 0 && args[^1] is double d ? d : 0;
                        return new ClimateCondition { Temperature = world.Temperature((int)Math.Floor(when)) };
                }
                if (result == null || result == typeof(void)) return null;
                if (result.IsInterface) return MakeOf(result, world);
                return result.IsValueType ? Activator.CreateInstance(result) : null;
            }
        }
    }
}
