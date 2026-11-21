using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Terrain shadows (0.5.3-dev.17, small ones dev.18): the coarse map averages each 8-block cell's
/// column tops and the fine map keeps the highest of each 2-block cell, the finer level wins, the
/// ring follows the camera without stale cells, and every terrain program declares what the
/// renderer hands it. The GPU half (upload, the march) is only read here.
/// </summary>
public static class TerrainShadowChecks
{
    static readonly LodShadowHeightField.Shape Coarse = LodShadowHeightField.Coarse;
    static readonly LodShadowHeightField.Shape Fine = LodShadowHeightField.Fine;

    public static void Run(Check c)
    {
        CellTops(c);
        FineTops(c);
        Stamping(c);
        RingFollowsTheCamera(c);
        Wiring(c);
        SteadyLight(c);
        LowSun(c);
        Haze(c);
        OnVanillaTerrain(c);
    }

    /// <summary>
    /// Terrain shadows on the game's own terrain (dev.45, split by caster in dev.49): the full-screen pass
    /// marches like cached terrain, runs between the game's terrain and ours, and leaves to the game the
    /// casters its far shadow map holds. scripts/vanilla-shadow-check.py runs the shader itself.
    /// </summary>
    static void OnVanillaTerrain(Check c)
    {
        string root = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons");
        string finish = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaderincludes", "lodsurfacefinish.fsh"));
        string pass = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaders", "lodvanillashadow.fsh"));
        string[] march =
        [
            "for (int vhStep = 0; vhStep < 12; vhStep++)", "float vhAlong = 12.0;", "vhAlong *= 1.45;",
            "float vhRay = yLevel + 1.5 + vhSunRise * vhAlong;", "(vhLand - vhRay) / 6.0",
            "for (int vhFineStep = 0; vhFineStep < 8; vhFineStep++)", "float vhNear = 2.0;", "vhNear *= 1.55;",
            "float vhRay = yLevel + 0.6 + vhSunRise * vhNear;", "(vhLand - vhRay) / 2.0",
            "1.0 - smoothstep(0.85 * vhShadowReach, vhShadowReach, vhFromCamera)",
            "(1.0 - smoothstep(0.85 * vhFineShadowReach, vhFineShadowReach, vhFromCamera))",
        ];
        foreach (string step in march)
            c.True(finish.Contains(step, StringComparison.Ordinal) && pass.Contains(step, StringComparison.Ordinal),
                "the game's terrain and cached terrain march their shadows alike: " + step);
        // Split by caster (dev.49, owner): a caster the game's far shadow map holds is the game's to
        // shade on its own ground; every other caster is ours. Cached terrain, which the game never
        // shades, takes every caster.
        string gameShaders = Path.Combine(GameAssemblies.GamePath, "assets", "game");
        string coords = File.ReadAllText(Path.Combine(gameShaders, "shaderincludes", "shadowcoords.vsh"));
        c.True(coords.Contains("max(0.0, len / shadowRangeFar - 0.15)", StringComparison.Ordinal)
                && coords.Contains("distanceFar = distanceFar * 2 - 0.5;", StringComparison.Ordinal)
                && coords.Contains("float len = length(worldPos);", StringComparison.Ordinal)
                && coords.Contains("max(max(0.0, 0.03 - shadowCoordsFar.x) * 10, max(0.0, shadowCoordsFar.x - 0.97) * 10)", StringComparison.Ordinal)
                && coords.Contains("max(0.0, shadowCoordsFar.z - 0.98) * 10", StringComparison.Ordinal),
            "the game still bounds and fades its far shadow map the way the split repeats it (shadowcoords.vsh)");
        c.True(pass.Contains("float far = clamp(len / vhVanillaShadowRange - 0.15, 0.0, 1.0) * 2.0 - 0.5;", StringComparison.Ordinal)
                && pass.Contains("any(lessThan(map.xy, vec2(0.03))) || any(greaterThan(map.xy, vec2(0.97))) || map.z >= 0.98", StringComparison.Ordinal)
                && pass.Contains("return vanillaDrawsChunk(at) ? 1.0 : 0.0;", StringComparison.Ordinal)
                && pass.Contains(").r > 0.5;", StringComparison.Ordinal),
            "the game holds a caster only inside its map's sampled box and in a chunk it draws");
        int casterSplits = pass.Split("vhBlock * (1.0 - vhGame)").Length - 1;
        c.True(casterSplits == 2
                && pass.Contains("vhVanillaShadowIntensity * vanillaReceives(length(worldPos))", StringComparison.Ordinal),
            "both marches split every caster they find, by how much of the game's shadow this pixel takes");
        c.True(!finish.Contains("vhVanillaShadow", StringComparison.Ordinal)
                && finish.Contains("shade = min(shade, 1.0 - vhDirectShadow * vhShadowed * vhShadowFade);", StringComparison.Ordinal),
            "cached terrain, which the game never shades, takes every caster");
        // The cloud hiding the sun at each spot weakens the terrain shadow on the game's ground exactly as
        // on cached terrain (dev.50): under thin cloud the game's side was far darker (owner's screenshots).
        string split = File.ReadAllText(Path.Combine(root, "src", "Render", "LodTerrainRenderer.VanillaShadows.cs"));
        string cloudRay = File.ReadAllText(Path.Combine(root, "assets", "dodenslandscapes", "shaderincludes", "lodcloudshadow.fsh"));
        foreach (string step in new[]
        {
            "? texelFetch(vhCloudShadowBounds, ivec2(0), 0).xy : vec2(-1.25, 11.0);",
            "vec2 vhCloudPosition = (worldPos.xz - vhCloudOrigin) / vhCloudTileSize;",
            "float vhCloudReceiver = (yLevel - vhCloudLevel) / vhCloudTileSize;",
            "vec2 vhCloudUv = (vhCloudAtReference + vhCloudProjection.w) * vhCloudProjection.z;",
            "if (all(greaterThanEqual(vhCloudUv, vec2(0.0))) && all(lessThan(vhCloudUv, vec2(1.0))))",
            "(1.0 - vhSunCloudBlocked)",
        })
            c.True(finish.Contains(step, StringComparison.Ordinal) && pass.Contains(step, StringComparison.Ordinal),
                "the game's ground and cached terrain weaken terrain shadows by the same cloud lookup: " + step);
        c.True(cloudRay.Contains("return min(-1.25, heights.x);", StringComparison.Ordinal)
                && pass.Contains("(min(-1.25, vhCloudHeights.x) - vhCloudReceiver) * vhCloudProjection.xy", StringComparison.Ordinal)
                && split.Contains("1f - Math.Max(FarCloudShadows.SeamFade, playerCover) > 0f", StringComparison.Ordinal)
                && finish.Contains("float vhCloudKeep = 1.0 - max(vhCloudShadowSeamFade, vhCloudPlayerCover) * bandWeight;", StringComparison.Ordinal),
            "the pass repeats the reference height and the seam's give-way to a solid cloud over the player");
        // dev.51: on the game's ground, as dark as the game's own shadows beside them (owner's screenshots:
        // ours 41% against the game's 52% of the lit grass), scaled by the dial relative to its default.
        string gameLight = File.ReadAllText(Path.Combine(GameAssemblies.GamePath, "assets", "game", "shaderincludes", "fogandlight.fsh"));
        c.True(gameLight.Contains("shadowIntensity * totalFar * shadowCoordsFar.w * 0.5", StringComparison.Ordinal)
                && LodTerrainRenderer.GameShadowDarkness == 0.5f
                && split.Contains("? GameShadowDarkness * Math.Clamp(capi.Render.ShaderUniforms.DropShadowIntensity, 0f, 1f)", StringComparison.Ordinal)
                && split.Contains("* TerrainShadowStrength / CloudLook.Default.TerrainShadows", StringComparison.Ordinal),
            "terrain shadows on the game's ground take the game's own shadow darkness and intensity");
        // dev.47's face shade read screen-space normals, which thin step faces got wrong: bright outlines.
        c.True(pass.Contains("outColor = vec4(vec3(vhOurs), 1.0);", StringComparison.Ordinal)
                && !pass.Contains("dFdx", StringComparison.Ordinal) && !pass.Contains("shadowMapFar", StringComparison.Ordinal),
            "the game's pixel is multiplied by the shadow alone, with no normals and no shadow map read");
        c.True(split.Contains("p.UniformMatrix(\"vhVanillaShadowMatrix\", uniforms.ToShadowMapSpaceMatrixFar);", StringComparison.Ordinal)
                && split.Contains("p.Uniform(\"vhCameraChunkX\", chunkX);", StringComparison.Ordinal)
                && split.Contains("p.Uniform(\"vhCameraChunkZ\", chunkZ);", StringComparison.Ordinal)
                && split.Contains("p.BindTexture2D(\"readinessMask\",", StringComparison.Ordinal),
            "the pass gets the game's shadow matrix, the camera's chunk as two integers and the chunk mask");
        c.True(pass.Contains("if (depth >= 1.0) discard;", StringComparison.Ordinal)
                && pass.Contains("* vhOpenSky;", StringComparison.Ordinal),
            "the sky and ground under cover are left alone");

        string renderer = File.ReadAllText(Path.Combine(root, "src", "Render", "LodTerrainRenderer.VanillaShadows.cs"));
        string main = File.ReadAllText(Path.Combine(root, "src", "Render", "LodTerrainRenderer.cs")).Replace("\r\n", "\n");
        c.True(LodTerrainRenderer.VanillaShadowsOrder > 0.37 && LodTerrainRenderer.VanillaShadowsOrder < LodTerrainRenderer.PostVanillaRenderOrder
                && renderer.Contains("EnumRenderStage.Opaque, \"dodenslandscapes-vanillashadows\"", StringComparison.Ordinal)
                && renderer.Contains("!postVanillaDepthCulling ? \"cached terrain draws before vanilla in this mode\"", StringComparison.Ordinal),
            "the pass sees only the game's terrain: after it, before ours, and only while ours draws after it");
        c.True(renderer.Contains("GL.BlendFunc(BlendingFactor.Zero, BlendingFactor.SrcColor);", StringComparison.Ordinal)
                && renderer.Contains("GL.ColorMask(true, true, true, false);", StringComparison.Ordinal)
                && renderer.Contains("GL.BlendFuncSeparate((BlendingFactorSrc)blendSrcRgb", StringComparison.Ordinal),
            "it multiplies the game's colour, leaves alpha alone and puts the blend back");
        c.True(main.Contains("        RegisterRainShaftStage();\n        RegisterVanillaShadowStage();\n", StringComparison.Ordinal)
                && main.Contains("        LoadRainShaftShaders();\n        LoadVanillaShadowShader();\n", StringComparison.Ordinal)
                && main.Contains("        UnregisterRainShaftStage();\n        UnregisterVanillaShadowStage();\n", StringComparison.Ordinal),
            "the pass is loaded with the shaders, registered with the stages and removed with them");
    }

