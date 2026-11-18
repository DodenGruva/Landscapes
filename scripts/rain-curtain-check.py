"""Render the shipped rain shader against synthetic weather, depth and cloud maps.

Windows, Python standard library, and the game's Lib/glfw3.dll; no game process is started.
Usage: python scripts/rain-curtain-check.py --game GAME --out notes/rain-curtain
Optional --before FILE renders a previous fragment shader for comparison.
The PNGs are diagnostic scenes, not evidence of the effect's appearance in game.
"""

import argparse
import ctypes as C
import json
import math
from pathlib import Path
import statistics
import struct
import zlib


def png(path, width, height, pixels):
    def chunk(kind, data):
        return struct.pack('>I', len(data)) + kind + data + struct.pack('>I', zlib.crc32(kind + data))
    raw = b''.join(b'\0' + pixels[y * width * 3:(y + 1) * width * 3] for y in reversed(range(height)))
    path.write_bytes(b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, 8, 2, 0, 0, 0))
                     + chunk(b'IDAT', zlib.compress(raw)) + chunk(b'IEND', b''))


class GL:
    def __init__(self, game):
        self.glfw = C.CDLL(str(game / 'Lib' / 'glfw3.dll'))
        self.glfw.glfwInit.restype = C.c_int
        self.glfw.glfwWindowHint.argtypes = [C.c_int, C.c_int]
        self.glfw.glfwCreateWindow.argtypes = [C.c_int, C.c_int, C.c_char_p, C.c_void_p, C.c_void_p]
        self.glfw.glfwCreateWindow.restype = C.c_void_p
        self.glfw.glfwMakeContextCurrent.argtypes = [C.c_void_p]
        self.glfw.glfwDestroyWindow.argtypes = [C.c_void_p]
        self.glfw.glfwGetProcAddress.argtypes = [C.c_char_p]
        self.glfw.glfwGetProcAddress.restype = C.c_void_p
        assert self.glfw.glfwInit(), 'GLFW initialization failed'
        for key, value in [(0x20004, 0), (0x22002, 3), (0x22003, 3), (0x22008, 0x32001)]:
            self.glfw.glfwWindowHint(key, value)
        self.window = self.glfw.glfwCreateWindow(32, 32, b'Rain shader checks', None, None)
        assert self.window, 'Hidden OpenGL context failed'
        self.glfw.glfwMakeContextCurrent(self.window)
        self.cache = {}

    def fn(self, name, result, *args):
        if name not in self.cache:
            address = self.glfw.glfwGetProcAddress(('gl' + name).encode())
            assert address, name
            self.cache[name] = C.CFUNCTYPE(result, *args)(address)
        return self.cache[name]

    def make(self, kind):
        value = C.c_uint()
        self.fn('Gen' + kind, None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(value))
        return value.value

    def program(self, vertex, fragment):
        stages = []
        for kind, source in [(0x8B31, vertex), (0x8B30, fragment)]:
            shader = self.fn('CreateShader', C.c_uint, C.c_uint)(kind)
            string = C.c_char_p(source.encode('ascii'))
            self.fn('ShaderSource', None, C.c_uint, C.c_int, C.POINTER(C.c_char_p), C.c_void_p)(shader, 1, C.byref(string), None)
            self.fn('CompileShader', None, C.c_uint)(shader)
            status = C.c_int()
            self.fn('GetShaderiv', None, C.c_uint, C.c_uint, C.POINTER(C.c_int))(shader, 0x8B81, C.byref(status))
            log = C.create_string_buffer(16384)
            self.fn('GetShaderInfoLog', None, C.c_uint, C.c_int, C.c_void_p, C.c_void_p)(shader, len(log), None, log)
            assert status.value, log.value.decode()
            stages.append(shader)
        program = self.fn('CreateProgram', C.c_uint)()
        for shader in stages:
            self.fn('AttachShader', None, C.c_uint, C.c_uint)(program, shader)
        self.fn('LinkProgram', None, C.c_uint)(program)
        status = C.c_int()
        self.fn('GetProgramiv', None, C.c_uint, C.c_uint, C.POINTER(C.c_int))(program, 0x8B82, C.byref(status))
        log = C.create_string_buffer(16384)
        self.fn('GetProgramInfoLog', None, C.c_uint, C.c_int, C.c_void_p, C.c_void_p)(program, len(log), None, log)
        assert status.value, log.value.decode()
        for shader in stages:
            self.fn('DeleteShader', None, C.c_uint)(shader)
        return program

    def texture(self, width, height, values=None):
        texture = self.make('Textures')
        self.fn('BindTexture', None, C.c_uint, C.c_uint)(0x0DE1, texture)
        for key, value in [(0x2801, 0x2601), (0x2800, 0x2601), (0x2802, 0x812F), (0x2803, 0x812F)]:
            self.fn('TexParameteri', None, C.c_uint, C.c_uint, C.c_int)(0x0DE1, key, value)
        data = (C.c_float * len(values))(*values) if values is not None else None
        self.fn('TexImage2D', None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
                C.c_uint, C.c_uint, C.c_void_p)(0x0DE1, 0, 0x8814, width, height, 0, 0x1908, 0x1406, data)
        return texture

    def uniform(self, program, name, value, integer=False):
        loc = self.fn('GetUniformLocation', C.c_int, C.c_uint, C.c_char_p)(program, name.encode())
        if isinstance(value, list):
            self.fn('UniformMatrix4fv', None, C.c_int, C.c_int, C.c_ubyte, C.POINTER(C.c_float))(
                loc, 1, 0, (C.c_float * 16)(*value))
        elif isinstance(value, tuple):
            self.fn('Uniform' + str(len(value)) + 'f', None, C.c_int, *([C.c_float] * len(value)))(loc, *value)
        elif integer:
            self.fn('Uniform1i', None, C.c_int, C.c_int)(loc, value)
        else:
            self.fn('Uniform1f', None, C.c_int, C.c_float)(loc, value)

    def render(self, program, rain=True, snow=0., cloud=None, end=3000., fall=0., strength=1.,
               camera_x=0., camera_y=200., reverse=False):
        width, height, grid = 512, 192, 200
        self.fn('UseProgram', None, C.c_uint)(program)
        identity = [1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1.]
        if reverse:
            identity[0] = identity[10] = -1.
        self.uniform(program, 'invView', identity)
        # A synthetic pinhole view of a storm 1.5 km away, cloud base 425, camera height 200.
        projection = [end * 0.8, 0., 0., 0., 0., end * 0.18, 0., 0., 0., 0., 1., 0., 0., 0., end, 1.]
        self.uniform(program, 'invProjection', projection)
        for name, value in dict(cameraY=camera_y, cameraNoiseXZ=(camera_x, 0.), rainOrigin=(-5000. - camera_x, -5000.),
                                rainTileBlocks=50., rainWidth=200., cloudOrigin=(-5000. - camera_x, -5000.),
                                cloudTileBlocks=50., cloudWidth=200., cloudLevel=450., shaftStart=96., shaftFade=96.,
                                shaftReach=4600., shaftStrength=strength, rainTone=0.35, seaLevel=110.,
                                rainFall=fall, rainSlant=(0., 0.), rgbaFogIn=(0.7, 0.7, 0.7, 1.), dayLight=1.).items():
            self.uniform(program, name, value)
        self.uniform(program, 'cloudColourOk', 1, integer=True)
        rain_values, clouds = [], []
        for j in range(grid):
            for i in range(grid):
                x, z = -4975. + i * 50., -4975. + j * 50.
                # Reverse scene mirrors the world too, exercising negative traversal steps.
                scene_x, scene_z = (-x, -z) if reverse else (x, z)
                wet = rain and abs(scene_x) < 950. and 1500. <= scene_z < 4000.
                rain_values.extend((0.3 if wet else 0., snow, 0., 0.))
                clouds.extend(cloud(scene_x, scene_z) if cloud else (2. if wet else 0., 0., -0.5, 2.))
        textures = []
        for unit, (name, w, h, data) in enumerate([
            ('sceneDepth', width * 2, height * 2, [0.5, 0., 0., 1.] * (width * height * 4)),
            ('rainTable', grid, grid, rain_values), ('cloudMap', grid, grid, clouds),
            ('cloudColour', grid, grid, [0.6, 0.6, 0.6, 1.] * (grid * grid))]):
            self.fn('ActiveTexture', None, C.c_uint)(0x84C0 + unit)
            textures.append(self.texture(w, h, data))
            self.uniform(program, name, unit, integer=True)
        framebuffer = self.make('Framebuffers')
        self.fn('BindFramebuffer', None, C.c_uint, C.c_uint)(0x8D40, framebuffer)
        self.fn('ActiveTexture', None, C.c_uint)(0x84C0 + 4)
        for attachment in range(2):
            target = self.texture(width, height)
            textures.append(target)
            self.fn('FramebufferTexture2D', None, C.c_uint, C.c_uint, C.c_uint, C.c_uint, C.c_int)(
                0x8D40, 0x8CE0 + attachment, 0x0DE1, target, 0)
        self.fn('DrawBuffers', None, C.c_int, C.POINTER(C.c_uint))(2, (C.c_uint * 2)(0x8CE0, 0x8CE1))
        assert self.fn('CheckFramebufferStatus', C.c_uint, C.c_uint)(0x8D40) == 0x8CD5
        vao = self.make('VertexArrays')
        self.fn('BindVertexArray', None, C.c_uint)(vao)
        self.fn('Viewport', None, C.c_int, C.c_int, C.c_int, C.c_int)(0, 0, width, height)
        self.fn('DrawArrays', None, C.c_uint, C.c_int, C.c_int)(4, 0, 3)
        pixels = (C.c_float * (width * height * 4))()
        self.fn('ReadBuffer', None, C.c_uint)(0x8CE0)
        self.fn('ReadPixels', None, C.c_int, C.c_int, C.c_int, C.c_int, C.c_uint, C.c_uint, C.c_void_p)(
            0, 0, width, height, 0x1908, 0x1406, pixels)
        assert self.fn('GetError', C.c_uint)() == 0, 'OpenGL error'
        self.fn('DeleteTextures', None, C.c_int, C.POINTER(C.c_uint))(len(textures), (C.c_uint * len(textures))(*textures))
        self.fn('DeleteFramebuffers', None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(C.c_uint(framebuffer)))
        self.fn('DeleteVertexArrays', None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(C.c_uint(vao)))
        return width, height, list(pixels)

    def close(self):
        self.glfw.glfwDestroyWindow(self.window)
        self.glfw.glfwTerminate()


