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
WATER_DEPTH_ZFAR_ANCHOR = extract_cs_string("WaterDepthZFarDeclAnchor")
WATER_DEPTH_NORM_DECL = extract_cs_string("WaterDepthNormDecl")
WATER_DEPTH_SCALE_EXPR = extract_cs_string("WaterDepthScaleExpr")
WATER_DEPTH_FOAM_ANCHOR = extract_cs_string("ChunkLiquidFoamDiffAnchor")
WATER_DEPTH_FOAM_REPL = extract_cs_string("ChunkLiquidFoamDiffReplacement")
WATER_DEPTH_MURK_ANCHOR = extract_cs_string("UnderwaterMurkReturnAnchor")
WATER_DEPTH_MURK_REPL = extract_cs_string("UnderwaterMurkReturnReplacement")


INJECTED_BASE_MATCH = re.search(r"internal const int InjectedSamplerUnitBase\s*=\s*(\d+);", patcher_cs)
assert INJECTED_BASE_MATCH, "could not extract InjectedSamplerUnitBase from VanillaShadowShaderPatcher.cs"
INJECTED_SAMPLER_UNIT_BASE = int(INJECTED_BASE_MATCH.group(1))
INJECTED_NAMES_MATCH = re.search(r"InjectedSamplerNames\s*=\s*\[(.*?)\];", patcher_cs, re.S)
assert INJECTED_NAMES_MATCH, "could not extract InjectedSamplerNames from VanillaShadowShaderPatcher.cs"
INJECTED_SAMPLER_NAMES = re.findall(r'"([^"]+)"', INJECTED_NAMES_MATCH.group(1))
assert len(INJECTED_SAMPLER_NAMES) >= 6, f"unexpected InjectedSamplerNames: {INJECTED_SAMPLER_NAMES}"

# Every /*by location*/ sampler declared in FragmentHelpers must be listed in InjectedSamplerNames
# so OnAfterCompile seeds its unit at link time even when the engine scanner does not collect it.
HIDDEN_SAMPLERS = re.findall(r"uniform\s+/\*by location\*/\s+\w+\s+(\w+)\s*;", FRAG_HELPERS)
assert HIDDEN_SAMPLERS, "expected at least one /*by location*/ sampler in FragmentHelpers"
for hidden_name in HIDDEN_SAMPLERS:
    assert hidden_name in INJECTED_SAMPLER_NAMES, (
        f"hidden /*by location*/ sampler '{hidden_name}' missing from InjectedSamplerNames"
    )


SAMPLER_GL_TYPES = {
    0x8B5E: "sampler2D",
    0x8B5F: "sampler3D",
    0x8B60: "samplerCube",
    0x8B62: "sampler2DShadow",
    0x8DC1: "sampler2DArray",
    0x8DC4: "sampler2DArrayShadow",
    0x8DCA: "isampler2D",
    0x8DD2: "usampler2D",
}

# Engine sampler unit assignments as written by ShaderProgramBase.Use() and per-shader C# property setters
# (from decompiled Vintage Story 1.22.7). Optional samplers like tex2dOverlay (when overlayOpacity == 0)
# are deliberately omitted so they stay at GL default unit 0, matching real draw state.
ENGINE_BIND_UNITS = {
    "standard": {"tex": 0, "shadowMapFar": 2, "shadowMapNear": 3, "liquidDepth": 4},
    "entityanimated": {"entityTex": 0, "shadowMapFar": 1, "shadowMapNear": 2, "liquidDepth": 3},
    "instanced": {"tex": 0, "shadowMapFar": 1, "shadowMapNear": 2},
    "chunkopaque": {
        "terrainTex": 0, "terrainTexLinear": 1, "shadowMapFar": 2, "shadowMapNear": 3,
        "glow": 4, "sky": 5, "liquidDepth": 6,
    },
    "chunktopsoil": {
        "terrainTex": 0, "terrainTexLinear": 1, "shadowMapFar": 2, "shadowMapNear": 3, "liquidDepth": 4,
    },
    "chunktransparent": {"terrainTex": 0, "shadowMapFar": 1, "shadowMapNear": 2, "liquidDepth": 3},
    "chunkliquid": {"terrainTex": 0, "depthTex": 1, "shadowMapFar": 2, "shadowMapNear": 3, "liquidDepth": 4},
}


def inspect_active_samplers(gl, program):
    """Return list of (name, gl_type_enum, type_label, unit) for every active sampler uniform."""
    u32, i32 = C.c_uint, C.c_int
    get_program = gl.fn("GetProgramiv", None, u32, u32, C.POINTER(i32))
    get_active = gl.fn(
        "GetActiveUniform", None, u32, u32, i32,
        C.POINTER(i32), C.POINTER(i32), C.POINTER(u32), C.c_char_p,
    )
    get_loc = gl.fn("GetUniformLocation", i32, u32, C.c_char_p)
    get_uniform_iv = gl.fn("GetUniformiv", None, u32, i32, C.POINTER(i32))
    count = i32()
    get_program(program, 0x8B86, C.byref(count))  # GL_ACTIVE_UNIFORMS
    samplers = []
    buf = C.create_string_buffer(256)
    length, size, utype = i32(), i32(), u32()
    for idx in range(count.value):
        get_active(program, idx, 256, C.byref(length), C.byref(size), C.byref(utype), buf)
        t = utype.value
        if t not in SAMPLER_GL_TYPES:
            continue
        name = buf.value.decode("ascii")
        loc = get_loc(program, name.encode("ascii"))
        if loc < 0:
            continue
        val = i32()
        get_uniform_iv(program, loc, C.byref(val))
        samplers.append((name, t, SAMPLER_GL_TYPES[t], val.value))
    return samplers


