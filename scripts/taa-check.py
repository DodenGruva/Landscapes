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
    return dict(status='pass', stationary=stationary, moving=moving)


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

    # 5) Direct HEAD-vs-updated bit-exact current/trial (adaptiveFlags=0) GPU parity over 48 pan-and-stop frames
    head_parity = {'status': 'skipped (not a git repo)'}
    try:
        head_fsh = subprocess.check_output(
            ['git', 'show', 'HEAD:VintageHorizons/assets/dodenslandscapes/shaders/lodtaaresolve.fsh'],
            cwd=REPO_ROOT, text=True)
    except Exception:
        head_fsh = None
    if head_fsh:
        head_prog = gl.program(vsh_src, head_fsh)
        pw, ph = 96, 72
        tp = gl.make_primary_targets(pw, ph)
        hist_head = [gl.make_fbo_color(pw, ph, 1, GL_RGBA16F, GL_LINEAR) for _ in range(2)]
        hist_new = [gl.make_fbo_color(pw, ph, 1, GL_RGBA16F, GL_LINEAR) for _ in range(2)]
        p_proj = mat4_perspective(60.0, pw / float(ph), 0.1, 8192.0)
        p_inv_proj = mat4_inv(p_proj)
        p_bscale = block_scale(ph, p_proj[5])
        prev_vp = None
        yaw = 0.0
        cur = 0
        diff_frames = 0
        max_bit_diff = 0.0
        for f in range(48):
            if f < 24:
                yaw += 0.0025
            vw = mat4_view_yaw_pitch(yaw, 0.0)
            ivw = mat4_inv(vw)
            vp = mat4_mul(p_proj, vw)
            stillness_v = stillness_value(max(0, f - 23))
            jx, jy = jitter_pixels(f)
            common = dict(
                invProjection=p_inv_proj, invView=ivw, viewProjection=vp,
                camPos=(0.0, 0.0, 0.0), resolution=(float(pw), float(ph)),
                blockScale=p_bscale, startPixels=12.2, fullPixels=6.1,
                projectionA=p_proj[10], projectionB=p_proj[14],
                refSamples=16, lightScale=1.0, pillarX=-2000.0,
                saturatedVanilla=0, lineWidth=4.6, ridgeSlope=0.08, leafSeed=42, nearRampBias=0.0,
            )
            gl.draw(scene_prog, tp['primary_fb'], (pw, ph), depth_test=False, depth_mask=True,
                    jitterPx=(0.0, 0.0), passMode=0, **common)
            gl.blit_depth(tp['primary_fb'], tp['before_fb'], pw, ph)
            gl.draw(scene_prog, tp['primary_fb'], (pw, ph), depth_test=True, depth_mask=True,
                    jitterPx=(jx * 0.5, jy * 0.5), passMode=1, **common)
            nxt = cur ^ 1
            base_u = dict(
                invProjection=p_inv_proj, invView=ivw, prevViewProjection=prev_vp if prev_vp else vp,
                cameraDelta=(0.0, 0.0, 0.0), projectionA=p_proj[10], projectionB=p_proj[14],
                blockScale=p_bscale, startPixels=12.2, fullPixels=6.1,
                feedback=DEFAULT_FEEDBACK, stillFeedback=DEFAULT_STILL_FEEDBACK,
                stillMotion=STILL_MOTION_PX, movingMotion=MOVING_MOTION_PX,
                fastMotion=FAST_MOTION_PX, fastShare=FAST_SHARE,
                stillness=float(stillness_v), clipWidth=DEFAULT_CLIP, historyValid=1 if f > 0 else 0,
            )
            gl.draw(head_prog, hist_head[nxt][0], (pw, ph),
                    inputs=dict(sceneColor=tp['color_tex'], sceneDepth=tp['depth_tex'],
                                beforeDepth=tp['before_depth_tex'], history=hist_head[cur][1][0]),
                    **base_u)
            gl.draw(resolve_prog, hist_new[nxt][0], (pw, ph),
                    inputs=dict(sceneColor=tp['color_tex'], sceneDepth=tp['depth_tex'],
                                beforeDepth=tp['before_depth_tex'], history=hist_new[cur][1][0]),
                    **base_u, **LEGACY_M4_UNIFORMS)
            a = gl.read_rgba(hist_head[nxt][0], pw, ph)
            b = gl.read_rgba(hist_new[nxt][0], pw, ph)
            f_max = max(abs(x - y) for x, y in zip(a, b))
            if f_max > 0.0:
                diff_frames += 1
                max_bit_diff = max(max_bit_diff, f_max)
            prev_vp = vp
            cur = nxt
        assert diff_frames == 0 and max_bit_diff == 0.0, (
            f'Legacy adaptiveFlags=0 diverged from HEAD: {diff_frames}/48 frames differed, max_diff={max_bit_diff}')
        head_parity = dict(status='pass', frames=48, diff_frames=diff_frames, max_abs_diff=max_bit_diff)

    return dict(
        status='pass',
        const_max_err_255=const_max_err,
        steps=steps_out,
        gpu_fast_turn_100ms=gpu_fast_turn,
        partial_ramp_240fps_share=dict(measured=round(measured_share, 4), expected=round(expected_share, 4)),
        head_legacy_bit_parity=head_parity,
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
                        help='Comma-separated subset: parity,legacy,perspective,fp16,contamination,controls,m4 or all')
    parser.add_argument('--split', type=str, default='all', choices=['tune', 'eval', 'all'],
                        help='Perspective scene split to run')
    args = parser.parse_args()

    suites = {'parity', 'legacy', 'perspective', 'fp16', 'contamination', 'controls', 'm4'} if args.suite == 'all' else {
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
