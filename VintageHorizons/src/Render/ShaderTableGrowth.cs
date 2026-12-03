using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;

namespace VintageHorizons.Render;

/// <summary>
/// Room in the game's shader table for every mod (0.5.4). The game keeps named shader programs in
/// two fixed arrays of 100 (<c>ShaderRegistry.shaderNames</c>, <c>shaderPrograms</c>), hands out
/// the next slot to every new name with no bound check, and keeps 0-49 for its own programs, so all
/// mods together share 50 slots. The 101st name threw IndexOutOfRangeException out of
/// <c>RegisterShaderProgram</c>, and because our Farseer and fog programs register lazily on the
/// first frame that needs them, after every other mod, players with shader-heavy mod lists saw the
/// crash under our name. They fixed it with a separate mod that raises the limit.
///
/// <para>This grows both arrays, by doubling, at the moment a registration would not fit, keeping
/// every entry and id. It never shrinks a table and never touches the name map or the slot
/// counter, so it composes with the other fixes (a pre-sized 1000- or 1024-slot table, or one that
/// grows itself): while the target slot fits, it does nothing. Two callers share
/// <see cref="EnsureRoom"/>: a Harmony prefix on the engine's named registration, which protects
/// every mod's shaders, and our own registrations (<c>LodTerrainRenderer.RegisterShader</c>), which
/// stay safe if the prefix could not be applied. The growth must happen before the engine runs:
/// a registration that overflows has already advanced the counter, and the next shader reload
/// would index past the end too (design agreed with Sol, ai-collab/shader-cap.md).</para>
///
/// <para>If a future game renames these fields, nothing is changed: one warning is logged and the
/// engine registers as it would without this mod.</para>
/// </summary>
internal static class ShaderTableGrowth
{
    internal const string HarmonyId = "dodenslandscapes.shadertable";

    /// <summary>The engine's own table size, the floor every growth doubles from.</summary>
    internal const int EngineSlots = 100;

    static readonly object gate = new();
    static FieldInfo? namesField;
    static FieldInfo? programsField;
    static FieldInfo? nextIdField;
    static FieldInfo? idsByNameField;
    static bool bindAttempted;
    static bool bound;
    static bool unboundWarned;
    static bool failureWarned;
    static Harmony? harmony;
    static MethodInfo? patched;
    static ILogger? logger;
    static int growths;

    /// <summary>True while our prefix is on the engine's named registration.</summary>
    internal static bool Installed => Volatile.Read(ref patched) != null;

    /// <summary>True when this game's shader table has the layout this build reads.</summary>
    internal static bool Bound
    {
        get { lock (gate) { Bind(); return bound; } }
    }

    /// <summary>How many times the table grew since the game started.</summary>
    internal static int Growths
    {
        get { lock (gate) return growths; }
    }

    /// <summary>The engine method every named registration goes through.</summary>
    internal static MethodInfo? FindRegister() => AccessTools.DeclaredMethod(
        typeof(ShaderRegistry), nameof(ShaderRegistry.RegisterShaderProgram),
        [typeof(string), typeof(ShaderProgram)]);

    /// <summary>
    /// The size a table of <paramref name="length"/> slots must have to hold slot
    /// <paramref name="targetId"/>: unchanged while it fits, else doubled from at least the engine's
    /// 100 until it does.
    /// </summary>
    internal static int TargetCapacity(int length, int targetId)
    {
        if (targetId < length) return length;
        long size = Math.Max(length, EngineSlots);
        while (size <= targetId) size *= 2;
        return (int)Math.Min(size, Array.MaxLength);
    }

