"""Render the shipped rain shader against synthetic weather, depth and cloud maps.

Windows, Python standard library, and the game's Lib/glfw3.dll; no game process is started.
Usage: python scripts/rain-curtain-check.py --game GAME --out notes/rain-curtain
The PNG shows the geometry rendered by the diagnostic shader against a synthetic scene.
"""

import argparse
import ctypes as C
import json
import math
from pathlib import Path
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

    def render(self, program, scene):
        width, height = scene.width, scene.height
        self.fn('UseProgram', None, C.c_uint)(program)
        direction = scene.direction
        inverse_view = [direction, 0., 0., 0., 0., 1., 0., 0., 0., 0., direction, 0., 0., 0., 0., 1.]
        self.uniform(program, 'invView', inverse_view)
        # Fixed pixel directions. Scene depth controls the endpoint via homogeneous W.
        inverse_projection = [600., 0., 0., 0., 0., 360., 0., 0., 0., 0., 0., -10., 0., 0., 1500., 10.5]
        self.uniform(program, 'invProjection', inverse_projection)
        self.uniform(program, 'cameraY', scene.camera[1])
        self.uniform(program, 'rainOrigin', scene.relative_origin)
        self.uniform(program, 'rainTileBlocks', 50.)
        self.uniform(program, 'rainParity', (scene.origin[0] // 50 + scene.origin[1] // 50) & 1, integer=True)
        self.uniform(program, 'cloudOrigin', (scene.relative_origin[0] + 5., scene.relative_origin[1] - 4.))
        self.uniform(program, 'cloudTileBlocks', 50.)
        self.uniform(program, 'cloudLevel', 250.)

        depth_values = [component for y in range(height) for x in range(width)
                        for component in (scene.depth(x, y), 0., 0., 1.)]
        rain_values, clouds = [], []
        for z in range(scene.size):
            for x in range(scene.size):
                amount, is_rain = scene.rain.get((x, z), (0., False))
                rain_values.extend((amount, float(is_rain), 0., 0.))
                clouds.extend((1., 0., (scene.base(x, z) - 250.) / 50., 2.))
        textures = []
        for unit, (name, w, h, data) in enumerate([
            ('sceneDepth', width, height, depth_values), ('rainTable', scene.size, scene.size, rain_values),
            ('cloudMap', scene.size, scene.size, clouds)
        ]):
            self.fn('ActiveTexture', None, C.c_uint)(0x84C0 + unit)
            textures.append(self.texture(w, h, data))
            self.uniform(program, name, unit, integer=True)
        framebuffer = self.make('Framebuffers')
        self.fn('BindFramebuffer', None, C.c_uint, C.c_uint)(0x8D40, framebuffer)
        self.fn('ActiveTexture', None, C.c_uint)(0x84C0 + 4)
        target = self.texture(width, height)
        textures.append(target)
        self.fn('FramebufferTexture2D', None, C.c_uint, C.c_uint, C.c_uint, C.c_uint, C.c_int)(
            0x8D40, 0x8CE0, 0x0DE1, target, 0)
        assert self.fn('CheckFramebufferStatus', C.c_uint, C.c_uint)(0x8D40) == 0x8CD5
        vao = self.make('VertexArrays')
        self.fn('BindVertexArray', None, C.c_uint)(vao)
        self.fn('Viewport', None, C.c_int, C.c_int, C.c_int, C.c_int)(0, 0, width, height)
        self.fn('Clear', None, C.c_uint)(0x4000)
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


class Scene:
    width, height, size = 320, 180, 16
    origin = (-350, -50)
    rain = {
        (5, 7): (0.3, True), (6, 7): (0.02001, True), (7, 7): (0.3, False),
        (8, 7): (0.3, True), (7, 8): (0.3, True), (9, 11): (0.8, True), (8, 6): (0.02, False)
    }

    def __init__(self, camera, direction=1., foreground=False):
        self.camera = camera
        self.direction = direction
        self.foreground = foreground
        self.relative_origin = (self.origin[0] - camera[0], self.origin[1] - camera[2])

    def depth(self, x, y):
        # Foreground ridge occludes the lower portion and the left side of the volume.
        if self.foreground and y < 30 + x / 8:
            return 0.05
        return 0.99 if y > 18 else 0.82

    def base(self, x, z):
        return 210. + (x % 4) * 14. + (z % 3) * 4.

    def expected(self, x, y):
        # Independent brute-force slab intersection against each rain box, with no grid traversal.
        ray = (self.direction * 0.4 * ((x + 0.5) * 2 / self.width - 1),
               0.24 * ((y + 0.5) * 2 / self.height - 1), self.direction)
        endpoint = 1500. / (20.5 - self.depth(x, y) * 20.)
        nearest = None
        for (cell_x, cell_z), (_, is_rain) in self.rain.items():
            if not is_rain:
                continue
            west = self.origin[0] + cell_x * 50.
            north = self.origin[1] + cell_z * 50.
            bounds = [(west, west + 50.), (0., self.base(cell_x, cell_z)), (north, north + 50.)]
            enter, leave = 0., endpoint
            for (low, high), camera, direction in zip(bounds, self.camera, ray):
                if direction == 0.:
                    if not low <= camera < high:
                        leave = -1.
                else:
                    first, last = sorted(((low - camera) / direction, (high - camera) / direction))
                    enter, leave = max(enter, first), min(leave, last)
            if enter < leave and (nearest is None or enter < nearest[0]):
                parity = (self.origin[0] // 50 + self.origin[1] // 50 + cell_x + cell_z) & 1
                nearest = enter, parity
        return 0 if nearest is None else nearest[1] + 1


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--game', type=Path, required=True)
    parser.add_argument('--out', type=Path, required=True)
    args = parser.parse_args()
    args.out.mkdir(parents=True, exist_ok=True)
    shaders = Path(__file__).resolve().parents[1] / 'VintageHorizons/assets/dodenslandscapes/shaders'
    gl = GL(args.game)
    try:
        program = gl.program((shaders / 'lodrainshafts.vsh').read_text(), (shaders / 'lodrainshafts.fsh').read_text())
        report = {}
        for name, scene in [
            ('outside', Scene((4.13, 180.19, 0.17))),
            ('foreground', Scene((4.13, 180.19, 0.17), foreground=True)),
            ('above', Scene((40.13, 300.19, 110.17))),
            ('reverse', Scene((40.13, 180.19, 700.17), direction=-1.)),
            ('inside', Scene((10.13, 180.19, 370.17))),
            ('outside-grid', Scene((-10.13, 185.19, -110.17))),
        ]:
            w, h, values = gl.render(program, scene)
            data = bytearray()
            counts = [0, 0, 0]
            for y in range(h):
                for x in range(w):
                    i = (y * w + x) * 4
                    red, green, blue, alpha = values[i:i + 4]
                    assert all(math.isfinite(value) for value in (red, green, blue, alpha))
                    assert alpha in (0., 1.), ('Non-binary opacity', name, x, y, alpha)
                    observed = 0 if alpha == 0. else (1 if green > 0.5 else 2)
                    expected = scene.expected(x, y)
                    assert observed == expected, (name, x, y, observed, expected)
                    counts[observed] += 1
                    if alpha == 0.:
                        data.extend((100, 108, 104))
                    else:
                        data.extend(round(value * 255.) for value in (red, green, blue))
            assert sum(counts[1:]) > 0, ('Fixture never hit rain', name)
            report[name] = dict(clear=counts[0], bright_column=counts[1], dark_column=counts[2])
            png(args.out / f'{name}.png', w, h, data)
        assert report['foreground']['clear'] > report['outside']['clear'], 'Foreground failed to hide columns'
        (args.out / 'results.json').write_text(json.dumps(report, indent=2) + '\n')
        print(json.dumps(report, indent=2))
    finally:
        gl.close()


if __name__ == '__main__':
    main()
