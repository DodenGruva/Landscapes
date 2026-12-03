using System.Reflection;
using HarmonyLib;
using VintageHorizons.Render;
using Vintagestory.Client.NoObf;

namespace VintageHorizons.Checks;

/// <summary>
/// The game's shader table (0.5.4, ai-collab/shader-cap.md). The engine keeps named shaders in two
/// fixed arrays of 100 and crashes on the 101st name. <see cref="ShaderTableGrowth"/> grows both
/// arrays before a registration that would not fit, keeps every entry, and never shrinks a table
/// another mod has already enlarged. These run against the installed game's real registry, with
/// its statics saved and restored around every case.
/// </summary>
public static class ShaderTableChecks
{
    static readonly Type Registry = typeof(ShaderRegistry);
    static readonly FieldInfo NamesField = AccessTools.DeclaredField(Registry, "shaderNames");
    static readonly FieldInfo ProgramsField = AccessTools.DeclaredField(Registry, "shaderPrograms");
    static readonly FieldInfo NextField = AccessTools.DeclaredField(Registry, "nextPassId");
    static readonly FieldInfo IdsField = AccessTools.DeclaredField(Registry, "shaderIdsByName");

    public static void Run(Check c)
    {
        CapacityMath(c);
        if (!TheGameStillHasTheTable(c)) return;
        GrowsOnlyWhenTheTargetSlotIsMissing(c);
        HarmonyHookRunsBeforeTheEngineWrites(c);
        FailedRemovalNeverDoublesTheHook(c);
        StatusReadsWithoutTheHook(c);
    }

    const string FlakyOwner = "vhcheck.shadertable.flaky";
    static volatile bool flakyThrows;

    // Another mod's transpiler that fails while Harmony re-applies the method's patches.
    static IEnumerable<CodeInstruction> FlakyTranspiler(IEnumerable<CodeInstruction> code) =>
        flakyThrows ? throw new InvalidOperationException("flaky on purpose") : code;

    /// <summary>
    /// Sol's review: a removal that fails must leave the guard marked installed, so the next world's
    /// Install does not stack a second prefix on the engine.
    /// </summary>
    static void FailedRemovalNeverDoublesTheHook(Check c)
    {
        MethodInfo register = ShaderTableGrowth.FindRegister()!;
        var flaky = new Harmony(FlakyOwner);
        var log = new CaptureLogger();
        int Prefixes() => Harmony.GetPatchInfo(register)?.Prefixes.Count(p => p.owner == ShaderTableGrowth.HarmonyId) ?? 0;
        try
        {
            flakyThrows = false;
            ShaderTableGrowth.Install(log);
            flaky.Patch(register, transpiler: new HarmonyMethod(typeof(ShaderTableChecks), nameof(FlakyTranspiler)));
            flakyThrows = true;
            c.NoThrow(ShaderTableGrowth.Uninstall, "a removal that Harmony refuses does not throw");
            c.True(log.Contains("could not remove the shader table guard"), "it is logged");
            c.True(ShaderTableGrowth.Installed, "and the guard stays marked installed");
            flakyThrows = false;
            ShaderTableGrowth.Install(log);
            c.True(Prefixes() == 1, "the next Install after a failed removal leaves one prefix, not two");
        }
        finally
        {
            flakyThrows = false;
            ShaderTableGrowth.Uninstall();
            flaky.UnpatchAll(FlakyOwner);
        }
        c.True(Prefixes() == 0 && !ShaderTableGrowth.Installed, "a later removal that succeeds clears it");
    }

    static void StatusReadsWithoutTheHook(Check c)
    {
        string status = "";
        c.NoThrow(() => status = ShaderTableGrowth.Describe(), "the .dlshaderslots readout works with the guard off");
        c.True(status.Contains("100 slots", StringComparison.Ordinal) && status.Contains("Guard off", StringComparison.Ordinal),
            "and reports the table size and that the guard is off");
    }

