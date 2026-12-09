"""Compile the real seam fog march (lodsilhouettefogvolume.vsh/.fsh) in OpenGL and check its cloud term.
Usage: python scripts/seam-fog-cloud-check.py REPO GAME

No game process is started. Checks (0.5.3-dev.99): the whole fog program compiles and links; and, with the
shader's own vhCloudDepthBefore run in a test entry point, cloud between the camera and the fog's box is
measured as the cloud pass measures it (cover times path through each tile's slab, in tiles), cloud beyond
that point or a camera under the clouds counts nothing, and without a cloud map nothing changes.
0.5.3-dev.100: the shader's own vhFogTerrainShade gives the fog the ground's shade, as cached terrain
takes it (cloud shadow at the cloud shadow depth, mountain shadow from the horizon map, the darker
winning), scaled by the Terrain shade dial, and nothing at 0.
"""
import importlib.util
import math
import re
import sys
from pathlib import Path

repo, game = Path(sys.argv[1]), Path(sys.argv[2])
spec = importlib.util.spec_from_file_location("harness", repo / "scripts" / "rain-curtain-check.py")
h = importlib.util.module_from_spec(spec)
spec.loader.exec_module(h)

shaders = repo / "VintageHorizons/assets/dodenslandscapes/shaders"
vertex = (shaders / "lodsilhouettefogvolume.vsh").read_text()
fragment = (shaders / "lodsilhouettefogvolume.fsh").read_text()
assert "#include" not in fragment and "#include" not in vertex, "the check expects self-contained sources"

# The same function, called from a test entry point instead of the march.
probe = re.sub(r"\bvoid main\(\)", "void vhMarchMain()", fragment, count=1) + """
uniform vec3 testDirection;
uniform float testUntil;
void main()
{
    outFog = vec4(exp(-vhCloudDepthBefore(normalize(testDirection), testUntil)));
    outDistance = vec2(0.0);
}
"""
probe_vertex = """#version 330 core
void main() {
    vec2 c = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
}
"""