    static void Haze(Check c)
    {
        string finish = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodsurfacefinish.fsh"));
        int haze = finish.IndexOf("terraColor.rgb = mix(terraColor.rgb, vhHazeColour, vhHaze);", StringComparison.Ordinal);
        int fade = finish.IndexOf("float fade = max(smoothstep(0.75, 1.0, dist), edgeFade);", StringComparison.Ordinal);
        c.True(haze > 0 && fade > haze,
            "distance haze is laid on before the far edge fades into Farseer's colour, so that join is unchanged");
        c.True(finish.Contains("float vhBeyond = length(worldPos.xz) - vhHazeFrom;", StringComparison.Ordinal)
                && finish.Contains("if (vhBeyond > 0.0)", StringComparison.Ordinal),
            "and it starts at nothing at the vanilla edge");
        string[] uniforms = ["vhHazeStrength", "vhHazeDistance", "vhHazeFrom", "vhHazeColour"];
        foreach ((string variant, HashSet<string> names) in FarCloudShadowChecks.UniformsByProgram())
            foreach (string uniform in uniforms)
                c.True(names.Contains(uniform), $"{variant} declares {uniform}");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        foreach (string uniform in uniforms)
            c.True(renderer.Contains($"prog.Uniform(\"{uniform}\"", StringComparison.Ordinal), $"the frame uniforms hand over {uniform}");
        CloudLook look = new CloudLook(0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.1f, 0.9f, 9f, 0.2f, 0.3f, 0.4f);
        CloudLook cloudsReset = look.WithCloudDefaults(), hazeReset = look.WithHazeDefaults();
        c.True(cloudsReset.HazeStrength == 0.9f && cloudsReset.ShadowDepth == CloudLook.Default.ShadowDepth
                && hazeReset.HazeStrength == CloudLook.Default.HazeStrength && hazeReset.ShadowDepth == 0.1f,
            "Defaults on Clouds leaves the haze alone, and Defaults on Haze leaves the clouds alone");
        c.True(look with { HazeDistanceKm = 0f } is { } tooShort && tooShort.Normalize().HazeDistanceKm == 0.5f,
            "the haze distance never falls below half a kilometre");
    }

