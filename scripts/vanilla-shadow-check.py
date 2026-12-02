"""Compile and exercise VanillaShadowShaderPatcher against real Vintage Story shaders in OpenGL.

Usage: python scripts/vanilla-shadow-check.py --game GAME
"""
import argparse
import ctypes as C
import importlib.util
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


def extract_cs_string(name):
    m = re.search(rf'const string {name} =\s*((?:"(?:[^"\\]|\\.)*"(?:\s*\+\s*)?)+);', patcher_cs, re.S)
    assert m, f"could not extract {name} from VanillaShadowShaderPatcher.cs"
    parts = re.findall(r'"((?:[^"\\]|\\.)*)"', m.group(1))
    return "".join(bytes(p, "utf-8").decode("unicode_escape") for p in parts)


VERTEX_DECLS = extract_cs_string("VertexDecls")
VERTEX_COORDS_ANCHOR = extract_cs_string("VertexCoordsAnchor")
VERTEX_APPLY_ANCHOR = extract_cs_string("VertexApplyLightAnchor")
VERTEX_NO_PT_ANCHOR = extract_cs_string("VertexNoPointLightAnchor")
VERTEX_PT_ANCHOR = extract_cs_string("VertexPointLightAnchor")

FRAG_HELPERS = extract_cs_string("FragmentHelpers")
FRAG_SHADOW_ANCHOR = extract_cs_string("FragmentShadowFnAnchor")
FRAG_NORMAL_ANCHOR = extract_cs_string("FragmentNormalFnAnchor")
FRAG_BLOCK_ANCHOR = extract_cs_string("FragmentBlockBrightAnchor")
FRAG_RET_ANCHOR = extract_cs_string("FragmentNoShadowReturnAnchor")
FRAG_APPLY_NORMAL = extract_cs_string("FragmentApplyNormalAnchor")
FRAG_APPLY_BRIGHT = extract_cs_string("FragmentApplyBrightAnchor")
FRAG_FOG_LINE = extract_cs_string("FragmentApplyFogLine")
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
    body = (
        source[fn_start:fn_end]
        .replace(SHADOW_FAR_TERM, eff_shadow + " * totalFar")
        .replace(SHADOW_NEAR_TERM, eff_shadow + " * totalNear")
    )
    body = body.replace(
        FRAG_BLOCK_ANCHOR,
        "#if SHADOWQUALITY > 1\n\tfloat vhVanillaCov = clamp(shadowCoordsFar.w + shadowCoordsNear.w, 0.0, 1.0);\n"
        "\t#else\n\tfloat vhVanillaCov = clamp(shadowCoordsFar.w, 0.0, 1.0);\n\t#endif\n"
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
    # 1. Compile and link every real patched vanilla world shader in SHADOWQUALITY 2, 0 and SSBO modes,
    # plus our packed 3D LOD shadow map shader (lodshadowmap.vsh/.fsh).
    mod_shaders = repo / "VintageHorizons/assets/dodenslandscapes/shaders"
    gl.program((mod_shaders / "lodshadowmap.vsh").read_text(encoding="utf-8"),
               (mod_shaders / "lodshadowmap.fsh").read_text(encoding="utf-8"))
    compiled = 1
    for name in targets:
        raw_v = expand_includes((game_assets / "shaders" / f"{name}.vsh").read_text(encoding="utf-8"), includes)
        raw_f = expand_includes((game_assets / "shaders" / f"{name}.fsh").read_text(encoding="utf-8"), includes)
        pv = patch_vertex(raw_v)
        pf = patch_fragment(raw_f)
        for sq in (2, 0):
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
        sky=1.0,
        on=1,
        map3d=0,
        wall_range=(34, 37),
        horizon_ready=0,
        horizon_ceil=0.,
        horizon_full_ceil=None,
        lod_depth=None,
        world_pos=(0., -10., 0.),
        steady_weather=0,
        contrast=0.0,
        normal=(0., 1., 0.),
    ):
        if horizon_full_ceil is None:
            horizon_full_ceil = horizon_ceil
        lod_matrix = (
            [0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0.5, 0.5, 0.5, 1.]
            if lod_depth is not None
            else [0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 2.0, 2.0, 0.5, 1.]
        )
        gl.fn("UseProgram", None, C.c_uint)(prog)
        for k, v in {
            "testWorldPos": world_pos,
            "testSkyLight": sky,
            "testVanillaB": vanilla_b,
            "testVanillaCov": vanilla_cov,
            "testNormal": normal,
            "vhCameraY": 100.,
            "vhSunPos": (0.9, 0.3, 0.0),
            "vhDirectShadow": direct,
            "vhShadowContrast": contrast,
            "vhCloudShadowStrength": cloud_strength,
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
            ("vhHorizonShadowMap", 2, 2, [horizon_ceil / 4096., horizon_full_ceil / 4096., 0., 0.] * 4),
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
    check("dual-ch horizon without 3D map uses G", eval_shadow(small=0.0, map3d=0, vanilla_cov=0.0, wall=90., horizon_ready=1, horizon_ceil=80., horizon_full_ceil=140., world_pos=(100., -10., 0.)), 0.5)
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
    print("all unified vanilla shadow checks passed")
finally:
    gl.close()
