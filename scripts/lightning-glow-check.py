"""Usage: python scripts/lightning-glow-check.py REPO GAME

Compile distant terrain's ground-glow block (lodsurfacefinish.fsh) in OpenGL and render test pixels.

A flat quad in world space faces the camera; its pixels carry worldPos and yLevel like the terrain
shader's. One bolt spot. Checks: facing toward the bolt is brighter than facing away; a hill in the
land height map between the bolt and the ground removes the bolt's light.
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
start = finish.index("    if (vhGroundFlashCount > 0)")
end = finish.index("    // Vanilla's own two water surface terms")
block = finish[start:end]
inputs = (inc / "lodfragmentinputs.fsh").read_text()
decls = [l for l in inputs.splitlines() if l.startswith("uniform ") and any(
    n in l for n in ("vhGroundFlash", "vhFlashShadows", "vhShadowHeights", "vhShadowWrap", "vhShadowSpan", "vhShadowReach"))]

vertex = """#version 330 core
uniform vec3 cornerA;
uniform vec3 cornerB;
uniform vec3 cornerC;
uniform float cameraY;
out vec4 worldPos;
out float yLevel;
void main() {
    vec2 c = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
    vec3 p = cornerA + (cornerB - cornerA) * c.x * 0.5 + (cornerC - cornerA) * c.y * 0.5;
    worldPos = vec4(p, 1.0);
    yLevel = p.y + cameraY;
}
"""
fragment = "\n".join(["#version 330 core", "in vec4 worldPos;", "in float yLevel;", *decls,
                      "layout(location = 0) out vec4 outColor;",
                      "void main() {", "    vec3 albedo = vec3(1.0);", "    vec4 terraColor = vec4(0.0, 0.0, 0.0, 1.0);",
                      block, "    outColor = terraColor;", "}"])

gl = h.GL(game)
try:
    prog = gl.program(vertex, fragment)
    print("compiled and linked the ground glow block")

    def render(a, b, c, land, bolt_y=150.0, bolt_z=300.0):
        gl.fn("UseProgram", None, h.C.c_uint)(prog)
        for k, v in {"cornerA": a, "cornerB": b, "cornerC": c, "cameraY": 100.0,
                     "vhGroundFlashColour": (1.0, 1.0, 1.0), "vhShadowWrap": (4096.0, 4096.0),
                     "vhShadowSpan": 8192.0, "vhShadowReach": 4096.0}.items():
            gl.uniform(prog, k, v)
        gl.uniform(prog, "vhGroundFlashes", (0.0, bolt_z, 400.0, 1.0))
        gl.uniform(prog, "vhGroundFlashSource", (bolt_y, 1.0))
        gl.uniform(prog, "vhGroundFlashCount", 1, integer=True)
        gl.uniform(prog, "vhFlashShadows", 1, integer=True)
        # 64 texels across 8192 blocks: texel i covers x = i * 128 - 4096 + ... ; fill one row band.
        data = [land(i) / 4096.0 for i in range(64) for _ in range(4)]
        out = gl.render_target(prog, 4, 4, [("vhShadowHeights", 64, 1, data)])[2]
        return out[0]

    flat = lambda i: 0.0
    # The camera sees the wall's near face (toward -z): a bolt on the camera's side lights it, one behind does not.
    toward = render((-2, -5, 100), (2, -5, 100), (-2, -1, 100), flat, bolt_y=95.0, bolt_z=20.0)
    away = render((-2, -5, 100), (2, -5, 100), (-2, -1, 100), flat, bolt_y=95.0, bolt_z=180.0)
    print(f"wall toward the bolt {toward:.3f}, away {away:.3f}")
    assert toward > away * 2, "a wall facing the bolt should be clearly brighter"

    ground = lambda hill: render((-2, -10, 100), (2, -10, 100), (-2, -10, 96), hill)
    open_ground = ground(flat)
    # The height map row is sampled at z too; texel index from x only, so a hill everywhere along x
    # between the pixel and the bolt: make every texel a 400-high hill except the receiver's own.
    blocked = ground(lambda i: 400.0)
    print(f"ground in the open {open_ground:.3f}, behind a hill {blocked:.3f}")
    assert open_ground > 0.05 and blocked < open_ground * 0.2, "a hill should hold the bolt's light back"
    print("ground glow block checks passed")
finally:
    gl.close()