gl = h.GL(game)
try:
    gl.program(vertex, fragment)
    print("compiled and linked the seam fog march")
    prog = gl.program(probe_vertex, probe)

    def shown(camera_y, direction, until, cell, hides=1):
        gl.fn("UseProgram", None, h.C.c_uint)(prog)
        for k, v in {"cameraInField": (0.0, camera_y, 0.0), "cloudOrigin": (-1000.0, -1000.0),
                     "cloudTileBlocks": 50.0, "cloudLevel": 200.0, "testDirection": direction,
                     "testUntil": until}.items():
            gl.uniform(prog, k, v)
        gl.uniform(prog, "cloudHides", hides, integer=True)
        texels = [v for j in range(40) for i in range(40) for v in cell(i, j)]
        return gl.render_target(prog, 1, 1, [("cloudMap", 40, 40, texels)])[2][0]

    layer = lambda i, j: (1.0, 0.0, -0.5, 1.0)  # every tile: underside 175, top 250
    # From 400 straight down to the fog's box at 120: 75 blocks of cover-1 cloud.
    down = shown(400.0, (0.0, -1.0, 0.0), 280.0, layer)
    # Down a 45-degree line: 75 * sqrt(2) blocks inside the slab.
    slant = shown(400.0, (0.0, -1.0, 1.0), 280.0 * math.sqrt(2.0), layer)
    # The fog's box starts before the cloud: nothing counts.
    short = shown(400.0, (0.0, -1.0, 0.0), 100.0, layer)
    under = shown(120.0, (0.0, -1.0, 1.0), 50.0, layer)
    off = shown(400.0, (0.0, -1.0, 0.0), 280.0, layer, hides=0)
    expect_down = math.exp(-75.0 / 50.0)
    expect_slant = math.exp(-75.0 * math.sqrt(2.0) / 50.0)
    print(f"straight down {down:.3f} (exact {expect_down:.3f}), slanted {slant:.3f} (exact {expect_slant:.3f}),"
          f" box before the cloud {short:.3f}, camera under the clouds {under:.3f}, no map {off:.3f}")
    assert abs(down - expect_down) < 0.03, "cloud in front of the fog, as the cloud pass measures it"
    assert abs(slant - expect_slant) < 0.03, "and along a slanted line"
    assert abs(short - 1.0) < 1e-4, "cloud beyond where the fog starts counts nothing"
    assert abs(under - 1.0) < 1e-4, "a camera under the clouds looking down crosses none"
    assert abs(off - 1.0) < 1e-4, "without a cloud map nothing changes"

    shade_probe = re.sub(r"\bvoid main\(\)", "void vhMarchMain()", fragment, count=1) + """
uniform vec3 testPoint;
void main()
{
    outFog = vec4(vhFogTerrainShade(testPoint));
    outDistance = vec2(0.0);
}
"""
    sp = gl.program(probe_vertex, shade_probe)

    def shade(dial, clouds, mountains, blocked=1.0, ceiling=300.0, sun=(0.3, 0.8, 0.2), far_fade=-1.0,
              seam_shadow=0.3, steady_from=0.0, cloud_fade=1.0, weather_loss=0.0, cloud_depth=0.55):
        gl.fn("UseProgram", None, h.C.c_uint)(sp)
        values = {"cameraInField": (0.0, 100.0, 0.0), "testPoint": (10.0, 0.0, 10.0),
                  "sunPosition": sun, "vhFarShadowFade": far_fade, "dayLight": 1.0, "fogTerrainShade": dial,
                  "vhCloudProjection": (0.0, 0.0, 1.0 / 64.0, 32.0), "vhCloudOrigin": (0.0, 0.0),
                  "vhCloudLevel": 200.0, "vhCloudTileSize": 50.0, "vhCloudShadowDepth": cloud_depth,
                  "vhCloudSunFade": cloud_fade, "vhCloudWeatherLoss": weather_loss,
                  "vhLocalWeatherDim": 0.0, "vhShadowWrap": (0.0, 0.0), "vhShadowSpan": 8192.0,
                  "vhShadowReach": 4096.0, "vhTerrainShadowStrength": 0.6, "vhSeamTerrainShadow": seam_shadow,
                  "vhSteadyFrom": steady_from, "vhSteadySpan": 1.0}
        for k, v in values.items():
            gl.uniform(sp, k, v)
        gl.uniform(sp, "vhCloudShadeReady", 1 if clouds else 0, integer=True)
        gl.uniform(sp, "vhCloudShadowBoundsReady", 0, integer=True)
        gl.uniform(sp, "vhHorizonShadowReady", 1 if mountains else 0, integer=True)
        h.point_sun(gl, sp)
        return gl.render_target(sp, 1, 1, [
            ("vhCloudShadowProjection", 4, 4, [blocked, 0.0, 0.0, 1.0] * 16),
            ("vhCloudShadowBounds", 1, 1, [0.0, 0.0, 0.0, 0.0]),
            # layer 0 x = 0 (far >=48) and layer 1 x = ceiling (full >=8) proves seam fog reads the full layer.
            h.horizon_texture((0.0,) * 4, (ceiling, 0.0, 0.0, 0.0), 4)])[2][0]

    overcast = shade(1.0, True, False)
    half = shade(0.5, True, False)
    off = shade(0.0, True, True)
    ridge = shade(1.0, False, True)
    ridge_mid = shade(1.0, False, True, ceiling=102.0)
    ridge_zero = shade(1.0, False, True, ceiling=100.5)
    both = shade(1.0, True, True)
    cloud_edge_ridge = shade(1.0, True, True, blocked=0.5)
    clear = shade(1.0, True, True, blocked=0.0, ceiling=0.0)
    print(f"under solid cloud {overcast:.3f} (terrain 0.450), at half the dial {half:.3f} (0.725), dial off {off:.3f},"
          f" behind a ridge {ridge:.3f} (0.400), ridge ramp mid {ridge_mid:.3f} (0.700), ridge threshold {ridge_zero:.3f} (1.000),"
          f" both {both:.3f} (0.450), half cloud edge {cloud_edge_ridge:.3f} (0.425),"
          f" clear sky {clear:.3f}")
    assert abs(overcast - 0.45) < 0.01, "under solid cloud the fog takes the cloud shadow depth, as the ground does"
    assert abs(half - 0.725) < 0.01, "the dial takes a share of it"
    assert abs(off - 1.0) < 1e-4, "the dial at 0 leaves the fog as it was"
    assert abs(ridge - 0.4) < 0.01, "behind a ridge it takes the mountain shadow"
    assert abs(ridge_mid - 0.70) < 0.01, "unsaturated G ramp (+0.5/3.0) at ceiling=worldY+2.0 matches terrain (50% shadow -> 0.70)"
    assert abs(ridge_zero - 1.0) < 1e-3, "(RGBA16 quantization 0.06 block) G ramp (+0.5/3.0) stays 0 at ceiling=worldY+0.5"
    assert abs(both - 0.45) < 0.01, "under cloud a ridge's shadow is already in the cloud's, the darker wins"
    assert abs(cloud_edge_ridge - 0.425) < 0.01, "a 50% cloud edge over a ridge stays monotonic without a bright halo"
    assert abs(clear - 1.0) < 1e-4, "in clear sun nothing changes"

    # 0.5.4-dev.56 low-sun emergence: with the sun's centre 1 deg under the horizon, the horizon map (baked from
    # the clamped 1.5 deg shadow sun) shades the fog at the emergence fade; off keeps dev.54 (nothing below 0.003).
    def emergence(sun_y):
        lo, hi = -math.sin(math.radians(2.25)), math.sin(math.radians(1.5))
        t = min(1.0, max(0.0, (sun_y - lo) / (hi - lo)))
        return t * t * (3.0 - 2.0 * t)

    def sun_at(deg):
        y = math.sin(math.radians(deg))
        return (math.sqrt(1.0 - y * y), y, 0.0)

    for degrees in h.RAIN_LIGHT_SUN_DEGREES:
        fade, ambient, weather_loss = h.localized_rain_light(degrees)
        values = dict(sun=sun_at(degrees), steady_from=100., cloud_fade=fade,
                      weather_loss=weather_loss, cloud_depth=h.RAIN_CLOUD_DIAL)
        dry = shade(1.0, True, False, blocked=0.0, **values)
        wet = shade(1.0, True, False, **values)
        assert abs(dry - 1.0) < 1e-5, (degrees, dry)
        assert abs(ambient * wet - h.RAIN_AMBIENT) < 1e-5, (degrees, ambient, wet)
        if fade == 1.0:
            wet_ridge = shade(1.0, True, True, **values)
            assert abs(wet_ridge - wet) < 1e-5, (degrees, wet_ridge, wet)
    print(f"localized rain shade across {len(h.RAIN_LIGHT_SUN_DEGREES)} sun elevations matches the terrain fade")

    fade_m1 = emergence(sun_at(-1.0)[1])
    legacy_m1 = shade(1.0, False, True, sun=sun_at(-1.0))
    emerging = shade(1.0, False, True, sun=sun_at(-1.0), far_fade=fade_m1)
    night = shade(1.0, False, True, sun=sun_at(-3.0), far_fade=0.0)
    plateau = shade(1.0, False, True, sun=sun_at(2.0), far_fade=1.0)
    t = (sun_at(2.0)[1] - 0.003) / 0.047
    legacy_2 = shade(1.0, False, True, sun=sun_at(2.0))
    print(f"low sun: -1 deg off {legacy_m1:.3f} (1.000), on {emerging:.3f} ({1.0 - 0.6 * fade_m1:.3f}),"
          f" -3 deg {night:.3f} (1.000), 2 deg on {plateau:.3f} (0.400), 2 deg off {legacy_2:.3f}")
    assert abs(legacy_m1 - 1.0) < 1e-4, "low-sun off: a sun under the horizon shades nothing (dev.54)"
    assert abs(emerging - (1.0 - 0.6 * fade_m1)) < 0.01, "low-sun on: mountain shade emerges before sunrise"
    assert abs(night - 1.0) < 1e-4, "below -2.25 deg nothing emerges"
    assert abs(plateau - 0.4) < 0.01, "from 1.5 deg the fade is full"
    assert abs(legacy_2 - (1.0 - 0.6 * t * t * (3.0 - 2.0 * t))) < 0.01, "off keeps smoothstep(0.003, 0.05, sun.y)"
    # Paired gate check around -2.25 deg with live 0.30 stock pass (steady=0): vhSeamTerrainShadow fades with emergence,
    # so seam fog has zero snap when vhFarShadowFade > 0 opens sunCasts.
    fade_m224 = emergence(sun_at(-2.24)[1])
    fog_before = shade(1.0, False, True, sun=sun_at(-2.45), far_fade=0.0, seam_shadow=0.0, steady_from=100.0)
    fog_after = shade(1.0, False, True, sun=sun_at(-2.24), far_fade=fade_m224,
                      seam_shadow=0.30 * 0.5 * fade_m224, steady_from=100.0)
    assert abs(fog_before - 1.0) < 1e-4 and abs(fog_before - fog_after) < 1e-3, (fog_before, fog_after)

    # 0.5.4-dev.58 height-indexed square-sun penumbra: the fog reads layer 1 (full set) of the horizon array only.
    def fog_ridge(layer0, layer1, disc=None, ready=True, normalized=False):
        gl.fn("UseProgram", None, h.C.c_uint)(sp)
        if disc is None:
            h.point_sun(gl, sp)
        else:
            gl.uniform(sp, "vhSunDiscParams", (disc[0], disc[1]))
        gl.uniform(sp, "vhHorizonShadowReady", 1 if ready else 0, integer=True)
        return gl.render_target(sp, 1, 1, [
            ("vhCloudShadowProjection", 4, 4, [1.0, 0.0, 0.0, 1.0] * 16),
            ("vhCloudShadowBounds", 1, 1, [0.0, 0.0, 0.0, 0.0]),
            h.horizon_texture(layer0, layer1, 4, normalized=normalized)])[2][0]

    # The cloud-shade fixtures are not under test here; set the setup the earlier `shade` call left in place,
    # but with no cloud shadow (blocked = 0) so only the mountain term can darken.
    def fog_scene(layer0, layer1, disc=None, ready=True, normalized=False):
        # reuse shade()'s uniform block by calling it once, then override horizon inputs
        shade(1.0, False, True)
        gl.uniform(sp, "vhCloudShadeReady", 0, integer=True)
        return fog_ridge(layer0, layer1, disc, ready, normalized=normalized)

    rd = math.radians(2.5)
    flat_tex = h.encode_blocker_texel(100.0, 8.0, 100.0, 8.0)
    for alpha in (1.0, 3.0):
        v = fog_scene(flat_tex, flat_tex, (math.radians(alpha), rd), normalized=True)
        print(f"disc flat ground alpha {alpha:g}: {v:.4f} (1.000)")
        assert abs(v - 1.0) < 1e-4, f"flat ground self-shadows the fog at alpha {alpha}: {v}"
    flat4, ridge4 = (0.0,) * 4, (300.0, 0.0, 0.0, 0.0)
    got_l1 = fog_scene(flat4, ridge4)
    got_l0 = fog_scene(ridge4, flat4)
    got_off = fog_scene(ridge4, ridge4, ready=False)
    print(f"point sun: ridge only in layer 1 {got_l1:.3f} (0.400), ridge only in layer 0 {got_l0:.3f} (1.000),"
          f" map not ready {got_off:.3f} (1.000)")
    assert abs(got_l1 - 0.4) < 0.01 and abs(got_l0 - 1.0) < 1e-4 and abs(got_off - 1.0) < 1e-4, \
        "point sun: the fog reads layer 1 only and nothing when the map is not ready"
    for label, alpha, ridge in (("top rim", -0.4, 2.0), ("centre", 2.0, 2.0), ("bottom rim", 4.5, 2.0),
                                ("low-sun peek", -0.2, 0.8)):
        top = 100.0 + 1000.0 * math.tan(math.radians(ridge))
        ridge_tex = h.ridge_blocker_texel(top, 1000.0)
        disc = (math.radians(alpha), rd)
        expected = 1.0 - 0.6 * h.sample_horizon(ridge_tex, 100.0, 0.5, 3.0, math.radians(alpha), rd)
        l1 = fog_scene(flat4, ridge_tex, disc, normalized=True)
        l0 = fog_scene(ridge_tex, flat4, disc, normalized=True)
        off = fog_scene(ridge_tex, ridge_tex, disc, ready=False, normalized=True)
        flat = fog_scene(flat_tex, flat_tex, disc, normalized=True)
        print(f"disc {label}: layer 1 {l1:.4f} (expected {expected:.4f}), layer 0 only {l0:.4f} (1.000),"
              f" not ready {off:.4f} (1.000), flat {flat:.4f} (1.000)")
        assert abs(l1 - expected) < 0.01, f"disc {label}: layer 1 shade {l1}, expected {expected}"
        assert abs(l0 - 1.0) < 1e-4, f"disc {label}: layer 0 must not shade the fog"
        assert abs(off - 1.0) < 1e-4, f"disc {label}: no mountain shade when the map is not ready"
        assert abs(flat - 1.0) < 1e-4, f"disc {label}: flat ground never shades the fog"

    # 0.5.4-dev.16: verify vhFieldSampleUv matches exact CLAMP_TO_EDGE filtering when fogField
    # and fogResidual borrow padded bucket textures of different physical capacities with hostile
    # sentinel values in the padding region, including corner +/-1-texel curtain gradient taps.
    uv_probe = re.sub(r"\bvoid main\(\)", "void vhMarchMain()", fragment, count=1) + """
uniform vec2 testUv;
uniform int testMode;
void main()
{
    if (testMode == 0) {
        outFog = textureLod(fogField, vhFieldSampleUv(testUv, fieldTextureSize), 0.0);
    } else if (testMode == 1) {
        outFog = textureLod(fogResidual, vhFieldSampleUv(testUv, residualTextureSize), 0.0);
    } else {
        vec2 fieldTexel = 1.0 / vec2(fieldWidth, fieldHeight);
        float gx = textureLod(fogField, vhFieldSampleUv(testUv + vec2(fieldTexel.x, 0.0), fieldTextureSize), 0.0).r
            - textureLod(fogField, vhFieldSampleUv(testUv - vec2(fieldTexel.x, 0.0), fieldTextureSize), 0.0).r;
        float gy = textureLod(fogField, vhFieldSampleUv(testUv + vec2(0.0, fieldTexel.y), fieldTextureSize), 0.0).r
            - textureLod(fogField, vhFieldSampleUv(testUv - vec2(0.0, fieldTexel.y), fieldTextureSize), 0.0).r;
        outFog = vec4(gx, gy, 0.0, 1.0);
    }
    outDistance = vec2(0.0);
}
"""
    up = gl.program(probe_vertex, uv_probe)
    lw, lh = 8, 6

    def make_field(cap_w, cap_h, offset):
        buf = []
        for y in range(cap_h):
            for x in range(cap_w):
                if x < lw and y < lh:
                    buf.extend((offset + x * 0.1 + y * 0.03, 100.0 + x + y * 2.0, x * 0.25, 0.8))
                else:
                    buf.extend((99999.0, 99999.0, 99999.0, 99999.0))
        return buf

    exact_main = make_field(lw, lh, 1.0)
    exact_res = make_field(lw, lh, 5.0)
    padded_main = make_field(16, 12, 1.0)
    padded_res = make_field(24, 16, 5.0)

    def eval_uv(uv, mode, main_dim, main_buf, res_dim, res_buf):
        gl.fn("UseProgram", None, h.C.c_uint)(up)
        for k, v in {
            "fieldWidth": float(lw),
            "fieldHeight": float(lh),
            "fieldTextureSize": (float(main_dim[0]), float(main_dim[1])),
            "residualTextureSize": (float(res_dim[0]), float(res_dim[1])),
            "testUv": uv,
        }.items():
            gl.uniform(up, k, v)
        gl.uniform(up, "testMode", mode, integer=True)
        return gl.render_target(up, 1, 1, [
            ("fogField", main_dim[0], main_dim[1], main_buf),
            ("fogResidual", res_dim[0], res_dim[1], res_buf),
        ])[2][:4]

    for uv in ((0.37, 0.41), (0.0, 0.0), (1.0, 1.0), (-0.25, 1.25), (0.99, 0.01)):
        for mode in (0, 1, 2):
            e = eval_uv(uv, mode, (lw, lh), exact_main, (lw, lh), exact_res)
            p = eval_uv(uv, mode, (16, 12), padded_main, (24, 16), padded_res)
            diff = max(abs(a - b) for a, b in zip(e, p))
            assert all(abs(v) < 1000.0 for v in p), f"padding sentinel leaked at uv={uv} mode={mode}: {p}"
            assert diff < 1e-4, f"padded vs exact mismatch at uv={uv} mode={mode}: exact={e}, padded={p}"
    print("padded dual-capacity fogField/fogResidual UV clamp checks passed (exact parity, 0 sentinel leaks)")
    print("seam fog cloud checks passed")
finally:
    gl.close()
