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

    def shadow_box(half_width):
        """The game's far shadow map as a box: x and z within half_width of the camera land inside."""
        scale = 0.5 / half_width
        return [scale, 0., 0., 0., 0., 0., 0., 0., 0., scale, 0., 0., 0.5, 0.5, 0.5, 1.]

    def shade(direct=0.6, wall=400., ground=90., game_range=0., game_intensity=1., box=1000.,
              small=0., fine=None, mask=None, cloud=None):
        gl.fn("UseProgram", None, C.c_uint)(program)
        for name, value in {"invProjection": identity, "invView": inv_view, "cameraY": 100.,
                            "sunPosition": (0.9, 0.3, 0.0), "vhDirectShadow": direct,
                            "vhShadowWrap": (4096., 4096.), "vhShadowSpan": 8192., "vhShadowReach": 4096.,
                            "vhSmallShadowShare": small, "vhFineShadowWrap": (1024., 1024.),
                            "vhFineShadowSpan": 2048., "vhFineShadowReach": 1024.,
                            "vhVanillaShadowRange": game_range, "vhVanillaShadowIntensity": game_intensity,
                            "vhVanillaShadowMatrix": shadow_box(box), "vhCameraInChunk": (16., 16.),
                            # The cloud grid's texel 0 a thousand blocks away; a 64-tile projection.
                            "vhCloudProjection": (0., 0., 1. / 64., 0.), "vhCloudOrigin": (-1000., -1000.),
                            "vhCloudLevel": 200., "vhCloudTileSize": 50.}.items():
            gl.uniform(program, name, value)
        # A 1-wide mask, 16 chunks tall, over every chunk: drawn or not as asked.
        for name, value in {"vhMaskReady": 0 if mask is None else 1, "maskMinX": -1000, "maskMinZ": -1000,
                            "maskWidth": 2000, "maskDepth": 2000, "maskCapacity": 1, "maskVerticalChunks": 16,
                            "vhCameraChunkX": 0, "vhCameraChunkZ": 0, "vhShadowSplitDebug": 0,
                            "vhCloudFade": 0 if cloud is None else 1, "vhCloudShadowBoundsReady": 0}.items():
            gl.uniform(program, name, value, integer=True)
        # 64 texels over 8192 blocks, texel i from world x = -4096 + 128 i: a wall at x 256..640.
        data = [((wall if 34 <= i < 37 else ground) / 4096.) for i in range(64) for _ in range(4)]
        out = gl.render_target(program, 8, 8, [
            ("sceneDepth", 8, 8, [0.5, 0., 0., 0.] * 64),
            ("vhShadowHeights", 64, 1, data),
            ("vhFineShadowHeights", 64, 1, [fine / 4096.] * 256 if fine else data),
            ("readinessMask", 1, 16, [1. if mask else 0., 0., 0., 0.] * 16),
            ("vhCloudShadowBounds", 1, 1, [-1.25, 11., 0., 0.]),
            ("vhCloudShadowProjection", 2, 2, [cloud or 0., 0., 0., 0.] * 4),
        ])[2]
        # A discarded pixel keeps the clear (alpha 0): the game's pixel is left as it was.
        return [out[i * 4] if out[i * 4 + 3] == 1. else 1. for i in range(64)]

    def report(name, values, expected, message):
        print(f"{name:<38} min {min(values):.3f} max {max(values):.3f}  expected {expected:.3f}")
        assert all(abs(v - expected) < 2e-3 for v in values), message

    # The pixel is multiplied by the shadow alone: 1 - 0.6 under a wall that hides the sun.
    report("no game shadows", shade(), 0.4, "a wall toward the sun brings open ground down by the strength")
    report("wall in the game's map", shade(game_range=1000.), 1.0,
           "a caster the game's shadow map holds is the game's to shade")
    report("wall outside the game's map", shade(game_range=1000., box=200.), 0.4,
           "a caster outside the game's shadow map is ours, right up to the player")
    report("wall in a chunk the game does not draw", shade(game_range=1000., mask=False), 0.4,
           "a caster in a chunk the game does not draw is ours, inside its map's box or not")
    report("wall in a chunk the game draws", shade(game_range=1000., mask=True), 1.0,
           "a caster in a chunk the game draws, inside its box, is the game's")
    report("game's shadows faded by a low sun", shade(game_range=1000., game_intensity=0.), 0.4,
           "when the game fades its own shadows out, every caster is ours")
    report("ground past the game's shadow reach", shade(game_range=20.), 0.4,
           "ground the game's shadow does not reach takes every caster from us")
    report("deep under land", shade(ground=130.), 1.0, "ground far below the land above it (caves) is left alone")
    report("no wall", shade(wall=90.), 1.0, "open ground with nothing toward the sun is left alone")
    # Tall tree tops everywhere on the fine map (far above the ray), and no hill on the coarse one.
    report("trees, no game shadows", shade(wall=90., small=1., fine=200.), 0.4,
           "small shadows shade where the game draws none")
    report("trees in the game's map", shade(wall=90., small=1., fine=200., game_range=1000.), 1.0,
           "trees the game's shadow map holds are the game's to shade")
    report("trees outside the game's map", shade(wall=90., small=1., fine=200., game_range=1000., box=20.), 0.4,
           "trees outside the game's shadow map are ours")
    # A cloud between the ground and the sun takes the terrain shadow away by how much of the sun it
    # stops, as on cached terrain: half-blocked leaves 1 - 0.6 * 0.5.
    report("wall under half-blocking cloud", shade(cloud=0.5), 0.7,
           "the cloud at each spot weakens the terrain shadow exactly as cached terrain does")
    report("wall under solid cloud", shade(cloud=1.0), 1.0, "under a cloud hiding the sun there is no terrain shadow")
    print("all vanilla shadow fixtures passed")
finally:
    gl.close()
