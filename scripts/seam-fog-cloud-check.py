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

    def shade(dial, clouds, mountains, blocked=1.0, ceiling=300.0):
        gl.fn("UseProgram", None, h.C.c_uint)(sp)
        values = {"cameraInField": (0.0, 100.0, 0.0), "testPoint": (10.0, 0.0, 10.0),
                  "sunPosition": (0.3, 0.8, 0.2), "dayLight": 1.0, "fogTerrainShade": dial,
                  "vhCloudProjection": (0.0, 0.0, 1.0 / 64.0, 32.0), "vhCloudOrigin": (0.0, 0.0),
                  "vhCloudLevel": 200.0, "vhCloudTileSize": 50.0, "vhCloudShadowDepth": 0.55,
                  "vhLocalWeatherDim": 0.0, "vhShadowWrap": (0.0, 0.0), "vhShadowSpan": 8192.0,
                  "vhShadowReach": 4096.0, "vhTerrainShadowStrength": 0.6, "vhSeamTerrainShadow": 0.3,
                  "vhSteadyFrom": 0.0, "vhSteadySpan": 1.0}
        for k, v in values.items():
            gl.uniform(sp, k, v)
        gl.uniform(sp, "vhCloudShadeReady", 1 if clouds else 0, integer=True)
        gl.uniform(sp, "vhCloudShadowBoundsReady", 0, integer=True)
        gl.uniform(sp, "vhHorizonShadowReady", 1 if mountains else 0, integer=True)
        return gl.render_target(sp, 1, 1, [
            ("vhCloudShadowProjection", 4, 4, [blocked, 0.0, 0.0, 1.0] * 16),
            ("vhCloudShadowBounds", 1, 1, [0.0, 0.0, 0.0, 0.0]),
            # R=0 (far >=48) and G=ceiling (full >=16) proves seam fog reads G.
            ("vhHorizonShadowMap", 4, 4, [0.0, ceiling / 4096.0, 0.0, 1.0] * 16)])[2][0]

    overcast = shade(1.0, True, False)
    half = shade(0.5, True, False)
    off = shade(0.0, True, True)
    ridge = shade(1.0, False, True)
    both = shade(1.0, True, True)
    clear = shade(1.0, True, True, blocked=0.0, ceiling=0.0)
    print(f"under solid cloud {overcast:.3f} (terrain 0.450), at half the dial {half:.3f} (0.725), dial off {off:.3f},"
          f" behind a ridge {ridge:.3f} (0.400), both {both:.3f} (0.450), clear sky {clear:.3f}")
    assert abs(overcast - 0.45) < 0.01, "under solid cloud the fog takes the cloud shadow depth, as the ground does"
    assert abs(half - 0.725) < 0.01, "the dial takes a share of it"
    assert abs(off - 1.0) < 1e-4, "the dial at 0 leaves the fog as it was"
    assert abs(ridge - 0.4) < 0.01, "behind a ridge it takes the mountain shadow"
    assert abs(both - 0.45) < 0.01, "under cloud a ridge's shadow is already in the cloud's, the darker wins"
    assert abs(clear - 1.0) < 1e-4, "in clear sun nothing changes"
    print("seam fog cloud checks passed")
finally:
    gl.close()
