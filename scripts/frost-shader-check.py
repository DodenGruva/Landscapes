"""Usage: python scripts/frost-shader-check.py REPO GAME

1. Compile and link every terrain AND water program (lodterrain* and lodwater*) on real
   OpenGL (hidden context via the game's Lib/glfw3.dll; no game process starts), expanding
   #includes once each as Vintage Story does.
2. Execute the actual mapped-frost, unmapped-frost, and page-flag decoding GLSL blocks
   extracted from lodsurfacecolor.fsh and lodterrainbody.fsh on the GPU for packed, unpacked,
   and VH_WATER_SURFACE paths, verifying:
   - Packed path decodes real tintPages blue flag bits (bit 1 = frostable, bit 2 = unmapped)
     for Slot 0 (flags=0), Slot 1 (flags=6), and mapped leaves (flags=3).
   - Birch Jan 1 rows 4 (B=2/255) and 9 (B=0/255) lift cleanly to neutral silver-white
     matching vanilla (no yellow-green blotches from dividing by zero blue).
   - Untinted vhCob overlays blended after mapped frost keep their exact RGB (no 50x blow-out).
   - Unmapped frostable slot 1 matches vanilla's luminance frost at both full cold (w=1.0)
     and partial cold (w=0.25) identically on packed and unpacked paths, and clamps <= 1.0.
   - Unpacked vertex-to-fragment triangle interpolation with differing vertex values
     (alpha=0.2, w=1.0) vs (alpha=1.0, w=0.2) interpolates alpha*w linearly to midpoint 0.20
     (not 0.36) while carrying rawAlpha separately for unmapped luminance lift.
   - VH_WATER_SURFACE blocks frost via its preprocessor guard even with band=0, translucent=false,
     preserving both RGB and alpha.
   - SlotNone, observed snow (band=3), water (band=1 / translucent), and warm weather (w=0)
     are never altered by frost.
"""
import ctypes as C
import importlib.util
import re
import sys
from pathlib import Path

repo = Path(sys.argv[1])
game = Path(sys.argv[2])
spec = importlib.util.spec_from_file_location("harness", repo / "scripts" / "rain-curtain-check.py")
h = importlib.util.module_from_spec(spec)
spec.loader.exec_module(h)

ours = repo / "VintageHorizons/assets/dodenslandscapes"
theirs = game / "assets/game/shaderincludes"


def expand(source, seen=None):
    seen = set() if seen is None else seen

    def one(m):
        name = m[1]
        if name in seen:
            return ""
        seen.add(name)
        path = ours / "shaderincludes" / name
        if not path.exists():
            path = theirs / name
        return expand(path.read_text(), seen)

    return re.sub(r'^\s*#include (\S+)\s*$', one, source, flags=re.MULTILINE)


def extract_block(text, start_marker, end_marker):
    i = text.index(start_marker)
    j = text.index(end_marker, i)
    return text[i:j]