    static void CapacityMath(Check c)
    {
        c.True(ShaderTableGrowth.TargetCapacity(100, 99) == 100, "slot 99 fits the engine's 100");
        c.True(ShaderTableGrowth.TargetCapacity(100, 100) == 200, "slot 100 doubles the table to 200");
        c.True(ShaderTableGrowth.TargetCapacity(1024, 1000) == 1024,
            "a table another mod pre-sized to 1024 is left as it is while the slot fits");
        c.True(ShaderTableGrowth.TargetCapacity(1000, 2000) == 4000,
            "slot 2000 in a 1000-slot table doubles until it fits: 4000");
        c.True(ShaderTableGrowth.TargetCapacity(10, 50) == 100,
            "a smaller table than the engine's never grows to less than 100");
    }

    static bool TheGameStillHasTheTable(Check c)
    {
        bool bound = NamesField != null && ProgramsField != null && NextField != null && IdsField != null;
        c.True(bound && ShaderTableGrowth.Bound,
            "the installed game still keeps its shader table in the four fields the guard reads");
        c.True(ShaderTableGrowth.FindRegister() != null,
            "the installed game still registers named shaders through RegisterShaderProgram(string, ShaderProgram)");
        if (!bound) return false;
        c.True(((string[])NamesField!.GetValue(null)!).Length == ShaderTableGrowth.EngineSlots
                && ((ShaderProgram[])ProgramsField!.GetValue(null)!).Length == ShaderTableGrowth.EngineSlots,
            "the game's table is still 100 slots, the limit players hit");
        return true;
    }

    /// <summary>Runs <paramref name="body"/> with the registry's statics restored afterwards.</summary>
    static void WithSavedRegistry(Action body)
    {
        var names = (string[])NamesField.GetValue(null)!;
        var programs = (ShaderProgram[])ProgramsField.GetValue(null)!;
        int next = (int)NextField.GetValue(null)!;
        var ids = (Dictionary<string, int>)IdsField.GetValue(null)!;
        var namesCopy = (string[])names.Clone();
        var programsCopy = (ShaderProgram[])programs.Clone();
        var idsCopy = new Dictionary<string, int>(ids);
        try { body(); }
        finally
        {
            Array.Copy(namesCopy, names, names.Length);
            Array.Copy(programsCopy, programs, programs.Length);
            NamesField.SetValue(null, names);
            ProgramsField.SetValue(null, programs);
            NextField.SetValue(null, next);
            ids.Clear();
            foreach (var pair in idsCopy) ids[pair.Key] = pair.Value;
            IdsField.SetValue(null, ids);
        }
    }

    static void GrowsOnlyWhenTheTargetSlotIsMissing(Check c)
    {
        WithSavedRegistry(() =>
        {
            var names = (string[])NamesField.GetValue(null)!;
            var programs = (ShaderProgram[])ProgramsField.GetValue(null)!;
            ShaderProgram? standard = programs[(int)Vintagestory.API.Client.EnumShaderProgram.Standard];

            NextField.SetValue(null, 99);
            c.True(ShaderTableGrowth.EnsureRoom("vhcheck.fits"), "a room check on a known table succeeds");
            c.True(ReferenceEquals(NamesField.GetValue(null), names)
                    && ReferenceEquals(ProgramsField.GetValue(null), programs),
                "slot 99 fits: neither array is replaced");

            NextField.SetValue(null, 100);
            ((Dictionary<string, int>)IdsField.GetValue(null)!)["vhcheck.existing"] = 72;
            ShaderTableGrowth.EnsureRoom("vhcheck.existing");
            c.True(ReferenceEquals(NamesField.GetValue(null), names)
                    && ReferenceEquals(ProgramsField.GetValue(null), programs),
                "re-registering a name that has slot 72 never grows the table, even with the counter at 100");

            ShaderTableGrowth.EnsureRoom("vhcheck.new");
            var grownNames = (string[])NamesField.GetValue(null)!;
            var grownPrograms = (ShaderProgram[])ProgramsField.GetValue(null)!;
            c.True(grownNames.Length == 200 && grownPrograms.Length == 200,
                "a new name at slot 100 grows both arrays to 200");
            bool kept = true;
            for (int i = 0; i < 100; i++)
                kept &= grownNames[i] == names[i] && ReferenceEquals(grownPrograms[i], programs[i]);
            c.True(kept, "every one of the first 100 entries is kept, by reference");
            c.True(standard != null && ReferenceEquals(grownPrograms[(int)Vintagestory.API.Client.EnumShaderProgram.Standard], standard),
                "the game's own standard shader is still at its fixed id");
            c.True((int)NextField.GetValue(null)! == 100, "the room check never moves the engine's counter");

            // Another mod's fix pre-sized only the names; the short one grows to match, the long one stays.
            var bigNames = new string[1000];
            Array.Copy(names, bigNames, names.Length);
            NamesField.SetValue(null, bigNames);
            ProgramsField.SetValue(null, programs);
            ShaderTableGrowth.EnsureRoom("vhcheck.mismatched");
            c.True(ReferenceEquals(NamesField.GetValue(null), bigNames),
                "a longer array that already fits keeps its reference");
            c.True(((ShaderProgram[])ProgramsField.GetValue(null)!).Length == 1000,
                "the shorter array grows to the longer one's size");

            // A table pre-sized to 1024 by another mod is never touched while the slot fits.
            var presetNames = new string[1024];
            var presetPrograms = new ShaderProgram[1024];
            NamesField.SetValue(null, presetNames);
            ProgramsField.SetValue(null, presetPrograms);
            NextField.SetValue(null, 1000);
            ShaderTableGrowth.EnsureRoom("vhcheck.presized");
            c.True(ReferenceEquals(NamesField.GetValue(null), presetNames)
                    && ReferenceEquals(ProgramsField.GetValue(null), presetPrograms),
                "a 1024-slot table from another mod is left alone; nothing ever shrinks");
        });
    }

