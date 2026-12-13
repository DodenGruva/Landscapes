"""Render the rain shaders against synthetic weather, depth and cloud maps.

Windows, Python standard library, and the game's Lib/glfw3.dll; no game process is started.
The volume check uses the .NET checks project to run the production cloud shader patcher.
Usage: python scripts/rain-curtain-check.py --game GAME --out notes/rain-curtain
Use --volume to check the prototype cloud and precipitation compositor.
"""

import argparse
import ctypes as C
import json
import math
from pathlib import Path
import re
import statistics
import struct
import subprocess
import tempfile
import zlib

FARSEER_GROUND_UNIT = 9
WEATHER_TEXTURE_UNITS = dict(farseerGround=FARSEER_GROUND_UNIT, weatherGroups=10, weatherBounds=11)
RAIN_FOLD_UNIT = 12
LOCAL_PRECIPITATION_RADIUS = 104.
RAIN_TUFT_FALL_SPEED = 48.
RAIN_PHASE_RATE = math.sqrt(RAIN_TUFT_FALL_SPEED / 32.)
RAIN_TUFT_EDDY_PERIODS = (19. / RAIN_PHASE_RATE, 14.2 / RAIN_PHASE_RATE)
RAIN_TUFT_GAIN = 0.65
RAIN_TUFT_BEND = (42., 36.)
RAIN_WEAVE_PERIODS = (40. / RAIN_PHASE_RATE, 52. / RAIN_PHASE_RATE)
RAIN_WEAVE_AMPLITUDE = 20.
WEATHER_CLOCK_PERIOD = 4096.
FLASH_COLOUR = (0.82, 0.88, 1.)

# Common camera-rain fixture for the three lighting paths. C# checks the producer, these GPU
# checks feed its expected uniform values into the real shader consumers.
RAIN_LIGHT_SUN_DEGREES = (-3., -2.25, -2.24, -1., 0., 1., 1.5, 2.75, 5., 8.6, 15.)
RAIN_AMBIENT = 0.4
RAIN_CLOUD_DIAL = 0.28


def localized_rain_light(degrees):
    sin = math.sin
    rad = math.radians
    t = max(0., min(1., (sin(rad(degrees)) - sin(rad(-2.25))) / (sin(rad(1.5)) - sin(rad(-2.25)))))
    fade = t * t * (3. - 2. * t)
    ambient = RAIN_AMBIENT + (1. - RAIN_AMBIENT) * fade
    return fade, ambient, 1. - RAIN_AMBIENT / ambient


def weather_fragment(shaders, name, body_override=None):
    def expand(source):
        return re.sub(r'^#include (\S+)$',
                      lambda m: expand(body_override if m[1] == 'lodprecipitationbody.fsh' and body_override is not None
                                       else (shaders.parent / 'shaderincludes' / m[1]).read_text()),
                      source, flags=re.MULTILINE)
    return expand((shaders / name).read_text())


def dev64_weather_body(shaders):
    repo = Path(__file__).resolve().parents[1]
    body = shaders.parent / 'shaderincludes/lodprecipitationbody.fsh'
    return subprocess.check_output(['git', 'show', f'c1eb9d0:{body.relative_to(repo).as_posix()}'],
                                   cwd=repo, encoding='ascii')


def ground_input(gl, program, camera, reach=6000., ground=None):
    # The runtime texture stores two groups of eight 32-block rows per Farseer tile.
    if ground is None:
        gl.uniform(program, 'precipitationReach', reach)
        gl.uniform(program, 'farseerGroundReach', 0.)
        gl.uniform(program, 'farseerGroundOrigin', (0., 0.))
        return 'farseerGround', 0, 0, None, None, 0x8D70
    farseer_reach, (ox, oz), tiles_x, tiles_z, blocked = ground
    words = []
    for tz in range(tiles_z):
        for tx in range(tiles_x):
            for row in range(0, 16, 2):
                words.append(sum(int(blocked(ox + tx * 512 + x * 32, oz + tz * 512 + z * 32))
                                 << (x + (z & 1) * 16)
                                 for z in (row, row + 1) for x in range(16)))
    gl.uniform(program, 'precipitationReach', reach)
    gl.uniform(program, 'farseerGroundReach', farseer_reach)
    gl.uniform(program, 'farseerGroundOrigin', (ox - camera[0], oz - camera[2]))
    return 'farseerGround', tiles_x * 2, tiles_z, words, None, 0x8D70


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
        self.rain_fold_texture = 0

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

    def texture(self, width, height, values=None, layers=None, internal_format=0x8814, pixel_type=0x1406):
        texture = self.make('Textures')
        target = 0x0DE1 if layers is None else 0x8C1A
        self.fn('BindTexture', None, C.c_uint, C.c_uint)(target, texture)
        integer = internal_format == 0x8D70
        depth_shadow = internal_format == 0x81A6
        filter_mode = 0x2600 if integer or pixel_type == 0x1402 else 0x2601
        wrap_mode = 0x812D if internal_format == 0x8058 else 0x812F
        for key, value in [(0x2801, filter_mode), (0x2800, filter_mode), (0x2802, wrap_mode), (0x2803, wrap_mode)]:
            self.fn('TexParameteri', None, C.c_uint, C.c_uint, C.c_int)(target, key, value)
        if depth_shadow:
            self.fn('TexParameteri', None, C.c_uint, C.c_uint, C.c_int)(target, 0x884C, 0x884E)
            self.fn('TexParameteri', None, C.c_uint, C.c_uint, C.c_int)(target, 0x884D, 0x0203)
        if wrap_mode == 0x812D:
            border = (C.c_float * 4)(0., 0., 0., 0.)
            self.fn('TexParameterfv', None, C.c_uint, C.c_uint, C.POINTER(C.c_float))(target, 0x1004, border)
        element = C.c_uint if integer else C.c_short if pixel_type == 0x1402 else C.c_float
        data = (element * len(values))(*values) if values is not None else None
        format_code, element_code = (
            (0x8D99, 0x1405) if integer else ((0x1902, 0x1406) if depth_shadow else (0x1908, pixel_type)))
        if layers is None:
            self.fn('TexImage2D', None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
                    C.c_uint, C.c_uint, C.c_void_p)(
                        target, 0, internal_format, width, height, 0, format_code, element_code, data)
        else:
            self.fn('TexImage3D', None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
                    C.c_uint, C.c_uint, C.c_void_p)(target, 0, internal_format, width, height, layers, 0, 0x1908, 0x1406, data)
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

    def bind_rain_fold_noise(self, program):
        # Pre-baked 128x32x128 RGBA8 mipmapped 3D rain curtain volume tiling every 512 blocks,
        # matching LodTerrainRenderer.MakeRainCurtainNoise().
        location = self.fn('GetUniformLocation', C.c_int, C.c_uint, C.c_char_p)(program, b'rainFoldNoise')
        if location < 0:
            return
        self.fn('Uniform1i', None, C.c_int, C.c_int)(location, RAIN_FOLD_UNIT)
        self.fn('ActiveTexture', None, C.c_uint)(0x84C0 + RAIN_FOLD_UNIT)
        target = 0x806F
        bind = self.fn('BindTexture', None, C.c_uint, C.c_uint)
        if self.rain_fold_texture:
            bind(target, self.rain_fold_texture)
            return
        self.rain_fold_texture = self.make('Textures')
        bind(target, self.rain_fold_texture)
        for key, value in [(0x2801, 0x2703), (0x2800, 0x2601), (0x2802, 0x2901),
                           (0x2803, 0x2901), (0x8072, 0x2901)]:
            self.fn('TexParameteri', None, C.c_uint, C.c_uint, C.c_int)(target, key, value)

        wx, wy, wz = 128, 32, 128

        def lattice_hash(x, y, z, salt):
            h = (x * 2654435761 ^ y * 2246822519 ^ z * 3266489917 ^ salt) & 0xffffffff
            h = ((h ^ (h >> 16)) * 668265263) & 0xffffffff
            return ((h ^ (h >> 15)) & 0xffff) / 65535.0

        def octave(cx, cy, cz, salt):
            lat = [[[lattice_hash(x, y, z, salt) for x in range(cx)] for y in range(cy)] for z in range(cz)]

            def axis(w, c):
                out = []
                for i in range(w):
                    pos = (i + 0.5) * c / w
                    fl = int(math.floor(pos))
                    i0 = fl % c
                    f = pos - fl
                    out.append((i0, (i0 + 1) % c, f * f * (3.0 - 2.0 * f)))
                return out

            tx, ty, tz = axis(wx, cx), axis(wy, cy), axis(wz, cz)
            out = [0.0] * (wx * wy * wz)
            idx = 0
            for z0, z1, fz in tz:
                lz0, lz1 = lat[z0], lat[z1]
                for y0, y1, fy in ty:
                    r00, r01, r10, r11 = lz0[y0], lz0[y1], lz1[y0], lz1[y1]
                    for x0, x1, fx in tx:
                        c00 = r00[x0] + (r00[x1] - r00[x0]) * fx
                        c01 = r01[x0] + (r01[x1] - r01[x0]) * fx
                        c10 = r10[x0] + (r10[x1] - r10[x0]) * fx
                        c11 = r11[x0] + (r11[x1] - r11[x0]) * fx
                        out[idx] = (c00 + (c01 - c00) * fy) * (1.0 - fz) + (c10 + (c11 - c10) * fy) * fz
                        idx += 1
            return out

        def sstep(e0, e1, v):
            t = max(0.0, min(1.0, (v - e0) / (e1 - e0)))
            return t * t * (3.0 - 2.0 * t)

        broad = octave(4, 3, 4, 0x1B873593)
        wisps = octave(16, 5, 16, 0x85EBCA6B)
        ribbons = octave(32, 4, 32, 0xC2B2AE35)
        billow = octave(8, 8, 8, 0x27D4EB2F)
        buf = bytearray(wx * wy * wz * 4)
        for i in range(wx * wy * wz):
            b, w, r, bl = broad[i], wisps[i], ribbons[i], billow[i]
            edge = b * 0.50 + w * 0.34 + r * 0.16
            curtain = sstep(0.14, 0.86, b * 0.45 + sstep(0.20, 0.82, w) * 0.35 + sstep(0.28, 0.80, r) * 0.20)
            o = i * 4
            buf[o] = round(edge * 255.0)
            buf[o + 1] = round(curtain * 255.0)
            buf[o + 2] = round(r * 255.0)
            buf[o + 3] = round(bl * 255.0)
        data = (C.c_ubyte * len(buf)).from_buffer(buf)
        self.fn('TexImage3D', None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
                C.c_int, C.c_uint, C.c_uint, C.c_void_p)(
                    target, 0, 0x8058, wx, wy, wz, 0, 0x1908, 0x1401, data)
        self.fn('GenerateMipmap', None, C.c_uint)(target)

    def render(self, program, scene, ground=None):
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
        self.uniform(program, 'precipitationPlayerOffset', scene.player_offset)

        depth_values = [component for y in range(height) for x in range(width)
                        for component in (scene.depth(x, y), 0., 0., 1.)]
        rain_values, clouds = [], []
        for z in range(scene.size):
            for x in range(scene.size):
                amount, code = scene.rain.get((x, z), (0., 0))
                rain_values.extend((amount, code / 255., 0., 0.))
                clouds.extend((1., 0., (scene.base(x, z) - 250.) / 50., 2.))
        return self.render_target(program, width, height, [
            ('sceneDepth', width, height, depth_values), ('rainTable', scene.size, scene.size, rain_values),
            ('cloudMap', scene.size, scene.size, clouds),
            ground_input(self, program, scene.camera, ground=ground)
        ])

    def render_target(self, program, width, height, inputs, outputs=1, output_format=None):
        textures = []
        last_unit = 0
        for index, (name, w, h, data, *storage) in enumerate(inputs):
            unit = WEATHER_TEXTURE_UNITS.get(name, index)
            last_unit = max(last_unit, unit)
            self.fn('ActiveTexture', None, C.c_uint)(0x84C0 + unit)
            if name == 'farseerGround' and data is None:
                # The unsigned sampler needs its own unit even when no ground mask is used.
                self.fn('BindTexture', None, C.c_uint, C.c_uint)(0x0DE1, 0)
            else:
                textures.append(self.texture(w, h, data, *storage))
            self.uniform(program, name, unit, integer=True)
        framebuffer = self.make('Framebuffers')
        self.fn('BindFramebuffer', None, C.c_uint, C.c_uint)(0x8D40, framebuffer)
        self.fn('ActiveTexture', None, C.c_uint)(0x84C0 + last_unit + 1)
        for slot in range(outputs):
            # Engine OIT uses RGB8 binned revealage, R16F overall revealage and RGBA16F
            # accumulation layers. Re-uploading them after readback preserves that quantization.
            if output_format is not None:
                storage = output_format
            elif outputs == 6:
                storage = (0x8051, 0x822D, 0x881A, 0x881A, 0x881A, 0x881A)[slot]
            else:
                storage = (0x881A, 0x881A, 0x881A, 0x822E)[slot] if outputs == 4 else 0x8814
            target = self.texture(width, height, internal_format=storage)
            textures.append(target)
            self.fn('FramebufferTexture2D', None, C.c_uint, C.c_uint, C.c_uint, C.c_uint, C.c_int)(
                0x8D40, 0x8CE0 + slot, 0x0DE1, target, 0)
        attachments = (C.c_uint * outputs)(*(0x8CE0 + slot for slot in range(outputs)))
        self.fn('DrawBuffers', None, C.c_int, C.POINTER(C.c_uint))(outputs, attachments)
        assert self.fn('CheckFramebufferStatus', C.c_uint, C.c_uint)(0x8D40) == 0x8CD5
        vao = self.make('VertexArrays')
        self.fn('BindVertexArray', None, C.c_uint)(vao)
        self.fn('Viewport', None, C.c_int, C.c_int, C.c_int, C.c_int)(0, 0, width, height)
        self.fn('Clear', None, C.c_uint)(0x4000)
        if outputs == 6:
            ones = (C.c_float * 4)(1., 1., 1., 1.)
            for slot in (0, 1):
                self.fn('ClearBufferfv', None, C.c_uint, C.c_int, C.POINTER(C.c_float))(0x1800, slot, ones)
        self.fn('DrawArrays', None, C.c_uint, C.c_int, C.c_int)(4, 0, 3)
        pixels = (C.c_float * (width * height * 4))()
        result = []
        for slot in range(outputs):
            self.fn('ReadBuffer', None, C.c_uint)(0x8CE0 + slot)
            self.fn('ReadPixels', None, C.c_int, C.c_int, C.c_int, C.c_int, C.c_uint, C.c_uint, C.c_void_p)(
                0, 0, width, height, 0x1908, 0x1406, pixels)
            result.append(list(pixels))
        assert self.fn('GetError', C.c_uint)() == 0, 'OpenGL error'
        self.fn('DeleteTextures', None, C.c_int, C.POINTER(C.c_uint))(len(textures), (C.c_uint * len(textures))(*textures))
        self.fn('DeleteFramebuffers', None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(C.c_uint(framebuffer)))
        self.fn('DeleteVertexArrays', None, C.c_int, C.POINTER(C.c_uint))(1, C.byref(C.c_uint(vao)))
        return width, height, result[0] if outputs == 1 else result

    def close(self):
        self.glfw.glfwDestroyWindow(self.window)
        self.glfw.glfwTerminate()


