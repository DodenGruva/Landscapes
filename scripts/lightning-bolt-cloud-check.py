"""Compile the real lodlightningbolt.fsh in OpenGL and check how cloud hides a bolt point.
Usage: python scripts/lightning-bolt-cloud-check.py REPO GAME

No game process is started. Checks (dev.98): a bolt under the cloud is whole, inside it as see-through as the
cloud pass draws that cloud, behind nearer cloud dimmed by it, and nothing hidden without a cloud map."""
import importlib.util
import sys
from pathlib import Path

repo, game = Path(sys.argv[1]), Path(sys.argv[2])
spec = importlib.util.spec_from_file_location("harness", repo / "scripts" / "rain-curtain-check.py")
h = importlib.util.module_from_spec(spec)
spec.loader.exec_module(h)

fragment = (repo / "VintageHorizons/assets/dodenslandscapes/shaders/lodlightningbolt.fsh").read_text()
vertex = """#version 330 core
uniform vec3 testPoint;
out vec3 boltPosition;
out float boltAcross;
out float boltLight;
void main() {
    vec2 c = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    gl_Position = vec4(c * 2.0 - 1.0, 0.0, 1.0);
    boltPosition = testPoint;
    boltAcross = 0.0;
    boltLight = 1.0;
}
"""
IDENTITY = [1.0, 0, 0, 0, 0, 1.0, 0, 0, 0, 0, 1.0, 0, 0, 0, 0, 1.0]


def cloud_map(cell):
    # 4 x 4 tiles of 50 blocks from (-100, -100) camera-relative; cell(i, j) -> (r, g, b, a).
    return [v for j in range(4) for i in range(4) for v in cell(i, j)]


gl = h.GL(game)
try:
    prog = gl.program(vertex, fragment)
    print("compiled and linked lodlightningbolt.fsh")

    def shown(point, cell, hides=1):
        gl.fn("UseProgram", None, h.C.c_uint)(prog)
        for k, v in {"boltColour": (1.0, 1.0, 1.0), "cloudOrigin": (-100.0, -100.0), "cloudTileBlocks": 50.0,
                     "cloudLevel": 200.0, "cameraY": 100.0, "testPoint": point}.items():
            gl.uniform(prog, k, v)
        gl.uniform(prog, "invProjection", IDENTITY)
        gl.uniform(prog, "invView", IDENTITY)
        gl.uniform(prog, "cloudHides", hides, integer=True)
        out = gl.render_target(prog, 2, 2, [("sceneDepth", 1, 1, [1.0, 1.0, 1.0, 1.0]),
                                            ("cloudMap", 4, 4, cloud_map(cell))])[2]
        return out[0] / 2.0  # core 1.7 + glow 0.3 at the ribbon's middle, air 1 this close

    everywhere = lambda i, j: (1.0, 0.0, -0.5, 2.0)  # underside at 175, top at 300
    below = shown((0.0, 50.0, 60.0), everywhere)
    inside = shown((0.0, 100.0, 60.0), everywhere)
    deep = shown((0.0, 160.0, 60.0), everywhere)
    off = shown((0.0, 160.0, 60.0), everywhere, hides=0)
    print(f"under the cloud {below:.3f}, 25 blocks inside {inside:.3f}, 85 inside {deep:.3f}, map off {off:.3f}")
    assert abs(below - 1.0) < 0.02, "a bolt under the cloud is not dimmed"
    import math
    # Optical depth = cover x path inside the slab / 50: the path above y 175 on the line to the point.
    expect = lambda y, z: math.exp(-math.hypot(y, z) * (y - 75.0) / y / 50.0)
    assert abs(inside - expect(100.0, 60.0)) < 0.05, "a little way in, as see-through as the cloud pass draws it"
    assert abs(deep - expect(160.0, 60.0)) < 0.05 and deep < inside, "deeper in, fainter"
    assert abs(off - 1.0) < 0.02, "without a cloud map nothing is hidden"

    # A wall of cloud reaching the ground only in the tiles z 0..50 (j = 2).
    wall = lambda i, j: (1.0, 0.0, -4.0, 2.0) if j == 2 else (0.0, 0.0, 0.0, 0.0)
    behind = shown((0.0, 10.0, 90.0), wall)
    clear_side = shown((0.0, 10.0, -60.0), wall)
    print(f"behind a cloud wall {behind:.3f}, on the clear side {clear_side:.3f}")
    assert abs(behind - math.exp(-math.hypot(10.0, 90.0) * 50.0 / 90.0 / 50.0)) < 0.06, "nearer cloud stands in front of the bolt"
    assert abs(clear_side - 1.0) < 0.02, "with no cloud between, the bolt is whole"
    print("bolt cloud checks passed")
finally:
    gl.close()