    /// <summary>A modifier with only an ambient colour and scene brightness, at the given weights.</summary>
    static Vintagestory.API.Common.AmbientModifier Modifier(float r, float g, float b, float colourWeight,
        float scene, float sceneWeight)
    {
        var m = new Vintagestory.API.Common.AmbientModifier().EnsurePopulated();
        m.AmbientColor = Vintagestory.API.MathTools.WeightedFloatArray.New(new[] { r, g, b }, colourWeight);
        m.SceneBrightness = Vintagestory.API.MathTools.WeightedFloat.New(scene, sceneWeight);
        return m;
    }

    static void SteadyLight(Check c)
    {
        var baseModifier = Modifier(1f, 1f, 1f, 1f, 1f, 1f);
        var modifiers = new List<KeyValuePair<string, Vintagestory.API.Common.AmbientModifier>>
        {
            new("sunglow", Modifier(1f, 0.8f, 0.6f, 0.5f, 1f, 0f)),
            new("weather", Modifier(0.5f, 0.5f, 0.5f, 1f, 0.4f, 1f)),
            new("night", Modifier(0f, 0f, 0f, 0f, 0.2f, 0.25f)),
        };
        var steady = LodSteadyFogColour.SteadyAmbient(baseModifier, modifiers, new Vintagestory.API.MathTools.Vec3f());
        // By hand: sunglow takes the colour half way to (1, 0.8, 0.6) = (1, 0.9, 0.8); weather is
        // skipped; night pulls the scene a quarter of the way to 0.2 = 0.8.
        c.True(Math.Abs(steady.X - 0.8f) < 1e-5 && Math.Abs(steady.Y - 0.72f) < 1e-5 && Math.Abs(steady.Z - 0.64f) < 1e-5,
            $"distant light is the game's blend without the player's own weather ({steady.X:0.###}, {steady.Y:0.###}, {steady.Z:0.###})");
        modifiers.RemoveAt(1);
        var noWeather = LodSteadyFogColour.SteadyAmbient(baseModifier, modifiers, new Vintagestory.API.MathTools.Vec3f());
        c.True(noWeather.X == steady.X && noWeather.Y == steady.Y && noWeather.Z == steady.Z,
            "and with no weather modifier at all it is the same light");
        c.Eq(1f, LodSteadyFogColour.SteadyShadowIntensity(40f, -10f, 1f), "a high sun gives the whole intensity");
        c.Eq(0f, LodSteadyFogColour.SteadyShadowIntensity(1f, -10f, 1f), "below the game's 0.12 it is none, as the game's own fades");
        string finish = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodsurfacefinish.fsh"));
        c.True(finish.Contains("vec3 vhAmbient = mix(rgbaAmbientIn, vhSteadyAmbient, vhSteady);", StringComparison.Ordinal)
                && finish.Contains("1.05 * sunLightLevel * vhAmbient * brightnessFloorScale", StringComparison.Ordinal),
            "the shader lights far ground with the steady light and the seam with the game's own");
        string[] uniforms = ["vhSteadyAmbient", "vhSteadyShadowIntensity", "vhSteadyFrom", "vhSteadySpan"];
        foreach ((string variant, HashSet<string> names) in FarCloudShadowChecks.UniformsByProgram())
            foreach (string uniform in uniforms)
                c.True(names.Contains(uniform), $"{variant} declares {uniform}");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        foreach (string uniform in uniforms)
            c.True(renderer.Contains($"prog.Uniform(\"{uniform}\"", StringComparison.Ordinal), $"the frame uniforms hand over {uniform}");
    }

