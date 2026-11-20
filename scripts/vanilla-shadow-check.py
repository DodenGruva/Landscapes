"""Compile lodvanillashadow and check its shading in a hidden OpenGL context; the game is not run.

Usage: python scripts/vanilla-shadow-check.py --game GAME
"""
import argparse
import ctypes as C
import importlib.util
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--game", type=Path, required=True)
game = parser.parse_args().game
repo = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("harness", repo / "scripts" / "rain-curtain-check.py")
h = importlib.util.module_from_spec(spec)
spec.loader.exec_module(h)
shaders = repo / "VintageHorizons/assets/dodenslandscapes/shaders"

# render_target puts its inputs on units 0-2 and its output on 3, so the game's maps go higher.
FAR_UNIT, NEAR_UNIT = 5, 6

gl = h.GL(game)
try:
    program = gl.program((shaders / "lodvanillashadow.vsh").read_text(), (shaders / "lodvanillashadow.fsh").read_text())
    print("compiled and linked")

    def shadow_map(depth):
        """A 4 x 4 comparison depth map: 0 everywhere reads as shadowed, 1 as lit."""
        texture = gl.make("Textures")
        gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, texture)
        values = (C.c_float * 16)(*([depth] * 16))
        gl.fn("TexImage2D", None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int, C.c_uint, C.c_uint, C.c_void_p)(
            0x0DE1, 0, 0x8CAC, 4, 4, 0, 0x1902, 0x1406, values)
        for key, value in [(0x2801, 0x2601), (0x2800, 0x2601), (0x2802, 0x812F), (0x2803, 0x812F),
                           (0x884C, 0x884E), (0x884D, 0x0203)]:
            gl.fn("TexParameteri", None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, key, value)
        return texture

    lit_map, dark_map = shadow_map(1.0), shadow_map(0.0)
    identity = [1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1.]
    # World = (100 ndc.x, -10, 100 ndc.y): flat ground 10 blocks below a camera at Y 100.
    inv_view = [100., 0., 0., 0., 0., 0., 100., 0., 0., 0., 0., 0., 0., -10., 0., 1.]
    # Shadow space: x and z within a few hundred blocks land inside the map, at depth 0.5.
    to_shadow = [0.001, 0., 0., 0., 0., 0., 0., 0., 0., 0.001, 0., 0., 0.5, 0.5, 0.5, 1.]

    def shade(direct=0.6, wall=400., ground=90., quality=0, game_map=None):
        gl.fn("UseProgram", None, C.c_uint)(program)
        for name, value in {"invProjection": identity, "invView": inv_view, "cameraY": 100.,
                            "sunPosition": (0.9, 0.3, 0.0), "vhDirectShadow": direct,
                            "vhShadowWrap": (4096., 4096.), "vhShadowSpan": 8192., "vhShadowReach": 4096.,
                            "vhSmallShadowShare": 0., "vhFineShadowWrap": (1024., 1024.),
                            "vhFineShadowSpan": 2048., "vhFineShadowReach": 1024.,
                            "toShadowMapSpaceMatrixFar": to_shadow, "toShadowMapSpaceMatrixNear": to_shadow,
                            "shadowRangeFar": 1000., "shadowRangeNear": 1000., "shadowIntensity": 1.,
                            "shadowMapTexelFar": (0.25, 0.25), "shadowMapTexelNear": (0.25, 0.25),
                            "lightPosition": (0.9, 0.3, 0.0)}.items():
            gl.uniform(program, name, value)
        gl.uniform(program, "vanillaShadowQuality", quality, integer=True)
        for name, unit in (("shadowMapFar", FAR_UNIT), ("shadowMapNear", NEAR_UNIT)):
            gl.fn("ActiveTexture", None, C.c_uint)(0x84C0 + unit)
            gl.fn("BindTexture", None, C.c_uint, C.c_uint)(0x0DE1, game_map or lit_map)
            gl.uniform(program, name, unit, integer=True)
        # 64 texels over 8192 blocks, texel i from world x = -4096 + 128 i: a wall at x 256..640.
        data = [((wall if 34 <= i < 37 else ground) / 4096.) for i in range(64) for _ in range(4)]
        out = gl.render_target(program, 8, 8, [
            ("sceneDepth", 8, 8, [0.5, 0., 0., 0.] * 64),
            ("vhShadowHeights", 64, 1, data),
            ("vhFineShadowHeights", 64, 1, data),
        ])[2]
        # A discarded pixel keeps the clear (alpha 0): the game's pixel is left as it was.
        return [out[i * 4] if out[i * 4 + 3] == 1. else 1. for i in range(64)]

    def report(name, values, expected, message):
        print(f"{name:<34} min {min(values):.3f} max {max(values):.3f}  expected {expected:.3f}")
        assert all(abs(v - expected) < 2e-3 for v in values), message

    # Flat ground faces up: the game's face shade is 0.95 there (chunkopaque.vsh's nb).
    report("no game shadow", shade(), 0.4 / 0.95,
           "a wall toward the sun brings open ground down to the strength, from the game's face shade")
    report("game shadow quality 1, map lit", shade(quality=1), 0.4 / 0.95,
           "where the game's map holds nothing, the full shadow is supplied")
    report("game already shades by half", shade(quality=1, game_map=dark_map), 0.4 / 0.5,
           "where the game's map already shades, only the rest is added, never twice")
    report("game darker than ours", shade(direct=0.3, quality=1, game_map=dark_map), 1.0,
           "where the game already drew it darker than our shadow, it is left alone")
    report("deep under land", shade(ground=130.), 1.0, "ground far below the land above it (caves) is left alone")
    report("no wall", shade(wall=90.), 1.0, "open ground with nothing toward the sun is left alone")
    print("all vanilla shadow fixtures passed")
finally:
    gl.close()
