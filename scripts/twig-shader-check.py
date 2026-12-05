"""Usage: python scripts/twig-shader-check.py REPO GAME

Compile and link every terrain program (lodterrain*: the unpacked ones too, since 0.5.4-dev.38
broke lodterrain with a packed-only name and this check compiled only the packed), includes expanded once each as
the game does, in a hidden OpenGL context from the game's Lib/glfw3.dll; no game process starts.
Then render the fruit tree twig cards' vhTwigVertex (lodsubblock.vsh, 0.5.4-dev.38) for every card,
eight world positions and eyes on both sides, and compare each corner and its picture's u, v with
BlockEntityFruitTreeFoliage.CopyRndSticksMesh and GameMath.MurmurHash3Mod, transcribed below from
the decompiled game, on LodFruitTwigs' table (which TwigChecks holds to the game's own shapes).
"""
import ctypes as C
import importlib.util
import math
import re
import struct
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


gl = h.GL(game)
try:
    version = C.c_char_p(gl.fn("GetString", C.c_char_p, C.c_uint)(0x1F02)).value
    print("OpenGL", version.decode(), "/", gl.fn("GetString", C.c_char_p, C.c_uint)(0x1F01).decode())

    # 1. Every terrain program compiles and links.
    names = sorted({p.stem for p in (ours / "shaders").glob("lodterrain*.vsh")})
    for name in names:
        vsh = expand((ours / "shaders" / (name + ".vsh")).read_text())
        fsh = expand((ours / "shaders" / (name + ".fsh")).read_text())
        try:
            gl.program(vsh, fsh)
            print(f"  {name}: compiled and linked")
        except AssertionError as e:
            print(f"  {name}: FAILED\n{str(e)[:3000]}")
            raise

    # 2. vhTwigVertex against vanilla's CopyRndSticksMesh, transcribed.
    sub = (ours / "shaderincludes/lodsubblock.vsh").read_text()
    twig = sub[sub.index("// Fruit tree twig cards"):]
    cs = (repo / "VintageHorizons/src/Lod/LodFruitTwigs.cs").read_text()
    table = cs[cs.index("static readonly float[,] Static ="):]
    table = table[:table.index("};")]
    rows = [[float(v.strip().rstrip("f")) for v in r.split(",")] for r in re.findall(r"\{([^{}]*)\}", table)]
    assert len(rows) == 15

    def i32(v):
        v &= 0xFFFFFFFF
        return v - (1 << 32) if v >= 1 << 31 else v

    def rotl(x, r):
        x &= 0xFFFFFFFF
        return ((x << r) | (x >> (32 - r))) & 0xFFFFFFFF

    def murmur(x, y, z):  # GameMath.MurmurHash3, decompiled 1.22.7
        def step(hh, v):
            return i32(rotl((hh ^ (rotl(i32(v * -862048943), 15) * 461845907)) & 0xFFFFFFFF, 13) * 5 + -430675100)
        hh = step(step(step(0x90, x), y), z) & 0xFFFFFFFF
        hh ^= 3
        hh = ((hh ^ (hh >> 16)) * 2246822507) & 0xFFFFFFFF
        hh = ((hh ^ (hh >> 13)) * 3266489909) & 0xFFFFFFFF
        return i32(hh ^ (hh >> 16))

    def mod(k, n):  # GameMath.Mod: C# remainder then +n
        r = int(math.fmod(k, n))
        return r if r >= 0 else r + n

    def hm(x, y, z):
        return mod(murmur(x, y, z), 100)

    def corner(code, c, x, y, z):  # BlockEntityFruitTreeFoliage.CopyRndSticksMesh
        d = code // 3
        p = rows[code][c * 5:c * 5 + 3]
        n1 = (hm(x, y, z) - 50) / 500
        n2 = (hm(x, -y, z) - 50) / 500
        n3 = (hm(x, y, -z) - 50) / 500
        n4 = (hm(-x, -y, z) - 50) / 150
        n5 = (hm(-x, -y, -z) - 50) / 150
        n6, n7 = n4, n5
        if d == 1:
            o = (0.5, 0.25, 1.3125); n6 = -n4
        elif d == 2:
            n6 = n5; n7 = -n4; o = (-0.3125, 0.25, 0.5)
        elif d == 3:
            o = (0.5, 0.25, -0.3125)
        elif d == 4:
            o = (1.3125, 0.25, 0.5); n6 = 0.0; n7 = n4
        else:
            o = (0.5, 0.0, 0.5); n2 = 0.0
        q = (p[0] + n1 - o[0], p[1] + n2 - o[1], p[2] + n3 - o[2])
        sx, cx, sz, cz = math.sin(n6), math.cos(n6), math.sin(n7), math.cos(n7)
        return (o[0] + cz * q[0] - sz * q[1],
                o[1] + cx * sz * q[0] + cx * cz * q[1] - sx * q[2],
                o[2] + sx * sz * q[0] + sx * cz * q[1] + cx * q[2])

    def sub3(a, b): return tuple(u - v for u, v in zip(a, b))

    def cross(a, b): return (a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0])

    def dot(a, b): return sum(u * v for u, v in zip(a, b))

    positions = [(0, 0, 0), (512012, 118, 511988), (-37, 90, 41), (1, 255, -1), (99999, 3, -99999),
                 (-2147483, 7, 2147483), (31, 100, 5), (-512000, 64, -511999)]
    cell = (5.0, 100.0, 9.0)
    cases = []
    for code in range(15):
        if code % 3 == 2 and code < 3:
            continue
        for b in positions:
            for lc in range(4):
                for eye in [(-30.0, -90.0, -20.0), (40.0, -120.0, 50.0), (-3.0, -101.0, 2.0), (12.0, -95.0, -30.0)]:
                    cases.append((code, lc, b, eye))

    fragment = "\n".join([
        "#version 330 core",
        twig,
        "uniform sampler2D caseA;", "uniform sampler2D caseB;",
        "layout(location = 0) out vec4 outPos;", "layout(location = 1) out vec4 outUv;",
        "void main() {",
        "    ivec2 at = ivec2(gl_FragCoord.xy);",
        "    vec4 a = texelFetch(caseA, at, 0);",
        "    vec4 b = texelFetch(caseB, at, 0);",
        "    vec2 uv;",
        "    vec3 p = vhTwigVertex(uint(a.x), uint(a.y), b.yzw, vec3(5.0, 100.0, 9.0),"
        " ivec3(int(a.z), int(a.w), int(b.x)), uv);",
        "    outPos = vec4(p, 1.0);",
        "    outUv = vec4(uv, 0.0, 1.0);",
        "}"])
    vertex = """#version 330 core
void main() {
    vec2 c = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
}
"""
    prog = gl.program(vertex, fragment)
    print("compiled and linked the twig functions alone")
    width = 256
    height = (len(cases) + width - 1) // width
    A = [0.0] * (width * height * 4)
    B = [0.0] * (width * height * 4)
    for i, (code, lc, b, eye) in enumerate(cases):
        A[i * 4:i * 4 + 4] = [code, lc, b[0], b[1]]
        B[i * 4:i * 4 + 4] = [b[2], eye[0], eye[1], eye[2]]
    gl.fn("UseProgram", None, C.c_uint)(prog)
    _, _, (pos, uvs) = gl.render_target(prog, width, height, [("caseA", width, height, A), ("caseB", width, height, B)],
                                         outputs=2)
    worst, flips, bad = 0.0, 0, 0
    for i, (code, lc, b, eye) in enumerate(cases):
        cs4 = [corner(code, c, *b) for c in range(4)]
        n = cross(sub3(cs4[1], cs4[0]), sub3(cs4[3], cs4[0]))
        to_eye = tuple(-(e + cl + c) for e, cl, c in zip(eye, cell, cs4[0]))
        facing = dot(n, to_eye) >= 0
        c = lc if facing else (4 - lc) % 4
        flips += 0 if facing else 1
        want = tuple(cl + v for cl, v in zip(cell, cs4[c]))
        want_uv = (1.0 if c < 2 else 0.0, 1.0 if c in (0, 3) else 0.0)
        got = pos[i * 4:i * 4 + 3]
        err = max(abs(g - w) for g, w in zip(got, want))
        worst = max(worst, err)
        if (uvs[i * 4], uvs[i * 4 + 1]) != want_uv:
            bad += 1
            if bad < 5:
                print("uv mismatch", code, lc, b, eye, uvs[i * 4:i * 4 + 2], want_uv)
    print(f"twig vertices against vanilla: {len(cases)} cases ({flips} seen from behind), "
          f"worst {worst:.2e} blocks, {bad} picture corners wrong")
    assert worst < 2e-4 and bad == 0
    assert 0 < flips < len(cases)
    print("twig shader checks passed")
finally:
    gl.close()
