using System.Globalization;

namespace VintageHorizons;

public partial class LodTerrainRenderer
{
    enum ShadowPrepareBranch { Disabled, BelowClamp, Evaluated }
    enum ShadowBindOutcome { Off, NoPlayer, FloorOnlyUnprepared, FloorOnlyInactive, FloorOnlyNoFallback, BoundFull, RolledBack }
    enum ShadowLodOutcome
    {
        FailedOrNoShader, Disabled, NoMirrorOrSections, NoRetention, SunBelowFloor,
        Cached, MatrixFailed, NoDrawer, NoSectionsAdded, BuilderFailed, Built
    }
    enum ShadowProgramPass { Unknown, ChunkOpaque, ChunkTopSoil, ChunkTransparent, ChunkLiquid, EntityAnimated, Instanced, Standard }

    struct LowSunShadowProbe
    {
        internal PrepareState Prepare;
        internal BindState Bind;
        internal LodState Lod;

        internal struct PrepareState
        {
            internal long Frame;
            internal ShadowPrepareBranch Branch;
            internal bool SessionOn, Effective, SunSelected, ClampActive, VanillaInjectionReady, AmbientFieldReady,
                AllowAmbientHold, WeatherSuppressesStock, HoldApplied;
            internal float Strength, RawSunY, ApparentSunY, ShadowSunY, SunLight, MoonLight, Emergence,
                StockAmbientDrop, FogPenalty, ServerFogPenalty, SteadyBlend, WeatherFreeIntensity, AppliedFloor;
            internal int ShadowQuality, PatchedPrograms;
        }

        internal struct BindState
        {
            internal long Frame, FarDoneFrame, NearDoneFrame;
            internal ShadowProgramPass Pass;
            internal ShadowBindOutcome Outcome;
            internal int ProgramId, LiveCascades, RequiredCascades;
            internal float ShaderDropShadow, BoundLowSunFloor, DirectShadow, ShadowRangeFar, CastReach,
                DiscAlphaDeg, DiscRadiusDeg;
            internal bool VanillaShadowsOn, LowSun3d, HasVanillaMatrix, Lod3dReady, HorizonReady;
        }

        internal struct LodState
        {
            internal long Frame, Builds, AgeMs;
            internal ShadowLodOutcome Outcome;
            internal bool LowSunMode, Valid, SunLocked;
            internal float SunY;
            internal int Sections;
        }
    }

    LowSunShadowProbe shadowProbe = new()
    {
        Prepare = { Frame = -1, RawSunY = float.NaN, ApparentSunY = float.NaN, ShadowSunY = float.NaN },
        Bind = { Frame = -1, FarDoneFrame = -1, NearDoneFrame = -1 },
        Lod = { Frame = -1, SunY = float.NaN, AgeMs = -1 }
    };

    static ShadowProgramPass GetShadowProgramPass(string? passName) => passName switch
    {
        "chunkopaque" => ShadowProgramPass.ChunkOpaque,
        "chunktopsoil" => ShadowProgramPass.ChunkTopSoil,
        "chunktransparent" => ShadowProgramPass.ChunkTransparent,
        "chunkliquid" => ShadowProgramPass.ChunkLiquid,
        "entityanimated" => ShadowProgramPass.EntityAnimated,
        "instanced" => ShadowProgramPass.Instanced,
        "standard" => ShadowProgramPass.Standard,
        _ => ShadowProgramPass.Unknown
    };

    bool CaptureShadowBind(ShadowProgramPass pass) =>
        pass is ShadowProgramPass.ChunkOpaque or ShadowProgramPass.ChunkTopSoil
        || shadowProbe.Bind.Frame != frameCounter
        || shadowProbe.Bind.Pass is not (ShadowProgramPass.ChunkOpaque or ShadowProgramPass.ChunkTopSoil);

    internal string FormatShadowProbe()
    {
        ref readonly var p = ref shadowProbe.Prepare;
        ref readonly var b = ref shadowProbe.Bind;
        ref readonly var l = ref shadowProbe.Lod;
        return string.Create(CultureInfo.InvariantCulture,
            $"prepare frame={p.Frame} currentFrame={frameCounter} branch={p.Branch} sessionOn={p.SessionOn} strength={p.Strength:F2} effective={p.Effective}"
            + $" rawSunDeg={SunDegrees(p.RawSunY)} apparentSunDeg={SunDegrees(p.ApparentSunY)} shadowSunDeg={SunDegrees(p.ShadowSunY)}"
            + $" sunLight={p.SunLight:F3} moonLight={p.MoonLight:F3} sunSelected={p.SunSelected} clampActive={p.ClampActive} emergence={p.Emergence:F3}"
            + $" shadowQuality={p.ShadowQuality} vanillaInjectionReady={p.VanillaInjectionReady} patchedPrograms={p.PatchedPrograms}"
            + $" ambientFieldReady={p.AmbientFieldReady} allowAmbientHold={p.AllowAmbientHold} stockAmbientDrop={p.StockAmbientDrop:F3}"
            + $" fogPenalty={p.FogPenalty:F3} serverFogPenalty={p.ServerFogPenalty:F3} steadyBlend={p.SteadyBlend:F3}"
            + $" weatherFreeIntensity={p.WeatherFreeIntensity:F3} weatherSuppressesStock={p.WeatherSuppressesStock}"
            + $" appliedFloor={p.AppliedFloor:F3} holdApplied={p.HoldApplied}\n"
            + $"bind frame={b.Frame} outcome={b.Outcome} pass={b.Pass.ToString().ToLowerInvariant()} programId={b.ProgramId}"
            + $" farDoneFrame={b.FarDoneFrame} nearDoneFrame={b.NearDoneFrame} liveCascades={b.LiveCascades} requiredCascades={b.RequiredCascades}"
            + $" shaderDropShadow={b.ShaderDropShadow:F3} boundLowSunFloor={b.BoundLowSunFloor:F3} vanillaShadowsOn={b.VanillaShadowsOn} lowSun3d={b.LowSun3d}"
            + $" directShadow={b.DirectShadow:F3} shadowRangeFar={b.ShadowRangeFar:F1} hasVanillaMatrix={b.HasVanillaMatrix} castReach={b.CastReach:F1}"
            + $" lod3dReady={b.Lod3dReady} horizonReady={b.HorizonReady} discAlphaDeg={b.DiscAlphaDeg:F3} discRadiusDeg={b.DiscRadiusDeg:F3}\n"
            + $"lod frame={l.Frame} outcome={l.Outcome} lowSunMode={l.LowSunMode} sunDeg={SunDegrees(l.SunY)}"
            + $" valid={l.Valid} SunLocked={(l.SunLocked ? "true" : "false")} sections={l.Sections} builds={l.Builds} ageMs={l.AgeMs}");
    }

    static string SunDegrees(float y) => float.IsFinite(y)
        ? (MathF.Asin(Math.Clamp(y, -1f, 1f)) * (180f / MathF.PI)).ToString("F2", CultureInfo.InvariantCulture)
        : "n/a";
}