    static void LowSun(Check c)
    {
        string finish = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodsurfacefinish.fsh"));
        int start = finish.IndexOf("vec3 vhSun = normalize(sunPosition);", StringComparison.Ordinal);
        int end = finish.IndexOf("vec4 terraColor", StringComparison.Ordinal);
        string march = start >= 0 && end > start ? finish[start..end] : "";
        c.True(march.Length > 0 && !march.Contains("shadowIntensity", StringComparison.Ordinal),
            "terrain shadows follow the sun's own height, not the game's shadowIntensity, which fades at low sun and with the player's fog");
        c.True(march.Contains("(1.0 - vhSunCloudBlocked)", StringComparison.Ordinal),
            "and a cloud hiding the sun there takes them away");
    }

    static short[] EmptyColumns()
    {
        var tops = new short[64 * 64];
        Array.Fill(tops, (short)-1);
        return tops;
    }

    static void CellTops(Check c)
    {
        const int gs = 64;
        short[] tops = EmptyColumns();
        // One 8x8 cell at level 0: half its columns at y 100 (200 half blocks), half at 110.
        for (int z = 0; z < 8; z++)
            for (int x = 0; x < 8; x++)
                tops[z * gs + x] = (short)(x < 4 ? 200 : 220);
        ushort[]? cells = LodShadowHeightField.FromColumnTops(tops, gs, 1, Coarse, out int side);
        c.True(cells != null && side == 8, "a level-0 section is 8 coarse cells of 8 blocks a side");
        c.Eq(LodShadowHeightField.Encode(105f), cells![0], "a coarse cell is the mean top of its columns");
        c.Eq((ushort)0, cells[1], "a cell with no columns is unknown");
        c.True(LodShadowHeightField.FromColumnTops(tops, gs, 16, Coarse, out _) == null,
            "levels whose columns are wider than a cell give nothing");
        ushort[]? l3 = LodShadowHeightField.FromColumnTops(tops, gs, 8, Coarse, out int l3Side);
        c.True(l3 != null && l3Side == 64 && l3[0] == LodShadowHeightField.Encode(100f),
            "at level 3 each column is its own cell");
        c.Eq((ushort)(105 * 16), LodShadowHeightField.Encode(105f), "heights are stored as unorm16 of height/4096");
    }