    /// <summary>
    /// Hooks the engine's named registration. Idempotent; safe to call again after a world is left
    /// and another joined. Returns false, with one warning, when the hook cannot be applied; our own
    /// registrations still grow the table through <see cref="EnsureRoom"/>.
    /// </summary>
    internal static bool Install(ILogger log)
    {
        lock (gate)
        {
            logger = log;
            Bind();
            if (patched != null) return true;
            MethodInfo? register = FindRegister();
            MethodInfo? prefix = AccessTools.Method(typeof(ShaderTableGrowth), nameof(BeforeRegister));
            if (register == null || prefix == null || !bound)
            {
                log.Warning("[Landscapes] the shader table guard is not installed: this game version's "
                    + "shader registry is not the one this build was made for. Other mods' shaders get "
                    + "only the game's own room.");
                return false;
            }
            try
            {
                harmony ??= new Harmony(HarmonyId);
                harmony.Patch(register, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception e)
            {
                try { harmony?.Unpatch(register, HarmonyPatchType.Prefix, HarmonyId); }
                catch { }
                log.Warning("[Landscapes] the shader table guard is not installed ({0}). Other mods' "
                    + "shaders get only the game's own room; ours still make room for themselves.",
                    e.Message);
                return false;
            }
            Volatile.Write(ref patched, register);
            log.Debug("[Landscapes] shader table guard installed: the game's shader table grows when "
                + "a mod needs more than its {0} slots.", Lengths().Names);
            return true;
        }
    }

    /// <summary>Removes only our prefix. The grown table stays: the engine keeps its ids for the
    /// whole game, across worlds and shader reloads.</summary>
    internal static void Uninstall()
    {
        lock (gate)
        {
            MethodInfo? register = patched;
            if (register == null) return;
            try { harmony?.Unpatch(register, HarmonyPatchType.Prefix, HarmonyId); }
            catch (Exception e)
            {
                // Still marked installed, so the next Install does not add a second prefix (Sol).
                logger?.Warning("[Landscapes] could not remove the shader table guard cleanly: {0}", e.Message);
                return;
            }
            Volatile.Write(ref patched, null);
        }
    }

    /// <summary>
    /// Makes sure the slot the engine will write for <paramref name="name"/> exists: the name's
    /// own slot when it is registered already, else the next free one. Never throws. Returns false
    /// only when this game's table layout is unknown.
    /// </summary>
    internal static bool EnsureRoom(string? name)
    {
        lock (gate)
        {
            Bind();
            if (!bound)
            {
                if (!unboundWarned)
                {
                    unboundWarned = true;
                    logger?.Warning("[Landscapes] this game version's shader table is laid out differently; "
                        + "shaders register as the game decides, without the room check.");
                }
                return false;
            }
            try
            {
                var names = (string[]?)namesField!.GetValue(null);
                var programs = (ShaderProgram[]?)programsField!.GetValue(null);
                if (names == null || programs == null) return false;
                int target = (int)nextIdField!.GetValue(null)!;
                if (name != null && idsByNameField!.GetValue(null) is Dictionary<string, int> ids
                    && ids.TryGetValue(name, out int existing))
                    target = existing;
                if (target < 0) return true;
                if (target < names.Length && target < programs.Length) return true;

                int size = TargetCapacity(Math.Max(names.Length, programs.Length), target);
                // Both copies first, then both published, so no reader sees one grown and not the other.
                string[] grownNames = names;
                if (names.Length < size)
                {
                    grownNames = new string[size];
                    Array.Copy(names, grownNames, names.Length);
                }
                ShaderProgram[] grownPrograms = programs;
                if (programs.Length < size)
                {
                    grownPrograms = new ShaderProgram[size];
                    Array.Copy(programs, grownPrograms, programs.Length);
                }
                if (!ReferenceEquals(grownNames, names)) namesField.SetValue(null, grownNames);
                if (!ReferenceEquals(grownPrograms, programs)) programsField.SetValue(null, grownPrograms);
                growths++;
                logger?.Notification("[Landscapes] the game's shader table was full at {0} slots ('{1}' "
                    + "needed slot {2}); it now has {3}. No separate shader-limit mod is needed.",
                    Math.Min(names.Length, programs.Length), name ?? "?", target, size);
                return true;
            }
            catch (Exception e)
            {
                if (!failureWarned)
                {
                    failureWarned = true;
                    logger?.Warning("[Landscapes] the shader table room check failed ({0}); shaders "
                        + "register as the game decides.", e.Message);
                }
                return false;
            }
        }
    }

    /// <summary>Read-only state for <c>.dlshaderslots</c>.</summary>
    internal static string Describe()
    {
        lock (gate)
        {
            Bind();
            // The hook's state is read on its own, so a Harmony that cannot answer still leaves the
            // table's size and next slot readable (Sol).
            string guard;
            try
            {
                MethodInfo? register = FindRegister();
                bool listed = register != null && Harmony.GetPatchInfo(register)?.Prefixes
                    .Any(p => p.owner == HarmonyId) == true;
                guard = listed ? "on" : "off";
            }
            catch (Exception e)
            {
                guard = "state unavailable (" + e.Message + ")";
            }
            if (!bound)
                return $"[Landscapes] shader table: this game version's layout is unknown; guard {guard}.";
            try
            {
                (int namesLength, int programsLength) = Lengths();
                int next = (int)nextIdField!.GetValue(null)!;
                int used = idsByNameField!.GetValue(null) is Dictionary<string, int> ids ? ids.Count : -1;
                string size = namesLength == programsLength
                    ? namesLength.ToString()
                    : $"{namesLength} names / {programsLength} programs";
                return $"[Landscapes] shader table: {size} slots, next new name gets slot {next} "
                    + $"(slots 0-49 are the game's own; {used} named shaders registered). Guard {guard}; "
                    + $"grown {growths} time(s) since the game started.";
            }
            catch (Exception e)
            {
                return $"[Landscapes] shader table: could not be read ({e.Message}); guard {guard}.";
            }
        }
    }

    // Runs on the engine's thread before every named registration; must never throw into it.
    static void BeforeRegister(string name) => EnsureRoom(name);

    static (int Names, int Programs) Lengths() => (
        (namesField?.GetValue(null) as string[])?.Length ?? -1,
        (programsField?.GetValue(null) as ShaderProgram[])?.Length ?? -1);

    static void Bind()
    {
        if (bindAttempted) return;
        bindAttempted = true;
        Type t = typeof(ShaderRegistry);
        namesField = AccessTools.DeclaredField(t, "shaderNames");
        programsField = AccessTools.DeclaredField(t, "shaderPrograms");
        nextIdField = AccessTools.DeclaredField(t, "nextPassId");
        idsByNameField = AccessTools.DeclaredField(t, "shaderIdsByName");
        bound = namesField is { IsStatic: true } && namesField.FieldType == typeof(string[])
            && programsField is { IsStatic: true } && programsField.FieldType == typeof(ShaderProgram[])
            && nextIdField is { IsStatic: true } && nextIdField.FieldType == typeof(int)
            && idsByNameField is { IsStatic: true }
            && idsByNameField.FieldType == typeof(Dictionary<string, int>);
    }
}