class Scene:
    width, height, size = 320, 180, 16
    origin = (-350, -50)
    player_offset = (0., 0.)
    rain = {
        (5, 7): (0.3, 255), (6, 7): (0.02001, 255), (7, 7): (0.3, 128), (8, 8): (0.6, 64),
        (8, 7): (0.3, 255), (7, 8): (0.3, 255), (9, 11): (0.8, 255), (8, 6): (0.02, 0)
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
        for (cell_x, cell_z), (_, kind) in self.rain.items():
            if kind != 255:
                continue
            west = self.origin[0] + cell_x * 50.
            north = self.origin[1] + cell_z * 50.
            player_x = self.camera[0] + self.player_offset[0]
            player_z = self.camera[2] + self.player_offset[1]
            dx = max(west - player_x, player_x - west - 50., 0.)
            dz = max(north - player_z, player_z - north - 50., 0.)
            if dx * dx + dz * dz < LOCAL_PRECIPITATION_RADIUS ** 2:
                continue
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


class VolumeScene:
    origin = (-700, -100)
    size = 32
    camera = (25, 180, 0)
    cloud_origin = (-695, -104)
    rain = 255
    snow = 128
    hail = 64
    default_cloud = (0., 245., 280., (0.60, 0.65, 0.70))

    def __init__(self, weather=None, clouds=None):
        self.weather = weather or {}
        self.clouds = clouds or {}

    @staticmethod
    def band(first, last, amount, kind, left=10, right=20):
        return {(x, z): (amount, kind) for z in range(first, last) for x in range(left, right)}

    def render(self, gl, program, *, camera=None, direction=1., pitch=0., roll=0., clock=0., wind=(0.12, 0.07),
               terrain=2200., water=6000., width=161, height=91, outputs=1, has_weather=True,
               trace_mode=0, half=None, reach=6000., ground=None, bounds=None,
               player_offset=(0., 0.), tuft_gain=RAIN_TUFT_GAIN, tuft_bend=RAIN_TUFT_BEND,
               weave_amp=RAIN_WEAVE_AMPLITUDE, weave_phases=None, output_format=None,
               cloud_maps=None, flash=None):
        camera = camera or self.camera
        # Closed forms of the CPU accumulators for a fixed set of rates and a zero initial phase.
        rain_tuft = (clock * RAIN_TUFT_FALL_SPEED % 512.,
                     *(clock / period % 1. for period in RAIN_TUFT_EDDY_PERIODS),
                     tuft_gain)
        if weave_phases is None:
            weave_phases = tuple(clock / period % 1. for period in RAIN_WEAVE_PERIODS)
        gl.fn('UseProgram', None, C.c_uint)(program)
        c, s = math.cos(pitch), math.sin(pitch)
        inverse_view = [direction, 0., 0., 0., 0., c, -direction * s, 0.,
                        0., s, direction * c, 0., 0., 0., 0., 1.]
        if roll:
            cx, sx = math.cos(roll), math.sin(roll)
            right, up = inverse_view[:4], inverse_view[4:8]
            inverse_view[:4] = [a * cx + b * sx for a, b in zip(right, up)]
            inverse_view[4:8] = [b * cx - a * sx for a, b in zip(right, up)]
        near, far = 2., 6000.
        inverse_projection = [0.42, 0., 0., 0., 0., 0.24, 0., 0.,
                              0., 0., 0., (1/far - 1/near) / 2, 0., 0., 1., (1/near + 1/far) / 2]

        def depth(z):
            return (1/near - 1/z) / (1/near - 1/far)

        for name, value in {
            'invProjection': inverse_projection, 'invView': inverse_view, 'cameraY': camera[1],
            'cameraNoiseXZ': (camera[0] % 8192., camera[2] % 8192.),
            'rainOrigin': (self.origin[0] - camera[0], self.origin[1] - camera[2]),
            'cloudOrigin': (self.cloud_origin[0] - camera[0], self.cloud_origin[1] - camera[2]),
            'rainTileBlocks': 50., 'cloudTileBlocks': 50., 'cloudLevel': 250.,
            'fallSeconds': clock % WEATHER_CLOCK_PERIOD, 'rainTuft': rain_tuft, 'rainTuftBend': tuft_bend,
            'rainWeave': (*weave_phases, weave_amp, 0.),
            'windSlant': wind, 'rainTone': 0.35, 'precipitationDensity': 1.,
            'precipitationPlayerOffset': player_offset,
        }.items():
            gl.uniform(program, name, value)
        gl.uniform(program, 'hasWeather', int(has_weather), integer=True)
        gl.uniform(program, 'traceMode', trace_mode, integer=True)
        gl.uniform(program, 'vhFlashCount', int(flash is not None), integer=True)
        if flash is not None:
            gl.uniform(program, 'vhFlashes[0]', flash)
            gl.uniform(program, 'vhFlashColour', FLASH_COLOUR)
        gl.bind_rain_fold_noise(program)

        weather, linear_weather, clouds, colours = [], [], [], []
        for z in range(self.size):
            for x in range(self.size):
                amount, kind = self.weather.get((x, z), (0., 0))
                quant = round(amount * 255) / 255
                weather.extend((quant, kind / 255, 0, 0))
                if kind == 0:
                    linear_weather.extend((0., 0., 0., 0.))
                else:
                    linear_weather.extend((
                        1. if kind == self.rain else 0.,
                        1. if kind == self.snow else 0.,
                        1. if kind == self.hail else 0.,
                        max(1 / 255, quant),
                    ))
                if cloud_maps is None:
                    opacity, base, top, colour = self.clouds.get((x, z), self.default_cloud)
                    clouds.extend((opacity, 0., (base - 250.) / 50., (top - 250.) / 50.))
                    colours.extend((*colour, 1.))
        if cloud_maps is not None:
            clouds, colours = cloud_maps
        get_location = gl.fn('GetUniformLocation', C.c_int, C.c_uint, C.c_char_p)
        if get_location(program, b'weatherBounds') >= 0:
            if bounds is None:
                bounds = self.render_bounds(gl, camera, clouds, weather, has_weather, wind)
                gl.fn('UseProgram', None, C.c_uint)(program)
        water_width, water_height = (width + 3) // 4, (height + 3) // 4
        if callable(terrain):
            depth_values = [component for y in range(height) for x in range(width)
                            for component in (depth(terrain(x, y)), 0., 0., 1.)]
        else:
            depth_values = [depth(terrain), 0., 0., 1.] * (width * height)
        inputs = [
            ('sceneDepth', width, height, depth_values),
            ('liquidDepth', water_width, water_height, [depth(water), 0., 0., 1.] * (water_width * water_height)),
            ('rainTable', self.size, self.size, linear_weather, None, 0x8058),
            ('cloudMap', self.size, self.size, clouds),
            ('cloudColour', self.size, self.size, colours),
        ]
        half_width, half_height = (width + 1) // 2, (height + 1) // 2
        if trace_mode == 2:
            inputs.extend((name, half_width, half_height, data)
                          for name, data in zip(('halfNear', 'halfMiddle', 'halfFar', 'halfDepth'), half))
        inputs.append(ground_input(gl, program, camera, reach, ground))
        if bounds is not None:
            inputs.extend(bounds)
        if trace_mode == 1:
            return gl.render_target(program, half_width, half_height, inputs, 4, output_format)
        return gl.render_target(program, width, height, inputs, outputs, output_format)

    def render_bounds(self, gl, camera, clouds, weather, has_weather, wind=(0.12, 0.07)):
        program = gl.weather_bounds_program
        gl.fn('UseProgram', None, C.c_uint)(program)
        gl.uniform(program, 'cloudOrigin', (self.cloud_origin[0] - camera[0], self.cloud_origin[1] - camera[2]))
        gl.uniform(program, 'rainOrigin', (self.origin[0] - camera[0], self.origin[1] - camera[2]))
        gl.uniform(program, 'cloudTileBlocks', 50.)
        gl.uniform(program, 'rainTileBlocks', 50.)
        gl.uniform(program, 'cloudLevel', 250.)
        gl.uniform(program, 'windSlant', wind)
        gl.uniform(program, 'hasWeather', int(has_weather), integer=True)
        gl.uniform(program, 'reduceBounds', 0, integer=True)
        size = (self.size + 7) // 8
        groups = gl.render_target(program, size, size, [
            ('cloudMap', self.size, self.size, clouds),
            ('rainTable', self.size, self.size, weather),
        ])[2]
        gl.uniform(program, 'reduceBounds', 1, integer=True)
        global_bounds = gl.render_target(program, 1, 1, [('groupBounds', size, size, groups)])[2]
        return [('weatherGroups', size, size, groups), ('weatherBounds', 1, 1, global_bounds)]


def native_compositor(gl, game_assets, vertex):
    compose_vertex = vertex.replace('void main()', 'out vec2 v_texcoord;\nvoid main()')
    compose_vertex = compose_vertex.replace('gl_Position =', 'v_texcoord = corner;\n    gl_Position =')
    return gl.program(compose_vertex, (game_assets / 'shaders/transparentcompose.fsh').read_text())


def probe_stock_oit(gl, game_assets, vertex, compose):
    includes = (game_assets / 'shaderincludes/oit.fsh').read_text()
    native_clouds = (game_assets / 'shaders/cloudvolumetric.fsh').read_text()
    # Run the game's cloud depth mapping and its bell curve, then feed the final compositor two
    # known thin layers as independent reveal/accumulation contributions.
    native_curve = re.search(r'float halfsmooth\([^}]+\}', native_clouds)[0]
    bin_formula = re.search(r'float bin = (log\(halfsmooth.*?);', native_clouds)[1]
    bin_formula = bin_formula.replace('(T + t) * 50.0', 'distanceToLayer')
    bin_program = gl.program(vertex, f"""#version 330 core
#define USEOIT 1
{includes}
{native_curve}
uniform float distanceToLayer;
void main() {{
    float bin = {bin_formula};
    OITreveal = vec4(0.0);
    for (int i = 0; i < OIT_BINS; i++)
        OITreveal[i] = (i == OIT_BINS - 1 && bin > float(i)) ? 1.0 : OITbellcurve(bin - float(i));
}}
""")
    weights = []
    for distance in (1800., 2300.):
        gl.fn('UseProgram', None, C.c_uint)(bin_program)
        gl.uniform(bin_program, 'distanceToLayer', distance)
        weights.append(gl.render_target(bin_program, 1, 1, [])[2][:3])

    opacity = 0.8
    total = 1 - (1 - opacity) ** 2

    def render(front, back):
        reveal, accumulation = [], []
        for near, far in zip(*weights):
            reveal.append((1 - opacity * near) * (1 - opacity * far))
            accumulated = opacity ** 2 * (near * front + far * back)
            accumulation.extend((accumulated, accumulated, accumulated, opacity ** 2 * (near + far)))
        gl.fn('UseProgram', None, C.c_uint)(compose)
        return gl.render_target(compose, 1, 1, [
            ('revealage', 1, 1, [1 - total, 0., 0., 1.]),
            ('inGlow', 1, 1, [0.] * 4), ('OITreveal', 1, 1, [*reveal, 1.]),
            ('OITaccumulation', 1, 1, accumulation, 3),
        ])[2]

    light_first = render(0.8, 0.2)
    dark_first = render(0.2, 0.8)
    expected = [0.7, 0.3]
    assert all(abs(pixel[3] - total) < 1e-5 for pixel in (light_first, dark_first))
    assert abs(light_first[0] - dark_first[0]) < 0.02
    assert min(abs(actual - target) for actual, target in zip((light_first[0], dark_first[0]), expected)) > 0.15
    return dict(depths=[1800, 2300], bin_weights=weights, native_colours=[light_first[0], dark_first[0]],
                ordered_colours=expected)


def cloud_fixture(scene, centre, radii, height, opacity, colour):
    """Sample a shaped cloud into the cloud map, with one height interval per occupied tile."""
    origin_x, origin_z = scene.cloud_origin
    cx, cz = centre
    rx, rz = radii
    bottom, top = height
    cells = {}
    for z in range(scene.size):
        for x in range(scene.size):
            dx = (origin_x + (x + 0.5) * 50 - cx) / rx
            dz = (origin_z + (z + 0.5) * 50 - cz) / rz
            if dx * dx + dz * dz >= 1:
                continue
            core = math.sqrt(1 - dx * dx - dz * dz)
            middle = (bottom + top) / 2
            half_height = (top - bottom) / 2 * core
            light = tuple(value * (0.87 + 0.13 * core) for value in colour)
            cells[x, z] = (opacity * (0.55 + 0.45 * core), middle - half_height, middle + half_height, light)
    return cells


def cloud_box_hits(boxes, camera, ray, reach):
    """Intersect and sort every occupied box independently of the GLSL grid walk."""
    cx, cy, cz = camera
    dx, dy, dz = ray
    intersections = []

    def slab(low, high, coordinate, speed):
        if abs(speed) < 1e-12:
            return (-math.inf, math.inf) if low <= coordinate < high else (math.inf, -math.inf)
        a, b = (low - coordinate) / speed, (high - coordinate) / speed
        return (min(a, b), max(a, b))

    for x, z, bottom, top, opacity, colour, identity in boxes:
        za, zb = slab(z, z + 50, cz, dz)
        if za >= reach or zb <= 0:
            continue
        xa, xb = slab(x, x + 50, cx, dx)
        entry, exit = max(xa, za, 0.), min(xb, zb, reach)
        if exit <= entry:
            continue
        ya, yb = slab(bottom, top, cy, dy)
        entry, exit = max(entry, ya), min(exit, yb)
        if exit > entry:
            intersections.append((entry, exit, opacity, colour, identity))
    return sorted(intersections)


def cloud_order_checks(gl, program, destination):
    """Verify cloud identity, occlusion and ordering across whole synthetic views."""
    scene = VolumeScene()
    shapes = [
        cloud_fixture(scene, (-46, 499), (218, 112), (185, 329), 0.52, (0.94, 0.91, 0.86)),
        cloud_fixture(scene, (153, 880), (280, 166), (208, 391), 0.45, (0.69, 0.75, 0.83)),
        cloud_fixture(scene, (365, 1149), (115, 108), (480, 532), 0.72, (0.83, 0.86, 0.91)),
    ]
    assert sum(map(len, shapes)) == len(shapes[0] | shapes[1] | shapes[2])
    summary = {}
    for name, camera, direction, reach, opacity_multiplier in (
        ('forward', (25, 262, -125), 1., 2200., 1.),
        ('reverse', (25, 262, 1650), -1., 2200., 1.),
        ('far', (25, 262, -1400), 1., 4300., 1.),
        ('same-colour', (25, 262, -125), 1., 2200., 1.),
        ('opaque-foreground', (25, 262, -125), 1., 2200., 9.),
    ):
        clouds = shapes
        if name == 'same-colour':
            # A clear gap and exposed silhouettes must survive identical source colours.
            clouds = [{cell: (opacity, base, top, (0.88, 0.88, 0.88))
                       for cell, (opacity, base, top, _) in cloud.items()} for cloud in shapes]
        if opacity_multiplier > 1:
            # Give the foreground cloud a nearly opaque core for the leak test.
            clouds = [{cell: (opacity * opacity_multiplier, base, top, colour)
                       for cell, (opacity, base, top, colour) in shapes[0].items()}, *shapes[1:]]
        scene = VolumeScene(clouds=clouds[0] | clouds[1] | clouds[2])
        width, height, actual = scene.render(gl, program, camera=camera, direction=direction,
                                             terrain=reach, width=221, height=133)
        boxes = []
        for identity, cloud in enumerate(clouds):
            for (x, z), (opacity, base, top, colour) in cloud.items():
                boxes.append((scene.cloud_origin[0] + x * 50, scene.cloud_origin[1] + z * 50,
                              base, top, opacity, colour, identity))
        # Also render the opaque foreground alone to detect a rear-cloud tint without the oracle.
        first_only = VolumeScene(clouds=clouds[0]).render(gl, program, camera=camera, direction=direction,
                                                          terrain=reach, width=width, height=height)[2] if opacity_multiplier > 1 else None
        report = dict(pixels=width * height, uncovered=0, overlap=0, solo=[0] * len(shapes),
                      front_of_overlap=[0] * len(shapes), opaque_core=0, max_channel_error=0.,
                      max_rear_leak=0.)
        occupied_rows = []
        pixels = bytearray()
        for y in range(height):
            row_has_cloud = False
            for x in range(width):
                ray = (direction * 0.42 * (2 * (x + 0.5) / width - 1),
                       0.24 * (2 * (y + 0.5) / height - 1), direction)
                hits = cloud_box_hits(boxes, camera, ray, reach)
                length_per_block = math.sqrt(sum(component * component for component in ray))
                expected = [0.] * 4
                front_depth = 0.
                identities = set()
                for entry, exit, opacity, colour, identity in hits:
                    optical_depth = opacity * (exit - entry) * length_per_block / 50.
                    weight = (1. - expected[3]) * -math.expm1(-optical_depth)
                    for channel in range(3):
                        expected[channel] += weight * colour[channel]
                    expected[3] += weight
                    identities.add(identity)
                    if identity == 0:
                        front_depth += optical_depth
                at = (y * width + x) * 4
                value = actual[at:at + 4]
                row_has_cloud |= value[3] > 0
                error = max(abs(a - b) for a, b in zip(value, expected))
                report['max_channel_error'] = max(report['max_channel_error'], error)
                assert error < (0.0051 if opacity_multiplier > 1 else 0.00035), (name, x, y, value, expected)
                if not hits:
                    assert value == [0.] * 4, (name, x, y, 'cloud painted into clear sky')
                    report['uncovered'] += 1
                elif len(identities) == 1 and expected[3] > 0.08:
                    report['solo'][hits[0][-1]] += 1
                elif 0 in identities and 1 in identities:
                    report['overlap'] += 1
                    report['front_of_overlap'][hits[0][-1]] += 1
                    if first_only is not None and math.exp(-front_depth) < 0.0001:
                        report['opaque_core'] += 1
                        leak = max(abs(a - b) for a, b in zip(value, first_only[at:at + 4]))
                        report['max_rear_leak'] = max(report['max_rear_leak'], leak)
                        assert leak < 0.0001, (name, x, y, 'rear cloud leaks through opaque foreground')
                sky = (0.33 + y / height * 0.10, 0.54 + y / height * 0.08, 0.74 + y / height * 0.05)
                for channel in range(3):
                    shaded = value[channel] + (1. - value[3]) * sky[channel]
                    pixels.append(round(min(1., max(0., shaded)) * 255))
            occupied_rows.append(row_has_cloud)
        first_row = occupied_rows.index(True)
        last_row = len(occupied_rows) - occupied_rows[::-1].index(True)
        report['clear_gap_rows'] = occupied_rows[first_row:last_row].count(False)
        assert report['uncovered'] > 1000 and report['overlap'] > 100, (name, report)
        if name in ('forward', 'same-colour'):
            assert min(report['solo']) > 100 and report['front_of_overlap'][0] == report['overlap'], report
            assert report['clear_gap_rows'] > 0, report
        if name == 'far':
            assert report['front_of_overlap'][0] == report['overlap'], report
        if name == 'reverse':
            assert report['front_of_overlap'][1] == report['overlap'], report
        if first_only is not None:
            assert report['opaque_core'] > 100, report
        png(destination / f'cloud-order-{name}.png', width, height, pixels)
        summary[name] = report
    return summary


def ordered_oit_checks(gl, vertex, fragment, direct_fragment, resolve_vertex, resolve_fragment,
                       clouds_vertex, clouds_fragment, reference, compose):
    """Run the actual engine compositor on all six outputs of the game shader variant."""
    oit = gl.program(vertex, fragment.replace('#version 330 core', '#version 330 core\n#define USEOIT 1', 1))
    direct_oit = gl.program(vertex, direct_fragment.replace('#version 330 core', '#version 330 core\n#define USEOIT 1', 1))
    resolve_oit = gl.program(resolve_vertex, resolve_fragment)
    clouds_oit = gl.program(clouds_vertex, clouds_fragment.replace('#version 330 core', '#version 330 core\n#define USEOIT 1', 1))
    location = gl.fn('GetUniformLocation', C.c_int, C.c_uint, C.c_char_p)
    assert all(location(clouds_oit, name) == -1 for name in
               (b'rainTable', b'farseerGround', b'rainFoldNoise', b'rainWeave', b'halfDepth', b'traceMode'))
    assert all(location(oit, name) == -1 for name in (b'halfNear', b'halfMiddle', b'halfFar', b'halfDepth'))
    assert all(location(resolve_oit, name) == -1 for name in (b'rainTable', b'rainFoldNoise', b'rainWeave', b'cloudMap'))
    assert all(location(program, b'rainWeave') != -1 for program in (oit, direct_oit))
    dry_clouds = {(x, z): (0.8, 150., 277., colour)
                  for x in range(11, 18)
                  for z, colour in ((2, (0.91, 0.71, 0.46)), (3, (0.26, 0.51, 0.84)), (6, (0.50, 0.62, 0.81)))}
    far_clouds = {(x, z): (0.47, 155., 257., colour)
                  for x in range(10, 20)
                  for z, colour in ((18, (0.79, 0.45, 0.41)), (21, (0.31, 0.73, 0.86)))}
    class SparseScene(VolumeScene):
        size = 33
        cloud_origin = (-714.0, -109.0)

    sparse = SparseScene(
        VolumeScene.band(7, 8, 0.8, VolumeScene.rain, 13, 17)
        | VolumeScene.band(23, 24, 0.8, VolumeScene.hail, 13, 17),
        {(x, z): (0.52, 218., 294., colour) for x in range(13, 17)
         for z, colour in ((6, (0.84, 0.72, 0.60)), (24, (0.50, 0.63, 0.82)))})
    sparse_below = SparseScene(
        VolumeScene.band(10, 12, 0.8, VolumeScene.snow, 13, 17)
        | VolumeScene.band(23, 25, 0.8, VolumeScene.rain, 13, 17),
        {(x, z): (0.52, 260., 320., (0.72, 0.76, 0.82)) for x in range(13, 17) for z in (28,)})
    sparse_dry_handoff = SparseScene(
        VolumeScene.band(16, 19, 0.85, VolumeScene.rain, 13, 17),
        {(x, z): (0.52, 218., 294., (0.64, 0.70, 0.78)) for x in range(13, 17) for z in (16, 17, 18)})
    # Real cloud-walk wet->dry->wet group-jump regression scenes (size=96 => 4800 m, terrain=4500 m):
    # Rain in tiles z=56..62 (ends 3150 m, bilinear feather to 3175 m) and z=73..79 (starts 3650 m,
    # feather from 3625 m) leaves tiles 63..72 completely dry, so cloud group 8 (z=64..71, 3200..3600 m,
    # padded +-25.01 m => tiles 63..72) is strictly empty (weatherGroups.w == 0) while 3200 m straddles
    # quadratic lattice step [3137.85, 3230.60] (clipped midpoint 3168.925 wet vs unclipped 3184.225 dry).
    class CloudJumpScene(VolumeScene):
        size = 96
        origin = (-1000.0, 0.0)
        cloud_origin = (-1000.0, 0.0)

    class CloudJumpShiftedScene(CloudJumpScene):
        cloud_origin = (-1000.0, 20.0)

    cj_rain = (VolumeScene.band(56, 63, 0.90, VolumeScene.rain, 14, 26)
               | VolumeScene.band(73, 79, 0.90, VolumeScene.rain, 14, 26))
    cj_clouds = {(x, z): (0.45, 225., 295., (0.66, 0.70, 0.76))
                 for x in range(14, 26) for z in (4, 5, 76, 77)}
    # Dropping base at z=64..71 (base drops from 245 to 200 at 3200 m, opacity 0 => empty group).
    cj_clouds_drop = dict(cj_clouds)
    for x in range(14, 26):
        for z in range(64, 72):
            cj_clouds_drop[(x, z)] = (0.0, 200., 200., (0.60, 0.65, 0.70))
    cloud_jump_cont = CloudJumpScene(cj_rain, cj_clouds)
    cloud_jump_drop = CloudJumpScene(cj_rain, cj_clouds_drop)
    cloud_jump_shifted = CloudJumpShiftedScene(cj_rain, cj_clouds)
    class CloudJumpDiagScene(CloudJumpScene):
        cloud_origin = (-1000.0, -24.0)

    # Diagonal corner clip: empty group (gx=2, gz=8) spans z=3176..3576 (padded 3150.99..3601.01 =>
    # rain tiles 63..72, all dry) between wet group (2, 7) and wet group (3, 8); an oblique ray from
    # (-897.5, 210, 0) grazes the corner of (2, 8) for only a few metres inside lattice step
    # [3324.65, 3420.0] before entering wet group (3, 8).
    cj_rain_diag = (VolumeScene.band(61, 63, 0.90, VolumeScene.rain, 14, 28)
                    | VolumeScene.band(64, 72, 0.90, VolumeScene.rain, 25, 34))
    cj_clouds_diag = {(x, z): (0.25, 180., 295., (0.66, 0.70, 0.76))
                      for x in range(0, 38) for z in (4, 5)}
    cloud_jump_diag = CloudJumpDiagScene(cj_rain_diag, cj_clouds_diag)
    results = {}
    for name, scene, camera, has_weather, direction, wind_vec in (
        ('three-bins', VolumeScene(clouds=dry_clouds), (25, 180, 20), False, 1., (0.12, 0.07)),
        ('far-overlap-and-rain', VolumeScene(VolumeScene.band(12, 26, 0.75, VolumeScene.rain), far_clouds),
         (25, 180, 0), True, 1., (0.12, 0.07)),
        ('sparse-forward', sparse, (25, 195, 0), True, 1., (0.12, 0.07)),
        ('sparse-strong-wind', sparse, (45, 195, 0), True, 1., (0.45, -0.30)),
        ('sparse-below-cloud', sparse_below, (25, 110, 0), True, 1., (0.35, -0.20)),
        ('sparse-pre-cloud', sparse, (25, 120, 0), True, 1., (0.35, -0.20)),
        ('sparse-dry-to-wet-handoff', sparse_dry_handoff, (25, 120, 0), True, 1., (0.0, 0.0)),
        ('sparse-reverse', sparse, (25, 195, 1220), True, -1., (0.12, 0.07)),
        ('empty', VolumeScene(), (25, 180, 20), False, 1., (0.12, 0.07)),
    ):
        pose = dict(camera=camera, has_weather=has_weather, direction=direction, wind=wind_vec)
        width, height, attachments = scene.render(gl, oit, outputs=6, **pose)
        if not has_weather:
            dry = scene.render(gl, clouds_oit, outputs=6, **pose)[2]
            assert dry == attachments, (name, 'cloud-only pass changed an ordered layer')
        bins, reveal, glow, *accumulation = attachments
        gl.fn('UseProgram', None, C.c_uint)(compose)
        rendered = gl.render_target(compose, width, height, [
            ('OITreveal', width, height, bins), ('revealage', width, height, reveal),
            ('inGlow', width, height, glow),
            ('OITaccumulation', width, height, accumulation[0] + accumulation[1] + accumulation[2], 3),
        ])[2]
        direct = scene.render(gl, reference, **pose)[2]
        max_error = 0.
        for offset in range(0, len(direct), 4):
            alpha = rendered[offset + 3]
            rgba = [rendered[offset + channel] * alpha for channel in range(3)] + [alpha]
            max_error = max(max_error, *(abs(a - b) for a, b in zip(rgba, direct[offset:offset + 4])))
        assert max_error < 0.006, (name, max_error)
        centre = (height // 2 * width + width // 2) * 4
        centre_opacities = [buffer[centre + 3] for buffer in accumulation]
        if name == 'three-bins':
            assert min(centre_opacities) > 0.1, centre_opacities
        if name == 'far-overlap-and-rain':
            assert centre_opacities[2] > 0.8 and centre_opacities[0] == centre_opacities[1] == 0
        if name.startswith('sparse'):
            assert centre_opacities[2] > 0.03 and max(accumulation[2][3::4]) > 0.1, (name, centre_opacities)
        global_only = scene.render(gl, direct_oit, outputs=6, **pose)[2]
        for grouped, direct_layer in zip(attachments[3:], global_only[3:]):
            delta = max(abs(a - b) for a, b in zip(grouped, direct_layer))
            assert delta <= 0.001, (name, 'ordered layer changed after skipping groups', delta)
        if name == 'empty':
            assert not any(rendered), 'empty weather contributes to transparency'
        results[name] = dict(pixels=width * height, centre_opacities=centre_opacities, max_channel_error=max_error)
    results['half_resolution'] = half_volume_checks(gl, oit, resolve_oit)
    results['half_resolution_global_bounds'] = half_volume_checks(gl, direct_oit, resolve_oit)
    # Real cloud-walk wet->dry->wet group-jump parity across continuous base, dropping base,
    # pitched-up ascending rays, and pitched-down descending rays (full-res + half-res).
    jump_cases = {}
    for cj_name, cj_scene, cj_pose in (
        ('continuous-base', cloud_jump_cont, dict(camera=(0, 210, 0), terrain=4500., pitch=0.0, wind=(0.0, 0.0), width=163, height=93)),
        ('dropping-base', cloud_jump_drop, dict(camera=(0, 210, 0), terrain=4500., pitch=0.0, wind=(0.0, 0.0), width=163, height=93)),
        ('pitch-up-below-base', cloud_jump_cont, dict(camera=(0, 175, 0), terrain=4500., pitch=0.025, wind=(0.0, 0.0), width=163, height=93)),
        ('pitch-down-shifted', cloud_jump_shifted, dict(camera=(0, 290, 0), terrain=4500., pitch=-0.022, wind=(0.0, 0.0), width=163, height=93)),
        ('diagonal-corner-clip', cloud_jump_diag, dict(camera=(-897.5, 210, 0), terrain=4500., pitch=0.0, wind=(0.0, 0.0), width=163, height=93)),
        ('long-pitched-wet-span', cloud_jump_cont, dict(camera=(0, 140, 0), terrain=4500., pitch=0.14, wind=(0.0, 0.0), width=163, height=93)),
    ):
        # Verify group 8 (gx=2, gz=8) is genuinely dry in weatherGroups (not a no-op jump).
        cloud_values = [0.] * (cj_scene.size * cj_scene.size * 4)
        for z in range(cj_scene.size):
            for x in range(cj_scene.size):
                op, base, top, _ = cj_scene.clouds.get((x, z), cj_scene.default_cloud)
                i = (z * cj_scene.size + x) * 4
                cloud_values[i:i + 4] = [op, 0., (base - 250.) / 50., (top - 250.) / 50.]
        rain_values = [0.] * (cj_scene.size * cj_scene.size * 4)
        for (x, z), (amt, kind) in cj_scene.weather.items():
            rain_values[(z * cj_scene.size + x) * 4: (z * cj_scene.size + x) * 4 + 4] = [amt, kind / 255., 0., 1.]
        groups_w = (cj_scene.size + 7) // 8
        gl.fn('UseProgram', None, C.c_uint)(gl.weather_bounds_program)
        for uname, uval in {
            'cloudOrigin': (cj_scene.cloud_origin[0] - cj_pose['camera'][0], cj_scene.cloud_origin[1] - cj_pose['camera'][2]),
            'rainOrigin': (cj_scene.origin[0] - cj_pose['camera'][0], cj_scene.origin[1] - cj_pose['camera'][2]),
            'cloudTileBlocks': 50., 'rainTileBlocks': 50., 'cloudLevel': 250., 'windSlant': cj_pose['wind'],
        }.items():
            gl.uniform(gl.weather_bounds_program, uname, uval)
        gl.uniform(gl.weather_bounds_program, 'hasWeather', 1, integer=True)
        gl.uniform(gl.weather_bounds_program, 'reduceBounds', 0, integer=True)
        gdata = gl.render_target(gl.weather_bounds_program, groups_w, groups_w, [
            ('cloudMap', cj_scene.size, cj_scene.size, cloud_values),
            ('rainTable', cj_scene.size, cj_scene.size, rain_values),
            ('groupBounds', 1, 1, [0., 0., 0., 0.]),
        ])[2]
        g8_w = gdata[(8 * groups_w + 2) * 4 + 3]
        g8_cmin = gdata[(8 * groups_w + 2) * 4 + 0]
        g8_cmax = gdata[(8 * groups_w + 2) * 4 + 1]
        assert g8_w == 0.0 and g8_cmax <= g8_cmin, (cj_name, 'group 8 was not empty!', g8_w, g8_cmin, g8_cmax)

        # Keep the original native-format baseline check. Compare the animated trace before
        # output quantization, which can turn a few millionths of error into a half-float step.
        for suffix, gain, clock, storage, limit in (
                ('', 0., 0., None, 1e-5), ('-tufts', RAIN_TUFT_GAIN, 1., 0x8814, 5e-5)):
            case = cj_name + suffix
            settings = dict(cj_pose, tuft_gain=gain, clock=clock, output_format=storage,
                            weave_amp=RAIN_WEAVE_AMPLITUDE if gain else 0.)
            cj_skip_full6 = cj_scene.render(gl, oit, outputs=6, **settings)[2]
            cj_dir_full6 = cj_scene.render(gl, direct_oit, outputs=6, **settings)[2]
            cj_dry_full6 = cj_scene.render(gl, direct_oit, outputs=6, has_weather=False, **settings)[2]
            cj_full_delta = max(abs(a - b) for la, lb in zip(cj_skip_full6, cj_dir_full6) for a, b in zip(la, lb))
            cj_rain_contrib = max(abs(a - b) for a, b in zip(cj_dir_full6[5][3::4], cj_dry_full6[5][3::4]))
            assert cj_rain_contrib > 0.05, (case, 'fixture had no far precipitation above cloud-only control', cj_rain_contrib)
            assert cj_full_delta <= limit, (case, 'full-res grouped vs direct differed', cj_full_delta)

            cj_skip_low = cj_scene.render(gl, oit, trace_mode=1, **settings)[2]
            cj_dir_low = cj_scene.render(gl, direct_oit, trace_mode=1, **settings)[2]
            cj_half_delta = max(abs(a - b) for la, lb in zip(cj_skip_low, cj_dir_low) for a, b in zip(la, lb))
            assert cj_half_delta <= limit, (case, 'half-res trace grouped vs direct differed', cj_half_delta)

            cj_skip_res = cj_scene.render(gl, resolve_oit, outputs=6, trace_mode=2, half=cj_skip_low, **settings)[2]
            cj_dir_res = cj_scene.render(gl, resolve_oit, outputs=6, trace_mode=2, half=cj_dir_low, **settings)[2]
            cj_res_delta = max(abs(a - b) for la, lb in zip(cj_skip_res, cj_dir_res) for a, b in zip(la, lb))
            assert cj_res_delta <= limit, (case, 'half-res resolve grouped vs direct differed', cj_res_delta)
            jump_cases[case] = dict(group8_wet=g8_w, rain_contrib=cj_rain_contrib, full_max_delta=cj_full_delta,
                                    half_trace_max_delta=cj_half_delta, half_resolve_max_delta=cj_res_delta)
    results['cloud_walk_group_jump'] = jump_cases

    # Build checked shader variants from the SAME direct_fragment source:
    # - fine_oit:  finer reference lattice (4.5k + 0.04k^2, s < 320; ~2.4x finer at 2.5 km)
    # - old_oit:   0.5.4-dev.17 coarse lattice (18k + 0.65k^2, s < 84) to verify our regression catches rings
    # - cap84_oit: current lattice mutated only with s < 84 to verify our tail test catches span truncation
    direct_oit_src = direct_fragment.replace('#version 330 core', '#version 330 core\n#define USEOIT 1', 1)
    def substitute_lattice(src, t_expr, inv_expr, cap_expr):
        pairs = (
            ("10.0 * k + 0.25 * k * k", t_expr),
            ("(-10.0 + sqrt(100.0 + max(0.0, t))) * 2.0", inv_expr),
            ("s < 144", cap_expr),
        )
        out = src
        for needle, repl in pairs:
            assert out.count(needle) >= 1, f"expected lattice token missing from shader: {needle!r}"
            out = out.replace(needle, repl)
        assert out != src
        return out

    fine_oit = gl.program(vertex, substitute_lattice(
        direct_oit_src,
        "4.5 * k + 0.04 * k * k",
        "(-4.5 + sqrt(20.25 + 0.16 * max(0.0, t))) / 0.08",
        "s < 320"))
    old_oit = gl.program(vertex, substitute_lattice(
        direct_oit_src,
        "18.0 * k + 0.65 * k * k",
        "(-18.0 + sqrt(324.0 + 2.6 * max(0.0, t))) / 1.3",
        "s < 84"))
    assert direct_oit_src.count("s < 144") >= 1
    cap84_src = direct_oit_src.replace("s < 144", "s < 84")
    assert cap84_src != direct_oit_src
    cap84_oit = gl.program(vertex, cap84_src)

    # 0.5.4-dev.18: unbroken long wet span tail check — camera sits at y=125 inside one continuous
    # wet span starting at z=0 (light rain 0.02 from 0..3700 m) flowing seamlessly into a heavy rain
    # wall at 3700..4300 m (z=74..86, well past T(84 + k0)). Comparing against a near-only control
    # and the s < 84 mutation on the center horizon strip (where rays stay inside y=0..250 out to
    # 4300 m) proves s < 84 truncates the far wall while both grouped (oit) and direct (direct_oit)
    # with s < 144 reach it and match the finer reference.
    tail_near_rain = VolumeScene.band(0, 74, 0.02, VolumeScene.rain, 14, 26)
    tail_full_rain = tail_near_rain | VolumeScene.band(74, 86, 1.0, VolumeScene.rain, 14, 26)
    tail_near_scene = CloudJumpScene(tail_near_rain, {})
    tail_full_scene = CloudJumpScene(tail_full_rain, {})
    tail_pose = dict(camera=(0, 125, 0), terrain=4500., pitch=0.0, wind=(0.0, 0.0), width=160, height=90)
    tw, th, tail_skip = tail_full_scene.render(gl, oit, outputs=6, has_weather=True, **tail_pose)
    _, _, tail_dir = tail_full_scene.render(gl, direct_oit, outputs=6, has_weather=True, **tail_pose)
    _, _, tail_near = tail_near_scene.render(gl, direct_oit, outputs=6, has_weather=True, **tail_pose)
    _, _, tail_near_cap84 = tail_near_scene.render(gl, cap84_oit, outputs=6, has_weather=True, **tail_pose)
    _, _, tail_cap84 = tail_full_scene.render(gl, cap84_oit, outputs=6, has_weather=True, **tail_pose)
    _, _, tail_ref = tail_full_scene.render(gl, fine_oit, outputs=6, has_weather=True, **tail_pose)
    tail_skip_delta = max(abs(a - b) for la, lb in zip(tail_skip, tail_dir) for a, b in zip(la, lb))
    horizon_idx = [
        (ry * tw + rx) * 4 + 3
        for ry in range(th // 2 - 1, th // 2 + 2)
        for rx in range(tw // 2 - 10, tw // 2 + 11)
    ]
    def band_mean_diff(a, b):
        return sum(abs(a[5][i] - b[5][i]) for i in horizon_idx) / len(horizon_idx)

    tail_wall_delta_skip = band_mean_diff(tail_skip, tail_near)
    tail_wall_delta_dir = band_mean_diff(tail_dir, tail_near)
    cap84_wall_delta = band_mean_diff(tail_cap84, tail_near_cap84)
    cur_fine_err = band_mean_diff(tail_dir, tail_ref)
    cap84_fine_err = band_mean_diff(tail_cap84, tail_ref)
    assert tail_skip_delta <= 1e-5, f"long wet span grouped vs direct differed: {tail_skip_delta}"
    assert tail_wall_delta_skip > 0.25 and tail_wall_delta_dir > 0.25, (
        f"long wet span did not reach far rain wall: skip={tail_wall_delta_skip:.4f}, dir={tail_wall_delta_dir:.4f}")
    assert cap84_wall_delta < 0.01 and cap84_fine_err > 0.20, (
        f"s<84 mutation should truncate far wall: wall_delta={cap84_wall_delta:.4f}, fine_err={cap84_fine_err:.4f}")
    assert cur_fine_err < 0.02, f"long wet span diverged from fine reference on horizon band: {cur_fine_err:.4f}"
    results['long_wet_span_tail'] = dict(
        grouped_direct_delta=tail_skip_delta,
        wall_delta_skip=tail_wall_delta_skip,
        wall_delta_dir=tail_wall_delta_dir,
        cap84_wall_delta=cap84_wall_delta,
        cur_fine_horizon_err=cur_fine_err,
        cap84_fine_horizon_err=cap84_fine_err)

    # 0.5.4-dev.18: storm-front radial ripple regression check — compares same-shader direct_oit and
    # old_oit against fine_oit, proves heavy rain contribution above cloud-only control, proves the old
    # 18k + 0.65k^2 lattice FAILS (> 0.012), and proves 10k + 0.25k^2 keeps ripple < 0.008 (< 1/255).
    front_clouds = {(x, z): (0.9, 240., 340., (0.45, 0.48, 0.52)) for x in range(0, 32) for z in range(16, 32)}
    front_weather = {(x, z): (1.0, VolumeScene.rain) for x in range(10, 22) for z in range(20, 30)}
    front_scene = VolumeScene(weather=front_weather, clouds=front_clouds)
    front_pose = dict(camera=(0, 210, 0), terrain=4500., pitch=0.05, wind=(0.0, 0.0), width=160, height=90)
    fw, fh, front_cur = front_scene.render(gl, direct_oit, outputs=6, has_weather=True, **front_pose)
    _, _, front_old = front_scene.render(gl, old_oit, outputs=6, has_weather=True, **front_pose)
    _, _, front_ref = front_scene.render(gl, fine_oit, outputs=6, has_weather=True, **front_pose)
    _, _, front_dry = front_scene.render(gl, direct_oit, outputs=6, has_weather=False, **front_pose)
    front_rain_contrib = max(abs(a - b) for a, b in zip(front_cur[5][3::4], front_dry[5][3::4]))
    assert front_rain_contrib > 0.2, f"storm-front fixture had insufficient rain contribution: {front_rain_contrib:.4f}"

    def radial_p2p(img, ref):
        rad_bins = {}
        for ry in range(fh):
            for rx in range(fw):
                rb = int(math.hypot(rx - fw * 0.5, ry - fh * 0.5) / 2.0) * 2
                rad_bins.setdefault(rb, []).append(img[5][(ry * fw + rx) * 4 + 3] - ref[5][(ry * fw + rx) * 4 + 3])
        rad_means = [sum(v) / len(v) for v in rad_bins.values() if len(v) >= 12]
        return max(rad_means) - min(rad_means)

    front_rad_p2p = radial_p2p(front_cur, front_ref)
    old_rad_p2p = radial_p2p(front_old, front_ref)
    assert old_rad_p2p > 0.012, f"old lattice should fail ripple check (> 0.012), got {old_rad_p2p:.4f}"
    assert front_rad_p2p < 0.008, f"storm-front concentric radial ripple too high: {front_rad_p2p:.4f}"
    results['storm_front_radial_p2p'] = dict(
        rain_contrib=front_rain_contrib, old_lattice=old_rad_p2p, new_lattice=front_rad_p2p)
    # The full-resolution centre lands between half-resolution taps. Flying directly above
    # a wet cell should show just its cloud in both ordered programs after reconstruction.
    local_cloud = {(14, 2): (1.0, *VolumeScene.default_cloud[1:])}
    local_wet = VolumeScene({(14, 2): (0.9, VolumeScene.rain)}, local_cloud)
    pose = dict(camera=(25, 385, 20), pitch=-math.pi / 2, width=163, height=93)
    centre = (46 * 163 + 81) * 4
    for name, shader in (('skipping', oit), ('direct', direct_oit)):
        low = local_wet.render(gl, shader, trace_mode=1, **pose)[2]
        wet = local_wet.render(gl, resolve_oit, outputs=6, trace_mode=2, half=low, **pose)[2]
        dry = VolumeScene(clouds=local_cloud).render(gl, shader, outputs=6, **pose)[2]
        assert dry[5][centre + 3] > 0.3
        assert max(abs(a - b) for a, b in zip(wet[5][centre:centre + 4], dry[5][centre:centre + 4])) <= 0.001, name
    results['overhead_handoff'] = 'cloud only in both ordered shaders'
    results['dry_view_clip'] = dry_view_clip_checks(gl, clouds_vertex, clouds_oit, oit)
    return results


def dry_view_clip_checks(gl, vertex, clipped, reference):
    # A constant output shows where the GPU rasterized the triangle before cloud sampling.
    marker = gl.program(vertex, '#version 330 core\nout vec4 colour;\nvoid main() { colour = vec4(1.0); }')
    overcast = VolumeScene(clouds={(x, z): (0.8, 224., 304., (0.55, 0.60, 0.64))
                                   for x in range(7, 25) for z in range(6, 25)})
    results = {}
    for name, scene, camera, pitch, coverage in (
        ('empty', VolumeScene(), (25, 175, 0), 0.0, 'none'),
        ('below_looking_down', overcast, (25, 175, 0), -0.60, 'none'),
        ('below_horizon', overcast, (25, 175, 0), -0.07, 'partial'),
        ('inside', overcast, (25, 260, 0), 0.0, 'full'),
        ('above_horizon', overcast, (25, 430, 0), -0.05, 'partial'),
        ('above_looking_up', overcast, (25, 430, 0), 0.60, 'none'),
    ):
        width, height, image = scene.render(gl, marker, has_weather=False, camera=camera, pitch=pitch)
        shaded = sum(x > 0.0 for x in image[0::4])
        assert (shaded == 0 if coverage == 'none' else shaded == width * height if coverage == 'full'
                else 0 < shaded < width * height), (name, shaded)
        args = dict(has_weather=False, camera=camera, pitch=pitch, outputs=6)
        before = scene.render(gl, reference, **args)[2]
        after = scene.render(gl, clipped, **args)[2]
        assert max(abs(a - b) for bs, as_ in zip(before, after) for a, b in zip(bs, as_)) <= 1e-4, name
        if coverage == 'partial':
            assert any(after[5]), name
        results[name] = dict(rasterized_pixels=shaded, pixels=width * height)
    rolled = dict(has_weather=False, camera=(25, 175, 0), pitch=-0.07, roll=0.45)
    width, height, image = overcast.render(gl, marker, **rolled)
    shaded = sum(x > 0.0 for x in image[0::4])
    assert 0 < shaded < width * height
    before = overcast.render(gl, reference, outputs=6, **rolled)[2]
    after = overcast.render(gl, clipped, outputs=6, **rolled)[2]
    assert any(after[5]) and max(abs(a - b) for bs, as_ in zip(before, after) for a, b in zip(bs, as_)) <= 1e-4
    results['rolled_horizon'] = dict(rasterized_pixels=shaded, pixels=width * height)
    return results


def half_volume_checks(gl, oit, resolve_oit):
    # A one-pixel foreground ridge falls between the low-res taps, with both wet and
    # cloud-on-cloud edges over the sky around it.
    width, height = 163, 93
    scene = VolumeScene(
        VolumeScene.band(5, 15, 0.65, VolumeScene.rain, 9, 15)
        | VolumeScene.band(7, 21, 0.76, VolumeScene.snow, 15, 20),
        {(x, z): (0.88, bottom, bottom + 78, colour) for x, a, b, bottom, colour in
         [(x, 5, 8, 220, (0.94, 0.87, 0.63)) for x in range(12, 16)]
         + [(x, 12, 16, 240, (0.55, 0.63, 0.84)) for x in range(14, 21)]
         for z in range(a, b)})
    pose = dict(width=width, height=height, terrain=lambda x, y: 65. if x == 81 or y < 21 + x // 8 else 2100.)
    full = scene.render(gl, oit, outputs=6, **pose)[2]
    low = scene.render(gl, oit, trace_mode=1, **pose)[2]
    resolved = scene.render(gl, resolve_oit, outputs=6, trace_mode=2, half=low, **pose)[2]
    full_alpha = [1 - v for v in full[1][0::4]]
    resolved_alpha = [1 - v for v in resolved[1][0::4]]
    errors = [abs(a - b) for a, b in zip(full_alpha, resolved_alpha)]
    ridge = [y * width + 81 for y in range(height)]
    assert max(resolved_alpha[pixel] for pixel in ridge) == 0
    assert max(full_alpha[pixel] for pixel in ridge) == 0
    # On the even/even taps the result is from the same ray as the reference.
    anchors = [y * width + x for y in range(0, height, 2) for x in range(0, width, 2)]
    assert max(errors[pixel] for pixel in anchors) <= 0.001
    # Pure depth-aware upsampling softly anti-aliases 1-pixel voxel cloud edges (max ~0.23)
    # while keeping mean alpha and colour error well under 0.008.
    assert max(errors) < 0.28 and sum(errors) / len(errors) < 0.008
    # Compare the ordered premultiplied colours independently of overall revealage.
    colour_errors = [abs(a - b) for ref, fast in zip(full[3:], resolved[3:])
                     for i, (a, b) in enumerate(zip(ref, fast)) if i % 4 != 3]
    assert max(colour_errors) < 0.25 and sum(colour_errors) / len(colour_errors) < 0.008
    changed = sum(1 for a, b in zip(full_alpha, resolved_alpha) if a != b)
    assert changed > 100, 'reconstruction did not exercise the half-resolution samples'
    return dict(width=width, height=height, clear_ridge_pixels=len(ridge),
                mean_alpha_error=sum(errors) / len(errors), max_alpha_error=max(errors),
                max_ordered_colour_error=max(colour_errors), reused_pixels_changed=changed)


def precipitation_ground_checks(gl, program):
    near = VolumeScene.band(6, 10, 0.75, VolumeScene.rain)
    far = VolumeScene.band(13, 17, 0.75, VolumeScene.snow)
    clouds = {(x, z): (0.88, 230., 304., (0.56, 0.63, 0.81))
              for x in range(10, 20) for z in range(7, 10)}
    scene = VolumeScene(near | far, clouds)
    ground = (1500., (-512, 0), 2, 2, lambda x, z: 160 <= z < 448)
    unrestricted = scene.render(gl, program)[2]
    masked = scene.render(gl, program, ground=ground)[2]
    far_only = VolumeScene(far, clouds).render(gl, program)[2]
    assert max(abs(a - b) for a, b in zip(masked, far_only)) < 0.0001
    assert max(abs(a - b) for a, b in zip(masked, unrestricted)) > 0.15

    # The near range shows the same rain as a scene without the distant snow, while clouds
    # still draw above the cutoff and over Farseer.
    limited = scene.render(gl, program, reach=480.)[2]
    near_only = VolumeScene(near, clouds).render(gl, program)[2]
    assert max(abs(a - b) for a, b in zip(limited, near_only)) < 0.0001
    dry = scene.render(gl, program, ground=ground, reach=480.)[2]
    cloud_only = VolumeScene(clouds=clouds).render(gl, program)[2]
    assert max(abs(a - b) for a, b in zip(dry, cloud_only)) < 0.0001
    assert max(dry[3::4]) > 0.2

    # Keep just the cached side of a storm that straddles a 32-block ownership edge.
    partial = (1500., (-512, 0), 2, 2, lambda x, z: x >= 32 and 160 <= z < 448)
    alpha = VolumeScene(near).render(gl, program, ground=partial, width=161, height=91)[2][3::4]
    row = alpha[45 * 161:46 * 161]
    assert max(row[:60]) > 0.2 and max(row[100:]) == 0

    # Several rain cells share a fully Farseer-owned pack. The same ray must resume
    # rendering later snowfall over cached ground, with clouds visible over both.
    pack = (1500., (-512, 0), 2, 2, lambda x, z: 256 <= z < 512)
    inside_pack = VolumeScene.band(8, 11, 0.75, VolumeScene.rain)
    packed = VolumeScene(inside_pack | far, clouds).render(gl, program, ground=pack)[2]
    assert max(abs(a - b) for a, b in zip(packed, far_only)) < 0.0001
    reverse = dict(camera=(25, 180, 920), direction=-1.)
    packed_reverse = VolumeScene(inside_pack | far, clouds).render(gl, program, ground=pack, **reverse)[2]
    far_reverse = VolumeScene(far, clouds).render(gl, program, **reverse)[2]
    assert max(far_reverse[3::4]) > 0.2
    assert max(abs(a - b) for a, b in zip(packed_reverse, far_reverse)) < 0.0001
    return dict(mask_matches_far_storm=True, reach_matches_near_storm=True, clouds_over_farseer=True,
                rain_visible_only_on_cached_side=True, rain_skips_whole_farseer_pack=True,
                reversed_ray_obeys_farseer=True)


def cloud_shadow_checks(gl, shaders, vertex):
    ray = (shaders.parent / 'shaderincludes/lodcloudshadow.fsh').read_text()
    program = gl.program(vertex, '#version 330 core\n' + ray + '''
uniform vec3 receiver;
uniform vec3 sun;
uniform vec2 envelope;
uniform sampler2D cloudGrid;
out vec4 color;
void main()
{
    vec2 cell = (receiver.xz + 300.0) / 50.0;
    float depth = traceCloudShadow(cell, (receiver.y - 250.0) / 50.0, sun, cloudGrid, 12, envelope);
    color = vec4(depth);
}
''')
    grid = [value for z in range(12) for x in range(12)
            for value in ((1., 0., 1.4, 3.8) if (x, z) == (7, 6) else (0., 0., 1.4, 3.8))]

    def blocked(receiver, sun, envelope):
        gl.fn('UseProgram', None, C.c_uint)(program)
        gl.uniform(program, 'receiver', receiver)
        gl.uniform(program, 'sun', sun)
        gl.uniform(program, 'envelope', envelope)
        return gl.render_target(program, 1, 1, [('cloudGrid', 12, 12, grid)])[2][0]

    diagonal = (math.sqrt(0.5), math.sqrt(0.5), 0.)
    cases = {
        'old_detached_patch': ((-25., 150., 25.), diagonal, 0.),
        'actual_slanted_shadow': ((-125., 150., 25.), diagonal, 1. - math.exp(-math.sqrt(2))),
        'directly_under_overhead_sun': ((75., 150., 25.), (0., 1., 0.), 1. - math.exp(-2.4)),
        'outside_cloud_at_zenith': ((110., 150., 25.), (0., 1., 0.), 0.),
        'above_cloud': ((75., 450., 25.), (0., 1., 0.), 0.),
    }
    report = {}
    for name, (receiver, sun, expected) in cases.items():
        normal = blocked(receiver, sun, (1.4, 3.8))
        fallback = blocked(receiver, sun, (-1.25, 11.))
        assert abs(normal - expected) < 1e-5 and abs(fallback - expected) < 1e-5, (name, normal, fallback)
        report[name] = normal
    assert blocked((-125., 150., 25.), diagonal, (1e20, -1e20)) == 0.
    return report


# --- Python reference of HorizonSunDiscMath.cs (0.5.4-dev.58: height-indexed angles + square sun) ------------
HALF_PI = math.pi * 0.5
INV_HALF_PI = 2.0 / math.pi


def disc_area_above(u):
    return max(0., min(1., 0.5 - 0.5 * u))


def disc_shadow_from_angle(theta, alpha, radius):
    a_flat = disc_area_above(-alpha / radius)
    if a_flat <= 1e-4:
        return 1. if theta > 1e-5 else 0.
    return max(0., min(1., (a_flat - disc_area_above((theta - alpha) / radius)) / a_flat))


def disc_shadow_from_rise(rise, alpha, radius):
    return disc_shadow_from_angle(math.atan(rise), alpha, radius)


def encode_blocker_texel(h1, d1, h2, d2):
    return tuple(max(0., min(1., v / 4096.)) for v in (h1, d1, h2, d2))


def ridge_blocker_texel(top, distance):
    """Normalized RGBA16 disc texel for a single ridge of height `top` at `distance` blocks sunward."""
    return encode_blocker_texel(top, distance, top, distance)


def blocker_angle_from_texel(tex, y):
    yn = y / 4096.
    s = 0.
    if tex[1] > 0.0002:
        s = max(s, (tex[0] - yn) / tex[1])
    if tex[3] > 0.0002:
        s = max(s, (tex[2] - yn) / tex[3])
    return math.atan(s)


def sample_horizon(tex, y, bias, ramp, alpha, radius):
    """tex: normalized 4-tuple ((H1, d1, H2, d2)/4096 in disc mode, or ceilings/4096 in point mode). alpha/radius in radians."""
    if not radius > 0.:
        return max(0., min(1., (tex[0] * 4096. - (y + bias)) / ramp))
    yc = y + bias
    return 0.5 * (disc_shadow_from_angle(blocker_angle_from_texel(tex, yc + 0.25 * ramp), alpha, radius)
                  + disc_shadow_from_angle(blocker_angle_from_texel(tex, yc + 0.75 * ramp), alpha, radius))


def coarse_disc_shadow(land, ray_base, along, alpha, radius):
    return 0.5 * (disc_shadow_from_rise((land - (ray_base + 1.5)) / along, alpha, radius)
                  + disc_shadow_from_rise((land - (ray_base + 4.5)) / along, alpha, radius))


def horizon_texture(far, full, size=2, normalized=False):
    """vhHorizonShadowMap as a 2-layer RGBA16 array. far/full: 4 floats per texel (normalized if normalized=True,
    else ceilings in blocks divided by 4096), or a full size*size*4 flat normalized float list."""
    def layer(c):
        if len(c) == size * size * 4:
            return list(c)
        vals = list(c) if normalized else [v / 4096. for v in c]
        return vals * (size * size)
    return ('vhHorizonShadowMap', size, size, layer(far) + layer(full), 2, 0x805B)


def horizon_unready():
    """What the game binds when the map is not ready: a zeroed 1x1x2 array, never a 2D texture."""
    return ('vhHorizonShadowMap', 1, 1, [0.] * 8, 2, 0x805B)


def point_sun(gl, program):
    """dev.56 behaviour: radius 0 (point sun)."""
    gl.uniform(program, 'vhSunDiscParams', (0., 0.))


def sun_disc_helpers(includes):
    text = (includes / 'lodfragmentinputs.fsh').read_text()
    return text[text.index('float vhDiscAreaAbove'):text.index('uniform float blockTextureStrength')]


def uniform_name(line):
    """The declared name of a `uniform TYPE NAME;` line, also when it carries a default (`= value;`)."""
    return line.split(';')[0].split('=')[0].split()[-1]


def projected_cloud_shadow_checks(gl, shaders, vertex):
    includes = shaders.parent / 'shaderincludes'
    ray = (includes / 'lodcloudshadow.fsh').read_text()
    finish = (includes / 'lodsurfacefinish.fsh').read_text()
    receiver = finish[finish.index('        vec2 vhCloudHeights'):finish.index('        vhCloudMix =')]
    used = set(re.findall(r'\bvh\w+\b', receiver))
    uniforms = [line for line in (includes / 'lodfragmentinputs.fsh').read_text().splitlines()
                if line.startswith('uniform ') and uniform_name(line) in used]
    bake = gl.program((shaders / 'lodcloudshadowprojection.vsh').read_text(),
                      (shaders / 'lodcloudshadowprojection.fsh').read_text().replace('#include lodcloudshadow.fsh', ray))
    sample = gl.program(vertex, '\n'.join(['#version 330 core', ray, *uniforms, '''
uniform vec3 worldPos;
uniform vec3 sunPosition;
out vec4 color;
void main()
{
    float yLevel = worldPos.y;
''', receiver, '    color = vec4(vhCloudBlocked);\n}']))
    width = 12
    size = (width + 32) * 2
    bounds = [1.4, 3.8, 0., 0.]
    use = gl.fn('UseProgram', None, C.c_uint)
    diagonal = (math.sqrt(0.5), math.sqrt(0.5), 0.)
    low = (math.sqrt(1. - 0.12 ** 2), 0.12, 0.)
    dawn_bounds = [-1.25, -0.25, 0., 0.]
    report = {}

    for name, sun, envelope, cases in (
        ('slanted', diagonal, bounds, [('under_cloud', (3.5, -2., 6.5), True),
                                       ('detached_patch', (5.5, -2., 6.5), False)]),
        ('overhead', (0., 1., 0.), bounds, [('under_cloud', (7.5, -2., 6.5), True),
                                           ('inside_layer', (7.5, 2.6, 6.5), True),
                                           ('above_cloud', (7.5, 4., 6.5), False),
                                           ('clear_tile', (8.5, -2., 6.5), False)]),
        ('low_sun', low, bounds, [('outside_cloud_grid', (-15.75, -1.25, 6.5), True),
                                   ('beyond_projection', (-1.4, 1.4, 6.5), True)]),
        ('dawn', (math.cos(math.radians(-2.25)), math.sin(math.radians(-2.25)), 0.), dawn_bounds,
         [('blocked', (0.5, -1.25, 6.5), True), ('dry', (0.5, -1.25, 7.5), False)]),
        ('unavailable_bounds', diagonal, None, [('under_cloud', (3.5, -2., 6.5), True)]),
        ('empty', diagonal, [1e20, -1e20, 0., 0.], [('clear_sky', (3.5, -2., 6.5), False)]),
    ):
        slab = dawn_bounds if name == 'dawn' else bounds
        grid = [value for z in range(width) for x in range(width)
                for value in (1. if (x, z) == (7, 6) else 0., 0., slab[0], slab[1])]
        has_bounds = envelope is not None
        texture_bounds = envelope if has_bounds else [0.] * 4
        use(bake)
        gl.uniform(bake, 'projectionSun', sun)
        gl.uniform(bake, 'projectionSize', size)
        gl.uniform(bake, 'boundsReady', has_bounds, integer=True)
        projected = gl.render_target(bake, size, size, [
            ('cloudMap', width, width, grid), ('weatherBounds', 1, 1, texture_bounds)
        ], output_format=0x822D)[2]

        use(sample)
        gl.uniform(sample, 'vhCloudOrigin', (0., 0.))
        gl.uniform(sample, 'vhCloudTileSize', 50.)
        gl.uniform(sample, 'vhCloudLevel', 250.)
        gl.uniform(sample, 'vhCloudWidth', width, integer=True)
        gl.uniform(sample, 'vhCloudShadowBoundsReady', has_bounds, integer=True)
        gl.uniform(sample, 'sunPosition', sun)
        textures = [('vhCloudMap', width, width, grid), ('vhCloudShadowBounds', 1, 1, texture_bounds),
                    ('vhCloudShadowProjection', size, size, projected)]
        for case, (x, y, z), darkened in cases:
            gl.uniform(sample, 'worldPos', (x * 50., y * 50. + 250., z * 50.))
            gl.uniform(sample, 'vhCloudProjection', (0., 0., 0., 0.))
            direct = gl.render_target(sample, 1, 1, textures)[2][0]
            gl.uniform(sample, 'vhCloudProjection', (sun[0] / max(sun[1], .05), sun[2] / max(sun[1], .05), 2. / size, 16.))
            cached = gl.render_target(sample, 1, 1, textures)[2][0]
            assert (direct > 0.5) == darkened, (name, case, direct)
            assert abs(direct - cached) < 0.001, (name, case, direct, cached)
            report[name + '/' + case] = dict(direct=direct, projected=cached)
    return report


def overlapping_shadow_checks(gl, shaders, vertex):
    includes = shaders.parent / 'shaderincludes'
    ray = (includes / 'lodcloudshadow.fsh').read_text()
    finish = (includes / 'lodsurfacefinish.fsh').read_text()
    shade_body = finish[finish.index('    float vhCloudBright'):finish.index('    vec4 terraColor')]
    used = set(re.findall(r'\bvh\w+\b', shade_body)) | {'vhSunDiscParams'}
    uniforms = [line for line in (includes / 'lodfragmentinputs.fsh').read_text().splitlines()
                if line.startswith('uniform ') and uniform_name(line) in used]
    uniforms.append(sun_disc_helpers(includes))
    program = gl.program(vertex, '\n'.join(['#version 330 core', ray, *uniforms, '''
uniform float facingShade;
uniform float testSteady;
uniform vec3 testSun;
uniform vec3 testWorldPos;
out vec4 color;
void main()
{
    vec3 worldPos = testWorldPos;
    vec3 sunPosition = testSun;
    float yLevel = 100.0, bandWeight = 0.0, vhSteady = testSteady;
    float vhHorizDist = length(worldPos.xz);
    float vhFaceFactor = 1.0;
    int vhFaceAxis = 0;
    float shade = facingShade;
''', shade_body, '    color = vec4(shade);\n}']))

    gl.fn('UseProgram', None, C.c_uint)(program)
    for name, value in {'testWorldPos': (0., 0., 0.), 'testSun': (0.6, 0.8, 0.0), 'testSteady': 1.0,
                        'vhCloudOrigin': (-500., -500.), 'vhCloudTileSize': 50., 'vhCloudLevel': 250.,
                        'vhShadowWrap': (4096., 4096.), 'vhShadowSpan': 8192., 'vhShadowReach': 4096.,
                        'vhFineShadowWrap': (1024., 1024.), 'vhFineShadowSpan': 2048., 'vhFineShadowReach': 1024.,
                        'vhCloudSunFade': 1.0, 'vhCloudShadowDepth': 0.55,
                        'vhTerrainShadowStrength': 0.60, 'vhSmallShadowShare': 0.75,
                        'vhLodShadowOffset': (0., 0., 0.), 'vhLodShadowFade': (400., 480.),
                        'vhLodShadowMatrix': [0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0.5, 0.5, 0.5, 1.]}.items():
        gl.uniform(program, name, value)
    for name, value in {'vhCloudShadowEnabled': 1, 'vhCloudShadowBoundsReady': 1, 'vhCloudWidth': 20,
                        'vhLodShadowMapReady': 0, 'vhHorizonShadowReady': 0}.items():
        gl.uniform(program, name, value, integer=True)
    point_sun(gl, program)

    report = {}
    for name, density, coarse, fine, facing in (
        ('cloud_wins', 1.6, 500., 500., 1.),
        ('half_cloud_no_bright_halo', 0.8 * math.log(2.0), 500., 500., 1.),
        ('terrain_under_partial_cloud', 0.2, 500., 500., 1.),
        ('fine_terrain_wins', 0., 0., 500., 1.),
        ('facing_wins', 0., 500., 500., 0.2),
    ):
        gl.uniform(program, 'facingShade', facing)
        shade = gl.render_target(program, 1, 1, [
            ('vhCloudMap', 20, 20, [density, 0., 0., 1.] * 400),
            ('vhCloudShadowBounds', 1, 1, [0., 1., 0., 0.]),
            ('vhShadowHeights', 1, 1, [coarse / 4096., 0., 0., 0.], None, 0x822A),
            ('vhFineShadowHeights', 1, 1, [fine / 4096., 0., 0., 0.], None, 0x822A),
            horizon_texture((0.,) * 4, (0.,) * 4),
            ('vhLodShadowMap', 2, 2, [1.0] * 4, None, 0x81A6),
        ])[2][0]
        blocked = 1. - math.exp(-density / 0.8)
        terrain = 1. if coarse else 0.75 if fine else 0.
        clear_cap = 1. - 0.60 * terrain
        cloud_cap = 1. - 0.55
        expected = min(facing, clear_cap + (cloud_cap - clear_cap) * blocked)
        assert abs(shade - expected) < 1e-5, (name, shade, expected)
        report[name] = shade

    # Dual-channel RG16 horizon shadow map + real 3D depth-compare handoff on cached terrain (0.5.4-dev.15,
    # refined dev.19: unbiased G crest ceiling + packed vertical-wall self-shadow at the 3D far endpoint).
    gl.uniform(program, 'facingShade', 1.0)
    gl.uniform(program, 'vhSmallShadowShare', 1.0)
    gl.uniform(program, 'vhLodShadowMapReady', 1, integer=True)
    gl.uniform(program, 'vhHorizonShadowReady', 1, integer=True)
    for name, world_pos, r_ceil, g_ceil, lod_depth, expected_shadowed in (
        # Inside 400m with lit 3D map: uses R (lit), never leaks G.
        ('horizon_inside_400_lit_uses_R', (-200., 0., 0.), 80., 160., 0.9, 0.0),
        # Inside 400m with blocked 3D map: 3D shadow stays at full strength.
        ('horizon_inside_400_3d_blocked', (-200., 0., 0.), 80., 160., 0.2, 1.0),
        # Midpoint 440m (fBox=0.5, fOcc=0.5) with blocked 3D map and R=0, G=1: must stay 1.0 (no dip).
        ('horizon_midpoint_440_3d_blocked_no_dip', (-440., 0., 0.), 0., 160., 0.2, 1.0),
        # Midpoint 440m (fBox=0.5, fOcc=0.5) with lit 3D map: blends shadow amounts (0.75) regardless of G height.
        ('horizon_midpoint_440_lit_blend_160', (-440., 0., 0.), 0., 160., 0.9, 0.75),
        ('horizon_midpoint_440_lit_blend_400', (-440., 0., 0.), 0., 400., 0.9, 0.75),
        # Sunward occluder edge at +440m (occluder at +488m -> fOcc=1.0, fBox=0.5) with lit 3D map: full G shadow.
        ('horizon_occluder_edge_440_uses_G', (440., 0., 0.), 80., 160., 0.9, 1.0),
        # Beyond 480m: full G shadow even with lit 3D map (3D lookup skipped).
        ('horizon_beyond_480_uses_G', (-520., 0., 0.), 80., 160., 0.9, 1.0),
        # dev.19 unsaturated G ramp (+0.5 / 3.0) at yLevel=100: ceil=102.0 -> 0.5; ceil=100.5 -> 0.0.
        ('horizon_g_ramp_midpoint', (-520., 0., 0.), 80., 102.0, 0.9, 0.5),
        ('horizon_g_ramp_threshold_zero', (-520., 0., 0.), 80., 100.5, 0.9, 0.0),
    ):
        gl.uniform(program, 'testWorldPos', world_pos)
        shade = gl.render_target(program, 1, 1, [
            ('vhCloudMap', 20, 20, [0., 0., 0., 1.] * 400),
            ('vhCloudShadowBounds', 1, 1, [0., 1., 0., 0.]),
            ('vhShadowHeights', 1, 1, [0., 0., 0., 0.], None, 0x822A),
            ('vhFineShadowHeights', 1, 1, [0., 0., 0., 0.], None, 0x822A),
            horizon_texture((r_ceil, 0., 0., 0.), (g_ceil, 0., 0., 0.)),
            ('vhLodShadowMap', 2, 2, [lod_depth] * 4, None, 0x81A6),
        ])[2][0]
        expected = 1.0 - 0.60 * expected_shadowed
        assert abs(shade - expected) < 2e-3, (name, shade, expected)
        report[name] = shade

    # 0.5.4-dev.19: Real lodhorizonshadow.fsh bake verification (unbiased G, bit-identical R +4/384 cutoff, G >= R).
    def run_bake(prog, hf):
        # MRT: layer 0 (far) and layer 1 (full) as two RGBA16 attachments, returned as (far, full) float lists.
        _, _, layers = gl.render_target(prog, 1024, 1024, [
            ('vhHeightField', 1024, 1024, hf, None, 0x822A),
        ], outputs=2, output_format=0x805B)
        return layers[0], layers[1]

    bake_prog = gl.program((shaders / 'lodhorizonshadow.vsh').read_text(),
                           (shaders / 'lodhorizonshadow.fsh').read_text())
    gl.fn('UseProgram', None, C.c_uint)(bake_prog)
    # Place a single tall spire at cell (512, 512) (h = 400) and a far spire at cell (614, 512) (dx = 102 cells = 816 blocks, h = 400)
    # on a flat h = 100 plain, with sunDir = (+1, 0), sunRise = 0.47 (climbFull at t=816 is 383.52 <= 384, climbFar is 385.4 > 384!).
    # gl.texture uploads GL_RGBA/GL_FLOAT into GL_R16, so pack 4 floats per texel.
    hf_data = [100.0 / 4096.0, 0.0, 0.0, 0.0] * (1024 * 1024)
    hf_data[(512 * 1024 + 512) * 4] = 400.0 / 4096.0
    hf_data[(512 * 1024 + 614) * 4] = 400.0 / 4096.0
    for k, v in {'vhSunDir': (1.0, 0.0), 'vhSunRise': 0.47, 'vhWrapUv': (0.5, 0.5),
                 'vhSpanBlocks': 8192.0, 'vhReachBlocks': 3568.0}.items():
        gl.uniform(bake_prog, k, v)
    gl.uniform(bake_prog, 'vhHorizonDiscMode', 0, integer=True)
    baked = run_bake(bake_prog, hf_data)
    def baked_rg(cx, cz):
        off = (cz * 1024 + cx) * 4
        return baked[0][off] * 4096.0, baked[1][off] * 4096.0
    # 1 cell (t=8) west of spire at (512,512) -> cell (511,512): G = 400 - 0.47*8 = 396.24 (unbiased!), R comes from flat plain/far spire.
    r_crest, g_crest = baked_rg(511, 512)
    assert abs(g_crest - (400.0 - 0.47 * 8.0)) < 0.2, ('bake_crest_G', g_crest)
    assert g_crest >= r_crest - 1e-3, ('bake_G_ge_R_crest', r_crest, g_crest)
    # Zero-floor plain with ONLY the t=816 spire: climbFull=383.52<=384 gives G=16.48, climbFar=385.4>384 gives R=0!
    hf_far = [0.0] * (1024 * 1024 * 4)
    hf_far[(512 * 1024 + 614) * 4] = 400.0 / 4096.0
    baked_far = run_bake(bake_prog, hf_far)
    off_512 = (512 * 1024 + 512) * 4
    r_cut, g_cut = baked_far[0][off_512] * 4096.0, baked_far[1][off_512] * 4096.0
    assert r_cut < 0.05, ('bake_R_cutoff_384_preserved', r_cut)
    assert abs(g_cut - (400.0 - 0.47 * 816.0)) < 0.25, ('bake_G_816_kept', g_cut)
    assert g_cut >= r_cut, ('bake_G_ge_R_cutoff', r_cut, g_cut)
    # Flat plain (h=100 everywhere) + 0.5-block slab step at (513,512) (h=100.5) at low sun (rise=0.01): G <= 100.5 - 0.08 = 100.42 < 100.5 -> zero FP!
    hf_slab = [100.0 / 4096.0, 0.0, 0.0, 0.0] * (1024 * 1024)
    hf_slab[(512 * 1024 + 513) * 4] = 100.5 / 4096.0
    gl.uniform(bake_prog, 'vhSunRise', 0.01)
    gl.uniform(bake_prog, 'vhHorizonDiscMode', 0, integer=True)
    baked_slab = run_bake(bake_prog, hf_slab)
    g_slab = baked_slab[1][off_512] * 4096.0
    assert g_slab < 100.5, ('bake_slab_no_self_shadow', g_slab)
    report['bake_crest_G'] = g_crest
    report['bake_R_cutoff'] = r_cut
    report['bake_G_cutoff'] = g_cut

    # 0.5.4-dev.57 MRT bake: the real lodhorizonshadow.fsh into two RGBA16 attachments (layer 0 far, layer 1 full).
    # A CPU emulation of the shader (and, for the point sun, of the dev.56 single-slope bake) is the reference.
    def hf_height(x, z):
        v = (140. + 90. * math.sin(x * 0.021) * math.cos(z * 0.017) + 60. * math.sin(x * 0.05 + z * 0.03)
             + 40. * math.sin(z * 0.11))
        if (x * 7 + z * 13) % 97 == 0:
            v += 220.  # isolated spires
        return max(0., v)

    def q16(v):
        return round(v / 4096. * 65535.) / 65535. * 4096.

    hf_mrt = [q16(hf_height(x, z)) for z in range(1024) for x in range(1024)]
    hf_mrt_data = [v for height in hf_mrt for v in (height / 4096., 0., 0., 0.)]

    def emulate_disc_bake(cx, cz):
        """0.5.4-dev.58 disc-mode two-blocker (H, d) bake in double precision. Returns normalized (far, full) 4-lists."""
        rel = ((cx + 0.5) / 1024. - 0.5) * 8192., ((cz + 0.5) / 1024. - 0.5) * 8192.
        if max(abs(rel[0]), abs(rel[1])) > 3568.:
            return [0.] * 4, [0.] * 4
        h0 = hf_mrt[cz * 1024 + cx]
        if h0 <= 0.:
            return [0.] * 4, [0.] * 4
        base_y = h0 + 2.0
        far_p1_s, far_p1_h, far_p1_d = 0., 0., 0.
        far_p2_sc, far_p2_h, far_p2_d = -1e9, 0., 0.
        far_p3_sc, far_p3_h, far_p3_d = -1e9, 0., 0.
        full_p1_s, full_p1_h, full_p1_d = 0., 0., 0.
        full_p2_sc, full_p2_h, full_p2_d = -1e9, 0., 0.
        full_p3_sc, full_p3_h, full_p3_d = -1e9, 0., 0.
        t = 8.
        for _ in range(230):
            if max(abs(rel[0] + t), abs(rel[1])) > 3568.:
                break
            hv = hf_mrt[cz * 1024 + ((cx + int(t) // 8) & 1023)]
            if hv > 0.:
                s_full = (hv - base_y) / t
                if s_full > full_p1_s:
                    full_p1_s, full_p1_h, full_p1_d = s_full, hv, t
                sc_full = hv - 0.005 * t
                if sc_full > full_p2_sc:
                    full_p2_sc, full_p2_h, full_p2_d = sc_full, hv, t
                sc_full3 = hv - 0.025 * t
                if sc_full3 > full_p3_sc:
                    full_p3_sc, full_p3_h, full_p3_d = sc_full3, hv, t
                if t >= 48.:
                    d_far = t + 4.
                    s_far = (hv - base_y) / d_far
                    if s_far > far_p1_s:
                        far_p1_s, far_p1_h, far_p1_d = s_far, hv, d_far
                    sc_far = hv - 0.005 * d_far
                    if sc_far > far_p2_sc:
                        far_p2_sc, far_p2_h, far_p2_d = sc_far, hv, d_far
                    sc_far3 = hv - 0.025 * d_far
                    if sc_far3 > far_p3_sc:
                        far_p3_sc, far_p3_h, far_p3_d = sc_far3, hv, d_far
            t += 8. if t < 1024. else 16.
            if t > 2560.:
                break
        if far_p1_d <= 0.:
            far_p1_h, far_p1_d = far_p2_h, far_p2_d
        if abs(far_p1_d - far_p2_d) < 1. and far_p3_d > 0.:
            far_p2_h, far_p2_d = far_p3_h, far_p3_d
        if full_p1_d <= 0.:
            full_p1_h, full_p1_d = full_p2_h, full_p2_d
        if abs(full_p1_d - full_p2_d) < 1. and full_p3_d > 0.:
            full_p2_h, full_p2_d = full_p3_h, full_p3_d
        return (list(encode_blocker_texel(far_p1_h, far_p1_d, far_p2_h, far_p2_d)),
                list(encode_blocker_texel(full_p1_h, full_p1_d, full_p2_h, full_p2_d)))

    def emulate_old_bake(cx, cz, rise):
        """dev.56's single-slope bake: R = far, G = full."""
        rel = ((cx + 0.5) / 1024. - 0.5) * 8192., ((cz + 0.5) / 1024. - 0.5) * 8192.
        if max(abs(rel[0]), abs(rel[1])) > 3568.:
            return 0., 0.
        far = full = 0.
        t = 8.
        for _ in range(230):
            if rise * t > 384.:
                break
            if max(abs(rel[0] + t), abs(rel[1])) > 3568.:
                break
            hv = hf_mrt[cz * 1024 + ((cx + int(t) // 8) & 1023)]
            full = max(full, hv - rise * t)
            if t >= 48. and rise * (t + 4.) <= 384.:
                far = max(far, hv - rise * (t + 4.))
            t += 8. if t < 1024. else 16.
            if t > 2560.:
                break
        return far, max(full, far)

    probes = [(512, 512), (511, 512), (300, 700), (700, 300), (100, 100), (900, 900), (640, 180), (200, 620),
              (40, 500), (1000, 20), (97, 5), (850, 400)]
    gl.fn('UseProgram', None, C.c_uint)(bake_prog)
    gl.uniform(bake_prog, 'vhSunDir', (1.0, 0.0))
    mrt = {}
    for label, disc_mode, rise in (('point', 0, 0.47), ('point_low', 0, 0.02), ('disc_heights', 1, 0.0)):
        gl.uniform(bake_prog, 'vhSunRise', rise)
        gl.uniform(bake_prog, 'vhHorizonDiscMode', disc_mode, integer=True)
        far, full = run_bake(bake_prog, hf_mrt_data)
        bad = 0
        if disc_mode == 0:
            bad += sum(1 for a, b in zip(far[0::4], full[0::4]) if b < a - 1e-6)
        else:
            # Every encoded pair has non-negative height and distance <= 1.0 (d <= 2564 / 4096), and full angle >= far angle at h0 + 2.
            for layer in (far, full):
                bad += sum(1 for v in layer if v < -1e-6 or v > 1.0 + 1e-6)
            for idx in range(0, len(far), 4):
                y_test = hf_mrt[idx // 4] + 2.0
                if y_test <= 2.0:
                    continue
                if blocker_angle_from_texel(full[idx:idx + 4], y_test) + 5e-4 < blocker_angle_from_texel(far[idx:idx + 4], y_test):
                    bad += 1
        assert bad == 0, ('bake_mrt_invariants', label, bad)
        worst = 0.
        for cx, cz in probes:
            off = (cz * 1024 + cx) * 4
            if disc_mode == 0:
                o_far, o_full = emulate_old_bake(cx, cz, rise)
                err = max(abs(far[off] * 4096. - o_far), abs(full[off] * 4096. - o_full))
                worst = max(worst, err)
                assert err < 0.2, ('bake_mrt_point_matches_dev56', label, cx, cz, err)
            else:
                e_far, e_full = emulate_disc_bake(cx, cz)
                for k in range(4):
                    worst = max(worst, abs(far[off + k] - e_far[k]), abs(full[off + k] - e_full[k]))
        assert worst < (0.2 if disc_mode == 0 else 2e-4), ('bake_mrt_matches_cpu', label, worst)
        mrt[label] = worst
    report['bake_mrt_worst_error'] = mrt

    # 0.5.4-dev.19: Packed, VH_PURE_SOLID, and Expanded wall self-shadow checks across all 4 readiness combos,
    # snapped vhLodShadowOffset, 440m no-dip, fractional share, dawn, grazing wall, roofs/undersides/foliage/water.
    def build_wall_program(defines):
        return gl.program(vertex, '\n'.join(['#version 330 core', *defines, ray, *uniforms, '''
uniform vec3 testWorldPos;
uniform vec3 testNormal;
uniform vec3 testSunPos;
uniform float testYLevel;
uniform int testFaceAxis;
uniform int testBand;
out vec4 color;
void main()
{
    vec3 worldPos = testWorldPos;
    vec3 sunPosition = testSunPos;
    vec3 normal = testNormal;
    float yLevel = testYLevel, dayLight = 1.0, bandWeight = 0.0, vhSteady = 1.0;
    float vhHorizDist = length(worldPos.xz);
    float vhFaceFactor = 1.0;
    int vhFaceAxis = testFaceAxis;
    int band = testBand;
#ifdef VH_PACKED
    const bool translucent = false;
#else
    bool translucent = (band == 1 || band == 2);
#endif
    float shade = 1.0;
''', shade_body, '    color = vec4(shade);\n}']))

    prog_packed = build_wall_program(['#define VH_PACKED'])
    prog_pure = build_wall_program(['#define VH_PACKED', '#define VH_PURE_SOLID'])
    prog_expanded = build_wall_program([])

    def eval_wall(prog, world_pos=(-520., 0., 0.), offset=(0., 0., 0.), normal=(-1., 0., 0.),
                  sun=(0.6, 0.8, 0.0), y_level=100.0, face_axis=2, band=0, share=1.0,
                  map3d=1, horizon=1, r_ceil=0., g_ceil=0., coarse_h=0., lod_depth=0.9,
                  baked_horizon=None, disc=None, normalized_horizon=False, shadow_wrap=(4096., 4096.),
                  shadow_sun=(0., 0., 0.), far_fade=-1.0, fine_h=0.):
        gl.fn('UseProgram', None, C.c_uint)(prog)
        for k, v in {'testWorldPos': world_pos, 'testNormal': normal, 'testSunPos': sun, 'testYLevel': y_level,
                     'vhShadowSunPos': shadow_sun, 'vhFarShadowFade': far_fade,
                     'vhCloudOrigin': (-500., -500.), 'vhCloudTileSize': 50., 'vhCloudLevel': 250.,
                     'vhShadowWrap': shadow_wrap, 'vhShadowSpan': 8192., 'vhShadowReach': 4096.,
                     'vhFineShadowWrap': (1024., 1024.), 'vhFineShadowSpan': 2048., 'vhFineShadowReach': 1024.,
                     'vhCloudShadowDepth': 0.0, 'vhTerrainShadowStrength': 0.60, 'vhSmallShadowShare': share,
                     'vhLodShadowOffset': offset, 'vhLodShadowFade': (400., 480.),
                     'vhLodShadowMatrix': [0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0., 0.5, 0.5, 0.5, 1.]}.items():
            gl.uniform(prog, k, v)
        for k, v in {'vhCloudShadowEnabled': 0, 'vhCloudShadowBoundsReady': 0, 'vhCloudWidth': 20,
                     'vhLodShadowMapReady': map3d, 'vhHorizonShadowReady': horizon,
                     'testFaceAxis': face_axis, 'testBand': band}.items():
            gl.uniform(prog, k, v, integer=True)
        if disc is None:
            point_sun(gl, prog)
        else:
            gl.uniform(prog, 'vhSunDiscParams', (disc[0], disc[1]))
        if not horizon:
            hor_tex = horizon_unready()
        elif baked_horizon is not None:
            hor_tex = horizon_texture(baked_horizon[0], baked_horizon[1], 1024, normalized=True)
        else:
            hor_tex = horizon_texture(r_ceil if isinstance(r_ceil, tuple) else (r_ceil, 0., 0., 0.),
                                      g_ceil if isinstance(g_ceil, tuple) else (g_ceil, 0., 0., 0.),
                                      normalized=normalized_horizon)
        return gl.render_target(prog, 1, 1, [
            ('vhCloudMap', 20, 20, [0., 0., 0., 1.] * 400),
            ('vhCloudShadowBounds', 1, 1, [0., 1., 0., 0.]),
            ('vhShadowHeights', 1, 1, [coarse_h / 4096., 0., 0., 0.], None, 0x822A),
            ('vhFineShadowHeights', 1, 1, [fine_h / 4096., 0., 0., 0.], None, 0x822A),
            hor_tex,
            ('vhLodShadowMap', 2, 2, [lod_depth] * 4, None, 0x81A6),
        ])[2][0]

    def assert_wall(name, got, expected_shadowed):
        expected = 1.0 - 0.60 * expected_shadowed
        assert abs(got - expected) < 2e-3, (name, got, expected)
        report[name] = got

    # Packed back-facing vertical wall (normal=-X, sun=+X) across 350 / 440 / 480 / 520m with G=0:
    assert_wall('packed_wall_350_lit_3d_untouched', eval_wall(prog_packed, world_pos=(-350., 0., 0.), lod_depth=0.9), 0.0)
    assert_wall('packed_wall_440_blocked_3d_no_dip', eval_wall(prog_packed, world_pos=(-440., 0., 0.), lod_depth=0.2), 1.0)
    assert_wall('packed_wall_480_snapped_edge', eval_wall(prog_packed, world_pos=(-460., 0., 0.), offset=(-20., 0., 0.), lod_depth=0.9), 1.0)
    assert_wall('packed_wall_470_snapped_inside', eval_wall(prog_packed, world_pos=(-490., 0., 0.), offset=(20., 0., 0.), lod_depth=0.9), 0.875 * 0.875 * (3.0 - 2.0 * 0.875))
    assert_wall('packed_wall_520_far_shadowed', eval_wall(prog_packed, world_pos=(-520., 0., 0.), lod_depth=0.9), 1.0)
    # VH_PURE_SOLID hardcodes vhFaceAxis=1 even on walls; abs(normal.y) < 0.5 catches walls while sparing horizontal tops.
    assert_wall('pure_solid_wall_520_shadowed', eval_wall(prog_pure, world_pos=(-520., 0., 0.), face_axis=1), 1.0)
    assert_wall('pure_solid_top_520_unshadowed', eval_wall(prog_pure, world_pos=(-520., 0., 0.), face_axis=1, normal=(0., 1., 0.)), 0.0)
    # Expanded geometry control: no wall term applied.
    assert_wall('expanded_wall_520_control', eval_wall(prog_expanded, world_pos=(-520., 0., 0.), face_axis=0), 0.0)
    # Fractional SmallShadowShare=0.5: flat 0.5 across 440m in daylight, and 0.25 at sun.y=0.055 (smoothstep(0.03,0.08,0.055)=0.5).
    assert_wall('packed_wall_share05_440_day', eval_wall(prog_packed, world_pos=(-440., 0., 0.), share=0.5, lod_depth=0.2), 0.5)
    assert_wall('packed_wall_share05_520_day', eval_wall(prog_packed, world_pos=(-520., 0., 0.), share=0.5, lod_depth=0.9), 0.5)
    assert_wall('packed_wall_share05_440_dawn', eval_wall(prog_packed, world_pos=(-440., 0., 0.), share=0.5, sun=(0.998486, 0.055, 0.0), lod_depth=0.2), 0.25)
    assert_wall('packed_wall_share05_520_dawn', eval_wall(prog_packed, world_pos=(-520., 0., 0.), share=0.5, sun=(0.998486, 0.055, 0.0), lod_depth=0.9), 0.25)
    # Dawn below 3D cutoff (sun.y=0.02 -> smoothstep=0): wall term stays 0.
    assert_wall('packed_wall_dawn_below_cutoff', eval_wall(prog_packed, world_pos=(-520., 0., 0.), sun=(0.9998, 0.02, 0.0)), 0.0)
    # Grazing cardinal wall (dot(normal, sun)==0), sun-facing wall, roof/top, underside, foliage, water: all 0.
    assert_wall('packed_wall_grazing_zero', eval_wall(prog_packed, world_pos=(-520., 0., 0.), normal=(0., 0., 1.)), 0.0)
    assert_wall('packed_wall_sunfacing_zero', eval_wall(prog_packed, world_pos=(-520., 0., 0.), normal=(1., 0., 0.)), 0.0)
    assert_wall('packed_top_roof_zero', eval_wall(prog_packed, world_pos=(-520., 0., 0.), normal=(0., 1., 0.), face_axis=1), 0.0)
    assert_wall('packed_underside_zero', eval_wall(prog_packed, world_pos=(-520., 0., 0.), normal=(0., -1., 0.), face_axis=1), 0.0)
    assert_wall('packed_foliage_zero', eval_wall(prog_packed, world_pos=(-520., 0., 0.), face_axis=5), 0.0)
    assert_wall('packed_water_zero', eval_wall(prog_packed, world_pos=(-520., 0., 0.), band=1), 0.0)
    # All 4 readiness combos:
    # (horizon=0, map3d=1) 12-step fallback + 3D map: 440m blocked stays 1.0, 520m shadows wall, and fractional share=0.75 with coarse=0.75 never exceeds coarse.
    assert_wall('fallback_3d_440_no_dip', eval_wall(prog_packed, world_pos=(-440., 0., 0.), horizon=0, map3d=1, lod_depth=0.2), 1.0)
    assert_wall('fallback_3d_520_wall', eval_wall(prog_packed, world_pos=(-520., 0., 0.), horizon=0, map3d=1, lod_depth=0.9), 1.0)
    assert_wall('fallback_3d_share075_anti_sun_blend', eval_wall(prog_packed, world_pos=(-440., 0., 0.), horizon=0, map3d=1, share=0.75, coarse_h=500., lod_depth=0.2), 0.75)
    assert_wall('fallback_3d_share075_coarse_wins', eval_wall(prog_packed, world_pos=(440., 0., 0.), horizon=0, map3d=1, share=0.75, coarse_h=500., lod_depth=0.2), 1.0)
    # (horizon=1, map3d=0) and (horizon=0, map3d=0): 3D map off -> NO wall term at 520m!
    assert_wall('horizon_only_3d_off_no_wall_ring', eval_wall(prog_packed, world_pos=(-520., 0., 0.), horizon=1, map3d=0), 0.0)
    assert_wall('fallback_only_3d_off_no_wall_ring', eval_wall(prog_packed, world_pos=(-520., 0., 0.), horizon=0, map3d=0), 0.0)

    # 0.5.4-dev.56 low-sun emergence on cached terrain. Shadows cast from vhShadowSunPos (clamped to
    # sin(1.5 deg), live azimuth) and fade with vhFarShadowFade; sunPosition stays the real sun.
    def low_sun(deg):
        y = math.sin(math.radians(deg))
        return (math.sqrt(1.0 - y * y), y, 0.0)

    def emergence(sun_y):
        lo, hi = -math.sin(math.radians(2.25)), math.sin(math.radians(1.5))
        t = min(1.0, max(0.0, (sun_y - lo) / (hi - lo)))
        return t * t * (3.0 - 2.0 * t)

    clamp_y = math.sin(math.radians(1.5))
    clamp_sun = (math.sqrt(1.0 - clamp_y * clamp_y), clamp_y, 0.0)
    raw_m1 = low_sun(-1.0)
    fade_m1 = emergence(raw_m1[1])
    # Legacy (fade -1, no shadow sun): a sun under the horizon casts nothing, as in dev.54.
    assert_wall('lowsun_off_negative_sun_unshadowed',
                eval_wall(prog_packed, world_pos=(-520., 0., 0.), sun=raw_m1, map3d=0, horizon=1, g_ceil=300.), 0.0)
    # Low-sun on: the horizon ceiling (baked from the clamped sun) shades at the emergence fade.
    assert_wall('lowsun_on_negative_sun_emerges',
                eval_wall(prog_packed, world_pos=(-520., 0., 0.), sun=raw_m1, map3d=0, horizon=1, g_ceil=300.,
                          shadow_sun=clamp_sun, far_fade=fade_m1), fade_m1)
    assert_wall('lowsun_on_below_emergence_unshadowed',
                eval_wall(prog_packed, world_pos=(-520., 0., 0.), sun=low_sun(-3.0), map3d=0, horizon=1, g_ceil=300.,
                          far_fade=0.0), 0.0)
    # Full fade from 1.5 deg on; the shadow sun is the live sun there.
    assert_wall('lowsun_on_plateau_2deg',
                eval_wall(prog_packed, world_pos=(-520., 0., 0.), sun=low_sun(2.0), map3d=0, horizon=1, g_ceil=300.,
                          shadow_sun=low_sun(2.0), far_fade=1.0), 1.0)

    # 0.5.4-dev.58 cached-terrain copy of the two-blocker (H, d) square-sun math (lodsurfacefinish.fsh + lodfragmentinputs.fsh):
    # horizon-only path (no 3D map) at -520, yLevel 100, full fade; same ridge scenarios as the vanilla patch.
    disc_r = math.radians(2.5)
    for label, alpha, ridge in (('top_rim', -0.4, 2.0), ('centre', 2.0, 2.0), ('bottom_rim', 4.5, 2.0),
                                ('low_sun_peek', -0.2, 0.8)):
        top = 100.0 + 1000. * math.tan(math.radians(ridge))
        ridge_tex = ridge_blocker_texel(top, 1000.)
        far_tex = ridge_blocker_texel(top, 1004.)
        expected = sample_horizon(ridge_tex, 100., 0.5, 3.0, math.radians(alpha), disc_r)
        sun = low_sun(2.0)
        disc = (math.radians(alpha), disc_r)
        assert_wall('disc_' + label, eval_wall(prog_packed, world_pos=(-520., 0., 0.), sun=sun, map3d=0, horizon=1,
                    r_ceil=far_tex, g_ceil=ridge_tex, normalized_horizon=True, shadow_sun=sun, far_fade=1.0, disc=disc), expected)
        assert_wall('disc_layer0_only_' + label, eval_wall(
            prog_packed, world_pos=(-520., 0., 0.), sun=sun, map3d=0, horizon=1, r_ceil=ridge_tex,
            g_ceil=(0., 0., 0., 0.), normalized_horizon=True, shadow_sun=sun, far_fade=1.0, disc=disc), 0.0)
        assert_wall('disc_not_ready_' + label, eval_wall(
            prog_packed, world_pos=(-520., 0., 0.), sun=sun, map3d=0, horizon=0, r_ceil=far_tex, g_ceil=ridge_tex,
            normalized_horizon=True, shadow_sun=sun, far_fade=1.0, disc=disc), 0.0)
    flat_tex = encode_blocker_texel(100., 8., 100., 8.)
    for alpha in (1.0, 3.0):
        assert_wall(f'disc_flat_low_sun_{alpha:g}', eval_wall(
            prog_packed, world_pos=(-520., 0., 0.), sun=low_sun(2.0), map3d=0, horizon=1, r_ceil=flat_tex,
            g_ceil=flat_tex, normalized_horizon=True, shadow_sun=low_sun(2.0), far_fade=1.0,
            disc=(math.radians(alpha), disc_r)), 0.0)

    # Low-sun mode uses the same live 3D map on both sides of the old elevation cutoff.
    below, above = (math.sqrt(1.0 - 0.0299 ** 2), 0.0299, 0.0), (math.sqrt(1.0 - 0.0301 ** 2), 0.0301, 0.0)
    for degrees, sun in ((1.5, clamp_sun), (1.71, below), (1.73, above), (2.5, low_sun(2.5))):
        for horizon in (0, 1):
            common = dict(world_pos=(-200., 0., 0.), sun=sun, horizon=horizon, shadow_sun=sun, far_fade=1.0)
            assert_wall(f'lowsun_3d_{degrees:g}_horizon{horizon}_blocked',
                        eval_wall(prog_packed, lod_depth=0.2, fine_h=500., **common), 1.0)
            assert_wall(f'lowsun_3d_{degrees:g}_horizon{horizon}_lit',
                        eval_wall(prog_packed, lod_depth=0.9, fine_h=500., **common), 0.0)
            assert_wall(f'lowsun_fine_fallback_{degrees:g}_horizon{horizon}',
                        eval_wall(prog_packed, map3d=0, fine_h=500., **common), 1.0)
    # Off preserves the legacy response on both sides of 1.72 deg.
    lo_off = eval_wall(prog_packed, world_pos=(-200., 0., 0.), sun=below, map3d=0, horizon=1, g_ceil=300., lod_depth=0.9)
    hi_off = eval_wall(prog_packed, world_pos=(-200., 0., 0.), sun=above, map3d=1, horizon=1, g_ceil=300., lod_depth=0.9)
    t = (0.0299 - 0.003) / (0.05 - 0.003)
    legacy_fade = t * t * (3.0 - 2.0 * t)
    assert abs(lo_off - (1.0 - 0.60 * legacy_fade)) < 2e-3, ('lowsun_off_below_legacy_fade', lo_off)
    assert abs(hi_off - 1.0) < 2e-3, ('lowsun_off_above_uses_lit_3d', hi_off)
    report['lowsun_off_172'] = (lo_off, hi_off)
    # The direct term already holds emergence for fine fallback, 3D PCF and the packed wall.
    for horizon in (0, 1):
        common = dict(sun=raw_m1, shadow_sun=clamp_sun, far_fade=fade_m1, horizon=horizon)
        assert_wall(f'lowsun_emerging_fine_horizon{horizon}',
                    eval_wall(prog_packed, world_pos=(-200., 0., 0.), map3d=0, fine_h=500., **common), fade_m1)
        assert_wall(f'lowsun_emerging_3d_horizon{horizon}',
                    eval_wall(prog_packed, world_pos=(-200., 0., 0.), lod_depth=0.2, **common), fade_m1)
        assert_wall(f'lowsun_emerging_wall_horizon{horizon}',
                    eval_wall(prog_packed, world_pos=(-520., 0., 0.), lod_depth=0.9, **common), fade_m1)

    # Off keeps dev.54 exactly: the 3D map's readiness drops both fallbacks at once.
    for name, coarse_h, fine_h in (('coarse', 110., 0.), ('fine', 0., 500.)):
        assert_wall('lowsun_off_no_horizon_above_' + name,
                    eval_wall(prog_packed, world_pos=(-200., 0., 0.), sun=above, map3d=1, horizon=0,
                              coarse_h=coarse_h, fine_h=fine_h, lod_depth=0.9), 0.0)
    # Once the 3D map is fully in (sun.y 0.1) on and off agree: the fallback has handed over completely.
    day = (math.sqrt(1.0 - 0.1 ** 2), 0.1, 0.0)
    for name, coarse_h, fine_h in (('coarse', 110., 0.), ('fine', 0., 500.)):
        on_day = eval_wall(prog_packed, world_pos=(-200., 0., 0.), sun=day, map3d=1, horizon=0, coarse_h=coarse_h,
                           fine_h=fine_h, lod_depth=0.9, shadow_sun=day, far_fade=1.0)
        off_day = eval_wall(prog_packed, world_pos=(-200., 0., 0.), sun=day, map3d=1, horizon=0, coarse_h=coarse_h,
                            fine_h=fine_h, lod_depth=0.9)
        assert abs(on_day - off_day) < 1e-5, ('lowsun_no_horizon_day_parity_' + name, on_day, off_day)

    # End-to-end RG16 bake -> packed receiver stepped-ridge fixture across 350 / 440 / 520m (sunRise=0.75, sun=(0.8,0.6,0)):
    # Summit cell (512,512) y=200; downwind slope cell (511,512) y=188 (G=200-6=194); isolated 4-block step at (550,512) y=104 -> (549,512) y=100 (G=98).
    hf_ridge = [100.0 / 4096.0, 0.0, 0.0, 0.0] * (1024 * 1024)
    hf_ridge[(512 * 1024 + 512) * 4] = 200.0 / 4096.0
    hf_ridge[(512 * 1024 + 511) * 4] = 188.0 / 4096.0
    hf_ridge[(512 * 1024 + 550) * 4] = 104.0 / 4096.0
    gl.fn('UseProgram', None, C.c_uint)(bake_prog)
    gl.uniform(bake_prog, 'vhSunDir', (1.0, 0.0))
    gl.uniform(bake_prog, 'vhSunRise', 0.75)
    gl.uniform(bake_prog, 'vhHorizonDiscMode', 0, integer=True)
    baked_ridge = run_bake(bake_prog, hf_ridge)
    ridge_sun = (0.8, 0.6, 0.0)
    for label, wx, depth in (('350', -350., 0.2), ('440', -440., 0.2), ('520', -520., 0.9)):
        # Upper-slope horizontal tread at cell center 8 blocks downwind of summit (y=188, baked G=194 -> full 1.0 shadow across fade).
        assert_wall(f'e2e_ridge_tread_{label}', eval_wall(
            prog_packed, world_pos=(wx, 0., 0.), normal=(0., 1., 0.), face_axis=1, sun=ridge_sun,
            y_level=188.0, lod_depth=depth, baked_horizon=baked_ridge, shadow_wrap=(4092.0 - wx, 4100.0)), 1.0)
        # Upper-crest back-facing cliff wall (y=198, baked G=194 -> G shadow=0, wall term holds 1.0 across fade).
        assert_wall(f'e2e_ridge_wall_{label}', eval_wall(
            prog_packed, world_pos=(wx, 0., 0.), normal=(-1., 0., 0.), face_axis=2, sun=ridge_sun,
            y_level=198.0, lod_depth=depth, baked_horizon=baked_ridge, shadow_wrap=(4092.0 - wx, 4100.0)), 1.0)
    # Known linear-filter cliff-foot limit (pre-existing, deferred): 2 blocks sunward of cell 511 center (toward summit cell 512, G=94),
    # linear blend drops G below 188.5 at 520m.
    assert_wall('e2e_cliff_foot_520_linear_limit', eval_wall(
        prog_packed, world_pos=(-520., 0., 0.), normal=(0., 1., 0.), face_axis=1, sun=ridge_sun,
        y_level=188.0, lod_depth=0.9, baked_horizon=baked_ridge, shadow_wrap=(4094.0 + 520.0, 4100.0)), 0.0)
    # Known coarse-grid sub-cell limit: tread y=100 positioned 1 block west of the 4-block riser at cell 550 (549.5*8 + 3 = 4399)
    # at sunRise=0.75 (baked G=98 < 100.5 -> 0 at 520m under linear filtering, 1 inside 3D).
    assert_wall('e2e_subcell_tread_350_3d', eval_wall(
        prog_packed, world_pos=(-350., 0., 0.), normal=(0., 1., 0.), face_axis=1, sun=ridge_sun,
        y_level=100.0, lod_depth=0.2, baked_horizon=baked_ridge, shadow_wrap=(549.5 * 8.0 + 3.0 + 350.0, 4100.0)), 1.0)
    assert_wall('e2e_subcell_tread_520_coarse_limit', eval_wall(
        prog_packed, world_pos=(-520., 0., 0.), normal=(0., 1., 0.), face_axis=1, sun=ridge_sun,
        y_level=100.0, lod_depth=0.9, baked_horizon=baked_ridge, shadow_wrap=(549.5 * 8.0 + 3.0 + 520.0, 4100.0)), 0.0)

    # The cached receiver at the vanilla edge consumes the same frame fade and weather cap.
    gl.fn('UseProgram', None, C.c_uint)(program)
    for key, value in {'testWorldPos': (0., 0., 0.), 'testSteady': 0., 'facingShade': 1.,
                       'vhCloudProjection': (0., 0., 1. / 64., 0.),
                       'vhCloudShadowDepth': RAIN_CLOUD_DIAL, 'vhTerrainShadowStrength': 0.}.items():
        gl.uniform(program, key, value)
    for key in ('vhLodShadowMapReady', 'vhHorizonShadowReady'):
        gl.uniform(program, key, 0, integer=True)
    for degrees in RAIN_LIGHT_SUN_DEGREES:
        fade, ambient, weather_loss = localized_rain_light(degrees)
        angle = math.radians(degrees)
        for key, value in {'testSun': (math.cos(angle), math.sin(angle), 0.),
                           'vhCloudSunFade': fade, 'vhCloudWeatherLoss': weather_loss}.items():
            gl.uniform(program, key, value)
        for blocked, expected in ((0., ambient), (1., RAIN_AMBIENT)):
            shade = gl.render_target(program, 1, 1, [
                ('vhCloudShadowProjection', 2, 2, [blocked, 0., 0., 1.] * 4),
                ('vhCloudShadowBounds', 1, 1, [0., 1., 0., 0.]),
            ])[2][0]
            lit = ambient * shade
            label = f'localized_rain_{degrees:g}_' + ('cloud' if blocked else 'dry')
            assert abs(lit - expected) < 1e-5, (label, lit, expected)
            report[label] = lit
    return report


def rain_tuft_checks(gl, program):
    # A shallow storm front keeps the pixel-to-block scale similar across the tracked tufts.
    # Leave dry sky on both sides so the same frames also exercise the feathered rim.
    scene = VolumeScene(VolumeScene.band(14, 15, 0.75, VolumeScene.rain, 11, 18))
    width, height = 201, 181
    pose = dict(camera=(25, 125, 0), wind=(0., 0.), width=width, height=height)

    def render(clock, gain=RAIN_TUFT_GAIN, bend=RAIN_TUFT_BEND):
        return scene.render(gl, program, clock=clock, tuft_gain=gain, tuft_bend=bend, weave_amp=0., **pose)[2]

    baseline = render(0., 0.)
    assert baseline == render(1., 0.), 'gain-zero rain must be static'
    assert baseline == render(1., 0., (0., 0.)), 'bend must leave gain-zero rain unchanged'
    baseline_alpha = baseline[3::4]
    first, later = render(0.), render(0.5)
    assert first != render(0., bend=(0., RAIN_TUFT_BEND[1])), 'lateral bend must affect the tufts'
    assert first != render(0., bend=(RAIN_TUFT_BEND[0], 0.)), 'vertical bend must affect the tufts'

    def tuft_signal(frame):
        # Divide out the static optical depth so correlation follows the animated density alone.
        return [math.log1p(-actual) / math.log1p(-base) - 1. if base > 0. else 0.
                for actual, base in zip(frame[3::4], baseline_alpha)]

    before, after = tuft_signal(first), tuft_signal(later)
    shifts = []
    search = range(-13, 14)
    for y0 in (height * 36 // 100, height * 46 // 100):
        for x0 in range(width * 3 // 8, width * 5 // 8, 7):
            pixels = [y * width + x for y in range(y0, y0 + 25) for x in range(x0, x0 + 7)]
            pattern = [before[i] for i in pixels]
            mean = statistics.fmean(pattern)
            centered = [value - mean for value in pattern]

            def correlation(shift):
                candidate = [after[i + shift * width] for i in pixels]
                mean_shifted = statistics.fmean(candidate)
                variance = sum((value - mean_shifted) ** 2 for value in candidate)
                return sum(a * (b - mean_shifted) for a, b in zip(centered, candidate)) / math.sqrt(variance)

            min_alpha = min(baseline_alpha[i + shift * width] for shift in search for i in pixels)
            assert min_alpha > 0.005, ('motion tile left the storm interior', x0, y0, min_alpha)
            shifts.append(max(search, key=correlation))

    # OpenGL readback starts at the bottom, so falling features move to lower row indices.
    median_shift = statistics.median(shifts)
    lower, _, upper = statistics.quantiles(shifts, method='inclusive')
    shift_spread = upper - lower
    assert median_shift < -1., ('rain did not fall', shifts)
    assert shift_spread >= 2.5, ('rain moved in lockstep', shifts)

    # A deeper front averages opacity over more of the noise field than the tracking slice.
    scene = VolumeScene(VolumeScene.band(18, 20, 0.75, VolumeScene.rain, 11, 18))
    baseline = render(0., 0.)
    baseline_alpha = baseline[3::4]

    def channel_sums(frame):
        return tuple(sum(frame[channel::4]) for channel in range(4))

    def weighted_rgb(sums):
        # Readback RGB is already premultiplied by alpha.
        return tuple(value / sums[3] for value in sums[:3])

    rim = []
    for y in range(height * 3 // 10, height * 3 // 5):
        row = baseline_alpha[y * width:(y + 1) * width]
        peak = max(row)
        rim.extend((y * width + x, 0.08 * peak) for x, a in enumerate(row) if a < 0.35 * peak)

    phases = 24
    measurements = []
    worst_rim_iou = 1.
    for phase in range(phases):
        frame = render(64. * (phase + 0.5) / phases)
        measurements.append(channel_sums(frame))
        intersection = union = 0
        for i, threshold in rim:
            original = baseline_alpha[i] >= threshold
            current = frame[i * 4 + 3] >= threshold
            intersection += original and current
            union += original or current
        worst_rim_iou = min(worst_rim_iou, intersection / union)
    assert worst_rim_iou >= 0.90, ('rain rim footprint drifted', worst_rim_iou)

    base_sums = channel_sums(baseline)
    mean_sums = tuple(statistics.fmean(values) for values in zip(*measurements))
    alpha_ratio = mean_sums[3] / base_sums[3]
    rgb_ratios = tuple(a / b for a, b in zip(weighted_rgb(mean_sums), weighted_rgb(base_sums)))
    assert max(abs(ratio - 1.) for ratio in (alpha_ratio, *rgb_ratios)) <= 0.03, (alpha_ratio, rgb_ratios)

    return dict(tile_shifts_px=shifts, median_shift_px=median_shift, shift_iqr_px=shift_spread,
                phases=phases, alpha_ratio=alpha_ratio,
                alpha_weighted_rgb_ratios=rgb_ratios, min_rim_iou=worst_rim_iou)


def rain_weave_checks(gl, program):
    # The front covers x = -250..300 and z = 700..1000, with 25-block linear filtering
    # beyond each end. The rain base is flat so individual rays can isolate the two gates.
    scene = VolumeScene(VolumeScene.band(16, 22, 0.75, VolumeScene.rain, 9, 20))
    width, height = 201, 151
    pose = dict(camera=(25, 180, 0), wind=(0., 0.), width=width, height=height)

    def render(**settings):
        return scene.render(gl, program, **pose, **settings)[2]

    static = render(tuft_gain=0., weave_amp=0.)
    assert static == render(clock=17., tuft_gain=0., weave_amp=0., weave_phases=(0.25, 0.75)), \
        'zero gain and weave must restore static rain at any phase'
    first = render(tuft_gain=0.)
    later = render(clock=15., tuft_gain=0.)
    interior, rim, underside = [], [], []
    for y in range(height):
        slope_y = 0.24 * (2. * (y + 0.5) / height - 1.)
        for x in range(width):
            index = (y * width + x) * 4
            if static[index + 3] <= 0.:
                continue
            slope_x = 0.42 * (2. * (x + 0.5) / width - 1.)
            delta = abs(first[index + 3] - later[index + 3])
            if abs(slope_x) * 1025. < 240. and 75. < 180. + slope_y * 1025. < 180.:
                interior.append(delta)
            # Rays are already beyond 95% coverage at the first possible wet depth.
            if abs(slope_x) * 675. > 252.5:
                rim.append(index)
            # These rays reach the front less than 24 blocks below cloud base.
            if 180. + slope_y * 675. > 221.:
                underside.append(index)

    interior_motion = statistics.fmean(interior)
    assert len(interior) > 1000 and interior_motion > 0.005, ('broad shafts did not visibly move', interior_motion)
    for name, indices in [('outer rim', rim), ('cloud underside', underside)]:
        assert len(indices) > 30, (name, 'fixture has too few visible pixels', len(indices))
        assert all(first[i:i + 4] == later[i:i + 4] == static[i:i + 4] for i in indices), (name, 'weave changed pixels')

    # Average across a deeper storm spanning several 512-block noise tiles. The shallower
    # front above is for isolating the rim and base, where local density changes are visible.
    class DeepFront(VolumeScene):
        size = 64
        origin = (-1550, -100)
        cloud_origin = origin

    deep_front = DeepFront(VolumeScene.band(16, 54, 0.35, VolumeScene.rain, 5, 58))

    def appearance(frame):
        r, g, b, a = (sum(frame[channel::4]) for channel in range(4))
        return (a / (width * height), r / a, g / a, b / a)

    reference = appearance(deep_front.render(gl, program, **pose, tuft_gain=0., weave_amp=0.)[2])
    ratios = []
    for clock in range(0, 64, 3):
        frame = deep_front.render(gl, program, **pose, clock=clock)[2]
        ratios.append(tuple(a / b for a, b in zip(appearance(frame), reference)))
    ranges = tuple((min(values), max(values)) for values in zip(*ratios))
    assert all(0.97 <= low <= high <= 1.03 for low, high in ranges), ('rain appearance across phases', ranges)

    shifted = VolumeScene(scene.weather)
    shifted.origin = (scene.origin[0] + 8192, scene.origin[1] - 8192)
    shifted.cloud_origin = (scene.cloud_origin[0] + 8192, scene.cloud_origin[1] - 8192)
    camera_x, camera_y, camera_z = pose['camera']
    shifted_pose = dict(pose, camera=(camera_x + 8192, camera_y, camera_z - 8192))
    assert render(clock=15.) == shifted.render(gl, program, clock=15., **shifted_pose)[2], \
        'coordinate wrap changed rain with tufts and weave active'

    return dict(mean_interior_opacity_change=interior_motion, exact_static_parity=True,
                exact_rim_pixels=len(rim), exact_underside_pixels=len(underside), phases=len(ratios),
                opacity_ratio_range=ranges[0], alpha_weighted_rgb_ratio_ranges=ranges[1:],
                exact_coordinate_wrap=True)


def patch_cloud_shader(game_assets, name):
    repo = Path(__file__).resolve().parents[1]
    game_assets = game_assets.resolve()
    game = game_assets.parents[1]
    source = game_assets / f'shaders/{name}.fsh'
    project = repo / 'tests/VintageHorizons.Checks/VintageHorizons.Checks.csproj'
    with tempfile.TemporaryDirectory(prefix=f'vh-{name}-') as directory:
        patched = Path(directory) / f'{name}.fsh'
        command = ['dotnet', 'run', '--project', str(project), '--configuration', 'Release',
                   f'-p:VINTAGE_STORY={game}', '--', f'--{name}-patch', str(source), str(patched)]
        result = subprocess.run(command, cwd=repo, capture_output=True, text=True)
        assert result.returncode == 0, result.stdout + result.stderr
        return source.read_text(encoding='ascii'), patched.read_text(encoding='ascii')


def game_cloud_fragment(game_assets, code, defines):
    def expand(source):
        return re.sub(r'^#include[ \t]+(\S+)[ \t]*$',
                      lambda m: expand((game_assets / 'shaderincludes' / m[1]).read_text(encoding='ascii')),
                      source, flags=re.MULTILINE)
    first_line, body = expand(code).split('\n', 1)
    return first_line + '\n' + defines + body


def game_cloud_vertex(game_assets, name):
    # Use the game's interpolation with the harness's vertex-ID full-screen triangle.
    vertex = (game_assets / f'shaders/{name}.vsh').read_text(encoding='ascii')
    vertex = vertex.replace('layout(location = 0) in vec2 p;', '')
    return re.sub(r'(void\s+main\s*\(\s*\)\s*\{)', r'\1'
                  '\n    vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2) * 2.0 - 1.0;', vertex)


def cloudmap_programs(gl, game_assets):
    vertex = game_cloud_vertex(game_assets, 'cloudmap')
    return tuple(gl.program(vertex, game_cloud_fragment(game_assets, source, '#define DYNLIGHTS 1\n#define SHADOWQUALITY 0\n'))
                 for source in patch_cloud_shader(game_assets, 'cloudmap'))


def rain_lift_states(scene):
    rain, snow, hail = scene.rain, scene.snow, scene.hail
    band = scene.band
    weather = band(5, 8, 0.05, rain) | band(8, 11, 1., rain) | band(12, 15, 0.86, rain)
    weather |= band(16, 19, 0.75, hail) | band(20, 23, 0.95, snow)
    moved = {(x + 1, z + 1): cell for (x, z), cell in weather.items()} | band(8, 11, 0.65, snow)
    # Vanilla rainOverlayPattern darkens both raining tiles and pre-rain rain-cloud fronts (~0.55).
    overlay_cells = set(weather) | set(band(2, 5, 0., 0))
    moved_overlay = set(moved) | set(band(2, 5, 0., 0))
    size = scene.size
    sunlit = [29800 + (17 * x + 23 * z) % 2800 for z in range(size) for x in range(size)]
    reference, visible = sunlit[:], sunlit[:]
    for label, dial, ticks, cells, overlay in (
        ('off', 0., 1024, weather, overlay_cells),
        ('one-tick-up', 1., 1, weather, overlay_cells),
        ('easing-up', 1., 120, weather, overlay_cells),
        ('half-settled', 0.5, 1024, weather, overlay_cells),
        ('full-settled', 1., 1024, weather, overlay_cells),
        ('one-tick-above-cap', 1.25, 1, weather, overlay_cells),
        ('max-settled', 1.25, 1024, weather, overlay_cells),
        ('moving-mixed-front', 1.25, 20, moved, moved_overlay),
        ('easing-down', 0., 150, moved, moved_overlay),
        ('dry-easing', 0., 25, {}, set()),
        ('dry-recovered', 0., 1024, {}, set()),
    ):
        for i, top_brightness in enumerate(sunlit):
            coord = (i % size, i // size)
            brightness = int(top_brightness * 0.55) if coord in overlay else top_brightness
            amount, kind = cells.get(coord, (0., 0))
            intensity = min(1., max(0., (amount - 0.02) / 0.98))
            ref_darkening = min(1., dial) * 0.18 * intensity
            visible_darkening = dial * (0.75 * intensity ** 0.72 if kind in (rain, hail) else 0.18 * intensity)
            limit = ticks * 32
            ref_target = int(brightness * (1. - ref_darkening))
            visible_target = int(brightness * (1. - visible_darkening))
            reference[i] += max(-limit, min(limit, ref_target - reference[i]))
            visible[i] += max(-limit, min(limit, visible_target - visible[i]))
        assert all(top >= a >= b for top, a, b in zip(sunlit, reference, visible)), label
        yield label, cells, sunlit, reference, visible


def rain_lift_checks(gl, program, dev64, game_assets, ordered):
    stock, patched = cloudmap_programs(gl, game_assets)
    scene = VolumeScene()
    size = scene.size
    flash = (0., 545., 350., 0.8)
    pose = dict(width=65, height=37, clock=0.31, wind=(0.12, 0.07))
    cx, cy, cz = scene.camera
    map_offset = (scene.cloud_origin[0] + size * 25. - cx, 250. - cy,
                  scene.cloud_origin[1] + size * 25. - cz)
    identity = [1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1.]
    fixtures = {
        'day': (1., (1., 1., 1., 0.), (0.6, 0.6, 0.6, 1.), 0.14, None),
        'sunset': (0.55, (1., 0.65, 0.28, 1.), (0.4, 0.28, 0.2, 1.), 0.29, None),
        'colored-fog': (0.65, (0.58, 0.33, 0.8, 0.8), (0.12, 0.36, 0.75, 1.), 0.41, (0.8, 0.2, 0.1)),
        'black-night': (0., (0., 0., 0., 0.), (0., 0., 0., 1.), 0., None),
        'fallback-lightning': (0.35, (0.6, 0.3, 0.1, 0.7), (0.1, 0.23, 0.32, 1.), 0.22, None),
        'ordered-lightning': (0.35, (0.6, 0.3, 0.1, 0.7), (0.1, 0.23, 0.32, 1.), 0.22, None),
    }

    def cloudmap(shader, light, reference, visible, sunlit=None, *, ready, tile_lightning=False):
        daylight, glow, fog, fog_min, point_light = light
        gl.fn('UseProgram', None, C.c_uint)(shader)
        for name, value in {
            'width': float(size), 'dayLight': daylight, 'globalCloudBrightness': 1.,
            'rgbaFogIn': fog, 'fogMinIn': fog_min, 'sunPosition': (0.1, 0.22, 0.97),
            # Keep the source geometry for rain bases while isolating precipitation RGB.
            'alpha': 0., 'mapOffset': map_offset, 'viewMatrix': identity,
            'pointLights[0]': (0., 70., 545.), 'pointLightColors[0]': point_light or (0., 0., 0.),
            'nightVisionStrength': 0.25 if point_light else 0.,
            'vhFlashes[0]': flash, 'vhFlashColour': FLASH_COLOUR,
        }.items():
            gl.uniform(shader, name, value)
        gl.uniform(shader, 'pointLightQuantity', int(point_light is not None), integer=True)
        gl.uniform(shader, 'vhRainLiftReady', int(ready), integer=True)
        gl.uniform(shader, 'vhFlashCount', int(tile_lightning), integer=True)
        top_values = sunlit if sunlit is not None else reference
        data1 = [component for b in reference for component in (0, 23000, 28000, b)]
        data2 = [component for a, b, top in zip(reference, visible, top_values)
                 for component in (0, a - b, max(0, top - a), 0)]
        return gl.render_target(shader, size, size, [
            ('mapData1', size, size, data1, None, 0x805B, 0x1402),
            ('mapData2', size, size, data2, None, 0x805B, 0x1402),
            ('glow', 1, 1, glow),
        ], outputs=2)[2]

    def check_packing(sunlit_baseline, ref_baseline, shaded):
        _, top_rgb = sunlit_baseline
        ref_cells, ref_rgb = ref_baseline
        cells, rgb = shaded
        top_tolerance, top_worst, rain_tolerance, rain_worst = 0., 0., 0., 0.
        for i in range(0, len(cells), 4):
            assert (cells[i], cells[i + 2], cells[i + 3]) == (ref_cells[i], ref_cells[i + 2], ref_cells[i + 3])
            packed = cells[i + 1]
            expected_top = tuple(a - b for a, b in zip(top_rgb[i:i + 3], rgb[i:i + 3]))
            expected_rain = tuple(a - b for a, b in zip(ref_rgb[i:i + 3], rgb[i:i + 3]))
            if packed == 0.:
                assert max(map(abs, expected_top)) < 2e-6 and max(map(abs, expected_rain)) < 2e-6, (
                    expected_top, expected_rain)
                continue
            bits = struct.unpack('<I', struct.pack('<f', packed))[0]
            assert 0x00800000 <= bits < 0x7f800000, bits
            word = bits - 0x00800000
            assert 0 < word < 0x7e000000 and (word & 0x001fffff), word
            step = math.ldexp(1., ((word >> 21) & 15) - 12) / 127.
            decoded_top = tuple(((word >> shift) & 127) * step for shift in (0, 7, 14))
            rain_frac = (word >> 25) / 62.
            decoded_rain = tuple(value * rain_frac for value in decoded_top)
            err_top = max(abs(a - b) for a, b in zip(decoded_top, expected_top))
            assert err_top <= step * 0.5 + 1e-5, (expected_top, decoded_top, step)
            rain_bound = step * 0.5 + max(expected_top) / 124. + 1e-5
            err_rain = max(abs(a - b) for a, b in zip(decoded_rain, expected_rain))
            assert err_rain <= rain_bound, (expected_rain, decoded_rain, rain_bound)
            top_tolerance = max(top_tolerance, step * 0.5)
            top_worst = max(top_worst, err_top)
            rain_tolerance = max(rain_tolerance, rain_bound)
            rain_worst = max(rain_worst, err_rain)
        return top_tolerance, top_worst, rain_tolerance, rain_worst

    summary, ambient = {}, {}
    for name, light in fixtures.items():
        ordered_flash = flash if name == 'ordered-lightning' else None
        fallback = name == 'fallback-lightning'
        rgb_error, tile_error, rain_tile_error, max_visible_drop = 0., 0., 0., 0.
        packing_tolerance, rain_packing_tolerance = 0., 0.
        original_extinction = None
        full_reference = None
        full_drop = 0.
        compared = 0
        for label, weather, sunlit, reference, visible in rain_lift_states(scene):
            scene.weather = weather
            sunlit_baseline = cloudmap(patched, light, sunlit, sunlit, sunlit, ready=False, tile_lightning=fallback)
            baseline = cloudmap(patched, light, reference, visible, sunlit, ready=False, tile_lightning=fallback)
            shaded = cloudmap(patched, light, reference, visible, sunlit, ready=True, tile_lightning=fallback)
            top_tol, top_err, rain_tol, rain_err = check_packing(sunlit_baseline, baseline, shaded)
            rendered = scene.render(gl, program, cloud_maps=shaded, flash=ordered_flash, **pose)[2]
            expected = scene.render(gl, program, cloud_maps=baseline, flash=ordered_flash, **pose)[2]
            legacy_expected = scene.render(gl, dev64, cloud_maps=baseline, flash=ordered_flash, **pose)[2]
            assert expected == legacy_expected, (name, label, 'reference precipitation differs from dev.64')
            extinction = rendered[3::4]
            assert extinction == expected[3::4], (name, label, 'extinction')
            assert (max(extinction) > 0.) == bool(weather), (name, label, 'empty fixture')
            if original_extinction is None:
                original_extinction = extinction
            if compared < 7:
                assert extinction == original_extinction, (name, label, 'dial changed extinction')
            error_rgb = max(abs(a - b) for a, b in zip(rendered, expected))
            assert error_rgb <= rain_tol + 4e-6, (name, label, 'precipitation RGB', error_rgb, rain_tol)
            if name == 'black-night' or label == 'dry-recovered':
                assert not any(shaded[0][1::4]) and rendered == expected, (name, label, 'nonzero lift')
            if label == 'off' and name != 'black-night':
                # Vanilla rain-overlay tiles carry top lift with zero rain fraction, leaving rain exact.
                assert any(shaded[0][1::4]) and rendered == expected, (name, label, 'off-dial top lift or rain drift')
            if name == 'black-night':
                assert all(value == 0. for i, value in enumerate(rendered) if i % 4 != 3), label
            drop = max(a - b for a, b in zip(baseline[1], shaded[1]))
            if label == 'dry-easing' and name != 'black-night':
                assert drop > 0., (name, 'dry tile brightness snapped back')
            if label == 'full-settled':
                full_reference, full_drop = baseline, drop
            if label == 'max-settled':
                assert baseline == full_reference, (name, 'the reference changed above 100%')
                brightest_delta = max(range(0, len(shaded[1]), 4), key=lambda i: sunlit_baseline[1][i] - shaded[1][i])
                overlay_idx = 4 * (3 * size + 14)
                ambient[name] = (
                    shaded[0][brightest_delta + 1],
                    shaded[1][brightest_delta:brightest_delta + 3],
                    sunlit_baseline[1][brightest_delta:brightest_delta + 3],
                    shaded[0][overlay_idx + 1],
                    shaded[1][overlay_idx:overlay_idx + 3],
                    sunlit_baseline[1][overlay_idx:overlay_idx + 3],
                )
                for variant in ('direct', 'volume'):
                    current, legacy = ordered[variant]
                    output = scene.render(gl, current, cloud_maps=shaded, flash=ordered_flash, outputs=6, **pose)[2]
                    ref_output = scene.render(gl, current, cloud_maps=baseline, flash=ordered_flash, outputs=6, **pose)[2]
                    legacy_output = scene.render(gl, legacy, cloud_maps=baseline, flash=ordered_flash, outputs=6, **pose)[2]
                    assert ref_output == legacy_output, (name, variant, 'reference OIT differs from dev.64')
                    assert output[:3] == ref_output[:3] and [p[3] for p in output[3:]] == [p[3] for p in ref_output[3:]], (
                        name, variant, 'OIT alpha or revealage changed')
                    oit_rgb_err = max(abs(a - b) for p, q in zip(output[3:], ref_output[3:]) for a, b in zip(p[:3], q[:3]))
                    assert oit_rgb_err <= rain_tol + 4e-6, (name, variant, 'OIT precipitation RGB', oit_rgb_err, rain_tol)
                vanilla = cloudmap(stock, light, reference, visible, sunlit, ready=False)
                if fallback:
                    unlit = scene.render(gl, program, cloud_maps=vanilla, **pose)[2]
                    assert max(a - b for a, b in zip(expected, unlit)) > 0.02, name
                else:
                    # Separately linked shaders may differ by a few floating point roundings.
                    vanilla_error = max(abs(a - b) for first, second in zip(baseline, vanilla)
                                        for a, b in zip(first, second))
                    assert vanilla_error < 2e-6, (name, 'unready patch differs from vanilla', vanilla_error)
                    if ordered_flash:
                        unlit = scene.render(gl, program, cloud_maps=baseline, **pose)[2]
                        assert max(a - b for a, b in zip(expected, unlit)) > 0.02, name
                if name == 'day':
                    assert drop > full_drop + 0.03, ('the visible dimming stopped at 100%', drop, full_drop)
                    uncorrected = scene.render(gl, program, cloud_maps=(baseline[0], shaded[1]), **pose)[2]
                    assert max(b - a for a, b in zip(uncorrected, expected)) > 0.02, 'missing RGB lift went undetected'
            compared += 1
            rgb_error = max(rgb_error, error_rgb)
            tile_error = max(tile_error, top_err)
            rain_tile_error = max(rain_tile_error, rain_err)
            packing_tolerance = max(packing_tolerance, top_tol)
            rain_packing_tolerance = max(rain_packing_tolerance, rain_tol)
            max_visible_drop = max(max_visible_drop, drop)
        assert max_visible_drop > 0.03 or name == 'black-night', (name, max_visible_drop)
        summary[name] = dict(states=compared, exact_extinction=True, exact_dev64_reference=True,
                             max_precipitation_rgb_error=rgb_error,
                             max_tile_top_rgb_error=tile_error, max_tile_rain_rgb_error=rain_tile_error,
                             max_top_packing_tolerance=packing_tolerance,
                             max_rain_packing_tolerance=rain_packing_tolerance,
                             max_visible_cloud_rgb_drop=max_visible_drop)
    return summary, ambient


def ordered_cloud_programs(gl, shaders, dev64_body):
    ordered = {}
    for variant in ('direct', 'volume', 'clouds'):
        name = f'lodprecipitation{variant}'
        vertex = (shaders / f'{name}.vsh').read_text()
        ordered[variant] = tuple(gl.program(vertex, weather_fragment(shaders, f'{name}.fsh', body).replace(
            '#version 330 core', '#version 330 core\n#define USEOIT 1', 1)) for body in (None, dev64_body))
    return ordered


def cloud_top_checks(gl, game_assets, ordered, ambient):
    native_vertex = game_cloud_vertex(game_assets, 'cloudvolumetric')
    native = []
    full_native = []
    for index, source in enumerate(patch_cloud_shader(game_assets, 'cloudvolumetric')):
        fragment = game_cloud_fragment(game_assets, source, '#define USEOIT 1\n')
        full_native.append(gl.program(native_vertex, fragment))
        # Call the real traversal with exact rays, before the game's curvature and dither.
        traverse = fragment.split('void main(){', 1)[0]
        tile_size_arg = ', 50.0' if index == 1 else ''
        native.append(gl.program(native_vertex, traverse + f"""
uniform vec3 probeOrigin;
uniform vec3 probeDirection;
uniform float probeFar;
void main() {{
    OITreveal = vec4(1.0);
    vec4 k = traverse(probeOrigin, probeDirection, probeFar, 0.0{tile_size_arg});
    outReveal = vec4(1.0 - k.a);
    outGlow = vec4(0.0, 0.0, 0.0, k.a);
    OITaccumulation0 = k;
    OITaccumulation1 = OITaccumulation2 = vec4(0.0);
}}
"""))

    scene = VolumeScene()
    size = scene.size
    cell = (14, 3)
    # Shared exponent -1, three distinct 7-bit channels, and a nonzero rain fraction.
    word = (23 << 25) | (11 << 21) | (32 << 14) | (64 << 7) | 127
    encoded = struct.unpack('<f', struct.pack('<I', word + 0x00800000))[0]
    lift = (0.5, 32. / 127., 16. / 127.)
    base_rgb = (0.125, 0.20, 0.28)

    def maps(base, height, density, payload=encoded, rgb=base_rgb):
        cloud_map = [0., 0., 0., 0.] * (size * size)
        cloud_col = [0., 0., 0., 0.] * (size * size)
        offset = 4 * (cell[1] * size + cell[0])
        cloud_map[offset:offset + 4] = [density, payload, (base - 250.) / 50., (base + height - 250.) / 50.]
        cloud_col[offset:offset + 4] = [*rgb, 1.]
        return cloud_map, cloud_col

    def ordered_render(shader, inputs, camera, pitch, **kwargs):
        return scene.render(gl, shader, width=1, height=1, camera=camera, pitch=pitch, has_weather=False,
                            cloud_maps=inputs, outputs=6, output_format=0x8814, **kwargs)[2]

    def native_render(shader, inputs, camera, ray, ready, full=False):
        gl.fn('UseProgram', None, C.c_uint)(shader)
        uniforms = {}
        textures = [('cloudMap', size, size, inputs[0]), ('cloudCol', size, size, inputs[1])]
        if full:
            # Centre pixel shoots straight up through the tile using the untouched native main.
            uniforms.update(iMvpMatrix=[1., 0., 0., 0., 0., 0., 1., 0., 0., 800., 0., 0.,
                                        0., camera[1] + 800., 0., 1.],
                            cloudOffset=(scene.cloud_origin[0] + size * 25. - camera[0], 250.,
                                         scene.cloud_origin[1] + size * 25. - camera[2]),
                            cloudMapWidth=float(size))
            gl.uniform(shader, 'FrameWidth', 1, integer=True)
            textures.extend((name, 1, 1, [1., 0., 0., 1.]) for name in ('depthTex', 'liquidDepth'))
        else:
            uniforms.update(probeOrigin=((camera[0] - scene.cloud_origin[0]) / 50., (camera[1] - 250.) / 50.,
                                         (camera[2] - scene.cloud_origin[1]) / 50.),
                            probeDirection=ray, probeFar=18.)
        for name, value in uniforms.items():
            gl.uniform(shader, name, value)
        gl.uniform(shader, 'vhRainLiftPublished', int(ready), integer=True)
        return gl.render_target(shader, 1, 1, textures, outputs=6, output_format=0x8814)[2]

    def smooth(low, high, x):
        f = max(0., min(1., (x - low) / (high - low)))
        return f * f * (3. - 2. * f)

    def optical_mean(tau):
        # expm1 provides an independent reference even for optically thin intersection segments.
        return 1. / tau - 1. / math.expm1(tau)

    def check(before, after, expected, label, rgb_lift=lift):
        assert before[:3] == after[:3] and [p[3] for p in before[3:]] == [p[3] for p in after[3:]], label
        alpha = after[2][3]
        assert alpha > 0.01 and all(math.isfinite(v) for p in after for v in p), (label, after)
        rgb = tuple(sum(p[ch] - q[ch] for p, q in zip(after[3:], before[3:])) / alpha for ch in range(3))
        assert max(abs(v - expected * color) for v, color in zip(rgb, rgb_lift)) < 2e-5, (label, rgb, expected)
        return rgb[0] / lift[0]

    report = {}
    base = 210.
    for height, density in ((25., 1.6), (350., 1.2)):
        top = base + height
        weight = smooth(25., 300., height)
        u = optical_mean(density * height / 50.)
        inside = 0.85
        thin_inside = 0.95
        cases = [
            ('below', base - 70., 71., math.pi / 2, u),
            ('above', top + 70., 71., -math.pi / 2, 1. - u),
            ('inside-down', base + inside * height, 71., -math.pi / 2,
             inside * (1. - optical_mean(density * inside * height / 50.))),
            ('inside-thin-up', base + thin_inside * height, 71., math.pi / 2,
             thin_inside + (1. - thin_inside) * optical_mean(density * (1. - thin_inside) * height / 50.)),
        ] + [(f'side-{h}', base + h * height, 20., 0., h) for h in (0.25, 0.5, 0.65, 0.8)]
        for label, eye, z, pitch, h in cases:
            camera = (25., eye, z)
            ray = (0., math.sin(pitch), 0. if pitch else 1.)
            expected = smooth(0.40 - 0.05 * weight, 0.60 + 0.15 * weight, h)
            with_lift, zero = maps(base, height, density), maps(base, height, density, 0.)
            entry = {}
            for name, (shader, legacy) in ordered.items():
                prior = ordered_render(legacy, with_lift, camera, pitch)
                assert ordered_render(shader, zero, camera, pitch) == prior, (name, label, 'zero payload vs dev.64')
                after = ordered_render(shader, with_lift, camera, pitch)
                entry[name] = check(prior, after, expected, (name, height, label))
            old = native_render(native[0], with_lift, camera, ray, False)
            assert native_render(native[1], zero, camera, ray, True) == old, (label, 'native zero payload')
            assert native_render(native[1], with_lift, camera, ray, False) == old, (label, 'native publication lost')
            fresh = native_render(native[1], with_lift, camera, ray, True)
            entry['native'] = check(old, fresh, expected, ('native', height, label))
            report[f'{int(height)}-{label}'] = entry

        # Actual native main with the gate disabled, then enabled again on the same fixture.
        camera = (25., base - 70., 71.)
        source = maps(base, height, density)
        stock = native_render(full_native[0], source, camera, None, False, full=True)
        patch_off = native_render(full_native[1], source, camera, None, False, full=True)
        patch_on = native_render(full_native[1], source, camera, None, True, full=True)
        assert stock == patch_off and patch_on[:3] == stock[:3] and stock[2][3] > 0.1
        if height == 25.:
            assert any(a[0] > b[0] for a, b in zip(patch_on[3:], stock[3:])), 'native full shader restored no light'

    # Feed real packed storm and non-raining rain-overlay tiles from the producing pass into each
    # consumer under daylight, colored fog, night, and cloudmap lightning. At the sunlit top, both
    # must reach the undarkened sunlit cloud RGB within packing tolerance.
    camera = (25., 510., 20.)
    report['producer_lighting'] = []
    for name, (payload, rgb, sunlit_rgb, overlay_payload, overlay_rgb, overlay_sunlit) in ambient.items():
        for kind, packed_val, base_val, expected_sunlit in (
            ('storm', payload, rgb, sunlit_rgb),
            ('overlay', overlay_payload, overlay_rgb, overlay_sunlit),
        ):
            word = struct.unpack('<I', struct.pack('<f', packed_val))[0] - 0x00800000 if packed_val else 0
            step = math.ldexp(1., ((word >> 21) & 15) - 12) / 127. if packed_val else 0.
            rgb_lift = tuple(((word >> shift) & 127) * step for shift in (0, 7, 14))
            assert any(rgb_lift) == (name != 'black-night'), (name, kind)
            if kind == 'overlay':
                assert (word >> 25) == 0, (name, 'non-raining overlay tile must carry zero rain fraction')
            assert max(abs((b + l) - s) for b, l, s in zip(base_val, rgb_lift, expected_sunlit)) <= step * 0.5 + 2e-5, (
                name, kind, base_val, rgb_lift, expected_sunlit)
            zero, source = maps(base, 350., 1.2, 0., base_val), maps(base, 350., 1.2, packed_val, base_val)
            for variant, (shader, _) in ordered.items():
                check(ordered_render(shader, zero, camera, 0.), ordered_render(shader, source, camera, 0.),
                      1., (variant, name, kind), rgb_lift)
            ray = (0., 0., 1.)
            check(native_render(native[1], zero, camera, ray, True), native_render(native[1], source, camera, ray, True),
                  1., ('native', name, kind), rgb_lift)
        report['producer_lighting'].append(name)

    # Lightning is added to either height without changing the restoration or extinction.
    for name, (shader, _) in ordered.items():
        camera = (25., 510., 20.)
        zero, source = maps(base, 350., 1.2, 0.), maps(base, 350., 1.2)
        flash = (0., 50., 500., 1.)
        plain = ordered_render(shader, zero, camera, 0.)
        flashed = ordered_render(shader, zero, camera, 0., flash=flash)
        assert any(a[0] > b[0] for a, b in zip(flashed[3:], plain[3:])), name
        check(flashed, ordered_render(shader, source, camera, 0., flash=flash), 1., (name, 'lightning'))
    return report


def volume_checks(gl, shaders, destination, game_assets, report_path):
    gl.weather_bounds_program = gl.program((shaders / 'lodweatherbounds.vsh').read_text(),
                                          (shaders / 'lodweatherbounds.fsh').read_text())
    vertex = (shaders / 'lodprecipitationvolume.vsh').read_text()
    fragment = weather_fragment(shaders, 'lodprecipitationvolume.fsh')
    program = gl.program(vertex, fragment)
    dev64_body = dev64_weather_body(shaders)
    dev64 = gl.program(vertex, weather_fragment(shaders, 'lodprecipitationvolume.fsh', dev64_body))
    ordered = ordered_cloud_programs(gl, shaders, dev64_body)
    report = {}
    report['rain_lift'], ambient = rain_lift_checks(gl, program, dev64, game_assets, ordered)
    report['cloud_tops'] = cloud_top_checks(gl, game_assets, ordered, ambient)

    def run(name, scene, image=False, **settings):
        width, height, data = scene.render(gl, program, **settings)
        assert all(math.isfinite(value) for value in data), name
        assert min(data[3::4]) >= 0 and max(data[3::4]) <= 1.000001, name
        offset = (height // 2 * width + width // 2) * 4
        centre = data[offset:offset + 4]
        report[name] = dict(centre=centre, mean_opacity=sum(data[3::4]) / (width * height))
        if image:
            pixels = bytearray()
            for i in range(0, len(data), 4):
                x, y = (i // 4) % width, (i // 4) // width
                background = (0.59, 0.65, 0.71) if y >= height * 0.40 else (
                    (0.26, 0.31, 0.26) if (x // 18 + y // 13) % 3 else (0.31, 0.36, 0.32))
                for channel in range(3):
                    colour = data[i + channel] + (1.0 - data[i + 3]) * background[channel]
                    pixels.append(round(min(1.0, max(0.0, colour)) * 255))
            png(destination / f'{name}.png', width, height, pixels)
        return centre, data

    def alpha(name, scene, **settings):
        return run(name, scene, **settings)[0][3]

    band = VolumeScene.band
    rain, snow, hail = VolumeScene.rain, VolumeScene.snow, VolumeScene.hail
    light = VolumeScene(band(6, 11, 0.05, rain))
    heavy = VolumeScene(band(6, 11, 0.75, rain))
    long_path = VolumeScene(band(6, 20, 0.75, rain))
    assert alpha('dry', VolumeScene(band(6, 11, 0.02, 0))) == 0
    assert 0 < alpha('light', light) < alpha('heavy', heavy) < alpha('long-path', long_path)
    assert alpha('barely-wet', VolumeScene(band(6, 11, 0.0201, rain))) > 0, 'typed threshold survives R8'
    assert alpha('above', heavy, camera=(25, 320, 0)) == 0
    assert alpha('inside', long_path, camera=(25, 180, 320)) > 0
    assert alpha('inside-turn', long_path, camera=(25, 180, 500), direction=-1.) > 0
    assert alpha('terrain-occlusion', long_path, terrain=180.) == 0
    assert alpha('water-occlusion', long_path, water=180.) == 0
    near = alpha('near-handoff', VolumeScene(band(2, 3, 0.75, rain)))
    assert near == 0
    approach = VolumeScene(band(4, 5, 0.75, rain))
    assert 0 < alpha('mid-handoff', approach) < alpha('outside-handoff', approach, camera=(25, 180, -100))
    # A displaced camera can look through the player footprint and still see rain beyond it.
    offset = (0., 150.)
    assert alpha('through-handoff', VolumeScene(band(4, 5, 0.75, rain)), player_offset=offset) == 0
    assert alpha('beyond-handoff', VolumeScene(band(9, 10, 0.75, rain)), player_offset=offset) > 0

    def over(front, back):
        return [a + (1.0 - front[3]) * b for a, b in zip(front, back)]

    def compare(actual, expected):
        assert max(abs(a - b) for a, b in zip(actual, expected)) < 2e-4, (actual, expected)

    # All three layers are distant enough to mostly share the engine's furthest OIT bin.
    foreground = band(14, 17, 0.8, rain)
    background = band(23, 29, 0.85, snow)
    middle = {(x, z): (0.95, 145., 228., (0.81, 0.60, 0.48))
              for z in range(19, 21) for x in range(9, 21)}
    front = run('ordering-front', VolumeScene(foreground))[0]
    cloud = run('ordering-cloud', VolumeScene(clouds=middle))[0]
    back = run('ordering-back', VolumeScene(background))[0]
    hidden = run('ordering-cloud-before-fall', VolumeScene(background, middle))[0]
    in_front = run('ordering-fall-before-cloud', VolumeScene(foreground, middle))[0]
    combined = run('ordering-three-layers', VolumeScene(foreground | background, middle), image=True)[0]
    assert min(front[3], cloud[3], back[3]) > 0.05
    compare(hidden, over(cloud, back))
    compare(in_front, over(front, cloud))
    compare(combined, over(front, over(cloud, back)))
    assert max(abs(a - b) for a, b in zip(combined, over(back, over(cloud, front)))) > 0.025

    # A vertical ray intersects precipitation and cloud in the same horizontal cell.
    cell = (14, 2)
    precipitation_cell = {cell: (0.9, rain)}
    cloud_cell = {cell: (1.0, *VolumeScene.default_cloud[1:])}
    for name, pitch, y, cloud_first in [
        ('looking-down', -math.pi / 2, 385, True), ('looking-up', math.pi / 2, 95, False)
    ]:
        pose = dict(camera=(25, y, 20), pitch=pitch)
        cloud = run(f'{name}-cloud', VolumeScene(clouds=cloud_cell), **pose)[0]
        for kind in (rain, snow, hail):
            local = run(f'{name}-local-{kind}', VolumeScene({cell: (0.9, kind)}, cloud_cell), **pose)[0]
            compare(local, cloud)
        # Follow the same ray with a detached camera outside the player's footprint.
        pose['player_offset'] = (-220., 0.)
        fall = run(f'{name}-fall', VolumeScene(precipitation_cell), **pose)[0]
        cloud = run(f'{name}-cloud', VolumeScene(clouds=cloud_cell), **pose)[0]
        together = run(name, VolumeScene(precipitation_cell, cloud_cell), **pose)[0]
        assert min(fall[3], cloud[3]) > 0.03, (name, fall, cloud)
        compare(together, over(cloud, fall) if cloud_first else over(fall, cloud))

    precipitation = {}
    for name, kind in [('rain', rain), ('snow', snow), ('hail', hail)]:
        scene = VolumeScene(band(4, 12, 0.75, kind))
        centre, a = run(name, scene, image=True)
        _, b = run(f'{name}-moving', scene, clock=0.23)
        motion = sum(abs(before - after) for before, after in zip(a[3::4], b[3::4])) / (len(a) // 4)
        assert motion > 0.0005, (name, motion)
        assert all((before == 0) == (after == 0) for before, after in zip(a[3::4], b[3::4])), name
        report[name]['mean_opacity_change'] = motion
        precipitation[name] = centre[0] / centre[3]
    assert precipitation['rain'] < precipitation['hail'] < precipitation['snow']
    report['rain_tufts'] = rain_tuft_checks(gl, program)
    report['rain_weave'] = rain_weave_checks(gl, program)

    shifted = VolumeScene(heavy.weather)
    shifted.origin = (heavy.origin[0] + 8192, heavy.origin[1] - 8192)
    shifted.cloud_origin = (heavy.cloud_origin[0] + 8192, heavy.cloud_origin[1] - 8192)
    compare(run('coordinate-wrap', shifted, camera=(25 + 8192, 180, -8192))[0], report['heavy']['centre'])

    # Variable bases and shifted cloud placement exercise the two independent grid walkers.
    shape = band(7, 14, 0.85, rain, 10, 15) | band(8, 14, 0.75, snow, 15, 19)
    deck = {cell: (1.7, 205. + 12 * (cell[0] % 4) + 3 * (cell[1] % 3), 291.,
            (0.54, 0.58, 0.63)) for cell in shape}
    run('mixed-storm', VolumeScene(shape, deck), image=True, width=321, height=181)

    # Wind slant tilts the entire rain curtain downwind as it descends, and organic edges
    # feather smoothly across multiple pixels rather than cutting along a vertical prism wall.
    shower = VolumeScene({(x, z): (0.85, rain) for x in range(13, 16) for z in range(10, 13)})
    def centroid_shift(wind_vec):
        w, h, data = shower.render(gl, program, camera=(25, 165, -80), wind=wind_vec, width=201, height=113)
        def row_centroid(y):
            alphas = [data[(y * w + x) * 4 + 3] for x in range(w)]
            total = sum(alphas)
            return sum(x * a for x, a in enumerate(alphas)) / total if total > 0 else None, alphas
        top_x, _ = row_centroid(int(h * 0.64))
        low_x, low_alphas = row_centroid(int(h * 0.24))
        assert top_x is not None and low_x is not None
        peak = max(low_alphas)
        feathered = sum(1 for a in low_alphas if 0.02 * peak < a < 0.75 * peak)
        return low_x - top_x, feathered
    east_shift, east_feather = centroid_shift((0.32, 0.0))
    west_shift, _ = centroid_shift((-0.32, 0.0))
    assert east_shift > 8.0 and west_shift < -8.0, (east_shift, west_shift)
    assert east_feather >= 12, east_feather
    report['wind_slant_and_organic_edge'] = dict(east_shift_px=east_shift, west_shift_px=west_shift,
                                                 feathered_edge_pixels=east_feather)

    report['precipitation_ground'] = precipitation_ground_checks(gl, program)
    report['cloud_ordering'] = cloud_order_checks(gl, program, destination)
    report['cloud_shadow'] = cloud_shadow_checks(gl, shaders, vertex)
    report['projected_cloud_shadow'] = projected_cloud_shadow_checks(gl, shaders, vertex)
    report['overlapping_shadows'] = overlapping_shadow_checks(gl, shaders, vertex)
    compose = native_compositor(gl, game_assets, vertex)
    report['stock_oit'] = probe_stock_oit(gl, game_assets, vertex, compose)
    direct_fragment = weather_fragment(shaders, 'lodprecipitationdirect.fsh')
    resolve_vertex = (shaders / 'lodweatherresolve.vsh').read_text()
    resolve_fragment = (shaders / 'lodweatherresolve.fsh').read_text()
    clouds_vertex = (shaders / 'lodprecipitationclouds.vsh').read_text()
    clouds_fragment = weather_fragment(shaders, 'lodprecipitationclouds.fsh')
    report['ordered_oit'] = ordered_oit_checks(gl, vertex, fragment, direct_fragment,
                                               resolve_vertex, resolve_fragment,
                                               clouds_vertex, clouds_fragment,
                                               program, compose)
    report_path.write_text(json.dumps(report, indent=2) + '\n')
    print(json.dumps(report, indent=2))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--game', type=Path, required=True)
    parser.add_argument('--out', type=Path, required=True, help='output directory or a .json report path with --volume')
    parser.add_argument('--volume', action='store_true')
    args = parser.parse_args()
    report_file = args.volume and args.out.suffix.lower() == '.json' and not args.out.is_dir()
    destination = args.out.with_suffix('') if report_file else args.out
    destination.mkdir(parents=True, exist_ok=True)
    shaders = Path(__file__).resolve().parents[1] / 'VintageHorizons/assets/dodenslandscapes/shaders'
    gl = GL(args.game)
    try:
        if args.volume:
            report_path = args.out if report_file else destination / 'volume-results.json'
            volume_checks(gl, shaders, destination, args.game / 'assets/game', report_path)
            return
        program = gl.program((shaders / 'lodrainshafts.vsh').read_text(),
                             weather_fragment(shaders, 'lodrainshafts.fsh'))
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
            if name == 'inside':
                assert sum(counts[1:]) == 0, 'diagnostic columns overlap the local player'
            else:
                assert sum(counts[1:]) > 0, ('Fixture never hit rain', name)
            report[name] = dict(clear=counts[0], bright_column=counts[1], dark_column=counts[2])
            png(args.out / f'{name}.png', w, h, data)
        assert report['foreground']['clear'] > report['outside']['clear'], 'Foreground failed to hide columns'
        ground = (1600., (-512, 0), 2, 2, lambda x, z: True)
        assert not any(gl.render(program, Scene((4.13, 180.19, 0.17)), ground=ground)[2])
        (args.out / 'results.json').write_text(json.dumps(report, indent=2) + '\n')
        print(json.dumps(report, indent=2))
    finally:
        gl.close()


if __name__ == '__main__':
    main()
