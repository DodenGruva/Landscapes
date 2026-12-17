"""Offline OpenGL test and measurement harness for distant anti-aliasing (Checkpoints 0 / M0.1 & M0.2).

Windows, Python standard library, and the game's Lib/glfw3.dll; no game process is started.
Loads the real production shaders (lodtaaresolve + lodtaacomposite), uses real RGBA16F history
buffers, real DEPTH_COMPONENT24 primary/beforeDepth framebuffers with raw depth sampling
(GL_TEXTURE_COMPARE_MODE = GL_NONE) and glBlitFramebuffer, nontrivial primary alpha sentinels,
decoupled phase/origin perspective scenes, FP16 quantization fixtures, saturated-foreground
contamination fixtures, negative controls, and reference convergence checks.

Usage:
    python scripts/taa-check.py
    python scripts/taa-check.py --game "C:\\Games\\Vintagestory-1.22.0" --out notes/taa-m0
    python scripts/taa-check.py --suite parity,legacy,perspective,fp16,contamination,controls,convergence
"""

import argparse
import ctypes as C
import csv
import hashlib
import importlib.util as util
import json
import math
import os
import statistics
import subprocess
import sys
from pathlib import Path

# ---- Constants & documented tolerances ---------------------------------------------------------

REPO_ROOT = Path(__file__).resolve().parents[1]
SHADER_ROOT = REPO_ROOT / 'VintageHorizons' / 'assets' / 'dodenslandscapes' / 'shaders'
DEFAULT_CAPTURE = REPO_ROOT / '.testdata' / 'session85-rim-capture' / '04-before-cached-water.f32'

# Exact C# LodTaaMath defaults (LodScreenScale.cs)
DEFAULT_REACH = 2.5
MIN_REACH = 1.0
MAX_REACH = 32.0
SEAM_DEPTH_SHARE = 0.6
DEFAULT_FEEDBACK = 0.97
DEFAULT_STILL_FEEDBACK = 0.99
STILL_MOTION_PX = 0.05
MOVING_MOTION_PX = 0.5
FAST_MOTION_PX = 8.0
FAST_SHARE = 0.85
STILL_EASE_FRAMES = 16
STILL_STEP_BLOCKS = 5e-4
STILL_TURN = 1e-5
DEFAULT_CLIP = 2.25
DEFAULT_NUDGE = 0.5
DEFAULT_SHARPEN = 1.0
MAX_SHARPEN_LOBE = 0.2
JITTER_SAMPLES = 8

# Legacy resolve uniforms (pass identity values so legacy/parity tests hit exact unmodified path)
LEGACY_M4_UNIFORMS = dict(timeScaleK=1.0, motionRateScale=1.0, adaptiveFlags=0, frameSeed=0)
LEGACY_BASELINE_COMMIT = '06a236c'
LEGACY_RESOLVE_SHA16 = '2e5af7536702291a'
RIGID_BASELINE_COMMIT = '4ceebe8'
RIGID_RESOLVE_SHA16 = 'c40cdf51cc37fc78'
MOTION_BASELINE_COMMIT = 'e6bbe63'
MOTION_RESOLVE_SHA16 = '6c27e9d274efdcbc'

# Documented harness tolerances and conventions (frozen before candidate evaluation)
PERCENTILE_CONVENTION = 'linear_interpolation_inclusive'
RERUN_TOLERANCE = 1e-5
LEGACY_RMSE_TOLERANCE = 0.05
LEGACY_CONTRAST_TOLERANCE = 1.0
REF_CONVERGENCE_TOLERANCE = 0.50  # 16x16 vs 32x32 R2 low-discrepancy reference RMSE (< 0.5/255)
ALPHA_SENTINEL_VANILLA = 0.3701171875  # exact fp16 value
ALPHA_SENTINEL_TERRAIN = 0.6308593750  # exact fp16 value
ALPHA_SENTINEL_SKY = 0.2900390625      # exact fp16 value

# Published starting-evidence values from PLAN_DISTANT_ANTI_ALIASING.md Section 1
PUBLISHED_LEGACY = {
    'ground_creep_delta': {'A': 2.12, 'B': 1.90, 'C': 1.90},
    'ground_pan_delta': {'A': 7.41, 'B': 5.00, 'C': 5.00},
    'ground_pan_grad': {'A': 92.0, 'B': 79.0, 'C': 79.0},
    'synth_pan_grad': {'A': 59.0, 'B': 67.0, 'C': 67.0},
    'ground_pan_held_err': {'A': 20.43, 'B': 7.92, 'C': 3.66},
    'synth_pan_stop_delta': {'A': 1.16, 'B': 1.01, 'C': 1.29},
}

# GL constants
GL_COLOR_BUFFER_BIT = 0x4000
GL_DEPTH_BUFFER_BIT = 0x0100
GL_TEXTURE_2D = 0x0DE1
GL_TEXTURE0 = 0x84C0
GL_FRAMEBUFFER = 0x8D40
GL_READ_FRAMEBUFFER = 0x8CA8
GL_DRAW_FRAMEBUFFER = 0x8CA9
GL_COLOR_ATTACHMENT0 = 0x8CE0
GL_DEPTH_ATTACHMENT = 0x8D00
GL_FRAMEBUFFER_COMPLETE = 0x8CD5
GL_NONE = 0
GL_RGBA = 0x1908
GL_DEPTH_COMPONENT = 0x1902
GL_DEPTH_COMPONENT24 = 0x81A6
GL_RGBA16F = 0x881A
GL_RGBA32F = 0x8814
GL_FLOAT = 0x1406
GL_HALF_FLOAT = 0x140B
GL_NEAREST = 0x2600
GL_LINEAR = 0x2601
GL_CLAMP_TO_EDGE = 0x812F
GL_TEXTURE_MIN_FILTER = 0x2801
GL_TEXTURE_MAG_FILTER = 0x2800
GL_TEXTURE_WRAP_S = 0x2802
GL_TEXTURE_WRAP_T = 0x2803
GL_TEXTURE_COMPARE_MODE = 0x884C
GL_DEPTH_TEST = 0x0B71
GL_LESS = 0x0201
GL_LEQUAL = 0x0203
GL_ALWAYS = 0x0207
GL_TRIANGLES = 0x0004
GL_ARRAY_BUFFER = 0x8892
GL_STATIC_DRAW = 0x88E4
GL_CULL_FACE = 0x0B44
GL_BACK = 0x0405
GL_BLEND = 0x0BE2
GL_ONE = 1
GL_FALSE = 0


# ---- Exact C# math mirrors (LodScreenScale.cs) -------------------------------------------------

def clamp(x, lo, hi):
    return lo if x < lo else (hi if x > hi else x)


def block_scale(render_height, proj_y_scale):
    if render_height <= 0 or not (proj_y_scale > 0.0) or not math.isfinite(proj_y_scale):
        return 0.0
    return render_height * proj_y_scale * 0.5


def clamp_reach(reach):
    return clamp(reach if math.isfinite(reach) else DEFAULT_REACH, MIN_REACH, MAX_REACH)


def full_pixels(reach):
    return clamp_reach(reach) * 0.5


def seam_reach(reach, bscale, vanilla_blocks):
    r = clamp_reach(reach)
    if not (bscale > 0.0) or not (vanilla_blocks > 0.0):
        return r
    return clamp_reach(max(r, 2.0 * bscale / (vanilla_blocks * SEAM_DEPTH_SHARE)))


def taa_ramp(bscale, view_depth, reach):
    if not (bscale > 0.0) or not (view_depth > 0.0):
        return 0.0
    start = clamp_reach(reach)
    full = start * 0.5
    return clamp((start - bscale / view_depth) / (start - full), 0.0, 1.0)


def halton(index, radix):
    fraction = 1.0
    result = 0.0
    while index > 0:
        fraction /= radix
        result += fraction * (index % radix)
        index //= radix
    return result


def jitter_pixels(frame):
    idx = ((frame % JITTER_SAMPLES) + JITTER_SAMPLES) % JITTER_SAMPLES + 1
    return (halton(idx, 2) - 0.5, halton(idx, 3) - 0.5)


def stillness_value(still_frames):
    return clamp(still_frames / float(STILL_EASE_FRAMES), 0.0, 1.0)


def camera_unchanged(cur_pos, prev_pos, cur_view, prev_view):
    dx = cur_pos[0] - prev_pos[0]
    dy = cur_pos[1] - prev_pos[1]
    dz = cur_pos[2] - prev_pos[2]
    if dx * dx + dy * dy + dz * dz > STILL_STEP_BLOCKS * STILL_STEP_BLOCKS:
        return False
    for a, b in zip(cur_view, prev_view):
        if abs(a - b) > STILL_TURN:
            return False
    return True


# ---- Column-major 4x4 matrix math (OpenGL / OpenTK layout) -------------------------------------

def mat4_identity():
    return [1., 0., 0., 0.,
            0., 1., 0., 0.,
            0., 0., 1., 0.,
            0., 0., 0., 1.]


def mat4_translate(x, y, z):
    return [1., 0., 0., 0.,
            0., 1., 0., 0.,
            0., 0., 1., 0.,
            x, y, z, 1.]


def mat4_perspective(fov_deg, aspect, near, far):
    fy = 1.0 / math.tan(math.radians(fov_deg) * 0.5)
    fx = fy / aspect
    a = -(far + near) / (far - near)
    b = -(2.0 * far * near) / (far - near)
    return [fx, 0., 0., 0.,
            0., fy, 0., 0.,
            0., 0., a, -1.,
            0., 0., b, 0.]


def mat4_view_yaw_pitch(yaw_rad, pitch_rad):
    """Camera-relative view rotation (matches CameraMatrixOriginf: camera at origin, looking -Z)."""
    cy, sy = math.cos(yaw_rad), math.sin(yaw_rad)
    cp, sp = math.cos(pitch_rad), math.sin(pitch_rad)
    # R = Rx(-pitch) * Ry(-yaw)
    # Forward = (sin(yaw)*cos(pitch), sin(pitch), -cos(yaw)*cos(pitch))
    # Right   = (cos(yaw), 0, sin(yaw))
    # Up      = (-sin(yaw)*sin(pitch), cos(pitch), cos(yaw)*sin(pitch))
    rx, ry, rz = cy, 0.0, sy
    ux, uy, uz = -sy * sp, cp, cy * sp
    bx, by, bz = -sy * cp, -sp, cy * cp  # back = -forward
    # Column-major view matrix has rows = right, up, back
    return [rx, ux, bx, 0.0,
            ry, uy, by, 0.0,
            rz, uz, bz, 0.0,
            0.0, 0.0, 0.0, 1.0]


def mat4_mul(a, b):
    """Column-major C = A * B."""
    out = [0.0] * 16
    for col in range(4):
        for row in range(4):
            out[col * 4 + row] = sum(a[k * 4 + row] * b[col * 4 + k] for k in range(4))
    return out


def mat4_inv(m):
    """Invert a column-major 4x4 matrix using Gauss-Jordan elimination."""
    aug = [[m[c * 4 + r] for c in range(4)] + [1.0 if r == c else 0.0 for c in range(4)] for r in range(4)]
    for col in range(4):
        pivot = max(range(col, 4), key=lambda r: abs(aug[r][col]))
        if abs(aug[pivot][col]) < 1e-12:
            raise ValueError('Singular 4x4 matrix')
        aug[col], aug[pivot] = aug[pivot], aug[col]
        div = aug[col][col]
        aug[col] = [v / div for v in aug[col]]
        for r in range(4):
            if r != col:
                f = aug[r][col]
                aug[r] = [aug[r][k] - f * aug[col][k] for k in range(8)]
    return [aug[r][c + 4] for c in range(4) for r in range(4)]


def mat4_vec4(m, v):
    return tuple(sum(m[c * 4 + r] * v[c] for c in range(4)) for r in range(4))


# ---- GL Wrapper extending rain-curtain-check.py's hidden context -------------------------------

def load_helper():
    helper_path = REPO_ROOT / 'scripts' / 'rain-curtain-check.py'
    spec = util.spec_from_file_location('rain_curtain_helper', str(helper_path))
    mod = util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