def preview(path, result):
    width, height, values = result
    data = bytearray()
    for i in range(width * height):
        y = i // width
        background = 0.62 if y > height / 2 else 0.38
        alpha = values[i * 4 + 3]
        for channel in range(3):
            linear = values[i * 4 + channel] + (1. - alpha) * background
            data.append(round(255 * max(0., min(1., linear)) ** (1. / 2.2)))
    png(path, width, height, data)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--game', type=Path, required=True)
    parser.add_argument('--out', type=Path, required=True)
    parser.add_argument('--before', type=Path)
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=True)
    shaders = Path(__file__).resolve().parents[1] / 'VintageHorizons/assets/dodenslandscapes/shaders'
    gl = GL(args.game)
    try:
        vertex = (shaders / 'lodrainshafts.vsh').read_text()
        program = gl.program(vertex, (shaders / 'lodrainshafts.fsh').read_text())
        # Compile/link the full-resolution composition program too.
        gl.program((shaders / 'lodrainupsample.vsh').read_text(), (shaders / 'lodrainupsample.fsh').read_text())
        current = gl.render(program)
        w, h, values = current
        assert all(math.isfinite(x) and -1e-5 <= x <= 1.00001 for x in values), 'Invalid output'
        assert max(values[3::4]) > 0.3, 'No substantial rain'
        for name, options in [('dry', dict(rain=False)), ('foreground', dict(end=1000.)), ('off', dict(strength=0.))]:
            assert max(gl.render(program, **options)[2][3::4]) == 0., name + ' received rain'
        assert max(values[(h * 15 // 16) * w * 4 + 3::4]) == 0., 'Rain drawn through cloud ceiling'
        # A cloud only one tile wide in depth, before the rain, must attenuate it by exp(-2).
        # This also tests horizontal rays, where a fixed 24-probe march can skip the tile.
        def narrow_cloud(x, z):
            return (2., 0., -0.5, 2.) if 800. <= z < 850. else (0., 0., 0., 2.)
        clear = gl.render(program, camera_y=430., cloud=lambda x, z: (0., 0., 0., 2.))
        blocked = gl.render(program, camera_y=430., cloud=narrow_cloud)
        mid = ((h // 2) * w + w // 2) * 4 + 3
        ratio = blocked[2][mid] / clear[2][mid]
        assert abs(ratio - math.exp(-2.)) < 0.005, ('Thin cloud visibility', ratio)
        # Signed X and Z crossings, with analytical attenuation through the same 50-block slab.
        for reverse in [False, True]:
            if reverse:
                clear = gl.render(program, camera_y=430., reverse=True, cloud=lambda x, z: (0., 0., 0., 2.))
                blocked = gl.render(program, camera_y=430., reverse=True, cloud=narrow_cloud)
            for x in [w // 3, w // 2, w * 2 // 3]:
                index = ((h // 2) * w + x) * 4 + 3
                direction_x = ((x * 2 + 0.5) / (w * 2) * 2. - 1.) * 0.8
                direction_y = (((h // 2) * 2 + 0.5) / (h * 2) * 2. - 1.) * 0.18
                expected = math.exp(-2. * math.sqrt(1. + direction_x ** 2 + direction_y ** 2))
                actual = blocked[2][index] / clear[2][index]
                assert abs(actual - expected) < 0.005, ('Signed cloud traversal', reverse, x, actual, expected)
        # Adjacent cloud cells with different bases: rain must start below the exact tile, with
        # no interpolated strip leaking into the low cloud on the left.
        stepped = gl.render(program, camera_y=430., cloud=lambda x, z: (0., 0., -1. if x < 0. else 0., 2.))
        row = [stepped[2][((h // 2) * w + x) * 4 + 3] for x in range(w)]
        assert max(row[:w // 2]) == 0. and max(row[w // 2:]) > 0.2, 'Rain crossed a stepped cloud base'
        # Test the curtain face across several depths: its openings must remain present as the
        # wet path grows, and its vertical structure must survive rather than average to a veil.
        def stats(result):
            width, height, data = result
            row = [data[((height // 2) * width + x) * 4 + 3] for x in range(width // 3, width * 2 // 3)]
            return dict(mean=statistics.mean(row), spread=statistics.pstdev(row), minimum=min(row), maximum=max(row))
        shallow = stats(gl.render(program, end=2200.))
        deep = stats(gl.render(program, end=3900.))
        assert deep['spread'] / deep['mean'] > 0.35, ('Streaks averaged away', deep)
        assert deep['minimum'] < 0.12 and deep['maximum'] > 0.3, ('Openings filled', deep)
        assert deep['minimum'] <= shallow['minimum'] + 0.05, 'Deeper rain filled thin folds'
        moved = gl.render(program, camera_x=25.)
        # At the flat front z=1500, translating camera +25 matches shifting the old image by
        # 25 / (2 * 0.8 * 1500 / width) pixels. Compare to linear interpolation at that location.
        shift = 25. / (2. * 0.8 * 1500. / w)
        errors = []
        for x in range(w // 3, w * 2 // 3 - 8):
            sample = x + shift
            a = int(sample)
            u = sample - a
            before = values[((h // 2) * w + a) * 4 + 3] * (1. - u) + values[((h // 2) * w + a + 1) * 4 + 3] * u
            errors.append(abs(before - moved[2][((h // 2) * w + x) * 4 + 3]))
        assert statistics.mean(errors) < 0.04, ('Pattern follows camera', statistics.mean(errors))
        falling = gl.render(program, fall=80.)
        assert max(abs(a-b) for a, b in zip(values[3::4], falling[2][3::4])) > 0.02, 'Fall animation frozen'
        snow = gl.render(program, snow=1.)
        assert statistics.mean(snow[2][3::4]) > statistics.mean(values[3::4]), 'Snow lost its softer veil'
        preview(args.out / 'after.png', current)
        report = dict(after=stats(current), shallow=shallow, deep=deep, thin_cloud_transmission=ratio,
                      camera_translation_error=statistics.mean(errors), result='PASS')
        if args.before:
            previous = gl.render(gl.program(vertex, args.before.read_text()))
            preview(args.out / 'before.png', previous)
            report['before'] = stats(previous)
        (args.out / 'results.json').write_text(json.dumps(report, indent=2) + '\n')
        print(json.dumps(report, indent=2))
    finally:
        gl.close()


if __name__ == '__main__':
    main()
