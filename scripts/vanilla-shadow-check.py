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

gl = h.GL(game)
try:
    program = gl.program((shaders / "lodvanillashadow.vsh").read_text(), (shaders / "lodvanillashadow.fsh").read_text())
    print("compiled and linked")

    identity = [1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1.]
    # World = (100 ndc.x, -10, 100 ndc.y): flat ground 10 blocks below a camera at Y 100.
    inv_view = [100., 0., 0., 0., 0., 0., 100., 0., 0., 0., 0., 0., 0., -10., 0., 1.]
    def shade(direct=0.6, wall=400., ground=90., game_range=0., game_intensity=1., small=0., fine=None):
        gl.fn("UseProgram", None, C.c_uint)(program)
        for name, value in {"invProjection": identity, "invView": inv_view, "cameraY": 100.,
                            "sunPosition": (0.9, 0.3, 0.0), "vhDirectShadow": direct,
                            "vhShadowWrap": (4096., 4096.), "vhShadowSpan": 8192., "vhShadowReach": 4096.,
                            "vhSmallShadowShare": small, "vhFineShadowWrap": (1024., 1024.),
                            "vhFineShadowSpan": 2048., "vhFineShadowReach": 1024.,
                            "vhVanillaShadowRange": game_range, "vhVanillaShadowIntensity": game_intensity}.items():
            gl.uniform(program, name, value)
        # 64 texels over 8192 blocks, texel i from world x = -4096 + 128 i: a wall at x 256..640.
        data = [((wall if 34 <= i < 37 else ground) / 4096.) for i in range(64) for _ in range(4)]
        out = gl.render_target(program, 8, 8, [
            ("sceneDepth", 8, 8, [0.5, 0., 0., 0.] * 64),
            ("vhShadowHeights", 64, 1, data),
            ("vhFineShadowHeights", 64, 1, [fine / 4096.] * 256 if fine else data),
        ])[2]
        # A discarded pixel keeps the clear (alpha 0): the game's pixel is left as it was.
        return [out[i * 4] if out[i * 4 + 3] == 1. else 1. for i in range(64)]

    def report(name, values, expected, message):
        print(f"{name:<34} min {min(values):.3f} max {max(values):.3f}  expected {expected:.3f}")
        assert all(abs(v - expected) < 2e-3 for v in values), message

    # The pixel is multiplied by the shadow alone: 1 - 0.6 under a wall that hides the sun.
    report("no game shadows", shade(), 0.4, "a wall toward the sun brings open ground down by the strength")
    report("inside the game's shadow reach", shade(game_range=1000.), 1.0,
           "where the game draws its own shadows, terrain shadows give way to them")
    report("game's shadows faded by a low sun", shade(game_range=1000., game_intensity=0.), 0.4,
           "when the game fades its own shadows out, terrain shadows take over")
    report("past the game's shadow reach", shade(game_range=20.), 0.4,
           "past the game's reach terrain shadows carry on over its ground")
    report("deep under land", shade(ground=130.), 1.0, "ground far below the land above it (caves) is left alone")
    report("no wall", shade(wall=90.), 1.0, "open ground with nothing toward the sun is left alone")
    # Tall tree tops everywhere on the fine map (far above the ray), and no hill on the coarse one.
    report("trees, no game shadows", shade(wall=90., small=1., fine=200.), 0.4,
           "small shadows shade where the game draws none")
    report("trees inside the game's reach", shade(wall=90., small=1., fine=200., game_range=200.), 1.0,
           "small shadows give way completely wherever the game draws any shadows")
    report("trees past the game's reach", shade(wall=90., small=1., fine=200., game_range=10.), 0.4,
           "small shadows come back past the game's range")
    print("all vanilla shadow fixtures passed")
finally:
    gl.close()