def find_sampler_type_collisions(samplers):
    """Per OpenGL 4.3+ §7.10/§11.1.3.11: distinct GLSL sampler types may never share a texture unit."""
    by_unit = {}
    for name, gl_type, label, unit in samplers:
        by_unit.setdefault(unit, []).append((name, gl_type, label))
    collisions = {}
    for unit, entries in by_unit.items():
        if len({gl_type for _, gl_type, _ in entries}) > 1:
            collisions[unit] = entries
    return collisions


def seed_injected_samplers(gl, program, engine_count):
    """Mirror VanillaShadowShaderPatcher.OnAfterCompile link-time unit seeding."""
    u32, i32 = C.c_uint, C.c_int
    use_prog = gl.fn("UseProgram", None, u32)
    get_loc = gl.fn("GetUniformLocation", i32, u32, C.c_char_p)
    uniform1i = gl.fn("Uniform1i", None, i32, i32)
    next_unit = max(INJECTED_SAMPLER_UNIT_BASE, engine_count)
    use_prog(program)
    for offset, name in enumerate(INJECTED_SAMPLER_NAMES):
        loc = get_loc(program, name.encode("ascii"))
        if loc >= 0:
            uniform1i(loc, next_unit + offset)


def apply_engine_binds(gl, program, pass_name, shadow_quality):
    """Mirror ShaderProgramBase.Use() + draw-time BindTexture2D unit writes for an unhooked program."""
    u32, i32 = C.c_uint, C.c_int
    use_prog = gl.fn("UseProgram", None, u32)
    get_loc = gl.fn("GetUniformLocation", i32, u32, C.c_char_p)
    uniform1i = gl.fn("Uniform1i", None, i32, i32)
    use_prog(program)
    for name, unit in ENGINE_BIND_UNITS[pass_name].items():
        if shadow_quality == 0 and name in ("shadowMapFar", "shadowMapNear"):
            continue
        if shadow_quality == 1 and name == "shadowMapNear":
            continue
        loc = get_loc(program, name.encode("ascii"))
        if loc >= 0:
            uniform1i(loc, unit)


def check_program_validation_advisory(gl, program, label):
    u32, i32 = C.c_uint, C.c_int
    gl.fn("ValidateProgram", None, u32)(program)
    ok = i32()
    gl.fn("GetProgramiv", None, u32, u32, C.POINTER(i32))(program, 0x8B83, C.byref(ok))  # GL_VALIDATE_STATUS
    if not ok.value:
        log_len = i32()
        gl.fn("GetProgramiv", None, u32, u32, C.POINTER(i32))(program, 0x8B84, C.byref(log_len))
        buf = C.create_string_buffer(max(1, log_len.value))
        if log_len.value > 0:
            gl.fn("GetProgramInfoLog", None, u32, i32, C.POINTER(i32), C.c_char_p)(
                program, log_len.value, None, buf)
        print(f"  [advisory] glValidateProgram({label}) = 0: {buf.value.decode('utf-8', 'replace').strip()}")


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


def patch_water_depth_scale(source):
    if WATER_DEPTH_NORM_DECL in source:
        return source, False, False
    assert source.count(WATER_DEPTH_ZFAR_ANCHOR) == 1, "expected unique zFar declaration"
    foam_count = source.count(WATER_DEPTH_FOAM_ANCHOR)
    murk_count = source.count(WATER_DEPTH_MURK_ANCHOR)
    assert foam_count <= 1 and murk_count <= 1, f"duplicate water depth anchors: foam={foam_count}, murk={murk_count}"
    s = source
    patched_foam = False
    patched_murk = False
    if foam_count == 1:
        s = s.replace(WATER_DEPTH_FOAM_ANCHOR, WATER_DEPTH_FOAM_REPL, 1)
        patched_foam = True
    if murk_count == 1:
        s = s.replace(WATER_DEPTH_MURK_ANCHOR, WATER_DEPTH_MURK_REPL, 1)
        patched_murk = True
    if patched_foam or patched_murk:
        s = s.replace(WATER_DEPTH_ZFAR_ANCHOR, WATER_DEPTH_ZFAR_ANCHOR + "\n" + WATER_DEPTH_NORM_DECL, 1)
    return s, patched_foam, patched_murk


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


def engine_prefix(shadow_quality, use_ssbo=0, oit=0, foam_effect=1):
    return (
        f"#define FXAA 1\n#define SSAOLEVEL 1\n#define NORMALVIEW 0\n#define BLOOM 1\n"
        f"#define GODRAYS 1\n#define FOAMEFFECT {foam_effect}\n#define SHINYEFFECT 1\n"
        f"#define SHADOWQUALITY {shadow_quality}\n#define DYNLIGHTS 8\n#define USEOIT {oit}\n"
        f"#define USESSBO {use_ssbo}\n#define WAVINGSTUFF 1\n#define MINBRIGHT 0.0\n"
        f"#define MAXANIMATEDELEMENTS 46\n"
    )


