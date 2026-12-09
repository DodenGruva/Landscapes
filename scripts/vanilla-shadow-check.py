"""Compile and exercise VanillaShadowShaderPatcher against real Vintage Story shaders in OpenGL.

Usage: python scripts/vanilla-shadow-check.py --game GAME
"""
import argparse
import ctypes as C
import importlib.util
import math
import re
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--game", type=Path, required=True)
game = parser.parse_args().game
repo = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("harness", repo / "scripts" / "rain-curtain-check.py")
h = importlib.util.module_from_spec(spec)
spec.loader.exec_module(h)

patcher_cs = (repo / "VintageHorizons/src/Render/VanillaShadowShaderPatcher.cs").read_text(encoding="utf-8")
shadow_map_cs = (repo / "VintageHorizons/src/Render/LodShadowMap.cs").read_text(encoding="utf-8")
depth_half_match = re.search(r"const float DepthHalfBlocks\s*=\s*([0-9.]+)f?;", shadow_map_cs)
assert depth_half_match, "could not extract DepthHalfBlocks from LodShadowMap.cs"
LOD_DEPTH_SPAN = f"{2.0 * float(depth_half_match.group(1)):.1f}"


def extract_cs_string(name):
    """A const string made of string literals and other const strings joined by '+'."""
    m = re.search(rf'const string {name} =\s*((?:(?:"(?:[^"\\]|\\.)*"|[A-Za-z_]\w*)\s*\+?\s*)+);', patcher_cs, re.S)
    assert m, f"could not extract {name} from VanillaShadowShaderPatcher.cs"
    out = []
    for lit, ident in re.findall(r'"((?:[^"\\]|\\.)*)"|([A-Za-z_]\w*)', m.group(1)):
        out.append(extract_cs_string(ident) if ident else bytes(lit, "utf-8").decode("unicode_escape"))
    return "".join(out)


VERTEX_DECLS = extract_cs_string("VertexDecls")
VERTEX_COORDS_ANCHOR = extract_cs_string("VertexCoordsAnchor")
VERTEX_APPLY_ANCHOR = extract_cs_string("VertexApplyLightAnchor")
VERTEX_NO_PT_ANCHOR = extract_cs_string("VertexNoPointLightAnchor")
VERTEX_PT_ANCHOR = extract_cs_string("VertexPointLightAnchor")

LOD_DEPTH_SPAN_TOKEN = extract_cs_string("LodDepthSpanToken")
FRAG_HELPERS = extract_cs_string("FragmentHelpers").replace(LOD_DEPTH_SPAN_TOKEN, LOD_DEPTH_SPAN)
FRAG_SHADOW_ANCHOR = extract_cs_string("FragmentShadowFnAnchor")
FRAG_NORMAL_ANCHOR = extract_cs_string("FragmentNormalFnAnchor")
FRAG_BLOCK_ANCHOR = extract_cs_string("FragmentBlockBrightAnchor")
FRAG_RET_ANCHOR = extract_cs_string("FragmentNoShadowReturnAnchor")
FRAG_APPLY_NORMAL = extract_cs_string("FragmentApplyNormalAnchor")
FRAG_APPLY_BRIGHT = extract_cs_string("FragmentApplyBrightAnchor")
FRAG_FOG_LINE = extract_cs_string("FragmentApplyFogLine")
SHADOW_FAR_INIT = extract_cs_string("ShadowFarInitAnchor")
SHADOW_FAR_GUARD = extract_cs_string("ShadowFarLoopGuard")
SHADOW_NEAR_GUARD = extract_cs_string("ShadowNearLoopGuard")
SHADOW_FAR_TERM = extract_cs_string("ShadowFarTerm")
SHADOW_NEAR_TERM = extract_cs_string("ShadowNearTerm")
DAY_BOOST_LINE = extract_cs_string("DayBoostLine")
NORMAL_FLOOR_EXPR = extract_cs_string("NormalFloorExpr")
WATER_SPECULAR_EXPR = extract_cs_string("WaterSpecularExpr")
GROUND_FLASH_LINE = extract_cs_string("GroundFlashLine")


def patch_vertex(source):
    s = source.replace(VERTEX_COORDS_ANCHOR, VERTEX_DECLS + VERTEX_COORDS_ANCHOR + "\n\tvhWorldPos = worldPos.xyz;\n", 1)
    s = s.replace(
        VERTEX_APPLY_ANCHOR,
        VERTEX_APPLY_ANCHOR + "\n\tif (vhSteadyWeatherOn == 1) ambientColor = vhSeamAmbient;\n\tvhSkyLight = lightColor.a;\n",
        1,
    )
    s = s.replace(
        VERTEX_NO_PT_ANCHOR,
        "#if SHADOWQUALITY == 0\n\tvhBlockBright = clamp(max(bGlow, bBlock) - bSun * 0.5, 0.0, 1.0);\n#endif\n\t"
        + VERTEX_NO_PT_ANCHOR,
        1,
    )
    s = s.replace(
        VERTEX_PT_ANCHOR,
        "#if SHADOWQUALITY == 0\n\tvhBlockBright = clamp(max(bGlow, max(bPoint, bBlock)) - bSun * 0.5, 0.0, 1.0);\n#endif\n\t"
        + VERTEX_PT_ANCHOR,
        1,
    )
    if NORMAL_FLOOR_EXPR in s:
        s = s.replace(
            NORMAL_FLOOR_EXPR,
            "0.34 + (1 - (vhSteadyWeatherOn == 1 ? vhSeamShadowIntensity : shadowIntensity))/8.0",
        )
    return s


def inject_debug(source, anchor):
    start = source.find(anchor)
    if start < 0:
        return source
    fog = source.find(FRAG_FOG_LINE, start)
    if fog < 0 or fog - start > 600:
        return source
    return (source[:fog] + GROUND_FLASH_LINE
            + "if (vhShadowSplitDebug == 1) rgbaPixel.rgb = vhApplyShadowDebug(rgbaPixel.rgb);\n\t" + source[fog:])


def patch_fragment(source):
    fn_start = source.index(FRAG_SHADOW_ANCHOR)
    fn_end = source.index(FRAG_NORMAL_ANCHOR, fn_start)
    head = source[:fn_start]
    normal_arg = "normal" if ("in vec3 normal;" in head or "in vec3 normal " in head) else "vec3(0.0, 1.0, 0.0)"
    eff_shadow = "(vhSteadyWeatherOn == 1 ? vhSeamShadowIntensity : shadowIntensity)"
    eff_map_shadow = f"(vhVanillaMapOk ? max({eff_shadow}, vhLowSunFloor) : 0.0)"
    body = source[fn_start:fn_end]
    assert SHADOW_FAR_INIT in body, "missing ShadowFarInitAnchor"
    assert SHADOW_FAR_TERM in body, "missing ShadowFarTerm"
    assert SHADOW_NEAR_TERM in body, "missing ShadowNearTerm"
    body = (
        body.replace(
            SHADOW_FAR_INIT,
            "#if SHADOWQUALITY > 1\n\tbool vhVanillaMapOk = (vhVanillaShadowsOn == 0 && vhLowSunFloor == 0.0) || vhVanillaLiveCascades >= 2;\n"
            "\t#else\n\tbool vhVanillaMapOk = (vhVanillaShadowsOn == 0 && vhLowSunFloor == 0.0) || vhVanillaLiveCascades >= 1;\n\t#endif\n\t"
            + SHADOW_FAR_INIT,
            1,
        )
        .replace(SHADOW_FAR_TERM, eff_map_shadow + " * totalFar")
        .replace(SHADOW_NEAR_TERM, eff_map_shadow + " * totalNear")
    )
    if SHADOW_FAR_GUARD in body:
        body = body.replace(SHADOW_FAR_GUARD, "if (vhVanillaMapOk && shadowCoordsFar.w > 0)", 1)
    if SHADOW_NEAR_GUARD in body:
        body = body.replace(SHADOW_NEAR_GUARD, "if (vhVanillaMapOk && shadowCoordsNear.w > 0)", 1)
    body = body.replace(
        FRAG_BLOCK_ANCHOR,
        "#if SHADOWQUALITY > 1\n\tfloat vhVanillaCov = vhVanillaMapOk ? clamp(shadowCoordsFar.w + shadowCoordsNear.w, 0.0, 1.0) : 0.0;\n"
        "\t#else\n\tfloat vhVanillaCov = vhVanillaMapOk ? clamp(shadowCoordsFar.w, 0.0, 1.0) : 0.0;\n\t#endif\n"
        f"\tb = vhApplyWorldShadows(b, vhVanillaCov, {normal_arg});\n\t" + FRAG_BLOCK_ANCHOR,
        1,
    )
    last_ret = body.rindex(FRAG_RET_ANCHOR)
    body = (
        body[:last_ret]
        + f"#if SHADOWQUALITY == 0\n\treturn clamp(vhApplyWorldShadows(1.0, 0.0, {normal_arg}) + vhBlockBright, 0.0, 1.0);\n\t#else\n\treturn 1.0;\n\t#endif"
        + body[last_ret + len(FRAG_RET_ANCHOR):]
    )
    tail = (
        source[fn_end:]
        .replace(DAY_BOOST_LINE, f"b *= 1+max(0.0, {eff_shadow} * 2.0 - 1.66) / 1.5;")
        .replace(NORMAL_FLOOR_EXPR, f"0.34 + (1 - {eff_shadow})/8.0")
        .replace(WATER_SPECULAR_EXPR, f"clamp(1.5 * {eff_shadow}, 0, 1)")
    )
    s = source[:fn_start] + FRAG_HELPERS + body + tail
    s = inject_debug(s, FRAG_APPLY_NORMAL)
    s = inject_debug(s, FRAG_APPLY_BRIGHT)
    chunk_shadow = "float b = getBrightnessFromShadowMap();"
    chunk_alpha = "float aTest = outColor.a + max(0.0, 1 - rgba.a) * min(1, outColor.a * 10) - lod0Fade;"
    main_at = s.find("void main()")
    if main_at >= 0 and chunk_alpha in s:
        call_at = s.find(chunk_shadow, main_at)
        if call_at > main_at:
            s = (
                s[:call_at]
                + "#if NORMALVIEW == 0\n"
                + "\tfloat vhEarlyAlpha = texColor.a + max(0.0, 1.0 - rgba.a) * min(1.0, texColor.a * 10.0) - lod0Fade;\n"
                + "\tif ((renderFlags & WindModeBitMask) == WindModeWeakLowAlphaTest) vhEarlyAlpha *= 4.0;\n"
                + "\tif (vhEarlyAlpha < alphaTest || rgba.a < 0.005) discard;\n"
                + "\t#endif\n"
                + "\t" + s[call_at:]
            )
    return s


def load_includes(assets):
    table = {}
    for folder in (assets / "shaderincludes", assets / "shaders"):
        for f in folder.rglob("*"):
            if f.is_file():
                table[f.name.lower()] = f.read_text(encoding="utf-8")
    return table


def expand_includes(code, includes, seen=None):
    if seen is None:
        seen = set()

    def repl(m):
        name = m.group(1).strip().lower()
        if name in seen:
            return ""
        seen.add(name)
        return expand_includes(includes[name], includes, seen)

    return re.sub(r"^#include\s+(.*)$", repl, code, flags=re.M)


