"""Usage: python scripts/sky-light-check.py REPO GAME

Compile distant terrain's sky light and Distant Lights blocks (lodsurfacefinish.fsh, from the light
term to the end of the lamp blend) in OpenGL and render test pixels.

Checks:
- the sky light equals vanilla's applyLight (dynamic lights on) and applyLightWithoutPointLight
  (off), transcribed below, with block light at the level-0 grey, across ambients, sun levels,
  greys and minbrightness floors;
- a black sky with no grey is finite black;
- at minbrightness 1 on a night ambient the light is near-neutral (issue 2: it drew cyan), and a
  lamp's light fading to nothing in the Distant Lights atlas fades into that same sky light,
  with no step in hue (a cyan rim around lamps).
"""
import importlib.util
import sys
from pathlib import Path

repo = Path(sys.argv[1])
game = Path(sys.argv[2])
spec = importlib.util.spec_from_file_location("harness", repo / "scripts" / "rain-curtain-check.py")
h = importlib.util.module_from_spec(spec)
spec.loader.exec_module(h)

inc = repo / "VintageHorizons/assets/dodenslandscapes/shaderincludes"
finish = (inc / "lodsurfacefinish.fsh").read_text()
block = finish[finish.index("    vec3 light = clamp(sunColor"):finish.index("    // Overhead sky-dome")]
inputs = (inc / "lodfragmentinputs.fsh").read_text()
local = {"vhAmbient", "sunColor", "dayLight", "band", "vhSteady", "vhLightTile", "vhLightTexel"}
used = {w for w in __import__("re").findall(r"\b\w+\b", block)} - local
decls = [l for l in inputs.splitlines() if l.startswith("uniform ") and l.split(";")[0].split()[-1] in used]

vertex = """#version 330 core
void main() {
    vec2 c = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
}
"""
fragment = "\n".join(["#version 330 core", "#define VH_BLOCK_LIGHT", *decls,
                      "uniform vec3 vhAmbient;", "uniform vec3 sunColor;", "uniform float dayLight;",
                      "uniform vec2 vhLightTile;", "uniform vec2 vhLightTexel;",
                      "layout(location = 0) out vec4 outColor;",
                      "void main() {", "    int band = 0;", "    float vhSteady = 0.0;",
                      block, "    outColor = vec4(light, 1.0);", "}"])


def vanilla(ambient, alpha, grey, floor, dynamic):
    """fogandlight.vsh applyLight / applyLightWithoutPointLight: no glow, point light or night vision."""
    a = max(0.001, alpha)
    sky = [a * x for x in ambient]
    s = sum(sky) / 3
    b = max(floor, grey) if dynamic else grey
    if 2 * s + b == 0:
        return None
    mixed = [(2 * s * x + b * grey) / (2 * s + b) for x in sky]
    mean = sum(mixed) / 3
    if mean == 0:
        return None
    return [x * max(s, b) / mean * (1.05 if dynamic else 1.0) for x in mixed]


gl = h.GL(game)
try:
    prog = gl.program(vertex, fragment)
    print("compiled and linked the sky light and lamp blocks")

    def render(ambient, alpha, grey, floor, dynamic, lamp=None):
        gl.fn("UseProgram", None, h.C.c_uint)(prog)
        for k, v in {"vhAmbient": tuple(map(float, ambient)), "sunColor": (1.0, 1.0, 1.0), "dayLight": 1.0,
                     "sunLightLevel": max(0.001, alpha),
                     "vhBlockBrightness": float(max(floor, grey) if dynamic else grey),
                     "vhLevel0Grey": float(grey), "vhLightContrast": 1.05 if dynamic else 1.0,
                     "vhLightTile": (0.0, 0.0), "vhLightTexel": (8.0, 8.0)}.items():
            gl.uniform(prog, k, v)
        gl.uniform(prog, "lightAmbientColor", 1, integer=True)
        gl.uniform(prog, "lightDayBoost", 0, integer=True)
        gl.uniform(prog, "blockLightEnabled", 1 if lamp is not None else 0, integer=True)
        texel = list(lamp or (0.0, 0.0, 0.0)) + [1.0]
        return gl.render_target(prog, 1, 1, [("blockLightTiles", 2048, 1, texel * 2048)])[2][:3]

    worst, cases = 0.0, 0
    for ambient in [(0.04, 0.05, 0.09), (0.3, 0.35, 0.6), (0.9, 0.6, 0.3), (1, 1, 1), (0.01, 0.01, 0.02)]:
        for alpha in [31 / 255, 203 / 255, 206 / 255, 1.0]:
            for grey in [0.0, 3 / 255, 10 / 255]:
                for floor in [0.0, 0.3, 0.6, 1.0]:
                    for dynamic in [True, False]:
                        want = vanilla(ambient, alpha, grey, floor, dynamic)
                        if want is None:
                            continue
                        got = render(ambient, alpha, grey, floor, dynamic)
                        worst = max(worst, max(abs(p - w) / max(1e-3, abs(w)) for p, w in zip(got, want)))
                        cases += 1
    print(f"sky light against applyLight: {cases} cases, worst relative error {worst:.2e}")
    assert worst < 1e-4, "the sky light should be vanilla's"

    black = render((0, 0, 0), 203 / 255, 0.0, 1.0, True)
    print(f"black sky, no grey, minbrightness 1: {black}")
    assert black == [0.0, 0.0, 0.0], "a zero mix weight should be finite black"

    night, grey = (0.04, 0.05, 0.09), 3 / 255
    sky = render(night, 203 / 255, grey, 1.0, True)
    sky_ratio = sky[2] / sky[0]
    print(f"night at minbrightness 1: {[round(x, 4) for x in sky]}, blue/red {sky_ratio:.3f}")
    assert 1.2 < sky_ratio < 1.3, "a raised night should be near-neutral, as vanilla's"
    at_zero = render(night, 203 / 255, grey, 1.0, True, lamp=(0.0, 0.0, 0.0))
    assert max(abs(a - b) for a, b in zip(at_zero, sky)) < 1e-6, "an unlit lamp texel should leave the sky light"

    last, jump = sky_ratio, 0.0
    for step in range(1, 101):
        level = step / 100 * 0.02
        lit = render(night, 203 / 255, grey, 1.0, True, lamp=(level * 1.4, level * 1.0, level * 0.6))
        ratio = lit[2] / lit[0]
        jump = max(jump, abs(ratio - last))
        last = ratio
    print(f"lamp light 0..0.02 fading into that night: largest blue/red step {jump:.4f}")
    assert jump < 0.01, "a fading lamp should fade into the sky light, without a rim"

    dark = render(night, 203 / 255, grey, 0.0, True)
    torch = render(night, 203 / 255, grey, 0.0, True, lamp=(0.7, 0.5, 0.3))
    print(f"a bright lamp on a default night: {[round(x, 4) for x in dark]} -> {[round(x, 4) for x in torch]}")
    assert sum(torch) > 5 * sum(dark) and torch[0] > torch[2], "a bright lamp should light the ground in its own colour"
    print("sky light checks passed")
finally:
    gl.close()
