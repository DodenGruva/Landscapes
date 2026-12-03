"""Usage: python scripts/tile-selector-check.py REPO GAME

Run the band shader's tile selector (vhModSigned, vhModInt and vhTileSelector from
lodterrainbody.fsh) on the GPU and compare every answer with the game's
BakedCompositeTexture.GetTiledTexturesSelector, transcribed below from the decompiled 1.22.7
API, followed by GameMath.Mod over the tile count as CubeTesselator takes it.

GLSL leaves % on a negative operand undefined, so the cases lean on negative intermediates:
negative world positions, the top's -z at positive ones, every face side and texture turn, and
widths that are not powers of two. The C# checks hold the same transcription to the game's own
method; this holds the compiled shader to it.
"""
import importlib.util
import random
import re
import sys
from pathlib import Path

repo = Path(sys.argv[1])
game = Path(sys.argv[2])
spec = importlib.util.spec_from_file_location("harness", repo / "scripts" / "rain-curtain-check.py")
h = importlib.util.module_from_spec(spec)
spec.loader.exec_module(h)

body = (repo / "VintageHorizons/assets/dodenslandscapes/shaderincludes/lodterrainbody.fsh").read_text(encoding="utf-8")


def function(name):
    start = re.search(r"^\w+ " + name + r"\(", body, re.M).start()
    depth, at = 0, body.index("{", start)
    while True:
        depth += {"{": 1, "}": -1}.get(body[at], 0)
        at += 1
        if depth == 0:
            return body[start:at]


helpers = "\n".join(function(n) for n in ("vhModSigned", "vhModInt", "vhTileSelector"))

vertex = """#version 330 core
void main() {
    vec2 c = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
}
"""
fragment = """#version 330 core
uniform sampler2D cases;
out vec4 outColor;
""" + helpers + """
void main() {
    int i = int(gl_FragCoord.x);
    vec4 a = texelFetch(cases, ivec2(2 * i, 0), 0);
    vec4 b = texelFetch(cases, ivec2(2 * i + 1, 0), 0);
    int count = int(b.y);
    int selector = vhTileSelector(int(a.x), ivec3(int(a.y), int(a.z), int(a.w)), int(b.x), count, int(b.z));
    outColor = vec4(float(vhModInt(selector, count)), 0.0, 0.0, 1.0);
}
"""


def game_selector(side, x, y, z, width, count, turn):
    n = count // width
    a, b, c = {0: (x, z, y), 1: (z, -x, y), 2: (-x, z, y), 3: (-z, -x, y), 4: (x, y, z), 5: (x, y, -z)}[side]
    if turn == 0:
        return (-a + b) % width + width * ((-c) % n)
    if turn == 1:
        return (c + b) % width + width * (a % n)
    if turn == 2:
        return (a + b) % width + width * (c % n)
    if turn == 3:
        return (-c + b) % width + width * ((-a) % n)
    return 0


rng = random.Random(20261203)
cases = []
for width, count in ((4, 16), (3, 9), (3, 12), (5, 10)):
    for turn in range(4):
        for side in range(6):
            for _ in range(40):
                far = rng.random() < 0.5
                span = 3_000_000 if far else 40
                cases.append((side, rng.randint(-span, span), rng.randint(-64, 1024),
                              rng.randint(-span, span), width, count, turn))
data = []
for side, x, y, z, width, count, turn in cases:
    data += [float(side), float(x), float(y), float(z), float(width), float(count), float(turn), 0.0]

gl = h.GL(game)
try:
    prog = gl.program(vertex, fragment)
    gl.fn("UseProgram", None, h.C.c_uint)(prog)
    _, _, pixels = gl.render_target(prog, len(cases), 1, [("cases", 2 * len(cases), 1, data)])
    wrong = []
    for i, case in enumerate(cases):
        got = int(round(pixels[i * 4]))
        want = game_selector(*case) % case[5]
        if got != want:
            wrong.append((case, got, want))
    negative = sum(1 for c in cases if c[1] < 0 or c[3] < 0)
    print(f"{len(cases) - len(wrong)} of {len(cases)} tiles match the game on the GPU "
          f"({negative} at negative positions; widths 4, 3, 5; all sides and turns)")
    for case, got, want in wrong[:10]:
        print("  MISMATCH", case, "shader", got, "game", want)
    sys.exit(1 if wrong else 0)
finally:
    gl.close()