    static void HarmonyHookRunsBeforeTheEngineWrites(Check c)
    {
        var log = new CaptureLogger();
        MethodInfo? register = ShaderTableGrowth.FindRegister();
        bool installed = false;
        c.NoThrow(() => installed = ShaderTableGrowth.Install(log), "the guard installs against the current game");
        try
        {
            c.True(installed && ShaderTableGrowth.Installed, "Harmony accepts the guard");
            c.True(register != null && Harmony.GetPatchInfo(register)?.Prefixes
                    .Any(p => p.owner == ShaderTableGrowth.HarmonyId) == true,
                "the engine's named registration carries a prefix owned by the exact Landscapes id");
            c.NoThrow(() => ShaderTableGrowth.Install(log), "installing twice is harmless");
            c.True(Harmony.GetPatchInfo(register!)?.Prefixes.Count(p => p.owner == ShaderTableGrowth.HarmonyId) == 1,
                "and leaves one prefix, not two");

            WithSavedRegistry(() =>
            {
                NextField.SetValue(null, 100);
                var program = new ShaderProgram();
                Exception? thrown = null;
                try { ShaderRegistry.RegisterShaderProgram("vhcheck.hooked", program); }
                catch (Exception e) { thrown = e; }
                // Without a game window the engine stops at ScreenManager.Platform, after its writes.
                c.False(thrown is IndexOutOfRangeException,
                    "the 101st name no longer throws the players' IndexOutOfRangeException");
                c.True(thrown is null or NullReferenceException,
                    "headless, the engine gets as far as loading the shader (no game window here)");
                var names = (string[])NamesField.GetValue(null)!;
                var programs = (ShaderProgram[])ProgramsField.GetValue(null)!;
                c.True(names.Length == 200 && names[100] == "vhcheck.hooked" && ReferenceEquals(programs[100], program),
                    "the guard grew the table first, and the engine wrote slot 100 in both arrays");
                c.True(((Dictionary<string, int>)IdsField.GetValue(null)!).TryGetValue("vhcheck.hooked", out int id)
                        && id == 100 && program.PassId == 100,
                    "the name maps to slot 100");
                c.True((int)NextField.GetValue(null)! == 101, "and the engine's counter moved on to 101");
                c.True(log.Contains("it now has 200"), "the growth is logged once, with the new size");
            });
        }
        finally
        {
            c.NoThrow(ShaderTableGrowth.Uninstall, "the guard removes cleanly");
        }
        c.False(ShaderTableGrowth.Installed, "and says it is removed");
        c.False(register != null && Harmony.GetPatchInfo(register)?.Owners.Contains(ShaderTableGrowth.HarmonyId) == true,
            "the engine's registration no longer has the Landscapes owner");
        c.NoThrow(ShaderTableGrowth.Uninstall, "removal is idempotent");
    }
}