def check_lod_shadow_depth(gl, program):
    """Draw production packed casters into a depth-only target at two low sun angles."""
    size = 65
    framebuffer, texture_2d = 0x8D40, 0x0DE1
    storage_buffer, element_buffer = 0x90D2, 0x8893
    depth_test, depth_bit = 0x0B71, 0x0100
    depth_component, float_type = 0x1902, 0x1406
    u32, i32, f32 = C.c_uint, C.c_int, C.c_float
    depth = gl.texture(size, size, internal_format=0x81A6)  # DEPTH_COMPONENT24
    fbo, vao = gl.make("Framebuffers"), gl.make("VertexArrays")
    ssbo, ebo = gl.make("Buffers"), gl.make("Buffers")
    bind_fbo = gl.fn("BindFramebuffer", None, u32, u32)
    bind_vao = gl.fn("BindVertexArray", None, u32)
    bind_buffer = gl.fn("BindBuffer", None, u32, u32)
    buffer_data = gl.fn("BufferData", None, u32, C.c_ssize_t, C.c_void_p, u32)
    bind_fbo(framebuffer, fbo)
    gl.fn("FramebufferTexture2D", None, u32, u32, u32, u32, i32)(
        framebuffer, 0x8D00, texture_2d, depth, 0)
    gl.fn("DrawBuffer", None, u32)(0)
    gl.fn("ReadBuffer", None, u32)(0)
    assert gl.fn("CheckFramebufferStatus", u32, u32)(framebuffer) == 0x8CD5, "LOD depth FBO incomplete"
    bind_vao(vao)
    bind_buffer(element_buffer, ebo)
    indices = (u32 * 6)(0, 1, 2, 0, 2, 3)
    buffer_data(element_buffer, C.sizeof(indices), indices, 0x88E4)
    bind_buffer(storage_buffer, ssbo)
    gl.fn("BindBufferBase", None, u32, u32, u32)(storage_buffer, 0, ssbo)

    attrib = gl.fn("VertexAttrib4f", None, u32, f32, f32, f32, f32)
    attrib(2, -4., -4., -4., 0.)  # vhRecordOrigin
    attrib(3, 0., 0., 1., 0.)    # vhRecordNoise.z: one block per column
    gl.fn("UseProgram", None, u32)(program)
    gl.fn("Enable", None, u32)(depth_test)
    gl.fn("Viewport", None, i32, i32, i32, i32)(0, 0, size, size)
    gl.fn("ClearDepth", None, C.c_double)(1.)
    draw = gl.fn("DrawElements", None, u32, i32, u32, C.c_void_p)
    read = gl.fn("ReadPixels", None, i32, i32, i32, i32, u32, u32, C.c_void_p)
    clear = gl.fn("Clear", None, u32)
    pixels = (f32 * (size * size))()

    def packed(face, *, x=(2, 6), y=(2, 6), z=(2, 6), textured=True, payload=7, profile=0):
        geometry = x[0] | x[1] << 7 | z[0] << 14 | z[1] << 21 | face << 28 | int(textured) << 31
        heights = int(y[0] * 4) | (int(y[1] * 4) ^ profile) << 16
        return (u32 * 3)(geometry, heights, payload)

    def render(record):
        buffer_data(storage_buffer, C.sizeof(record), record, 0x88E8)
        clear(depth_bit)
        draw(4, 6, 0x1405, None)
        read(0, 0, size, size, depth_component, float_type, pixels)
        assert gl.fn("GetError", u32)() == 0, "OpenGL error drawing packed LOD depth"
        return sum(value < 1.0 for value in pixels)

    canopy = 0x1000 | 7
    excluded = {
        "twig card": packed(6, x=(2, 100), z=(2, 2)),
        "twig tag with canopy flag and footprint": packed(6, x=(2, 100), payload=canopy),
        "reed or crossed grass": packed(6),
        "flower": packed(7),
        "X-edge vine with canopy flag": packed(6, x=(4, 4), payload=canopy),
        "Z-edge vine with canopy flag": packed(7, z=(4, 4), payload=canopy),
        "zero-footprint marker": packed(6, x=(4, 4), z=(4, 4), payload=canopy),
        "untextured RGB with bit 12": packed(7, textured=False, payload=0x125678),
        "sun-backfacing wall": packed(2, x=(4, 4), payload=canopy),
        "bottom": packed(0, y=(4, 4)),
    }

    for degrees in (2, 8):
        sine, cosine = math.sin(math.radians(degrees)), math.cos(math.radians(degrees))
        # Light-space right is -Z, up is (-sin, cos, 0), and depth is -sun.
        # Sample XY at the production density of two texels per block.
        scale = 4. / size
        gl.uniform(program, "vhSunDir", (cosine, sine, 0.))
        gl.uniform(program, "vhLightMatrix", [
            0., -sine * scale, -cosine / 8., 0.,
            0., cosine * scale, -sine / 8., 0.,
            -scale, 0., 0., 0.,
            0., 0., 0., 1.,
        ])
        center = (size // 2) * (size + 1)
        for face, x in ((6, 1.), (7, -1.)):
            coverage = render(packed(face, payload=canopy))
            assert coverage >= 49, f"{degrees} deg face {face}: expected standing coverage, got {coverage} pixels"
            # Two pixels left of center is z=1. The two diagonals cross that ray at opposite X.
            expected = 0.5 - x / (16. * cosine)
            assert abs(pixels[center - 2] - expected) < 2e-5, f"{degrees} deg face {face}: wrong diagonal depth"
        for label, quad in excluded.items():
            assert render(quad) == 0, f"{degrees} deg {label}: depth should stay clear"

        cap = render(packed(6, y=(4, 4)))
        assert 0 < cap < 32 and abs(pixels[center] - 0.5) < 2e-5, f"{degrees} deg: flat canopy cap"
        assert render(packed(1, y=(4, 4))) == cap, f"{degrees} deg: solid top matches flat cap coverage"
        wall = render(packed(3, x=(4, 4), payload=canopy))
        assert wall >= 49 and abs(pixels[center] - 0.5) < 2e-5, f"{degrees} deg: sun-facing wall"
        subblock = render(packed(3, x=(65, 4)))  # Profile 1: right face inset by 5/16.
        expected = 0.5 + (5. / 16.) / (16. * cosine)
        assert 0 < subblock <= wall and abs(pixels[center] - expected) < 2e-5, (
            f"{degrees} deg inset wall: coverage {subblock}/{wall}, depth {pixels[center]:.6f} vs {expected:.6f}"
        )
        print(f"LOD shadow depth at {degrees} deg: {len(excluded) + 6} fixtures passed")

    gl.fn("Disable", None, u32)(depth_test)
    bind_fbo(framebuffer, 0)
    bind_vao(0)
    for kind, objects in (("Buffers", (ssbo, ebo)), ("Framebuffers", (fbo,)),
                          ("VertexArrays", (vao,)), ("Textures", (depth,))):
        gl.fn("Delete" + kind, None, i32, C.POINTER(u32))(len(objects), (u32 * len(objects))(*objects))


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
    lod_depth_program = gl.program(
        expand_includes((mod_shaders / "lodshadowmap.vsh").read_text(encoding="ascii"), mod_includes),
        (mod_shaders / "lodshadowmap.fsh").read_text(encoding="ascii"))
    check_lod_shadow_depth(gl, lod_depth_program)
    # Real engine OIT modes (decompiled 1.22.7 ShaderRegistry / ShaderProgramBase: Oit defaults true;
    # entityanimated registers both Oit=false and Oit=true; chunkopaque/chunktopsoil use Oit=false).
    target_oits = {
        "chunkopaque": (0,),
        "chunktopsoil": (0,),
        "chunktransparent": (1,),
        "chunkliquid": (1,),
        "entityanimated": (0, 1),
        "instanced": (1,),
        "standard": (1,),
    }
    compiled = 0
    sampler_checked = 0
    self_check_proved = False
    for name in targets:
        raw_v = expand_includes((game_assets / "shaders" / f"{name}.vsh").read_text(encoding="utf-8"), includes)
        raw_f = expand_includes((game_assets / "shaders" / f"{name}.fsh").read_text(encoding="utf-8"), includes)
        pv = patch_vertex(raw_v)
        pf = patch_fragment(raw_f)
        pf, patched_foam, patched_murk = patch_water_depth_scale(pf)
        assert patched_foam == (name == "chunkliquid"), f"{name}: unexpected foam patch={patched_foam}"
        assert patched_murk == (name != "instanced"), f"{name}: unexpected murk patch={patched_murk}"
        for oit in target_oits[name]:
            for sq in (2, 1, 0):
                pref = engine_prefix(sq, use_ssbo=0, oit=oit)
                p_id = gl.program(with_prefix(pv, pref), with_prefix(pf, pref))
                compiled += 1
                if name == "chunkliquid" and sq == 2:
                    pref_nofoam = engine_prefix(sq, use_ssbo=0, oit=oit, foam_effect=0)
                    gl.program(with_prefix(pv, pref_nofoam), with_prefix(pf, pref_nofoam))
                    compiled += 1

                # Self-proving negative control (dev.65 bug): without link-time seeding, evicted standard
                # leaves sampler2DArray/sampler2DShadow on unit 0 alongside tex (sampler2D).
                if name == "standard" and sq == 2 and oit == 1 and not self_check_proved:
                    apply_engine_binds(gl, p_id, name, sq)
                    unseeded_collisions = find_sampler_type_collisions(inspect_active_samplers(gl, p_id))
                    assert 0 in unseeded_collisions, (
                        f"negative control failed: expected unit-0 sampler type collision on unseeded standard, "
                        f"got {unseeded_collisions}"
                    )
                    types_on_0 = {label for _, _, label in unseeded_collisions[0]}
                    assert "sampler2D" in types_on_0 and "sampler2DArray" in types_on_0, (
                        f"negative control expected sampler2D + sampler2DArray on unit 0, got {types_on_0}"
                    )
                    self_check_proved = True

                # Seed injected sampler units at link time (Fix A), then simulate an unhooked engine Use()+draw
                # (vhVanillaShadowsOn remains 0) and assert zero mixed GLSL sampler types on any unit.
                seed_injected_samplers(gl, p_id, len(ENGINE_BIND_UNITS[name]))
                apply_engine_binds(gl, p_id, name, sq)
                samplers = inspect_active_samplers(gl, p_id)
                collisions = find_sampler_type_collisions(samplers)
                assert not collisions, (
                    f"{name} (sq={sq}, oit={oit}) has mixed GLSL sampler types sharing a unit: {collisions}"
                )
                check_program_validation_advisory(gl, p_id, f"{name}[sq={sq},oit={oit}]")
                sampler_checked += 1

                # Simulate same-key second link (e.g. SurvivalCoreSystem / ModSystemFpHands evicting
                # ShaderPrograms.Standard): first program keeps vhVanillaShadowsOn == 0 and stays clean.
                if name == "standard" and sq == 2 and oit == 1:
                    p_second = gl.program(with_prefix(pv, pref), with_prefix(pf, pref))
                    seed_injected_samplers(gl, p_second, len(ENGINE_BIND_UNITS[name]))
                    on_val = C.c_int(-1)
                    on_loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(
                        p_id, b"vhVanillaShadowsOn")
                    assert on_loc >= 0
                    gl.fn("GetUniformiv", None, C.c_uint, C.c_int, C.POINTER(C.c_int))(
                        p_id, on_loc, C.byref(on_val))
                    assert on_val.value == 0, f"evicted standard vhVanillaShadowsOn should stay 0, got {on_val.value}"
                    evicted_collisions = find_sampler_type_collisions(inspect_active_samplers(gl, p_id))
                    assert not evicted_collisions, f"evicted standard collided after second link: {evicted_collisions}"

        if name == "chunkopaque":
            pref = engine_prefix(2, use_ssbo=1, oit=0)
            p_ssbo = gl.program(with_prefix(pv, pref, version="430 core"), with_prefix(pf, pref))
            compiled += 1
            seed_injected_samplers(gl, p_ssbo, len(ENGINE_BIND_UNITS[name]))
            apply_engine_binds(gl, p_ssbo, name, 2)
            ssbo_collisions = find_sampler_type_collisions(inspect_active_samplers(gl, p_ssbo))
            assert not ssbo_collisions, f"chunkopaque[ssbo] sampler collision: {ssbo_collisions}"
            sampler_checked += 1

    assert self_check_proved, "unseeded standard negative control did not run"

    # Murk-only particle shaders: must compile cleanly with vhWaterDepthNorm active and ZERO shadow samplers.
    for pname in ("particlescube", "particlesquad"):
        raw_v = expand_includes((game_assets / "shaders" / f"{pname}.vsh").read_text(encoding="utf-8"), includes)
        raw_f = expand_includes((game_assets / "shaders" / f"{pname}.fsh").read_text(encoding="utf-8"), includes)
        pf, p_foam, p_murk = patch_water_depth_scale(raw_f)
        assert not p_foam and p_murk, f"{pname}: expected murk-only patch, got foam={p_foam}, murk={p_murk}"
        assert "vhVanillaShadowsOn" not in pf, f"{pname} must not receive shadow injection"
        p_oit = 1 if pname == "particlesquad" else 0
        for sq in (2, 0):
            pref = engine_prefix(sq, use_ssbo=0, oit=p_oit)
            p_id = gl.program(with_prefix(raw_v, pref), with_prefix(pf, pref))
            compiled += 1
            norm_loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(p_id, b"vhWaterDepthNorm")
            assert norm_loc >= 0, f"{pname} [sq={sq}] missing active vhWaterDepthNorm uniform"
            for inj in INJECTED_SAMPLER_NAMES:
                inj_loc = gl.fn("GetUniformLocation", C.c_int, C.c_uint, C.c_char_p)(p_id, inj.encode("ascii"))
                assert inj_loc < 0, f"{pname} [sq={sq}] unexpectedly contains shadow sampler {inj}"

    print(
        f"compiled and linked {compiled} patched vanilla world + particle shader variants ({sampler_checked} sampler-unit "
        f"checks passed, unseeded negative control proved) and the LOD depth pair on {game.name}"
    )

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

    def check(label, got, expected, tol=2e-3):
        print(f"{label:<52} got {got:.3f}  expected {expected:.3f}")
        assert abs(got - expected) < tol, f"{label}: got {got}, expected {expected}"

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
        low_sun_3d=0,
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
            "vhLowSun3d": low_sun_3d,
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
    # At 2.5 deg the legacy map has begun its elevation fade. An emerging shadow sun
    # uses the whole 3D sample, with darkness set by direct strength and spatial coverage.
    for degrees in (1.5, 2.5):
        angle = math.radians(degrees)
        sun = (math.cos(angle), math.sin(angle), 0.0)
        common = dict(shadow_range_far=200.0, cast_reach=170.0, lod_depth=0.0,
                      live_cascades=1, direct=0.40, sun_pos=sun,
                      horizon_ceil=80.0, horizon_full_ceil=80.0)
        if degrees == 2.5:
            legacy, cov, _ = eval_real(sq1_prog, (250., 0., 0.), low_sun_3d=0, **common)
            assert cov < 0.01, f"expected the receiver outside vanilla coverage, got {cov}"
            legacy_expected = 1.0 - 0.40 * sstep(0.03, 0.08, sun[1])
            check("SQ1 2.5 deg 3D map keeps legacy elevation fade", legacy, legacy_expected)
        lit, _, _ = eval_real(sq1_prog, (250., 0., 0.), low_sun_3d=1, low_sun_horizon=1, **common)
        check(f"SQ1 {degrees:g} deg 3D map casts at full direct strength", lit, 0.600)
        no_horizon, _, _ = eval_real(
            sq1_prog, (250., 0., 0.), low_sun_3d=1, low_sun_horizon=1, horizon_ready=0, **common)
        check(f"SQ1 {degrees:g} deg live 3D map works without a horizon bake", no_horizon, 0.600)
        fine, _, _ = eval_real(
            sq1_prog, (250., 0., 0.), low_sun_3d=1, low_sun_horizon=1, map3d=0, fine=200.0, **common)
        check(f"SQ1 {degrees:g} deg fine-only fallback keeps full strength", fine, 0.600)

    sun_y = math.sin(math.radians(1.5))
    sun_15 = (math.sqrt(1.0 - sun_y * sun_y), sun_y, 0.0)
    for distance, expected in ((400., 0.600), (440., 0.800), (480., 1.000)):
        b, _, _ = eval_real(
            sq1_prog, (distance, 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=0.0,
            low_sun_3d=1, low_sun_horizon=1, sun_pos=sun_15, direct=0.40,
            horizon_ceil=80.0, horizon_full_ceil=80.0)
        check(f"SQ1 1.5 deg 3D-to-horizon spatial handoff at {distance:g}m", b, expected)
    b, cov, _ = eval_real(
        sq1_prog, (130., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0,
        low_sun_3d=1, low_sun_horizon=1, sun_pos=sun_15, direct=0.40,
        horizon_ceil=80.0, horizon_full_ceil=140.0)
    assert 0.45 < cov < 0.55, f"expected ~0.50 vanilla coverage, got {cov}"
    check("SQ1 1.5 deg inner 3D map uses far horizon layer", b, 1.000)
    b, _, _ = eval_real(
        sq1_prog, (480., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=1.0,
        low_sun_3d=1, low_sun_horizon=1, sun_pos=sun_15, direct=0.40,
        horizon_ceil=80.0, horizon_full_ceil=140.0)
    check("SQ1 1.5 deg at 480m uses full horizon layer", b, 0.600)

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
    # At -1 deg, direct light already includes emergence. The map and fine fallback
    # both use that intensity once with the same 1.5 deg shadow direction.
    for built in (0, 1):
        b, _, _ = eval_real(
            sq1_prog, (250., 0., 0.), shadow_range_far=200.0, cast_reach=170.0, lod_depth=0.0,
            live_cascades=1, shadow_intensity=0.0, low_sun_floor=floor_m1,
            low_sun_3d=1, low_sun_horizon=1, sun_pos=clamp_sun, direct=0.5 * floor_m1, map3d=built,
            horizon_ceil=80.0, horizon_full_ceil=80.0, fine=200.0)
        label = "3D map" if built else "fine-only fallback"
        check(f"SQ1 -1 deg {label} applies emergence once", b, 1.0 - 0.5 * floor_m1)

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

    # 7. GPU invariance check for ZFar-normalized shore foam, lava foam, foreground guard,
    #    underwater murkiness (vanilla + real lodwatermurk.fsh exact/fallback), and liquid discard.
    raw_water_base = expand_includes(
        "#version 330 core\n#define SHADOWQUALITY 0\nconst vec4 rgbaFog = vec4(0.0);\n#include fogandlight.fsh\n#include underwatereffects.fsh\n",
        includes,
    )
    mod_includes = load_includes(repo / "VintageHorizons" / "assets" / "dodenslandscapes")
    lod_water_murk_src = mod_includes["lodwatermurk.fsh"]
    patched_water_base, _, base_murk_ok = patch_water_depth_scale(raw_water_base)
    assert base_murk_ok, "water GPU fixture failed to patch underwatereffects.fsh"
    assert "return 1-(ldepth1+ldepth2+ldepth3)/3.0;" in patched_water_base, "sky murkiness must stay untouched"

    water_fixture_vert = """#version 330 core
uniform float testNdcZ = 0.0;
void main() {
    vec2 c = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(c * 2.0 - 1.0, testNdcZ, 1.0);
}
"""
    water_fixture_frag = (
        patched_water_base
        + "\nuniform sampler2D depthTex;\nuniform float testOwnZ;\n"
        + "uniform int testMode;\n"
        + "out vec4 outCol;\n"
        + "void main() {\n"
        + "    if (testMode == 0) {\n"
        + "        // Vanilla patched shore-foam gap + foreground guard (chunkliquid.fsh:175-188).\n"
        + "        float ownDepth = linearDepth(testOwnZ);\n"
        + "        float x = gl_FragCoord.x / frameSize.x;\n"
        + "        float y = gl_FragCoord.y / frameSize.y;\n"
        + "        float diffTotal = 0.0;\n"
        + "        int range = 2;\n"
        + "        for (int dx = -range; dx <= range; dx++) {\n"
        + "            for (int dy = -range; dy <= range; dy++) {\n"
        + "                " + WATER_DEPTH_FOAM_REPL + "\n"
        + "                if (diff < 0.001) diffTotal += abs(diff);\n"
        + "            }\n"
        + "        }\n"
        + "        diffTotal /= (4.0 * float(range * range));\n"
        + "        diffTotal = min(diffTotal, 0.05);\n"
        + "        float waterFoam = clamp(1.0 - diffTotal * 1500.0, 0.0, 1.0);\n"
        + "        float lavaFoam = clamp(1.0 - diffTotal * 1000.0, 0.0, 1.0);\n"
        + "        outCol = vec4(waterFoam, lavaFoam, diffTotal * 20.0, 1.0);\n"
        + "    } else if (testMode == 1) {\n"
        + "        // Real patched getUnderwaterMurkiness() + getSkyMurkiness() using real gl_FragCoord.z.\n"
        + "        float murk = getUnderwaterMurkiness();\n"
        + "        float skyMurk = getSkyMurkiness();\n"
        + "        float discarded = max(0.0, murk) > 0.05 ? 1.0 : 0.0;\n"
        + "        outCol = vec4(murk, skyMurk, discarded, 1.0);\n"
        + "    } else {\n"
        + "        // Cached vhShoreGap normalization check (lodfragmentinputs.fsh).\n"
        + "        float ownDepth = linearDepth(testOwnZ);\n"
        + "        float scene = texelFetch(depthTex, ivec2(0), 0).r;\n"
        + "        float depthScale = vhWaterDepthNorm != 0 ? zFar / 3000.0 : 1.0;\n"
        + "        float gap = (ownDepth - linearDepth(scene)) * depthScale;\n"
        + "        float posGap = gap < 0.001 ? abs(gap) : 0.0;\n"
        + "        float cachedFoam = clamp(1.0 - min(posGap * 25.0 / 16.0, 0.05) * 1500.0, 0.0, 1.0);\n"
        + "        outCol = vec4(cachedFoam, posGap * 20.0, 0.0, 1.0);\n"
        + "    }\n"
        + "}\n"
    )
    water_prog = gl.program(water_fixture_vert, water_fixture_frag)

    cached_murk_frag = (
        raw_water_base
        + "\n"
        + lod_water_murk_src
        + "\nout vec4 outCol;\nvoid main() { outCol = vec4(vhUnderwaterMurkiness(), vhSkyMurkiness(), 0.0, 1.0); }\n"
    )
    cached_murk_prog = gl.program(water_fixture_vert, cached_murk_frag)

    def encode_ndc_z(eye, zn, zf):
        return (zf + zn - 2.0 * zn * zf / eye) / (zf - zn)

    def encode_z(eye, zn, zf):
        return 0.5 * (encode_ndc_z(eye, zn, zf) + 1.0)

    def eval_water(mode, zn, zf, own_z, bed_ndc_z, depth_tex_val, liq_tex_val=1.0, norm=1, cam_uw=0.0):
        gl.fn("UseProgram", None, C.c_uint)(water_prog)
        gl.uniform(water_prog, "testNdcZ", bed_ndc_z)
        gl.uniform(water_prog, "zNear", zn)
        gl.uniform(water_prog, "zFar", zf)
        gl.uniform(water_prog, "frameSize", (4.0, 4.0))
        gl.uniform(water_prog, "cameraUnderwater", cam_uw)
        gl.uniform(water_prog, "testOwnZ", own_z)
        gl.uniform(water_prog, "testMode", mode, integer=True)
        gl.uniform(water_prog, "vhWaterDepthNorm", norm, integer=True)
        return gl.render_target(
            water_prog, 4, 4,
            [("depthTex", 4, 4, [depth_tex_val] * 64), ("liquidDepth", 4, 4, [liq_tex_val] * 64)],
        )[2]

    def eval_cached_murk(zn, zf, bed_ndc_z, liq_val, exact_flag, norm=1, cam_uw=0.0):
        gl.fn("UseProgram", None, C.c_uint)(cached_murk_prog)
        gl.uniform(cached_murk_prog, "testNdcZ", bed_ndc_z)
        gl.uniform(cached_murk_prog, "zNear", zn)
        gl.uniform(cached_murk_prog, "zFar", zf)
        gl.uniform(cached_murk_prog, "frameSize", (4.0, 4.0))
        gl.uniform(cached_murk_prog, "cameraUnderwater", cam_uw)
        gl.uniform(cached_murk_prog, "vhWaterDepthNorm", norm, integer=True)
        gl.uniform(cached_murk_prog, "vhExactWaterDepth", exact_flag, integer=True)
        gl.uniform(cached_murk_prog, "vhVanillaWaterLinear", 0, integer=True)
        gl.uniform(cached_murk_prog, "vhCachedWaterHasCoverage", 1, integer=True)
        return gl.render_target(
            cached_murk_prog, 4, 4,
            [
                ("liquidDepth", 4, 4, [liq_val] * 64),
                ("vanillaWaterDepth", 4, 4, [1.0] * 64),
                ("vhCachedWaterDepth", 4, 4, [liq_val] * 64),
            ],
        )[2]

    for zn in (0.025, 0.1):
        ref_foam = eval_water(0, zn, 3000.0, encode_z(50.0, zn, 3000.0), 0.0, encode_z(50.8, zn, 3000.0), norm=1)
        ref_murk = eval_water(1, zn, 3000.0, 0.0, encode_ndc_z(53.0, zn, 3000.0), 1.0, encode_z(50.0, zn, 3000.0), norm=1)
        ref_cached = eval_water(2, zn, 3000.0, encode_z(50.0, zn, 3000.0), 0.0, encode_z(50.8, zn, 3000.0), norm=1)
        assert 0.3 < ref_foam[0] < 0.45, f"expected partial vanilla foam at 0.8m gap, got {ref_foam[0]}"
        assert 0.3 < ref_murk[0] < 0.4, f"expected ~0.35 vanilla murk at 3.0m gap, got {ref_murk[0]}"

        for zf in (3000.0, 8704.0, 16896.0, 33280.0):
            own_z = encode_z(50.0, zn, zf)
            bed08_z = encode_z(50.8, zn, zf)
            bed30_ndc = encode_ndc_z(53.0, zn, zf)
            got_foam = eval_water(0, zn, zf, own_z, 0.0, bed08_z, norm=1)
            got_murk = eval_water(1, zn, zf, 0.0, bed30_ndc, 1.0, own_z, norm=1)
            got_cached = eval_water(2, zn, zf, own_z, 0.0, bed08_z, norm=1)
            check(f"GPU water foam invariant zn={zn} zf={zf}", got_foam[0], ref_foam[0], 0.015)
            check(f"GPU lava foam invariant zn={zn} zf={zf}", got_foam[1], ref_foam[1], 0.015)
            check(f"GPU cached shore foam matches vanilla zn={zn} zf={zf}", got_cached[0], ref_cached[0], 0.015)
            check(f"GPU vanilla murkiness invariant zn={zn} zf={zf}", got_murk[0], ref_murk[0], 0.015)

            for exact_flag in (0, 1):
                got_cm = eval_cached_murk(zn, zf, bed30_ndc, own_z, exact_flag, norm=1)
                check(f"GPU lodwatermurk.fsh exact={exact_flag} invariant zn={zn} zf={zf}", got_cm[0], ref_murk[0], 0.015)

            # Foreground grass rejection at 3.0m threshold (2m passes, 4m rejected).
            fg_near = eval_water(0, zn, zf, own_z, 0.0, encode_z(48.0, zn, zf), norm=1)
            fg_far = eval_water(0, zn, zf, own_z, 0.0, encode_z(46.0, zn, zf), norm=1)
            assert fg_near[2] > 0.01 and fg_far[2] < 1e-5, (
                f"foreground 3m guard failed zn={zn} zf={zf}: near={fg_near[2]}, far={fg_far[2]}"
            )

            # Clear depth (1.0): zero murk, unmodified sky murk (never blown up by zFar/3000), zero foam.
            clr_murk = eval_water(1, zn, zf, 0.0, bed30_ndc, 1.0, 1.0, norm=1)
            clr_murk_unnorm = eval_water(1, zn, zf, 0.0, bed30_ndc, 1.0, 1.0, norm=0)
            clr_foam = eval_water(0, zn, zf, own_z, 0.0, 1.0, norm=1)
            check(f"GPU clear liquidDepth murk==0 zn={zn} zf={zf}", clr_murk[0], 0.0, 1e-5)
            check(f"GPU clear liquidDepth skyMurk untouched zn={zn} zf={zf}", clr_murk[1], clr_murk_unnorm[1], 1e-5)
            check(f"GPU clear sceneDepth foam==0 zn={zn} zf={zf}", clr_foam[0], 0.0, 1e-5)
            for exact_flag in (0, 1):
                clr_cm = eval_cached_murk(zn, zf, bed30_ndc, 1.0, exact_flag, norm=1)
                check(f"GPU lodwatermurk.fsh exact={exact_flag} clear murk==0 zn={zn} zf={zf}", clr_cm[0], 0.0, 1e-5)
                check(f"GPU lodwatermurk.fsh exact={exact_flag} clear skyMurk untouched zn={zn} zf={zf}", clr_cm[1], clr_murk_unnorm[1], 1e-5)

            # Submerged camera guard returns 0 murkiness.
            uw_murk = eval_water(1, zn, zf, 0.0, bed30_ndc, 1.0, own_z, norm=1, cam_uw=1.0)
            check(f"GPU submerged camera murk==0 zn={zn} zf={zf}", uw_murk[0], 0.0, 1e-5)

            # chunkliquid.fsh:85-86 discard threshold (~0.429m in zero fog).
            disc_below = eval_water(1, zn, zf, 0.0, encode_ndc_z(50.3, zn, zf), 1.0, own_z, norm=1)
            disc_above = eval_water(1, zn, zf, 0.0, encode_ndc_z(50.6, zn, zf), 1.0, own_z, norm=1)
            check(f"GPU discard below 0.43m zn={zn} zf={zf}", disc_below[2], 0.0, 1e-5)
            check(f"GPU discard above 0.43m zn={zn} zf={zf}", disc_above[2], 1.0, 1e-5)

        # Negative control / A/B toggle: vhWaterDepthNorm == 0 reproduces legacy stretched foam & murk at zFar=16896.
        own_16k = encode_z(50.0, zn, 16896.0)
        deep_16k = encode_z(54.0, zn, 16896.0)
        norm_deep_foam = eval_water(0, zn, 16896.0, own_16k, 0.0, deep_16k, norm=1)[0]
        unnorm_deep_foam = eval_water(0, zn, 16896.0, own_16k, 0.0, deep_16k, norm=0)[0]
        assert norm_deep_foam < 0.001 and unnorm_deep_foam > 0.4, (
            f"4m deep water A/B failed zn={zn}: norm={norm_deep_foam}, legacy={unnorm_deep_foam}"
        )
        norm_cm = eval_cached_murk(zn, 16896.0, encode_ndc_z(53.0, zn, 16896.0), own_16k, 1, norm=1)[0]
        unnorm_cm = eval_cached_murk(zn, 16896.0, encode_ndc_z(53.0, zn, 16896.0), own_16k, 1, norm=0)[0]
        assert norm_cm > 0.30 and unnorm_cm < 0.08, (
            f"cached murk A/B failed zn={zn}: norm={norm_cm}, legacy={unnorm_cm}"
        )

    print("all unified vanilla shadow and water depth-scale checks passed")
finally:
    gl.close()