gl = h.GL(game)
try:
    version = C.c_char_p(gl.fn("GetString", C.c_char_p, C.c_uint)(0x1F02)).value
    renderer = C.c_char_p(gl.fn("GetString", C.c_char_p, C.c_uint)(0x1F01)).value
    print("OpenGL", version.decode(), "/", renderer.decode())

    # 1. Compile and link every lodterrain* and lodwater* shader program.
    names = sorted(
        {p.stem for p in (ours / "shaders").glob("lodterrain*.vsh")}
        | {p.stem for p in (ours / "shaders").glob("lodwater*.vsh")}
    )
    assert "lodterrain" in names and "lodterrainpacked" in names
    assert "lodwater" in names and "lodwateroit" in names and "lodwaterdepth" in names
    for name in names:
        vsh = expand((ours / "shaders" / (name + ".vsh")).read_text())
        fsh = expand((ours / "shaders" / (name + ".fsh")).read_text())
        if name == "lodwateroit":
            fsh = re.sub(r'(#version[^\n]*\n)', r'\1#define USEOIT 1\n', fsh, count=1)
        try:
            gl.program(vsh, fsh)
            print(f"  {name}: compiled and linked")
        except AssertionError as e:
            print(f"  {name}: FAILED\n{str(e)[:3000]}")
            raise

    # 2. Extract the live flag-decode, mapped-frost, unmapped-frost, snow-texture, snow-prediction,
    #    sub-block vertex decode, and linear-noise blocks.
    inputs_src = (ours / "shaderincludes/lodfragmentinputs.fsh").read_text()
    vsurf_src = (ours / "shaderincludes/lodvertexsurface.vsh").read_text()
    vbody_src = (ours / "shaderincludes/lodterrainbody.vsh").read_text()
    subblock_src = (ours / "shaderincludes/lodsubblock.vsh").read_text()
    surf_src = (ours / "shaderincludes/lodsurfacecolor.fsh").read_text()
    body_src = (ours / "shaderincludes/lodterrainbody.fsh").read_text()

    noise_funcs_block = extract_block(
        inputs_src,
        "float vhValueNoise(vec3 p)",
        "#ifdef VH_PACKED",
    )
    snow_predict_block = extract_block(
        surf_src,
        "    bool vhUsePredictedSnow = false;",
        "    vec4 vhClimateSample = vec4(0.0);",
    )
    packed_flag_block = extract_block(
        surf_src,
        "    vec4 vhPageRow = tintPages[vhSlot];",
        "        float vhFrostAdjusted =",
    )
    mapped_block = extract_block(
        surf_src,
        "    vec3 vhSurfaceTint = tint;",
        "#ifdef VH_PACKED\n    vec3 vhBaseRgb",
    )
    unmapped_block = extract_block(
        body_src,
        "    if (!translucent && band != 1 && !vhFullSnowCover && vhFrostUnmapped",
        "    if (!translucent && !vhObservedSnowTop",
    )
    vtx_encode_block = extract_block(
        vsurf_src,
        "            float frostAlpha = max(0.0, frostNoise);",
        "        }\n    }\n\n    // The climate field",
    )
    hash_funcs_block = extract_block(
        body_src,
        "uint vhRotl(uint x, uint r)",
        "#endif\n#endif\nvoid main()",
    )
    snow_and_band_block = extract_block(
        body_src,
        "    vec3 vhSnowColor =",
        "    // Water is a smooth surface;",
    )
    subblock_profile_fn = extract_block(
        subblock_src,
        "const int VH_SUBBLOCK_COUNT =",
        "// Restores the tagged field",
    )
    assert "vhY1 = vhFace < 2u ? vhY0 : float(vhHeights >> 16u) * 0.25;" in vbody_src
    assert "((vhCapXor & 0x8000u) != 0u ? 1 : 0)" in vbody_src and "((vhCapXor & 0x4000u) != 0u ? 2 : 0)" in vbody_src

    assert "frostedTint / max(tint" not in body_src, "old zero-dividing frost ratio must be removed"
    assert "frostedTint = mix(vhSurfaceTint, vec3(1.0), vhFrostBlend);" in mapped_block
    assert "vhValueNoiseLinear(terrainPos)" in surf_src
    assert "vhLuma + vhFrostAlpha * 0.2" in unmapped_block
    assert "unmappedFrost ? -frostBlend : frostBlend" in vtx_encode_block
    assert "vec3(0.93, 0.94, 0.97)" not in body_src, "legacy hardcoded snow RGB must be removed"

    fullscreen_vsh = """#version 330 core
void main() {
    vec2 c = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
}
"""

    # Packed fragment program: decodes real tintPages[vhSlot].b flags (0=SlotNone, 6=Slot1, 3=mapped leaves)
    packed_fsh = f"""#version 330 core
#define VH_PACKED 1
uniform sampler2D uBase;
uniform sampler2D uTint;
uniform sampler2D uFrost;
uniform sampler2D uCob;
uniform vec4 tintPages[4];
layout(location = 0) out vec4 outRgba;
void main() {{
    ivec2 at = ivec2(gl_FragCoord.xy);
    vec4 p0 = texelFetch(uBase, at, 0);
    vec4 p1 = texelFetch(uTint, at, 0);
    vec4 p2 = texelFetch(uFrost, at, 0);
    vec4 vhCob = texelFetch(uCob, at, 0);
    int vhSlot = int(p0.a + 0.5);
    int band = int(p2.z + 0.5);
    bool translucent = p2.w > 0.5;
    bool vhHaveClimate = true;
    bool vhUsePredictedSnow = false;
    float vhPredictedSnow = 0.0;
    float vhFrostAlpha = 0.0;
    float vhFrostBlend = 0.0;
    vec3 tint = p1.rgb;
{packed_flag_block}
        vhFrostAlpha = max(0.0, p2.x);
        vhFrostBlend = vhFrostAlpha * clamp(p2.y, 0.0, 1.0);
    }}
{mapped_block}
    vec3 albedo = p0.rgb * vhSurfaceTint;
    albedo = mix(albedo, vhCob.rgb, vhCob.a);
{unmapped_block}
    outRgba = vec4(albedo, p1.a);
}}
"""

    # Unpacked fragment program: decodes frostAtVertex encoded identically to lodvertexsurface.vsh
    unpacked_fsh = f"""#version 330 core
uniform sampler2D uBase;
uniform sampler2D uTint;
uniform sampler2D uFrost;
uniform sampler2D uCob;
uniform vec4 tintPages[4];
layout(location = 0) out vec4 outRgba;
void main() {{
    ivec2 at = ivec2(gl_FragCoord.xy);
    vec4 p0 = texelFetch(uBase, at, 0);
    vec4 p1 = texelFetch(uTint, at, 0);
    vec4 p2 = texelFetch(uFrost, at, 0);
    vec4 vhCob = texelFetch(uCob, at, 0);
    int slot = int(p0.a + 0.5);
    int band = int(p2.z + 0.5);
    bool translucent = p2.w > 0.5;
    bool vhUsePredictedSnow = false;
    float vhPredictedSnow = 0.0;
    vec3 tint = p1.rgb;
    vec2 frostAtVertex = vec2(0.0);
    int materialFlags = int(tintPages[slot].b * 255.0 + 0.5);
    if ((materialFlags & 2) != 0) {{
        float frostNoise = p2.x;
        float hereTemp = 0.333 - clamp(p2.y, 0.0, 1.0) / 15.0;
        if (p2.y > 0.0) {{
{vtx_encode_block}
        }}
    }}
{mapped_block}
    vec3 albedo = p0.rgb * vhSurfaceTint;
    albedo = mix(albedo, vhCob.rgb, vhCob.a);
{unmapped_block}
    outRgba = vec4(albedo, p1.a);
}}
"""

    # VH_WATER_SURFACE frost-guard test: isolates #ifndef VH_WATER_SURFACE (passes band=0,
    # translucent=false so only the preprocessor guard blocks frost; production water opacity
    # is unchanged and separate).
    water_fsh = f"""#version 330 core
#define VH_WATER_SURFACE 1
uniform sampler2D uBase;
uniform sampler2D uTint;
uniform sampler2D uFrost;
layout(location = 0) out vec4 outRgba;
void main() {{
    ivec2 at = ivec2(gl_FragCoord.xy);
    vec4 p0 = texelFetch(uBase, at, 0);
    vec4 p1 = texelFetch(uTint, at, 0);
    vec4 p2 = texelFetch(uFrost, at, 0);
    vec2 frostAtVertex = vec2(p2.x, p2.x * p2.y);
    int band = 0;
    bool translucent = false;
    bool vhUsePredictedSnow = false;
    float vhPredictedSnow = 0.0;
    vec3 tint = p1.rgb;
{mapped_block}
    outRgba = vec4(p0.rgb * vhSurfaceTint, p1.a);
}}
"""

    prog_packed = gl.program(fullscreen_vsh, packed_fsh)
    prog_unpacked = gl.program(fullscreen_vsh, unpacked_fsh)
    prog_water = gl.program(fullscreen_vsh, water_fsh)

    # Real triangle vertex-to-fragment interpolation program for unpacked frostAtVertex
    interp_vsh = f"""#version 330 core
uniform vec4 tintPages[4];
uniform int uSlot;
out vec2 frostAtVertex;
void main() {{
    // Fullscreen-covering quad as 2 triangles across x in [-1, 1]:
    // left edge (x=-1) has (noise=0.2, w=1.0), right edge (x=+1) has (noise=1.0, w=0.2).
    const vec2 pos[6] = vec2[6](
        vec2(-1.0, -1.0), vec2(1.0, -1.0), vec2(1.0, 1.0),
        vec2(-1.0, -1.0), vec2(1.0, 1.0), vec2(-1.0, 1.0)
    );
    vec2 p = pos[gl_VertexID];
    bool right = p.x > 0.0;
    float frostNoise = right ? 1.0 : 0.2;
    float w = right ? 0.2 : 1.0;
    float hereTemp = 0.333 - w / 15.0;
    int materialFlags = int(tintPages[uSlot].b * 255.0 + 0.5);
    frostAtVertex = vec2(0.0);
    if ((materialFlags & 2) != 0) {{
{vtx_encode_block}
    }}
    gl_Position = vec4(p, 0.0, 1.0);
}}
"""
    interp_fsh = f"""#version 330 core
in vec2 frostAtVertex;
layout(location = 0) out vec4 outRgba;
void main() {{
    const bool translucent = false;
    const int band = 0;
    bool vhUsePredictedSnow = false;
    float vhPredictedSnow = 0.0;
    vec3 tint = vec3(0.0, 0.0, 0.0);
{mapped_block}
    vec3 albedo = vec3(1.0) * vhSurfaceTint;
{unmapped_block}
    outRgba = vec4(albedo, frostAtVertex.x);
}}
"""
    prog_interp = gl.program(interp_vsh, interp_fsh)

    # Page table matching LodTintRegistry:
    # slot 0: SlotNone (flags = 0)
    # slot 1: SlotFrostableUnmapped (flags = 2 | 4 = 6)
    # slot 2: mapped frostable leaves (flags = 1 | 2 = 3)
    # slot 3: mapped non-frostable (flags = 0)
    page_rows = [
        (1.0, 1.0, 0.0 / 255.0, 1.0),
        (1.0, 1.0, 6.0 / 255.0, 1.0),
        (0.0, 0.0, 3.0 / 255.0, 1.0),
        (0.0, 0.0, 0.0 / 255.0, 1.0),
    ]
    page_arr = (C.c_float * 16)(*[x for row in page_rows for x in row])

    base_leaf = (159 / 255.0, 159 / 255.0, 159 / 255.0)
    birch_r4 = (83 / 255.0, 51 / 255.0, 2 / 255.0)
    birch_r9 = (78 / 255.0, 46 / 255.0, 0 / 255.0)
    wood_rgb = (160 / 255.0, 100 / 255.0, 60 / 255.0)
    blossom_rgb = (245 / 255.0, 240 / 255.0, 245 / 255.0)
    cob_rgb = (120 / 255.0, 70 / 255.0, 40 / 255.0)

    grass_base = (0.45, 0.55, 0.40)
    grass_tint = (0.42, 0.62, 0.24)
    bright_leaf = (0.92, 0.92, 0.92)

    def exp_mapped(base, tint, fa, fw):
        f = max(0.0, fa * fw)
        return tuple(base[i] * (tint[i] * (1.0 - f) + f) for i in range(3))

    def exp_unmapped(base, fa, fw):
        f = max(0.0, min(1.0, fa * fw))
        luma = sum(base) / 3.0
        target = min(luma + fa * 0.2, 1.0)
        return tuple(base[i] * (1.0 - f) + target * f for i in range(3))

    # (name, slot, baseRgb, tintRgba, frostNoise, frostW, band, translucent, cobRgba, expectedRgb)
    cases = [
        ("birch_jan1_row4_b2", 2, base_leaf, (*birch_r4, 1.0), 0.75, 1.0, 0, False, (0, 0, 0, 0), exp_mapped(base_leaf, birch_r4, 0.75, 1.0)),
        ("birch_jan1_row9_b0", 2, base_leaf, (*birch_r9, 1.0), 0.75, 1.0, 0, False, (0, 0, 0, 0), exp_mapped(base_leaf, birch_r9, 0.75, 1.0)),
        ("grass_unclamped_peak", 2, grass_base, (*grass_tint, 1.0), 1.35, 1.0, 0, False, (0, 0, 0, 0), exp_mapped(grass_base, grass_tint, 1.35, 1.0)),
        ("birch_unclamped_peak", 2, base_leaf, (*birch_r9, 1.0), 1.35, 1.0, 0, False, (0, 0, 0, 0), exp_mapped(base_leaf, birch_r9, 1.35, 1.0)),
        ("bright_leaf_unclamped_peak", 2, bright_leaf, (0.95, 0.95, 0.95, 1.0), 1.35, 1.0, 0, False, (0, 0, 0, 0), exp_mapped(bright_leaf, (0.95, 0.95, 0.95), 1.35, 1.0)),
        ("cob_over_zero_blue", 2, base_leaf, (*birch_r9, 1.0), 0.75, 1.0, 0, False, (*cob_rgb, 1.0), cob_rgb),
        ("cob_over_unclamped_peak", 2, base_leaf, (*birch_r9, 1.0), 1.35, 1.0, 0, False, (*cob_rgb, 1.0), cob_rgb),
        ("slot1_unmapped_full_cold", 1, wood_rgb, (1, 1, 1, 1.0), 0.75, 1.0, 0, False, (0, 0, 0, 0), exp_unmapped(wood_rgb, 0.75, 1.0)),
        ("slot1_unmapped_partial_cold", 1, wood_rgb, (1, 1, 1, 1.0), 0.75, 0.25, 0, False, (0, 0, 0, 0), exp_unmapped(wood_rgb, 0.75, 0.25)),
        ("slot1_unmapped_bright_clamp", 1, blossom_rgb, (1, 1, 1, 1.0), 2.0, 1.0, 0, False, (0, 0, 0, 0), exp_unmapped(blossom_rgb, 2.0, 1.0)),
        ("slot0_none_unchanged", 0, wood_rgb, (1, 1, 1, 1.0), 0.75, 1.0, 0, False, (0, 0, 0, 0), wood_rgb),
        ("slot3_nonfrostable_mapped", 3, base_leaf, (*birch_r9, 1.0), 0.75, 1.0, 0, False, (0, 0, 0, 0), tuple(base_leaf[i] * birch_r9[i] for i in range(3))),
        ("snow_band3_exempt_mapped", 2, base_leaf, (*birch_r9, 1.0), 0.75, 1.0, 3, False, (0, 0, 0, 0), tuple(base_leaf[i] * birch_r9[i] for i in range(3))),
        ("snow_band3_exempt_slot1", 1, wood_rgb, (1, 1, 1, 1.0), 0.75, 1.0, 3, False, (0, 0, 0, 0), wood_rgb),
        ("water_band1_exempt", 2, (0.2, 0.4, 0.7), (0.6, 0.8, 1.0, 0.66), 0.75, 1.0, 1, True, (0, 0, 0, 0), (0.12, 0.32, 0.7)),
        ("warm_mapped_no_frost", 2, base_leaf, (*birch_r9, 1.0), 0.75, 0.0, 0, False, (0, 0, 0, 0), tuple(base_leaf[i] * birch_r9[i] for i in range(3))),
        ("warm_slot1_no_frost", 1, wood_rgb, (1, 1, 1, 1.0), 0.75, 0.0, 0, False, (0, 0, 0, 0), wood_rgb),
    ]

    width = len(cases)
    height = 1

    def pack_tex(vals):
        data = (C.c_float * (width * 4))(*[x for row in vals for x in row])
        tid = C.c_uint()
        gl.fn("GenTextures", None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(tid))
        gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, tid)
        gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, 0x2801, 0x2600)
        gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, 0x2800, 0x2600)
        gl.fn("TexImage2D", None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
              C.c_uint, C.c_uint, C.c_void_p)(0x0DE1, 0, 0x8814, width, height, 0, 0x1908, 0x1406, data)
        return tid

    t_base = pack_tex([(*c[2], float(c[1])) for c in cases])
    t_tint = pack_tex([c[3] for c in cases])
    t_frost = pack_tex([(c[4], c[5], float(c[6]), 1.0 if c[7] else 0.0) for c in cases])
    t_cob = pack_tex([c[8] for c in cases])

    out_tex = C.c_uint()
    gl.fn("GenTextures", None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(out_tex))
    gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, out_tex)
    gl.fn("TexImage2D", None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
          C.c_uint, C.c_uint, C.c_void_p)(0x0DE1, 0, 0x8814, width, height, 0, 0x1908, 0x1406, None)

    fbo = C.c_uint()
    gl.fn("GenFramebuffers", None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(fbo))
    gl.fn("BindFramebuffer", None, C.c_uint, C.c_uint)(0x8D40, fbo)
    gl.fn("FramebufferTexture2D", None, C.c_uint, C.c_uint, C.c_uint, C.c_uint, C.c_int)(
        0x8D40, 0x8CE0, 0x0DE1, out_tex, 0)
    assert gl.fn("CheckFramebufferStatus", C.c_uint, C.c_uint)(0x8D40) == 0x8CD5

    vao = C.c_uint()
    gl.fn("GenVertexArrays", None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(vao))
    gl.fn("BindVertexArray", None, C.c_uint)(vao)
    gl.fn("Viewport", None, C.c_int, C.c_int, C.c_int, C.c_int)(0, 0, width, height)

    def run_prog(prog):
        gl.fn("UseProgram", None, C.c_uint)(prog)
        loc_pages = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog, b"tintPages")
        if loc_pages >= 0:
            gl.fn("Uniform4fv", None, C.c_int, C.c_int, C.POINTER(C.c_float))(loc_pages, 4, page_arr)
        for unit, (uname, tex) in enumerate([("uBase", t_base), ("uTint", t_tint), ("uFrost", t_frost), ("uCob", t_cob)]):
            loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog, uname.encode())
            if loc >= 0:
                gl.fn("ActiveTexture", None, C.c_uint)(0x84C0 + unit)
                gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, tex)
                gl.fn("Uniform1i", None, C.c_int, C.c_int)(loc, unit)
        gl.fn("DrawArrays", None, C.c_uint, C.c_int, C.c_int)(0x0004, 0, 3)
        buf = (C.c_float * (width * 4))()
        gl.fn("ReadPixels", None, C.c_int, C.c_int, C.c_int, C.c_int, C.c_uint, C.c_uint, C.c_void_p)(
            0, 0, width, height, 0x1908, 0x1406, buf)
        return [(buf[i * 4], buf[i * 4 + 1], buf[i * 4 + 2], buf[i * 4 + 3]) for i in range(width)]

    got_packed = run_prog(prog_packed)
    got_unpacked = run_prog(prog_unpacked)
    got_water = run_prog(prog_water)

    for idx, case in enumerate(cases):
        name, _, _, tint_rgba, _, _, _, _, _, expected = case
        gp = got_packed[idx]
        gu = got_unpacked[idx]
        err_p = max(abs(gp[c] - expected[c]) for c in range(3))
        err_u = max(abs(gu[c] - expected[c]) for c in range(3))
        diff_pu = max(abs(gp[c] - gu[c]) for c in range(3))
        assert err_p < 1e-4, f"{name} packed mismatch: got={gp} expected={expected}"
        assert err_u < 1e-4, f"{name} unpacked mismatch: got={gu} expected={expected}"
        assert diff_pu < 1e-5, f"{name} packed/unpacked diverged: packed={gp} unpacked={gu}"
        if name.startswith("birch_jan1"):
            assert gp[2] > 0.45, f"{name} blue channel still collapsed: {gp}"
        if name == "slot1_unmapped_bright_clamp":
            assert max(gp[:3]) <= 1.0 + 1e-6, f"{name} exceeded 1.0: {gp}"
        if name == "water_band1_exempt":
            gw = got_water[idx]
            err_w = max(abs(gw[c] - expected[c]) for c in range(3))
            assert err_w < 1e-4, f"VH_WATER_SURFACE altered water RGB: got={gw} expected={expected}"
            assert abs(gw[3] - tint_rgba[3]) < 1e-5, f"VH_WATER_SURFACE altered alpha: got={gw[3]} expected={tint_rgba[3]}"
        print(f"  fixture {name}: ok (RGB={tuple(round(v * 255, 1) for v in gp[:3])})")

    # 3. Verify unpacked vertex-to-fragment interpolation on a real 3x1 quad:
    #    left (alpha=0.2, w=1.0 -> blend=0.2) to right (alpha=1.0, w=0.2 -> blend=0.2).
    #    Midpoint pixel must read mapped blend = 0.20 (NOT 0.36) and rawAlpha = 0.60!
    interp_w = 3
    interp_tex = C.c_uint()
    gl.fn("GenTextures", None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(interp_tex))
    gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, interp_tex)
    gl.fn("TexImage2D", None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
          C.c_uint, C.c_uint, C.c_void_p)(0x0DE1, 0, 0x8814, interp_w, 1, 0, 0x1908, 0x1406, None)
    gl.fn("FramebufferTexture2D", None, C.c_uint, C.c_uint, C.c_uint, C.c_uint, C.c_int)(
        0x8D40, 0x8CE0, 0x0DE1, interp_tex, 0)
    gl.fn("Viewport", None, C.c_int, C.c_int, C.c_int, C.c_int)(0, 0, interp_w, 1)
    gl.fn("UseProgram", None, C.c_uint)(prog_interp)
    gl.fn("Uniform4fv", None, C.c_int, C.c_int, C.POINTER(C.c_float))(
        gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog_interp, b"tintPages"), 4, page_arr)
    gl.fn("Uniform1i", None, C.c_int, C.c_int)(
        gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog_interp, b"uSlot"), 2)
    gl.fn("DrawArrays", None, C.c_uint, C.c_int, C.c_int)(0x0004, 0, 6)
    ibuf = (C.c_float * (interp_w * 4))()
    gl.fn("ReadPixels", None, C.c_int, C.c_int, C.c_int, C.c_int, C.c_uint, C.c_uint, C.c_void_p)(
        0, 0, interp_w, 1, 0x1908, 0x1406, ibuf)
    mid_blend, mid_alpha = ibuf[4], ibuf[7]
    assert abs(mid_blend - 0.20) < 1e-4, f"unpacked midpoint blend drifted from 0.20: got={mid_blend}"
    assert abs(mid_alpha - 0.60) < 1e-4, f"unpacked midpoint rawAlpha drifted from 0.60: got={mid_alpha}"
    print(f"  fixture unpacked_triangle_interp: ok (midpoint blend={mid_blend:.4f}, rawAlpha={mid_alpha:.4f})")

    # 4. Execute the live snow texture & vhObservedSnowTop GLSL block extracted from lodterrainbody.fsh
    #    on real OpenGL, verifying:
    #    - Upward band=3 swaps to vhSnowTextureSlot (even when vhBlockSlot=-1), hashes y+1 for
    #      snowlayer-1 alternates, divides by snow row-2 mean and multiplies by vhSnowAlbedo -> exact texel!
    #    - Upward band=3 with vhSnowTextureSlot=0 skips ground texture fetch and keeps vhSnowAlbedo with vhTextureShown=0.
    #    - Upward band=3 with vhSnowAlbedo=(0,0,0) falls back to (0.898, 0.896, 0.974) (never black).
    #    - Downward band=3 (normal.y=-1, vhFaceAxis=1) stays on ground slot (never snow).
    #    - Vertical wall band=3 (normal.y=1e-5, vhFaceAxis=2, AND VH_PURE_SOLID vhFaceAxis=1) stays off snow.
    #    - Partial altitude snow (band=0, vhSnowMix=0.5) scales ground textureAmount and vhTextureShown by 0.5.
    #    - Leaf-top cutout (band=3, vhFaceAxis=6) stays off band texture path (vhTextureShown=0).
    snow_fsh_template = """#version 330 core
__DEFINES__
uniform sampler2D blockAtlas;
uniform vec2 blockAtlasSize;
uniform sampler2D blockTable;
uniform int blockTextureEnabled;
uniform float blockTextureStrength;
uniform float blockTextureMipLimit;
uniform float groundTextureDetail;
uniform int vhSnowTextureSlot;
uniform vec3 vhSnowAlbedo;
uniform int maskSectionOriginX;
uniform int maskSectionOriginZ;
uniform vec3 uNormal;
uniform vec3 uSectionLocal;
uniform vec3 uAlbedoIn;
uniform int uBand;
uniform int uBlockSlot;
uniform int uFaceAxis;
uniform float uBandWeight;
uniform float uYLevel;
uniform float uSnowLine;
layout(location = 0) out vec4 outRgba;
float snapToPlane(float v, float step) {
    float nearest = floor(v / step + 0.5) * step;
    return abs(v - nearest) < 0.03125 ? nearest : v;
}
__HASH_FUNCS__
void main() {
    bool translucent = false;
    int band = uBand;
    bool vhUsePredictedSnow = false;
    bool vhHoldCapturedSnow = false;
    float vhPredictedSnow = 0.0;
    bool vhFullSnowCover = band == 3;
#ifndef VH_PURE_SOLID
    int vhBlockSlot = uBlockSlot;
    int vhFaceAxis = uFaceAxis;
#else
    const int vhBlockSlot = -1;
    const int vhFaceAxis = 1;
#endif
    vec3 normal = uNormal;
    vec3 sectionLocal = uSectionLocal;
    float bandWeight = uBandWeight;
    float yLevel = uYLevel;
    float snowLineAtVertex = uSnowLine;
    bool vhFrostUnmapped = false;
    float vhFrostBlend = 0.0;
    float vhFrostAlpha = 0.0;
    float vhTextureShown = 0.0;
    vec3 albedo = uAlbedoIn;
__SNOW_BODY__
    outRgba = vec4(albedo, vhTextureShown);
}
"""
    prog_snow = gl.program(
        fullscreen_vsh,
        snow_fsh_template
        .replace("__DEFINES__", "")
        .replace("__HASH_FUNCS__", hash_funcs_block)
        .replace("__SNOW_BODY__", snow_and_band_block),
    )
    prog_snow_solid = gl.program(
        fullscreen_vsh,
        snow_fsh_template
        .replace("__DEFINES__", "#define VH_PURE_SOLID 1\n#define VH_NO_SEAM 1")
        .replace("__HASH_FUNCS__", "")
        .replace("__SNOW_BODY__", snow_and_band_block),
    )

    # Build a tiny 8x1 RGBA32F blockAtlas:
    # texel 0: ground colour (0.40, 0.25, 0.10, 1.0)
    # texels 1..6: 6 distinct snow alternates (snow normal1..normal6 stand-ins)
    snow_alts = [
        (0.84, 0.85, 0.93),
        (0.86, 0.87, 0.95),
        (0.88, 0.89, 0.96),
        (0.91, 0.90, 0.98),
        (0.93, 0.92, 0.99),
        (0.96, 0.95, 1.00),
    ]
    snow_mean = (0.898, 0.896, 0.974)
    ground_texel = (0.40, 0.25, 0.10)
    ground_mean = (0.50, 0.35, 0.20)
    atlas_pixels = [(*ground_texel, 1.0)] + [(*c, 1.0) for c in snow_alts] + [(0.0, 0.0, 0.0, 1.0)]
    atlas_tid = C.c_uint()
    gl.fn("GenTextures", None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(atlas_tid))
    gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, atlas_tid)
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, 0x2801, 0x2600)
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, 0x2800, 0x2600)
    atlas_arr = (C.c_float * (8 * 4))(*[x for p in atlas_pixels for x in p])
    gl.fn("TexImage2D", None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
          C.c_uint, C.c_uint, C.c_void_p)(0x0DE1, 0, 0x8814, 8, 1, 0, 0x1908, 0x1406, atlas_arr)

    # Build a 16x14 RGBA32F blockTable (rows 0..11 = slot rows, rows 12..13 = pool):
    # Slot 1 = ground (rect texel 0: x in [0/8, 1/8], row-2 mean = ground_mean, no alternates)
    # Slot 2 = snow   (rect texel 1: x in [1/8, 2/8], row-2 mean = snow_mean, 6 alternates at pool[0..5])
    tw, th = 16, 14
    tbl = [0.0] * (tw * th * 4)

    def set_tbl(x, y, rgba):
        i = (y * tw + x) * 4
        tbl[i:i + 4] = rgba

    set_tbl(1, 0, (0.0 / 8.0, 0.0, 1.0 / 8.0, 1.0))
    set_tbl(1, 2, (*ground_mean, 0.0))
    set_tbl(2, 0, (1.0 / 8.0, 0.0, 2.0 / 8.0, 1.0))
    set_tbl(2, 2, (*snow_mean, 0.0))
    # Row 10: flags=0 (plain cube), top pool run = start 0 * 16 + (6 - 1) = 5
    set_tbl(2, 10, (0.0, 5.0, 5.0, 5.0))
    for k in range(6):
        set_tbl(k, 12, ((k + 1) / 8.0, 0.0, (k + 2) / 8.0, 1.0))

    table_tid = C.c_uint()
    gl.fn("GenTextures", None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(table_tid))
    gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, table_tid)
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, 0x2801, 0x2600)
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, 0x2800, 0x2600)
    tbl_arr = (C.c_float * len(tbl))(*tbl)
    gl.fn("TexImage2D", None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
          C.c_uint, C.c_uint, C.c_void_p)(0x0DE1, 0, 0x8814, tw, th, 0, 0x1908, 0x1406, tbl_arr)

    def murmur3_py(x, y, z):
        def rotl(v, r):
            return ((v << r) | (v >> (32 - r))) & 0xFFFFFFFF

        def step(hv, v):
            hv ^= (rotl(((v & 0xFFFFFFFF) * 0xCC9E2D51) & 0xFFFFFFFF, 15) * 0x1B873593) & 0xFFFFFFFF
            return ((rotl(hv, 13) * 5) + 0xE6546B64) & 0xFFFFFFFF

        hv = step(step(step(0x90, x), y), z) ^ 3
        hv = ((hv ^ (hv >> 16)) * 0x85EBCA6B) & 0xFFFFFFFF
        hv = ((hv ^ (hv >> 13)) * 0xC2B2AE35) & 0xFFFFFFFF
        return hv ^ (hv >> 16)

    def mod_signed_py(k, n):
        signed = k if k < 0x80000000 else k - 0x100000000
        return signed % n

    # Pick a supporting block (tx, 109, 7) where snowlayer-1 at (tx, 110, 7) chooses a
    # NONZERO alternate (different from base row-0 tile 0) that also differs from (tx, 109, 7),
    # so both pool lookup AND the y+1 hash offset are genuinely verified.
    tx = 5
    while True:
        alt_y_plus_1 = mod_signed_py(murmur3_py(tx, 110, 7), 6)
        alt_y_same = mod_signed_py(murmur3_py(tx, 109, 7), 6)
        if alt_y_plus_1 != 0 and alt_y_plus_1 != alt_y_same:
            break
        tx += 1
    assert alt_y_plus_1 != 0 and alt_y_plus_1 != alt_y_same

    snow_out_tex = C.c_uint()
    gl.fn("GenTextures", None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(snow_out_tex))
    gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, snow_out_tex)
    gl.fn("TexImage2D", None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
          C.c_uint, C.c_uint, C.c_void_p)(0x0DE1, 0, 0x8814, 1, 1, 0, 0x1908, 0x1406, None)
    gl.fn("FramebufferTexture2D", None, C.c_uint, C.c_uint, C.c_uint, C.c_uint, C.c_int)(
        0x8D40, 0x8CE0, 0x0DE1, snow_out_tex, 0)
    gl.fn("Viewport", None, C.c_int, C.c_int, C.c_int, C.c_int)(0, 0, 1, 1)

    def run_snow_case(prog, *, band, block_slot, face_axis, normal, snow_slot, snow_albedo,
                      band_weight=1.0, y_level=110.0, snow_line=200.0, albedo_in=(0.50, 0.35, 0.20)):
        gl.fn("UseProgram", None, C.c_uint)(prog)

        def u1i(name, v):
            loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog, name.encode())
            if loc >= 0:
                gl.fn("Uniform1i", None, C.c_int, C.c_int)(loc, v)

        def u1f(name, v):
            loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog, name.encode())
            if loc >= 0:
                gl.fn("Uniform1f", None, C.c_int, C.c_float)(loc, v)

        def u2f(name, x, y):
            loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog, name.encode())
            if loc >= 0:
                gl.fn("Uniform2f", None, C.c_int, C.c_float, C.c_float)(loc, x, y)

        def u3f(name, v):
            loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog, name.encode())
            if loc >= 0:
                gl.fn("Uniform3f", None, C.c_int, C.c_float, C.c_float, C.c_float)(loc, v[0], v[1], v[2])

        gl.fn("ActiveTexture", None, C.c_uint)(0x84C0)
        gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, atlas_tid)
        u1i("blockAtlas", 0)
        gl.fn("ActiveTexture", None, C.c_uint)(0x84C1)
        gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, table_tid)
        u1i("blockTable", 1)
        u2f("blockAtlasSize", 8.0, 1.0)
        u1i("blockTextureEnabled", 1)
        u1f("blockTextureStrength", 1.0)
        u1f("blockTextureMipLimit", 4.0)
        u1f("groundTextureDetail", 0.0)
        u1i("vhSnowTextureSlot", snow_slot)
        u3f("vhSnowAlbedo", snow_albedo)
        u1i("maskSectionOriginX", 0)
        u1i("maskSectionOriginZ", 0)
        u3f("uNormal", normal)
        u3f("uSectionLocal", (tx + 0.5, 110.0, 7.5))
        u3f("uAlbedoIn", albedo_in)
        u1i("uBand", band)
        u1i("uBlockSlot", block_slot)
        u1i("uFaceAxis", face_axis)
        u1f("uBandWeight", band_weight)
        u1f("uYLevel", y_level)
        u1f("uSnowLine", snow_line)
        gl.fn("DrawArrays", None, C.c_uint, C.c_int, C.c_int)(0x0004, 0, 3)
        buf = (C.c_float * 4)()
        gl.fn("ReadPixels", None, C.c_int, C.c_int, C.c_int, C.c_int, C.c_uint, C.c_uint, C.c_void_p)(
            0, 0, 1, 1, 0x1908, 0x1406, buf)
        return (buf[0], buf[1], buf[2], buf[3])

    snow_cases_checked = 0
    # 4a. Upward observed snow top samples snow slot with y+1 hash -> exact snow_alts[alt_y_plus_1], shown=1
    got = run_snow_case(prog_snow, band=3, block_slot=1, face_axis=1, normal=(0.0, 1.0, 0.0),
                        snow_slot=2, snow_albedo=snow_mean)
    exp = snow_alts[alt_y_plus_1]
    assert max(abs(got[i] - exp[i]) for i in range(3)) < 1e-4 and abs(got[3] - 1.0) < 1e-4, \
        f"snow_top_textured mismatch: got={got} expected={exp}"
    print(f"  fixture snow_top_textured_y_plus_1: ok (alt={alt_y_plus_1}, RGB={tuple(round(v * 255, 1) for v in got[:3])})")
    snow_cases_checked += 1

    # 4b. Observed snow over an untextured supporting block (vhBlockSlot=-1) still receives snow texture!
    got = run_snow_case(prog_snow, band=3, block_slot=-1, face_axis=1, normal=(0.0, 1.0, 0.0),
                        snow_slot=2, snow_albedo=snow_mean)
    assert max(abs(got[i] - exp[i]) for i in range(3)) < 1e-4 and abs(got[3] - 1.0) < 1e-4, \
        f"snow_over_untextured_block mismatch: got={got} expected={exp}"
    print("  fixture snow_over_untextured_block: ok")
    snow_cases_checked += 1

    # 4c. Observed snow when vhSnowTextureSlot=0 skips ground fetch, outputs exact vhSnowAlbedo, shown=0
    got = run_snow_case(prog_snow, band=3, block_slot=1, face_axis=1, normal=(0.0, 1.0, 0.0),
                        snow_slot=0, snow_albedo=snow_mean)
    assert max(abs(got[i] - snow_mean[i]) for i in range(3)) < 1e-4 and abs(got[3]) < 1e-4, \
        f"snow_untextured_fallback mismatch: got={got} expected={snow_mean}"
    print("  fixture snow_untextured_fallback: ok")
    snow_cases_checked += 1

    # 4d. Zero vhSnowAlbedo uniform falls back to (0.898, 0.896, 0.974) instead of black
    got = run_snow_case(prog_snow, band=3, block_slot=1, face_axis=1, normal=(0.0, 1.0, 0.0),
                        snow_slot=0, snow_albedo=(0.0, 0.0, 0.0))
    assert max(abs(got[i] - snow_mean[i]) for i in range(3)) < 1e-4, f"snow_zero_uniform_guard mismatch: got={got}"
    print("  fixture snow_zero_uniform_guard: ok")
    snow_cases_checked += 1

    # 4e. Downward bottom face (band=3, normal.y=-1, vhFaceAxis=1) must NOT take snow; stays on ground slot 1
    got = run_snow_case(prog_snow, band=3, block_slot=1, face_axis=1, normal=(0.0, -1.0, 0.0),
                        snow_slot=2, snow_albedo=snow_mean)
    assert max(abs(got[i] - ground_texel[i]) for i in range(3)) < 1e-4 and abs(got[3] - 1.0) < 1e-4, \
        f"snow_bottom_face_exempt mismatch: got={got} expected={ground_texel}"
    print("  fixture snow_bottom_face_exempt: ok")
    snow_cases_checked += 1

    # 4f. Vertical wall with tiny positive float noise (normal.y=1e-5) in VH_PURE_SOLID must NOT turn white!
    got = run_snow_case(prog_snow_solid, band=3, block_slot=-1, face_axis=1, normal=(1.0, 1e-5, 0.0),
                        snow_slot=2, snow_albedo=snow_mean, albedo_in=(0.50, 0.35, 0.20))
    assert max(abs(got[i] - (0.50, 0.35, 0.20)[i]) for i in range(3)) < 1e-3, \
        f"snow_pure_solid_wall_noise mismatch: got={got}"
    print("  fixture snow_pure_solid_wall_noise: ok")
    snow_cases_checked += 1

    # 4g. Partial altitude snow (band=0, yLevel=snowLine+12 -> smoothstep=0.5) keeps full ground
    #     texture contrast before the linear 0.5 snow blend (no double fade), while scaling
    #     vhTextureShown by (1 - snowMix) = 0.5 so breakup noise runs on the snow half.
    got = run_snow_case(prog_snow, band=0, block_slot=1, face_axis=1, normal=(0.0, 1.0, 0.0),
                        snow_slot=2, snow_albedo=snow_mean, y_level=112.0, snow_line=100.0)
    exp_partial = tuple(0.5 * ground_texel[i] + 0.5 * snow_mean[i] for i in range(3))
    assert max(abs(got[i] - exp_partial[i]) for i in range(3)) < 1e-4 and abs(got[3] - 0.5) < 1e-4, \
        f"snow_partial_altitude mismatch: got={got} expected={exp_partial}"
    print("  fixture snow_partial_altitude: ok")
    snow_cases_checked += 1

    # 4g2. Full altitude snow (band=0, yLevel=snowLine+24 -> smoothstep=1.0) skips hidden ground fetch (shown=0)
    got = run_snow_case(prog_snow, band=0, block_slot=1, face_axis=1, normal=(0.0, 1.0, 0.0),
                        snow_slot=2, snow_albedo=snow_mean, y_level=124.0, snow_line=100.0)
    assert max(abs(got[i] - snow_mean[i]) for i in range(3)) < 1e-4 and abs(got[3]) < 1e-4, \
        f"snow_full_altitude mismatch: got={got} expected={snow_mean}"
    print("  fixture snow_full_altitude: ok")
    snow_cases_checked += 1

    # 4h. Leaf-top cutout (band=3, vhFaceAxis=6) stays off ground/snow band texture path (shown=0)
    got = run_snow_case(prog_snow, band=3, block_slot=1, face_axis=6, normal=(0.0, 1.0, 0.0),
                        snow_slot=2, snow_albedo=snow_mean)
    assert max(abs(got[i] - snow_mean[i]) for i in range(3)) < 1e-4 and abs(got[3]) < 1e-4, \
        f"snow_leaf_top_cutout mismatch: got={got}"
    print("  fixture snow_leaf_top_cutout: ok")
    snow_cases_checked += 1

    # 5. Verify vhValueNoiseLinear vs vhValueNoise on real OpenGL 3D LUT texture (linear vs Hermite + mod 64 wrap).
    noise_fsh = f"""#version 330 core
uniform sampler3D vhNoiseLut3d;
uniform int vhNoiseLutEnabled;
float valuenoise(vec3 p) {{ return 0.5; }}
{noise_funcs_block}
layout(location = 0) out vec4 outRgba;
void main() {{
    float lin = vhValueNoiseLinear(vec3(0.25, 0.0, 0.0));
    float herm = vhValueNoise(vec3(0.25, 0.0, 0.0));
    float wrap = vhValueNoiseLinear(vec3(640000.25, 0.0, 0.0));
    outRgba = vec4(lin, herm, wrap, 1.0);
}}
"""
    prog_noise = gl.program(fullscreen_vsh, noise_fsh)
    lut_tid = C.c_uint()
    gl.fn("GenTextures", None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(lut_tid))
    gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x806F, lut_tid)  # GL_TEXTURE_3D
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x806F, 0x2801, 0x2601)  # GL_LINEAR
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x806F, 0x2800, 0x2601)
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x806F, 0x2802, 0x2901)  # GL_REPEAT
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x806F, 0x2803, 0x2901)
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x806F, 0x8072, 0x2901)
    # 64x64x64 R8 LUT where texel (0,0,0) = 0 and texel (1,0,0) = 255
    lut_bytes = bytearray(64 * 64 * 64)
    lut_bytes[1] = 255
    lut_arr = (C.c_ubyte * len(lut_bytes)).from_buffer(lut_bytes)
    gl.fn("TexImage3D", None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
          C.c_uint, C.c_uint, C.c_void_p)(0x806F, 0, 0x8229, 64, 64, 64, 0, 0x1903, 0x1401, lut_arr)
    gl.fn("UseProgram", None, C.c_uint)(prog_noise)
    gl.fn("ActiveTexture", None, C.c_uint)(0x84C0)
    gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x806F, lut_tid)
    gl.fn("Uniform1i", None, C.c_int, C.c_int)(
        gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog_noise, b"vhNoiseLut3d"), 0)
    gl.fn("Uniform1i", None, C.c_int, C.c_int)(
        gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog_noise, b"vhNoiseLutEnabled"), 1)
    gl.fn("DrawArrays", None, C.c_uint, C.c_int, C.c_int)(0x0004, 0, 3)
    nbuf = (C.c_float * 4)()
    gl.fn("ReadPixels", None, C.c_int, C.c_int, C.c_int, C.c_int, C.c_uint, C.c_uint, C.c_void_p)(
        0, 0, 1, 1, 0x1908, 0x1406, nbuf)
    # Linear at 0.25 -> 0.25; Hermite at 0.25 -> 0.25^2 * (3 - 0.5) = 0.15625; mod 64 wrap at 640000.25 -> 0.25
    assert abs(nbuf[0] - 0.25) < 0.01, f"vhValueNoiseLinear expected ~0.25, got {nbuf[0]}"
    assert abs(nbuf[1] - 0.15625) < 0.01, f"vhValueNoise Hermite expected ~0.15625, got {nbuf[1]}"
    assert abs(nbuf[2] - nbuf[0]) < 1e-4, f"vhValueNoiseLinear mod-64 wrap drifted: {nbuf[2]} vs {nbuf[0]}"
    print(f"  fixture vhValueNoiseLinear_vs_Hermite: ok (lin={nbuf[0]:.4f}, herm={nbuf[1]:.4f}, wrap640k={nbuf[2]:.4f})")
    snow_cases_checked += 1

    # 6. Verify packed vertex Top-cap snowable bit 15 + sub-block profile at max height 16383.75 on real GPU.
    vtx_decode_fsh = f"""#version 330 core
uniform uint uFace;
uniform uint uHeights;
{subblock_profile_fn}
layout(location = 0) out vec4 outRgba;
void main() {{
    uint vhFace = uFace;
    uint vhHeights = uHeights;
    float vhY0 = float(vhHeights & 0xFFFFu) * 0.25;
    float vhY1 = vhFace < 2u ? vhY0 : float(vhHeights >> 16u) * 0.25;
    uint vhProfile = vhSubBlockProfile(vhFace, 0u, vhHeights);
    uint vhCapXor = vhFace == 1u ? (vhHeights ^ (vhHeights >> 16u)) : 0u;
    int vhSurfaceFlags = ((vhCapXor & 0x8000u) != 0u ? 1 : 0) | ((vhCapXor & 0x4000u) != 0u ? 2 : 0);
    outRgba = vec4(vhY0, vhY1, float(vhProfile), float(vhSurfaceFlags));
}}
"""
    prog_vtx = gl.program(fullscreen_vsh, vtx_decode_fsh)
    gl.fn("UseProgram", None, C.c_uint)(prog_vtx)
    u_face = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog_vtx, b"uFace")
    u_heights = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog_vtx, b"uHeights")
    gl.fn("FramebufferTexture2D", None, C.c_uint, C.c_uint, C.c_uint, C.c_uint, C.c_int)(
        0x8D40, 0x8CE0, 0x0DE1, snow_out_tex, 0)
    gl.fn("Viewport", None, C.c_int, C.c_int, C.c_int, C.c_int)(0, 0, 1, 1)

    def run_vtx_decode(face, qy0, qy1):
        heights = (qy0 & 0xFFFF) | ((qy1 & 0xFFFF) << 16)
        gl.fn("Uniform1ui", None, C.c_int, C.c_uint)(u_face, face)
        gl.fn("Uniform1ui", None, C.c_int, C.c_uint)(u_heights, heights)
        gl.fn("DrawArrays", None, C.c_uint, C.c_int, C.c_int)(0x0004, 0, 3)
        rb = (C.c_float * 4)()
        gl.fn("ReadPixels", None, C.c_int, C.c_int, C.c_int, C.c_int, C.c_uint, C.c_uint, C.c_void_p)(
            0, 0, 1, 1, 0x1908, 0x1406, rb)
        return (rb[0], rb[1], rb[2], rb[3])

    vtx_cases = [
        ("max_height_profiled_snowable_observed", 1, 65535, 65535 ^ 35 ^ 0x8000 ^ 0x4000, (16383.75, 16383.75, 35.0, 3.0)),
        ("max_height_profiled_snowable_unobserved", 1, 65535, 65535 ^ 35 ^ 0x8000, (16383.75, 16383.75, 35.0, 1.0)),
        ("max_height_profiled_nonsnowable_observed", 1, 65535, 65535 ^ 35 ^ 0x4000, (16383.75, 16383.75, 35.0, 2.0)),
        ("max_height_plain_snowable", 1, 65535, 65535 ^ 0x8000, (16383.75, 16383.75, 0.0, 1.0)),
        ("side_face_untouched", 2, 400, 440, (100.0, 110.0, 0.0, 0.0)),
    ]
    for label, face, qy0, qy1, exp_v in vtx_cases:
        got_v = run_vtx_decode(face, qy0, qy1)
        assert max(abs(got_v[i] - exp_v[i]) for i in range(4)) < 1e-4, \
            f"vtx decode {label}: got={got_v} expected={exp_v}"
        print(f"  fixture vtx_{label}: ok")
        snow_cases_checked += 1

    # 7. Verify live Stage C seasonal snow prediction (snow_predict_block + mapped_block + snow_and_band_block)
    #    against a real 4x4 RGBA8 vhSnowField texture on OpenGL 3.3 Core.
    stagec_fsh = f"""#version 330 core
#define VH_PACKED 1
uniform sampler2D blockAtlas;
uniform vec2 blockAtlasSize;
uniform sampler2D blockTable;
uniform int blockTextureEnabled;
uniform float blockTextureStrength;
uniform float blockTextureMipLimit;
uniform float groundTextureDetail;
uniform int vhSnowTextureSlot;
uniform vec3 vhSnowAlbedo;
uniform sampler2D vhSnowField;
uniform int vhSnowFieldEnabled;
uniform int vhSnowMinCellX;
uniform int vhSnowMinCellZ;
uniform int vhSnowCapacity;
uniform float vhSnowSeaLevel;
uniform float vhSnowMapHeight;
uniform float vhSnowAccumMax;
uniform sampler2D climateField;
uniform int climateFieldEnabled;
uniform int climateMinCellX;
uniform int climateMinCellZ;
uniform int climateCapacity;
uniform float columnBlocks;
uniform int maskSectionOriginX;
uniform int maskSectionOriginZ;
uniform vec3 uNormal;
uniform vec3 uSectionLocal;
uniform vec3 uTerrainPos;
uniform vec3 uBaseRgb;
uniform vec3 uTint;
uniform int uBand;
uniform int uSurfaceFlags;
uniform float uFrostBlend;
uniform float uYLevel;
uniform float uSnowLine;
layout(location = 0) out vec4 outRgba;
vec4 climateCell(int cellX, int cellZ) {{
    int wrap = climateCapacity - 1;
    return texelFetch(climateField, ivec2(cellX & wrap, cellZ & wrap), 0);
}}
float snapToPlane(float v, float step) {{
    float nearest = floor(v / step + 0.5) * step;
    return abs(v - nearest) < 0.03125 ? nearest : v;
}}
{hash_funcs_block}
void main() {{
    const bool translucent = false;
    int band = uBand;
    int vhBlockSlot = 1;
    int vhFaceAxis = 1;
    int vhSurfaceFlags = uSurfaceFlags;
    vec3 normal = uNormal;
    vec3 sectionLocal = uSectionLocal;
    vec3 terrainPos = uTerrainPos;
    float bandWeight = 1.0;
    float yLevel = uYLevel;
    float snowLineAtVertex = uSnowLine;
    vec3 tint = uTint;
    bool vhFrostUnmapped = false;
    float vhFrostAlpha = uFrostBlend;
    float vhFrostBlend = uFrostBlend;
    float vhTextureShown = 0.0;
{snow_predict_block}
{mapped_block}
    vec3 albedo = uBaseRgb * vhSurfaceTint;
{snow_and_band_block}
    outRgba = vec4(albedo, vhTextureShown);
}}
"""
    prog_stagec = gl.program(fullscreen_vsh, stagec_fsh)

    snow_accum_max = 8.6

    def enc_accum(v):
        return max(0, min(255, int(round((v + 1.0) * (255.0 / (snow_accum_max + 1.0))))))

    # 4x4 RGBA8 snow field:
    # cell (0,0): valid (16) + quad 1 fresh (2) = 18; winter full snow (low=7.5, high=8.6)
    # cell (1,0): valid (16) + quad 0 fresh (1) = 17; summer melted (low=-1.0, high=-0.5)
    # cell (2,0): INVALID (0, spread/unknown climate); high accum bytes ignored
    # cell (3,0): valid (16); mountain gradient (low=0.0, high=8.6) for Opus #3 / Sol #5 snow-line accuracy + sea clamp
    # cell (0,1): valid (16); exact mid-threshold accum=1.35 (low=1.35, high=1.35)
    # cell (0,2): valid (16) + quad 0 fresh (1) = 17; winter full snow (for 512k boundary test at maskSectionOriginX=16000)
    sf_cap = 4
    sf_bytes = bytearray(sf_cap * sf_cap * 4)

    def set_sf(cx, cz, low, high, meta):
        idx = ((cz & (sf_cap - 1)) * sf_cap + (cx & (sf_cap - 1))) * 4
        sf_bytes[idx + 0] = enc_accum(low)
        sf_bytes[idx + 1] = enc_accum(high)
        sf_bytes[idx + 2] = meta & 0xFF
        sf_bytes[idx + 3] = 255

    set_sf(0, 0, 7.5, 8.6, 16 | (1 << 1))
    set_sf(1, 0, -1.0, -0.5, 16 | (1 << 0))
    set_sf(2, 0, 8.6, 8.6, 0)  # invalid snow prediction, OBSERVED in climateField (alpha=255)
    set_sf(2, 1, 8.6, 8.6, 0)  # invalid snow prediction, UNOBSERVED worldgen peek in climateField (alpha=50)
    set_sf(3, 0, 0.0, 8.6, 16)
    set_sf(0, 1, 1.35, 1.35, 16)
    set_sf(0, 2, 7.5, 8.6, 16 | (1 << 0))

    # Matching 4x4 RGBA8 climateField: default alpha=255 (observed); cell (2,1) alpha=50 (unobserved peek!)
    cl_bytes = bytearray(sf_cap * sf_cap * 4)
    for i in range(sf_cap * sf_cap):
        cl_bytes[i * 4 + 3] = 255
    cl_bytes[(1 * sf_cap + 2) * 4 + 3] = 50
    cl_tid = C.c_uint()
    gl.fn("GenTextures", None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(cl_tid))
    gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, cl_tid)
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, 0x2801, 0x2600)
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, 0x2800, 0x2600)
    cl_arr = (C.c_ubyte * len(cl_bytes)).from_buffer(cl_bytes)
    gl.fn("TexImage2D", None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
          C.c_uint, C.c_uint, C.c_void_p)(0x0DE1, 0, 0x8058, sf_cap, sf_cap, 0, 0x1908, 0x1401, cl_arr)

    sf_tid = C.c_uint()
    gl.fn("GenTextures", None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(sf_tid))
    gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, sf_tid)
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, 0x2801, 0x2600)
    gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, 0x2800, 0x2600)
    sf_arr = (C.c_ubyte * len(sf_bytes)).from_buffer(sf_bytes)
    gl.fn("TexImage2D", None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
          C.c_uint, C.c_uint, C.c_void_p)(0x0DE1, 0, 0x8058, sf_cap, sf_cap, 0, 0x1908, 0x1401, sf_arr)

    def run_stagec(*, origin_x, origin_z, local_xz, band, surface_flags=1, frost=0.0, y_level=110.0,
                   min_cx=0, min_cz=0, base_rgb=ground_mean, tint_rgb=(1.0, 1.0, 1.0),
                   snow_line=200.0, col_blocks=1.0, snow_field_enabled=1):
        gl.fn("UseProgram", None, C.c_uint)(prog_stagec)

        def u1i(name, v):
            loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog_stagec, name.encode())
            if loc >= 0:
                gl.fn("Uniform1i", None, C.c_int, C.c_int)(loc, v)

        def u1f(name, v):
            loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog_stagec, name.encode())
            if loc >= 0:
                gl.fn("Uniform1f", None, C.c_int, C.c_float)(loc, v)

        def u2f(name, x, y):
            loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog_stagec, name.encode())
            if loc >= 0:
                gl.fn("Uniform2f", None, C.c_int, C.c_float, C.c_float)(loc, x, y)

        def u3f(name, v):
            loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(prog_stagec, name.encode())
            if loc >= 0:
                gl.fn("Uniform3f", None, C.c_int, C.c_float, C.c_float, C.c_float)(loc, v[0], v[1], v[2])

        gl.fn("ActiveTexture", None, C.c_uint)(0x84C0)
        gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, atlas_tid)
        u1i("blockAtlas", 0)
        gl.fn("ActiveTexture", None, C.c_uint)(0x84C1)
        gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, table_tid)
        u1i("blockTable", 1)
        gl.fn("ActiveTexture", None, C.c_uint)(0x84C2)
        gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, sf_tid)
        u1i("vhSnowField", 2)
        gl.fn("ActiveTexture", None, C.c_uint)(0x84C3)
        gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, cl_tid)
        u1i("climateField", 3)
        u1i("climateFieldEnabled", 1)
        u1i("climateMinCellX", min_cx)
        u1i("climateMinCellZ", min_cz)
        u1i("climateCapacity", sf_cap)
        u2f("blockAtlasSize", 8.0, 1.0)
        u1i("blockTextureEnabled", 1)
        u1f("blockTextureStrength", 1.0)
        u1f("blockTextureMipLimit", 4.0)
        u1f("groundTextureDetail", 0.0)
        u1i("vhSnowTextureSlot", 2)
        u3f("vhSnowAlbedo", snow_mean)
        u1i("vhSnowFieldEnabled", snow_field_enabled)
        u1i("vhSnowMinCellX", min_cx)
        u1i("vhSnowMinCellZ", min_cz)
        u1i("vhSnowCapacity", sf_cap)
        u1f("vhSnowSeaLevel", 110.0)
        u1f("vhSnowMapHeight", 255.0)
        u1f("vhSnowAccumMax", snow_accum_max)
        u1f("columnBlocks", col_blocks)
        u1i("maskSectionOriginX", origin_x)
        u1i("maskSectionOriginZ", origin_z)
        u3f("uNormal", (0.0, 1.0, 0.0))
        u3f("uSectionLocal", (local_xz[0], y_level, local_xz[1]))
        u3f("uTerrainPos", (origin_x * 32.0 + local_xz[0], y_level, origin_z * 32.0 + local_xz[1]))
        u3f("uBaseRgb", base_rgb)
        u3f("uTint", tint_rgb)
        u1i("uBand", band)
        u1i("uSurfaceFlags", surface_flags)
        u1f("uFrostBlend", frost)
        u1f("uYLevel", y_level)
        u1f("uSnowLine", snow_line)
        gl.fn("DrawArrays", None, C.c_uint, C.c_int, C.c_int)(0x0004, 0, 3)
        rb = (C.c_float * 4)()
        gl.fn("ReadPixels", None, C.c_int, C.c_int, C.c_int, C.c_int, C.c_uint, C.c_uint, C.c_void_p)(
            0, 0, 1, 1, 0x1908, 0x1406, rb)
        return (rb[0], rb[1], rb[2], rb[3])

    # 7a. Stale + valid + snowable + winter (cell 0,0 quad 0; band=0; frost=0.8) -> full textured snow, frost skipped
    g = run_stagec(origin_x=0, origin_z=0, local_xz=(tx + 0.5, 7.5), band=0, frost=0.8)
    assert max(abs(g[i] - exp[i]) for i in range(3)) < 1e-4 and abs(g[3] - 1.0) < 1e-4, \
        f"stagec_winter_flip mismatch: got={g} expected={exp}"
    print("  fixture stagec_winter_flip_textured: ok")
    snow_cases_checked += 1

    # 7b. Sol #4: Fresh L0 quad 1 in SAME cell (0,0) + winter + band=0 + LOW legacy snowLine=50 -> STILL stays bare!
    g = run_stagec(origin_x=0, origin_z=0, local_xz=(32.5, 7.5), band=0, frost=0.0, y_level=110.0, snow_line=50.0)
    assert max(abs(g[i] - ground_texel[i]) for i in range(3)) < 1e-4 and abs(g[3] - 1.0) < 1e-4, \
        f"stagec_fresh_quad_holds_bare_above_legacy_snowline mismatch: got={g} expected={ground_texel}"
    print("  fixture stagec_fresh_quad_holds_bare_above_legacy_snowline: ok")
    snow_cases_checked += 1

    # 7b2. Sol #3: Coarse L1+ stand-in (columnBlocks=2.0) on fresh quad 1 does NOT inherit L0 freshness hold -> flips to snow!
    g = run_stagec(origin_x=0, origin_z=0, local_xz=(32.5, 7.5), band=0, col_blocks=2.0)
    assert g[0] > 0.80 and g[2] > 0.90 and abs(g[3] - 1.0) < 1e-4, \
        f"stagec_coarse_standin_ignores_l0_fresh_hold mismatch: got={g}"
    print("  fixture stagec_coarse_standin_ignores_l0_fresh_hold: ok")
    snow_cases_checked += 1

    # 7c. Stale + valid + snowable + summer (cell 1,0 quad 1; winter-captured band=3; frost=0.5) -> melts to frosted ground!
    tint_green = (0.4, 0.8, 0.2)
    frosted_tint = tuple(tint_green[i] * 0.5 + 0.5 for i in range(3))
    exp_frosted_ground = tuple(ground_texel[i] * frosted_tint[i] for i in range(3))
    g = run_stagec(origin_x=2, origin_z=0, local_xz=(35.5, 7.5), band=3, frost=0.5, tint_rgb=tint_green)
    assert max(abs(g[i] - exp_frosted_ground[i]) for i in range(3)) < 1e-3 and abs(g[3] - 1.0) < 1e-4, \
        f"stagec_summer_melt_with_frost mismatch: got={g} expected={exp_frosted_ground}"
    print("  fixture stagec_summer_melt_with_frost: ok")
    snow_cases_checked += 1

    # 7d. Fresh quad 0 in summer cell (1,0) + band=3 -> keeps captured snow!
    g = run_stagec(origin_x=2, origin_z=0, local_xz=(5.5, 7.5), band=3)
    assert g[0] > 0.80 and g[2] > 0.90 and abs(g[3] - 1.0) < 1e-4, \
        f"stagec_fresh_quad_holds_snow mismatch: got={g}"
    print("  fixture stagec_fresh_quad_holds_snow: ok")
    snow_cases_checked += 1

    # 7e. Non-snowable (surface_flags=0) + stale + summer cell (1,0) quad 1 + band=3 -> preserves captured band 3!
    g = run_stagec(origin_x=2, origin_z=0, local_xz=(35.5, 7.5), band=3, surface_flags=0)
    assert g[0] > 0.80 and g[2] > 0.90 and abs(g[3] - 1.0) < 1e-4, \
        f"stagec_nonsnowable_preserves_band3 mismatch: got={g}"
    print("  fixture stagec_nonsnowable_preserves_band3: ok")
    snow_cases_checked += 1

    # 7e2. Sol #4: Fresh non-snowable bare face (surface_flags=0, band=0) ABOVE low legacy snowLine=50 -> stays bare!
    g = run_stagec(origin_x=0, origin_z=0, local_xz=(32.5, 7.5), band=0, surface_flags=0, y_level=110.0, snow_line=50.0)
    assert max(abs(g[i] - ground_texel[i]) for i in range(3)) < 1e-4, \
        f"stagec_fresh_nonsnowable_above_legacy_snowline mismatch: got={g}"
    print("  fixture stagec_fresh_nonsnowable_above_legacy_snowline: ok")
    snow_cases_checked += 1

    # 7f. Sol #1 (Round 4): Mixed 64-block boundary in the SAME invalid-prediction cell (2,0)
    #     ABOVE low snowLine=50 (y=140):
    #     - Observed bare quad (surface_flags=3: snowable + observed) -> stays bare (no snow-line bleed!)
    #     - Unobserved worldgen-peek quad (surface_flags=1: snowable + UNOBSERVED) in the EXACT SAME cell -> gets snow cap!
    #     - Observed band=3 quad (surface_flags=3) -> stays snow!
    g_obs_bare = run_stagec(origin_x=4, origin_z=0, local_xz=(5.5, 7.5), band=0, surface_flags=3, y_level=140.0, snow_line=50.0)
    g_unobs_peek = run_stagec(origin_x=4, origin_z=0, local_xz=(35.5, 7.5), band=0, surface_flags=1, y_level=140.0, snow_line=50.0)
    g_obs_snow = run_stagec(origin_x=4, origin_z=0, local_xz=(5.5, 7.5), band=3, surface_flags=3, y_level=140.0, snow_line=50.0)
    assert max(abs(g_obs_bare[i] - ground_texel[i]) for i in range(3)) < 1e-4, \
        f"stagec_mixed_cell_observed_bare_stays_bare: got={g_obs_bare}"
    assert max(abs(g_unobs_peek[i] - snow_mean[i]) for i in range(3)) < 1e-4, \
        f"stagec_mixed_cell_unobserved_peek_gets_snow: got={g_unobs_peek} expected={snow_mean}"
    assert g_obs_snow[0] > 0.80 and g_obs_snow[2] > 0.90, f"stagec_mixed_cell_observed_band3: got={g_obs_snow}"
    print("  fixture stagec_mixed_cell_observed_vs_unobserved_same_cell: ok")
    snow_cases_checked += 1

    # 7f2. Sol #2 (Round 5): Even when vhSnowFieldEnabled == 0 (disabled / before first snow upload)
    #      and climateField holds the REAL snowLine=50 (no cell-centre 255 sentinel), per-face
    #      ObservedCapBit STILL keeps observed bare quads bare while unobserved peeks get snow caps!
    g_dis_obs_bare = run_stagec(origin_x=4, origin_z=0, local_xz=(5.5, 7.5), band=0, surface_flags=3,
                                y_level=140.0, snow_line=50.0, snow_field_enabled=0)
    g_dis_unobs_peek = run_stagec(origin_x=4, origin_z=0, local_xz=(35.5, 7.5), band=0, surface_flags=1,
                                  y_level=140.0, snow_line=50.0, snow_field_enabled=0)
    g_dis_obs_snow = run_stagec(origin_x=4, origin_z=0, local_xz=(5.5, 7.5), band=3, surface_flags=3,
                                y_level=140.0, snow_line=50.0, snow_field_enabled=0)
    assert max(abs(g_dis_obs_bare[i] - ground_texel[i]) for i in range(3)) < 1e-4, \
        f"stagec_disabled_snowfield_observed_bare: got={g_dis_obs_bare}"
    assert max(abs(g_dis_unobs_peek[i] - snow_mean[i]) for i in range(3)) < 1e-4, \
        f"stagec_disabled_snowfield_unobserved_peek: got={g_dis_unobs_peek} expected={snow_mean}"
    assert g_dis_obs_snow[0] > 0.80 and g_dis_obs_snow[2] > 0.90, \
        f"stagec_disabled_snowfield_observed_band3: got={g_dis_obs_snow}"
    print("  fixture stagec_snow_field_disabled_observed_vs_unobserved: ok")
    snow_cases_checked += 1

    # 7g. Out-of-bounds cell (cell 4,0 outside [0,4)): observed bare quad stays bare even above low snowLine=50,
    #     and never wraps into winter cell (0,0)!
    g = run_stagec(origin_x=8, origin_z=0, local_xz=(5.5, 7.5), band=0, surface_flags=3, y_level=140.0, snow_line=50.0)
    assert max(abs(g[i] - ground_texel[i]) for i in range(3)) < 1e-4, f"stagec_oob_no_wrap: got={g}"
    print("  fixture stagec_oob_no_wrap: ok")
    snow_cases_checked += 1

    # 7h. Opus #3 / Sol #5: Mountain cell (3,0: low=0.0, high=8.6, sea=110, top=255):
    #     - Below sea level (y=80) clamps to accumLow=0 -> bare; high y=250 -> full snow.
    #     - Exact unclamped midpoint 1.35 is at y = 110 + (1.35/8.6)*(255-110) = 132.76:
    #       at y=131.5 (< 132.76) snowMix < 0.5 (shown > 0.5); at y=134.0 (> 132.76) snowMix > 0.5 (shown < 0.5)!
    g_low = run_stagec(origin_x=6, origin_z=0, local_xz=(5.5, 7.5), band=0, y_level=80.0)
    g_below = run_stagec(origin_x=6, origin_z=0, local_xz=(5.5, 7.5), band=0, y_level=131.5)
    g_above = run_stagec(origin_x=6, origin_z=0, local_xz=(5.5, 7.5), band=0, y_level=134.0)
    g_high = run_stagec(origin_x=6, origin_z=0, local_xz=(5.5, 7.5), band=0, y_level=250.0)
    assert max(abs(g_low[i] - ground_texel[i]) for i in range(3)) < 1e-4, f"stagec_below_sea_clamp: got={g_low}"
    assert g_below[3] > 0.55 and g_above[3] < 0.45, \
        f"stagec_8_6_snowline_accuracy (midpoint 132.76): y=131.5 shown={g_below[3]:.3f}, y=134.0 shown={g_above[3]:.3f}"
    assert g_high[0] > 0.80 and g_high[2] > 0.90 and abs(g_high[3] - 1.0) < 1e-4, f"stagec_high_alt_snow: got={g_high}"
    print(f"  fixture stagec_altitude_8_6_snowline_and_sea_clamp: ok (y131.5_shown={g_below[3]:.3f}, y134.0_shown={g_above[3]:.3f})")
    snow_cases_checked += 1

    # 7i. Mid-threshold partial accumulation (cell 0,1: accum=1.35 encoded in [-1, 8.6])
    g = run_stagec(origin_x=0, origin_z=2, local_xz=(5.5, 7.5), band=0)
    q135 = -1.0 + enc_accum(1.35) * ((snow_accum_max + 1.0) / 255.0)
    t_mid = max(0.0, min(1.0, (q135 - 1.1) / 0.5))
    exp_mid_snow = t_mid * t_mid * (3.0 - 2.0 * t_mid)
    assert abs(g[3] - (1.0 - exp_mid_snow)) < 1e-3 and g[0] > ground_texel[0] + 0.15 and g[0] < snow_mean[0] - 0.15, \
        f"stagec_partial_accum_blend mismatch: got={g} expected_shown={1.0 - exp_mid_snow:.4f}"
    print(f"  fixture stagec_partial_accum_blend: ok (shown={g[3]:.4f}, expected={1.0 - exp_mid_snow:.4f})")
    snow_cases_checked += 1

    # 7j. 512k world coordinate exact quadrant boundary (maskSectionOriginX=16000 -> cell 8000 maps to ring (0,2)):
    #     quad 0 (local.x=31.97) is fresh -> bare; quad 1 (local.x=32.03) is stale -> winter snow!
    g_q0 = run_stagec(origin_x=16000, origin_z=4, local_xz=(31.97, 7.5), band=0, min_cx=8000, min_cz=2)
    g_q1 = run_stagec(origin_x=16000, origin_z=4, local_xz=(32.03, 7.5), band=0, min_cx=8000, min_cz=2)
    assert max(abs(g_q0[i] - ground_texel[i]) for i in range(3)) < 1e-4, f"stagec_512k_quad0_fresh: got={g_q0}"
    assert g_q1[0] > 0.80 and g_q1[2] > 0.90, f"stagec_512k_quad1_stale: got={g_q1}"
    print("  fixture stagec_512k_exact_quadrant_boundary: ok")
    snow_cases_checked += 1

    print(f"frost-shader-check passed ({len(names)} shader programs compiled & linked, {len(cases) + 1 + snow_cases_checked} GPU pixel fixtures)")
finally:
    gl.close()
