using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Terrain shadows (0.5.3-dev.17): the height map averages each 8-block cell's column tops, the
/// finer level wins, the ring follows the camera without stale cells, and every terrain program
/// declares what the renderer hands it. The GPU half (upload, the march) is only read here.
/// </summary>
public static class TerrainShadowChecks
{
    public static void Run(Check c)
    {
        CellTops(c);
        Stamping(c);
        RingFollowsTheCamera(c);
        Wiring(c);
    }

    static void CellTops(Check c)
    {
        const int gs = 64;
        var tops = new short[gs * gs];
        Array.Fill(tops, (short)-1);
        // One 8x8 cell at level 0: half its columns at y 100 (200 half blocks), half at 110.
        for (int z = 0; z < 8; z++)
            for (int x = 0; x < 8; x++)
                tops[z * gs + x] = (short)(x < 4 ? 200 : 220);
        ushort[]? cells = LodShadowHeightField.FromColumnTops(tops, gs, 1, out int side);
        c.True(cells != null && side == 8, "a level-0 section is 8 cells of 8 blocks a side");
        c.Eq(LodShadowHeightField.Encode(105f), cells![0], "a cell is the mean top of its columns");
        c.Eq((ushort)0, cells[1], "a cell with no columns is unknown");
        c.True(LodShadowHeightField.FromColumnTops(tops, gs, 16, out _) == null,
            "levels whose columns are wider than a cell give nothing");
        ushort[]? l3 = LodShadowHeightField.FromColumnTops(tops, gs, 8, out int l3Side);
        c.True(l3 != null && l3Side == 64 && l3[0] == LodShadowHeightField.Encode(100f),
            "at level 3 each column is its own cell");
        c.Eq((ushort)(105 * 16), LodShadowHeightField.Encode(105f), "heights are stored as unorm16 of height/4096");
    }

    static LodShadowHeightField Field(double x = 0, double z = 0)
    {
        var field = new LodShadowHeightField(19);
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
        LodShadowHeightField field = Field();
        field.Put(1, 2, 0, 0, Flat(32, 80f), 32);
        c.Eq(LodShadowHeightField.Encode(80f), field.ValueAt(3, 3), "a section writes its cells");
        field.Put(2, 0, 0, 0, Flat(8, 90f), 8);
        c.Eq(LodShadowHeightField.Encode(90f), field.ValueAt(3, 3), "a finer level overwrites a coarser one");
        field.Put(1, 2, 0, 0, Flat(32, 70f), 32);
        c.Eq(LodShadowHeightField.Encode(90f), field.ValueAt(3, 3), "and a coarser one never overwrites it back");
        c.Eq(LodShadowHeightField.Encode(70f), field.ValueAt(20, 20), "while it still fills the cells only it covers");
        field.Put(3, 4, 0, 0, Flat(64, 50f), 64);
        c.True(field.StampCount == 2, "sections coarser than level 3 are ignored");
    }

    static void RingFollowsTheCamera(Check c)
    {
        LodShadowHeightField field = Field();
        field.Put(1, 0, 0, 0, Flat(8, 60f), 8);
        int far = LodShadowHeightField.Size * LodShadowHeightField.CellBlocks;
        // A section exactly one ring further east lands in the same texels as the first.
        field.Put(2, 0, far, 0, Flat(8, 120f), 8);
        c.Eq(LodShadowHeightField.Encode(60f), field.ValueAt(0, 0),
            "a section outside the window is kept but not written over the cells inside it");
        // Walk the camera east until that section is inside the window and the first is not.
        field.Follow(far, 0);
        c.Eq(LodShadowHeightField.Encode(120f), field.ValueAt(LodShadowHeightField.Size, 0),
            "once the window reaches it, it is written from its stamp");
        c.Eq((ushort)0, field.ValueAt(0, 0), "and the cells that left the window read as nothing, not as stale land");
        // A partial move: the strip that enters is cleared and refilled, the strip that leaves
        // gives its texels to it without leaking its old land.
        LodShadowHeightField moving = Field();
        moving.Put(10, 0, -4000, 0, Flat(8, 33f), 8);   // cells -500..-493, inside at first
        moving.Put(11, 0, 4800, 0, Flat(8, 77f), 8);    // cells 600..607, outside at first
        moving.Put(12, 0, -2400, 0, Flat(8, 44f), 8);   // cells -300..-293, inside before and after
        c.Eq((ushort)0, moving.ValueAt(600, 0), "a section beyond the window waits");
        moving.Follow(800, 0);                           // camera cell 100: the window moves 100 cells east
        c.Eq(LodShadowHeightField.Encode(77f), moving.ValueAt(600, 0), "the strip that enters is filled from its stamps");
        c.Eq((ushort)0, moving.ValueAt(-500 + LodShadowHeightField.Size, 0),
            "and the texel the departed cell held reads as nothing for the cell that took it over");
        c.Eq(LodShadowHeightField.Encode(44f), moving.ValueAt(-300, 0), "cells that stay keep their land");
        field.Follow(far + 10, 0);
        c.Eq(LodShadowHeightField.Encode(120f), field.ValueAt(LodShadowHeightField.Size, 0),
            "a small move keeps the window where it is");
        c.True(LodShadowHeightField.ReachBlocks > 3000f && LodShadowHeightField.ReachBlocks
                < (LodShadowHeightField.Size / 2 - LodShadowHeightField.RecentreCells) * LodShadowHeightField.CellBlocks,
            "the shader's reach stays inside what the ring always holds");
    }

    static void Wiring(Check c)
    {
        string[] uniforms = ["vhShadowHeights", "vhTerrainShadowStrength", "vhShadowWrap", "vhShadowSpan", "vhShadowReach"];
        foreach ((string variant, HashSet<string> names) in FarCloudShadowChecks.UniformsByProgram())
            foreach (string uniform in uniforms)
                c.True(names.Contains(uniform), $"{variant} declares {uniform}");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        foreach (string uniform in uniforms.Where(u => u != "vhShadowHeights"))
            c.True(renderer.Contains($"prog.Uniform(\"{uniform}\"", StringComparison.Ordinal), $"the frame uniforms hand over {uniform}");
        c.True(renderer.Contains("prog.BindTexture2D(\"vhShadowHeights\", shadowHeights.TextureId, ShadowHeightsUnit)", StringComparison.Ordinal)
                && renderer.Contains("target.BindTexture2D(\"vhShadowHeights\", shadowHeights.TextureId, ShadowHeightsUnit)", StringComparison.Ordinal),
            "the height map is bound with the frame uniforms and again where the renderer re-binds its samplers");
        c.True(LodTerrainSamplerLayout.Bindings.Count(b => b.Unit == LodTerrainSamplerLayout.ShadowHeights) == 1,
            "the height map has a unit of its own");
        string finish = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
            "shaderincludes", "lodsurfacefinish.fsh"));
        int gate = finish.IndexOf("if (vhTerrainShadowStrength > 0.0", StringComparison.Ordinal);
        int read = finish.IndexOf("texture(vhShadowHeights", StringComparison.Ordinal);
        c.True(gate >= 0 && read > gate, "the shader reads the height map only behind its strength");
        c.True(CloudLook.Default.TerrainShadows > 0f, "terrain shadows are on by default");
    }
}