    static void FineTops(Check c)
    {
        const int gs = 64;
        short[] tops = EmptyColumns();
        for (int z = 0; z < gs; z++)
            for (int x = 0; x < gs; x++)
                tops[z * gs + x] = 200;              // flat ground at y 100
        tops[10 * gs + 10] = 2 * 108;                // one tree: a 1-block column to its canopy at y 108
        ushort[]? fine = LodShadowHeightField.FromColumnTops(tops, gs, 1, Fine, out int side);
        c.True(fine != null && side == 32, "a level-0 section is 32 fine cells of 2 blocks a side");
        c.Eq(LodShadowHeightField.Encode(108f), fine![5 * side + 5],
            "a 1-block trunk raises its whole 2-block cell to its tree's top (the highest, not the mean)");
        c.Eq(LodShadowHeightField.Encode(100f), fine[5 * side + 6], "and the cell beside it stays at the ground");
        ushort[]? coarse = LodShadowHeightField.FromColumnTops(tops, gs, 1, Coarse, out _);
        c.True(coarse![1 * 8 + 1] < LodShadowHeightField.Encode(101f),
            "while the coarse map averages one tree away");
        c.True(LodShadowHeightField.FromColumnTops(tops, gs, 2, Fine, out _) != null
                && Fine.MaxLevel == 0,
            "the fine map takes level 0 only (the mesher asks it for nothing coarser)");
        c.True(Fine.ReachBlocks >= 900f, "the fine map reaches past where level 0 usually ends (about 930 blocks)");
    }

