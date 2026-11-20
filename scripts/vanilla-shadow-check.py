"""Compile lodvanillashadow and check its shading in a hidden OpenGL context; the game is not run.

Usage: python scripts/vanilla-shadow-check.py --game GAME
"""
import argparse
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

gl = h.GL(game)
try:
    program = gl.program((shaders / "lodvanillashadow.vsh").read_text(), (shaders / "lodvanillashadow.fsh").read_text())
    print("compiled and linked")
    gl.fn("UseProgram", None, h.C.c_uint)(program)
    identity = [1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1.]
    # World = (100 * ndc.x, -10, 0): eight receivers 10 blocks below a camera at Y 100, x -87..87.
    inv_view = [100., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., -10., 0., 1.]
    for name, value in {"invProjection": identity, "invView": inv_view, "cameraY": 100.,
                        "sunPosition": (0.9, 0.3, 0.0), "vhDirectShadow": 0.6,
                        "vhShadowWrap": (4096., 4096.), "vhShadowSpan": 8192., "vhShadowReach": 4096.,
                        "vhSmallShadowShare": 0., "vhFineShadowWrap": (1024., 1024.),
                        "vhFineShadowSpan": 2048., "vhFineShadowReach": 1024.}.items():
        gl.uniform(program, name, value)

    def heights(wall, ground):
        # 64 texels over 8192 blocks, texel i from world x = -4096 + 128 i: a wall at x 256..640.
        return [((wall if 34 <= i < 37 else ground) / 4096.) for i in range(64) for _ in range(4)]

    def shade(vanilla_range, wall=400., ground=90.):
        gl.fn("UseProgram", None, h.C.c_uint)(program)
        gl.uniform(program, "vanillaShadowRange", vanilla_range)
        data = heights(wall, ground)
        out = gl.render_target(program, 8, 1, [
            ("sceneDepth", 8, 1, [0.5, 0., 0., 0.] * 8),
            ("vhShadowHeights", 64, 1, data),
            ("vhFineShadowHeights", 64, 1, data),
        ])[2]
        # A discarded pixel keeps the clear (alpha 0): the game's pixel is left as it was.
        return [out[i * 4] if out[i * 4 + 3] == 1. else 1. for i in range(8)]

    open_ground = shade(0.)
    print("no game shadows:        ", [round(v, 3) for v in open_ground])
    assert all(abs(v - 0.4) < 1e-4 for v in open_ground), "a wall toward the sun shades open ground by the strength"
    held = shade(1000.)
    print("wall in game's map:     ", [round(v, 3) for v in held])
    assert all(v == 1. for v in held), "an occluder the game's far shadow map holds is left to the game"
    beyond = shade(200.)
    print("wall past game's map:   ", [round(v, 3) for v in beyond])
    assert all(abs(v - 0.4) < 1e-4 for v in beyond), "an occluder past the game's far shadow map still shades"
    covered = shade(0., ground=130.)
    print("receivers under cover:  ", [round(v, 3) for v in covered])
    assert all(v == 1. for v in covered), "ground with land well above it (caves, rooms) is left alone"
    flat = shade(0., wall=90.)
    print("no wall:                ", [round(v, 3) for v in flat])
    assert all(v == 1. for v in flat), "open ground with nothing toward the sun is left alone"
    print("all vanilla shadow fixtures passed")
finally:
    gl.close()