def with_prefix(code, prefix, version=None):
    lines = code.splitlines(keepends=True)
    if lines and lines[0].lstrip().startswith("#version"):
        head = f"#version {version}\n" if version else lines[0]
        return head + prefix + "".join(lines[1:])
    return (f"#version {version}\n" if version else "") + prefix + code


def engine_prefix(shadow_quality, use_ssbo=0, oit=0):
    return (
        f"#define FXAA 1\n#define SSAOLEVEL 1\n#define NORMALVIEW 0\n#define BLOOM 1\n"
        f"#define GODRAYS 1\n#define FOAMEFFECT 1\n#define SHINYEFFECT 1\n"
        f"#define SHADOWQUALITY {shadow_quality}\n#define DYNLIGHTS 8\n#define USEOIT {oit}\n"
        f"#define USESSBO {use_ssbo}\n#define WAVINGSTUFF 1\n#define MINBRIGHT 0.0\n"
        f"#define MAXANIMATEDELEMENTS 46\n"
    )


game_assets = game / "assets" / "game"
includes = load_includes(game_assets)
targets = ["chunkopaque", "chunktopsoil", "chunktransparent", "chunkliquid", "entityanimated", "instanced", "standard"]

gl = h.GL(game)
try:
    # 1. Compile and link every real patched vanilla world shader in SHADOWQUALITY 2, 1, 0 and SSBO modes,
    # plus our packed 3D LOD shadow map shader (lodshadowmap.vsh/.fsh).
    mod_shaders = repo / "VintageHorizons/assets/dodenslandscapes/shaders"
    # Our shadow vertex shader includes lodsubblock.vsh (sub-blocks, 0.5.4); the engine expands
    # includes from our own shaderincludes as it does the game's.
    mod_includes = load_includes(repo / "VintageHorizons/assets/dodenslandscapes")
    gl.program(expand_includes((mod_shaders / "lodshadowmap.vsh").read_text(encoding="utf-8"), mod_includes),
               (mod_shaders / "lodshadowmap.fsh").read_text(encoding="utf-8"))
    compiled = 1
    for name in targets:
        raw_v = expand_includes((game_assets / "shaders" / f"{name}.vsh").read_text(encoding="utf-8"), includes)
        raw_f = expand_includes((game_assets / "shaders" / f"{name}.fsh").read_text(encoding="utf-8"), includes)
        pv = patch_vertex(raw_v)
        pf = patch_fragment(raw_f)
        for sq in (2, 1, 0):
            oit = 1 if name in ("chunktransparent", "chunkliquid") else 0
            pref = engine_prefix(sq, use_ssbo=0, oit=oit)
            gl.program(with_prefix(pv, pref), with_prefix(pf, pref))
            compiled += 1
        if name == "chunkopaque":
            pref = engine_prefix(2, use_ssbo=1, oit=0)
            gl.program(with_prefix(pv, pref, version="430 core"), with_prefix(pf, pref))
            compiled += 1
    print(f"compiled and linked all {compiled} patched vanilla world shaders on {game.name}")

    # 2. Functional pixel fixtures exercising vhApplyWorldShadows directly in OpenGL.
    harness_vert = """#version 330 core
out vec3 vhWorldPos;
out float vhSkyLight;
uniform vec3 testWorldPos;
uniform float testSkyLight;
void main() {
    vec2 c = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
    vhWorldPos = testWorldPos;
    vhSkyLight = testSkyLight;
}
"""
    harness_frag = (
        "#version 330 core\n#define SHADOWQUALITY 2\n"
        + FRAG_HELPERS
        + """
uniform float testVanillaB;
uniform float testVanillaCov;
uniform vec3 testNormal;
layout(location = 0) out vec4 outColor;
void main() {
    float b = vhApplyWorldShadows(testVanillaB, testVanillaCov, testNormal);
    outColor = vec4(b, vhDbgHill, vhDbgCloud, 1.0);
}
"""
    )
    prog = gl.program(harness_vert, harness_frag)

    def ceil4(c):
        return c if isinstance(c, tuple) else (c, 0., 0., 0.)

    def set_sun_disc(program, disc):
        """disc None: dev.56 point sun. Else (apparent angle rad, radius rad)."""
        if disc is None:
            h.point_sun(gl, program)
        else:
            gl.uniform(program, "vhSunDiscParams", (disc[0], disc[1]))

    def horizon_tex(ready, far, full, normalized=False):
        return h.horizon_texture(ceil4(far), ceil4(full), normalized=normalized) if ready else h.horizon_unready()

    def shadow_box(half_width):
        scale = 0.5 / half_width
        return [scale, 0., 0., 0., 0., 0., 0., 0., 0., scale, 0., 0., 0.5, 0.5, 0.5, 1.]

    def eval_shadow(
        direct=0.5,
        wall=400.,
        ground=90.,
        vanilla_b=1.0,
        vanilla_cov=0.0,
        cast_reach=0.0,
        box=1000.0,
        small=0.0,
        fine=None,
        cloud=None,
        cloud_strength=0.0,
        cloud_mix_scale=None,
        sky=1.0,
        on=1,
        map3d=0,
        wall_range=(34, 37),
        horizon_ready=0,
        horizon_ceil=0.,
        horizon_full_ceil=None,
        lod_depth=None,
        world_pos=(0., -10., 0.),
        sun_pos=(0.9486833, 0.3162278, 0.0),
        steady_weather=0,
        contrast=0.0,
        normal=(0., 1., 0.),
        disc=None,
        normalized_horizon=False,
    ):
        if horizon_full_ceil is None:
            horizon_full_ceil = horizon_ceil
        if cloud_mix_scale is None:
            cloud_mix_scale = 0.0 if cloud is None else 1.0
        lod_matrix = (
            [0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0.5, 0.5, 0.5, 1.]
            if lod_depth is not None
            else [0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 2.0, 2.0, 0.5, 1.]
        )
        gl.fn("UseProgram", None, C.c_uint)(prog)
        set_sun_disc(prog, disc)
        for k, v in {
            "testWorldPos": world_pos,
            "testSkyLight": sky,
            "testVanillaB": vanilla_b,
            "testVanillaCov": vanilla_cov,
            "testNormal": normal,
            "vhCameraY": 100.,
            "vhSunPos": sun_pos,
            "vhDirectShadow": direct,
            "vhShadowContrast": contrast,
            "vhCloudShadowStrength": cloud_strength,
            "vhCloudMixScale": cloud_mix_scale,
            "vhCloudProjection": (0., 0., 1. / 64., 0.),
            "vhCloudOrigin": (-1000., -1000.),
            "vhCloudLevel": 200.,
            "vhCloudTileSize": 50.,
            "vhShadowWrap": (4096., 4096.),
            "vhShadowSpan": 8192.,
            "vhShadowReach": 4096.,
            "vhSmallShadowShare": small,
            "vhFineShadowWrap": (1024., 1024.),
            "vhFineShadowSpan": 2048.,
            "vhFineShadowReach": 1024.,
            "vhLodShadowMatrix": lod_matrix,
            "vhLodShadowOffset": (0., 0., 0.),
            "vhLodShadowFade": (400., 480.),
            "vhVanillaCastReach": cast_reach,
            "vhVanillaShadowMatrix": shadow_box(box),
        }.items():
            gl.uniform(prog, k, v)
        for k, v in {
            "vhVanillaShadowsOn": on,
            "vhSteadyWeatherOn": steady_weather,
            "vhCloudFadeOn": 0 if cloud is None else 1,
            "vhCloudShadowBoundsReady": 0,
            "vhShadowSplitDebug": 0,
            "vhLodShadowMapReady": map3d,
            "vhHorizonShadowReady": horizon_ready,
        }.items():
            gl.uniform(prog, k, v, integer=True)
        # 64 texels over 8192 blocks: default wall_range (34, 37) puts a wall at x = 256..640.
        lo, hi = wall_range
        data = [((wall if lo <= i < hi else ground) / 4096.) for i in range(64) for _ in range(4)]
        out = gl.render_target(prog, 4, 4, [
            ("vhShadowHeights", 64, 1, data),
            ("vhFineShadowHeights", 64, 1, [fine / 4096.] * 256 if fine else data),
            ("vhCloudShadowBounds", 1, 1, [-1.25, 11., 0., 0.]),
            ("vhCloudShadowProjection", 2, 2, [cloud or 0., 0., 0., 0.] * 4),
            horizon_tex(horizon_ready, horizon_ceil, horizon_full_ceil, normalized=normalized_horizon),
            ("vhLodShadowMap", 2, 2, [1.0 if lod_depth is None else lod_depth] * 4, None, 0x81A6),
        ])[2]
        return out[0]

    def check(label, got, expected):
        print(f"{label:<52} got {got:.3f}  expected {expected:.3f}")
        assert abs(got - expected) < 2e-3, f"{label}: got {got}, expected {expected}"

    check("sunlit under distant hill", eval_shadow(), 0.5)
    check("vanilla shadow under distant hill (no 2x)", eval_shadow(vanilla_b=0.5), 0.5)
    check("near hill held by vanilla shadow map", eval_shadow(vanilla_cov=1.0, cast_reach=1000.0, box=1000.0), 1.0)
    check("distant hill past vanilla cast reach", eval_shadow(vanilla_cov=1.0, cast_reach=200.0, box=1000.0), 0.5)
    check("distant hill outside shadow box", eval_shadow(vanilla_cov=1.0, cast_reach=1000.0, box=200.0), 0.5)
    check("cloud shadow on sunlit vanilla ground", eval_shadow(wall=90., cloud=1.0, cloud_strength=0.55), 0.45)
    check("cloud shadow over vanilla shadow (min)", eval_shadow(wall=90., vanilla_b=0.5, cloud=1.0, cloud_strength=0.55), 0.45)
    check("half cloud weakens hill shadow", eval_shadow(cloud=0.5, cloud_strength=0.0), 0.75)
    check("fine trees off inside vanilla coverage", eval_shadow(wall=90., small=1.0, fine=200., vanilla_cov=1.0), 1.0)
    check("fine trees active outside vanilla coverage", eval_shadow(wall=90., small=1.0, fine=200., vanilla_cov=0.0), 0.5)
    check("3d map suppresses inner coarse (<400m)", eval_shadow(small=1.0, map3d=1, vanilla_cov=0.0, wall_range=(33, 35)), 1.0)
    check("3d map keeps far mountain coarse (>480m)", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, cast_reach=1000.0, box=1000.0, wall_range=(36, 38)), 0.5)
    check("1-tap horizon map shadows near vanilla", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, wall=90., horizon_ready=1, horizon_ceil=140., horizon_full_ceil=140.), 0.5)
    check("1-tap horizon map lit when ceiling below y", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, wall=90., horizon_ready=1, horizon_ceil=80., horizon_full_ceil=80.), 1.0)
    check("dual-ch horizon near (<400m) uses R not G", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, wall=90., horizon_ready=1, horizon_ceil=80., horizon_full_ceil=140., lod_depth=0.9, world_pos=(-200., -10., 0.)), 1.0)
    check("dual-ch horizon near (<400m) 3D blocked stays full", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, wall=90., horizon_ready=1, horizon_ceil=80., horizon_full_ceil=140., lod_depth=0.2, world_pos=(-200., -10., 0.)), 0.5)
    check("dual-ch horizon midpoint (440m) 3D blocked no dip", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, wall=90., horizon_ready=1, horizon_ceil=0., horizon_full_ceil=140., lod_depth=0.2, world_pos=(-440., -10., 0.)), 0.5)
    check("dual-ch horizon midpoint (440m) lit blends R/G 140", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, wall=90., horizon_ready=1, horizon_ceil=0., horizon_full_ceil=140., lod_depth=0.9, world_pos=(-440., -10., 0.)), 0.625)
    check("dual-ch horizon midpoint (440m) lit blends R/G 400", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, wall=90., horizon_ready=1, horizon_ceil=0., horizon_full_ceil=400., lod_depth=0.9, world_pos=(-440., -10., 0.)), 0.625)
    check("dual-ch horizon occluder edge (440m->488m) uses G", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, wall=90., horizon_ready=1, horizon_ceil=80., horizon_full_ceil=140., lod_depth=0.9, world_pos=(440., -10., 0.)), 0.5)
    check("dual-ch horizon far (>480m) uses G not R", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, wall=90., horizon_ready=1, horizon_ceil=80., horizon_full_ceil=140., lod_depth=0.9, world_pos=(520., -10., 0.)), 0.5)
    check("dual-ch horizon G ramp (+0.5/3.0) unsaturated midpoint", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, wall=90., horizon_ready=1, horizon_ceil=80., horizon_full_ceil=92.0, lod_depth=0.9, world_pos=(520., -10., 0.)), 0.75)
    check("dual-ch horizon G ramp (+0.5/3.0) zero at +0.5 threshold", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, wall=90., horizon_ready=1, horizon_ceil=80., horizon_full_ceil=90.5, lod_depth=0.9, world_pos=(520., -10., 0.)), 1.0)
    check("dual-ch horizon without 3D map uses G", eval_shadow(small=0.0, map3d=0, vanilla_cov=0.0, wall=90., horizon_ready=1, horizon_ceil=80., horizon_full_ceil=140., world_pos=(100., -10., 0.)), 0.5)
    # 0.5.4-dev.58 two-blocker (H, d) square-sun penumbra (r = 2.5 deg). Expected values come from a Python
    # reference of HorizonSunDiscMath (rain-curtain-check.py); direct shadow 0.5 -> output = 1 - 0.5 * shadowed.
    DISC_R = math.radians(2.5)

    def disc_horizon(alpha_deg, ridge_deg, distance=1000.0, y_level=90.0, flat=False, label=None):
        top = y_level + distance * math.tan(math.radians(ridge_deg))
        full = h.encode_blocker_texel(y_level, 8., y_level, 8.) if flat else h.ridge_blocker_texel(top, distance)
        far = h.encode_blocker_texel(y_level, 52., y_level, 52.) if flat else h.ridge_blocker_texel(top, distance + 4.0)
        disc = (math.radians(alpha_deg), DISC_R)
        got = eval_shadow(small=0.0, map3d=0, vanilla_cov=0.0, wall=90., horizon_ready=1,
                          horizon_ceil=far, horizon_full_ceil=full, normalized_horizon=True,
                          world_pos=(100., -10., 0.), disc=disc)
        shadowed = h.sample_horizon(full, y_level, 0.5, 3.0, math.radians(alpha_deg), DISC_R)
        return got, 1.0 - 0.5 * shadowed, shadowed

    for label, alpha, ridge, lo_s, hi_s in (
        ("disc ridge top rim (alpha -0.4, ridge 2.0)", -0.4, 2.0, 0.85, 0.95),
        ("disc ridge centre (alpha 2.0, ridge 2.0)", 2.0, 2.0, 0.4, 0.6),
        ("disc ridge bottom rim clear (alpha 4.5, ridge 2.0)", 4.5, 2.0, 0.0, 0.02),
        ("disc low-sun ridge peek (alpha -0.2, ridge 0.8)", -0.2, 0.8, 0.2, 0.8),
    ):
        got, expected, shadowed = disc_horizon(alpha, ridge)
        assert lo_s <= shadowed <= hi_s, f"{label}: reference shadow {shadowed:.3f} outside [{lo_s}, {hi_s}]"
        check(label, got, expected)
    for alpha in (-0.2, 1.0, 2.0, 4.5, 20.0):
        got, expected, shadowed = disc_horizon(alpha, 0.0, flat=True)
        assert shadowed == 0.0, (alpha, shadowed)
        check(f"disc flat ground never shadows (alpha {alpha})", got, 1.0)
    for alpha in (1.0, 3.0):
        disc = (math.radians(alpha), DISC_R)
        flat_t = h.encode_blocker_texel(90., 8., 90., 8.)
        assert h.sample_horizon(flat_t, 90., 0.5, 3.0, math.radians(alpha), DISC_R) == 0.0
        check(f"disc flat ground low sun alpha {alpha:g}",
              eval_shadow(small=0.0, map3d=0, vanilla_cov=0.0, wall=90., horizon_ready=1, horizon_ceil=flat_t,
                          horizon_full_ceil=flat_t, normalized_horizon=True, world_pos=(100., -10., 0.), disc=disc), 1.0)
        check(f"disc flat ground coarse fallback alpha {alpha:g}",
              eval_shadow(wall=90., horizon_ready=0, disc=disc), 1.0)
    # The point sun on ceiling data stays dev.56: ceiling x vs y + bias over a 3-block ramp.
    check("disc params radius 0 equals point sun (ramp)",
          eval_shadow(small=0.0, map3d=0, vanilla_cov=0.0, wall=90., horizon_ready=1, horizon_ceil=80.0,
                      horizon_full_ceil=(92.0, 0., 0., 0.), world_pos=(100., -10., 0.),
                      disc=(math.radians(2.0), 0.0)), 0.75)
    # Layer choice: far (layer 0) must not leak into the no-3D-map path that reads layer 1 (full).
    check("disc reads layer 1 (full) when no 3D map",
          eval_shadow(small=0.0, map3d=0, vanilla_cov=0.0, wall=90., horizon_ready=1,
                      horizon_ceil=h.encode_blocker_texel(500., 100., 500., 100.),
                      horizon_full_ceil=h.encode_blocker_texel(90., 8., 90., 8.),
                      normalized_horizon=True, world_pos=(100., -10., 0.),
                      disc=(math.radians(2.0), DISC_R)), 1.0)

    # Coarse fallback (horizon map not ready), disc vs point. Receiver at yLevel 90, sun along +x; the coarse
    # ladder reads 64 linear texels of the height ring (128 blocks each).
    COARSE_STEPS = (12.0, 17.4, 25.23, 36.58, 53.05, 76.92, 111.53, 161.72, 234.49, 340.01, 493.02, 714.88)

    def ring_height(texels, x):
        f = (x + 4096.0) / 8192.0 * 64.0 - 0.5
        i0 = math.floor(f)
        t = f - i0
        a = texels[min(63, max(0, i0))]
        b = texels[min(63, max(0, i0 + 1))]
        return a + (b - a) * t

    def coarse_expect(texels, y_level, x0, alpha_deg, point_rise, game, weight_fn, start=0):
        """max over steps of raw * weight * (1 - game); raw is the disc or the dev.56 point ladder."""
        out = 0.0
        for along in COARSE_STEPS[start:]:
            land = ring_height(texels, x0 + along)
            if alpha_deg is None:
                raw = max(0., min(1., (land - (y_level + 1.5 + point_rise * along)) / 6.0))
            else:
                raw = h.coarse_disc_shadow(land, y_level + 1.5, along, math.radians(alpha_deg), DISC_R)
            out = max(out, raw * weight_fn(x0 + along) * (1.0 - game(x0 + along)))
        return out

    sun_alpha = math.degrees(math.asin(0.3162278))
    sun_rise = 0.3162278 / 0.9486833
    wall_texels = [205. if 34 <= i < 37 else 90. for i in range(64)]
    wall_h = 205.
    one = lambda x: 1.0
    zero = lambda x: 0.0
    cov4 = lambda x: 0.4
    # Wall 205 sits at the sun disc's lower rim from yLevel 90 (partial disc shadow at the 340/493 steps).
    d_cov = coarse_expect(wall_texels, 90., 0., sun_alpha, sun_rise, zero, one)
    p_cov = coarse_expect(wall_texels, 90., 0., None, sun_rise, zero, one)
    assert 0.05 < d_cov < 0.95, f"coarse disc fixture must be partial, got {d_cov:.3f}"
    disc_sun = (math.radians(sun_alpha), DISC_R)
    check("coarse fallback point sun unchanged (dev.56 ladder)",
          eval_shadow(wall=wall_h, horizon_ready=0), 1.0 - 0.5 * p_cov)
    check("coarse fallback disc partial shadow",
          eval_shadow(wall=wall_h, horizon_ready=0, disc=disc_sun), 1.0 - 0.5 * d_cov)
    check("coarse fallback disc radius 0 equals point",
          eval_shadow(wall=wall_h, horizon_ready=0, disc=(math.radians(sun_alpha), 0.0)),
          1.0 - 0.5 * p_cov)
    # vhCheckGame path: game coverage 0.4 inside the vanilla box scales the disc shadow, applied before coverage.
    g_cov = coarse_expect(wall_texels, 90., 0., sun_alpha, sun_rise, cov4, one)
    check("coarse fallback disc under vhCheckGame (cov 0.4)",
          eval_shadow(wall=wall_h, horizon_ready=0, vanilla_cov=0.4, cast_reach=1000.0, box=1000.0, disc=disc_sun),
          1.0 - 0.5 * g_cov)
    assert abs(g_cov - 0.6 * d_cov) < 1e-6
    check("coarse fallback disc fully held by vanilla map (cov 1)",
          eval_shadow(wall=wall_h, horizon_ready=0, vanilla_cov=1.0, cast_reach=1000.0, box=1000.0, disc=disc_sun), 1.0)
    check("coarse fallback point under vhCheckGame (cov 0.4) unchanged",
          eval_shadow(wall=wall_h, horizon_ready=0, vanilla_cov=0.4, cast_reach=1000.0, box=1000.0),
          1.0 - 0.5 * coarse_expect(wall_texels, 90., 0., None, sun_rise, cov4, one))
    # 3D map on: coarse weight smoothstep(400, 480, |at|) multiplies the disc shadow (no game term). Receiver at
    # x=-60: the 493 step lands at 433 (weight 0.37) and start step skips the inner ladder.
    def sstep(a, b, x):
        t = max(0., min(1., (x - a) / (b - a)))
        return t * t * (3. - 2. * t)
    w3 = lambda x: sstep(400., 480., abs(x))
    wall_w = 255.
    wall_texels_w = [wall_w if 34 <= i < 37 else 90. for i in range(64)]
    d_w = coarse_expect(wall_texels_w, 90., -60., sun_alpha, sun_rise, zero, w3, start=9)
    p_w = coarse_expect(wall_texels_w, 90., -60., None, sun_rise, zero, w3, start=9)
    assert 0.05 < d_w < 0.95, f"weighted disc fixture must be partial, got {d_w:.3f}"
    check("coarse fallback + 3D map: disc scaled by coarse weight",
          eval_shadow(small=1.0, map3d=1, vanilla_cov=0.0, wall=wall_w, horizon_ready=0, lod_depth=1.0,
                      world_pos=(-60., -10., 0.), disc=disc_sun), 1.0 - 0.5 * d_w)
    check("coarse fallback + 3D map: point weight unchanged",
          eval_shadow(small=1.0, map3d=1, vanilla_cov=0.0, wall=wall_w, horizon_ready=0, lod_depth=1.0,
                      world_pos=(-60., -10., 0.)), 1.0 - 0.5 * p_w)
    check("steady weather fades vanilla shadow under cloud", eval_shadow(wall=90., vanilla_b=0.5, cloud=1.0, cloud_strength=0.35, steady_weather=1), 0.65)
    check("steady weather keeps sunlit vanilla shadow", eval_shadow(wall=90., vanilla_b=0.5, cloud=0.0, cloud_strength=0.35, steady_weather=1), 0.50)
    check("cave / indoor pixel untouched", eval_shadow(sky=0.0, cloud=1.0, cloud_strength=0.55), 1.0)
    check("master switch off", eval_shadow(on=0, cloud=1.0, cloud_strength=0.55), 1.0)
    check("cloud shadow contrast: top face", eval_shadow(wall=90., cloud=1.0, cloud_strength=0.55, contrast=0.65, normal=(0., 1., 0.)), 0.450)
    check("cloud shadow contrast: N/S wall", eval_shadow(wall=90., cloud=1.0, cloud_strength=0.55, contrast=0.65, normal=(0., 0., 1.)), 0.36225)
    check("cloud shadow contrast: E/W wall", eval_shadow(wall=90., cloud=1.0, cloud_strength=0.55, contrast=0.65, normal=(1., 0., 0.)), 0.32715)
    check("hill shadow contrast: top face", eval_shadow(contrast=0.65, normal=(0., 1., 0.)), 0.500)
    check("hill shadow contrast: N/S wall", eval_shadow(contrast=0.65, normal=(0., 0., 1.)), 0.4025)
    check("hill shadow contrast: E/W wall", eval_shadow(contrast=0.65, normal=(1., 0., 0.)), 0.3635)
    check("hill shadow contrast: away wall beats early-out", eval_shadow(vanilla_b=0.45, contrast=0.65, normal=(1., 0., 0.)), 0.3635)
    check("sunlit wall untouched by shadow contrast", eval_shadow(wall=90., cloud=0.0, contrast=0.65, normal=(1., 0., 0.)), 1.0)
    # 0.5.4-dev.17 Item A: monotonic clear/overcast blend without cloud-edge halos, wall rims, or SeamFade erasure.
    check("half cloud edge over hill (no bright halo)", eval_shadow(cloud=0.5, cloud_strength=0.55), 0.475)
    check("seam fade 0.5 under solid cloud keeps shadow", eval_shadow(vanilla_b=0.5, direct=0.45, cloud=1.0, cloud_strength=0.55, cloud_mix_scale=0.5), 0.475)
    check("wall counterexample (50% cloud, 0.45 depth, E/W)", eval_shadow(wall=90., vanilla_b=0.5, cloud=0.5, cloud_strength=0.45, contrast=0.65, normal=(1., 0., 0.)), 0.4574325)
    check("clear-sky vanilla wall untouched by contrast", eval_shadow(wall=90., vanilla_b=0.5, cloud=0.0, contrast=0.65, normal=(1., 0., 0.)), 0.500)
    check("dawn low cloud mix scale stays smooth", eval_shadow(cloud=1.0, cloud_strength=0.55, cloud_mix_scale=0.05), 0.4975)
    check("zero cloud mix scale disables blend", eval_shadow(cloud=1.0, cloud_strength=0.55, cloud_mix_scale=0.0), 0.500)
    check("full seam fade keeps steady-weather vanilla shadow", eval_shadow(wall=90., direct=0.0, vanilla_b=0.5, cloud=1.0, cloud_strength=0.55, cloud_mix_scale=0.0, steady_weather=1), 0.500)
    # Sweep across 0.99 to verify thick-cloud blend stays monotonic with no shortcut bump.
    b_989 = eval_shadow(cloud=0.9899, cloud_strength=0.55)
    b_990 = eval_shadow(cloud=0.9901, cloud_strength=0.55)
    b_100 = eval_shadow(cloud=1.0, cloud_strength=0.55)
    check("thick cloud sweep monotonic at 0.9899", b_989, 0.5 + (0.45 - 0.5) * 0.9899)
    check("thick cloud sweep monotonic at 0.9901", b_990, 0.5 + (0.45 - 0.5) * 0.9901)
    assert b_989 >= b_990 >= b_100 - 1e-5, f"non-monotonic thick cloud sweep: {b_989}, {b_990}, {b_100}"
    check("zero residual cloud depth dissolves vanilla shadow", eval_shadow(wall=90., direct=0.0, vanilla_b=0.5, cloud=1.0, cloud_strength=0.0, cloud_mix_scale=1.0), 1.000)
    check("sheltered doorway cutoff: sky 0.05 untouched", eval_shadow(wall=90., direct=0.0, vanilla_b=0.5, cloud=1.0, cloud_strength=0.55, sky=0.05), 0.500)
    check("sheltered doorway cutoff: sky 0.06 stays smooth", eval_shadow(wall=90., direct=0.0, vanilla_b=0.5, cloud=1.0, cloud_strength=0.55, sky=0.06), 0.4996375)
    check("sheltered porch sky 0.15 blends smoothly", eval_shadow(wall=90., direct=0.0, vanilla_b=0.5, cloud=1.0, cloud_strength=0.55, sky=0.15), 0.475)
    # 0.5.4-dev.17 Item B: tapered 2D-cylinder skipZ capped by legacy skip.
    check("outer sunward elevated receiver catches 3D crest", eval_shadow(small=1.0, map3d=1, vanilla_cov=0.85, cast_reach=127.0, wall=90., horizon_ready=1, horizon_ceil=0., horizon_full_ceil=0., lod_depth=0.48, world_pos=(115., 80., 0.)), 0.500)
    check("interior player receiver keeps vanilla tree crisp", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, cast_reach=127.0, wall=90., horizon_ready=1, horizon_ceil=0., horizon_full_ceil=0., lod_depth=0.48, world_pos=(0., 0., 0.)), 1.000)
    check("anti-sun receiver caps skip at legacy cast reach", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, cast_reach=127.0, wall=90., horizon_ready=1, horizon_ceil=0., horizon_full_ceil=0., lod_depth=0.402, world_pos=(-80., 0., 0.), sun_pos=(0.8, 0.6, 0.0)), 0.500)
    check("anti-sun edge taper opens smoothly near reach", eval_shadow(small=1.0, map3d=1, vanilla_cov=1.0, cast_reach=127.0, wall=90., horizon_ready=1, horizon_ceil=0., horizon_full_ceil=0., lod_depth=0.485, world_pos=(-124., 0., 0.)), 0.500)
    check("outer vanilla fade band (cov 0.4) hands off to 3D", eval_shadow(small=1.0, map3d=1, vanilla_cov=0.4, cast_reach=127.0, wall=90., horizon_ready=1, horizon_ceil=0., horizon_full_ceil=0., lod_depth=0.48, world_pos=(-60., 0., 0.)), 0.500)

    # 3. SHADOWQUALITY == 1, 2 and 0 real-shader paths using stock shadowcoords.vsh calcShadowMapCoords()
    # + patched fogandlight.fsh getBrightnessFromShadowMap().
    raw_shadow_v = expand_includes((game_assets / "shaderincludes" / "shadowcoords.vsh").read_text(encoding="utf-8"), includes)
    raw_fog_f = expand_includes((game_assets / "shaderincludes" / "fogandlight.fsh").read_text(encoding="utf-8"), includes)
    patched_fog_f = patch_fragment(raw_fog_f)
    patched_fog_shadow_only = patched_fog_f[:patched_fog_f.index(FRAG_NORMAL_ANCHOR)]
    patched_fog_no_guards = patch_fragment(
        raw_fog_f.replace(SHADOW_FAR_GUARD, "if (shadowCoordsFar.w >= 0.0001)")
                 .replace(SHADOW_NEAR_GUARD, "if (shadowCoordsNear.w >= 0.0001)")
    )
    patched_fog_no_guards_shadow_only = patched_fog_no_guards[:patched_fog_no_guards.index(FRAG_NORMAL_ANCHOR)]

    def build_real_shadow_prog(shadow_quality, frag_shadow_body):
        vert = (
            "#version 330 core\n"
            + engine_prefix(shadow_quality, use_ssbo=0, oit=0)
            + "out vec3 vhWorldPos;\n"
            + "out float vhSkyLight;\n"
            + ("out float vhBlockBright;\n" if shadow_quality == 0 else "out float blockBrightness;\n")
            + "out vec3 normal;\n"
            + raw_shadow_v
            + """
uniform vec3 testWorldPos;
uniform float testSkyLight;
void main() {
    vec2 c = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
    vhWorldPos = testWorldPos;
    vhSkyLight = testSkyLight;
"""
            + ("    vhBlockBright = 0.0;\n" if shadow_quality == 0 else "    blockBrightness = 0.0;\n")
            + """    normal = vec3(0.0, 1.0, 0.0);
    calcShadowMapCoords(mat4(1.0), vec4(testWorldPos, 1.0));
}
"""
        )
        cov_out = (
            "vec2(shadowCoordsFar.w, shadowCoordsNear.w)" if shadow_quality > 1
            else "vec2(shadowCoordsFar.w, 0.0)" if shadow_quality == 1
            else "vec2(0.0, 0.0)"
        )
        frag = (
            "#version 330 core\n"
            + engine_prefix(shadow_quality, use_ssbo=0, oit=0)
            + "uniform vec4 rgbaFog;\n"
            + "in vec3 normal;\n"
            + frag_shadow_body
            + f"\nlayout(location = 0) out vec4 outColor;\nvoid main() {{\n    vec2 cov = {cov_out};\n    outColor = vec4(getBrightnessFromShadowMap(), cov.x, cov.y, 1.0);\n}}\n"
        )
        return gl.program(vert, frag)

    sq1_prog = build_real_shadow_prog(1, patched_fog_shadow_only)
    sq1_noguard_prog = build_real_shadow_prog(1, patched_fog_no_guards_shadow_only)
    sq2_prog = build_real_shadow_prog(2, patched_fog_shadow_only)
    sq0_prog = build_real_shadow_prog(0, patched_fog_shadow_only)
    flat_data = [90. / 4096.] * 256

    def eval_real(
        target_prog,
        world_pos,
        shadow_range_far=300.0,
        shadow_range_near=33.0,
        cast_reach=127.0,
        lod_depth=1.0,
        far_depth=1.0,
        near_depth=1.0,
        live_cascades=2,
        on=1,
        steady=0,
        shadow_intensity=1.0,
        seam_shadow=1.0,
        low_sun_floor=0.0,
        low_sun_horizon=0,
        sun_pos=(0.9486833, 0.3162278, 0.0),
        direct=0.5,
        small=1.0,
        map3d=1,
        horizon_ready=1,
        horizon_ceil=0.0,
        horizon_full_ceil=0.0,
        coarse=None,
        fine=None,
        with_near=False,
        coarse_texels=None,
        disc=None,
        normalized_horizon=False,
        cloud_blocked=0.0,
        cloud_fade=0.0,
        cloud_depth=0.0,
        weather_loss=0.0,
    ):
        gl.fn("UseProgram", None, C.c_uint)(target_prog)
        set_sun_disc(target_prog, disc)
        for k, v in {
            "testWorldPos": world_pos,
            "testSkyLight": 1.0,
            "shadowRangeFar": shadow_range_far,
            "shadowRangeNear": shadow_range_near,
            "toShadowMapSpaceMatrixFar": [0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0.5, 0.5, 0.5, 1.],
            "toShadowMapSpaceMatrixNear": [0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0.5, 0.5, 0.5, 1.],
            "shadowIntensity": shadow_intensity,
            "vhSeamShadowIntensity": seam_shadow,
            "vhLowSunFloor": low_sun_floor,
            "shadowMapWidthInv": 1.0 / 2048.0,
            "shadowMapHeightInv": 1.0 / 2048.0,
            "vhCameraY": 100.,
            "vhSunPos": sun_pos,
            "vhDirectShadow": direct,
            "vhShadowContrast": 0.0,
            "vhCloudShadowStrength": cloud_depth,
            "vhCloudMixScale": cloud_fade,
            "vhCloudWeatherLoss": weather_loss,
            "vhCloudProjection": (0., 0., 1. / 64., 0.),
            "vhCloudOrigin": (-1000., -1000.),
            "vhCloudLevel": 200.,
            "vhCloudTileSize": 50.,
            "vhShadowWrap": (4096., 4096.),
            "vhShadowSpan": 8192.,
            "vhShadowReach": 4096.,
            "vhSmallShadowShare": small,
            "vhFineShadowWrap": (1024., 1024.),
            "vhFineShadowSpan": 2048.,
            "vhFineShadowReach": 1024.,
            "vhLodShadowMatrix": [0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0.5, 0.5, 0.5, 1.],
            "vhLodShadowOffset": (0., 0., 0.),
            "vhLodShadowFade": (400., 480.),
            "vhVanillaCastReach": cast_reach,
            "vhVanillaShadowMatrix": shadow_box(1000.0),
        }.items():
            gl.uniform(target_prog, k, v)
        for k, v in {
            "vhVanillaShadowsOn": on,
            "vhSteadyWeatherOn": steady,
            "vhVanillaLiveCascades": live_cascades,
            "vhLowSunHorizon": low_sun_horizon,
            "vhCloudFadeOn": int(cloud_fade > 0.0),
            "vhCloudShadowBoundsReady": 0,
            "vhShadowSplitDebug": 0,
            "vhLodShadowMapReady": map3d,
            "vhHorizonShadowReady": horizon_ready,
        }.items():
            gl.uniform(target_prog, k, v, integer=True)
        textures = [
            ("shadowMapFar", 2, 2, [far_depth] * 4, None, 0x81A6),
            ("vhShadowHeights", 64, 1,
             [v / 4096. for t in coarse_texels for v in (t,) * 4] if coarse_texels is not None
             else [coarse / 4096.] * 256 if coarse is not None else flat_data),
            ("vhFineShadowHeights", 64, 1, [fine / 4096.] * 256 if fine is not None else flat_data),
            ("vhCloudShadowBounds", 1, 1, [-1.25, 11., 0., 0.]),
            ("vhCloudShadowProjection", 2, 2, [cloud_blocked, 0., 0., 0.] * 4),
            horizon_tex(horizon_ready, horizon_ceil, horizon_full_ceil, normalized=normalized_horizon),
            ("vhLodShadowMap", 2, 2, [lod_depth] * 4, None, 0x81A6),
        ]
        if with_near:
            textures.insert(1, ("shadowMapNear", 2, 2, [near_depth] * 4, None, 0x81A6))
        px = gl.render_target(target_prog, 4, 4, textures)[2]
        return px[0], px[1], px[2]

    def eval_sq1(world_pos, shadow_range_far, cast_reach, lod_depth):
        b, far_cov, _ = eval_real(
            sq1_prog, world_pos, shadow_range_far=shadow_range_far,
            cast_reach=cast_reach, lod_depth=lod_depth, live_cascades=1)
        return b, far_cov

    # Range-limited SHADOWQUALITY 1 (shadowRangeFar=150 -> cast_reach=127.5): real calcShadowMapCoords()
    # yields w ≈ 0.197 at (115, 35, 0); legacy skip 0.0173 missed depth 0.49, new skip catches it.
    sq1_range_b, sq1_range_cov = eval_sq1((115., 35., 0.), 150.0, 127.5, 0.49)
    assert 0.15 < sq1_range_cov < 0.25, f"expected real far coverage ~0.197, got {sq1_range_cov}"
    check("SHADOWQUALITY 1 range-limited real calcShadowMapCoords", sq1_range_b, 0.500)
    # View-distance-limited SHADOWQUALITY 1 (shadowRangeFar=300, cast_reach=127): real calcShadowMapCoords()
    # yields w ≈ 0.999 at (115, 35, 0); legacy skip 0.0826 missed depth 0.48, new cylinder skip catches it.
    sq1_view_b, sq1_view_cov = eval_sq1((115., 35., 0.), 300.0, 127.0, 0.48)
    assert sq1_view_cov > 0.95, f"expected real far coverage ~1.0, got {sq1_view_cov}"
    check("SHADOWQUALITY 1 view-limited real calcShadowMapCoords", sq1_view_b, 0.500)
    # Interior receiver in SHADOWQUALITY 1 (w=1.0 at origin): legacy/cylinder skip preserves vanilla shadows.
    sq1_inner_b, sq1_inner_cov = eval_sq1((0., 0., 0.), 300.0, 127.0, 0.48)
    assert sq1_inner_cov > 0.99, f"expected real far coverage 1.0 at origin, got {sq1_inner_cov}"
    check("SHADOWQUALITY 1 interior receiver keeps vanilla crisp", sq1_inner_b, 1.000)

    # 4. Frozen vanilla shadow map fixtures (0.5.4-dev.44): poisoned shadowMapFar / shadowMapNear
    #    with DropShadowIntensity == 0 and steady weather active must never bleed through, and must
    #    lift stale vanilla coverage for 3D LOD, fine height-map, and horizon fallbacks.
    # SHADOWQUALITY == 1 poisoned far cascade (far_depth = 0.0 -> fully occluded at cov = 1.0):
    b, far_cov, _ = eval_real(
        sq1_prog, (0., 0., 0.), far_depth=0.0, live_cascades=1,
        steady=1, shadow_intensity=0.0, seam_shadow=1.0, direct=0.0)
    assert far_cov > 0.99, f"expected SQ1 live control cov ~1.0, got {far_cov}"
    check("SQ1 poisoned far map live control darkens", b, 0.500)
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), far_depth=0.0, live_cascades=0,
        steady=1, shadow_intensity=0.0, seam_shadow=1.0, direct=0.0)
    check("SQ1 poisoned far map stale stays sunlit", b, 1.000)
    b, _, _ = eval_real(
        sq1_noguard_prog, (0., 0., 0.), far_depth=0.0, live_cascades=0,
        steady=1, shadow_intensity=0.0, seam_shadow=1.0, direct=0.0)
    check("SQ1 poisoned far stale without loop guard stays lit", b, 1.000)
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), cast_reach=127.0, lod_depth=0.48, far_depth=0.0,
        live_cascades=0, steady=1, shadow_intensity=0.0, seam_shadow=1.0, direct=0.5, map3d=1)
    check("SQ1 stale lifts 3D skip for interior LOD shadow", b, 0.500)
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), cast_reach=127.0, far_depth=0.0,
        live_cascades=0, steady=1, shadow_intensity=0.0, seam_shadow=1.0,
        direct=0.5, small=1.0, map3d=0, horizon_ready=0, fine=200.0)
    check("SQ1 stale lifts coverage for fine height fallback", b, 0.500)
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), cast_reach=127.0, far_depth=0.0,
        live_cascades=0, steady=1, shadow_intensity=0.0, seam_shadow=1.0,
        direct=0.5, small=0.0, map3d=0, horizon_ready=1, horizon_full_ceil=140.0)
    check("SQ1 stale keeps horizon fallback active", b, 0.500)
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), far_depth=0.0, live_cascades=0,
        on=0, steady=0, shadow_intensity=1.0, seam_shadow=0.0, direct=0.0)
    check("SQ1 opt-out keeps stock shadow with nonzero intensity", b, 0.500)

    # SHADOWQUALITY == 2: poison far and near cascades independently with verified receiver coverage.
    # (a) Far band receiver at (50, 0, 0) with near range 33, far range 300 -> near.w == 0, far.w > 0.99.
    b, far_cov, near_cov = eval_real(
        sq2_prog, (50., 0., 0.), shadow_range_far=300.0, shadow_range_near=33.0,
        far_depth=0.0, near_depth=1.0, live_cascades=2,
        steady=1, shadow_intensity=0.0, seam_shadow=1.0, direct=0.0, with_near=True)
    assert far_cov > 0.95 and near_cov < 0.01, f"expected SQ2 far-band cov, got far={far_cov}, near={near_cov}"
    check("SQ2 poisoned far map live control darkens", b, 0.500)
    b, _, _ = eval_real(
        sq2_prog, (50., 0., 0.), shadow_range_far=300.0, shadow_range_near=33.0,
        far_depth=0.0, near_depth=1.0, live_cascades=0,
        steady=1, shadow_intensity=0.0, seam_shadow=1.0, direct=0.0, with_near=True)
    check("SQ2 poisoned far map stale stays sunlit", b, 1.000)
    b, _, _ = eval_real(
        sq2_prog, (50., 0., 0.), shadow_range_far=300.0, shadow_range_near=33.0,
        far_depth=0.0, near_depth=1.0, live_cascades=1,
        steady=1, shadow_intensity=0.0, seam_shadow=1.0, direct=0.0, with_near=True)
    check("SQ2 missing near completion falls back to sunlit", b, 1.000)

    # (b) Near band receiver at (0, 0, 0) -> near.w == 1.0, far.w == 0.0 (shadowcoords.vsh subtracts nearSub).
    b, far_cov, near_cov = eval_real(
        sq2_prog, (0., 0., 0.), shadow_range_far=300.0, shadow_range_near=33.0,
        far_depth=1.0, near_depth=0.0, live_cascades=2,
        steady=1, shadow_intensity=0.0, seam_shadow=1.0, direct=0.0, with_near=True)
    assert near_cov > 0.99 and far_cov < 0.01, f"expected SQ2 near-band cov, got far={far_cov}, near={near_cov}"
    check("SQ2 poisoned near map live control darkens", b, 0.500)
    b, _, _ = eval_real(
        sq2_prog, (0., 0., 0.), shadow_range_far=300.0, shadow_range_near=33.0,
        far_depth=1.0, near_depth=0.0, live_cascades=0,
        steady=1, shadow_intensity=0.0, seam_shadow=1.0, direct=0.0, with_near=True)
    check("SQ2 poisoned near map stale stays sunlit", b, 1.000)
    b, _, _ = eval_real(
        sq2_prog, (0., 0., 0.), shadow_range_far=300.0, shadow_range_near=33.0,
        cast_reach=127.0, lod_depth=0.48, far_depth=1.0, near_depth=0.0, live_cascades=1,
        steady=1, shadow_intensity=0.0, seam_shadow=1.0, direct=0.5, map3d=1, with_near=True)
    check("SQ2 missing near completion lifts 3D LOD skip", b, 0.500)
    b, _, _ = eval_real(
        sq2_prog, (0., 0., 0.), shadow_range_far=300.0, shadow_range_near=33.0,
        far_depth=1.0, near_depth=0.0, live_cascades=0,
        on=0, steady=0, shadow_intensity=1.0, seam_shadow=0.0, direct=0.0, with_near=True)
    check("SQ2 opt-out keeps stock near shadow", b, 0.500)

    # SHADOWQUALITY == 0 path remains unaffected.
    b, _, _ = eval_real(
        sq0_prog, (0., 0., 0.), live_cascades=0,
        steady=1, direct=0.5, small=0.0, map3d=0, horizon_ready=1, horizon_full_ceil=140.0)
    check("SQ0 path keeps world shadow intact", b, 0.500)
    b, _, _ = eval_real(
        sq0_prog, (0., 0., 0.), live_cascades=0,
        steady=1, direct=0.5, small=0.0, map3d=0, horizon_ready=1, horizon_full_ceil=80.0)
    check("SQ0 path stays lit when unoccluded", b, 1.000)
    # 0.5.4-dev.57 low-sun fallback keep (vhFallbackKeep = 1: sun below 0.03, 3D map on, horizon map not ready):
    # the disc shadow feeds the (1 - game) fallback ladder. Sun y = 0.02 (alpha ~1.15 deg); the receiver sits at
    # the origin, where the real shadow coordinates give the vanilla map full coverage.
    ls_sun = (0.9998, 0.02, 0.0)
    ls_alpha = math.degrees(math.asin(0.02))
    ls_rise = 0.02 / 0.9998
    ls_texels = [106. if 34 <= i < 37 else 90. for i in range(64)]
    ls_disc = (math.radians(ls_alpha), DISC_R)
    d_keep = coarse_expect(ls_texels, 100., 0., ls_alpha, ls_rise, zero, one)
    p_keep = coarse_expect(ls_texels, 100., 0., None, ls_rise, zero, one)
    assert 0.05 < d_keep < 0.95, f"low-sun keep disc fixture must be partial, got {d_keep:.3f}"

    def keep(disc, cast_reach):
        return eval_real(
            sq1_prog, (0., 0., 0.), cast_reach=cast_reach, lod_depth=1.0, live_cascades=1, steady=0, direct=0.5,
            small=1.0, map3d=1, horizon_ready=0, low_sun_horizon=1, sun_pos=ls_sun,
            coarse_texels=ls_texels, disc=disc)
    check("low-sun fallback keep point unchanged", keep(None, 0.0)[0], 1.0 - 0.5 * p_keep)
    check("low-sun fallback keep disc partial", keep(ls_disc, 0.0)[0], 1.0 - 0.5 * d_keep)
    b_pt, cov_pt, _ = keep(None, 1000.0)
    b_dc, cov_dc, _ = keep(ls_disc, 1000.0)
    assert cov_dc > 0.99, f"expected full vanilla coverage at the origin, got {cov_dc}"
    check("low-sun fallback keep point under vhCheckFallbackGame",
          b_pt, 1.0 - 0.5 * coarse_expect(ls_texels, 100., 0., None, ls_rise, lambda x: cov_pt, one))
    check("low-sun fallback keep disc under vhCheckFallbackGame (disc applied before 1 - game)",
          b_dc, 1.0 - 0.5 * coarse_expect(ls_texels, 100., 0., ls_alpha, ls_rise, lambda x: cov_dc, one))

    # Daytime rain with Low-Sun Shadows off: only completed passes supply local shadow contrast.
    # The shader's stock shadowIntensity is still 0, including with Far Clouds off or server fog.
    for quality, program, with_near in ((1, sq1_prog, False), (2, sq2_prog, True)):
        common = dict(far_depth=0.0, near_depth=0.0, shadow_intensity=0.0,
                      low_sun_floor=0.0, direct=0.0, with_near=with_near)
        for label, live, steady, seam, blocked, expected in (
            ('held dry', quality, 1, 0.70, 0.0, 0.65),
            ('held cloud', quality, 1, 0.70, 1.0, 0.40),
            ('aborted dry', quality - 1, 1, 0.70, 0.0, 1.0),
            ('server fog dry', 0, 1, 0.0, 0.0, 1.0),
            ('Far Clouds off', 0, 0, 0.0, 0.0, 1.0),
        ):
            b, _, _ = eval_real(program, (0., 0., 0.), live_cascades=live, steady=steady, seam_shadow=seam,
                                cloud_blocked=blocked, cloud_fade=float(steady), cloud_depth=0.60, **common)
            check(f"SQ{quality} daytime rain {label}", b, expected)

    for degrees in h.RAIN_LIGHT_SUN_DEGREES:
        fade, ambient, weather_loss = h.localized_rain_light(degrees)
        angle = math.radians(degrees)
        common = dict(live_cascades=0, steady=int(fade > 0.0), shadow_intensity=0.0, seam_shadow=0.0,
                      sun_pos=(math.cos(angle), math.sin(angle), 0.), direct=0.0,
                      cloud_fade=fade, cloud_depth=h.RAIN_CLOUD_DIAL, weather_loss=weather_loss)
        dry, _, _ = eval_real(sq1_prog, (0., 0., 0.), **common)
        wet, _, _ = eval_real(sq1_prog, (0., 0., 0.), cloud_blocked=1.0, **common)
        check(f"SQ1 rain at {degrees:g} deg dry lighting", ambient * dry, ambient)
        check(f"SQ1 rain at {degrees:g} deg cloud lighting", ambient * wet, h.RAIN_AMBIENT)

    # 4b. Low-sun shadow fixtures (0.5.4-dev.55):
    #     - Dials at zero (vhVanillaShadowsOn == 0) with stock intensity 0 + completed cascades cast shadows.
    #     - Poisoned maps with missing completion (vhLowSunFloor == -1 or standalone live_cascades == 0) stay sunlit.
    #     - Below 1.72 deg with Small Shadows on, vhLowSunHorizon mixes horizon R/G by vhVanillaCov.
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), far_depth=0.0, live_cascades=1,
        on=0, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80, direct=0.0)
    check("SQ1 dials-at-zero low-sun forced pass darkens to 0.600", b, 0.600)
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), far_depth=0.0, live_cascades=0,
        on=0, steady=0, shadow_intensity=0.5, seam_shadow=0.0, low_sun_floor=-1.0, direct=0.0)
    check("SQ1 dials-at-zero missing completion (-1 sentinel) suppresses poisoned map", b, 1.000)
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), far_depth=0.0, live_cascades=0,
        on=0, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80, direct=0.0)
    check("SQ1 standalone shader guard rejects poisoned map when live_cascades == 0", b, 1.000)
    b, _, _ = eval_real(
        sq2_prog, (0., 0., 0.), shadow_range_far=300.0, shadow_range_near=33.0,
        far_depth=1.0, near_depth=0.0, live_cascades=2,
        on=0, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80, direct=0.0, with_near=True)
    check("SQ2 dials-at-zero low-sun forced near cascade darkens to 0.600", b, 0.600)
    b, _, _ = eval_real(
        sq2_prog, (50., 0., 0.), shadow_range_far=300.0, shadow_range_near=33.0,
        far_depth=0.0, near_depth=1.0, live_cascades=2,
        on=0, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.45, direct=0.0, with_near=True)
    check("SQ2 dials-at-zero low-sun 0.45 far cascade darkens to 0.775", b, 0.775)
    b, _, _ = eval_real(
        sq2_prog, (50., 0., 0.), shadow_range_far=300.0, shadow_range_near=33.0,
        far_depth=0.0, near_depth=1.0, live_cascades=1,
        on=0, steady=0, shadow_intensity=0.5, seam_shadow=0.0, low_sun_floor=-1.0, direct=0.0, with_near=True)
    check("SQ2 dials-at-zero missing near completion (-1 sentinel) suppresses poisoned far map", b, 1.000)
    # Off-mode parity (low_sun_floor == 0.0): stock intensity 0.218 at 5 deg yields 1 - 0.218 * 0.5 = 0.891.
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), far_depth=0.0, live_cascades=1,
        on=1, steady=0, shadow_intensity=0.218, seam_shadow=0.218, low_sun_floor=0.0, direct=0.0)
    check("SQ1 low-sun off preserves exact vanilla 5 deg contrast", b, 0.891)
    # Horizon mix below 1.72 deg (sunY = sin(1 deg) = 0.01745) with Small Shadows on:
    # Covered pixel (cov == 1) reads far ceiling (R), ignoring near coarse full ceiling (G).
    low_sun_1deg = (0.9998477, 0.0174524, 0.0)
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), cast_reach=127.0, far_depth=1.0, live_cascades=1,
        on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=low_sun_1deg, direct=0.40, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=140.0, horizon_full_ceil=80.0)
    check("SQ1 <1.72 deg horizon mix uses R (far) ceiling inside vanilla coverage", b, 0.600)
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), cast_reach=127.0, far_depth=1.0, live_cascades=1,
        on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=low_sun_1deg, direct=0.40, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=140.0)
    check("SQ1 <1.72 deg horizon mix skips near coarse G ceiling inside vanilla coverage", b, 1.000)
    # Above 1.72 deg (sunY = 0.05 >= 0.03) or Small Shadows == 0: explicit gate keeps 12-step ladder (flat_data=90 -> lit).
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), cast_reach=127.0, far_depth=1.0, live_cascades=1,
        on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=(0.9987492, 0.05, 0.0), direct=0.40, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=140.0, horizon_full_ceil=140.0)
    check("SQ1 >=1.72 deg stays on caster-aware ladder even if vhLowSunHorizon == 1", b, 1.000)
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), cast_reach=127.0, far_depth=1.0, live_cascades=1,
        on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=low_sun_1deg, direct=0.40, small=0.0, map3d=0,
        horizon_ready=1, horizon_ceil=140.0, horizon_full_ceil=140.0)
    check("SQ1 SmallShadows == 0 stays on caster-aware ladder below 1.72 deg", b, 1.000)
    # Missing horizon texture (horizon_ready=0) with low_sun_horizon=1 keeps vhCheckGame active on the 12-step ladder:
    # A coarse wall (height 160) inside cast_reach=1000 is suppressed by vhCheckGame when cov==1,
    # while the same wall with cast_reach=0 darkens (control).
    b_no_hor_ctrl, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), shadow_range_far=500.0, cast_reach=0.0, far_depth=1.0, live_cascades=1,
        on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=low_sun_1deg, direct=0.40, small=1.0, map3d=0,
        horizon_ready=0, coarse=160.0)
    check("SQ1 horizon_ready == 0 coarse-wall control darkens", b_no_hor_ctrl, 0.600)
    b_no_hor_cov, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), shadow_range_far=500.0, cast_reach=1000.0, far_depth=1.0, live_cascades=1,
        on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=low_sun_1deg, direct=0.40, small=1.0, map3d=0,
        horizon_ready=0, coarse=160.0)
    check("SQ1 horizon_ready == 0 with low_sun_horizon == 1 keeps caster check", b_no_hor_cov, 1.000)
    # Paired 1.73 deg (map3d=1, sunY=0.0301) vs 1.71 deg (map3d=0, sunY=0.0299) continuity across partial and zero coverage:
    # (a) Partial coverage (shadowRangeFar=200, x=130 -> far_cov == 0.500), lit R (80), shadowed G (140): both give 0.800.
    sun_173 = (0.9995469, 0.0301, 0.0)
    sun_171 = (0.9995529, 0.0299, 0.0)
    b_173_half, cov_173, _ = eval_real(
        sq1_prog, (130., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=sun_173, direct=0.40, small=1.0, map3d=1,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=140.0)
    b_171_half, cov_171, _ = eval_real(
        sq1_prog, (130., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=sun_171, direct=0.40, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=140.0)
    assert 0.45 < cov_173 < 0.55 and 0.45 < cov_171 < 0.55, f"expected ~0.50 cov, got {cov_173}, {cov_171}"
    check("SQ1 1.73 deg partial-cov (0.5) horizon blend matches below-cutoff", b_173_half, 0.800)
    check("SQ1 1.71 deg partial-cov (0.5) horizon mix matches above-cutoff", b_171_half, 0.800)
    # (b) Outer band (x=250 -> far_cov == 0.0, still inside 400m 3D box): both give 0.600 (zero pop at 1.72 deg).
    b_173_out, cov_out_hi, _ = eval_real(
        sq1_prog, (250., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=sun_173, direct=0.40, small=1.0, map3d=1,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=140.0)
    b_171_out, cov_out_lo, _ = eval_real(
        sq1_prog, (250., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=sun_171, direct=0.40, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=140.0)
    assert cov_out_hi < 0.01 and cov_out_lo < 0.01, f"expected 0 cov at x=250, got {cov_out_hi}, {cov_out_lo}"
    check("SQ1 1.73 deg outer-band (cov=0) matches below-cutoff", b_173_out, 0.600)
    check("SQ1 1.71 deg outer-band (cov=0) matches above-cutoff", b_171_out, 0.600)
    # (c) 400-480m 3D fade band (x=440, shadowRangeFar=677 -> far_cov ~= 0.500): vhHorizonBoxFade scales by vhSun3dFade.
    b_173_fade, cov_fade_hi, _ = eval_real(
        sq1_prog, (440., 0., 0.), shadow_range_far=677.0, cast_reach=575.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=sun_173, direct=0.40, small=1.0, map3d=1,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=140.0)
    b_171_fade, cov_fade_lo, _ = eval_real(
        sq1_prog, (440., 0., 0.), shadow_range_far=677.0, cast_reach=575.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=sun_171, direct=0.40, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=140.0)
    assert 0.45 < cov_fade_hi < 0.55 and 0.45 < cov_fade_lo < 0.55, f"expected ~0.50 cov at x=440, got {cov_fade_hi}, {cov_fade_lo}"
    check("SQ1 1.73 deg 400-480m fade band (cov=0.5) matches below-cutoff", b_173_fade, 0.800)
    check("SQ1 1.71 deg 400-480m fade band (cov=0.5) matches above-cutoff", b_171_fade, 0.800)
    # (d) Fine-only caster (R=80, G=80, fine=200, cov=0): no pop at 1.72 deg, then smoothly fades in by 0.8 deg.
    b_173_fine, _, _ = eval_real(
        sq1_prog, (250., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=sun_173, direct=0.40, small=1.0, map3d=1,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=80.0, fine=200.0)
    b_171_fine, _, _ = eval_real(
        sq1_prog, (250., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=sun_171, direct=0.40, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=80.0, fine=200.0)
    b_mid_fine, _, _ = eval_real(
        sq1_prog, (250., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=(0.9997468, 0.0225, 0.0), direct=0.40, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=80.0, fine=200.0)
    b_08_fine, _, _ = eval_real(
        sq1_prog, (250., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=(0.999902, 0.014, 0.0), direct=0.40, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=80.0, fine=200.0)
    check("SQ1 1.73 deg fine-only caster stays continuous", b_173_fine, 1.000)
    check("SQ1 1.71 deg fine-only caster has no pop at 1.72 deg", b_171_fine, 1.000)
    check("SQ1 1.29 deg (sunY=0.0225) fine-only caster hits 0.800 midpoint", b_mid_fine, 0.800)
    check("SQ1 0.8 deg fine-only caster smoothly reaches full strength", b_08_fine, 0.600)

    # 4c. Low-sun emergence below the horizon (0.5.4-dev.56). The sun's centre sits 1 deg under the horizon:
    #     the floor follows the -2.25..+1.5 deg emergence ramp, the game's own pass (cast from the swapped
    #     1.5 deg calendar sun) darkens by 0.5 * floor, and hill shadows march along the clamped vhSunPos.
    def emergence(sun_y):
        lo, hi = -math.sin(math.radians(2.25)), math.sin(math.radians(1.5))
        t = min(1.0, max(0.0, (sun_y - lo) / (hi - lo)))
        return t * t * (3.0 - 2.0 * t)

    raw_m1_y = math.sin(math.radians(-1.0))
    raw_m1 = (math.sqrt(1.0 - raw_m1_y * raw_m1_y), raw_m1_y, 0.0)
    clamp_y = math.sin(math.radians(1.5))
    clamp_sun = (math.sqrt(1.0 - clamp_y * clamp_y), clamp_y, 0.0)
    floor_m1 = 0.80 * emergence(raw_m1_y)
    b, _, _ = eval_real(
        sq1_prog, (0., 0., 0.), far_depth=0.0, live_cascades=1,
        on=0, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=floor_m1, direct=0.0)
    check("SQ1 -1 deg forced pass darkens at the emergence floor", b, 1.0 - 0.5 * floor_m1)
    b, _, _ = eval_real(
        sq1_prog, (250., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=floor_m1,
        low_sun_horizon=1, sun_pos=raw_m1, direct=0.5 * floor_m1, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=140.0)
    check("SQ1 -1 deg raw vhSunPos (dev.54 binding) casts no hill shadow", b, 1.000)
    b, _, _ = eval_real(
        sq1_prog, (250., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=floor_m1,
        low_sun_horizon=1, sun_pos=clamp_sun, direct=0.5 * floor_m1, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=140.0)
    check("SQ1 -1 deg clamped vhSunPos casts the horizon hill shadow at the seam strength", b, 1.0 - 0.5 * floor_m1)
    # Fine-only caster under the clamped sun keeps 1 - smoothstep(0.015, 0.03, sin 1.5 deg) of its share,
    # the value it then fades from to zero at 1.72 deg (the fixtures above).
    t = (clamp_y - 0.015) / 0.015
    fine_keep = 1.0 - t * t * (3.0 - 2.0 * t)
    b, _, _ = eval_real(
        sq1_prog, (250., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
        live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
        low_sun_horizon=1, sun_pos=clamp_sun, direct=0.40, small=1.0, map3d=0,
        horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=80.0, fine=200.0)
    check("SQ1 clamped 1.5 deg fine-only caster keeps its continuous share", b, 1.0 - 0.40 * fine_keep)

    # Paired missing-horizon (horizon_ready=0) 1.71 deg vs 1.73 deg continuity with lit 3D sample (cov=0, direct=0.40):
    # Fine-only and coarse inner casters must not pop from 0.600 to 1.000 at 1.72 deg when low_sun_horizon == 1.
    for label, pos, coarse_h, fine_h in (
        ("fine-only", (250., 0., 0.), None, 200.0),
        ("coarse-inner", (0., 0., 0.), 110.0, None),
    ):
        b_171_nh, _, _ = eval_real(
            sq1_prog, pos, shadow_range_far=200.0, cast_reach=0.0, lod_depth=1.0, far_depth=1.0,
            live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
            low_sun_horizon=1, sun_pos=sun_171, direct=0.40, small=1.0, map3d=0,
            horizon_ready=0, coarse=coarse_h, fine=fine_h)
        b_173_nh, _, _ = eval_real(
            sq1_prog, pos, shadow_range_far=200.0, cast_reach=0.0, lod_depth=1.0, far_depth=1.0,
            live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
            low_sun_horizon=1, sun_pos=sun_173, direct=0.40, small=1.0, map3d=1,
            horizon_ready=0, coarse=coarse_h, fine=fine_h)
        check(f"SQ1 horizon_ready == 0 1.71 deg {label} shades at 0.600", b_171_nh, 0.600)
        check(f"SQ1 horizon_ready == 0 1.73 deg {label} stays continuous (no 0.60->1.00 pop)", b_173_nh, 0.600)
        b_173_nh_off, _, _ = eval_real(
            sq1_prog, pos, shadow_range_far=200.0, cast_reach=0.0, lod_depth=1.0, far_depth=1.0,
            live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.0,
            low_sun_horizon=0, sun_pos=sun_173, direct=0.40, small=1.0, map3d=1,
            horizon_ready=0, coarse=coarse_h, fine=fine_h)
        check(f"SQ1 horizon_ready == 0 off 1.73 deg {label} keeps dev.54 lit 3D drop", b_173_nh_off, 1.000)

    # Paired missing-horizon (horizon_ready=0) 1.71 deg vs 1.73 deg vs midpoint (sunY=0.055) continuity
    # inside live vanilla shadow coverage (full cov=1.0 and partial cov=0.5) with casters inside vanilla's reach:
    # the retained coarse fallback keeps the caster check so covered walls do not pop from 1.000/0.800 to 0.600 at 1.72 deg,
    # and blends smoothly into the existing 3D-era coarse result across 0.03..0.08.
    sun_mid_3d = (math.sqrt(1.0 - 0.055 * 0.055), 0.055, 0.0)
    for label, pos, s_far, c_reach, coarse_h, cov_lo, cov_hi, exp_edge, exp_mid, exp_off in (
        ("full-cov wall (160m)", (0., 0., 0.), 500.0, 1000.0, 160.0, 0.99, 1.01, 1.000, 0.800, 0.600),
        ("partial-cov wall (160m)", (130., 0., 0.), 200.0, 1000.0, 160.0, 0.45, 0.55, 0.800, 0.700, 0.600),
        ("full-cov inner wall (110m)", (0., 0., 0.), 500.0, 400.0, 110.0, 0.99, 1.01, 1.000, 1.000, 1.000),
        ("partial-cov inner wall (110m)", (130., 0., 0.), 200.0, 400.0, 110.0, 0.45, 0.55, 0.800, 0.900, 1.000),
    ):
        b_171_cov, cov_171_c, _ = eval_real(
            sq1_prog, pos, shadow_range_far=s_far, cast_reach=c_reach, lod_depth=1.0, far_depth=1.0,
            live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
            low_sun_horizon=1, sun_pos=sun_171, direct=0.40, small=1.0, map3d=0,
            horizon_ready=0, coarse=coarse_h)
        b_173_cov, cov_173_c, _ = eval_real(
            sq1_prog, pos, shadow_range_far=s_far, cast_reach=c_reach, lod_depth=1.0, far_depth=1.0,
            live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
            low_sun_horizon=1, sun_pos=sun_173, direct=0.40, small=1.0, map3d=1,
            horizon_ready=0, coarse=coarse_h)
        b_mid_cov, _, _ = eval_real(
            sq1_prog, pos, shadow_range_far=s_far, cast_reach=c_reach, lod_depth=1.0, far_depth=1.0,
            live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.80,
            low_sun_horizon=1, sun_pos=sun_mid_3d, direct=0.40, small=1.0, map3d=1,
            horizon_ready=0, coarse=coarse_h)
        b_off_cov, _, _ = eval_real(
            sq1_prog, pos, shadow_range_far=s_far, cast_reach=c_reach, lod_depth=1.0, far_depth=1.0,
            live_cascades=1, on=1, steady=0, shadow_intensity=0.0, seam_shadow=0.0, low_sun_floor=0.0,
            low_sun_horizon=0, sun_pos=sun_173, direct=0.40, small=1.0, map3d=1,
            horizon_ready=0, coarse=coarse_h)
        assert cov_lo <= cov_171_c <= cov_hi and cov_lo <= cov_173_c <= cov_hi, \
            f"{label}: expected cov in [{cov_lo}, {cov_hi}], got {cov_171_c}, {cov_173_c}"
        check(f"SQ1 horizon_ready == 0 1.71 deg {label} respects caster check", b_171_cov, exp_edge)
        check(f"SQ1 horizon_ready == 0 1.73 deg {label} stays continuous across 1.72 deg", b_173_cov, exp_edge)
        check(f"SQ1 horizon_ready == 0 midpoint (0.055) {label} blends cleanly into 3D-era coarse", b_mid_cov, exp_mid)
        check(f"SQ1 horizon_ready == 0 off 1.73 deg {label} keeps dev.54 3D-era coarse", b_off_cov, exp_off)

    # Paired lead-in brightness fixtures (-2.60 deg -> -2.45 deg -> -2.24 deg) with 0.30 live stock pass (moonlight):
    # Stock cascade darkness stays 0.850 across all three, while hill shadow stays unlit (1.000) across -2.54 deg
    # (lead-in crossing 0.003) and barely starts at -2.24 deg instead of snapping by 15 percentage points.
    def lead_in_sun(deg):
        y = math.sin(math.radians(deg))
        t = min(1.0, max(0.0, (y - (-math.sin(math.radians(3.0)))) / (-math.sin(math.radians(2.25)) - (-math.sin(math.radians(3.0))))))
        w = t * t * (3.0 - 2.0 * t)
        sy = y + (clamp_y - y) * w
        return (math.sqrt(1.0 - sy * sy), sy, 0.0), emergence(y)

    for deg in (-2.60, -2.45, -2.24):
        s_sun, em = lead_in_sun(deg)
        # Stock cascade receiver at origin (far_depth=0): stock cascade stays 1 - 0.5 * 0.30 = 0.850.
        b_cas, _, _ = eval_real(
            sq1_prog, (0., 0., 0.), far_depth=0.0, live_cascades=1,
            on=0, steady=0, shadow_intensity=0.30, seam_shadow=0.30, low_sun_floor=0.0, direct=0.0)
        check(f"SQ1 {deg:.2f} deg live stock 0.30 cascade stays 0.850", b_cas, 0.850)
        # Hill receiver outside coverage (cov=0) under shadowed horizon: direct uses faded stock (0.5 * 0.30 * em).
        b_hill, _, _ = eval_real(
            sq1_prog, (250., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0, far_depth=1.0,
            live_cascades=1, on=1, steady=0, shadow_intensity=0.30, seam_shadow=0.30, low_sun_floor=0.0,
            low_sun_horizon=1, sun_pos=s_sun, direct=0.5 * 0.30 * em, small=1.0, map3d=0,
            horizon_ready=1, horizon_ceil=80.0, horizon_full_ceil=140.0)
        check(f"SQ1 {deg:.2f} deg live stock 0.30 hill stays smooth across -2.54/-2.25", b_hill, 1.0 - 0.5 * 0.30 * em)

    # 4. Functional pixel fixtures exercising vhGroundFlash (cave sky gate, hue-preserving albedo cap,
    #    live vhCameraY facing on cloud-only flashes, and bolt hill occlusion via textureLod).
    flash_vert = """#version 330 core
uniform vec3 cornerA;
uniform vec3 cornerB;
uniform vec3 cornerC;
uniform float testSkyLight;
out vec3 vhWorldPos;
out float vhSkyLight;
void main() {
    vec2 c = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
    vhWorldPos = cornerA + (cornerB - cornerA) * c.x * 0.5 + (cornerC - cornerA) * c.y * 0.5;
    vhSkyLight = testSkyLight;
}
"""
    flash_frag = (
        "#version 330 core\n#define SHADOWQUALITY 2\n"
        + FRAG_HELPERS
        + """
uniform vec3 testLit;
layout(location = 0) out vec4 outColor;
void main() {
    vec3 glow = vhGroundFlashCount > 0 ? vhGroundFlash(testLit) : vec3(0.0);
    outColor = vec4(glow, 1.0);
}
"""
    )
    flash_prog = gl.program(flash_vert, flash_frag)

    def eval_flash(
        sky,
        lit=(0.02, 0.02, 0.02),
        per_light=30.0,
        sky_floor=3.0 / 255.0,
        sky_open=203.0 / 255.0,
        camera_y=100.0,
        flash_pos=(0.0, 100.0, 400.0, 1.0),
        source=(200.0, 0.0),
        shadows=0,
        hill_y=0.0,
        corners=((-2.0, -10.0, 100.0), (2.0, -10.0, 100.0), (-2.0, -10.0, 96.0)),
    ):
        gl.fn("UseProgram", None, C.c_uint)(flash_prog)
        for k, v in {
            "cornerA": corners[0],
            "cornerB": corners[1],
            "cornerC": corners[2],
            "testSkyLight": sky,
            "testLit": lit,
            "vhCameraY": camera_y,
            "vhGroundFlashColour": (1.0, 1.0, 1.0),
            "vhGroundFlashPerLight": per_light,
            "vhGroundFlashSkyFloor": sky_floor,
            "vhGroundFlashSkyOpen": sky_open,
            "vhGroundFlashes": flash_pos,
            "vhGroundFlashSource": source,
            "vhShadowWrap": (4096.0, 4096.0),
            "vhShadowSpan": 8192.0,
            "vhShadowReach": 4096.0,
        }.items():
            gl.uniform(flash_prog, k, v)
        gl.uniform(flash_prog, "vhGroundFlashCount", 1, integer=True)
        gl.uniform(flash_prog, "vhFlashShadows", shadows, integer=True)
        data = [hill_y / 4096.0] * 256
        out = gl.render_target(flash_prog, 4, 4, [("vhShadowHeights", 64, 1, data)])[2]
        return out[0], out[1], out[2]

    # Base quantized client ramp: level 0 = 3/255, level 1 = 43/255, level 5 = 71/255, open = 203/255.
    r0, g0, b0 = eval_flash(sky=3.0 / 255.0, lit=(0.9, 0.7, 0.4), per_light=30.0)
    check("cave level 0 + bright torch stays strictly dark (R)", r0, 0.0)
    check("cave level 0 + bright torch stays strictly dark (B)", b0, 0.0)

    r_dark, _, _ = eval_flash(sky=3.0 / 255.0, lit=(0.02, 0.02, 0.02), per_light=30.0)
    check("cave level 0 pitch black stays strictly dark", r_dark, 0.0)

    # Open sky unlit night ground: lit * 30 = (0.6, 0.6, 0.6) <= 1.0 -> exact albedo recovery.
    r_open, g_open, b_open = eval_flash(sky=203.0 / 255.0, lit=(0.02, 0.02, 0.02), per_light=30.0)
    assert r_open > 0.5, f"open sky unlit ground should light strongly, got {r_open}"
    check("open sky unlit ground stays neutral", r_open - b_open, 0.0)

    # Cave mouth level 1 with bright torch: capped albedo <= 1.0 and attenuated by (40/200)^2 = 0.04.
    r_l1, g_l1, b_l1 = eval_flash(sky=43.0 / 255.0, lit=(0.9, 0.6, 0.3), per_light=30.0)
    r_open_torch, g_open_torch, b_open_torch = eval_flash(sky=203.0 / 255.0, lit=(0.9, 0.6, 0.3), per_light=30.0)
    check("cave level 1 + torch is 4% of open-sky capped flash", r_l1 / r_open_torch, 0.04)
    check("outdoor torch flash caps peak at white without 24x blowout", r_open_torch / r_open, 1.0 / 0.6)
    check("hue-preserving cap keeps torch R:G ratio", g_open_torch / r_open_torch, 0.6 / 0.9)
    check("hue-preserving cap keeps torch R:B ratio", b_open_torch / r_open_torch, 0.3 / 0.9)

    # Cave mouth level 5: 0.296 truncates to 18/64 -> 71/255; ((71 - 3) / (203 - 3))^2 = 0.1156.
    r_l5, _, _ = eval_flash(sky=71.0 / 255.0, lit=(0.02, 0.02, 0.02), per_light=30.0)
    check("cave level 5 fades to 11.56% of open sky", r_l5 / r_open, (68.0 / 200.0) ** 2)

    # Night snow under blue-tinted ambient (recovered blue > 1.0): capped to <= 1.0 preserving hue.
    r_snow, g_snow, b_snow = eval_flash(sky=203.0 / 255.0, lit=(0.030, 0.034, 0.042), per_light=30.0)
    check("night blue snow caps peak channel cleanly", b_snow / r_open, 1.0 / 0.6)
    check("night blue snow preserves R:B hue ratio", r_snow / b_snow, 0.030 / 0.042)

    # Narrow custom ramp: floor=0.05, open=0.10 -> midpoint 0.075 yields 25%, floor yields 0%.
    r_narrow0, _, _ = eval_flash(sky=0.05, lit=(0.02, 0.02, 0.02), sky_floor=0.05, sky_open=0.10)
    r_narrow_mid, _, _ = eval_flash(sky=0.075, lit=(0.02, 0.02, 0.02), sky_floor=0.05, sky_open=0.10)
    check("narrow custom ramp floor stays zero", r_narrow0, 0.0)
    check("narrow custom ramp midpoint gives 25% without swallowing", r_narrow_mid / r_open, 0.25)

    # Missing/flat ramp (0, 0) fails open cleanly with capped albedo.
    r_flat, _, _ = eval_flash(sky=3.0 / 255.0, lit=(0.9, 0.6, 0.3), sky_floor=0.0, sky_open=0.0)
    check("missing/flat ramp fails open with capped albedo", r_flat, r_open_torch)

    # Cloud-only flash facing depends on vhCameraY (vertical wall facing +Y vs -Y relative to cloud height).
    r_below_cloud, _, _ = eval_flash(sky=203.0 / 255.0, camera_y=100.0, source=(200.0, 0.0))
    r_above_cloud, _, _ = eval_flash(sky=203.0 / 255.0, camera_y=300.0, source=(200.0, 0.0))
    assert r_below_cloud > r_above_cloud * 1.5, (
        f"cloud-only flash facing should reflect live vhCameraY: below={r_below_cloud}, above={r_above_cloud}"
    )

    # Bolt flash hill occlusion still works via textureLod.
    r_bolt_open, _, _ = eval_flash(
        sky=203.0 / 255.0, flash_pos=(0.0, 300.0, 400.0, 1.0), source=(150.0, 1.0), shadows=1, hill_y=0.0)
    r_bolt_hill, _, _ = eval_flash(
        sky=203.0 / 255.0, flash_pos=(0.0, 300.0, 400.0, 1.0), source=(150.0, 1.0), shadows=1, hill_y=400.0)
    assert r_bolt_open > 0.05 and r_bolt_hill < r_bolt_open * 0.2, (
        f"bolt hill shadow should block flash: open={r_bolt_open}, hill={r_bolt_hill}"
    )
    print("all unified vanilla shadow checks passed")
finally:
    gl.close()