    static LodShadowHeightField Field(LodShadowHeightField.Shape shape, double x = 0, double z = 0)
    {
        var field = new LodShadowHeightField(19, shape);
        field.Follow(x, z);
        return field;
    }

    static ushort[] Flat(int side, float height)
    {
        var values = new ushort[side * side];
        Array.Fill(values, LodShadowHeightField.Encode(height));
        return values;
    }

    static void Stamping(Check c)
    {
        LodShadowHeightField field = Field(Coarse);
        field.Put(1, 2, 0, 0, Flat(32, 80f), 32);
        c.Eq(LodShadowHeightField.Encode(80f), field.ValueAt(3, 3), "a section writes its cells");
        field.Put(2, 0, 0, 0, Flat(8, 90f), 8);
        c.Eq(LodShadowHeightField.Encode(90f), field.ValueAt(3, 3), "a finer level overwrites a coarser one");
        field.Put(1, 2, 0, 0, Flat(32, 70f), 32);
        c.Eq(LodShadowHeightField.Encode(90f), field.ValueAt(3, 3), "and a coarser one never overwrites it back");
        c.Eq(LodShadowHeightField.Encode(70f), field.ValueAt(20, 20), "while it still fills the cells only it covers");
        field.Put(3, 4, 0, 0, Flat(64, 50f), 64);
        c.True(field.StampCount == 2, "sections coarser than the field's level are ignored");
        LodShadowHeightField fine = Field(Fine);
        fine.Put(4, 1, 0, 0, Flat(64, 50f), 64);
        c.True(fine.StampCount == 0, "the fine map ignores level 1");
    }

    static void RingFollowsTheCamera(Check c)
    {
        int size = Coarse.Size, cell = Coarse.CellBlocks;
        LodShadowHeightField field = Field(Coarse);
        field.Put(1, 0, 0, 0, Flat(8, 60f), 8);
        int far = size * cell;
        // A section exactly one ring further east lands in the same texels as the first.
        field.Put(2, 0, far, 0, Flat(8, 120f), 8);
        c.Eq(LodShadowHeightField.Encode(60f), field.ValueAt(0, 0),
            "a section outside the window is kept but not written over the cells inside it");
        field.Follow(far, 0);
        c.Eq(LodShadowHeightField.Encode(120f), field.ValueAt(size, 0),
            "once the window reaches it, it is written from its stamp");
        c.Eq((ushort)0, field.ValueAt(0, 0), "and the cells that left the window read as nothing, not as stale land");

        // A partial move: the strip that enters is cleared and refilled, the strip that leaves
        // gives its texels to it without leaking its old land.
        LodShadowHeightField moving = Field(Coarse);
        moving.Put(10, 0, -4000, 0, Flat(8, 33f), 8);   // cells -500..-493, inside at first
        moving.Put(11, 0, 4800, 0, Flat(8, 77f), 8);    // cells 600..607, outside at first
        moving.Put(12, 0, -2400, 0, Flat(8, 44f), 8);   // cells -300..-293, inside before and after
        c.Eq((ushort)0, moving.ValueAt(600, 0), "a section beyond the window waits");
        moving.Follow(800, 0);                           // camera cell 100: the window moves 100 cells east
        c.Eq(LodShadowHeightField.Encode(77f), moving.ValueAt(600, 0), "the strip that enters is filled from its stamps");
        c.Eq((ushort)0, moving.ValueAt(-500 + size, 0),
            "and the texel the departed cell held reads as nothing for the cell that took it over");
        c.Eq(LodShadowHeightField.Encode(44f), moving.ValueAt(-300, 0), "cells that stay keep their land");

        field.Follow(far + 10, 0);
        c.Eq(LodShadowHeightField.Encode(120f), field.ValueAt(size, 0), "a small move keeps the window where it is");
        foreach (LodShadowHeightField.Shape shape in new[] { Coarse, Fine })
            c.True(shape.ReachBlocks < (shape.Size / 2 - shape.RecentreCells) * shape.CellBlocks
                    && (shape.Size & (shape.Size - 1)) == 0,
                $"the shader's reach stays inside what the {shape.CellBlocks}-block ring always holds, and the ring is a power of two");
    }