class TaaGL:
    def __init__(self, game_dir: Path):
        self.helper = load_helper()
        self.g = self.helper.GL(game_dir)
        self.vao = self.g.make('VertexArrays')
        self.call('BindVertexArray', self.vao)
        self.resources_fbos = []
        self.resources_texs = []

    def close(self):
        self.g.close()

    def call(self, name, *args):
        self.g.fn(name, None, *([C.c_int] * len(args)))(*args)

    def check_error(self, label=''):
        err = self.g.fn('GetError', C.c_uint)()
        if err != 0:
            raise RuntimeError(f'GL error 0x{err:04X} at {label}')

    def program(self, vert_src, frag_src):
        return self.g.program(vert_src, frag_src)

    def make_color_tex(self, w, h, internal_format=GL_RGBA16F, filt=GL_LINEAR):
        tex = self.g.make('Textures')
        self.resources_texs.append(tex)
        self.call('BindTexture', GL_TEXTURE_2D, tex)
        for k, v in [(GL_TEXTURE_MIN_FILTER, filt), (GL_TEXTURE_MAG_FILTER, filt),
                     (GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE), (GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE)]:
            self.call('TexParameteri', GL_TEXTURE_2D, k, v)
        pix_type = GL_HALF_FLOAT if internal_format == GL_RGBA16F else GL_FLOAT
        self.g.fn('TexImage2D', None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
                  C.c_uint, C.c_uint, C.c_void_p)(
            GL_TEXTURE_2D, 0, internal_format, w, h, 0, GL_RGBA, pix_type, None)
        return tex

    def make_depth_tex(self, w, h, internal_format=GL_DEPTH_COMPONENT24):
        """Production raw depth texture: NEAREST filter, GL_TEXTURE_COMPARE_MODE = GL_NONE."""
        tex = self.g.make('Textures')
        self.resources_texs.append(tex)
        self.call('BindTexture', GL_TEXTURE_2D, tex)
        for k, v in [(GL_TEXTURE_MIN_FILTER, GL_NEAREST), (GL_TEXTURE_MAG_FILTER, GL_NEAREST),
                     (GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE), (GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE),
                     (GL_TEXTURE_COMPARE_MODE, GL_NONE)]:
            self.call('TexParameteri', GL_TEXTURE_2D, k, v)
        self.g.fn('TexImage2D', None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
                  C.c_uint, C.c_uint, C.c_void_p)(
            GL_TEXTURE_2D, 0, internal_format, w, h, 0, GL_DEPTH_COMPONENT, GL_FLOAT, None)
        return tex

    def make_fbo_color(self, w, h, count=1, internal_format=GL_RGBA32F, filt=GL_LINEAR):
        fb = self.g.make('Framebuffers')
        self.resources_fbos.append(fb)
        self.call('BindFramebuffer', GL_FRAMEBUFFER, fb)
        texs = []
        for k in range(count):
            t = self.make_color_tex(w, h, internal_format=internal_format, filt=filt)
            self.call('FramebufferTexture2D', GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0 + k, GL_TEXTURE_2D, t, 0)
            texs.append(t)
        bufs = (C.c_uint * count)(*range(GL_COLOR_ATTACHMENT0, GL_COLOR_ATTACHMENT0 + count))
        self.g.fn('DrawBuffers', None, C.c_int, C.POINTER(C.c_uint))(count, bufs)
        assert self.g.fn('CheckFramebufferStatus', C.c_uint, C.c_uint)(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE
        self.call('Clear', GL_COLOR_BUFFER_BIT)
        return fb, texs

    def make_primary_targets(self, w, h, color_fmt=GL_RGBA16F, depth_fmt=GL_DEPTH_COMPONENT24):
        """Production-parity primary FBO (color + real depth), beforeDepth FBO, composite FBO, 2x RGBA16F history."""
        color_tex = self.make_color_tex(w, h, internal_format=color_fmt, filt=GL_NEAREST)
        depth_tex = self.make_depth_tex(w, h, internal_format=depth_fmt)
        primary_fb = self.g.make('Framebuffers')
        self.call('BindFramebuffer', GL_FRAMEBUFFER, primary_fb)
        self.call('FramebufferTexture2D', GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, color_tex, 0)
        self.call('FramebufferTexture2D', GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_TEXTURE_2D, depth_tex, 0)
        self.call('DrawBuffer', GL_COLOR_ATTACHMENT0)
        self.call('ReadBuffer', GL_COLOR_ATTACHMENT0)
        assert self.g.fn('CheckFramebufferStatus', C.c_uint, C.c_uint)(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE

        before_depth_tex = self.make_depth_tex(w, h, internal_format=depth_fmt)
        before_fb = self.g.make('Framebuffers')
        self.call('BindFramebuffer', GL_FRAMEBUFFER, before_fb)
        self.call('FramebufferTexture2D', GL_FRAMEBUFFER, GL_DEPTH_ATTACHMENT, GL_TEXTURE_2D, before_depth_tex, 0)
        self.call('DrawBuffer', GL_NONE)
        self.call('ReadBuffer', GL_NONE)
        assert self.g.fn('CheckFramebufferStatus', C.c_uint, C.c_uint)(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE

        comp_fb = self.g.make('Framebuffers')
        self.call('BindFramebuffer', GL_FRAMEBUFFER, comp_fb)
        self.call('FramebufferTexture2D', GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, color_tex, 0)
        self.call('DrawBuffer', GL_COLOR_ATTACHMENT0)
        self.call('ReadBuffer', GL_COLOR_ATTACHMENT0)
        assert self.g.fn('CheckFramebufferStatus', C.c_uint, C.c_uint)(GL_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE

        hist = [self.make_fbo_color(w, h, 1, internal_format=GL_RGBA16F, filt=GL_LINEAR) for _ in range(2)]
        return dict(
            w=w, h=h, primary_fb=primary_fb, color_tex=color_tex, depth_tex=depth_tex,
            before_fb=before_fb, before_depth_tex=before_depth_tex, comp_fb=comp_fb,
            hist=hist,
        )

    def blit_depth(self, read_fb, draw_fb, w, h):
        self.call('BindFramebuffer', GL_READ_FRAMEBUFFER, read_fb)
        self.call('BindFramebuffer', GL_DRAW_FRAMEBUFFER, draw_fb)
        self.g.fn('BlitFramebuffer', None,
                  C.c_int, C.c_int, C.c_int, C.c_int,
                  C.c_int, C.c_int, C.c_int, C.c_int,
                  C.c_uint, C.c_uint)(
            0, 0, w, h, 0, 0, w, h, GL_DEPTH_BUFFER_BIT, GL_NEAREST)

    def draw(self, prog, fb, dims, inputs=None, depth_test=False, depth_mask=False,
             color_mask=(True, True, True, True), **uniforms):
        self.call('UseProgram', prog)
        self.call('BindFramebuffer', GL_FRAMEBUFFER, fb)
        self.call('Viewport', 0, 0, dims[0], dims[1])
        if depth_test:
            self.call('Enable', GL_DEPTH_TEST)
            self.call('DepthFunc', GL_LEQUAL)
        elif depth_mask:
            # OpenGL never writes to the depth buffer when GL_DEPTH_TEST is disabled.
            self.call('Enable', GL_DEPTH_TEST)
            self.call('DepthFunc', GL_ALWAYS)
        else:
            self.call('Disable', GL_DEPTH_TEST)
        self.g.fn('DepthMask', None, C.c_ubyte)(1 if depth_mask else 0)
        self.g.fn('ColorMask', None, C.c_ubyte, C.c_ubyte, C.c_ubyte, C.c_ubyte)(
            *(1 if c else 0 for c in color_mask))
        if inputs:
            for unit, (name, tex) in enumerate(inputs.items()):
                self.call('ActiveTexture', GL_TEXTURE0 + unit)
                self.call('BindTexture', GL_TEXTURE_2D, tex)
                self.g.uniform(prog, name, unit, True)
        for name, val in uniforms.items():
            self.g.uniform(prog, name, val, isinstance(val, int))
        self.call('DrawArrays', GL_TRIANGLES, 0, 3)

    def clear_fb(self, fb, w, h, color=(0.0, 0.0, 0.0, 0.0), depth=1.0,
                 clear_color=True, clear_depth=True):
        self.call('BindFramebuffer', GL_FRAMEBUFFER, fb)
        self.call('Viewport', 0, 0, w, h)
        mask = 0
        if clear_color:
            self.g.fn('ColorMask', None, C.c_ubyte, C.c_ubyte, C.c_ubyte, C.c_ubyte)(1, 1, 1, 1)
            self.g.fn('ClearColor', None, C.c_float, C.c_float, C.c_float, C.c_float)(*color)
            mask |= GL_COLOR_BUFFER_BIT
        if clear_depth:
            self.g.fn('DepthMask', None, C.c_ubyte)(1)
            self.g.fn('ClearDepth', None, C.c_double)(depth)
            mask |= GL_DEPTH_BUFFER_BIT
        if mask:
            self.call('Clear', mask)

    def make_mesh_vbo(self, floats_list, stride_floats=7):
        """Upload interleaved vertex buffer (vec3 pos, vec3 color, float region) into a dedicated VAO."""
        vao = self.g.make('VertexArrays')
        vbo = self.g.make('Buffers')
        self.call('BindVertexArray', vao)
        self.call('BindBuffer', GL_ARRAY_BUFFER, vbo)
        arr = (C.c_float * len(floats_list))(*floats_list)
        self.g.fn('BufferData', None, C.c_uint, C.c_ssize_t, C.c_void_p, C.c_uint)(
            GL_ARRAY_BUFFER, C.sizeof(arr), arr, GL_STATIC_DRAW)
        stride_bytes = stride_floats * 4
        va_ptr = self.g.fn('VertexAttribPointer', None,
                           C.c_uint, C.c_int, C.c_uint, C.c_ubyte, C.c_int, C.c_void_p)
        en_va = self.g.fn('EnableVertexAttribArray', None, C.c_uint)
        en_va(0)
        va_ptr(0, 3, GL_FLOAT, GL_FALSE, stride_bytes, C.c_void_p(0))
        en_va(1)
        va_ptr(1, 3, GL_FLOAT, GL_FALSE, stride_bytes, C.c_void_p(12))
        en_va(2)
        va_ptr(2, 1, GL_FLOAT, GL_FALSE, stride_bytes, C.c_void_p(24))
        self.call('BindBuffer', GL_ARRAY_BUFFER, 0)
        self.call('BindVertexArray', self.vao)
        return vao, vbo, len(floats_list) // stride_floats

    def draw_mesh(self, prog, fb, dims, vao, vertex_count, depth_test=True, depth_mask=True,
                  cull_back=True, color_mask=(True, True, True, True), **uniforms):
        self.call('UseProgram', prog)
        self.call('BindFramebuffer', GL_FRAMEBUFFER, fb)
        self.call('Viewport', 0, 0, dims[0], dims[1])
        self.call('Disable', GL_BLEND)
        if depth_test:
            self.call('Enable', GL_DEPTH_TEST)
            self.call('DepthFunc', GL_LEQUAL)
        elif depth_mask:
            self.call('Enable', GL_DEPTH_TEST)
            self.call('DepthFunc', GL_ALWAYS)
        else:
            self.call('Disable', GL_DEPTH_TEST)
        if cull_back:
            self.call('Enable', GL_CULL_FACE)
            self.call('CullFace', GL_BACK)
        else:
            self.call('Disable', GL_CULL_FACE)
        self.g.fn('DepthMask', None, C.c_ubyte)(1 if depth_mask else 0)
        self.g.fn('ColorMask', None, C.c_ubyte, C.c_ubyte, C.c_ubyte, C.c_ubyte)(
            *(1 if c else 0 for c in color_mask))
        for name, val in uniforms.items():
            self.g.uniform(prog, name, val, isinstance(val, int))
        self.call('BindVertexArray', vao)
        self.call('DrawArrays', GL_TRIANGLES, 0, vertex_count)
        self.call('BindVertexArray', self.vao)
        self.call('Disable', GL_CULL_FACE)

    def draw_additive(self, prog, fb, dims, inputs=None, **uniforms):
        self.call('Enable', GL_BLEND)
        self.call('BlendFunc', GL_ONE, GL_ONE)
        self.draw(prog, fb, dims, inputs=inputs, depth_test=False, depth_mask=False, **uniforms)
        self.call('Disable', GL_BLEND)

    def read_rgba(self, fb, w, h):
        self.call('BindFramebuffer', GL_FRAMEBUFFER, fb)
        buf = (C.c_float * (w * h * 4))()
        self.g.fn('ReadPixels', None, C.c_int, C.c_int, C.c_int, C.c_int,
                  C.c_uint, C.c_uint, C.c_void_p)(0, 0, w, h, GL_RGBA, GL_FLOAT, buf)
        self.check_error('read_rgba')
        return list(buf)

    def read_depth(self, fb, w, h):
        self.call('BindFramebuffer', GL_FRAMEBUFFER, fb)
        buf = (C.c_float * (w * h))()
        self.g.fn('ReadPixels', None, C.c_int, C.c_int, C.c_int, C.c_int,
                  C.c_uint, C.c_uint, C.c_void_p)(0, 0, w, h, GL_DEPTH_COMPONENT, GL_FLOAT, buf)
        self.check_error('read_depth')
        return list(buf)


def check_finite_and_nonblank(rgba, label):
    non_zero = False
    for v in rgba:
        if not math.isfinite(v):
            raise AssertionError(f'Non-finite float in {label}')
        if abs(v) > 1e-6:
            non_zero = True
    if not non_zero:
        raise AssertionError(f'Blank output in {label}')


def save_rgba_png(helper, path: Path, w: int, h: int, rgba):
    """Save linear RGB float buffer [0..1] as native-pixel 8-bit PNG (no upscaling)."""
    path.parent.mkdir(parents=True, exist_ok=True)
    rgb = bytearray(w * h * 3)
    for i in range(w * h):
        r = int(clamp(rgba[i * 4 + 0], 0.0, 1.0) * 255.0 + 0.5)
        g = int(clamp(rgba[i * 4 + 1], 0.0, 1.0) * 255.0 + 0.5)
        b = int(clamp(rgba[i * 4 + 2], 0.0, 1.0) * 255.0 + 0.5)
        rgb[i * 3 + 0] = r
        rgb[i * 3 + 1] = g
        rgb[i * 3 + 2] = b
    helper.png(path, w, h, bytes(rgb))


# ---- Shader sources ----------------------------------------------------------------------------

def load_production_shaders(gl: TaaGL):
    files = {
        'resolve.vsh': SHADER_ROOT / 'lodtaaresolve.vsh',
        'resolve.fsh': SHADER_ROOT / 'lodtaaresolve.fsh',
        'composite.vsh': SHADER_ROOT / 'lodtaacomposite.vsh',
        'composite.fsh': SHADER_ROOT / 'lodtaacomposite.fsh',
    }
    sources = {}
    hashes = {}
    for k, p in files.items():
        if not p.is_file():
            raise FileNotFoundError(f'Missing production shader: {p}')
        txt = p.read_text('ascii')
        sources[k] = txt
        hashes[k] = hashlib.sha256(txt.encode('ascii')).hexdigest()[:16]
    resolve_prog = gl.program(sources['resolve.vsh'], sources['resolve.fsh'])
    composite_prog = gl.program(sources['composite.vsh'], sources['composite.fsh'])
    return resolve_prog, composite_prog, sources, hashes


# Perspective analytic scene shader:
# Renders either pass 0 (vanilla foreground + sky), pass 1 (cached distant terrain with jitter),
# or pass 2 (dense N x N supersampled reference at jitter = 0, plus ownership mask in alpha).
# Features:
#   - Hard vanilla foreground wall (left strip) + optional moving/static vanilla occluder pillar
#   - Saturated foreground color option (for contamination fixture)
#   - Mid-ground stepped terrain spanning partial-Reach to full-Reach with 1px/subpixel snow shelves
#     and alpha-cutout foliage branches
#   - Far background diagonal ridgeline against sky
#   - Sudden lighting multiplier uniform (lightScale)
PERSPECTIVE_SCENE_FSH = r'''#version 330 core
uniform mat4 invProjection;
uniform mat4 invView;
uniform mat4 viewProjection;
uniform vec3 camPos;
uniform vec2 resolution;
uniform vec2 jitterPx;       // rendered pixels before nudgeWeight
uniform float blockScale;
uniform float startPixels;
uniform float fullPixels;
uniform float projectionA;
uniform float projectionB;
uniform int passMode;        // 0 = vanilla+sky, 1 = cached terrain, 2 = dense reference
uniform int refSamples;      // 16 or 32
uniform float lightScale;
uniform float pillarX;       // world X of foreground vanilla pillar (large negative disables)
uniform int saturatedVanilla;// 1 = bright magenta vanilla foreground for contamination tests
uniform float lineWidth;     // snow shelf thickness in world blocks
uniform float ridgeSlope;    // diagonal skyline slope
uniform int leafSeed;        // seed for cutout branches
uniform float nearRampBias;  // 0 for normal, 1 for parity partial-reach slope

layout(location = 0) out vec4 outColor;

const float ALPHA_VANILLA = 0.3701171875;
const float ALPHA_TERRAIN = 0.6308593750;
const float ALPHA_SKY     = 0.2900390625;

float hash21(ivec2 p, int seed) {
    uint h = uint(p.x) * 1664525u ^ uint(p.y) * 1013904223u ^ uint(seed) * 374761393u;
    h = (h ^ (h >> 16u)) * 2246822519u;
    return float(h >> 8u) / 16777216.0;
}

float viewDepthToFragDepth(float vz) {
    float ndcZ = -projectionA + projectionB / vz;
    return clamp(0.5 * ndcZ + 0.5, 0.0, 1.0);
}

float computeRamp(float vz) {
    if (blockScale <= 0.0 || vz <= 0.0) return 0.0;
    float bp = blockScale / vz;
    return clamp((startPixels - bp) / max(startPixels - fullPixels, 0.001), 0.0, 1.0);
}

// Ray in world space (camera-relative direction) from pixel coord p (with optional pixel offset).
void rayFromPixel(vec2 p, out vec3 dirW, out vec3 dirV) {
    vec2 uv = p / resolution;
    vec4 v = invProjection * vec4(uv * 2.0 - 1.0, -1.0, 1.0);
    dirV = normalize(v.xyz / v.w);
    dirW = normalize((invView * vec4(dirV, 0.0)).xyz);
}

// Intersect ray (camPos + t * dirW) with a plane z = planeZ; returns t > 0 and viewDepth.
bool hitPlaneZ(vec3 dirW, vec3 dirV, float planeZ, out vec3 hitW, out float vz) {
    if (abs(dirW.z) < 1e-6) return false;
    float t = (planeZ - camPos.z) / dirW.z;
    if (t <= 1.0) return false;
    hitW = camPos + dirW * t;
    vz = -dirV.z * t;
    return vz > 0.2 && vz < 8000.0;
}

// Evaluate vanilla foreground + sky for a ray. Returns hitVanilla, color, fragDepth, viewDepth.
void evalVanilla(vec3 dirW, vec3 dirV, out bool hitVanilla, out vec3 col, out float fDepth) {
    hitVanilla = false;
    // Sky gradient
    float skyT = clamp(dirW.y * 2.5 + 0.35, 0.0, 1.0);
    col = mix(vec3(0.76, 0.84, 0.94), vec3(0.45, 0.64, 0.88), skyT);
    fDepth = 1.0;

    // 1) Hard vanilla foreground wall on the left (at Z = -60 for parity, Z = -120 for perspective)
    vec3 hw; float vz;
    float wallZ = nearRampBias > 0.5 ? -60.0 : -120.0;
    float wallX = nearRampBias > 0.5 ? -22.0 : -38.0;
    if (hitPlaneZ(dirW, dirV, wallZ, hw, vz)) {
        if (hw.x < wallX && hw.y < 18.0) {
            hitVanilla = true;
            fDepth = viewDepthToFragDepth(vz);
            if (saturatedVanilla == 1) {
                col = vec3(1.0, 0.02, 0.98);
            } else {
                float checker = mod(floor(hw.x * 0.5) + floor(hw.y * 0.5), 2.0);
                col = mix(vec3(0.32, 0.26, 0.20), vec3(0.46, 0.38, 0.30), checker);
            }
        }
    }

    // 2) Optional foreground vanilla occluder pillar at Z = -110
    if (pillarX > -1000.0 && hitPlaneZ(dirW, dirV, -110.0, hw, vz)) {
        if (abs(hw.x - pillarX) < 10.0 && hw.y > -30.0 && hw.y < 42.0) {
            float fd = viewDepthToFragDepth(vz);
            if (!hitVanilla || fd < fDepth) {
                hitVanilla = true;
                fDepth = fd;
                col = saturatedVanilla == 1 ? vec3(1.0, 0.04, 0.04) : vec3(0.55, 0.22, 0.16);
            }
        }
    }
}

// Evaluate cached distant terrain layers for a ray.
// Layer A (optional near-to-far partial-reach slope when nearRampBias > 0.5)
// Layer B (mid-ground stepped snow + cutout branches at Z = -620)
// Layer C (far diagonal ridgeline at Z = -1450)
void evalCached(vec3 dirW, vec3 dirV, out bool hit, out vec3 col, out float fDepth, out float outVz) {
    hit = false;
    col = vec3(0.0);
    fDepth = 1.0;
    outVz = 8000.0;

    // Optional near-to-far sloped wall spanning ramp == 0 -> partial -> 1 (parity check)
    if (nearRampBias > 0.5) {
        // Plane z = -180 - 2.2 * x -> depth sweeps ~75..450 across screen X (behind vanilla wall at z = -60)
        float denom = dirW.z + 2.2 * dirW.x;
        if (abs(denom) > 1e-5) {
            float t = (-180.0 - 2.2 * camPos.x - camPos.z) / denom;
            if (t > 5.0) {
                vec3 hw = camPos + dirW * t;
                float vz = -dirV.z * t;
                if (vz > 40.0 && vz < 1800.0 && hw.y < 32.0 && hw.y > -200.0) {
                    hit = true;
                    outVz = vz;
                    fDepth = viewDepthToFragDepth(vz);
                    float stripe = mod(floor(hw.y * 0.5), 2.0);
                    col = mix(vec3(0.24, 0.28, 0.30), vec3(0.72, 0.76, 0.80), stripe) * lightScale;
                }
            }
        }
        return;
    }

    // Layer 1: Mid-ground stepped hill with thin snow shelves + cutout branches (Z = -620)
    vec3 hw; float vz;
    if (hitPlaneZ(dirW, dirV, -620.0, hw, vz)) {
        float hillTop = -10.0 + 38.0 * sin(hw.x * 0.011 + 0.4) + 14.0 * cos(hw.x * 0.037);
        // Solid stepped snow hill below hillTop
        if (hw.y < hillTop) {
            hit = true;
            outVz = vz;
            fDepth = viewDepthToFragDepth(vz);
            if (saturatedVanilla == 1) {
                col = vec3(0.30, 0.30, 0.30) * lightScale;
            } else {
                // Fine horizontal stepped snow shelves (1px / subpixel bands at Z = -620, 1px ~ 6.4 blocks)
                float stepPhase = mod(hw.y + floor(hw.x * 0.04) * 2.8, 22.0);
                bool snow = stepPhase < lineWidth;
                float rockNoise = hash21(ivec2(floor(hw.x * 0.12), floor(hw.y * 0.12)), leafSeed + 7);
                vec3 rock = mix(vec3(0.16, 0.17, 0.19), vec3(0.26, 0.27, 0.29), rockNoise);
                col = (snow ? vec3(0.90, 0.92, 0.95) : rock) * lightScale;
            }
        } else if (saturatedVanilla == 0 && hw.y < hillTop + 85.0 && hw.x > -40.0 && hw.x < 240.0) {
            // Cutout foliage / thin branch canopy above the hill crest (~0.7-1.2px features)
            ivec2 cell = ivec2(floor(vec2(hw.x * 0.16, hw.y * 0.20)));
            float h = hash21(cell, leafSeed);
            // Diagonal trunk/branch + sparse leaf clusters
            float branch = abs(mod(hw.x * 0.06 - hw.y * 0.05, 3.2) - 1.6);
            bool isBranch = branch < 0.26 && hw.y < hillTop + 70.0;
            bool isLeaf = h > 0.54 && hw.y < hillTop + 78.0 - 0.15 * abs(hw.x - 100.0);
            if (isBranch || isLeaf) {
                hit = true;
                outVz = vz;
                fDepth = viewDepthToFragDepth(vz);
                col = (isBranch ? vec3(0.18, 0.14, 0.11) : mix(vec3(0.14, 0.30, 0.14), vec3(0.28, 0.48, 0.20), h)) * lightScale;
            }
        }
    }

    // Layer 2: Far diagonal ridgeline against sky (Z = -1450, 1px ~ 15 blocks)
    if (hitPlaneZ(dirW, dirV, -1450.0, hw, vz)) {
        float ridgeY = 120.0 + ridgeSlope * hw.x + 55.0 * sin(hw.x * 0.004) + 16.0 * sin(hw.x * 0.032);
        if (hw.y < ridgeY) {
            float fd = viewDepthToFragDepth(vz);
            if (!hit || fd < fDepth) {
                hit = true;
                outVz = vz;
                fDepth = fd;
                if (saturatedVanilla == 1) {
                    col = vec3(0.30, 0.30, 0.30) * lightScale;
                } else {
                    float band = mod(hw.y + 4.0 * sin(hw.x * 0.02), 46.0);
                    vec3 base = band < (lineWidth * 2.1) ? vec3(0.84, 0.88, 0.93) : vec3(0.21, 0.24, 0.31);
                    col = base * lightScale;
                }
            }
        }
    }
}

void main() {
    vec2 px = gl_FragCoord.xy;
    if (passMode == 0) {
        vec3 dirW, dirV;
        rayFromPixel(px, dirW, dirV);
        bool hitV; vec3 col; float fd;
        evalVanilla(dirW, dirV, hitV, col, fd);
        gl_FragDepth = fd;
        outColor = vec4(col, hitV ? ALPHA_VANILLA : ALPHA_SKY);
        return;
    }

    if (passMode == 1) {
        // Two-step evaluation: find unjittered depth to compute production nudgeWeight = clamp(2*ramp - 1, 0, 1)
        vec3 dirW0, dirV0;
        rayFromPixel(px, dirW0, dirV0);
        bool h0; vec3 c0; float fd0; float vz0;
        evalCached(dirW0, dirV0, h0, c0, fd0, vz0);
        float wNudge = h0 ? clamp(2.0 * computeRamp(vz0) - 1.0, 0.0, 1.0) : 1.0;

        vec3 dirW, dirV;
        rayFromPixel(px - jitterPx * wNudge, dirW, dirV);
        bool hit; vec3 col; float fd; float vz;
        evalCached(dirW, dirV, hit, col, fd, vz);
        if (!hit) discard;
        // Re-check nudge weight consistency at hit depth when near partial ramp
        float wHit = clamp(2.0 * computeRamp(vz) - 1.0, 0.0, 1.0);
        if (abs(wHit - wNudge) > 0.02) {
            rayFromPixel(px - jitterPx * wHit, dirW, dirV);
            evalCached(dirW, dirV, hit, col, fd, vz);
            if (!hit) discard;
        }
        gl_FragDepth = fd;
        outColor = vec4(col, ALPHA_TERRAIN);
        return;
    }

    // passMode == 2: Dense N^2-sample R2 low-discrepancy reference at jitter = 0.
    // Optimal discrepancy across horizontal, vertical and diagonal edges.
    vec3 total = vec3(0.0);
    float cachedFrac = 0.0;
    int totalSamples = refSamples * refSamples;
    for (int s = 0; s < totalSamples; s++) {
        float fs = float(s) + 0.5;
        vec2 sub = px + fract(vec2(0.7548776662, 0.5698402910) * fs) - 0.5;
        vec3 dirW, dirV;
        rayFromPixel(sub, dirW, dirV);
        bool hitV; vec3 colV; float fdV;
        evalVanilla(dirW, dirV, hitV, colV, fdV);
        bool hitC; vec3 colC; float fdC; float vzC;
        evalCached(dirW, dirV, hitC, colC, fdC, vzC);
        if (hitC && fdC < fdV) {
            total += colC;
            cachedFrac += 1.0;
        } else {
            total += colV;
        }
    }
    float invN2 = 1.0 / float(totalSamples);
    gl_FragDepth = 0.5;
    outColor = vec4(total * invN2, cachedFrac * invN2);
}
'''

# Legacy measure.py synthetic + recorded shaders (preserved verbatim for exact A/B/C reproduction)
LEGACY_SCENE_FSH = r'''#version 330 core
uniform vec2 shift, jitter;
layout(location=0) out vec4 colour;
layout(location=1) out vec4 depth;
layout(location=2) out vec4 before;
layout(location=3) out vec4 reference;
float field(vec2 q){
    if(gl_FragCoord.y < 32.) {
        float band = mod(q.y + floor(q.x*.32)*.38, 3.78);
        return band < .62 ? .91 : .21;
    }
    if(gl_FragCoord.y < 64.) {
        ivec2 cell = ivec2(floor(q*vec2(.83,1.16)));
        uint h = uint(cell.x)*1664525u ^ uint(cell.y)*1013904223u;
        h = (h^(h>>16u))*2246822519u;
        return (h>>31u)==0u ? .14 : .48;
    }
    return q.y > 80.+8.*sin(q.x*.117)+1.2*sin(q.x*1.4) ? .83 : .17;
}
void main(){
    vec2 q = gl_FragCoord.xy+shift;
    float c = field(q-jitter);
    colour = vec4(vec3(c),1.);
    depth = vec4((gl_FragCoord.y>=64. && c>.8) ? 1. : .99991);
    before = vec4(1.);
    float total = 0.;
    for(int j=0;j<16;++j) for(int k=0;k<16;++k)
        total+=field(q+(vec2(j,k)+.5)/16.-.5);
    reference = vec4(total/256.);
}'''

LEGACY_RECORDED_FSH = r'''#version 330 core
uniform vec2 shift, jitter, origin;
uniform sampler2D ground;
uniform float scale;
layout(location=0) out vec4 colour;
layout(location=1) out vec4 depth;
layout(location=2) out vec4 before;
layout(location=3) out vec4 reference;
vec3 field(vec2 q){
    return texelFetch(ground,ivec2(q*scale+origin),0).rgb;
}
void main(){
    vec2 q = gl_FragCoord.xy+shift;
    colour = vec4(field(q-jitter),1.);
    depth = vec4(.99991);
    before = vec4(1.);
    vec3 total = vec3(0.);
    for(int j=0;j<16;++j) for(int k=0;k<16;++k)
        total+=field(q+(vec2(j,k)+.5)/16.-.5);
    reference = vec4(total/256.,1.);
}'''

COPY_FSH = r'''#version 330 core
uniform sampler2D src;
out vec4 c;
void main(){ c = texelFetch(src, ivec2(gl_FragCoord.xy), 0); }'''

CONSTANT_FIELD_FSH = r'''#version 330 core
uniform vec3 fillColor;
uniform float fragDepth;
out vec4 outColor;
void main() {
    gl_FragDepth = fragDepth;
    outColor = vec4(fillColor, 0.6308593750);
}'''

MESH_3D_VSH = r'''#version 330 core
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aColor;
layout(location = 2) in float aRegion;
uniform mat4 viewProjection;
uniform vec3 camPos;
uniform float vhTaaBlockScale;
uniform float vhTaaStartPixels;
uniform float vhTaaFullPixels;
uniform float vhTaaJitterX;
uniform float vhTaaJitterY;
uniform vec2 refSubpixelNdc;
out vec3 vColor;
out float vRegion;
void main() {
    vec3 rel = aPos - camPos;
    vec4 clip = viewProjection * vec4(rel, 1.0);
    if (vhTaaBlockScale > 0.0 && clip.w > 0.0) {
        float bp = vhTaaBlockScale / clip.w;
        float w = clamp((vhTaaStartPixels - bp) / max(vhTaaStartPixels - vhTaaFullPixels, 0.001), 0.0, 1.0);
        clip.xy += vec2(vhTaaJitterX, vhTaaJitterY) * (w * clip.w);
    }
    clip.xy += refSubpixelNdc * clip.w;
    gl_Position = clip;
    vColor = aColor;
    vRegion = aRegion;
}'''

MESH_3D_FSH = r'''#version 330 core
in vec3 vColor;
in float vRegion;
uniform float outAlpha;
layout(location = 0) out vec4 outColor;
void main() {
    outColor = vec4(vColor, outAlpha);
}'''

SKY_GRADIENT_FSH = r'''#version 330 core
uniform mat4 invProjection;
uniform mat4 invView;
uniform vec2 resolution;
uniform vec2 subpixelPx;
layout(location = 0) out vec4 outColor;
void main() {
    vec2 uv = (gl_FragCoord.xy + subpixelPx) / resolution;
    vec4 v = invProjection * vec4(uv * 2.0 - 1.0, -1.0, 1.0);
    vec3 dirV = normalize(v.xyz / v.w);
    vec3 dirW = normalize((invView * vec4(dirV, 0.0)).xyz);
    float skyT = clamp(dirW.y * 2.5 + 0.35, 0.0, 1.0);
    vec3 col = mix(vec3(0.76, 0.84, 0.94), vec3(0.45, 0.64, 0.88), skyT);
    gl_FragDepth = 1.0;
    outColor = vec4(col, 0.2900390625);
}'''

ADD_SCALED_FSH = r'''#version 330 core
uniform sampler2D src;
uniform float weight;
layout(location = 0) out vec4 outColor;
void main() {
    outColor = texelFetch(src, ivec2(gl_FragCoord.xy), 0) * weight;
}'''

LEGACY_METRIC_FSH = r'''#version 330 core
uniform sampler2D nowPic,oldPic,ref,oldRef;
out vec4 scores;
float val(sampler2D t,ivec2 p){return dot(texelFetch(t,p,0).rgb,vec3(.2126,.7152,.0722));}
void main(){
    int x=int(gl_FragCoord.x)+12, start=int(gl_FragCoord.y)*32;
    scores=vec4(0.);
    for(int y=start+4;y<start+28;y++){
        ivec2 p=ivec2(x,y);
        float a=val(nowPic,p),b=val(ref,p),d=a-b;
        float diff=d-(val(oldPic,p)-val(oldRef,p));
        vec2 ga=vec2(val(nowPic,p+ivec2(1,0)),val(nowPic,p+ivec2(0,1)))-a;
        vec2 gb=vec2(val(ref,p+ivec2(1,0)),val(ref,p+ivec2(0,1)))-b;
        scores+=vec4(d*d,diff*diff,dot(ga,gb),dot(gb,gb))/24.;
    }
}'''

BOX_BLUR_FSH = r'''#version 330 core
uniform sampler2D src;
out vec4 outColor;
void main() {
    ivec2 sz = textureSize(src, 0);
    ivec2 p = ivec2(gl_FragCoord.xy);
    vec3 sum = vec3(0.0);
    for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++)
            sum += texelFetch(src, clamp(p + ivec2(dx, dy), ivec2(0), sz - 1), 0).rgb;
    outColor = vec4(sum / 9.0, texelFetch(src, p, 0).a);
}'''


# ---- CPU scoring utilities (independent history vs display, channel max, aligned, lines) -------

def luma(r, g, b):
    return 0.2126 * r + 0.7152 * g + 0.0722 * b


def percentile(vals, p):
    if not vals:
        return 0.0
    s = sorted(vals)
    idx = (len(s) - 1) * p
    lo = int(math.floor(idx))
    hi = min(lo + 1, len(s) - 1)
    frac = idx - lo
    return s[lo] + (s[hi] - s[lo]) * frac


def score_frame(w, h, hist_rgba, disp_rgba, ref_rgba, prev_disp_rgba, prev_ref_rgba,
                comp_ref_rgba=None, border=8, motion_px=(0.0, 0.0)):
    """Compute full M0.2 metrics on owned TAA pixels (|hist.a| > 1.0)."""
    hist_sq = 0.0
    disp_sq = 0.0
    temp_sq = 0.0
    aligned_sq = 0.0
    aligned_n = 0
    comp_ref_sq = 0.0
    max_ch_disp = 0.0
    max_ch_hist = 0.0
    ga_gb = 0.0
    gb_gb = 0.0
    flat_sq = 0.0
    flat_n = 0
    line_ref_n = 0
    line_kept_n = 0
    over_bright = 0.0
    over_dark = 0.0
    n_owned = 0

    def lum_at(buf, x, y):
        i = (y * w + x) * 4
        return luma(buf[i], buf[i + 1], buf[i + 2])

    dx_m, dy_m = motion_px
    have_prev = prev_disp_rgba is not None and prev_ref_rgba is not None

    for y in range(border, h - border):
        for x in range(border, w - border):
            i = (y * w + x) * 4
            if abs(hist_rgba[i + 3]) <= 1.0001:
                continue
            n_owned += 1

            hr, hg, hb = hist_rgba[i], hist_rgba[i + 1], hist_rgba[i + 2]
            dr, dg, db = disp_rgba[i], disp_rgba[i + 1], disp_rgba[i + 2]
            rr, rg, rb = ref_rgba[i], ref_rgba[i + 1], ref_rgba[i + 2]

            lh = luma(hr, hg, hb)
            ld = luma(dr, dg, db)
            lr = luma(rr, rg, rb)

            eh = lh - lr
            ed = ld - lr
            hist_sq += eh * eh
            disp_sq += ed * ed

            ch_d = max(abs(dr - rr), abs(dg - rg), abs(db - rb))
            ch_h = max(abs(hr - rr), abs(hg - rg), abs(hb - rb))
            if ch_d > max_ch_disp:
                max_ch_disp = ch_d
            if ch_h > max_ch_hist:
                max_ch_hist = ch_h

            if comp_ref_rgba is not None:
                lcr = luma(comp_ref_rgba[i], comp_ref_rgba[i + 1], comp_ref_rgba[i + 2])
                ecr = lcr - lr
                comp_ref_sq += ecr * ecr

            if have_prev:
                old_ed = lum_at(prev_disp_rgba, x, y) - lum_at(prev_ref_rgba, x, y)
                dt = ed - old_ed
                temp_sq += dt * dt

                # Motion-aligned surface tracking (exclude newly revealed pixels via ref continuity)
                px_prev = int(round(x + dx_m))
                py_prev = int(round(y + dy_m))
                if border <= px_prev < w - border and border <= py_prev < h - border:
                    prev_lr = lum_at(prev_ref_rgba, px_prev, py_prev)
                    if abs(prev_lr - lr) < 0.08:
                        prev_ld = lum_at(prev_disp_rgba, px_prev, py_prev)
                        ad = ed - (prev_ld - prev_lr)
                        aligned_sq += ad * ad
                        aligned_n += 1

            # Gradients & flat mask on fixed reference
            lr_x = lum_at(ref_rgba, x + 1, y)
            lr_y = lum_at(ref_rgba, x, y + 1)
            gbx, gby = lr_x - lr, lr_y - lr
            gb2 = gbx * gbx + gby * gby
            if gb2 > 0.0025:  # edge mask (gradient > 0.05)
                ld_x = lum_at(disp_rgba, x + 1, y)
                ld_y = lum_at(disp_rgba, x, y + 1)
                ga_gb += (ld_x - ld) * gbx + (ld_y - ld) * gby
                gb_gb += gb2
            else:
                flat_sq += ed * ed
                flat_n += 1

            # Thin bright line survival (local vertical/horizontal peak in reference)
            up_r = lum_at(ref_rgba, x, y + 1)
            dn_r = lum_at(ref_rgba, x, y - 1)
            if lr - max(up_r, dn_r) > 0.12:
                line_ref_n += 1
                up_d = lum_at(disp_rgba, x, y + 1)
                dn_d = lum_at(disp_rgba, x, y - 1)
                if ld - max(up_d, dn_d) > 0.5 * (lr - max(up_r, dn_r)):
                    line_kept_n += 1

            # Overshoot beyond local 3x3 reference neighborhood
            r_lo = lr
            r_hi = lr
            for oy in (-1, 0, 1):
                for ox in (-1, 0, 1):
                    v = lum_at(ref_rgba, x + ox, y + oy)
                    if v < r_lo:
                        r_lo = v
                    if v > r_hi:
                        r_hi = v
            if ld > r_hi:
                over_bright = max(over_bright, ld - r_hi)
            if ld < r_lo:
                over_dark = max(over_dark, r_lo - ld)

    if n_owned == 0:
        raise AssertionError('No owned TAA pixels found during scoring')

    return dict(
        owned_pixels=n_owned,
        history_rmse=255.0 * math.sqrt(hist_sq / n_owned),
        display_rmse=255.0 * math.sqrt(disp_sq / n_owned),
        temporal_rms=255.0 * math.sqrt(temp_sq / n_owned) if have_prev else 0.0,
        aligned_temporal_rms=255.0 * math.sqrt(aligned_sq / aligned_n) if aligned_n > 0 else 0.0,
        max_channel_disp=255.0 * max_ch_disp,
        max_channel_hist=255.0 * max_ch_hist,
        grad_contrast_pct=(100.0 * ga_gb / gb_gb) if gb_gb > 1e-9 else 100.0,
        flat_rmse=255.0 * math.sqrt(flat_sq / flat_n) if flat_n > 0 else 0.0,
        line_survival_pct=(100.0 * line_kept_n / line_ref_n) if line_ref_n > 0 else 0.0,
        line_ref_pixels=line_ref_n,
        overshoot_bright=255.0 * over_bright,
        overshoot_dark=255.0 * over_dark,
        composite_ref_rmse=(255.0 * math.sqrt(comp_ref_sq / n_owned)) if comp_ref_rgba is not None else None,
    )


def mean_metrics(rows):
    if not rows:
        return {}
    out = {}
    for k in rows[0].keys():
        vals = [r[k] for r in rows if isinstance(r.get(k), (int, float))]
        if vals:
            out[k] = statistics.mean(vals)
    return out


# ---- Suite 1: M0.1 Production Framebuffer Parity & Ownership Safety ----------------------------

def run_parity_suite(gl: TaaGL, resolve_prog, composite_prog, scene_prog):
    w, h = 160, 120
    t = gl.make_primary_targets(w, h)
    proj = mat4_perspective(60.0, w / float(h), 0.1, 8192.0)
    inv_proj = mat4_inv(proj)
    view = mat4_view_yaw_pitch(0.0, 0.0)
    inv_view = mat4_inv(view)
    vp = mat4_mul(proj, view)
    bscale = block_scale(h, proj[5])
    reach = 1.0  # with bscale ~ 103.9, ramp=0 at vz <= 103.9, partial 103.9..207.8, full >= 207.8
    full_px = full_pixels(reach)
    cam = (0.0, 0.0, 0.0)

    common = dict(
        invProjection=inv_proj, invView=inv_view, viewProjection=vp,
        camPos=cam, resolution=(float(w), float(h)),
        blockScale=bscale, startPixels=reach, fullPixels=full_px,
        projectionA=proj[10], projectionB=proj[14],
        refSamples=16, lightScale=1.0, pillarX=-2000.0,
        saturatedVanilla=0, lineWidth=0.65, ridgeSlope=0.06, leafSeed=42, nearRampBias=1.0,
    )

    # Pass 0: vanilla foreground + sky
    gl.draw(scene_prog, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
            jitterPx=(0.0, 0.0), passMode=0, **common)
    gl.blit_depth(t['primary_fb'], t['before_fb'], w, h)

    # Pass 1: cached terrain with real depth test against vanilla
    jx, jy = jitter_pixels(0)
    gl.draw(scene_prog, t['primary_fb'], (w, h), depth_test=True, depth_mask=True,
            jitterPx=(jx * 0.5, jy * 0.5), passMode=1, **common)

    pre_color = gl.read_rgba(t['primary_fb'], w, h)
    pre_depth = gl.read_depth(t['primary_fb'], w, h)
    before_depth = gl.read_depth(t['before_fb'], w, h)
    check_finite_and_nonblank(pre_color, 'parity pre_color')

    # Resolve into history[0]
    gl.draw(resolve_prog, t['hist'][0][0], (w, h),
            inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                        beforeDepth=t['before_depth_tex'], history=t['hist'][1][1][0]),
            invProjection=inv_proj, invView=inv_view, prevViewProjection=vp,
            cameraDelta=(0.0, 0.0, 0.0), projectionA=proj[10], projectionB=proj[14],
            blockScale=bscale, startPixels=reach, fullPixels=full_px,
            feedback=DEFAULT_FEEDBACK, stillFeedback=DEFAULT_STILL_FEEDBACK,
            stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
            fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
            stillness=0.0, clipWidth=DEFAULT_CLIP, historyValid=0, **LEGACY_M4_UNIFORMS)

    # Composite back to primary color with alpha masked off!
    gl.draw(composite_prog, t['comp_fb'], (w, h),
            inputs=dict(resolved=t['hist'][0][1][0]),
            color_mask=(True, True, True, False),
            sharpenLobe=DEFAULT_SHARPEN * MAX_SHARPEN_LOBE, showWeight=0)

    post_color = gl.read_rgba(t['primary_fb'], w, h)
    post_depth = gl.read_depth(t['primary_fb'], w, h)
    hist_rgba = gl.read_rgba(t['hist'][0][0], w, h)
    check_finite_and_nonblank(post_color, 'parity post_color')
    check_finite_and_nonblank(hist_rgba, 'parity hist_rgba')

    # Verify invariants pixel-by-pixel
    max_alpha_diff = 0.0
    max_depth_diff = 0.0
    max_unowned_rgb_diff = 0.0
    max_near_rgb_diff = 0.0
    max_ramp_err = 0.0
    counts = dict(vanilla=0, sky_plain=0, sky_edge=0, near_zero_ramp=0, partial_ramp=0, full_ramp=0)

    for y in range(h):
        for x in range(w):
            idx = y * w + x
            i = idx * 4
            # 1. Primary alpha untouched
            max_alpha_diff = max(max_alpha_diff, abs(post_color[i + 3] - pre_color[i + 3]))
            # 2. Primary depth untouched
            max_depth_diff = max(max_depth_diff, abs(post_depth[idx] - pre_depth[idx]))

            d = pre_depth[idx]
            bd = before_depth[idx]
            ours = d < bd
            sky = (not ours) and (bd >= 1.0)
            ha = hist_rgba[i + 3]

            if not ours and not sky:
                counts['vanilla'] += 1
                assert ha == 0.0, f'Vanilla pixel ({x},{y}) got history alpha {ha}'
                for c in range(3):
                    max_unowned_rgb_diff = max(max_unowned_rgb_diff, abs(post_color[i + c] - pre_color[i + c]))
            elif ours:
                vz = proj[14] / (proj[10] + (2.0 * d - 1.0))
                expected_ramp = taa_ramp(bscale, vz, reach)
                max_ramp_err = max(max_ramp_err, abs((ha - 1.0) - expected_ramp))
                if expected_ramp <= 0.0:
                    counts['near_zero_ramp'] += 1
                    for c in range(3):
                        max_near_rgb_diff = max(max_near_rgb_diff, abs(post_color[i + c] - pre_color[i + c]))
                elif expected_ramp < 0.999:
                    counts['partial_ramp'] += 1
                else:
                    counts['full_ramp'] += 1
            else:
                assert ha <= -1.0 + 1e-4, f'Sky pixel ({x},{y}) got unexpected alpha {ha}'
                if ha < -1.001:
                    counts['sky_edge'] += 1
                else:
                    counts['sky_plain'] += 1
                    for c in range(3):
                        max_unowned_rgb_diff = max(max_unowned_rgb_diff, abs(post_color[i + c] - pre_color[i + c]))

    assert max_alpha_diff == 0.0, f'Primary alpha modified: max_diff={max_alpha_diff}'
    assert max_depth_diff == 0.0, f'Primary depth modified: max_diff={max_depth_diff}'
    assert max_unowned_rgb_diff == 0.0, f'Unowned pixel RGB modified: max_diff={max_unowned_rgb_diff}'
    assert max_near_rgb_diff == 0.0, f'Near ramp=0 pixel RGB modified: max_diff={max_near_rgb_diff}'
    assert max_ramp_err < 2e-3, f'C# vs GLSL Ramp mismatch: {max_ramp_err}'
    assert counts['vanilla'] > 100 and counts['near_zero_ramp'] > 50 and counts['partial_ramp'] > 50 and counts['full_ramp'] > 50, (
        f'Partial Reach coverage incomplete: {counts}')

    # Verify SeamReach arithmetic parity at 1080p / 60 deg / 256 blocks
    b1080 = block_scale(1080, 1.0 / math.tan(math.radians(30.0)))
    sr256 = seam_reach(DEFAULT_REACH, b1080, 256.0)
    sr160 = seam_reach(DEFAULT_REACH, b1080, 160.0)
    assert abs(b1080 - 935.3074) < 0.01
    assert abs(sr256 - 12.1785) < 0.02
    assert abs(sr160 - 19.4856) < 0.02

    return dict(
        status='pass',
        max_alpha_diff=max_alpha_diff,
        max_depth_diff=max_depth_diff,
        max_unowned_rgb_diff=max_unowned_rgb_diff,
        max_near_rgb_diff=max_near_rgb_diff,
        max_ramp_err=max_ramp_err,
        counts=counts,
        seam_reach_1080p_256=round(sr256, 4),
        seam_reach_1080p_160=round(sr160, 4),
    )


# ---- Suite 2: M0.1 Legacy A/B/C Reproduction (measure.py / validate.py parity) -----------------

def run_legacy_suite(gl: TaaGL, resolve_prog, composite_prog, vsh_src, capture_path: Path):
    w, h = 128, 96
    scene_p = gl.program(vsh_src, LEGACY_SCENE_FSH)
    recorded_p = gl.program(vsh_src, LEGACY_RECORDED_FSH)
    copy_p = gl.program(vsh_src, COPY_FSH)
    metric_p = gl.program(vsh_src, LEGACY_METRIC_FSH)

    scenes = [gl.make_fbo_color(w, h, 4, GL_RGBA32F, GL_LINEAR) for _ in range(2)]
    history = [gl.make_fbo_color(w, h, 1, GL_RGBA16F, GL_LINEAR) for _ in range(2)]
    display = [gl.make_fbo_color(w, h, 1, GL_RGBA32F, GL_LINEAR) for _ in range(2)]
    stats = gl.make_fbo_color(w, h, 1, GL_RGBA32F, GL_LINEAR)

    def run_case(nudge=0.5, sharpen=1.0, blend=0.97, still=0.99, clip=2.25, speed=0.37, phase=0,
                 adaptive=None, angle=0.19, tex=None, scale=3.0, origin=(985.0, 170.0), end=400,
                 parked=None):
        output = {}
        offset = [phase * 0.13, phase * 0.33]
        for frame in range(end):
            cur, prev = frame % 2, 1 - frame % 2
            moving = frame < 72
            dx, dy = (speed, speed * angle) if moving else (0.0, 0.0)
            offset[0] += dx
            offset[1] += dy
            amount = nudge if moving or parked is None else parked
            jitter = tuple((halton((frame + phase) % 8 + 1, b) - 0.5) * amount for b in (2, 3))
            if tex is not None:
                gl.draw(recorded_p, scenes[cur][0], (w, h), inputs=dict(ground=tex),
                        shift=tuple(offset), jitter=jitter, scale=scale, origin=origin)
            else:
                gl.draw(scene_p, scenes[cur][0], (w, h), shift=tuple(offset), jitter=jitter)
            c, d, b, r = scenes[cur][1]
            gl.draw(resolve_prog, history[cur][0], (w, h),
                    inputs=dict(sceneColor=c, sceneDepth=d, beforeDepth=b, history=history[prev][1][0]),
                    invProjection=mat4_identity(), invView=mat4_identity(),
                    prevViewProjection=mat4_translate(2.0 * dx / w, 2.0 * dy / h, 0.0),
                    cameraDelta=(0.0, 0.0, 0.0), projectionA=-1.0000244, projectionB=-0.20000244,
                    blockScale=935.0, startPixels=19.5, fullPixels=9.75,
                    feedback=float(blend), stillFeedback=float(still),
                    stillMotion=0.05, movingMotion=0.5, fastMotion=8.0, fastShare=0.85,
                    stillness=min(1.0, max(0.0, (frame - 71) / 16.0)),
                    clipWidth=float(clip), historyValid=int(frame > 0), **LEGACY_M4_UNIFORMS)
            key = 'pan' if 48 <= frame <= 71 else 'stop' if 80 <= frame <= 95 else 'held' if frame >= 384 else ''
            if not key and frame not in (47, 79, 383):
                continue
            gl.draw(copy_p, display[cur][0], (w, h), inputs=dict(src=c))
            strength = sharpen if adaptive is None else adaptive + (sharpen - adaptive) * (still ** max(0, frame - 71))
            gl.draw(composite_prog, display[cur][0], (w, h), inputs=dict(resolved=history[cur][1][0]),
                    sharpenLobe=0.2 * strength, showWeight=0)
            if not key:
                continue
            gl.draw(metric_p, stats[0], (w - 24, 3),
                    inputs=dict(nowPic=display[cur][1][0], oldPic=display[prev][1][0],
                                ref=r, oldRef=scenes[prev][1][3]))
            vals = gl.read_rgba(stats[0], w - 24, 3)
            row = (w - 24) * 4
            for idx in range(3):
                output.setdefault((key, idx), []).append(
                    [sum(vals[idx * row + k:(idx + 1) * row:4]) / (w - 24) for k in range(4)])
        return output

    def summarize(all_data):
        res = {}
        for key in ('pan', 'stop', 'held'):
            rows = [row for (k, _), vals in all_data.items() if k == key for row in vals]
            e, t, a, b = [statistics.mean(col) for col in zip(*rows)]
            res[key] = dict(err=255.0 * math.sqrt(e), delta=255.0 * math.sqrt(t), grad=100.0 * a / b)
        return res

    configs = {
        'A': dict(),
        'B': dict(sharpen=0.50, blend=0.92),
        'C': dict(sharpen=0.50, blend=0.92, parked=1.0, adaptive=0.15),
    }
    motions_map = {
        'creep': [(0.025, 0.31, 2), (0.054, -0.22, 4), (0.095, 0.13, 6)],
        'pan': [(0.19, -0.3, 7), (0.42, 0.06, 5), (0.76, 0.12, 3), (1.13, -0.06, 4)],
    }

    # Determinism check (unchanged shader rerun)
    r1 = summarize(run_case(speed=0.42, angle=0.06, phase=5))
    r2 = summarize(run_case(speed=0.42, angle=0.06, phase=5))
    rerun_diff = max(abs(r1[k][m] - r2[k][m]) for k in r1 for m in r1[k])
    assert rerun_diff <= RERUN_TOLERANCE, f'Non-deterministic rerun: {rerun_diff}'

    # Synthetic table (always runs)
    results = {'rerun_diff': rerun_diff, 'synthetic': {}, 'ground': None}
    for mlabel, motions in motions_map.items():
        results['synthetic'][mlabel] = {}
        for cname, opts in configs.items():
            agg = {}
            for speed, angle, phase in motions:
                for k, rows in run_case(speed=speed, angle=angle, phase=phase, **opts).items():
                    agg.setdefault(k, []).extend(rows)
            results['synthetic'][mlabel][cname] = summarize(agg)

    # Check synthetic published anchors
    for cname in ('A', 'B', 'C'):
        got_grad = results['synthetic']['pan'][cname]['pan']['grad']
        exp_grad = PUBLISHED_LEGACY['synth_pan_grad'][cname]
        assert abs(got_grad - exp_grad) <= LEGACY_CONTRAST_TOLERANCE, (
            f'Legacy synth pan grad {cname}: got {got_grad:.2f}, expected {exp_grad:.2f}')
        got_stop = results['synthetic']['pan'][cname]['stop']['delta']
        exp_stop = PUBLISHED_LEGACY['synth_pan_stop_delta'][cname]
        assert abs(got_stop - exp_stop) <= LEGACY_RMSE_TOLERANCE, (
            f'Legacy synth pan stop delta {cname}: got {got_stop:.3f}, expected {exp_stop:.3f}')

    # Optional ground capture
    if capture_path and capture_path.is_file():
        raw = capture_path.read_bytes()
        assert len(raw) == 1920 * 1080 * 16, 'Unexpected capture byte length'
        cap_tex = gl.g.texture(1920, 1080)
        gl.g.fn('TexSubImage2D', None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
                C.c_uint, C.c_uint, C.c_void_p)(
            GL_TEXTURE_2D, 0, 0, 0, 1920, 1080, GL_RGBA, GL_FLOAT, raw)
        results['ground'] = {}
        for mlabel, motions in motions_map.items():
            results['ground'][mlabel] = {}
            for cname, opts in configs.items():
                agg = {}
                for speed, angle, phase in motions:
                    for scale, origin in [(2.0, (1400.0, 28.0)), (3.0, (985.0, 170.0)), (4.0, (980.0, 115.0))]:
                        for k, rows in run_case(speed=speed, angle=angle, phase=phase, tex=cap_tex,
                                                scale=scale, origin=origin, **opts).items():
                            agg.setdefault(k, []).extend(rows)
                results['ground'][mlabel][cname] = summarize(agg)

        # Verify published ground anchors
        for cname in ('A', 'B', 'C'):
            checks = [
                ('ground_creep_delta', results['ground']['creep'][cname]['pan']['delta'], LEGACY_RMSE_TOLERANCE),
                ('ground_pan_delta', results['ground']['pan'][cname]['pan']['delta'], LEGACY_RMSE_TOLERANCE),
                ('ground_pan_grad', results['ground']['pan'][cname]['pan']['grad'], LEGACY_CONTRAST_TOLERANCE),
                ('ground_pan_held_err', results['ground']['pan'][cname]['held']['err'], LEGACY_RMSE_TOLERANCE),
            ]
            for metric_name, got, tol in checks:
                exp = PUBLISHED_LEGACY[metric_name][cname]
                assert abs(got - exp) <= tol, f'Legacy {metric_name} {cname}: got {got:.3f}, expected {exp:.3f}'
        results['ground_status'] = 'pass'
    else:
        results['ground_status'] = 'skipped (optional capture not present)'

    results['status'] = 'pass'
    return results


# ---- Suite 3: M0.2 Decoupled-Phase Perspective Motion & Reveal Fixtures ------------------------

def run_perspective_trial(gl: TaaGL, resolve_prog, composite_prog, scene_prog,
                          w, h, frames_spec, cfg, phase=0, ref_samples=16,
                          line_width=0.65, ridge_slope=0.06, leaf_seed=42,
                          save_crops_dir: Path = None, crop_prefix='',
                          post_blur_prog=None):
    """Run a deterministic perspective camera trajectory with decoupled phase and full M0.2 scoring."""
    t = gl.make_primary_targets(w, h)
    ref_fbo = gl.make_fbo_color(w, h, 1, GL_RGBA32F, GL_NEAREST)
    comp_ref_fbo = gl.make_fbo_color(w, h, 1, GL_RGBA32F, GL_NEAREST)
    blur_fbo = gl.make_fbo_color(w, h, 1, GL_RGBA16F, GL_NEAREST) if post_blur_prog else None

    proj = mat4_perspective(60.0, w / float(h), 0.1, 8192.0)
    inv_proj = mat4_inv(proj)
    bscale = block_scale(h, proj[5])
    reach = cfg.get('reach', 12.2)
    full_px = full_pixels(reach)
    nudge = cfg.get('nudge', DEFAULT_NUDGE)
    parked_nudge = cfg.get('parked_nudge', None)
    sharpen = cfg.get('sharpen', DEFAULT_SHARPEN)
    adaptive_sharpen = cfg.get('adaptive_sharpen', None)
    blend = cfg.get('blend', DEFAULT_FEEDBACK)
    still = cfg.get('still', DEFAULT_STILL_FEEDBACK)
    clip = cfg.get('clip', DEFAULT_CLIP)

    prev_view = None
    prev_vp = None
    prev_cam = None
    prev_disp = None
    prev_ref = None
    still_frames = 0
    jitter_frame = phase  # Decoupled from scene coordinates!
    cur = 0
    per_frame = []

    for f_idx, fspec in enumerate(frames_spec):
        cam = fspec['cam']
        yaw = fspec['yaw']
        pitch = fspec['pitch']
        light = fspec.get('light', 1.0)
        pillar_x = fspec.get('pillar_x', -2000.0)
        tag = fspec.get('tag', '')

        view = mat4_view_yaw_pitch(yaw, pitch)
        inv_view = mat4_inv(view)
        vp = mat4_mul(proj, view)

        history_usable = f_idx > 0
        if history_usable and camera_unchanged(cam, prev_cam, view, prev_view):
            still_frames = min(still_frames + 1, STILL_EASE_FRAMES)
        else:
            still_frames = 0
        stillness = stillness_value(still_frames)

        moving_now = still_frames == 0
        eff_nudge = nudge if (moving_now or parked_nudge is None) else parked_nudge
        jx, jy = jitter_pixels(jitter_frame)
        jitter_px = (jx * eff_nudge, jy * eff_nudge)

        common = dict(
            invProjection=inv_proj, invView=inv_view, viewProjection=vp,
            camPos=cam, resolution=(float(w), float(h)),
            blockScale=bscale, startPixels=reach, fullPixels=full_px,
            projectionA=proj[10], projectionB=proj[14],
            refSamples=ref_samples, lightScale=light, pillarX=pillar_x,
            saturatedVanilla=0, lineWidth=line_width, ridgeSlope=ridge_slope,
            leafSeed=leaf_seed, nearRampBias=0.0,
        )

        # Pass 0: vanilla + sky
        gl.draw(scene_prog, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                jitterPx=(0.0, 0.0), passMode=0, **common)
        gl.blit_depth(t['primary_fb'], t['before_fb'], w, h)

        # Pass 1: cached terrain with jitter
        gl.draw(scene_prog, t['primary_fb'], (w, h), depth_test=True, depth_mask=True,
                jitterPx=jitter_px, passMode=1, **common)

        nxt = cur ^ 1
        cam_delta = (0.0, 0.0, 0.0) if prev_cam is None else (
            cam[0] - prev_cam[0], cam[1] - prev_cam[1], cam[2] - prev_cam[2])

        # Resolve
        gl.draw(resolve_prog, t['hist'][nxt][0], (w, h),
                inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                            beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                invProjection=inv_proj, invView=inv_view,
                prevViewProjection=prev_vp if prev_vp is not None else vp,
                cameraDelta=cam_delta, projectionA=proj[10], projectionB=proj[14],
                blockScale=bscale, startPixels=reach, fullPixels=full_px,
                feedback=float(blend), stillFeedback=float(still),
                stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                stillness=float(stillness), clipWidth=float(clip),
                historyValid=1 if history_usable else 0, **LEGACY_M4_UNIFORMS)

        # Composite
        eff_sharpen = sharpen if adaptive_sharpen is None else (
            adaptive_sharpen + (sharpen - adaptive_sharpen) * (still ** still_frames))
        gl.draw(composite_prog, t['comp_fb'], (w, h),
                inputs=dict(resolved=t['hist'][nxt][1][0]),
                color_mask=(True, True, True, False),
                sharpenLobe=MAX_SHARPEN_LOBE * eff_sharpen, showWeight=0)

        disp_fb = t['primary_fb']
        if post_blur_prog is not None:
            gl.draw(post_blur_prog, blur_fbo[0], (w, h), inputs=dict(src=t['color_tex']))
            disp_fb = blur_fbo[0]

        want_score = bool(tag) or fspec.get('score', False)
        want_prev = f_idx + 1 < len(frames_spec) and (
            bool(frames_spec[f_idx + 1].get('tag', '')) or frames_spec[f_idx + 1].get('score', False))

        if want_score or want_prev:
            # Render dense independent reference at exact same pose, jitter=0
            gl.draw(scene_prog, ref_fbo[0], (w, h), jitterPx=(0.0, 0.0), passMode=2, **common)
            disp_rgba = gl.read_rgba(disp_fb, w, h)
            ref_rgba = gl.read_rgba(ref_fbo[0], w, h)

            if want_score:
                hist_rgba = gl.read_rgba(t['hist'][nxt][0], w, h)
                # Diagnostic: composite(reference) at matched sharpening
                # Copy ref RGB with synthetic alpha 2.0 via composite on ref_fbo? Wait: ref.a is cachedFrac in [0..1].
                # Let's compute composite(ref) only when needed by passing a temp buffer with alpha=2.0:
                # For speed and exactness, run composite on a tiny helper or evaluate only on scored frames:
                comp_ref_rgba = None
                if fspec.get('comp_ref', False):
                    gl.draw(composite_prog, comp_ref_fbo[0], (w, h),
                            inputs=dict(resolved=ref_fbo[1][0]),
                            sharpenLobe=MAX_SHARPEN_LOBE * eff_sharpen, showWeight=0)
                    # Note: ref_fbo.a is cachedFrac <= 1.0, so composite discards it unless alpha >= 2.0.
                    # We compute exact CAS composite(reference) in Python on owned pixels below instead (zero extra FBO).
                # Approximate center-pixel motion for aligned temporal metric
                motion_px = (0.0, 0.0)
                if prev_vp is not None:
                    # Project a representative mid-ground point (0, 0, -620) in cur & prev
                    p_cur = mat4_vec4(vp, (-cam[0], -cam[1], -620.0 - cam[2], 1.0))
                    p_prv = mat4_vec4(prev_vp, (-prev_cam[0], -prev_cam[1], -620.0 - prev_cam[2], 1.0))
                    if p_cur[3] > 0 and p_prv[3] > 0:
                        u0 = (p_cur[0] / p_cur[3] * 0.5 + 0.5) * w
                        v0 = (p_cur[1] / p_cur[3] * 0.5 + 0.5) * h
                        u1 = (p_prv[0] / p_prv[3] * 0.5 + 0.5) * w
                        v1 = (p_prv[1] / p_prv[3] * 0.5 + 0.5) * h
                        motion_px = (u1 - u0, v1 - v0)

                s = score_frame(w, h, hist_rgba, disp_rgba, ref_rgba, prev_disp, prev_ref,
                                comp_ref_rgba=comp_ref_rgba, motion_px=motion_px)
                # Matched-sharpen composite(reference) diagnostic (exact mirror of lodtaacomposite.fsh)
                if fspec.get('comp_ref', False):
                    s['composite_ref_rmse'] = composite_reference_rmse(
                        w, h, hist_rgba, ref_rgba, MAX_SHARPEN_LOBE * eff_sharpen)
                s['frame'] = f_idx
                s['tag'] = tag
                s['still_frames'] = still_frames
                s['eff_sharpen'] = eff_sharpen
                per_frame.append(s)

                if save_crops_dir is not None and fspec.get('save_crop', False):
                    save_rgba_png(gl.helper, save_crops_dir / f'{crop_prefix}_f{f_idx:03d}_disp.png', w, h, disp_rgba)
                    save_rgba_png(gl.helper, save_crops_dir / f'{crop_prefix}_f{f_idx:03d}_ref.png', w, h, ref_rgba)

            prev_disp = disp_rgba
            prev_ref = ref_rgba

        prev_view = view
        prev_vp = vp
        prev_cam = cam
        cur = nxt
        jitter_frame += 1

    return per_frame


def composite_reference_rmse(w, h, hist_rgba, ref_rgba, sharpen_lobe, border=8):
    """Exact mirror of lodtaacomposite.fsh applied to the ground-truth reference image."""
    sq = 0.0
    n = 0
    for y in range(border, h - border):
        for x in range(border, w - border):
            i = (y * w + x) * 4
            ramp = abs(hist_rgba[i + 3]) - 1.0
            if ramp <= 0.0:
                continue
            n += 1
            c = ref_rgba[i:i + 3]
            if sharpen_lobe <= 0.0:
                out = c
            else:
                nb = [
                    ref_rgba[((y + 1) * w + x) * 4:((y + 1) * w + x) * 4 + 3],
                    ref_rgba[((y - 1) * w + x) * 4:((y - 1) * w + x) * 4 + 3],
                    ref_rgba[(y * w + x + 1) * 4:(y * w + x + 1) * 4 + 3],
                    ref_rgba[(y * w + x - 1) * 4:(y * w + x - 1) * 4 + 3],
                ]
                out = []
                for ch in range(3):
                    lo = min(c[ch], nb[0][ch], nb[1][ch], nb[2][ch], nb[3][ch])
                    hi = max(c[ch], nb[0][ch], nb[1][ch], nb[2][ch], nb[3][ch])
                    amt = math.sqrt(clamp(min(lo, 1.0 - hi) / max(hi, 1e-4), 0.0, 1.0))
                    lobe = -amt * (sharpen_lobe * ramp)
                    val = max((c[ch] + lobe * (nb[0][ch] + nb[1][ch] + nb[2][ch] + nb[3][ch])) / (1.0 + 4.0 * lobe), 0.0)
                    out.append(val)
            d = luma(out[0], out[1], out[2]) - luma(c[0], c[1], c[2])
            sq += d * d
    return 255.0 * math.sqrt(sq / n) if n > 0 else 0.0


def build_perspective_scenarios(split='tune'):
    """Distinct frozen camera paths, origins, phases, leaf masks, line widths & slopes for tune vs eval."""
    if split == 'tune':
        base_cam = (0.0, 0.0, 0.0)
        base_yaw, base_pitch = 0.0, 0.0
        phases = [0, 3]
        line_w, slope, seed = 4.6, 0.08, 42
    else:
        base_cam = (14.0, -3.5, 6.0)
        base_yaw, base_pitch = 0.035, -0.015
        phases = [2, 5]
        line_w, slope, seed = 3.5, -0.09, 137

    scenarios = {}

    # 1. Diagonal pan -> stop (48 pan + 48 stop; inspects frames 1..8 individually, first 250ms, legacy 9..24, settled)
    pan_stop = []
    yaw, pitch = base_yaw, base_pitch
    for f in range(96):
        if f < 48:
            yaw += 0.0022
            pitch += 0.00045
        tag = ''
        if 32 <= f <= 47:
            tag = 'pan'
        elif 48 <= f <= 55:
            tag = f'stop_f{f - 47}'
        elif 56 <= f <= 71:
            tag = 'stop_9_24'
        elif 88 <= f <= 95:
            tag = 'settled'
        pan_stop.append(dict(
            cam=base_cam, yaw=yaw, pitch=pitch, tag=tag,
            comp_ref=(f in (47, 95)),
            save_crop=(f in (47, 48, 55, 95)),
        ))
    scenarios['pan_stop'] = pan_stop

    # 2. Slow creep (sub-pixel rotation)
    creep = []
    yaw, pitch = base_yaw, base_pitch
    for f in range(48):
        yaw += 0.00032
        pitch -= 0.00009
        creep.append(dict(cam=base_cam, yaw=yaw, pitch=pitch, tag=('creep' if 32 <= f <= 47 else '')))
    scenarios['creep'] = creep

    # 3. Walking (camera translation with distant terrain moving < 0.05 px/frame -> tests whole-camera motion)
    walking = []
    cx, cy, cz = base_cam
    for f in range(48):
        cx += 0.06
        cz -= 0.08
        walking.append(dict(cam=(cx, cy, cz), yaw=base_yaw, pitch=base_pitch,
                            tag=('walk' if 32 <= f <= 47 else '')))
    scenarios['walking'] = walking

    # 4. Idle noise (sub-threshold float jitter < StillStepBlocks & < StillTurn -> must count as still!)
    idle = []
    for f in range(40):
        jx = ((f % 3) - 1) * 1e-4
        jy = (((f * 7) % 5) - 2) * 2e-6
        idle.append(dict(cam=(base_cam[0] + jx, base_cam[1], base_cam[2]),
                         yaw=base_yaw + jy, pitch=base_pitch,
                         tag=('idle' if 24 <= f <= 39 else '')))
    scenarios['idle_noise'] = idle

    # 5. Intermittent mouse counts (move 2 frames, pause 2 frames, repeat)
    intermittent = []
    yaw = base_yaw
    for f in range(48):
        if (f % 4) in (0, 1):
            yaw += 0.0018
        intermittent.append(dict(cam=base_cam, yaw=yaw, pitch=base_pitch,
                                 tag=('intermittent' if 32 <= f <= 47 else '')))
    scenarios['intermittent_mouse'] = intermittent

    # 6. Alternating frame intervals (8.33ms / 25ms steps -> 0.5x / 1.5x motion per frame, same avg speed)
    alt_dt = []
    yaw = base_yaw
    for f in range(48):
        step = 0.0011 if (f % 2 == 0) else 0.0033
        yaw += step
        alt_dt.append(dict(cam=base_cam, yaw=yaw, pitch=base_pitch,
                           tag=('alt_dt' if 32 <= f <= 47 else '')))
    scenarios['alternating_dt'] = alt_dt

    # 7. Sudden lighting change while stationary
    light_step = []
    for f in range(48):
        light = 0.65 if f < 24 else 1.0
        tag = 'light_pre' if 16 <= f <= 23 else ('light_post' if 24 <= f <= 47 else '')
        light_step.append(dict(cam=base_cam, yaw=base_yaw, pitch=base_pitch, light=light, tag=tag))
    scenarios['light_step'] = light_step

    # 8. Foreground reveal (vanilla pillar slides across cached terrain, revealing ground behind it)
    reveal = []
    for f in range(48):
        px = -8.0 if f < 20 else (-8.0 + (f - 19) * 2.5)
        tag = 'reveal_pre' if 12 <= f <= 19 else ('reveal_post' if 20 <= f <= 47 else '')
        reveal.append(dict(cam=base_cam, yaw=base_yaw, pitch=base_pitch, pillar_x=px, tag=tag,
                           save_crop=(f in (19, 21, 25, 35))))
    scenarios['reveal'] = reveal

    return dict(scenarios=scenarios, phases=phases, line_width=line_w, ridge_slope=slope, leaf_seed=seed)


def run_perspective_suite(gl: TaaGL, resolve_prog, composite_prog, scene_prog, split='tune',
                          out_dir: Path = None):
    w, h = 160, 112
    spec = build_perspective_scenarios(split)
    controls = {
        'A': dict(sharpen=1.00, blend=0.97, still=0.99, nudge=0.50),
        'B': dict(sharpen=0.50, blend=0.92, still=0.99, nudge=0.50),
        'B0': dict(sharpen=0.00, blend=0.92, still=0.99, nudge=0.50),
        'C': dict(sharpen=0.50, blend=0.92, still=0.99, nudge=0.50, parked_nudge=1.00, adaptive_sharpen=0.15),
    }

    summary = {'split': split, 'phases': spec['phases'], 'controls': {}}
    # Freeze common settled noise floor on reveal_pre across B before measuring reveal recovery
    reveal_floor = None
    for cname in ('B', 'A', 'B0', 'C'):
        cfg = controls[cname]
        summary['controls'][cname] = {}
        for sname, frames in spec['scenarios'].items():
            phase_rows = []
            for ph in spec['phases']:
                crops = (out_dir / 'crops' / split) if (out_dir and ph == spec['phases'][0] and sname in ('pan_stop', 'reveal')) else None
                rows = run_perspective_trial(
                    gl, resolve_prog, composite_prog, scene_prog, w, h, frames, cfg,
                    phase=ph, line_width=spec['line_width'], ridge_slope=spec['ridge_slope'],
                    leaf_seed=spec['leaf_seed'], save_crops_dir=crops, crop_prefix=f'{cname}_{sname}')
                phase_rows.append(rows)

            # Group by tag
            by_tag = {}
            for rows in phase_rows:
                for r in rows:
                    by_tag.setdefault(r['tag'], []).append(r)

            s_out = {t: mean_metrics(rs) for t, rs in by_tag.items()}

            if sname == 'pan_stop':
                # First 8 stopped frames individually + first 250ms (frames 1..15 at 60 FPS)
                f1_8 = [s_out[f'stop_f{k}']['temporal_rms'] for k in range(1, 9)]
                first_250 = [r for rows in phase_rows for r in rows if 48 <= r['frame'] <= 62]
                s_out['stop_f1_to_f8_temporal'] = [round(v, 3) for v in f1_8]
                s_out['stop_first_250ms'] = mean_metrics(first_250)

            if sname == 'idle_noise':
                # Verify idle camera actually reached stillness = 1.0
                avg_still = statistics.mean(r['still_frames'] for rows in phase_rows for r in rows)
                assert avg_still >= STILL_EASE_FRAMES - 0.01, f'Idle noise failed to settle: {avg_still}'

            if sname == 'walking':
                # Verify walking never falsely counted as still
                max_still = max(r['still_frames'] for rows in phase_rows for r in rows)
                assert max_still == 0, f'Walking falsely counted as still: {max_still}'

            if sname == 'reveal':
                if cname == 'B' and reveal_floor is None:
                    reveal_floor = s_out['reveal_pre']['display_rmse']
                thresh = (reveal_floor if reveal_floor is not None else s_out['reveal_pre']['display_rmse']) + 2.0
                # Compute frames after frame 20 until 3 consecutive frames < thresh
                post_by_f = {}
                for rows in phase_rows:
                    for r in rows:
                        if r['tag'] == 'reveal_post':
                            post_by_f.setdefault(r['frame'], []).append(r['display_rmse'])
                seq = [(f, statistics.mean(vs)) for f, vs in sorted(post_by_f.items())]
                recovered_frame = None
                consec = 0
                for f, err in seq:
                    if err <= thresh:
                        consec += 1
                        if consec >= 3:
                            recovered_frame = f - 2 - 20
                            break
                    else:
                        consec = 0
                s_out['reveal_recovery'] = dict(
                    frozen_noise_floor=round(reveal_floor or 0.0, 3),
                    threshold_255=round(thresh, 3),
                    peak_display_rmse=round(max(e for _, e in seq), 3),
                    recovered_frames=recovered_frame,
                    recovered_ms=(round(recovered_frame * (1000.0 / 60.0), 1) if recovered_frame is not None else None),
                    non_recovery=(recovered_frame is None),
                )

            summary['controls'][cname][sname] = s_out

    summary['status'] = 'pass'
    return summary


# ---- Suite 4: M0.2 FP16 (RGBA16F) Quantization & Latching Fixtures -----------------------------

def run_fp16_suite(gl: TaaGL, resolve_prog, vsh_src):
    """Measure real RGBA16F GPU history latching on constant-field steps and slow ramps at 60 & 240 FPS."""
    w, h = 32, 32
    fill_p = gl.program(vsh_src, CONSTANT_FIELD_FSH)
    t = gl.make_primary_targets(w, h, color_fmt=GL_RGBA16F)
    proj = mat4_perspective(60.0, 1.0, 0.1, 8192.0)
    inv_proj = mat4_inv(proj)
    view = mat4_identity()
    vp = proj
    bscale = block_scale(h, proj[5])

    def clear_depth(fb):
        gl.call('BindFramebuffer', GL_FRAMEBUFFER, fb)
        gl.g.fn('DepthMask', None, C.c_ubyte)(1)
        gl.g.fn('ClearDepth', None, C.c_double)(1.0)
        gl.call('Clear', GL_DEPTH_BUFFER_BIT)

    def run_step(start_val, target_val, still_weight, steps=480):
        # Clear beforeDepth to 1.0 (sky), draw cached terrain at depth 0.99991 (full ramp)
        clear_depth(t['before_fb'])
        cur = 0
        for f in range(steps):
            val = start_val if f < 4 else target_val
            gl.draw(fill_p, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                    fillColor=(val, val, val), fragDepth=0.99991)
            nxt = cur ^ 1
            gl.draw(resolve_prog, t['hist'][nxt][0], (w, h),
                    inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                                beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                    invProjection=inv_proj, invView=view, prevViewProjection=vp,
                    cameraDelta=(0.0, 0.0, 0.0), projectionA=proj[10], projectionB=proj[14],
                    blockScale=bscale, startPixels=19.5, fullPixels=9.75,
                    feedback=0.92, stillFeedback=float(still_weight),
                    stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                    fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                    stillness=1.0, clipWidth=DEFAULT_CLIP, historyValid=1 if f > 0 else 0, **LEGACY_M4_UNIFORMS)
            cur = nxt
        out = gl.read_rgba(t['hist'][cur][0], w, h)
        center = out[(16 * w + 16) * 4]
        return dict(
            final=round(center, 6),
            residual_255=round((target_val - center) * 255.0, 3),
            abs_residual_255=round(abs(target_val - center) * 255.0, 3),
        )

    def run_slow_ramp(fps, still_weight, duration_s=2.0):
        clear_depth(t['before_fb'])
        frames = int(fps * duration_s)
        cur = 0
        vals = []
        for f in range(frames):
            target = 0.25 + 0.50 * (f / float(max(frames - 1, 1)))
            gl.draw(fill_p, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                    fillColor=(target, target, target), fragDepth=0.99991)
            nxt = cur ^ 1
            gl.draw(resolve_prog, t['hist'][nxt][0], (w, h),
                    inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                                beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                    invProjection=inv_proj, invView=view, prevViewProjection=vp,
                    cameraDelta=(0.0, 0.0, 0.0), projectionA=proj[10], projectionB=proj[14],
                    blockScale=bscale, startPixels=19.5, fullPixels=9.75,
                    feedback=0.92, stillFeedback=float(still_weight),
                    stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                    fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                    stillness=1.0, clipWidth=DEFAULT_CLIP, historyValid=1 if f > 0 else 0, **LEGACY_M4_UNIFORMS)
            cur = nxt
            if f % max(1, fps // 60) == 0:
                out = gl.read_rgba(t['hist'][cur][0], w, h)
                vals.append((target, out[(16 * w + 16) * 4]))
        end_lag = abs(vals[-1][0] - vals[-1][1]) * 255.0
        stall_steps = sum(1 for k in range(1, len(vals)) if vals[k][1] == vals[k - 1][1])
        return dict(fps=fps, still_weight=round(still_weight, 6),
                    end_lag_255=round(end_lag, 3), stall_samples=stall_steps, total_samples=len(vals))

    w60 = 0.99
    w240_scaled = 0.99 ** (60.0 / 240.0)  # 0.9974906...
    step_cases = [
        ('up_0.75_0.80', 0.75, 0.80),
        ('dn_0.80_0.75', 0.80, 0.75),
        ('up_0.20_0.25', 0.20, 0.25),
        ('dn_0.25_0.20', 0.25, 0.20),
        ('up_0.10_0.15', 0.10, 0.15),
    ]
    weight_trials = [
        ('fps60_w0.99', w60, 480),
        ('fps240_scaled_w0.99749', w240_scaled, 1920),
        ('ceiling_w0.984375', 1.0 - 1.0 / 64.0, 480),
        ('ceiling_w0.96875', 1.0 - 1.0 / 32.0, 480),
    ]

    steps_out = {}
    for wlabel, weight, nsteps in weight_trials:
        steps_out[wlabel] = {
            cname: run_step(s0, s1, weight, steps=nsteps)
            for cname, s0, s1 in step_cases
        }

    # Verify our known FP16 latching physics reproduces on real GPU RGBA16F:
    assert steps_out['fps240_scaled_w0.99749']['up_0.75_0.80']['abs_residual_255'] > 10.0, (
        'Expected >10/255 RGBA16F latching at w=0.99749 on 0.75->0.80')
    assert steps_out['fps60_w0.99']['up_0.75_0.80']['abs_residual_255'] > 4.0, (
        'Expected >4/255 RGBA16F latching at w=0.99 on 0.75->0.80')

    ramps_out = dict(
        fps60_w0_99=run_slow_ramp(60, w60),
        fps240_scaled=run_slow_ramp(240, w240_scaled),
        fps240_ceiling_0_96875=run_slow_ramp(240, 1.0 - 1.0 / 32.0),
    )

    return dict(status='pass', steps=steps_out, ramps=ramps_out)


# ---- Suite 5: M0.2 Saturated-Foreground Contamination Fixtures ---------------------------------

def run_contamination_suite(gl: TaaGL, resolve_prog, composite_prog, scene_prog):
    """Isolate saturated vanilla foreground leakage through composite, 3x3 box, and reconstruction."""
    w, h = 128, 96
    t = gl.make_primary_targets(w, h)
    proj = mat4_perspective(60.0, w / float(h), 0.1, 8192.0)
    inv_proj = mat4_inv(proj)
    bscale = block_scale(h, proj[5])
    reach = 12.2
    full_px = full_pixels(reach)

    def run_mode(moving=False):
        cur = 0
        prev_vp = None
        prev_cam = (0.0, 0.0, 0.0)
        yaw = 0.0
        for f in range(24):
            if moving:
                yaw += 0.004  # moves cached terrain across the magenta vanilla boundary
            view = mat4_view_yaw_pitch(yaw, 0.0)
            inv_view = mat4_inv(view)
            vp = mat4_mul(proj, view)
            common = dict(
                invProjection=inv_proj, invView=inv_view, viewProjection=vp,
                camPos=(0.0, 0.0, 0.0), resolution=(float(w), float(h)),
                blockScale=bscale, startPixels=reach, fullPixels=full_px,
                projectionA=proj[10], projectionB=proj[14],
                refSamples=16, lightScale=1.0, pillarX=-4.0,
                saturatedVanilla=1, lineWidth=0.65, ridgeSlope=0.04, leafSeed=42, nearRampBias=0.0,
            )
            gl.draw(scene_prog, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                    jitterPx=(0.0, 0.0), passMode=0, **common)
            gl.blit_depth(t['primary_fb'], t['before_fb'], w, h)
            jx, jy = jitter_pixels(f)
            gl.draw(scene_prog, t['primary_fb'], (w, h), depth_test=True, depth_mask=True,
                    jitterPx=(jx * 0.5, jy * 0.5), passMode=1, **common)

            nxt = cur ^ 1
            gl.draw(resolve_prog, t['hist'][nxt][0], (w, h),
                    inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                                beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                    invProjection=inv_proj, invView=inv_view,
                    prevViewProjection=prev_vp if prev_vp is not None else vp,
                    cameraDelta=(0.0, 0.0, 0.0), projectionA=proj[10], projectionB=proj[14],
                    blockScale=bscale, startPixels=reach, fullPixels=full_px,
                    feedback=0.92, stillFeedback=0.99,
                    stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                    fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                    stillness=0.0 if moving else 1.0, clipWidth=DEFAULT_CLIP,
                    historyValid=1 if f > 0 else 0, **LEGACY_M4_UNIFORMS)
            gl.draw(composite_prog, t['comp_fb'], (w, h),
                    inputs=dict(resolved=t['hist'][nxt][1][0]),
                    color_mask=(True, True, True, False),
                    sharpenLobe=MAX_SHARPEN_LOBE * 1.0, showWeight=0)
            prev_vp = vp
            cur = nxt

        hist_rgba = gl.read_rgba(t['hist'][cur][0], w, h)
        disp_rgba = gl.read_rgba(t['primary_fb'], w, h)

        # Measure max channel residual vs neutral gray (0.30, 0.30, 0.30) on cached pixels
        # directly adjacent to vanilla (|hist.a| == 0)
        adj_hist_max = 0.0
        adj_disp_max = 0.0
        adj_count = 0
        for y in range(4, h - 4):
            for x in range(4, w - 4):
                i = (y * w + x) * 4
                if hist_rgba[i + 3] <= 1.01:
                    continue  # only cached terrain
                # Check if any 4-neighbor is vanilla (alpha == 0)
                near_v = any(hist_rgba[((y + dy) * w + (x + dx)) * 4 + 3] == 0.0
                             for dx, dy in ((-1, 0), (1, 0), (0, -1), (0, 1)))
                if not near_v:
                    continue
                adj_count += 1
                eh = max(abs(hist_rgba[i + c] - 0.30) for c in range(3)) * 255.0
                ed = max(abs(disp_rgba[i + c] - 0.30) for c in range(3)) * 255.0
                adj_hist_max = max(adj_hist_max, eh)
                adj_disp_max = max(adj_disp_max, ed)
        assert adj_count > 20, f'Too few vanilla-adjacent cached pixels: {adj_count}'
        return dict(
            adjacent_pixels=adj_count,
            pre_composite_history_max_ch_255=round(adj_hist_max, 3),
            post_composite_display_max_ch_255=round(adj_disp_max, 3),
            composite_only_leak_255=round(adj_disp_max - adj_hist_max, 3),
        )

    stationary = run_mode(moving=False)
    moving = run_mode(moving=True)

    # Multi-distance (1..4 px) foreground contamination check across adaptive-round, adaptive-m4-120,
    # adaptive-rigid, adaptive-rigid-120 and adaptive-motion-120 for both an independently moving
    # foreground pillar (425 & 60 FPS) and pure rotation past a stationary foreground pillar (425 FPS).
    def run_distance_contam(flags, ref_fps, fps, moving_pillar, nudge=0.5, sharpen=0.50):
        dt = 1.0 / fps
        k = (dt * ref_fps) if (flags & 1) else 1.0
        rate = 1.0 / k
        n_frames = 64 if fps > 100 else 32
        cur = 0
        prev_vp = None
        yaw = 0.0
        pillar_x = -8.0
        max_hist = {1: 0.0, 2: 0.0, 3: 0.0, 4: 0.0}
        max_disp = {1: 0.0, 2: 0.0, 3: 0.0, 4: 0.0}
        counts = {1: 0, 2: 0, 3: 0, 4: 0}
        for f in range(n_frames):
            yaw += 0.003 * (60.0 / fps)
            if moving_pillar:
                pillar_x += 1.5 * (60.0 / fps)
            view = mat4_view_yaw_pitch(yaw, 0.0)
            inv_view = mat4_inv(view)
            vp = mat4_mul(proj, view)
            common = dict(
                invProjection=inv_proj, invView=inv_view, viewProjection=vp,
                camPos=(0.0, 0.0, 0.0), resolution=(float(w), float(h)),
                blockScale=bscale, startPixels=reach, fullPixels=full_px,
                projectionA=proj[10], projectionB=proj[14],
                refSamples=16, lightScale=1.0, pillarX=pillar_x,
                saturatedVanilla=1, lineWidth=0.65, ridgeSlope=0.04, leafSeed=42, nearRampBias=0.0,
            )
            gl.draw(scene_prog, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                    jitterPx=(0.0, 0.0), passMode=0, **common)
            gl.blit_depth(t['primary_fb'], t['before_fb'], w, h)
            jx, jy = jitter_pixels(f)
            gl.draw(scene_prog, t['primary_fb'], (w, h), depth_test=True, depth_mask=True,
                    jitterPx=(jx * nudge, jy * nudge), passMode=1, **common)
            nxt = cur ^ 1
            gl.draw(resolve_prog, t['hist'][nxt][0], (w, h),
                    inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                                beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                    invProjection=inv_proj, invView=inv_view,
                    prevViewProjection=prev_vp if prev_vp is not None else vp,
                    cameraDelta=(0.0, 0.0, 0.0), projectionA=proj[10], projectionB=proj[14],
                    blockScale=bscale, startPixels=reach, fullPixels=full_px,
                    feedback=0.92, stillFeedback=0.99,
                    stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                    fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                    stillness=0.0, clipWidth=DEFAULT_CLIP,
                    historyValid=1 if f > 0 else 0,
                    timeScaleK=k, motionRateScale=rate, adaptiveFlags=flags, frameSeed=f)
            gl.draw(composite_prog, t['comp_fb'], (w, h),
                    inputs=dict(resolved=t['hist'][nxt][1][0]),
                    color_mask=(True, True, True, False),
                    sharpenLobe=MAX_SHARPEN_LOBE * sharpen, showWeight=0)
            prev_vp = vp
            cur = nxt
            if f >= n_frames - 16:
                hr = gl.read_rgba(t['hist'][cur][0], w, h)
                dr = gl.read_rgba(t['primary_fb'], w, h)
                van = [[hr[(y * w + x) * 4 + 3] == 0.0 for x in range(w)] for y in range(h)]
                for y in range(12, 44):
                    for x in range(10, w - 10):
                        i = (y * w + x) * 4
                        if hr[i + 3] <= 1.01:
                            continue
                        if any(hr[((y + dy) * w + (x + dx)) * 4 + 3] < -0.5
                               for dy in range(-5, 6) for dx in range(-5, 6)):
                            continue
                        dmin = 99
                        for r in range(1, 5):
                            found = any(van[y + dy][x + dx]
                                        for dy in range(-r, r + 1) for dx in range(-r, r + 1)
                                        if max(abs(dx), abs(dy)) == r)
                            if found:
                                dmin = r
                                break
                        if 1 <= dmin <= 4:
                            counts[dmin] += 1
                            eh = max(abs(hr[i + c] - 0.30) for c in range(3)) * 255.0
                            ed = max(abs(dr[i + c] - 0.30) for c in range(3)) * 255.0
                            if eh > max_hist[dmin]: max_hist[dmin] = eh
                            if ed > max_disp[dmin]: max_disp[dmin] = ed
        for d in (1, 2, 3, 4):
            assert counts[d] > 0, f'Contamination distance bucket d{d} received zero samples'
        return dict(
            hist={f'd{d}': round(v, 3) for d, v in max_hist.items()},
            disp={f'd{d}': round(v, 3) for d, v in max_disp.items()},
            counts={f'd{d}': counts[d] for d in (1, 2, 3, 4)},
        )

    rigid_contam = {}
    for scen_key, mov_p, fps in (
        ('moving_pillar_425fps', True, 425.0),
        ('moving_pillar_60fps', True, 60.0),
        ('static_rotation_425fps', False, 425.0),
    ):
        sc_res = {
            'adaptive-round': run_distance_contam(2, 60.0, fps, mov_p),
            'adaptive-m4-120': run_distance_contam(3, 120.0, fps, mov_p),
            'adaptive-m4-120-sh70': run_distance_contam(3, 120.0, fps, mov_p, sharpen=0.70),
            'adaptive-rigid': run_distance_contam(6, 60.0, fps, mov_p),
            'adaptive-rigid-120': run_distance_contam(7, 120.0, fps, mov_p),
            'adaptive-motion-120': run_distance_contam(15, 120.0, fps, mov_p, nudge=1.0),
            'adaptive-probe-120': run_distance_contam(31, 120.0, fps, mov_p, nudge=1.0),
            'promoted-m6': run_distance_contam(31, 120.0, fps, mov_p, nudge=1.0, sharpen=0.70),
        }
        rigid_contam[scen_key] = sc_res
        for rig_name, base_name in (
            ('adaptive-rigid', 'adaptive-round'),
            ('adaptive-rigid-120', 'adaptive-m4-120'),
            ('adaptive-motion-120', 'adaptive-m4-120'),
            ('adaptive-probe-120', 'adaptive-m4-120'),
            ('promoted-m6', 'adaptive-m4-120-sh70'),
        ):
            for dkey in ('d1', 'd2', 'd3', 'd4'):
                for part in ('disp', 'hist'):
                    rv = sc_res[rig_name][part][dkey]
                    bv = sc_res[base_name][part][dkey]
                    assert rv <= bv + 0.5, (
                        f'Foreground contamination regression in {scen_key} {rig_name} {part} {dkey}: {rv} > {bv}')

    return dict(status='pass', stationary=stationary, moving=moving, rigid_multi_distance=rigid_contam)


# ---- Suite 6: M0.2 Negative Controls & Reference Convergence -----------------------------------

def run_negative_controls_and_convergence(gl: TaaGL, resolve_prog, composite_prog, scene_prog, vsh_src):
    w, h = 160, 112
    blur_prog = gl.program(vsh_src, BOX_BLUR_FSH)
    spec = build_perspective_scenarios('tune')
    pan_frames = spec['scenarios']['pan_stop']

    def pan_only(rows):
        return mean_metrics([r for r in rows if r['tag'] == 'pan'])

    kw = dict(phase=0, line_width=spec['line_width'], ridge_slope=spec['ridge_slope'], leaf_seed=spec['leaf_seed'])
    b_rows = run_perspective_trial(gl, resolve_prog, composite_prog, scene_prog, w, h, pan_frames,
                                   dict(sharpen=0.50, blend=0.92), **kw)
    blur_rows = run_perspective_trial(gl, resolve_prog, composite_prog, scene_prog, w, h, pan_frames,
                                      dict(sharpen=0.50, blend=0.92), post_blur_prog=blur_prog, **kw)
    # sharpen=1.20 -> sharpenLobe=0.24 (< 0.25 pole): genuine severe over-sharpening without sign inversion
    oversharp_rows = run_perspective_trial(gl, resolve_prog, composite_prog, scene_prog, w, h, pan_frames,
                                           dict(sharpen=1.20, blend=0.92), **kw)

    mb = pan_only(b_rows)
    mblur = pan_only(blur_rows)
    mover = pan_only(oversharp_rows)

    # Negative control assertions:
    # 1) Blur reduces temporal_rms (and can even lower L2 RMSE on noisy pans!), so the scoring
    #    MUST reject it via edge contrast loss and thin-line survival loss.
    assert mblur['grad_contrast_pct'] < mb['grad_contrast_pct'] - 15.0, (
        f'Blur negative control not caught by contrast: blur={mblur["grad_contrast_pct"]:.1f}% vs B={mb["grad_contrast_pct"]:.1f}%')
    assert mblur['line_survival_pct'] < mb['line_survival_pct'] - 25.0, (
        f'Blur negative control not caught by line survival: blur={mblur["line_survival_pct"]:.1f}% vs B={mb["line_survival_pct"]:.1f}%')

    # 2) Over-sharpen MUST be caught by elevated contrast (>110% or >> B), overshoot, and temporal error
    assert mover['grad_contrast_pct'] > mb['grad_contrast_pct'] + 15.0, (
        f'Over-sharpen not caught by contrast: over={mover["grad_contrast_pct"]:.1f}% vs B={mb["grad_contrast_pct"]:.1f}%')
    assert mover['overshoot_bright'] > mb['overshoot_bright'] + 2.0 or mover['overshoot_dark'] > mb['overshoot_dark'] + 2.0, (
        'Over-sharpen not caught by overshoot')
    assert mover['temporal_rms'] > mb['temporal_rms'] + 0.3, (
        f'Over-sharpen not caught by temporal error: over={mover["temporal_rms"]:.2f} vs B={mb["temporal_rms"]:.2f}')

    # Reference convergence check: 16x16 vs 32x32 supersampled reference on representative poses
    ref16_fbo = gl.make_fbo_color(w, h, 1, GL_RGBA32F, GL_NEAREST)
    ref32_fbo = gl.make_fbo_color(w, h, 1, GL_RGBA32F, GL_NEAREST)
    proj = mat4_perspective(60.0, w / float(h), 0.1, 8192.0)
    inv_proj = mat4_inv(proj)
    bscale = block_scale(h, proj[5])
    conv_rmses = []
    for f_idx in (0, 24, 47):
        fs = pan_frames[f_idx]
        view = mat4_view_yaw_pitch(fs['yaw'], fs['pitch'])
        inv_view = mat4_inv(view)
        vp = mat4_mul(proj, view)
        common = dict(
            invProjection=inv_proj, invView=inv_view, viewProjection=vp,
            camPos=fs['cam'], resolution=(float(w), float(h)),
            blockScale=bscale, startPixels=12.2, fullPixels=6.1,
            projectionA=proj[10], projectionB=proj[14],
            lightScale=1.0, pillarX=-2000.0, saturatedVanilla=0,
            lineWidth=spec['line_width'], ridgeSlope=spec['ridge_slope'],
            leafSeed=spec['leaf_seed'], nearRampBias=0.0,
        )
        gl.draw(scene_prog, ref16_fbo[0], (w, h), jitterPx=(0.0, 0.0), passMode=2, refSamples=16, **common)
        gl.draw(scene_prog, ref32_fbo[0], (w, h), jitterPx=(0.0, 0.0), passMode=2, refSamples=32, **common)
        r16 = gl.read_rgba(ref16_fbo[0], w, h)
        r32 = gl.read_rgba(ref32_fbo[0], w, h)
        sq = 0.0
        n = w * h
        for i in range(0, n * 4, 4):
            d = luma(r16[i], r16[i + 1], r16[i + 2]) - luma(r32[i], r32[i + 1], r32[i + 2])
            sq += d * d
        conv_rmses.append(255.0 * math.sqrt(sq / n))

    max_conv = max(conv_rmses)
    assert max_conv <= REF_CONVERGENCE_TOLERANCE, (
        f'Reference 16x16 vs 32x32 did not converge within {REF_CONVERGENCE_TOLERANCE}: {max_conv:.3f}')

    return dict(
        status='pass',
        negative_controls=dict(
            baseline_B=mb,
            blurred=mblur,
            oversharpened=mover,
        ),
        reference_convergence=dict(
            per_pose_rmse_255=[round(v, 4) for v in conv_rmses],
            max_rmse_255=round(max_conv, 4),
            tolerance_255=REF_CONVERGENCE_TOLERANCE,
        ),
    )


# ---- Suite 7: M4 Production Shader GPU Verification (time-scaling + RoundHalf) ----------------

def run_m4_suite(gl: TaaGL, resolve_prog, composite_prog, scene_prog, vsh_src):
    """Verify real production lodtaaresolve.fsh M4 paths directly on the GPU:
    1) Bit-exact RoundHalf constant-field equality across ALL 3 RGB channels (zero, subnormal, mid, powers of 2, HDR) at 240 FPS
    2) Unbiased RGBA16F step convergence at 60 & 240 FPS (adaptiveFlags=3) + RoundHalf-only (adaptiveFlags=2)
    3) Real GPU-executed moving fast-turn retention invariance across 30/60/120/240 FPS (adaptiveFlags=3)
    4) Real GPU-executed partial-Reach spatial ramp invariance at 240 FPS (spatial ramp outside exp2)
    5) Direct HEAD-vs-updated bit-exact current/trial (adaptiveFlags=0) GPU parity over 48 pan-and-stop frames
    """
    w, h = 64, 64
    fill_p = gl.program(vsh_src, CONSTANT_FIELD_FSH)
    # Use RGBA32F primary input so target colors like 0.80 are not pre-truncated before resolve
    t = gl.make_primary_targets(w, h, color_fmt=GL_RGBA32F)
    proj = mat4_perspective(60.0, 1.0, 0.1, 8192.0)
    inv_proj = mat4_inv(proj)
    view = mat4_identity()
    bscale = block_scale(h, proj[5])

    def clear_depth(fb):
        gl.call('BindFramebuffer', GL_FRAMEBUFFER, fb)
        gl.g.fn('DepthMask', None, C.c_ubyte)(1)
        gl.g.fn('ClearDepth', None, C.c_double)(1.0)
        gl.call('Clear', GL_DEPTH_BUFFER_BIT)

    def run_const_or_step(s0, s1, fps, dur_s, start_px=19.5, frag_depth=0.99991,
                          stillness_val=1.0, feed=0.92, still_feed=0.99, flags=3):
        clear_depth(t['before_fb'])
        steps = max(2, int(round(fps * dur_s)))
        k = (60.0 / fps) if (flags & 1) else 1.0
        cur = 0
        for f in range(steps):
            val = s0 if f < 2 else s1
            gl.draw(fill_p, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                    fillColor=(val, val, val), fragDepth=frag_depth)
            nxt = cur ^ 1
            gl.draw(resolve_prog, t['hist'][nxt][0], (w, h),
                    inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                                beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                    invProjection=inv_proj, invView=view, prevViewProjection=proj,
                    cameraDelta=(0.0, 0.0, 0.0), projectionA=proj[10], projectionB=proj[14],
                    blockScale=bscale, startPixels=start_px, fullPixels=start_px * 0.5,
                    feedback=feed, stillFeedback=still_feed,
                    stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                    fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                    stillness=stillness_val, clipWidth=DEFAULT_CLIP,
                    historyValid=1 if f > 0 else 0,
                    timeScaleK=k, motionRateScale=1.0 / k, adaptiveFlags=flags, frameSeed=f)
            cur = nxt
        out = gl.read_rgba(t['hist'][cur][0], w, h)
        r_vals = [out[(y * w + x) * 4] for y in range(8, h - 8) for x in range(8, w - 8)]
        max_rgb_err = max(
            abs(out[(y * w + x) * 4 + ch] - s1)
            for y in range(8, h - 8) for x in range(8, w - 8) for ch in range(3)
        )
        return statistics.mean(r_vals), statistics.pstdev(r_vals), max_rgb_err

    # 1) Constant-field exactness across full fp16 range (exact fp16 values must equal input identically
    # across ALL 3 RGB channels; non-fp16 RGBA32F inputs like 0.30/0.80 unbiased within 0.05/255).
    const_max_err = {}
    exact_fp16 = (0.0, 336.0 / 16777216.0, 0.25, 0.75, 1.0, 2.5)
    for val in exact_fp16:
        mean_v, std_v, max_rgb_err = run_const_or_step(val, val, 240, 1.0, flags=3)
        const_max_err[f'{val:g}'] = round(max_rgb_err * 255.0, 6)
        assert max_rgb_err == 0.0, f'RoundHalf exact-fp16 RGB mismatch at {val}: max_rgb_err={max_rgb_err}'
    for val in (0.30, 0.80):
        mean_v, std_v, _ = run_const_or_step(val, val, 240, 1.0, flags=3)
        const_max_err[f'fp32_{val:g}'] = round(abs(mean_v - val) * 255.0, 4)
        assert abs(mean_v - val) * 255.0 < 0.05, f'RoundHalf unbiased mean drift at {val}: {mean_v}'

    # 2) Unbiased RGBA16F step convergence at 60 & 240 FPS (flags=3) + RoundHalf-only (flags=2 at 60 FPS)
    steps_out = {}
    for label, fps, flg in (('60fps', 60, 3), ('240fps', 240, 3), ('60fps_round_only', 60, 2)):
        u75, std75, _ = run_const_or_step(0.75, 0.80, fps, 8.0, flags=flg)
        d80, _, _ = run_const_or_step(0.80, 0.75, fps, 8.0, flags=flg)
        u20, _, _ = run_const_or_step(0.20, 0.25, fps, 8.0, flags=flg)
        eu75 = (u75 - 0.80) * 255.0
        ed80 = (d80 - 0.75) * 255.0
        eu20 = (u20 - 0.25) * 255.0
        steps_out[label] = dict(up_75_80=round(eu75, 3), dn_80_75=round(ed80, 3),
                                up_20_25=round(eu20, 3), std_255=round(std75 * 255.0, 3))
        assert abs(eu75) < 0.25 and abs(ed80) < 0.25 and abs(eu20) < 0.25, (
            f'M4 step convergence failed at {label}: {steps_out[label]}')

    # 3) Real GPU-executed moving fast-turn retention invariance across 30/60/120/240 FPS (flags=3)
    stripe_p = gl.program(vsh_src, '''#version 330 core
uniform int seedPhase;
out vec4 outColor;
void main() {
    gl_FragDepth = 0.99991;
    if (seedPhase == 1) { outColor = vec4(0.20, 0.20, 0.20, 0.6308593750); return; }
    float c = (int(gl_FragCoord.y) % 3 == 0) ? 0.20 : 0.80;
    outColor = vec4(c, c, c, 0.6308593750);
}''')
    gpu_fast_turn = {}
    expected_100ms = (0.92 * 0.85) ** 6  # 0.22866
    for fps in (30, 60, 120, 240):
        clear_depth(t['before_fb'])
        k = 60.0 / fps
        n_frames = fps // 10  # exactly 100 ms
        disp_px = 600.0 / fps
        cur = 0
        gl.draw(stripe_p, t['primary_fb'], (w, h), depth_test=False, depth_mask=True, seedPhase=1)
        gl.draw(resolve_prog, t['hist'][1][0], (w, h),
                inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                            beforeDepth=t['before_depth_tex'], history=t['hist'][0][1][0]),
                invProjection=mat4_identity(), invView=mat4_identity(), prevViewProjection=mat4_identity(),
                cameraDelta=(0.0, 0.0, 0.0), projectionA=proj[10], projectionB=proj[14],
                blockScale=935.0, startPixels=19.5, fullPixels=9.75,
                feedback=0.92, stillFeedback=0.99,
                stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                stillness=0.0, clipWidth=4.0, historyValid=0,
                timeScaleK=k, motionRateScale=1.0 / k, adaptiveFlags=3, frameSeed=0)
        cur = 1
        for f in range(1, n_frames + 1):
            sign = 1.0 if (f % 2 == 1) else -1.0
            prev_vp = mat4_translate(sign * 2.0 * disp_px / w, 0.0, 0.0)
            gl.draw(stripe_p, t['primary_fb'], (w, h), depth_test=False, depth_mask=True, seedPhase=0)
            nxt = cur ^ 1
            gl.draw(resolve_prog, t['hist'][nxt][0], (w, h),
                    inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                                beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                    invProjection=mat4_identity(), invView=mat4_identity(), prevViewProjection=prev_vp,
                    cameraDelta=(0.0, 0.0, 0.0), projectionA=proj[10], projectionB=proj[14],
                    blockScale=935.0, startPixels=19.5, fullPixels=9.75,
                    feedback=0.92, stillFeedback=0.99,
                    stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                    fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                    stillness=0.0, clipWidth=4.0, historyValid=1,
                    timeScaleK=k, motionRateScale=1.0 / k, adaptiveFlags=3, frameSeed=f)
            cur = nxt
        out = gl.read_rgba(t['hist'][cur][0], w, h)
        vals = [out[(y * w + x) * 4] for y in range(22, h - 22) if y % 3 == 1 for x in range(22, w - 22)]
        mean_val = statistics.mean(vals)
        retention = (0.80 - mean_val) / 0.60
        gpu_fast_turn[f'{fps}fps'] = round(retention, 4)
        assert abs(retention - expected_100ms) < 0.015, (
            f'GPU fast-turn 100ms retention mismatch at {fps} FPS: got {retention:.4f}, expected {expected_100ms:.4f}')

    # 4) Real GPU-executed partial-Reach spatial ramp invariance at 240 FPS (ramp = 0.25 -> spatial = 0.5)
    vz_partial = bscale / 3.5
    ndc_z = -proj[10] + proj[14] / vz_partial
    fd_partial = 0.5 * ndc_z + 0.5
    clear_depth(t['before_fb'])
    gl.draw(fill_p, t['primary_fb'], (w, h), depth_test=False, depth_mask=True, fillColor=(0.20, 0.20, 0.20), fragDepth=fd_partial)
    gl.draw(resolve_prog, t['hist'][1][0], (w, h),
            inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                        beforeDepth=t['before_depth_tex'], history=t['hist'][0][1][0]),
            invProjection=inv_proj, invView=view, prevViewProjection=proj, cameraDelta=(0., 0., 0.),
            projectionA=proj[10], projectionB=proj[14], blockScale=bscale, startPixels=4.0, fullPixels=2.0,
            feedback=0.92, stillFeedback=0.99, stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
            fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE, stillness=1.0, clipWidth=DEFAULT_CLIP,
            historyValid=0, timeScaleK=0.25, motionRateScale=4.0, adaptiveFlags=3, frameSeed=0)
    gl.draw(fill_p, t['primary_fb'], (w, h), depth_test=False, depth_mask=True, fillColor=(0.80, 0.80, 0.80), fragDepth=fd_partial)
    gl.draw(resolve_prog, t['hist'][0][0], (w, h),
            inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                        beforeDepth=t['before_depth_tex'], history=t['hist'][1][1][0]),
            invProjection=inv_proj, invView=view, prevViewProjection=proj, cameraDelta=(0., 0., 0.),
            projectionA=proj[10], projectionB=proj[14], blockScale=bscale, startPixels=4.0, fullPixels=2.0,
            feedback=0.92, stillFeedback=0.99, stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
            fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE, stillness=1.0, clipWidth=DEFAULT_CLIP,
            historyValid=1, timeScaleK=0.25, motionRateScale=4.0, adaptiveFlags=3, frameSeed=1)
    out_p = gl.read_rgba(t['hist'][0][0], w, h)
    mean_p = statistics.mean(out_p[(y * w + x) * 4] for y in range(8, h - 8) for x in range(8, w - 8))
    measured_share = (0.80 - mean_p) / 0.60
    expected_share = 0.5 * (0.99 ** 0.25)
    assert abs(measured_share - expected_share) < 0.005, (
        f'Partial-reach spatial ramp inside exp2 bug! got share={measured_share:.4f}, expected {expected_share:.4f}')

    # 5) Direct pinned-baseline bit-exact GPU parity over 48 simultaneous translation+rotation
    #    frames: current/trial vs 06a236c, adaptive-rigid-120 (flags=7) vs 4ceebe8, and
    #    adaptive-motion-120 (flags=15) vs e6bbe63. Missing git references fail non-silently.
    def load_pinned_shader(commit_hash, expected_sha16, label):
        try:
            fsh = subprocess.check_output(
                ['git', 'show', f'{commit_hash}:VintageHorizons/assets/dodenslandscapes/shaders/lodtaaresolve.fsh'],
                cwd=REPO_ROOT, text=True)
        except Exception as exc:
            raise RuntimeError(f'Required pinned parity shader {label} ({commit_hash}) unavailable: {exc}') from exc
        actual_sha16 = hashlib.sha256(fsh.encode('ascii')).hexdigest()[:16]
        assert actual_sha16 == expected_sha16, (
            f'Pinned {label} shader {commit_hash} hash mismatch: {actual_sha16} != {expected_sha16}')
        return gl.program(vsh_src, fsh), actual_sha16

    head_prog, actual_sha16 = load_pinned_shader(LEGACY_BASELINE_COMMIT, LEGACY_RESOLVE_SHA16, 'legacy')
    rigid_prog, rigid_sha16 = load_pinned_shader(RIGID_BASELINE_COMMIT, RIGID_RESOLVE_SHA16, 'rigid120_dev27')
    motion_prog, motion_sha16 = load_pinned_shader(MOTION_BASELINE_COMMIT, MOTION_RESOLVE_SHA16, 'motion120_dev28')

    pw, ph = 96, 72
    tp = gl.make_primary_targets(pw, ph)
    hist_head = [gl.make_fbo_color(pw, ph, 1, GL_RGBA16F, GL_LINEAR) for _ in range(2)]
    hist_new = [gl.make_fbo_color(pw, ph, 1, GL_RGBA16F, GL_LINEAR) for _ in range(2)]
    p_proj = mat4_perspective(60.0, pw / float(ph), 0.1, 8192.0)
    p_inv_proj = mat4_inv(p_proj)
    p_bscale = block_scale(ph, p_proj[5])
    mode_results = {}

    def run_pinned_mode(mode_label, ref_prog, fb_val, m4_extra_old, m4_extra_new, commit_tag, nudge_val=0.5):
        prev_vp = None
        prev_cam = (0.0, 0.0, 0.0)
        yaw = 0.0
        cur = 0
        diff_frames = 0
        max_bit_diff = 0.0
        for f in range(48):
            if f < 24:
                yaw += 0.0025
            # Simultaneous forward + sideways translation and yaw rotation
            step_t = min(f, 24)
            cam = (0.25 * step_t, 0.0, -0.35 * step_t)
            cdelta = (cam[0] - prev_cam[0], cam[1] - prev_cam[1], cam[2] - prev_cam[2])
            vw = mat4_view_yaw_pitch(yaw, 0.0)
            ivw = mat4_inv(vw)
            vp = mat4_mul(p_proj, vw)
            stillness_v = stillness_value(max(0, f - 23))
            jx, jy = jitter_pixels(f)
            common = dict(
                invProjection=p_inv_proj, invView=ivw, viewProjection=vp,
                camPos=cam, resolution=(float(pw), float(ph)),
                blockScale=p_bscale, startPixels=12.2, fullPixels=6.1,
                projectionA=p_proj[10], projectionB=p_proj[14],
                refSamples=16, lightScale=1.0, pillarX=-2000.0,
                saturatedVanilla=0, lineWidth=4.6, ridgeSlope=0.08, leafSeed=42, nearRampBias=0.0,
            )
            gl.draw(scene_prog, tp['primary_fb'], (pw, ph), depth_test=False, depth_mask=True,
                    jitterPx=(0.0, 0.0), passMode=0, **common)
            gl.blit_depth(tp['primary_fb'], tp['before_fb'], pw, ph)
            gl.draw(scene_prog, tp['primary_fb'], (pw, ph), depth_test=True, depth_mask=True,
                    jitterPx=(jx * nudge_val, jy * nudge_val), passMode=1, **common)
            nxt = cur ^ 1
            base_u = dict(
                invProjection=p_inv_proj, invView=ivw, prevViewProjection=prev_vp if prev_vp else vp,
                cameraDelta=cdelta, projectionA=p_proj[10], projectionB=p_proj[14],
                blockScale=p_bscale, startPixels=12.2, fullPixels=6.1,
                feedback=fb_val, stillFeedback=DEFAULT_STILL_FEEDBACK,
                stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                stillness=float(stillness_v), clipWidth=DEFAULT_CLIP, historyValid=1 if f > 0 else 0,
            )
            extra_o = {k: (f if v == '__FRAME__' else v) for k, v in m4_extra_old.items()}
            extra_n = {k: (f if v == '__FRAME__' else v) for k, v in m4_extra_new.items()}
            gl.draw(ref_prog, hist_head[nxt][0], (pw, ph),
                    inputs=dict(sceneColor=tp['color_tex'], sceneDepth=tp['depth_tex'],
                                beforeDepth=tp['before_depth_tex'], history=hist_head[cur][1][0]),
                    **base_u, **extra_o)
            gl.draw(resolve_prog, hist_new[nxt][0], (pw, ph),
                    inputs=dict(sceneColor=tp['color_tex'], sceneDepth=tp['depth_tex'],
                                beforeDepth=tp['before_depth_tex'], history=hist_new[cur][1][0]),
                    **base_u, **extra_n)
            a = gl.read_rgba(hist_head[nxt][0], pw, ph)
            b = gl.read_rgba(hist_new[nxt][0], pw, ph)
            f_max = max(abs(x - y) for x, y in zip(a, b))
            if f_max > 0.0:
                diff_frames += 1
                max_bit_diff = max(max_bit_diff, f_max)
            prev_vp = vp
            prev_cam = cam
            cur = nxt
        assert diff_frames == 0 and max_bit_diff == 0.0, (
            f'{mode_label} diverged from {commit_tag}: '
            f'{diff_frames}/48 frames differed, max_diff={max_bit_diff}')
        mode_results[mode_label] = dict(frames=48, diff_frames=diff_frames, max_abs_diff=max_bit_diff)

    run_pinned_mode('current_0.97', head_prog, DEFAULT_FEEDBACK, {}, LEGACY_M4_UNIFORMS, LEGACY_BASELINE_COMMIT)
    run_pinned_mode('trial_0.92', head_prog, 0.92, {}, LEGACY_M4_UNIFORMS, LEGACY_BASELINE_COMMIT)
    u_rigid = dict(timeScaleK=120.0 / 425.0, motionRateScale=425.0 / 120.0, adaptiveFlags=7, frameSeed='__FRAME__')
    run_pinned_mode('rigid120_dev27', rigid_prog, 0.92, u_rigid, u_rigid, RIGID_BASELINE_COMMIT)
    u_motion = dict(timeScaleK=120.0 / 425.0, motionRateScale=425.0 / 120.0, adaptiveFlags=15, frameSeed='__FRAME__')
    run_pinned_mode('motion120_dev28', motion_prog, 0.92, u_motion, u_motion, MOTION_BASELINE_COMMIT, nudge_val=1.0)
    assert set(mode_results.keys()) == {'current_0.97', 'trial_0.92', 'rigid120_dev27', 'motion120_dev28'}

    head_parity = dict(
        status='pass',
        baseline_commit=LEGACY_BASELINE_COMMIT,
        baseline_sha16=actual_sha16,
        rigid_commit=RIGID_BASELINE_COMMIT,
        rigid_sha16=rigid_sha16,
        motion_commit=MOTION_BASELINE_COMMIT,
        motion_sha16=motion_sha16,
        modes=mode_results,
    )

    return dict(
        status='pass',
        const_max_err_255=const_max_err,
        steps=steps_out,
        gpu_fast_turn_100ms=gpu_fast_turn,
        partial_ramp_240fps_share=dict(measured=round(measured_share, 4), expected=round(expected_share, 4)),
        head_legacy_bit_parity=head_parity,
    )


# ---- Suite 8: Real 3D Triangle Snow-Staircase Moving Moire Fixture ----------------------------

class AdaptiveSchedule:
    """Exact Python mirror of C# LodTaaAdaptiveState (LodScreenScale.cs), with optional
    anisotropic moving nudge (move_nudge_x, move_nudge_y) for offline Moire experiments."""

    def __init__(self, mode='adaptive-round', move_sharpen=0.50, still_sharpen=0.25,
                 move_nudge_x=0.50, move_nudge_y=0.50, still_nudge=1.00,
                 move_blend=0.92, still_blend=0.99, clip=2.25,
                 adaptive_flags=None, ref_fps=60.0):
        self.mode = mode
        self.uses_adaptive = mode not in ('current', 'trial')
        if mode == 'current':
            self.move_sharpen = DEFAULT_SHARPEN
            self.still_sharpen = DEFAULT_SHARPEN
            self.move_nudge_x = DEFAULT_NUDGE
            self.move_nudge_y = DEFAULT_NUDGE
            self.still_nudge = DEFAULT_NUDGE
            self.move_blend = DEFAULT_FEEDBACK
            self.still_blend = DEFAULT_STILL_FEEDBACK
            self.clip = DEFAULT_CLIP
            self.flags = 0
            self.ref_fps = 60.0
        elif mode == 'trial':
            self.move_sharpen = 0.50
            self.still_sharpen = 0.50
            self.move_nudge_x = DEFAULT_NUDGE
            self.move_nudge_y = DEFAULT_NUDGE
            self.still_nudge = DEFAULT_NUDGE
            self.move_blend = 0.92
            self.still_blend = DEFAULT_STILL_FEEDBACK
            self.clip = DEFAULT_CLIP
            self.flags = 0
            self.ref_fps = 60.0
        elif mode == 'promoted-m6':
            self.move_sharpen = 0.70
            self.still_sharpen = 0.35
            self.move_nudge_x = 0.50
            self.move_nudge_y = 0.50
            self.still_nudge = 1.00
            self.move_blend = 0.92
            self.still_blend = 0.99
            self.clip = 2.25
            self.flags = 31 if adaptive_flags is None else adaptive_flags
            self.ref_fps = 120.0
        else:
            self.move_sharpen = move_sharpen
            self.still_sharpen = still_sharpen
            self.move_nudge_x = move_nudge_x
            self.move_nudge_y = move_nudge_y
            self.still_nudge = still_nudge
            self.move_blend = move_blend
            self.still_blend = still_blend
            self.clip = clip
            if adaptive_flags is not None:
                self.flags = adaptive_flags
            elif mode == 'adaptive':
                self.flags = 0
            elif mode == 'adaptive-round':
                self.flags = 2
            elif mode == 'adaptive-m4':
                self.flags = 3
            elif mode == 'adaptive-m4-120':
                self.flags = 3
            elif mode == 'adaptive-rigid':
                self.flags = 6
            elif mode == 'adaptive-rigid-120':
                self.flags = 7
            elif mode == 'adaptive-motion-120':
                self.flags = 15
            elif mode == 'adaptive-probe-120':
                self.flags = 31
            else:
                self.flags = 2
            self.ref_fps = 120.0 if mode in (
                'adaptive-m4-120', 'adaptive-rigid-120', 'adaptive-motion-120', 'adaptive-probe-120') else ref_fps
        self.uses_motion_nudge = mode in ('adaptive-motion-120', 'adaptive-probe-120', 'promoted-m6')
        self.reset()

    def reset(self):
        self.still_frames = 0
        self.still_elapsed = 0.0
        self.valid_still_samples = 0
        self.cur_sharpen = self.move_sharpen
        self.sh_start = self.move_sharpen
        self.sh_target = self.move_sharpen
        self.sh_elapsed = 0.0
        self.sh_dur = 0.0
        init_nx = self.still_nudge if self.uses_motion_nudge else self.move_nudge_x
        init_ny = self.still_nudge if self.uses_motion_nudge else self.move_nudge_y
        self.narrow_x = False
        self.narrow_y = False
        self.cur_nx = init_nx
        self.nx_start = init_nx
        self.nx_target = init_nx
        self.nx_elapsed = 0.0
        self.nx_dur = 0.0
        self.cur_ny = init_ny
        self.ny_start = init_ny
        self.ny_target = init_ny
        self.ny_elapsed = 0.0
        self.ny_dur = 0.0
        self.smooth_yaw_px_s = 0.0
        self.smooth_pitch_px_s = 0.0

    def snapshot(self):
        stillness = clamp(self.still_elapsed / (STILL_EASE_FRAMES / 60.0), 0.0, 1.0) if self.uses_adaptive else stillness_value(self.still_frames)
        return dict(
            sharpen=self.cur_sharpen,
            nudge_x=self.cur_nx,
            nudge_y=self.cur_ny,
            blend=self.move_blend,
            still_blend=self.still_blend,
            clip=self.clip,
            stillness=stillness,
            flags=self.flags,
            ref_fps=self.ref_fps,
        )

    def step(self, history_usable: bool, camera_still: bool, dt_sec: float,
             yaw_px_s: float = 0.0, pitch_px_s: float = 0.0):
        if not self.uses_adaptive:
            self.still_frames = min(STILL_EASE_FRAMES, self.still_frames + 1) if (history_usable and camera_still) else 0
            return
        if not history_usable:
            self.reset()
            return
        dt = min(max(dt_sec, 1e-6), 0.250)
        if camera_still:
            self.still_elapsed += dt
            self.valid_still_samples += 1
        else:
            self.still_elapsed = 0.0
            self.valid_still_samples = 0
        confirmed = (self.still_elapsed >= 0.050) and (self.valid_still_samples >= 2)
        want_sh = self.still_sharpen if confirmed else self.move_sharpen
        if abs(want_sh - self.sh_target) > 1e-6:
            self.sh_start = self.cur_sharpen
            self.sh_target = want_sh
            self.sh_elapsed = 0.0
            self.sh_dur = 0.200 if confirmed else 0.050
        else:
            self.sh_elapsed += dt
        if self.sh_dur > 0.0:
            self.cur_sharpen = self.sh_start + (self.sh_target - self.sh_start) * clamp(self.sh_elapsed / self.sh_dur, 0.0, 1.0)
        else:
            self.cur_sharpen = self.sh_target

        if self.uses_motion_nudge:
            alpha = 1.0 - math.exp(-dt / 0.020)
            self.smooth_yaw_px_s += (max(0.0, yaw_px_s) - self.smooth_yaw_px_s) * alpha
            self.smooth_pitch_px_s += (max(0.0, pitch_px_s) - self.smooth_pitch_px_s) * alpha
            for axis, spd in (('x', self.smooth_yaw_px_s), ('y', self.smooth_pitch_px_s)):
                cur_attr = f'cur_n{axis}'
                st_attr = f'n{axis}_start'
                tg_attr = f'n{axis}_target'
                el_attr = f'n{axis}_elapsed'
                du_attr = f'n{axis}_dur'
                nr_attr = f'narrow_{axis}'
                cur_tg = getattr(self, tg_attr)
                narrow = getattr(self, nr_attr)
                if not narrow and spd >= 12.0:
                    narrow = True
                elif narrow and spd <= 8.0:
                    narrow = False
                setattr(self, nr_attr, narrow)
                want_n = self.move_nudge_x if narrow else self.still_nudge
                if abs(want_n - cur_tg) > 1e-6:
                    setattr(self, st_attr, getattr(self, cur_attr))
                    setattr(self, tg_attr, want_n)
                    setattr(self, el_attr, 0.0)
                    setattr(self, du_attr, 0.035 if want_n < cur_tg else 0.075)
                else:
                    setattr(self, el_attr, getattr(self, el_attr) + dt)
                dur = getattr(self, du_attr)
                if dur > 0.0:
                    t_r = clamp(getattr(self, el_attr) / dur, 0.0, 1.0)
                    setattr(self, cur_attr, getattr(self, st_attr) + (getattr(self, tg_attr) - getattr(self, st_attr)) * t_r)
                else:
                    setattr(self, cur_attr, getattr(self, tg_attr))
            return

        for axis, move_val in (('x', self.move_nudge_x), ('y', self.move_nudge_y)):
            want_n = self.still_nudge if confirmed else move_val
            cur_attr = f'cur_n{axis}'
            st_attr = f'n{axis}_start'
            tg_attr = f'n{axis}_target'
            el_attr = f'n{axis}_elapsed'
            du_attr = f'n{axis}_dur'
            if abs(want_n - getattr(self, tg_attr)) > 1e-6:
                setattr(self, st_attr, getattr(self, cur_attr))
                setattr(self, tg_attr, want_n)
                setattr(self, el_attr, 0.0)
                setattr(self, du_attr, 0.200 if confirmed else 0.0)
            else:
                setattr(self, el_attr, getattr(self, el_attr) + dt)
            dur = getattr(self, du_attr)
            if dur > 0.0:
                t_r = clamp(getattr(self, el_attr) / dur, 0.0, 1.0)
                setattr(self, cur_attr, getattr(self, st_attr) + (getattr(self, tg_attr) - getattr(self, st_attr)) * t_r)
            else:
                setattr(self, cur_attr, getattr(self, tg_attr))


def _append_quad(verts, p0, p1, p2, p3, color, region):
    """Append CCW quad (p0, p1, p2, p3) as two triangles (7 floats per vertex)."""
    r, g, b = color
    for p in (p0, p1, p2, p0, p2, p3):
        verts.extend((p[0], p[1], p[2], r, g, b, region))


def build_staircase_scene(w=256, h=192, run=1.0, rise=1.0, elev_deg=10.0,
                          target_period_px=1.10, top_color=(0.86, 0.87, 0.89),
                          wall_color=(0.13, 0.135, 0.145), terrain_yaw_deg=0.0,
                          irregular=False, include_pillar=False):
    """Build real 3D triangle meshes for a distant stepped mountain staircase (region 1),
    diagonal skyline crest against sky (region 2), resolved 8-block cliff guard on left (region 3),
    and optional foreground vanilla occluder pillar (separate mesh).
    Camera looks level toward the horizon (pitch0 = 0) across a snowy mountain slope whose
    center lies at elev_deg below eye level and whose ridge crest rises above the horizon."""
    proj = mat4_perspective(60.0, w / float(h), 0.1, 8192.0)
    bscale = block_scale(h, proj[5])
    elev = math.radians(elev_deg)
    sin_e, cos_e = math.sin(elev), math.cos(elev)
    step_up = run * sin_e + rise * cos_e
    dist_r = step_up * bscale / target_period_px
    cam_pos0 = (0.0, dist_r * sin_e, 0.0)
    z_center = -dist_r * cos_e
    pitch0 = 0.0

    # Horizontal span at distance dist_r: visible half-width ~ dist_r * tan(30deg) * aspect
    half_w = dist_r * math.tan(math.radians(30.0)) * (w / float(h))
    # Staircase covers right ~74% of screen; resolved cliff guard covers left ~22%
    stair_x0 = -0.44 * half_w
    stair_x1 = 1.35 * half_w
    cliff_x0 = -1.25 * half_w
    cliff_x1 = -0.56 * half_w

    yaw_t = math.radians(terrain_yaw_deg)
    cy, sy = math.cos(yaw_t), math.sin(yaw_t)

    def rot_stair(x, y, z):
        dz = z - z_center
        return (x * cy - dz * sy, y, z_center + x * sy + dz * cy)

    verts = []
    n_strips = 12
    dx_strip = (stair_x1 - stair_x0) / n_strips
    # Center k=0 is at y=0 (elev_deg below camera y=cam_pos0[1]).
    # Horizon (y = cam_pos0[1]) is at k_hor = cam_pos0[1] / rise; place diagonal ridge ~32 steps above horizon.
    k_hor = int(round(cam_pos0[1] / max(rise, 1e-4)))
    k_min = -72
    k_base_max = k_hor + 36
    center_step_verts = None
    tracked_points = []

    for s in range(n_strips):
        sx0 = stair_x0 + s * dx_strip
        sx1 = sx0 + dx_strip
        # Diagonal ridgeline crest rising gently left-to-right above the horizon against sky
        k_top = k_base_max + int(round((s - n_strips * 0.5) * 1.8))
        cur_y = k_min * rise
        cur_z = z_center - k_min * run
        for k in range(k_min, k_top):
            if irregular:
                h_j = ((k * 37 + s * 17) % 5 - 2) * 0.08 * rise
                step_r = max(0.55 * rise, rise + h_j)
            else:
                step_r = rise
            next_y = cur_y + step_r
            next_z = cur_z - run
            reg = 2.0 if k >= k_top - 4 else 1.0
            tc_col = top_color
            wc_col = wall_color
            if irregular and ((k + s) % 7 == 0):
                wc_col = (wall_color[0] * 1.15, wall_color[1] * 1.15, wall_color[2] * 1.15)
            # 1) Vertical riser at z = cur_z, y in [cur_y, next_y], normal +Z
            p0 = rot_stair(sx0, cur_y, cur_z)
            p1 = rot_stair(sx1, cur_y, cur_z)
            p2 = rot_stair(sx1, next_y, cur_z)
            p3 = rot_stair(sx0, next_y, cur_z)
            _append_quad(verts, p0, p1, p2, p3, wc_col, reg)
            # 2) Horizontal tread at y = next_y, z in [cur_z, next_z], normal +Y
            q0 = rot_stair(sx0, next_y, cur_z)
            q1 = rot_stair(sx1, next_y, cur_z)
            q2 = rot_stair(sx1, next_y, next_z)
            q3 = rot_stair(sx0, next_y, next_z)
            _append_quad(verts, q0, q1, q2, q3, tc_col, reg)

            if s == n_strips // 2 and k == 0:
                center_step_verts = dict(
                    riser_bot=rot_stair(0.5 * (sx0 + sx1), cur_y, cur_z),
                    riser_top=rot_stair(0.5 * (sx0 + sx1), next_y, cur_z),
                    tread_back=rot_stair(0.5 * (sx0 + sx1), next_y, next_z),
                )
            # Track 3D points strictly below horizon (visible treads) inside staircase ROI
            if (2 <= s <= n_strips - 3) and (-32 <= k <= k_hor - 6) and (k % 4 == 0):
                tracked_points.append(rot_stair(0.5 * (sx0 + sx1), 0.5 * (cur_y + next_y), cur_z))

            cur_y = next_y
            cur_z = next_z

    # Resolved 8-block cliff guard on left (region 3): thick rock cliff bands + bold snow cap
    cliff_z = z_center + 4.0
    for band in range(-3, 6):
        by0 = band * 16.0 - 8.0
        by1 = by0 + 12.0
        by2 = by0 + 16.0
        _append_quad(verts,
                     (cliff_x0, by0, cliff_z), (cliff_x1, by0, cliff_z),
                     (cliff_x1, by1, cliff_z), (cliff_x0, by1, cliff_z),
                     (0.14, 0.145, 0.16), 3.0)
        _append_quad(verts,
                     (cliff_x0, by1, cliff_z), (cliff_x1, by1, cliff_z),
                     (cliff_x1, by2, cliff_z), (cliff_x0, by2, cliff_z),
                     (0.86, 0.88, 0.91), 3.0)

    # Optional foreground vanilla occluder pillar (drawn in pass 0 BEFORE beforeDepth snapshot)
    pillar_verts = []
    if include_pillar:
        pz = -42.0
        px0, px1 = -3.0, 5.0
        py0, py1 = cam_pos0[1] - 40.0, cam_pos0[1] + 25.0
        _append_quad(pillar_verts,
                     (px0, py0, pz), (px1, py0, pz),
                     (px1, py1, pz), (px0, py1, pz),
                     (0.42, 0.24, 0.18), 4.0)

    # Compute exact projected vertex period at initial pose
    view0 = mat4_view_yaw_pitch(0.0, pitch0)
    vp0 = mat4_mul(proj, view0)

    def project_pt(pt, vp, cam):
        rel = (pt[0] - cam[0], pt[1] - cam[1], pt[2] - cam[2], 1.0)
        c = mat4_vec4(vp, rel)
        if c[3] <= 1e-6:
            return None
        return ((c[0] / c[3] * 0.5 + 0.5) * w, (c[1] / c[3] * 0.5 + 0.5) * h, c[3])

    rb = project_pt(center_step_verts['riser_bot'], vp0, cam_pos0)
    rt = project_pt(center_step_verts['riser_top'], vp0, cam_pos0)
    tb = project_pt(center_step_verts['tread_back'], vp0, cam_pos0)
    measured_riser_px = rt[1] - rb[1]
    measured_tread_px = tb[1] - rt[1]
    measured_period_px = tb[1] - rb[1]

    # Measure actual projected ridge crest Y at center to place skyline_roi accurately
    crest_pt = rot_stair(0.5 * (stair_x0 + stair_x1), k_base_max * rise, z_center - k_base_max * run)
    crest_proj = project_pt(crest_pt, vp0, cam_pos0)
    crest_y = int(round(crest_proj[1])) if crest_proj else int(h * 0.72)

    # Horizon is at h/2 (pitch0 = 0); staircase ROI sits strictly below horizon where treads are visible
    y_horizon = h * 0.5
    roi_y1 = int(y_horizon) - 10
    roi_y0 = max(14, roi_y1 - 72)
    stair_roi = (int(w * 0.34), roi_y0, int(w * 0.90), roi_y1)
    skyline_roi = (int(w * 0.34), max(int(y_horizon) + 4, crest_y - 18),
                   int(w * 0.90), min(h - 6, crest_y + 18))
    cliff_roi = (12, 24, int(w * 0.20), h - 24)

    return dict(
        w=w, h=h, proj=proj, inv_proj=mat4_inv(proj), bscale=bscale,
        cam_pos0=cam_pos0, pitch0=pitch0, elev_deg=elev_deg, dist_r=dist_r,
        verts=verts, pillar_verts=pillar_verts, tracked_points=tracked_points,
        stair_roi=stair_roi, skyline_roi=skyline_roi, cliff_roi=cliff_roi,
        measured=dict(
            period_px=round(measured_period_px, 4),
            tread_px=round(measured_tread_px, 4),
            riser_px=round(measured_riser_px, 4),
            top_coverage_frac=round(measured_tread_px / max(measured_period_px, 1e-6), 4),
            block_pixels=round(bscale / rt[2], 4),
            horizon_y=round(y_horizon, 2),
        ),
    )


def build_moire_trajectory(scene, kind='pitch', speed_px_per_frame=0.25, n_frames=64,
                           fps=60.0, stop_at=None):
    """Generate exact camera trajectory for pure pitch, pure yaw, sideways walk, or pitch+stop."""
    cam0 = scene['cam_pos0']
    pitch0 = scene['pitch0']
    bscale = scene['bscale']
    # Angular rate (rad/frame) that moves screen center by exactly speed_px_per_frame pixels:
    rad_per_px = 1.0 / bscale
    dt = 1.0 / fps
    frames = []
    yaw = 0.0
    pitch = pitch0
    cx, cy, cz = cam0
    for f in range(n_frames):
        moving = (stop_at is None) or (f < stop_at)
        if f > 0 and moving:
            if kind == 'pitch':
                pitch += speed_px_per_frame * rad_per_px
            elif kind == 'yaw':
                yaw += speed_px_per_frame * rad_per_px
            elif kind == 'walk':
                # Sideways translation producing ~speed_px_per_frame at staircase depth AND large parallax on pillar!
                cx += speed_px_per_frame * scene['dist_r'] / bscale
        frames.append(dict(
            frame=f, cam=(cx, cy, cz), yaw=yaw, pitch=pitch,
            dt=dt, still=(not moving),
        ))
    return frames


def _box_blur_2d(grid, w, h, radius):
    """Fast O(W*H) separable 2D box blur via sliding sums (pure Python, exact edge clamping)."""
    if radius <= 0:
        return grid
    span = 2 * radius + 1
    inv = 1.0 / span
    tmp = [0.0] * (w * h)
    for y in range(h):
        row = y * w
        acc = sum(grid[row + max(0, min(w - 1, x))] for x in range(-radius, radius + 1))
        tmp[row] = acc * inv
        for x in range(1, w):
            acc += grid[row + min(w - 1, x + radius)] - grid[row + max(0, x - radius - 1)]
            tmp[row + x] = acc * inv
    out = [0.0] * (w * h)
    for x in range(w):
        acc = sum(tmp[max(0, min(h - 1, y)) * w + x] for y in range(-radius, radius + 1))
        out[x] = acc * inv
        for y in range(1, h):
            acc += tmp[min(h - 1, y + radius) * w + x] - tmp[max(0, y - radius - 1) * w + x]
            out[y * w + x] = acc * inv
    return out


def compute_moire_frame_metrics(w, h, out_rgba, ref_rgba, stair_roi, skyline_roi, cliff_roi):
    """Compute Moire-specific metrics on a single frame:
    - band_rms_255: 2-16 px band-pass spatial Moire residual RMS
    - spectral_peak_255: dominant Hann-windowed vertical DFT residual peak (wavelengths 3-32 px)
    - grain_rms_255: high-frequency pixel grain (residual minus low-pass)
    - signed_bias_255: mean signed luminance error (catches snow erasure or wall whitening)
    - total_rmse_255: raw interior ROI RMSE
    - cliff_grad_pct: resolved cliff vertical gradient contrast (% of reference)
    - skyline_rmse_255: diagonal ridge-against-sky RMSE
    """
    x0, y0, x1, y1 = stair_roi
    rw, rh = x1 - x0, y1 - y0
    err = [0.0] * (rw * rh)
    sq_tot = 0.0
    sum_signed = 0.0
    for j in range(rh):
        yy = (y0 + j) * w
        row = j * rw
        for i in range(rw):
            idx = (yy + x0 + i) * 4
            e = luma(out_rgba[idx], out_rgba[idx + 1], out_rgba[idx + 2]) - luma(
                ref_rgba[idx], ref_rgba[idx + 1], ref_rgba[idx + 2])
            err[row + i] = e
            sq_tot += e * e
            sum_signed += e
    n = rw * rh
    # Band-pass: blur(r=1, 2 passes -> sigma ~ 1.15px) minus blur(r=5, 2 passes -> sigma ~ 4.5px)
    lp_small = _box_blur_2d(_box_blur_2d(err, rw, rh, 1), rw, rh, 1)
    lp_large = _box_blur_2d(_box_blur_2d(err, rw, rh, 5), rw, rh, 5)
    # Exclude 4-px blur boundary when scoring band-pass & grain
    bp_sq = 0.0
    gr_sq = 0.0
    bn = 0
    for j in range(4, rh - 4):
        row = j * rw
        for i in range(4, rw - 4):
            k = row + i
            bp = lp_small[k] - lp_large[k]
            gr = err[k] - lp_small[k]
            bp_sq += bp * bp
            gr_sq += gr * gr
            bn += 1
    band_rms = 255.0 * math.sqrt(bp_sq / max(bn, 1))
    grain_rms = 255.0 * math.sqrt(gr_sq / max(bn, 1))
    total_rmse = 255.0 * math.sqrt(sq_tot / max(n, 1))
    signed_bias = 255.0 * (sum_signed / max(n, 1))

    # Hann-windowed vertical 1D DFT peak over wavelengths 3..32 px (averaged power over every 4th column)
    hann = [0.5 * (1.0 - math.cos(2.0 * math.pi * j / max(rh - 1, 1))) for j in range(rh)]
    hann_norm = sum(v * v for v in hann) * rh
    k_lo = max(2, int(math.floor(rh / 32.0)))
    k_hi = min(rh // 3, int(math.ceil(rh / 3.0)))
    cols = list(range(4, rw - 4, 4))
    best_pow = 0.0
    for freq_k in range(k_lo, k_hi + 1):
        w_ang = 2.0 * math.pi * freq_k / rh
        cs = [math.cos(w_ang * j) * hann[j] for j in range(rh)]
        sn = [math.sin(w_ang * j) * hann[j] for j in range(rh)]
        p_sum = 0.0
        for ci in cols:
            re = im = 0.0
            for j in range(rh):
                v = err[j * rw + ci]
                re += v * cs[j]
                im += v * sn[j]
            p_sum += (re * re + im * im)
        mean_pow = (p_sum / max(len(cols), 1)) * 2.0 / max(hann_norm, 1e-9)
        if mean_pow > best_pow:
            best_pow = mean_pow
    spectral_peak = 255.0 * math.sqrt(best_pow)

    # Resolved cliff contrast guard
    cx0, cy0, cx1, cy1 = cliff_roi
    g_out = g_ref = 0.0
    for y in range(cy0 + 1, cy1 - 1):
        for x in range(cx0, cx1):
            i0 = (y * w + x) * 4
            i1 = ((y + 1) * w + x) * 4
            g_out += abs(luma(out_rgba[i1], out_rgba[i1 + 1], out_rgba[i1 + 2])
                         - luma(out_rgba[i0], out_rgba[i0 + 1], out_rgba[i0 + 2]))
            g_ref += abs(luma(ref_rgba[i1], ref_rgba[i1 + 1], ref_rgba[i1 + 2])
                         - luma(ref_rgba[i0], ref_rgba[i0 + 1], ref_rgba[i0 + 2]))
    cliff_grad_pct = 100.0 * g_out / max(g_ref, 1e-9)

    # Diagonal skyline guard
    sx0, sy0, sx1, sy1 = skyline_roi
    sky_sq = 0.0
    sky_n = 0
    for y in range(sy0, sy1):
        for x in range(sx0, sx1):
            idx = (y * w + x) * 4
            d = luma(out_rgba[idx], out_rgba[idx + 1], out_rgba[idx + 2]) - luma(
                ref_rgba[idx], ref_rgba[idx + 1], ref_rgba[idx + 2])
            sky_sq += d * d
            sky_n += 1
    skyline_rmse = 255.0 * math.sqrt(sky_sq / max(sky_n, 1))

    return dict(
        band_rms=band_rms,
        spectral_peak=spectral_peak,
        grain_rms=grain_rms,
        signed_bias=signed_bias,
        total_rmse=total_rmse,
        cliff_grad_pct=cliff_grad_pct,
        skyline_rmse=skyline_rmse,
    ), [lp_small[k] - lp_large[k] for k in range(rw * rh)], err


def _sample_grid_bilinear(grid, rw, rh, fx, fy):
    x = fx - 0.5
    y = fy - 0.5
    x0 = int(math.floor(x))
    y0 = int(math.floor(y))
    tx = x - x0
    ty = y - y0
    if x0 < 0 or y0 < 0 or x0 + 1 >= rw or y0 + 1 >= rh:
        return None
    a = grid[y0 * rw + x0] * (1.0 - tx) + grid[y0 * rw + x0 + 1] * tx
    b = grid[(y0 + 1) * rw + x0] * (1.0 - tx) + grid[(y0 + 1) * rw + x0 + 1] * tx
    return a * (1.0 - ty) + b * ty


def render_3d_references(gl: TaaGL, mesh_prog, sky_prog, add_prog, scene, vao, vcount,
                         pillar_vao, pillar_vcount, frames, score_indices, ref_samples=16):
    """Render exact N x N R2 GPU-rasterized supersampled references for the scored frames."""
    w, h = scene['w'], scene['h']
    sample_t = gl.make_primary_targets(w, h, color_fmt=GL_RGBA32F)
    accum_fb, accum_texs = gl.make_fbo_color(w, h, 1, internal_format=GL_RGBA32F, filt=GL_NEAREST)
    total_s = ref_samples * ref_samples
    inv_n = 1.0 / float(total_s)
    # Precompute 2D Fibonacci-lattice subpixel offsets in [-0.5, +0.5):
    # exact 1/N^2 stratified Y coverage for thin horizontal treads + golden-ratio X for diagonals.
    offsets = [((((s + 0.5) * 0.6180339887498949) % 1.0) - 0.5,
                ((s + 0.5) / float(total_s)) - 0.5) for s in range(total_s)]
    refs = {}
    for f_idx in sorted(set(score_indices)):
        fs = frames[f_idx]
        view = mat4_view_yaw_pitch(fs['yaw'], fs['pitch'])
        inv_view = mat4_inv(view)
        vp = mat4_mul(scene['proj'], view)
        gl.clear_fb(accum_fb, w, h, color=(0.0, 0.0, 0.0, 0.0), clear_color=True, clear_depth=False)
        for ox, oy in offsets:
            gl.clear_fb(sample_t['primary_fb'], w, h, clear_color=False, clear_depth=True, depth=1.0)
            gl.draw(sky_prog, sample_t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                    invProjection=scene['inv_proj'], invView=inv_view,
                    resolution=(float(w), float(h)), subpixelPx=(ox, oy))
            ndc_off = (-2.0 * ox / w, -2.0 * oy / h)
            if pillar_vao is not None and pillar_vcount > 0:
                gl.draw_mesh(mesh_prog, sample_t['primary_fb'], (w, h), pillar_vao, pillar_vcount,
                             depth_test=True, depth_mask=True, cull_back=False,
                             viewProjection=vp, camPos=fs['cam'],
                             vhTaaBlockScale=0.0, vhTaaStartPixels=2.5, vhTaaFullPixels=1.25,
                             vhTaaJitterX=0.0, vhTaaJitterY=0.0, refSubpixelNdc=ndc_off,
                             outAlpha=ALPHA_SENTINEL_VANILLA)
            gl.draw_mesh(mesh_prog, sample_t['primary_fb'], (w, h), vao, vcount,
                         depth_test=True, depth_mask=True, cull_back=True,
                         viewProjection=vp, camPos=fs['cam'],
                         vhTaaBlockScale=0.0, vhTaaStartPixels=2.5, vhTaaFullPixels=1.25,
                         vhTaaJitterX=0.0, vhTaaJitterY=0.0, refSubpixelNdc=ndc_off,
                         outAlpha=ALPHA_SENTINEL_TERRAIN)
            gl.draw_additive(add_prog, accum_fb, (w, h),
                             inputs=dict(src=sample_t['color_tex']), weight=inv_n)
        refs[f_idx] = gl.read_rgba(accum_fb, w, h)
    return refs


def run_moire_trial(gl: TaaGL, resolve_prog, composite_prog, mesh_prog, sky_prog,
                    scene, vao, vcount, pillar_vao, pillar_vcount, frames, refs,
                    schedule: AdaptiveSchedule, score_indices, phase=0,
                    jitter_seq=None, reach=DEFAULT_REACH, extra_resolve_uniforms=None,
                    measure_raw=False, out_crop_path=None):
    """Run one production-parity 3D triangle trial and score history & display Moire metrics."""
    w, h = scene['w'], scene['h']
    t = gl.make_primary_targets(w, h, color_fmt=GL_RGBA16F, depth_fmt=GL_DEPTH_COMPONENT24)
    schedule.reset()
    cur = 0
    prev_vp = None
    prev_cam = None
    prev_view = None
    frame_seed = 0
    jitter_frame = phase
    score_set = set(score_indices)
    hist_metrics = []
    disp_metrics = []
    raw_metrics = []
    # Exact 3D world-locked point residual tracks for fractional motion-aligned ripple
    tracked = scene['tracked_points']
    hist_band_tracks = [[] for _ in tracked]
    disp_band_tracks = [[] for _ in tracked]
    hist_raw_tracks = [[] for _ in tracked]
    disp_raw_tracks = [[] for _ in tracked]
    # Exposure-age tracking for foreground vanilla occluder reveal guard
    was_vanilla = [False] * (w * h)
    reveal_age = [-1] * (w * h)
    reveal_age_sq = {1: [0.0, 0], 2: [0.0, 0], 4: [0.0, 0], 8: [0.0, 0]}

    x0, y0, x1, y1 = scene['stair_roi']
    extra_u = extra_resolve_uniforms or {}
    saved_disp = None

    for f_idx, fs in enumerate(frames):
        view = mat4_view_yaw_pitch(fs['yaw'], fs['pitch'])
        inv_view = mat4_inv(view)
        vp = mat4_mul(scene['proj'], view)

        # Production order (LodTerrainRenderer.Taa.cs:505-521): step adaptive state BEFORE
        # snapshotting effective dials so cached draws, resolve and composite share the exact same frame state.
        history_usable = (f_idx > 0)
        if prev_cam is not None:
            cam_delta = (fs['cam'][0] - prev_cam[0], fs['cam'][1] - prev_cam[1], fs['cam'][2] - prev_cam[2])
            cam_still = fs['still'] and camera_unchanged(fs['cam'], prev_cam, view, prev_view)
            f_prev = (-prev_view[2], -prev_view[6], -prev_view[10])
            dt_turn = max(fs['dt'], 1e-6)
            yaw_px_s = scene['bscale'] * abs(f_prev[0] * view[0] + f_prev[1] * view[4] + f_prev[2] * view[8]) / dt_turn
            pitch_px_s = scene['bscale'] * abs(f_prev[0] * view[1] + f_prev[1] * view[5] + f_prev[2] * view[9]) / dt_turn
        else:
            cam_delta = (0.0, 0.0, 0.0)
            cam_still = False
            yaw_px_s = pitch_px_s = 0.0

        schedule.step(history_usable, cam_still, fs['dt'], yaw_px_s, pitch_px_s)
        snap = schedule.snapshot()
        if jitter_seq is not None:
            jx, jy = jitter_seq[jitter_frame % len(jitter_seq)]
        else:
            jx, jy = jitter_pixels(jitter_frame)
        jit_x_ndc = 2.0 * jx * snap['nudge_x'] / w
        jit_y_ndc = 2.0 * jy * snap['nudge_y'] / h

        # Pass 0: sky + foreground vanilla pillar (unjittered)
        gl.clear_fb(t['primary_fb'], w, h, clear_color=False, clear_depth=True, depth=1.0)
        gl.draw(sky_prog, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                invProjection=scene['inv_proj'], invView=inv_view,
                resolution=(float(w), float(h)), subpixelPx=(0.0, 0.0))
        if pillar_vao is not None and pillar_vcount > 0:
            gl.draw_mesh(mesh_prog, t['primary_fb'], (w, h), pillar_vao, pillar_vcount,
                         depth_test=True, depth_mask=True, cull_back=False,
                         viewProjection=vp, camPos=fs['cam'],
                         vhTaaBlockScale=0.0, vhTaaStartPixels=reach * 0.75, vhTaaFullPixels=reach * 0.5,
                         vhTaaJitterX=0.0, vhTaaJitterY=0.0, refSubpixelNdc=(0.0, 0.0),
                         outAlpha=ALPHA_SENTINEL_VANILLA)
        gl.blit_depth(t['primary_fb'], t['before_fb'], w, h)

        # Pass 1: real 3D cached terrain mesh with exact per-vertex jitter
        gl.draw_mesh(mesh_prog, t['primary_fb'], (w, h), vao, vcount,
                     depth_test=True, depth_mask=True, cull_back=True,
                     viewProjection=vp, camPos=fs['cam'],
                     vhTaaBlockScale=scene['bscale'],
                     vhTaaStartPixels=reach * 0.75, vhTaaFullPixels=reach * 0.5,
                     vhTaaJitterX=jit_x_ndc, vhTaaJitterY=jit_y_ndc, refSubpixelNdc=(0.0, 0.0),
                     outAlpha=ALPHA_SENTINEL_TERRAIN)

        raw_rgba = gl.read_rgba(t['primary_fb'], w, h) if (measure_raw and f_idx in score_set) else None

        k_val = clamp(fs['dt'] * snap['ref_fps'], 0.05, 30.0) if (snap['flags'] & 1) else 1.0
        rate_scale = 1.0 / k_val

        nxt = cur ^ 1
        gl.draw(resolve_prog, t['hist'][nxt][0], (w, h),
                inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                            beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                invProjection=scene['inv_proj'], invView=inv_view,
                prevViewProjection=prev_vp if prev_vp is not None else vp,
                cameraDelta=cam_delta, projectionA=scene['proj'][10], projectionB=scene['proj'][14],
                blockScale=scene['bscale'], startPixels=reach, fullPixels=reach * 0.5,
                feedback=float(snap['blend']), stillFeedback=float(snap['still_blend']),
                stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                stillness=float(snap['stillness']), clipWidth=float(snap['clip']),
                historyValid=1 if history_usable else 0,
                timeScaleK=float(k_val), motionRateScale=float(rate_scale),
                adaptiveFlags=int(snap['flags']), frameSeed=int(frame_seed),
                **extra_u)

        gl.draw(composite_prog, t['comp_fb'], (w, h),
                inputs=dict(resolved=t['hist'][nxt][1][0]),
                color_mask=(True, True, True, False),
                sharpenLobe=MAX_SHARPEN_LOBE * float(snap['sharpen']), showWeight=0)

        # Update vanilla-occluder exposure age when pillar is present
        if pillar_vao is not None and pillar_vcount > 0:
            hist_cur = gl.read_rgba(t['hist'][nxt][0], w, h)
            disp_cur = gl.read_rgba(t['primary_fb'], w, h) if f_idx in score_set else None
            for y in range(y0, y1):
                row = y * w
                for x in range(x0, x1):
                    idx = row + x
                    is_van = abs(hist_cur[idx * 4 + 3]) < 0.5
                    if is_van:
                        reveal_age[idx] = 0
                    elif was_vanilla[idx]:
                        reveal_age[idx] = 1
                    elif reveal_age[idx] > 0:
                        reveal_age[idx] += 1
                    was_vanilla[idx] = is_van
                    if f_idx in score_set and reveal_age[idx] in reveal_age_sq:
                        age = reveal_age[idx]
                        ref_f = refs[f_idx]
                        d = luma(disp_cur[idx * 4], disp_cur[idx * 4 + 1], disp_cur[idx * 4 + 2]) - luma(
                            ref_f[idx * 4], ref_f[idx * 4 + 1], ref_f[idx * 4 + 2])
                        reveal_age_sq[age][0] += d * d
                        reveal_age_sq[age][1] += 1
        else:
            hist_cur = None
            disp_cur = None

        if f_idx in score_set:
            if hist_cur is None:
                hist_cur = gl.read_rgba(t['hist'][nxt][0], w, h)
            if disp_cur is None:
                disp_cur = gl.read_rgba(t['primary_fb'], w, h)
            ref_cur = refs[f_idx]
            hm, h_bp, h_err = compute_moire_frame_metrics(
                w, h, hist_cur, ref_cur, scene['stair_roi'], scene['skyline_roi'], scene['cliff_roi'])
            dm, d_bp, d_err = compute_moire_frame_metrics(
                w, h, disp_cur, ref_cur, scene['stair_roi'], scene['skyline_roi'], scene['cliff_roi'])
            hist_metrics.append(hm)
            disp_metrics.append(dm)
            if raw_rgba is not None:
                rm, _, _ = compute_moire_frame_metrics(
                    w, h, raw_rgba, ref_cur, scene['stair_roi'], scene['skyline_roi'], scene['cliff_roi'])
                raw_metrics.append(rm)
            if out_crop_path is not None and f_idx == max(score_indices):
                saved_disp = disp_cur

            # Sample world-locked 3D staircase points with exact fractional coordinates
            rw, rh = x1 - x0, y1 - y0
            for pi, pt in enumerate(tracked):
                rel = (pt[0] - fs['cam'][0], pt[1] - fs['cam'][1], pt[2] - fs['cam'][2], 1.0)
                c = mat4_vec4(vp, rel)
                if c[3] <= 1e-6:
                    continue
                fx = (c[0] / c[3] * 0.5 + 0.5) * w - x0
                fy = (c[1] / c[3] * 0.5 + 0.5) * h - y0
                if 5.0 <= fx <= rw - 5.0 and 5.0 <= fy <= rh - 5.0:
                    hb = _sample_grid_bilinear(h_bp, rw, rh, fx, fy)
                    db = _sample_grid_bilinear(d_bp, rw, rh, fx, fy)
                    hr = _sample_grid_bilinear(h_err, rw, rh, fx, fy)
                    dr = _sample_grid_bilinear(d_err, rw, rh, fx, fy)
                    if hb is not None and db is not None:
                        hist_band_tracks[pi].append(hb * 255.0)
                        disp_band_tracks[pi].append(db * 255.0)
                        hist_raw_tracks[pi].append(hr * 255.0)
                        disp_raw_tracks[pi].append(dr * 255.0)

        prev_vp = vp
        prev_cam = fs['cam']
        prev_view = view
        cur = nxt
        frame_seed += 1
        jitter_frame += 1

    if out_crop_path is not None and saved_disp is not None:
        save_rgba_png(gl.helper, out_crop_path, w, h, saved_disp)

    def summarize(ms, band_tracks, raw_tracks):
        out = {k: round(statistics.mean(m[k] for m in ms), 3) for k in ms[0].keys()}
        b_stds = [statistics.pstdev(tr) for tr in band_tracks if len(tr) >= 4]
        r_stds = [statistics.pstdev(tr) for tr in raw_tracks if len(tr) >= 4]
        out['band_ripple'] = round(math.sqrt(statistics.mean(s * s for s in b_stds)) if b_stds else 0.0, 3)
        out['aligned_ripple'] = round(math.sqrt(statistics.mean(s * s for s in r_stds)) if r_stds else 0.0, 3)
        return out

    result = dict(
        history=summarize(hist_metrics, hist_band_tracks, hist_raw_tracks),
        display=summarize(disp_metrics, disp_band_tracks, disp_raw_tracks),
    )
    if raw_metrics:
        result['raw'] = {k: round(statistics.mean(m[k] for m in raw_metrics), 3) for k in raw_metrics[0].keys()}
    if pillar_vao is not None and pillar_vcount > 0:
        for age, (_, cnt) in reveal_age_sq.items():
            assert cnt > 0, f'Reveal exposure bucket age_{age} had zero samples'
        result['reveal_age_rmse'] = {
            f'age_{age}': round(255.0 * math.sqrt(sq / cnt), 3)
            for age, (sq, cnt) in reveal_age_sq.items()
        }
    return result


def run_moire_suite(gl: TaaGL, resolve_prog, composite_prog, vsh_src, out_dir=None):
    """Real 3D triangle snow-staircase Moire suite + fidelity gates (Round 4 design)."""
    mesh_prog = gl.program(MESH_3D_VSH, MESH_3D_FSH)
    sky_prog = gl.program(vsh_src, SKY_GRADIENT_FSH)
    add_prog = gl.program(vsh_src, ADD_SCALED_FSH)

    # 1) Build primary snow staircase (1.10 px period), held-out snow staircase (1.50 px, 15deg yaw, irregular),
    #    grass/dirt control (identical 1.10 px geometry), and foreground vanilla pillar reveal guard.
    sc_snow = build_staircase_scene(run=1.0, rise=1.0, elev_deg=10.0, target_period_px=1.10,
                                    top_color=(0.86, 0.87, 0.89), wall_color=(0.13, 0.135, 0.145))
    sc_held = build_staircase_scene(run=2.0, rise=1.0, elev_deg=8.0, target_period_px=1.50,
                                    top_color=(0.86, 0.87, 0.89), wall_color=(0.13, 0.135, 0.145),
                                    terrain_yaw_deg=15.0, irregular=True)
    sc_grass = build_staircase_scene(run=1.0, rise=1.0, elev_deg=10.0, target_period_px=1.10,
                                     top_color=(0.45, 0.50, 0.34), wall_color=(0.20, 0.18, 0.16))
    sc_reveal = build_staircase_scene(run=1.0, rise=1.0, elev_deg=10.0, target_period_px=1.10,
                                      top_color=(0.86, 0.87, 0.89), wall_color=(0.13, 0.135, 0.145),
                                      include_pillar=True)

    snow_vao, _, snow_vc = gl.make_mesh_vbo(sc_snow['verts'])
    held_vao, _, held_vc = gl.make_mesh_vbo(sc_held['verts'])
    grass_vao, _, grass_vc = gl.make_mesh_vbo(sc_grass['verts'])
    rev_vao, _, rev_vc = gl.make_mesh_vbo(sc_reveal['verts'])
    pil_vao, _, pil_vc = gl.make_mesh_vbo(sc_reveal['pillar_verts'])

    # Trajectories (decoupled starting jitter phases 0 and 3; matched-duration 425 FPS check)
    traj_pitch = build_moire_trajectory(sc_snow, kind='pitch', speed_px_per_frame=0.25, n_frames=56)
    traj_held = build_moire_trajectory(sc_held, kind='pitch', speed_px_per_frame=0.25, n_frames=56)
    traj_yaw = build_moire_trajectory(sc_snow, kind='yaw', speed_px_per_frame=0.25, n_frames=56)
    traj_stop = build_moire_trajectory(sc_snow, kind='pitch', speed_px_per_frame=0.25, n_frames=136, stop_at=32)
    traj_walk = build_moire_trajectory(sc_reveal, kind='walk', speed_px_per_frame=0.40, n_frames=48)
    # Matched angular velocity at 425 FPS (0.25 px/60th = 15 px/s -> 15/425 px/frame over 0.93s)
    traj_425 = build_moire_trajectory(sc_snow, kind='pitch', speed_px_per_frame=15.0 / 425.0, n_frames=396, fps=425.0)
    # Forward travel toward snowy mountain at 425 FPS (real SeamReach 12.18) with +-2 deg/s yaw steering wobble
    def build_forward_traj(scene, fwd_blk_s, n_frames=396, fps=425.0, wobble_yaw=False):
        scale = scene['bscale'] / 935.3
        vz = -(fwd_blk_s * scale) / fps
        cx, cy, cz = scene['cam_pos0']
        dt_f = 1.0 / fps
        yaw_f = 0.0
        out_f = []
        for fi in range(n_frames):
            if fi > 0 and wobble_yaw:
                # 32.65 px/s peak horizontal steering (matches +-2 deg/s at 1080p focal length)
                # so horizontal X hysteresis narrows to 0.50 while vertical Y stays at 1.00.
                yaw_f += (32.65 / scene['bscale']) * math.sin(2.0 * math.pi * fi / (fps * 0.5)) / fps
            out_f.append(dict(frame=fi, cam=(cx, cy, cz + fi * vz), yaw=yaw_f, pitch=scene['pitch0'], dt=dt_f, still=False))
        return out_f

    sc_near = build_staircase_scene(run=0.3, rise=0.3, elev_deg=10.0, target_period_px=1.10,
                                    top_color=(0.86, 0.87, 0.89), wall_color=(0.13, 0.135, 0.145))
    near_vao, _, near_vc = gl.make_mesh_vbo(sc_near['verts'])
    traj_fwd_steer = build_forward_traj(sc_snow, 8.0, n_frames=396, fps=425.0, wobble_yaw=True)
    traj_near_fwd = build_forward_traj(sc_near, 20.0, n_frames=396, fps=425.0, wobble_yaw=False)

    score_move = list(range(40, 56))
    score_stop = list(range(120, 136))
    score_walk = list(range(24, 48))
    # Matched elapsed time window (~0.67s..0.93s, sampled every 7 frames = 16 evenly spaced poses)
    score_425 = list(range(284, 396, 7))

    # Validate 16x16 vs 32x32 R2 reference convergence on snow staircase pose
    ref16_chk = render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_snow, snow_vao, snow_vc,
                                     None, 0, traj_pitch, [48], ref_samples=16)[48]
    ref32_chk = render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_snow, snow_vao, snow_vc,
                                     None, 0, traj_pitch, [48], ref_samples=32)[48]
    x0, y0, x1, y1 = sc_snow['stair_roi']
    sq_conv = 0.0
    n_conv = 0
    for y in range(y0, y1):
        for x in range(x0, x1):
            i = (y * sc_snow['w'] + x) * 4
            d = luma(ref16_chk[i], ref16_chk[i + 1], ref16_chk[i + 2]) - luma(
                ref32_chk[i], ref32_chk[i + 1], ref32_chk[i + 2])
            sq_conv += d * d
            n_conv += 1
    ref_conv_rmse = 255.0 * math.sqrt(sq_conv / max(n_conv, 1))
    assert ref_conv_rmse <= REF_CONVERGENCE_TOLERANCE, (
        f'3D staircase 16x16 vs 32x32 reference did not converge: {ref_conv_rmse:.3f}/255')

    refs_pitch = render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_snow, snow_vao, snow_vc,
                                      None, 0, traj_pitch, score_move, ref_samples=16)
    refs_held = render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_held, held_vao, held_vc,
                                     None, 0, traj_held, score_move, ref_samples=16)
    refs_yaw = render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_snow, snow_vao, snow_vc,
                                    None, 0, traj_yaw, score_move, ref_samples=16)
    refs_grass = render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_grass, grass_vao, grass_vc,
                                      None, 0, traj_pitch, score_move, ref_samples=16)
    refs_stop = render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_snow, snow_vao, snow_vc,
                                     None, 0, traj_stop, score_stop, ref_samples=16)
    refs_walk = render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_reveal, rev_vao, rev_vc,
                                     pil_vao, pil_vc, traj_walk, score_walk, ref_samples=16)
    refs_425 = render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_snow, snow_vao, snow_vc,
                                    None, 0, traj_425, score_425, ref_samples=16)
    refs_fwd_steer = render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_snow, snow_vao, snow_vc,
                                          None, 0, traj_fwd_steer, score_425, ref_samples=16)
    refs_near_fwd = render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_near, near_vao, near_vc,
                                         None, 0, traj_near_fwd, score_425, ref_samples=16)

    def eval_mode(mode_name):
        p0 = run_moire_trial(gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
                             sc_snow, snow_vao, snow_vc, None, 0, traj_pitch, refs_pitch,
                             AdaptiveSchedule(mode_name), score_move, phase=0,
                             measure_raw=(mode_name == 'adaptive-round'),
                             out_crop_path=(out_dir / f'moire_{mode_name}_pitch.png') if out_dir else None)
        p3 = run_moire_trial(gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
                             sc_snow, snow_vao, snow_vc, None, 0, traj_pitch, refs_pitch,
                             AdaptiveSchedule(mode_name), score_move, phase=3)
        pitch_avg = {
            part: {k: round(0.5 * (p0[part][k] + p3[part][k]), 3) for k in p0[part]}
            for part in ('history', 'display')
        }
        if 'raw' in p0:
            pitch_avg['raw'] = p0['raw']
        h0 = run_moire_trial(gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
                             sc_held, held_vao, held_vc, None, 0, traj_held, refs_held,
                             AdaptiveSchedule(mode_name), score_move, phase=0)
        h3 = run_moire_trial(gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
                             sc_held, held_vao, held_vc, None, 0, traj_held, refs_held,
                             AdaptiveSchedule(mode_name), score_move, phase=3)
        held_avg = {
            part: {k: round(0.5 * (h0[part][k] + h3[part][k]), 3) for k in h0[part]}
            for part in ('history', 'display')
        }
        f425 = run_moire_trial(gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
                               sc_snow, snow_vao, snow_vc, None, 0, traj_425, refs_425,
                               AdaptiveSchedule(mode_name), score_425, phase=0)
        fwd_steer = run_moire_trial(gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
                                    sc_snow, snow_vao, snow_vc, None, 0, traj_fwd_steer, refs_fwd_steer,
                                    AdaptiveSchedule(mode_name), score_425, phase=0, reach=12.18)
        near_fwd = run_moire_trial(gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
                                   sc_near, near_vao, near_vc, None, 0, traj_near_fwd, refs_near_fwd,
                                   AdaptiveSchedule(mode_name), score_425, phase=0, reach=12.18)
        yaw_res = run_moire_trial(gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
                                  sc_snow, snow_vao, snow_vc, None, 0, traj_yaw, refs_yaw,
                                  AdaptiveSchedule(mode_name), score_move, phase=0)
        grass_res = run_moire_trial(gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
                                    sc_grass, grass_vao, grass_vc, None, 0, traj_pitch, refs_grass,
                                    AdaptiveSchedule(mode_name), score_move, phase=0)
        stop_res = run_moire_trial(gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
                                   sc_snow, snow_vao, snow_vc, None, 0, traj_stop, refs_stop,
                                   AdaptiveSchedule(mode_name), score_stop, phase=0)
        walk_res = run_moire_trial(gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
                                   sc_reveal, rev_vao, rev_vc, pil_vao, pil_vc, traj_walk, refs_walk,
                                   AdaptiveSchedule(mode_name), score_walk, phase=0)
        return dict(pitch=pitch_avg, held=held_avg, pitch_425fps=f425,
                    fwd_steer_425fps=fwd_steer, near_fwd_425fps=near_fwd,
                    yaw=yaw_res, grass_pitch=grass_res, stationary=stop_res, walk_reveal=walk_res)

    modes = {}
    for mname in ('current', 'trial', 'adaptive-round', 'adaptive-m4-120',
                  'adaptive-rigid', 'adaptive-rigid-120', 'adaptive-motion-120',
                  'adaptive-probe-120', 'promoted-m6'):
        modes[mname] = eval_mode(mname)
        md = modes[mname]
        pd, ph = md['pitch']['display'], md['pitch']['history']
        hd, f4 = md['held']['display'], md['pitch_425fps']['display']
        f4h = md['pitch_425fps']['history']
        fs_d = md['fwd_steer_425fps']['display']
        nf_d = md['near_fwd_425fps']['display']
        yd, gd, sd = md['yaw']['display'], md['grass_pitch']['display'], md['stationary']['display']
        print(f"  [moire diag] {mname:<19} | pitch {pd['band_rms']:4.2f}/{pd['band_ripple']:4.2f} b={pd['signed_bias']:+5.1f} "
              f"| 425 {f4['band_rms']:4.2f}/{f4['band_ripple']:4.2f} hClf={f4h['cliff_grad_pct']:5.1f}% "
              f"| fwdStr {fs_d['band_rms']:4.2f}/{fs_d['band_ripple']:4.2f} "
              f"| nearFwd {nf_d['band_rms']:4.2f}/{nf_d['band_ripple']:4.2f} b={nf_d['signed_bias']:+5.1f} "
              f"| yaw={yd['band_ripple']:4.2f} still={sd['band_rms']:4.2f}", flush=True)

    # Fidelity gate assertions (must reproduce owner report on baseline modes):
    for mname in ('current', 'trial', 'adaptive-round'):
        pd = modes[mname]['pitch']['display']
        yd = modes[mname]['yaw']['display']
        gd = modes[mname]['grass_pitch']['display']
        sd = modes[mname]['stationary']['display']
        assert pd['band_rms'] >= 4.0 and pd['spectral_peak'] >= 3.5, (
            f'Fidelity gate failed: {mname} pitch did not show clear Moire bands: {pd}')
        assert pd['band_ripple'] > yd['band_ripple'] * 1.25, (
            f'Fidelity gate failed: {mname} pitch band_ripple ({pd["band_ripple"]}) not worse than yaw ({yd["band_ripple"]})')
        assert pd['band_rms'] > gd['band_rms'] * 2.0, (
            f'Fidelity gate failed: {mname} snow ({pd["band_rms"]}) not >> grass ({gd["band_rms"]})')
        assert sd['band_ripple'] < pd['band_ripple'] * 0.25, (
            f'Fidelity gate failed: {mname} stationary ripple ({sd["band_ripple"]}) did not settle vs moving ({pd["band_ripple"]})')
    assert modes['adaptive-round']['stationary']['display']['band_rms'] < modes['adaptive-round']['pitch']['display']['band_rms'] * 0.45, (
        'Fidelity gate failed: adaptive-round stationary bands did not converge')
    # Production adaptive-rigid gates: primary, held-out irregular staircase, matched-duration 425 FPS, and walk reveal.
    base_p = modes['adaptive-round']['pitch']['display']
    rig_p = modes['adaptive-rigid']['pitch']['display']
    base_h = modes['adaptive-round']['held']['display']
    rig_h = modes['adaptive-rigid']['held']['display']
    base_425 = modes['adaptive-round']['pitch_425fps']['display']
    rig120_425 = modes['adaptive-rigid-120']['pitch_425fps']['display']
    base_rev4 = modes['adaptive-round']['walk_reveal']['reveal_age_rmse']['age_4']
    rig_rev4 = modes['adaptive-rigid']['walk_reveal']['reveal_age_rmse']['age_4']
    assert rig_p['band_rms'] <= base_p['band_rms'] * 0.70, (
        f'adaptive-rigid did not cut primary band_rms >= 30%: {rig_p["band_rms"]} vs {base_p["band_rms"]}')
    assert rig_p['band_ripple'] <= base_p['band_ripple'] * 0.40, (
        f'adaptive-rigid did not cut primary band_ripple >= 60%: {rig_p["band_ripple"]} vs {base_p["band_ripple"]}')
    assert abs(rig_p['signed_bias']) < 2.0, (
        f'adaptive-rigid did not eliminate primary snow erasure bias: {rig_p["signed_bias"]}')
    assert rig_h['band_rms'] <= base_h['band_rms'] * 0.70 and rig_h['band_ripple'] <= base_h['band_ripple'] * 0.70, (
        f'adaptive-rigid did not cut held-out band/ripple >= 30%: {rig_h} vs {base_h}')
    assert rig120_425['band_rms'] <= base_425['band_rms'] * 0.55 and rig120_425['band_ripple'] <= base_425['band_ripple'] * 0.40, (
        f'adaptive-rigid-120 did not pass 425 FPS gate: {rig120_425} vs {base_425}')
    assert abs(rig120_425['signed_bias']) < 2.0, (
        f'adaptive-rigid-120 did not eliminate 425 FPS snow bias: {rig120_425["signed_bias"]}')
    assert rig_rev4 <= base_rev4 + 1.0, (
        f'adaptive-rigid regressed walk reveal age-4 RMSE: {rig_rev4} vs {base_rev4}')

    # Production adaptive-motion-120 gates: >= 50% lower forward-travel band RMS (including while yaw steering),
    # near-zero near-cached forward snow bias, history cliff gradient strictly within 97-103%, and
    # no regression (>5%) vs adaptive-rigid-120 on 425 FPS pitch.
    mot_fs = modes['adaptive-motion-120']['fwd_steer_425fps']['display']
    r120_fs = modes['adaptive-rigid-120']['fwd_steer_425fps']['display']
    mot_nf = modes['adaptive-motion-120']['near_fwd_425fps']['display']
    r120_nf = modes['adaptive-rigid-120']['near_fwd_425fps']['display']
    mot_425 = modes['adaptive-motion-120']['pitch_425fps']['display']
    mot_425_h = modes['adaptive-motion-120']['pitch_425fps']['history']
    assert mot_fs['band_rms'] <= r120_fs['band_rms'] * 0.50, (
        f'adaptive-motion-120 did not cut fwd+steer band_rms >= 50%: {mot_fs["band_rms"]} vs {r120_fs["band_rms"]}')
    assert mot_nf['band_rms'] <= r120_nf['band_rms'] * 0.60 and abs(mot_nf['signed_bias']) < 2.0, (
        f'adaptive-motion-120 failed near-cached forward gate: {mot_nf} vs {r120_nf}')
    assert 97.0 <= mot_425_h['cliff_grad_pct'] <= 103.0, (
        f'adaptive-motion-120 history cliff gradient outside 97-103%: {mot_425_h["cliff_grad_pct"]}')
    assert mot_425['band_rms'] <= rig120_425['band_rms'] * 1.05 and mot_425['band_ripple'] <= rig120_425['band_ripple'] * 1.05, (
        f'adaptive-motion-120 regressed 425 FPS pitch vs adaptive-rigid-120: {mot_425} vs {rig120_425}')

    # Production adaptive-probe-120 gates: preserve all adaptive-motion-120 gains + eliminate
    # strafing snow white-loss + suppress thin cached pole & wide cached ridge disocclusion trails.
    prb_fs = modes['adaptive-probe-120']['fwd_steer_425fps']['display']
    prb_nf = modes['adaptive-probe-120']['near_fwd_425fps']['display']
    prb_425 = modes['adaptive-probe-120']['pitch_425fps']['display']
    prb_425_h = modes['adaptive-probe-120']['pitch_425fps']['history']
    assert prb_fs['band_rms'] <= r120_fs['band_rms'] * 0.50, (
        f'adaptive-probe-120 did not cut fwd+steer band_rms >= 50%: {prb_fs["band_rms"]} vs {r120_fs["band_rms"]}')
    assert prb_nf['band_rms'] <= r120_nf['band_rms'] * 0.60 and abs(prb_nf['signed_bias']) < 2.0, (
        f'adaptive-probe-120 failed near-cached forward gate: {prb_nf} vs {r120_nf}')
    assert 97.0 <= prb_425_h['cliff_grad_pct'] <= 103.0, (
        f'adaptive-probe-120 history cliff gradient outside 97-103%: {prb_425_h["cliff_grad_pct"]}')
    assert prb_425['band_rms'] <= rig120_425['band_rms'] * 1.05 and prb_425['band_ripple'] <= rig120_425['band_ripple'] * 1.05, (
        f'adaptive-probe-120 regressed 425 FPS pitch vs adaptive-rigid-120: {prb_425} vs {rig120_425}')

    # Promoted M6 default gates (adaptive-probe-120 @ 0.70 moving / 0.35 still sharpen):
    # history must be bit-identical to adaptive-probe-120 (sharpening never enters history), and
    # display bands/bias must preserve all motion/probe gains at the promoted 0.70/0.35 sharpen.
    m6_fs = modes['promoted-m6']['fwd_steer_425fps']['display']
    m6_nf = modes['promoted-m6']['near_fwd_425fps']['display']
    m6_425 = modes['promoted-m6']['pitch_425fps']['display']
    m6_425_h = modes['promoted-m6']['pitch_425fps']['history']
    assert m6_425_h == prb_425_h, (
        f'promoted-m6 history diverged from adaptive-probe-120 (sharpening leaked into history?): {m6_425_h} vs {prb_425_h}')
    assert m6_fs['band_rms'] <= r120_fs['band_rms'] * 0.55, (
        f'promoted-m6 did not cut fwd+steer band_rms >= 45%: {m6_fs["band_rms"]} vs {r120_fs["band_rms"]}')
    assert m6_nf['band_rms'] <= r120_nf['band_rms'] * 0.65 and abs(m6_nf['signed_bias']) < 2.0, (
        f'promoted-m6 failed near-cached forward gate: {m6_nf} vs {r120_nf}')
    assert 97.0 <= m6_425_h['cliff_grad_pct'] <= 103.0, (
        f'promoted-m6 history cliff gradient outside 97-103%: {m6_425_h["cliff_grad_pct"]}')
    assert m6_425['band_rms'] <= rig120_425['band_rms'] * 1.15 and m6_425['band_ripple'] <= rig120_425['band_ripple'] * 1.15, (
        f'promoted-m6 regressed 425 FPS pitch vs adaptive-rigid-120: {m6_425} vs {rig120_425}')

    # Bit-exact parity between promoted-m6 and adaptive-probe-120 configured at 0.70/0.35 sharpen
    m6_ref_pitch = run_moire_trial(
        gl, resolve_prog, composite_prog, mesh_prog, sky_prog,
        sc_snow, snow_vao, snow_vc, None, 0, traj_425, refs_425,
        AdaptiveSchedule('adaptive-probe-120', move_sharpen=0.70, still_sharpen=0.35),
        score_425, phase=0)
    assert m6_ref_pitch == modes['promoted-m6']['pitch_425fps'], (
        f'promoted-m6 diverged from adaptive-probe-120 @ 0.70/0.35: {modes["promoted-m6"]["pitch_425fps"]} vs {m6_ref_pitch}')

    # Round 10 strafe snow-retention, thin cached pole, flipped-sign negative control, and
    # 1080p-scale shallow 3.5deg grazing plain vertical-flight gates.
    def eval_strafe_snow(mode_name, target_par, fps=284.0, reach=32.0):
        w, h = sc_snow['w'], sc_snow['h']
        t = gl.make_primary_targets(w, h, color_fmt=GL_RGBA16F, depth_fmt=GL_DEPTH_COMPONENT24)
        n_still = int(round(0.42 * fps))
        n_move = int(round(0.35 * fps))
        dt = 1.0 / fps
        spd = target_par * fps * sc_snow['dist_r'] / sc_snow['bscale']
        half_c = max(8, n_move // 4)
        cam = list(sc_snow['cam_pos0'])
        sched = AdaptiveSchedule(mode_name)
        proj, inv_p, bs = sc_snow['proj'], sc_snow['inv_proj'], sc_snow['bscale']
        x0, y0, x1, y1 = sc_snow['stair_roi']
        cur = 0
        prev_vp = prev_cam = prev_view = None
        st1 = 0.0
        m_min = 999.0
        for fi in range(n_still + n_move):
            moving = fi >= n_still
            if moving:
                sgn = 1.0 if (((fi - n_still) // half_c) % 2 == 0) else -1.0
                cam[0] += sgn * spd * dt
            view = mat4_view_yaw_pitch(0.0, sc_snow['pitch0'])
            inv_v = mat4_inv(view)
            vp = mat4_mul(proj, view)
            cd = (0.0, 0.0, 0.0) if prev_cam is None else (
                cam[0] - prev_cam[0], cam[1] - prev_cam[1], cam[2] - prev_cam[2])
            cs = (fi > 0) and (not moving) and camera_unchanged(tuple(cam), prev_cam, view, prev_view)
            sched.step(fi > 0, cs, dt, 0.0, 0.0)
            snap = sched.snapshot()
            jx, jy = jitter_pixels(fi)
            gl.clear_fb(t['primary_fb'], w, h, clear_color=False, clear_depth=True, depth=1.0)
            gl.draw(sky_prog, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                    invProjection=inv_p, invView=inv_v, resolution=(float(w), float(h)), subpixelPx=(0.0, 0.0))
            gl.blit_depth(t['primary_fb'], t['before_fb'], w, h)
            gl.draw_mesh(mesh_prog, t['primary_fb'], (w, h), snow_vao, snow_vc,
                         depth_test=True, depth_mask=True, cull_back=True,
                         viewProjection=vp, camPos=tuple(cam), vhTaaBlockScale=bs,
                         vhTaaStartPixels=reach * 0.75, vhTaaFullPixels=reach * 0.5,
                         vhTaaJitterX=2.0 * jx * snap['nudge_x'] / w,
                         vhTaaJitterY=2.0 * jy * snap['nudge_y'] / h,
                         refSubpixelNdc=(0.0, 0.0), outAlpha=ALPHA_SENTINEL_TERRAIN)
            k_val = clamp(dt * snap['ref_fps'], 0.05, 30.0)
            nxt = cur ^ 1
            gl.draw(resolve_prog, t['hist'][nxt][0], (w, h),
                    inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                                beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                    invProjection=inv_p, invView=inv_v, prevViewProjection=prev_vp if prev_vp else vp,
                    cameraDelta=cd, projectionA=proj[10], projectionB=proj[14], blockScale=bs,
                    startPixels=reach, fullPixels=reach * 0.5,
                    feedback=float(snap['blend']), stillFeedback=float(snap['still_blend']),
                    stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                    fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                    stillness=float(snap['stillness']), clipWidth=float(snap['clip']),
                    historyValid=1 if fi > 0 else 0,
                    timeScaleK=float(k_val), motionRateScale=float(1.0 / k_val),
                    adaptiveFlags=int(snap['flags']), frameSeed=fi)
            gl.draw(composite_prog, t['comp_fb'], (w, h),
                    inputs=dict(resolved=t['hist'][nxt][1][0]), color_mask=(True, True, True, False),
                    sharpenLobe=MAX_SHARPEN_LOBE * float(snap['sharpen']), showWeight=0)
            if fi == n_still - 1 or (moving and (fi - n_still) % max(1, n_move // 4) == max(1, n_move // 4) - 1):
                rgba = gl.read_rgba(t['primary_fb'], w, h)
                mean_l = sum(
                    luma(rgba[(y * w + x) * 4], rgba[(y * w + x) * 4 + 1], rgba[(y * w + x) * 4 + 2]) * 255.0
                    for y in range(y0, y1) for x in range(x0, x1)
                ) / max((x1 - x0) * (y1 - y0), 1)
                if fi == n_still - 1:
                    st1 = mean_l
                elif mean_l < m_min:
                    m_min = mean_l
            cur = nxt
            prev_vp, prev_cam, prev_view = vp, tuple(cam), view
        return dict(still=round(st1, 2), move_min=round(m_min, 2), delta=round(m_min - st1, 2))

    def eval_thin_pole(r_prog, flags, ratio, par, fps=284.0, yaw_px_s=0.0, pole_px=1.5,
                       z_bg=600.0, fov_deg=60.0, mode_name='adaptive-probe-120'):
        w, h = 256, 192
        proj = mat4_perspective(fov_deg, w / float(h), 0.1, 8192.0)
        inv_p = mat4_inv(proj)
        bs = block_scale(h, proj[5])
        z_fg = z_bg * ratio
        z_split = 0.5 * (z_fg + z_bg)
        bg_hw = z_bg * math.tan(math.radians(fov_deg * 0.5)) * (w / float(h)) * 4.0
        bg_hh = z_bg * math.tan(math.radians(fov_deg * 0.5)) * 2.5
        pw_blk = pole_px * z_fg / bs
        ph_blk = z_fg * math.tan(math.radians(fov_deg * 0.5)) * 1.6
        verts = []
        _append_quad(verts, (-bg_hw, -bg_hh, -z_bg), (bg_hw, -bg_hh, -z_bg),
                     (bg_hw, bg_hh, -z_bg), (-bg_hw, bg_hh, -z_bg), (0.50, 0.50, 0.50), 1.0)
        _append_quad(verts, (-0.5 * pw_blk, -ph_blk, -z_fg), (0.5 * pw_blk, -ph_blk, -z_fg),
                     (0.5 * pw_blk, ph_blk, -z_fg), (-0.5 * pw_blk, ph_blk, -z_fg), (0.60, 0.35, 0.20), 2.0)
        p_vao, _, p_vc = gl.make_mesh_vbo(verts)
        t = gl.make_primary_targets(w, h, color_fmt=GL_RGBA16F, depth_fmt=GL_DEPTH_COMPONENT24)
        dt = 1.0 / fps
        spd = par * fps * z_bg / bs
        # Place occluder slightly right of center so strafing right sweeps it across the frame
        half_span_fg = z_fg * math.tan(math.radians(fov_deg * 0.5)) * (w / float(h))
        cam = [-0.45 * half_span_fg, 0.0, 0.0]
        yaw = 0.0
        sched = AdaptiveSchedule(mode_name)
        cur = 0
        prev_vp = prev_cam = prev_view = None
        max_trail = 0.0
        samples = 0
        for fi in range(72):
            moving = fi >= 24
            if moving:
                cam[0] += spd * dt
                yaw += (yaw_px_s / bs) * dt
            view = mat4_view_yaw_pitch(yaw, 0.0)
            inv_v = mat4_inv(view)
            vp = mat4_mul(proj, view)
            cd = (0.0, 0.0, 0.0) if prev_cam is None else (
                cam[0] - prev_cam[0], cam[1] - prev_cam[1], cam[2] - prev_cam[2])
            cs = (fi > 0) and (not moving) and camera_unchanged(tuple(cam), prev_cam, view, prev_view)
            sched.step(fi > 0, cs, dt, abs(yaw_px_s) if moving else 0.0, 0.0)
            snap = sched.snapshot()
            jx, jy = jitter_pixels(fi)
            gl.clear_fb(t['primary_fb'], w, h, clear_color=False, clear_depth=True, depth=1.0)
            gl.draw(sky_prog, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                    invProjection=inv_p, invView=inv_v, resolution=(float(w), float(h)), subpixelPx=(0.0, 0.0))
            gl.blit_depth(t['primary_fb'], t['before_fb'], w, h)
            gl.draw_mesh(mesh_prog, t['primary_fb'], (w, h), p_vao, p_vc,
                         depth_test=True, depth_mask=True, cull_back=True,
                         viewProjection=vp, camPos=tuple(cam), vhTaaBlockScale=bs,
                         vhTaaStartPixels=24.0, vhTaaFullPixels=16.0,
                         vhTaaJitterX=2.0 * jx * snap['nudge_x'] / w,
                         vhTaaJitterY=2.0 * jy * snap['nudge_y'] / h,
                         refSubpixelNdc=(0.0, 0.0), outAlpha=ALPHA_SENTINEL_TERRAIN)
            k_val = clamp(dt * snap['ref_fps'], 0.05, 30.0)
            nxt = cur ^ 1
            gl.draw(r_prog, t['hist'][nxt][0], (w, h),
                    inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                                beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                    invProjection=inv_p, invView=inv_v, prevViewProjection=prev_vp if prev_vp else vp,
                    cameraDelta=cd, projectionA=proj[10], projectionB=proj[14], blockScale=bs,
                    startPixels=32.0, fullPixels=16.0,
                    feedback=float(snap['blend']), stillFeedback=float(snap['still_blend']),
                    stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                    fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                    stillness=float(snap['stillness']), clipWidth=float(snap['clip']),
                    historyValid=1 if fi > 0 else 0,
                    timeScaleK=float(k_val), motionRateScale=float(1.0 / k_val),
                    adaptiveFlags=flags, frameSeed=fi)
            gl.draw(composite_prog, t['comp_fb'], (w, h),
                    inputs=dict(resolved=t['hist'][nxt][1][0]), color_mask=(True, True, True, False),
                    sharpenLobe=MAX_SHARPEN_LOBE * float(snap['sharpen']), showWeight=0)
            if fi >= 28:
                db = gl.read_depth(t['primary_fb'], w, h)
                disp = gl.read_rgba(t['primary_fb'], w, h)
                for y in range(h // 2 - 20, h // 2 + 20, 4):
                    row = y * w
                    pole_xs = [x for x in range(8, w - 8)
                               if db[row + x] < 1.0 and (proj[14] / (proj[10] + (2.0 * db[row + x] - 1.0))) < z_split]
                    if not pole_xs:
                        continue
                    xl, xr = min(pole_xs), max(pole_xs)
                    # Score both sides >= 3 px from the foreground boundary (direction-agnostic)
                    for x in list(range(max(8, xl - 36), max(8, xl - 2))) + list(range(xr + 3, min(w - 8, xr + 36))):
                        if db[row + x] < 1.0 and (proj[14] / (proj[10] + (2.0 * db[row + x] - 1.0))) >= z_split:
                            rb = (disp[(row + x) * 4] - disp[(row + x) * 4 + 2]) * 255.0
                            samples += 1
                            if rb > max_trail:
                                max_trail = rb
            cur = nxt
            prev_vp, prev_cam, prev_view = vp, tuple(cam), view
        assert samples > 0, 'Cached-occluder trail gate had zero background trail samples'
        return round(max_trail, 2)

    def eval_grazing_vertical(mode_name, fps=284.0, vspd=150.0):
        # 1080p-equivalent angular density (256x192 crop at 11 deg vertical FOV -> bscale ~ 997)
        w, h = 256, 192
        proj = mat4_perspective(11.0, w / float(h), 0.1, 8192.0)
        inv_p = mat4_inv(proj)
        bs = block_scale(h, proj[5])
        verts = []
        for k in range(200):
            z0 = -600.0 - k * 4.0
            z1 = z0 - 4.0
            y0 = k * 0.25
            if k % 4 == 0:
                _append_quad(verts, (-400.0, y0, z0), (400.0, y0, z0),
                             (400.0, y0 + 1.0, z0), (-400.0, y0 + 1.0, z0), (0.14, 0.14, 0.15), 1.0)
            y_top = y0 + (1.0 if k % 4 == 0 else 0.0)
            _append_quad(verts, (-400.0, y_top, z0), (400.0, y_top, z0),
                         (400.0, y_top, z1), (-400.0, y_top, z1), (0.88, 0.89, 0.92), 1.0)
        g_vao, _, g_vc = gl.make_mesh_vbo(verts)
        t = gl.make_primary_targets(w, h, color_fmt=GL_RGBA16F, depth_fmt=GL_DEPTH_COMPONENT24)
        dt = 1.0 / fps
        cam = [0.0, 55.0, 0.0]
        pitch0 = -math.radians(3.5)
        sched = AdaptiveSchedule(mode_name)
        cur = 0
        prev_vp = prev_cam = prev_view = None
        st1 = 0.0
        m_min = 999.0
        for fi in range(180):
            moving = fi >= 90
            if moving:
                sgn = 1.0 if (((fi - 90) // 20) % 2 == 0) else -1.0
                cam[1] += sgn * vspd * dt
            view = mat4_view_yaw_pitch(0.0, pitch0)
            inv_v = mat4_inv(view)
            vp = mat4_mul(proj, view)
            cd = (0.0, 0.0, 0.0) if prev_cam is None else (
                cam[0] - prev_cam[0], cam[1] - prev_cam[1], cam[2] - prev_cam[2])
            cs = (fi > 0) and (not moving) and camera_unchanged(tuple(cam), prev_cam, view, prev_view)
            sched.step(fi > 0, cs, dt, 0.0, 0.0)
            snap = sched.snapshot()
            jx, jy = jitter_pixels(fi)
            gl.clear_fb(t['primary_fb'], w, h, clear_color=False, clear_depth=True, depth=1.0)
            gl.draw(sky_prog, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                    invProjection=inv_p, invView=inv_v, resolution=(float(w), float(h)), subpixelPx=(0.0, 0.0))
            gl.blit_depth(t['primary_fb'], t['before_fb'], w, h)
            gl.draw_mesh(mesh_prog, t['primary_fb'], (w, h), g_vao, g_vc,
                         depth_test=True, depth_mask=True, cull_back=True,
                         viewProjection=vp, camPos=tuple(cam), vhTaaBlockScale=bs,
                         vhTaaStartPixels=24.0, vhTaaFullPixels=16.0,
                         vhTaaJitterX=2.0 * jx * snap['nudge_x'] / w,
                         vhTaaJitterY=2.0 * jy * snap['nudge_y'] / h,
                         refSubpixelNdc=(0.0, 0.0), outAlpha=ALPHA_SENTINEL_TERRAIN)
            k_val = clamp(dt * snap['ref_fps'], 0.05, 30.0)
            nxt = cur ^ 1
            gl.draw(resolve_prog, t['hist'][nxt][0], (w, h),
                    inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                                beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                    invProjection=inv_p, invView=inv_v, prevViewProjection=prev_vp if prev_vp else vp,
                    cameraDelta=cd, projectionA=proj[10], projectionB=proj[14], blockScale=bs,
                    startPixels=32.0, fullPixels=16.0,
                    feedback=float(snap['blend']), stillFeedback=float(snap['still_blend']),
                    stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                    fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                    stillness=float(snap['stillness']), clipWidth=float(snap['clip']),
                    historyValid=1 if fi > 0 else 0,
                    timeScaleK=float(k_val), motionRateScale=float(1.0 / k_val),
                    adaptiveFlags=int(snap['flags']), frameSeed=fi)
            gl.draw(composite_prog, t['comp_fb'], (w, h),
                    inputs=dict(resolved=t['hist'][nxt][1][0]), color_mask=(True, True, True, False),
                    sharpenLobe=MAX_SHARPEN_LOBE * float(snap['sharpen']), showWeight=0)
            if fi == 89 or (moving and (fi - 90) % 15 == 14):
                rgba = gl.read_rgba(t['primary_fb'], w, h)
                ml = sum(
                    luma(rgba[(y * w + x) * 4], rgba[(y * w + x) * 4 + 1], rgba[(y * w + x) * 4 + 2]) * 255.0
                    for y in range(32, h - 32) for x in range(32, w - 32)
                ) / max((w - 64) * (h - 64), 1)
                if fi == 89:
                    st1 = ml
                elif ml < m_min:
                    m_min = ml
            cur = nxt
            prev_vp, prev_cam, prev_view = vp, tuple(cam), view
        return dict(still=round(st1, 2), move_min=round(m_min, 2), delta=round(m_min - st1, 2))

    strafe_snow = {
        'motion_par035': eval_strafe_snow('adaptive-motion-120', 0.35),
        'motion_par100': eval_strafe_snow('adaptive-motion-120', 1.00),
        'probe_par035': eval_strafe_snow('adaptive-probe-120', 0.35),
        'probe_par100': eval_strafe_snow('adaptive-probe-120', 1.00),
        'probe_par180': eval_strafe_snow('adaptive-probe-120', 1.80),
        'm6_reach25_par100': eval_strafe_snow('promoted-m6', 1.00, reach=2.5),
        'm6_reach195_par100': eval_strafe_snow('promoted-m6', 1.00, reach=19.5),
        'm6_reach32_par180': eval_strafe_snow('promoted-m6', 1.80, reach=32.0),
    }
    assert strafe_snow['motion_par100']['delta'] <= -15.0, (
        f'Strafe fidelity gate failed: adaptive-motion-120 did not reproduce strafing snow drop: {strafe_snow}')
    for k in ('probe_par035', 'probe_par100', 'probe_par180',
              'm6_reach25_par100', 'm6_reach195_par100', 'm6_reach32_par180'):
        assert abs(strafe_snow[k]['delta']) <= 1.0, (
            f'adaptive-probe-120 / promoted-m6 failed strafing snow retention ({k}): {strafe_snow[k]}')

    resolve_src_live = (SHADER_ROOT / 'lodtaaresolve.fsh').read_text('ascii')
    flipped_src = resolve_src_live.replace(
        'vec2 parVecPx = (rotationUv - previousUv) * vec2(size);',
        'vec2 parVecPx = (previousUv - rotationUv) * vec2(size);', 1)
    assert flipped_src != resolve_src_live
    flipped_prog = gl.program(vsh_src, flipped_src)

    # Cached occluder trails: thin 1.5px poles + wide 32px ridges across depth ratios 0.125..0.92
    # (including Astra Round 11 P1 regressions r=0.125 @ 60fps 1080p-equiv & r=0.92 @ 284fps).
    thin_pole = {
        'probe_r045_par120': eval_thin_pole(resolve_prog, 31, 0.45, 1.20, 284.0, 0.0, 1.5),
        'probe_r020_par180': eval_thin_pole(resolve_prog, 31, 0.20, 1.80, 284.0, 0.0, 1.5),
        'probe_r020_par015': eval_thin_pole(resolve_prog, 31, 0.20, 0.15, 284.0, 0.0, 1.5),
        'probe_r020_par009': eval_thin_pole(resolve_prog, 31, 0.20, 0.09, 284.0, 0.0, 1.5),
        'probe_60fps_yaw300': eval_thin_pole(resolve_prog, 31, 0.45, 1.00, 60.0, 300.0, 1.5),
        'probe_r0125_pole': eval_thin_pole(resolve_prog, 31, 0.125, 1.25, 60.0, 0.0, 1.5, z_bg=960.0, fov_deg=11.0),
        'probe_r0125_ridge': eval_thin_pole(resolve_prog, 31, 0.125, 1.25, 60.0, 0.0, 32.0, z_bg=960.0, fov_deg=11.0),
        'probe_r092_pole': eval_thin_pole(resolve_prog, 31, 0.92, 1.00, 284.0, 0.0, 1.5, z_bg=150.0, fov_deg=60.0),
        'probe_r092_ridge': eval_thin_pole(resolve_prog, 31, 0.92, 1.00, 284.0, 0.0, 32.0, z_bg=150.0, fov_deg=60.0),
        'm6_r045_pole': eval_thin_pole(resolve_prog, 31, 0.45, 1.20, 284.0, 0.0, 1.5, mode_name='promoted-m6'),
        'm6_r0125_ridge': eval_thin_pole(resolve_prog, 31, 0.125, 1.25, 60.0, 0.0, 32.0, z_bg=960.0, fov_deg=11.0, mode_name='promoted-m6'),
        'm6_r092_ridge': eval_thin_pole(resolve_prog, 31, 0.92, 1.00, 284.0, 0.0, 32.0, z_bg=150.0, fov_deg=60.0, mode_name='promoted-m6'),
        'flipped_neg_control': eval_thin_pole(flipped_prog, 31, 0.45, 1.20, 284.0, 0.0, 1.5),
    }
    for k, val in thin_pole.items():
        if k == 'flipped_neg_control':
            assert val >= 20.0, f'Flipped parDir negative control did not fail as expected: {val}'
        else:
            assert val <= 1.0, f'adaptive-probe-120 failed cached-occluder trail gate ({k}): {val}'

    grazing_vertical = {
        'motion_vert150': eval_grazing_vertical('adaptive-motion-120'),
        'probe_vert150': eval_grazing_vertical('adaptive-probe-120'),
        'm6_vert150': eval_grazing_vertical('promoted-m6'),
    }
    assert grazing_vertical['motion_vert150']['delta'] <= -10.0, (
        f'Grazing vertical fidelity gate failed on dev.28: {grazing_vertical}')
    for gk in ('probe_vert150', 'm6_vert150'):
        assert grazing_vertical[gk]['delta'] >= grazing_vertical['motion_vert150']['delta'] + 8.0 \
            and abs(grazing_vertical[gk]['delta']) <= 4.5, (
            f'adaptive-probe-120 / promoted-m6 failed 3.5deg grazing vertical-flight gate ({gk}): {grazing_vertical}')

    print(f"  [probe diag] strafe snow: motion@1.0={strafe_snow['motion_par100']['delta']:+.1f} "
          f"probe@0.35/1.0/1.8={strafe_snow['probe_par035']['delta']:+.1f}/"
          f"{strafe_snow['probe_par100']['delta']:+.1f}/{strafe_snow['probe_par180']['delta']:+.1f} "
          f"| occluder max={max(v for k, v in thin_pole.items() if k != 'flipped_neg_control'):.2f} "
          f"negCtrl={thin_pole['flipped_neg_control']:.1f} "
          f"| grazingVert motion={grazing_vertical['motion_vert150']['delta']:+.1f} "
          f"probe={grazing_vertical['probe_vert150']['delta']:+.1f}", flush=True)

    return dict(
        status='pass',
        geometry=sc_snow['measured'],
        ref_16v32_rmse_255=round(ref_conv_rmse, 4),
        modes=modes,
        strafe_snow=strafe_snow,
        thin_pole=thin_pole,
        grazing_vertical=grazing_vertical,
    )


# ---- CLI & reporting ---------------------------------------------------------------------------

def git_build_id():
    try:
        sha = subprocess.check_output(['git', 'rev-parse', '--short', 'HEAD'],
                                      cwd=REPO_ROOT, text=True).strip()
        dirty = subprocess.check_output(['git', 'status', '--porcelain'],
                                        cwd=REPO_ROOT, text=True).strip()
        return sha + ('-dirty' if dirty else '')
    except Exception:
        return 'unknown'


def write_perspective_csv(path: Path, metadata: dict, persp_results: dict):
    path.parent.mkdir(parents=True, exist_ok=True)
    fields = [
        'build', 'split', 'control', 'scenario', 'window',
        'history_rmse', 'display_rmse', 'temporal_rms', 'aligned_temporal_rms',
        'max_channel_hist', 'max_channel_disp', 'grad_contrast_pct', 'flat_rmse',
        'line_survival_pct', 'overshoot_bright', 'overshoot_dark', 'composite_ref_rmse',
    ]
    with path.open('w', newline='', encoding='utf-8') as fh:
        w = csv.DictWriter(fh, fieldnames=fields)
        w.writeheader()
        for split_name, split_data in persp_results.items():
            for cname, scens in split_data['controls'].items():
                for sname, windows in scens.items():
                    for wname, metrics in windows.items():
                        if not isinstance(metrics, dict) or 'display_rmse' not in metrics:
                            continue
                        row = {'build': metadata['build'], 'split': split_name,
                               'control': cname, 'scenario': sname, 'window': wname}
                        for k in fields[5:]:
                            row[k] = round(metrics.get(k, 0.0), 4)
                        w.writerow(row)


def main():
    parser = argparse.ArgumentParser(description='Distant anti-aliasing offline OpenGL check harness (M0.1 & M0.2)')
    parser.add_argument('--game', type=Path, default=Path(os.environ.get('APPDATA', '')) / 'Vintagestory',
                        help='Vintage Story installation directory containing Lib/glfw3.dll')
    parser.add_argument('--capture', type=Path, default=DEFAULT_CAPTURE,
                        help='Optional 1920x1080 RGBA32F terrain capture (.f32)')
    parser.add_argument('--out', type=Path, default=None,
                        help='Optional local directory to write JSON, CSV and native-pixel PNG crops')
    parser.add_argument('--suite', type=str, default='all',
                        help='Comma-separated subset: parity,legacy,perspective,fp16,contamination,controls,m4,moire or all')
    parser.add_argument('--split', type=str, default='all', choices=['tune', 'eval', 'all'],
                        help='Perspective scene split to run')
    args = parser.parse_args()

    suites = {'parity', 'legacy', 'perspective', 'fp16', 'contamination', 'controls', 'm4', 'moire'} if args.suite == 'all' else {
        s.strip() for s in args.suite.split(',') if s.strip()}

    gl = TaaGL(args.game)
    try:
        resolve_prog, composite_prog, sources, shader_hashes = load_production_shaders(gl)
        scene_prog = gl.program(sources['resolve.vsh'], PERSPECTIVE_SCENE_FSH)

        report = {
            'metadata': {
                'build': git_build_id(),
                'game_dir': str(args.game),
                'shader_hashes': shader_hashes,
                'percentile_convention': PERCENTILE_CONVENTION,
                'tolerances': {
                    'rerun': RERUN_TOLERANCE,
                    'legacy_rmse': LEGACY_RMSE_TOLERANCE,
                    'legacy_contrast': LEGACY_CONTRAST_TOLERANCE,
                    'ref_convergence': REF_CONVERGENCE_TOLERANCE,
                },
            },
            'results': {},
        }

        if 'parity' in suites:
            res = run_parity_suite(gl, resolve_prog, composite_prog, scene_prog)
            report['results']['parity'] = res
            print(f"[PASS] parity: alpha_diff={res['max_alpha_diff']} depth_diff={res['max_depth_diff']} "
                  f"unowned_diff={res['max_unowned_rgb_diff']} ramp_err={res['max_ramp_err']:.5f} "
                  f"counts={res['counts']}", flush=True)

        if 'legacy' in suites:
            res = run_legacy_suite(gl, resolve_prog, composite_prog, sources['resolve.vsh'], args.capture)
            report['results']['legacy'] = res
            sp = res['synthetic']['pan']
            print(f"[PASS] legacy (rerun_diff={res['rerun_diff']:.2e}, ground={res['ground_status']}):", flush=True)
            for cname in ('A', 'B', 'C'):
                g_str = ''
                if res['ground']:
                    gp = res['ground']['pan'][cname]
                    gc = res['ground']['creep'][cname]
                    g_str = (f" | ground creep_d={gc['pan']['delta']:.2f} pan_d={gp['pan']['delta']:.2f} "
                             f"pan_grad={gp['pan']['grad']:.0f}% held_err={gp['held']['err']:.2f}")
                print(f"       {cname}: synth pan_grad={sp[cname]['pan']['grad']:.0f}% "
                      f"stop_d={sp[cname]['stop']['delta']:.2f}{g_str}", flush=True)

        if 'perspective' in suites:
            splits = ['tune', 'eval'] if args.split == 'all' else [args.split]
            persp = {}
            for sp_name in splits:
                persp[sp_name] = run_perspective_suite(
                    gl, resolve_prog, composite_prog, scene_prog, split=sp_name, out_dir=args.out)
                print(f"[PASS] perspective ({sp_name}):", flush=True)
                for cname in ('A', 'B', 'B0', 'C'):
                    ps = persp[sp_name]['controls'][cname]['pan_stop']
                    rev = persp[sp_name]['controls'][cname]['reveal']['reveal_recovery']
                    print(f"       {cname}: pan hist={ps['pan']['history_rmse']:.2f} disp={ps['pan']['display_rmse']:.2f} "
                          f"temp={ps['pan']['temporal_rms']:.2f} grad={ps['pan']['grad_contrast_pct']:.0f}% "
                          f"line={ps['pan']['line_survival_pct']:.0f}% | "
                          f"settled hist={ps['settled']['history_rmse']:.2f} disp={ps['settled']['display_rmse']:.2f} "
                          f"comp(ref)={ps['settled']['composite_ref_rmse']:.2f} | "
                          f"reveal rec={rev['recovered_frames']}f peak={rev['peak_display_rmse']:.2f}", flush=True)
            report['results']['perspective'] = persp

        if 'fp16' in suites:
            res = run_fp16_suite(gl, resolve_prog, sources['resolve.vsh'])
            report['results']['fp16'] = res
            print('[PASS] fp16 RGBA16F latching (0.75->0.80 residual /255): '
                  f"60fps(0.99)={res['steps']['fps60_w0.99']['up_0.75_0.80']['abs_residual_255']:.2f}, "
                  f"240fps(0.99749)={res['steps']['fps240_scaled_w0.99749']['up_0.75_0.80']['abs_residual_255']:.2f}, "
                  f"1-1/64={res['steps']['ceiling_w0.984375']['up_0.75_0.80']['abs_residual_255']:.2f}, "
                  f"1-1/32={res['steps']['ceiling_w0.96875']['up_0.75_0.80']['abs_residual_255']:.2f}", flush=True)

        if 'contamination' in suites:
            res = run_contamination_suite(gl, resolve_prog, composite_prog, scene_prog)
            report['results']['contamination'] = res
            st, mv = res['stationary'], res['moving']
            print(f"[PASS] contamination (max ch err /255 adj to magenta vanilla): "
                  f"still hist={st['pre_composite_history_max_ch_255']:.2f} disp={st['post_composite_display_max_ch_255']:.2f} | "
                  f"moving hist={mv['pre_composite_history_max_ch_255']:.2f} disp={mv['post_composite_display_max_ch_255']:.2f}",
                  flush=True)

        if 'controls' in suites:
            res = run_negative_controls_and_convergence(gl, resolve_prog, composite_prog, scene_prog, sources['resolve.vsh'])
            report['results']['controls'] = res
            nc = res['negative_controls']
            rc = res['reference_convergence']
            print(f"[PASS] controls & convergence: B grad={nc['baseline_B']['grad_contrast_pct']:.0f}% "
                  f"blur={nc['blurred']['grad_contrast_pct']:.0f}% over={nc['oversharpened']['grad_contrast_pct']:.0f}% | "
                  f"ref 16v32 max_rmse={rc['max_rmse_255']:.4f}/255", flush=True)

        if 'm4' in suites:
            res = run_m4_suite(gl, resolve_prog, composite_prog, scene_prog, sources['resolve.vsh'])
            report['results']['m4'] = res
            hp = res['head_legacy_bit_parity']
            print(f"[PASS] m4 production shader: const_max_err={max(res['const_max_err_255'].values()):.6f}/255 | "
                  f"60fps={res['steps']['60fps']['up_75_80']:+.3f}/{res['steps']['60fps']['dn_80_75']:+.3f} "
                  f"round_only={res['steps']['60fps_round_only']['up_75_80']:+.3f}/{res['steps']['60fps_round_only']['dn_80_75']:+.3f} "
                  f"240fps={res['steps']['240fps']['up_75_80']:+.3f}/{res['steps']['240fps']['dn_80_75']:+.3f} | "
                  f"gpu_fast_100ms={res['gpu_fast_turn_100ms']} | "
                  f"partial_ramp_240fps={res['partial_ramp_240fps_share']} | "
                  f"head_parity={hp}", flush=True)

        if 'moire' in suites:
            res = run_moire_suite(gl, resolve_prog, composite_prog, sources['resolve.vsh'], out_dir=args.out)
            report['results']['moire'] = res
            g = res['geometry']
            print(f"[PASS] moire 3D staircase (period={g['period_px']}px, tread={g['tread_px']}px, "
                  f"f_top={g['top_coverage_frac']:.2f}, ref16v32={res['ref_16v32_rmse_255']:.4f}/255):", flush=True)
            for mname, md in res['modes'].items():
                pd = md['pitch']['display']
                ph = md['pitch']['history']
                yd = md['yaw']['display']
                gd = md['grass_pitch']['display']
                sd = md['stationary']['display']
                wr = md['walk_reveal']['reveal_age_rmse']
                print(f"       {mname:<15} | pitch disp band={pd['band_rms']:5.2f} peak={pd['spectral_peak']:5.2f} "
                      f"ripple={pd['aligned_ripple']:5.2f} bias={pd['signed_bias']:+6.2f} grain={pd['grain_rms']:5.2f} "
                      f"(hist band={ph['band_rms']:5.2f}) | yaw={yd['band_rms']:4.2f} grass={gd['band_rms']:4.2f} "
                      f"still={sd['band_rms']:4.2f} | cliff={pd['cliff_grad_pct']:5.1f}% rev1={wr['age_1']:5.2f}",
                      flush=True)

        if args.out is not None:
            args.out.mkdir(parents=True, exist_ok=True)
            (args.out / 'report.json').write_text(json.dumps(report, indent=2), encoding='utf-8')
            if 'perspective' in report['results']:
                write_perspective_csv(args.out / 'perspective.csv', report['metadata'], report['results']['perspective'])
            print(f"Wrote local report to {args.out}", flush=True)
    finally:
        gl.close()


if __name__ == '__main__':
    main()
