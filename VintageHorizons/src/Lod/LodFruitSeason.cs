using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons;

/// <summary>
/// What a fruit tree no one has loaded lately would be showing now (0.5.4-dev.40).
///
/// The game moves a tree's season only while its chunk is loaded: its root
/// (<c>FruitTreeRootBH.onRootTick</c>) steps a third of a day at a time, takes the temperature at
/// the tree for each day, and walks a small state machine - dormant below the species'
/// <c>EnterDormancyTemp</c>, chill counted below its <c>VernalizationTemp</c>, blossom once warm,
/// then fruit, ripe and plain leaves again; an evergreen blossoms near its <c>BlossomAtYearRel</c>.
/// A cached tree keeps the state it was captured in until its chunk loads again, so one seen in
/// spring stayed in blossom all winter.
///
/// This replays that machine as decompiled from 1.22.7, with the species' average traits (the
/// game draws each tree's own from those distributions) and the temperature the caller supplies
/// for each day - the game's own climate function at the tree's place (owner, 2026-12-04: loose is
/// enough, the season wins wherever the climate is known, the last state seen where it is not).
/// Left out on purpose: death (a dead tree keeps what was captured), a greenhouse's bonus, and the
/// young tree's first month.
/// </summary>
public static class LodFruitSeason
{
    /// <summary>The root's step, as the game takes it.</summary>
    public const double StepDays = 1.0 / 3.0;

    /// <summary>
    /// How far back the replay starts, in years: far enough that the state it starts in has been
    /// forgotten by now, as a whole winter and spring lie between.
    /// </summary>
    public const double ReplayYears = 1.5;

    /// <summary>A species' traits at their averages: what one tree of it does in a typical year.</summary>
    public readonly record struct Traits(
        bool Evergreen,
        float EnterDormancyTemp,
        float VernalizationHours,
        float VernalizationTemp,
        float FloweringDays,
        float FruitingDays,
        float RipeDays,
        float BlossomAtYearRel);

    /// <summary>The averages of a species' distributions; a missing one is zero, as the game reads it.</summary>
    public static Traits TraitsOf(FruitTreeTypeProperties props) => new(
        props.CycleType == EnumTreeCycleType.Evergreen,
        Avg(props.EnterDormancyTemp),
        Avg(props.VernalizationHours),
        Avg(props.VernalizationTemp),
        Avg(props.FloweringDays),
        Avg(props.FruitingDays),
        Avg(props.RipeDays),
        Avg(props.BlossomAtYearRel));

    static float Avg(NatFloat? value) => value?.avg ?? 0f;

    /// <summary>
    /// The state a tree with these traits is in at <paramref name="nowTotalDays"/>.
    /// <paramref name="temperatureOnDay"/> answers the temperature at the tree at noon of a whole
    /// day, as <c>GetClimateAt(..., ForSuppliedDate_TemperatureOnly, day + 0.5)</c> does for the
    /// game; it is asked once per day, oldest first.
    /// </summary>
    public static EnumFruitTreeState Replay(Traits t, Func<int, float> temperatureOnDay,
        double nowTotalDays, double daysPerYear, double hoursPerDay) =>
        Replay(t, temperatureOnDay, nowTotalDays, daysPerYear, hoursPerDay, null);

    /// <summary>
    /// A crown seen in a state on a day: the machine carried on from there, so a tree drawn the
    /// moment its chunk unloads is drawn as it was seen (owner, 2026-12-05: walking away from a
    /// tree must never change it; walking up to one may). The state is taken as having begun on
    /// that day, so a blossom seen is held at least its full time.
    /// </summary>
    public readonly record struct Seen(EnumFoliageState State, double Day);