    static void Wiring(Check c)
    {
        string[] uniforms = ["vhShadowHeights", "vhTerrainShadowStrength", "vhShadowWrap", "vhShadowSpan", "vhShadowReach",
            "vhFineShadowHeights", "vhSmallShadowShare", "vhFineShadowWrap", "vhFineShadowSpan", "vhFineShadowReach"];
        foreach ((string variant, HashSet<string> names) in FarCloudShadowChecks.UniformsByProgram())
            foreach (string uniform in uniforms)
                c.True(names.Contains(uniform), $"{variant} declares {uniform}");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        foreach (string uniform in uniforms.Where(u => !u.EndsWith("Heights", StringComparison.Ordinal)))
            c.True(renderer.Contains($"prog.Uniform(\"{uniform}\"", StringComparison.Ordinal), $"the frame uniforms hand over {uniform}");
        foreach ((string name, string field, string unit) in new[]
                 {
                     ("vhShadowHeights", "shadowHeights", "ShadowHeightsUnit"),
                     ("vhFineShadowHeights", "fineShadowHeights", "FineShadowHeightsUnit"),
                 })
            c.True(renderer.Contains($"prog.BindTexture2D(\"{name}\", {field}.TextureId, {unit})", StringComparison.Ordinal)
                    && renderer.Contains($"target.BindTexture2D(\"{name}\", {field}.TextureId, {unit})", StringComparison.Ordinal),
                $"{name} is bound with the frame uniforms and again where the renderer re-binds its samplers");
        c.True(LodTerrainSamplerLayout.Bindings.Count(b => b.Unit == LodTerrainSamplerLayout.ShadowHeights) == 1
                && LodTerrainSamplerLayout.Bindings.Count(b => b.Unit == LodTerrainSamplerLayout.FineShadowHeights) == 1,
            "each height map has a unit of its own");
        string finish = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodsurfacefinish.fsh"));
        int gate = finish.IndexOf("if (vhTerrainShadowStrength > 0.0", StringComparison.Ordinal);
        int read = finish.IndexOf("texture(vhShadowHeights", StringComparison.Ordinal);
        c.True(gate >= 0 && read > gate, "the shader reads the coarse map only behind its strength");
        int fineGate = finish.IndexOf("if (vhSmallShadowShare > vhShadowed", StringComparison.Ordinal);
        int fineRead = finish.IndexOf("texture(vhFineShadowHeights", StringComparison.Ordinal);
        c.True(fineGate > gate && fineRead > fineGate, "and the fine map only behind both strengths");
        c.True(CloudLook.Default.TerrainShadows > 0f && CloudLook.Default.SmallShadows > 0f,
            "terrain shadows and small ones are on by default");
    }
}
