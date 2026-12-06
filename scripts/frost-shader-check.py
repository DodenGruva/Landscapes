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

    # 2. Extract the live flag-decode, mapped-frost, and unmapped-frost shader blocks directly.
    vsurf_src = (ours / "shaderincludes/lodvertexsurface.vsh").read_text()
    surf_src = (ours / "shaderincludes/lodsurfacecolor.fsh").read_text()
    body_src = (ours / "shaderincludes/lodterrainbody.fsh").read_text()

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
        "    if (!translucent && band != 1 && band != 3 && vhFrostUnmapped",
        "    if (!translucent) {",
    )
    vtx_encode_block = extract_block(
        vsurf_src,
        "            float frostAlpha = max(0.0, frostNoise);",
        "        }\n    }\n\n    // The climate field",
    )

    assert "frostedTint / max(tint" not in body_src, "old zero-dividing frost ratio must be removed"
    assert "frostedTint = mix(vhSurfaceTint, vec3(1.0)" in mapped_block
    assert "vhLuma + vhFrostAlpha * 0.2" in unmapped_block
    assert "unmappedFrost ? -frostBlend : frostBlend" in vtx_encode_block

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

    def exp_mapped(base, tint, fa, fw):
        f = max(0.0, min(1.0, fa * fw))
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
        ("cob_over_zero_blue", 2, base_leaf, (*birch_r9, 1.0), 0.75, 1.0, 0, False, (*cob_rgb, 1.0), cob_rgb),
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

    print(f"frost-shader-check passed ({len(names)} shader programs compiled & linked, {len(cases) + 1} GPU pixel fixtures)")
finally:
    gl.close()