    /// <summary>
    /// <see cref="Replay(Traits, Func{int, float}, double, double, double)"/> from what was seen:
    /// the machine starts in the seen state on the seen day and runs to now. With nothing seen,
    /// or seen so long ago that a whole replay would forget it anyway, the replay from a year and
    /// a half back. Seen later than now (the clock was turned back), the seen state.
    /// </summary>
    public static EnumFruitTreeState Replay(Traits t, Func<int, float> temperatureOnDay,
        double nowTotalDays, double daysPerYear, double hoursPerDay, Seen? seen)
    {
        // On a fixed grid of steps, so when the view happens to refresh cannot move a change of
        // state (Sol, round 14); the game's own grid starts where the tree was planted.
        double start = Math.Max(0.0, Math.Floor((nowTotalDays - ReplayYears * daysPerYear) / StepDays) * StepDays);
        var state = EnumFruitTreeState.Empty;
        double lastStateChange = start;
        if (seen is Seen from && from.State != EnumFoliageState.Dead && from.Day >= start)
        {
            state = RootStateOf(from.State);
            // The first step of the grid at or after the day it was seen. Seen later than now, the
            // loop below takes no step and the seen state stands.
            start = Math.Ceiling(from.Day / StepDays - 1e-9) * StepDays;
            lastStateChange = from.Day;
        }
        // The game never resets a tree's winter chill, and gives a wild tree a random head start of
        // up to twice what it needs (GenRandomVernalizedHours): after its first winter every
        // dormancy counts as chilled. A tree no one has seen for a year is in that settled state.
        double vernalizedHours = t.VernalizationHours + 1;
        double lastCheck = lastStateChange;
        int day = int.MinValue;
        float temp = 0f;

        // The root's own loop: while a whole step is left, step from the last tick.
        for (double tick = start; nowTotalDays - tick >= StepDays; tick += StepDays)
        {
            int today = (int)tick;
            if (today != day)
            {
                day = today;
                temp = temperatureOnDay(today);
            }

            switch (state)
            {
                case EnumFruitTreeState.Flowering:
                    if (lastStateChange + t.FloweringDays < tick)
                        (state, lastStateChange) = (temp < t.EnterDormancyTemp ? EnumFruitTreeState.Empty : EnumFruitTreeState.Fruiting, tick);
                    break;
                case EnumFruitTreeState.Fruiting:
                    if (lastStateChange + t.FruitingDays < tick)
                        (state, lastStateChange) = (EnumFruitTreeState.Ripe, tick);
                    break;
                case EnumFruitTreeState.Ripe:
                    if (lastStateChange + t.RipeDays < tick)
                        (state, lastStateChange) = (EnumFruitTreeState.Empty, tick);
                    break;
                case EnumFruitTreeState.Empty:
                    if (t.Evergreen)
                    {
                        if (Math.Abs(tick / daysPerYear % 1.0 - t.BlossomAtYearRel) < 0.125)
                            (state, lastStateChange) = (EnumFruitTreeState.Flowering, tick);
                    }
                    else if (temp < t.EnterDormancyTemp)
                    {
                        (state, lastStateChange) = (EnumFruitTreeState.EnterDormancy, tick);
                    }
                    break;
                case EnumFruitTreeState.EnterDormancy:
                    if (!t.Evergreen && lastStateChange + 3.0 < tick)
                        (state, lastStateChange) = (EnumFruitTreeState.Dormant, tick);
                    break;
                case EnumFruitTreeState.Dormant:
                    if (!t.Evergreen)
                    {
                        if (temp <= t.VernalizationTemp) vernalizedHours += StepDays * hoursPerDay;
                        if (temp >= 20f || (temp > 15f && tick - lastCheck > 3.0))
                            (state, lastStateChange) = (EnumFruitTreeState.Empty, tick);
                        else if (vernalizedHours > t.VernalizationHours)
                            (state, lastStateChange) = (EnumFruitTreeState.DormantVernalized, tick);
                    }
                    break;
                case EnumFruitTreeState.DormantVernalized:
                    if (temp >= 15f || (temp > 10f && tick - lastCheck > 3.0))
                        (state, lastStateChange) = (EnumFruitTreeState.Flowering, tick);
                    break;
            }
            lastCheck = tick;
        }
        return state;
    }

    /// <summary>
    /// The root state a crown seen in a look starts from. Bare is taken as chilled: by the time a
    /// tree stands bare its chill is nearly always complete (it starts with up to twice what it
    /// needs and never loses it). Leaves are a tree at rest; the rest are themselves.
    /// </summary>
    public static EnumFruitTreeState RootStateOf(EnumFoliageState look) => look switch
    {
        EnumFoliageState.DormantNoLeaves => EnumFruitTreeState.DormantVernalized,
        EnumFoliageState.Flowering => EnumFruitTreeState.Flowering,
        EnumFoliageState.Fruiting => EnumFruitTreeState.Fruiting,
        EnumFoliageState.Ripe => EnumFruitTreeState.Ripe,
        EnumFoliageState.Dead => EnumFruitTreeState.Dead,
        _ => EnumFruitTreeState.Empty,
    };

    /// <summary>
    /// What the crown shows in a root state, as <c>BlockEntityFruitTreePart</c> maps it; a picked
    /// tree cannot be known from afar, so ripe stays ripe.
    /// </summary>
    public static EnumFoliageState FoliageOf(EnumFruitTreeState state) => state switch
    {
        EnumFruitTreeState.Dormant or EnumFruitTreeState.DormantVernalized => EnumFoliageState.DormantNoLeaves,
        EnumFruitTreeState.Flowering => EnumFoliageState.Flowering,
        EnumFruitTreeState.Fruiting => EnumFoliageState.Fruiting,
        EnumFruitTreeState.Ripe => EnumFoliageState.Ripe,
        EnumFruitTreeState.Dead => EnumFoliageState.Dead,
        _ => EnumFoliageState.Plain,
    };
}
