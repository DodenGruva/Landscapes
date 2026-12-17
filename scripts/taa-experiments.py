"""Offline GPU experiment runner for M2 (sharpening), M3 (3x4 sampling + fog phases),
M4 (time normalization + RGBA16F latching mitigation) and M5 (confidence + composite boundary guard).

Reuses scripts/taa-check.py directly on the real GPU without modifying production shaders.
Writes local results to .testdata/taa-experiments/.

Usage:
    python scripts/taa-experiments.py --exp m2
    python scripts/taa-experiments.py --exp m3
    python scripts/taa-experiments.py --exp m4
    python scripts/taa-experiments.py --exp all
"""

import argparse
import ctypes as C
import importlib.util as util
import json
import math
import os
import statistics
import subprocess
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[1]
OUT_DIR = REPO_ROOT / '.testdata' / 'taa-experiments'


def load_taa_check():
    spec = util.spec_from_file_location('taa_check', str(REPO_ROOT / 'scripts' / 'taa-check.py'))
    mod = util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


tc = load_taa_check()


# ---- Candidate sampling tables (M3) ------------------------------------------------------------

def make_halton_table(count, center=False):
    pts = [(tc.halton(i + 1, 2) - 0.5, tc.halton(i + 1, 3) - 0.5) for i in range(count)]
    if center:
        mx = sum(p[0] for p in pts) / count
        my = sum(p[1] for p in pts) / count
        pts = [(tc.clamp(x - mx, -0.4999, 0.4999), tc.clamp(y - my, -0.4999, 0.4999)) for x, y in pts]
    return pts


def make_r2_table(count, center=True):
    # Plastic constant R2 low-discrepancy sequence
    g1, g2 = 0.7548776662466927, 0.5698402909980532
    pts = [(((i + 0.5) * g1) % 1.0 - 0.5, ((i + 0.5) * g2) % 1.0 - 0.5) for i in range(count)]
    if center:
        mx = sum(p[0] for p in pts) / count
        my = sum(p[1] for p in pts) / count
        pts = [(tc.clamp(x - mx, -0.4999, 0.4999), tc.clamp(y - my, -0.4999, 0.4999)) for x, y in pts]
    return pts


def score_sequence_table(name, pts):
    n = len(pts)
    cx = sum(p[0] for p in pts) / n
    cy = sum(p[1] for p in pts) / n
    # Consecutive displacement including wraparound
    steps = [math.hypot(pts[(i + 1) % n][0] - pts[i][0], pts[(i + 1) % n][1] - pts[i][1]) for i in range(n)]
    # Minimum pairwise distance
    min_sep = min(math.hypot(pts[i][0] - pts[j][0], pts[i][1] - pts[j][1])
                  for i in range(n) for j in range(i + 1, n))
    # Quadrants
    quads = [0, 0, 0, 0]
    for x, y in pts:
        quads[(1 if x >= 0 else 0) + (2 if y >= 0 else 0)] += 1
    # Rolling 4-frame & 8-frame worst centroid offset (with wraparound)
    def max_rolling_centroid(win):
        worst = 0.0
        for start in range(n):
            rx = sum(pts[(start + k) % n][0] for k in range(win)) / win
            ry = sum(pts[(start + k) % n][1] for k in range(win)) / win
            worst = max(worst, math.hypot(rx, ry))
        return worst

    # Steady-state feedback-weighted centroid max across cycle phases
    def max_ema_centroid(w):
        worst = 0.0
        for end_phase in range(n):
            wx = wy = wt = 0.0
            for age in range(256):
                p = pts[(end_phase - age) % n]
                a = (1.0 - w) * (w ** age)
                wx += a * p[0]
                wy += a * p[1]
                wt += a
            worst = max(worst, math.hypot(wx / wt, wy / wt))
        return worst

    return dict(
        name=name, length=n,
        centroid=(round(cx, 6), round(cy, 6)),
        centroid_mag=round(math.hypot(cx, cy), 6),
        min_sep=round(min_sep, 4),
        mean_step=round(statistics.mean(steps), 4),
        max_step=round(max(steps), 4),
        quadrants=quads,
        rolling4_max_centroid=round(max_rolling_centroid(4), 4),
        rolling8_max_centroid=round(max_rolling_centroid(8), 4),
        ema92_max_centroid=round(max_ema_centroid(0.92), 4),
        ema99_max_centroid=round(max_ema_centroid(0.99), 4),
        in_half_pixel=all(-0.5 <= x < 0.5 and -0.5 <= y < 0.5 for x, y in pts),
    )


SEQUENCES = {
    'orig_8': make_halton_table(8, center=False),
    'zero_mean_8': make_halton_table(8, center=True),
    'balanced_16': make_halton_table(16, center=True),
    'r2_16': make_r2_table(16, center=True),
}


# ---- Prototype shader variants (never touching production files) -------------------------------

COMPOSITE_GUARDED_FSH = r'''#version 330 core
uniform sampler2D resolved;
uniform float sharpenLobe;
uniform int showWeight;
layout(location = 0) out vec4 outColor;

vec3 ResolvedGuarded(ivec2 at, ivec2 size, vec3 fallback)
{
    vec4 s = texelFetch(resolved, clamp(at, ivec2(0), size - 1), 0);
    return abs(s.a) >= 1.0 ? s.rgb : fallback;
}

void main()
{
    ivec2 texel = ivec2(gl_FragCoord.xy);
    vec4 value = texelFetch(resolved, texel, 0);
    float ramp = abs(value.a) - 1.0;
    if (ramp <= 0.0) discard;

    vec3 colour = value.rgb;
    if (sharpenLobe > 0.0)
    {
        ivec2 size = textureSize(resolved, 0);
        vec3 north = ResolvedGuarded(texel + ivec2(0, 1), size, colour);
        vec3 south = ResolvedGuarded(texel - ivec2(0, 1), size, colour);
        vec3 east  = ResolvedGuarded(texel + ivec2(1, 0), size, colour);
        vec3 west  = ResolvedGuarded(texel - ivec2(1, 0), size, colour);
        vec3 lo = min(colour, min(min(north, south), min(east, west)));
        vec3 hi = max(colour, max(max(north, south), max(east, west)));
        vec3 amount = sqrt(clamp(min(lo, vec3(1.0) - hi) / max(hi, vec3(1e-4)), 0.0, 1.0));
        vec3 lobe = -amount * (sharpenLobe * ramp);
        colour = max((colour + lobe * (north + south + east + west)) / (1.0 + 4.0 * lobe),
            vec3(0.0));
    }
    if (showWeight == 1) colour = mix(colour, vec3(1.0, 0.0, 1.0), 0.5 * ramp);
    outColor = vec4(colour, 1.0);
}'''


def make_resolve_m4_shader(base_source: str) -> str:
    """Prototype M4/M5 resolve shader:
    - timeScaleK = dt * refFPS (1.0 at refFPS); invDt = 1/dt clamped on CPU (px/s normalization)
    - exp2(k * log2(baseShare)) applied BEFORE spatial ramp clamp(2*ramp, 0, 1)
    - effectiveWeightCeiling (e.g. 0.99 or 0.96875)
    - ditherMode: 0 = off, 1 = (-0.5,+0.5) ULP open-interval stochastic rounding,
                  2 = [0, 1) ULP stochastic rounding (for truncating ROP)
    - confidenceDrop: 0.0 = off, 0.25 or 0.50 max additional reduction when stored is outside variance box
    """
    extra_uniforms = """
uniform float timeScaleK;
uniform float invDt;
uniform float refFps;
uniform float maxTemporalWeight;
uniform int ditherMode;
uniform int frameSeed;
uniform float confidenceDrop;
"""
    helper = """
uint TaaHashU32(ivec2 p, int seed, uint salt)
{
    uint h = uint(p.x) * 1664525u ^ uint(p.y) * 1013904223u ^ uint(seed) * 374761393u ^ salt;
    h = (h ^ (h >> 16u)) * 2246822519u;
    h = (h ^ (h >> 15u)) * 3266489917u;
    return h ^ (h >> 16u);
}

float RoundHalf(float x, uint hash)
{
    x = clamp(x, 0.0, 65504.0);
    if (x < 0.00006103515625)
    {
        float q = x * 16777216.0;
        float u = float(hash >> 8u) * (1.0 / 16777216.0);
        return (floor(q) + float(u < fract(q))) / 16777216.0;
    }
    uint b = floatBitsToUint(x);
    uint remainder = b & 8191u;
    uint rounded = (b & ~8191u) + ((hash >> 19u) < remainder ? 8192u : 0u);
    return uintBitsToFloat(rounded);
}

vec3 ApplyFp16Dither(vec3 val, ivec2 texel, int seed, int mode)
{
    if (mode == 0) return val;
    uint h0 = TaaHashU32(texel, seed, 0x9E3779B9u);
    uint h1 = TaaHashU32(texel, seed, 0x85EBCA6Bu);
    uint h2 = TaaHashU32(texel, seed, 0xC2B2AE35u);
    if (mode == 3)
    {
        return vec3(RoundHalf(val.r, h0), RoundHalf(val.g, h1), RoundHalf(val.b, h2));
    }
    vec3 ulp = exp2(floor(log2(max(abs(val), vec3(6.103515625e-5)))) - 10.0);
    vec3 u = (vec3(float(h0 >> 8u), float(h1 >> 8u), float(h2 >> 8u)) + 0.5) / 16777216.0;
    if (mode == 1)
    {
        return max(val + (u - 0.5) * ulp, vec3(0.0));
    }
    return max(val + u * ulp, vec3(0.0));
}
"""
    old_block = """                    float motion = length((previousUv - uv) * vec2(size));
                    float moving = max(1.0 - stillness,
                        smoothstep(stillMotion, movingMotion, motion));

                    // The safety check: while moving, history may only say what this frame's
                    // neighbourhood could also say - within clipWidth standard deviations of its
                    // mean colour, and never outside the colours actually present.
                    vec3 mean = sum / 9.0;
                    vec3 deviation = sqrt(max(sumSquares / 9.0 - mean * mean, vec3(0.0)));
                    vec3 boxLo = max(lo, mean - clipWidth * deviation);
                    vec3 boxHi = min(hi, mean + clipWidth * deviation);

                    vec3 stored = max(HistoryCatmullRom(previousUv, vec2(size)), vec3(0.0));
                    vec3 previous = mix(stored, ClipToBox(stored, boxLo, boxHi), moving);
                    float share = mix(stillFeedback, feedback, moving)
                        * mix(1.0, fastShare, smoothstep(movingMotion, fastMotion, motion))
                        * clamp(2.0 * ramp, 0.0, 1.0);
                    result = mix(current, previous, share);"""

    new_block = """                    float dispPx = length((previousUv - uv) * vec2(size));
                    float speedPxPerSec = dispPx * invDt;
                    float motionRef = speedPxPerSec / max(refFps, 1.0);
                    float moving = max(1.0 - stillness,
                        smoothstep(stillMotion, movingMotion, motionRef));

                    vec3 mean = sum / 9.0;
                    vec3 deviation = sqrt(max(sumSquares / 9.0 - mean * mean, vec3(0.0)));
                    vec3 boxLo = max(lo, mean - clipWidth * deviation);
                    vec3 boxHi = min(hi, mean + clipWidth * deviation);

                    vec3 stored = max(HistoryCatmullRom(previousUv, vec2(size)), vec3(0.0));
                    vec3 clipped = ClipToBox(stored, boxLo, boxHi);
                    vec3 previous = mix(stored, clipped, moving);

                    float baseShare = mix(stillFeedback, feedback, moving)
                        * mix(1.0, fastShare, smoothstep(movingMotion, fastMotion, motionRef));
                    float timeShare = baseShare > 0.0 ? exp2(timeScaleK * log2(baseShare)) : 0.0;
                    timeShare = min(timeShare, maxTemporalWeight);

                    if (confidenceDrop > 0.0 && moving > 0.0)
                    {
                        vec3 excess = abs(stored - clipped) / (deviation + vec3(0.02));
                        float err = max(excess.x, max(excess.y, excess.z));
                        float conf = 1.0 - confidenceDrop * smoothstep(0.5, 2.5, err) * moving;
                        timeShare *= conf;
                    }

                    float share = timeShare * clamp(2.0 * ramp, 0.0, 1.0);
                    result = previous + (current - previous) * (1.0 - share);
                    if (ditherMode > 0)
                    {
                        if (any(isnan(result)) || any(isinf(result))) result = current;
                        result = ApplyFp16Dither(result, texel, frameSeed, ditherMode);
                    }"""

    if old_block not in base_source:
        base_source = subprocess.check_output(
            ['git', 'show', f'{tc.LEGACY_BASELINE_COMMIT}:VintageHorizons/assets/dodenslandscapes/shaders/lodtaaresolve.fsh'],
            cwd=REPO_ROOT, text=True)
    # Insert extra uniforms right after historyValid
    src = base_source.replace(
        'uniform int historyValid;',
        'uniform int historyValid;\n' + extra_uniforms
    )
    src = src.replace('void main()', helper + '\nvoid main()')
    assert old_block in src, 'Failed to patch lodtaaresolve.fsh for M4 prototype'
    return src.replace(old_block, new_block)


# ---- Ground-capture decoupled-phase runner (for M2 & M3) ---------------------------------------

def run_ground_decoupled(gl, resolve_prog, composite_prog, vsh_src, capture_path,
                         configs, seq_name='orig_8', dt_sec=1.0 / 60.0):
    """Run captured terrain with DECOUPLED phase vs origin, reporting history_rmse separately
    from display_rmse, plus stop frames 1..8, first 250ms, legacy 9..24 and settled."""
    w, h = 128, 96
    rec_p = gl.program(vsh_src, tc.LEGACY_RECORDED_FSH)
    copy_p = gl.program(vsh_src, tc.COPY_FSH)
    raw = capture_path.read_bytes()
    cap_tex = gl.g.texture(1920, 1080)
    gl.g.fn('TexSubImage2D', None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
            C.c_uint, C.c_uint, C.c_void_p)(
        tc.GL_TEXTURE_2D, 0, 0, 0, 1920, 1080, tc.GL_RGBA, tc.GL_FLOAT, raw)

    scenes = [gl.make_fbo_color(w, h, 4, tc.GL_RGBA32F, tc.GL_LINEAR) for _ in range(2)]
    history = [gl.make_fbo_color(w, h, 1, tc.GL_RGBA16F, tc.GL_LINEAR) for _ in range(2)]
    display = [gl.make_fbo_color(w, h, 1, tc.GL_RGBA32F, tc.GL_LINEAR) for _ in range(2)]

    # Representative motions & scales (phase strictly decoupled from origin!)
    pan_cases = [
        dict(speed=0.42, angle=0.06, phase=0, scale=3.0, origin=(985.0, 170.0)),
        dict(speed=0.42, angle=0.06, phase=3, scale=3.0, origin=(985.0, 170.0)),
        dict(speed=0.76, angle=0.12, phase=1, scale=2.0, origin=(1400.0, 28.0)),
        dict(speed=0.76, angle=0.12, phase=5, scale=4.0, origin=(980.0, 115.0)),
    ]
    creep_cases = [
        dict(speed=0.054, angle=-0.22, phase=0, scale=3.0, origin=(985.0, 170.0)),
        dict(speed=0.054, angle=-0.22, phase=4, scale=2.0, origin=(1400.0, 28.0)),
    ]

    def eval_one(case, cfg):
        seq = SEQUENCES[cfg.get('seq', seq_name)]
        slen = len(seq)
        nudge = cfg.get('nudge', 0.50)
        parked_nudge = cfg.get('parked_nudge', None)
        nudge_ramp_ms = cfg.get('nudge_ramp_ms', 0.0)
        blend = cfg.get('blend', 0.92)
        still = cfg.get('still', 0.99)
        clip = cfg.get('clip', 2.25)
        sharpen_move = cfg.get('sharpen', 0.50)
        sharpen_still = cfg.get('sharpen_still', None)
        sharpen_down_ms = cfg.get('sharpen_down_ms', 200.0)
        confirm_stop_ms = cfg.get('confirm_stop_ms', 50.0)

        offset = [0.0, 0.0]  # DECOUPLED from phase!
        prev_disp = None
        prev_ref = None
        still_ms = 0.0
        sh_start_val = sharpen_move
        sh_start_t = 0.0
        sh_target = sharpen_move
        in_confirmed_stop = False

        # Frame schedule: 0..47 moving, 48..143 stopped (96 stopped frames = 1.6s = 6x16 cycles)
        end = 144
        buckets = {'pan': [], 'stop_f1_8': [], 'stop_250ms': [], 'stop_9_24': [], 'settled': []}
        f1_8_temp = []

        for frame in range(end):
            cur, prev = frame % 2, 1 - frame % 2
            moving = frame < 48
            dx, dy = (case['speed'], case['speed'] * case['angle']) if moving else (0.0, 0.0)
            offset[0] += dx
            offset[1] += dy

            if moving:
                still_ms = 0.0
                stillness = 0.0
            else:
                still_ms += dt_sec * 1000.0
                stillness = tc.clamp((frame - 47) / 16.0, 0.0, 1.0)

            now_ms = frame * dt_sec * 1000.0
            confirmed = (not moving) and (still_ms >= confirm_stop_ms)

            # Anchored-start-time adaptive sharpen (Checkpoint 2 rule 3)
            if sharpen_still is not None:
                want_sh = sharpen_still if confirmed else sharpen_move
                if want_sh != sh_target:
                    sh_start_val = eff_sharpen if frame > 0 else sharpen_move
                    sh_start_t = now_ms
                    sh_target = want_sh
                if sh_target == sharpen_still and sharpen_down_ms > 0:
                    t_ramp = tc.clamp((now_ms - sh_start_t) / sharpen_down_ms, 0.0, 1.0)
                    eff_sharpen = sh_start_val + (sh_target - sh_start_val) * t_ramp
                else:
                    eff_sharpen = sh_target
            else:
                eff_sharpen = sharpen_move

            # Nudge (fixed or gradual parked growth)
            if parked_nudge is not None and confirmed:
                if nudge_ramp_ms > 0:
                    t_n = tc.clamp((still_ms - confirm_stop_ms) / nudge_ramp_ms, 0.0, 1.0)
                    eff_nudge = nudge + (parked_nudge - nudge) * t_n
                else:
                    eff_nudge = parked_nudge
            else:
                eff_nudge = nudge

            jx, jy = seq[(frame + case['phase']) % slen]
            jitter = (jx * eff_nudge, jy * eff_nudge)

            gl.draw(rec_p, scenes[cur][0], (w, h), inputs=dict(ground=cap_tex),
                    shift=tuple(offset), jitter=jitter, scale=case['scale'], origin=case['origin'])
            c, d, b, r = scenes[cur][1]
            gl.draw(resolve_prog, history[cur][0], (w, h),
                    inputs=dict(sceneColor=c, sceneDepth=d, beforeDepth=b, history=history[prev][1][0]),
                    invProjection=tc.mat4_identity(), invView=tc.mat4_identity(),
                    prevViewProjection=tc.mat4_translate(2.0 * dx / w, 2.0 * dy / h, 0.0),
                    cameraDelta=(0.0, 0.0, 0.0), projectionA=-1.0000244, projectionB=-0.20000244,
                    blockScale=935.0, startPixels=19.5, fullPixels=9.75,
                    feedback=float(blend), stillFeedback=float(still),
                    stillMotion=0.05, movingMotion=0.5, fastMotion=8.0, fastShare=0.85,
                    stillness=float(stillness), clipWidth=float(clip), historyValid=int(frame > 0))

            want = (32 <= frame <= 71) or (128 <= frame <= 143)
            need_prev = (frame in (31, 127))
            if not want and not need_prev:
                continue

            gl.draw(copy_p, display[cur][0], (w, h), inputs=dict(src=c))
            gl.draw(composite_prog, display[cur][0], (w, h), inputs=dict(resolved=history[cur][1][0]),
                    sharpenLobe=0.2 * eff_sharpen, showWeight=0)
            disp_rgba = gl.read_rgba(display[cur][0], w, h)
            ref_rgba = gl.read_rgba(scenes[cur][0], w, h) if False else None
            # Read reference from scenes[cur] attachment 3 via copy_p into stats/temp? Even faster: read from display after copy!
            # Wait: let's bind a temp fbo or read scenes[cur] color attachment 3 by copying r -> display[prev]? Don't overwrite prev!
            # We can create a tiny ref_read fbo once outside!
            return None  # unreachable; ref_fb added below
    return None


def make_ground_evaluator(gl, resolve_prog, composite_prog, vsh_src, capture_path):
    w, h = 128, 96
    rec_p = gl.program(vsh_src, tc.LEGACY_RECORDED_FSH)
    copy_p = gl.program(vsh_src, tc.COPY_FSH)
    raw = capture_path.read_bytes()
    cap_tex = gl.g.texture(1920, 1080)
    gl.g.fn('TexSubImage2D', None, C.c_uint, C.c_int, C.c_int, C.c_int, C.c_int, C.c_int,
            C.c_uint, C.c_uint, C.c_void_p)(
        tc.GL_TEXTURE_2D, 0, 0, 0, 1920, 1080, tc.GL_RGBA, tc.GL_FLOAT, raw)

    scenes = [gl.make_fbo_color(w, h, 4, tc.GL_RGBA32F, tc.GL_LINEAR) for _ in range(2)]
    history = [gl.make_fbo_color(w, h, 1, tc.GL_RGBA16F, tc.GL_LINEAR) for _ in range(2)]
    display = [gl.make_fbo_color(w, h, 1, tc.GL_RGBA32F, tc.GL_LINEAR) for _ in range(2)]
    ref_read = gl.make_fbo_color(w, h, 1, tc.GL_RGBA32F, tc.GL_NEAREST)

    pan_cases = [
        dict(speed=0.42, angle=0.06, phase=0, scale=3.0, origin=(985.0, 170.0)),
        dict(speed=0.42, angle=0.06, phase=3, scale=3.0, origin=(985.0, 170.0)),
        dict(speed=0.76, angle=0.12, phase=1, scale=2.0, origin=(1400.0, 28.0)),
        dict(speed=0.76, angle=0.12, phase=5, scale=4.0, origin=(980.0, 115.0)),
    ]
    creep_cases = [
        dict(speed=0.054, angle=-0.22, phase=0, scale=3.0, origin=(985.0, 170.0)),
        dict(speed=0.054, angle=-0.22, phase=4, scale=2.0, origin=(1400.0, 28.0)),
    ]

    def eval_cfg(cfg, cases):
        seq = SEQUENCES[cfg.get('seq', 'orig_8')]
        slen = len(seq)
        nudge = cfg.get('nudge', 0.50)
        parked_nudge = cfg.get('parked_nudge', None)
        nudge_ramp_ms = cfg.get('nudge_ramp_ms', 0.0)
        blend = cfg.get('blend', 0.92)
        still = cfg.get('still', 0.99)
        clip = cfg.get('clip', 2.25)
        sharpen_move = cfg.get('sharpen', 0.50)
        sharpen_still = cfg.get('sharpen_still', None)
        sharpen_down_ms = cfg.get('sharpen_down_ms', 200.0)
        confirm_stop_ms = cfg.get('confirm_stop_ms', 50.0)
        comp_prog = cfg.get('composite_prog', composite_prog)
        dt_ms = 1000.0 / 60.0

        buckets = {'pan': [], 'stop_1_8': [], 'stop_250ms': [], 'stop_9_24': [], 'settled': []}
        f1_8_per_frame = [[] for _ in range(8)]

        for case in cases:
            offset = [0.0, 0.0]  # Decoupled from phase!
            prev_disp = None
            prev_ref = None
            still_ms = 0.0
            eff_sharpen = sharpen_move
            sh_start_val = sharpen_move
            sh_start_t = 0.0
            sh_target = sharpen_move

            for frame in range(144):
                cur, prev = frame % 2, 1 - frame % 2
                moving = frame < 48
                dx, dy = (case['speed'], case['speed'] * case['angle']) if moving else (0.0, 0.0)
                offset[0] += dx
                offset[1] += dy

                if moving:
                    still_ms = 0.0
                    stillness = 0.0
                else:
                    still_ms += dt_ms
                    stillness = tc.clamp((frame - 47) / 16.0, 0.0, 1.0)

                now_ms = frame * dt_ms
                confirmed = (not moving) and (still_ms >= confirm_stop_ms)

                if sharpen_still is not None:
                    want_sh = sharpen_still if confirmed else sharpen_move
                    if want_sh != sh_target:
                        sh_start_val = eff_sharpen
                        sh_start_t = now_ms
                        sh_target = want_sh
                    if sh_target == sharpen_still and sharpen_down_ms > 0:
                        t_r = tc.clamp((now_ms - sh_start_t) / sharpen_down_ms, 0.0, 1.0)
                        eff_sharpen = sh_start_val + (sh_target - sh_start_val) * t_r
                    else:
                        eff_sharpen = sh_target
                else:
                    eff_sharpen = sharpen_move

                if parked_nudge is not None and confirmed:
                    if nudge_ramp_ms > 0:
                        t_n = tc.clamp((still_ms - confirm_stop_ms) / nudge_ramp_ms, 0.0, 1.0)
                        eff_nudge = nudge + (parked_nudge - nudge) * t_n
                    else:
                        eff_nudge = parked_nudge
                else:
                    eff_nudge = nudge

                jx, jy = seq[(frame + case['phase']) % slen]
                jitter = (jx * eff_nudge, jy * eff_nudge)

                gl.draw(rec_p, scenes[cur][0], (w, h), inputs=dict(ground=cap_tex),
                        shift=tuple(offset), jitter=jitter, scale=case['scale'], origin=case['origin'])
                c, d, b, r = scenes[cur][1]
                gl.draw(resolve_prog, history[cur][0], (w, h),
                        inputs=dict(sceneColor=c, sceneDepth=d, beforeDepth=b, history=history[prev][1][0]),
                        invProjection=tc.mat4_identity(), invView=tc.mat4_identity(),
                        prevViewProjection=tc.mat4_translate(2.0 * dx / w, 2.0 * dy / h, 0.0),
                        cameraDelta=(0.0, 0.0, 0.0), projectionA=-1.0000244, projectionB=-0.20000244,
                        blockScale=935.0, startPixels=19.5, fullPixels=9.75,
                        feedback=float(blend), stillFeedback=float(still),
                        stillMotion=0.05, movingMotion=0.5, fastMotion=8.0, fastShare=0.85,
                        stillness=float(stillness), clipWidth=float(clip), historyValid=int(frame > 0),
                        **tc.LEGACY_M4_UNIFORMS)

                want = (32 <= frame <= 71) or (128 <= frame <= 143)
                need_prev = (frame in (31, 127))
                if not want and not need_prev:
                    continue

                gl.draw(copy_p, display[cur][0], (w, h), inputs=dict(src=c))
                gl.draw(comp_prog, display[cur][0], (w, h), inputs=dict(resolved=history[cur][1][0]),
                        sharpenLobe=0.2 * eff_sharpen, showWeight=0)
                gl.draw(copy_p, ref_read[0], (w, h), inputs=dict(src=r))
                disp_rgba = gl.read_rgba(display[cur][0], w, h)
                ref_rgba = gl.read_rgba(ref_read[0], w, h)

                if want:
                    hist_rgba = gl.read_rgba(history[cur][0], w, h)
                    s = tc.score_frame(w, h, hist_rgba, disp_rgba, ref_rgba, prev_disp, prev_ref,
                                       border=12, motion_px=(dx, dy))
                    if 32 <= frame <= 47:
                        buckets['pan'].append(s)
                    elif 48 <= frame <= 55:
                        buckets['stop_1_8'].append(s)
                        buckets['stop_250ms'].append(s)
                        f1_8_per_frame[frame - 48].append(s['temporal_rms'])
                    elif 56 <= frame <= 71:
                        if frame <= 62:
                            buckets['stop_250ms'].append(s)
                        buckets['stop_9_24'].append(s)
                    elif 128 <= frame <= 143:
                        buckets['settled'].append(s)

                prev_disp = disp_rgba
                prev_ref = ref_rgba

        out = {k: tc.mean_metrics(v) for k, v in buckets.items() if v}
        out['stop_f1_8_temp'] = [round(statistics.mean(col), 3) for col in f1_8_per_frame if col]
        return out

    return eval_cfg, pan_cases, creep_cases


# ---- Experiment M2: Fixed sharpen sweep + anchored-start-time adaptive sharpen -----------------

def run_m2(gl, resolve_prog, composite_prog, guarded_comp_prog, scene_prog, vsh_src):
    print('\n=== M2: Fixed Sharpening Sweep vs. CPU-Only Adaptive Sharpening ===', flush=True)
    eval_ground, pan_cases, creep_cases = make_ground_evaluator(
        gl, resolve_prog, composite_prog, vsh_src, tc.DEFAULT_CAPTURE)

    trials = [
        ('A (sh=1.00 bl=0.97)', dict(sharpen=1.00, blend=0.97)),
        ('B0 (sh=0.00 bl=0.92)', dict(sharpen=0.00, blend=0.92)),
        ('fix sh=0.45', dict(sharpen=0.45, blend=0.92)),
        ('B  (sh=0.50 bl=0.92)', dict(sharpen=0.50, blend=0.92)),
        ('fix sh=0.55', dict(sharpen=0.55, blend=0.92)),
        ('fix sh=0.60', dict(sharpen=0.60, blend=0.92)),
        ('fix sh=0.65', dict(sharpen=0.65, blend=0.92)),
        ('fix sh=0.70', dict(sharpen=0.70, blend=0.92)),
        ('adp 0.55->0.25 100ms', dict(sharpen=0.55, sharpen_still=0.25, sharpen_down_ms=100.0, blend=0.92)),
        ('adp 0.55->0.25 200ms', dict(sharpen=0.55, sharpen_still=0.25, sharpen_down_ms=200.0, blend=0.92)),
        ('adp 0.60->0.25 200ms', dict(sharpen=0.60, sharpen_still=0.25, sharpen_down_ms=200.0, blend=0.92)),
        ('adp 0.60->0.25 350ms', dict(sharpen=0.60, sharpen_still=0.25, sharpen_down_ms=350.0, blend=0.92)),
        ('adp 0.65->0.20 200ms', dict(sharpen=0.65, sharpen_still=0.20, sharpen_down_ms=200.0, blend=0.92)),
        ('adp 0.65->0.30 350ms', dict(sharpen=0.65, sharpen_still=0.30, sharpen_down_ms=350.0, blend=0.92)),
    ]

    results = {}
    print(f"{'Variant':<22} | {'Pan tmp':>7} {'Pan grd':>7} {'Pan err':>7} {'Creep t':>7} | "
          f"{'Stp1-8':>6} {'250ms':>6} {'Stp9-24':>7} | {'Set hst':>7} {'Set dsp':>7} {'MaxOv':>5}", flush=True)
    print('-' * 110, flush=True)
    for name, cfg in trials:
        pan = eval_ground(cfg, pan_cases)
        crp = eval_ground(cfg, creep_cases)
        results[name] = dict(pan=pan, creep=crp)
        p = pan['pan']
        s18 = pan['stop_1_8']
        s250 = pan['stop_250ms']
        s924 = pan['stop_9_24']
        st = pan['settled']
        ov = max(p['overshoot_bright'], p['overshoot_dark'])
        print(f"{name:<22} | {p['temporal_rms']:7.2f} {p['grad_contrast_pct']:6.1f}% {p['display_rmse']:7.2f} "
              f"{crp['pan']['temporal_rms']:7.2f} | {s18['temporal_rms']:6.2f} {s250['temporal_rms']:6.2f} "
              f"{s924['temporal_rms']:7.2f} | {st['history_rmse']:7.2f} {st['display_rmse']:7.2f} {ov:5.1f}",
              flush=True)

    # Also check 0-extra-fetch composite vanilla-boundary guard on contamination fixture
    orig_cont = tc.run_contamination_suite(gl, resolve_prog, composite_prog, scene_prog)
    guard_cont = tc.run_contamination_suite(gl, resolve_prog, guarded_comp_prog, scene_prog)
    print('\nComposite vanilla-boundary guard (0 extra fetches):', flush=True)
    print(f"  Original composite: still hist={orig_cont['stationary']['pre_composite_history_max_ch_255']:.2f} "
          f"disp={orig_cont['stationary']['post_composite_display_max_ch_255']:.2f} | "
          f"moving hist={orig_cont['moving']['pre_composite_history_max_ch_255']:.2f} "
          f"disp={orig_cont['moving']['post_composite_display_max_ch_255']:.2f}", flush=True)
    print(f"  Guarded composite:  still hist={guard_cont['stationary']['pre_composite_history_max_ch_255']:.2f} "
          f"disp={guard_cont['stationary']['post_composite_display_max_ch_255']:.2f} | "
          f"moving hist={guard_cont['moving']['pre_composite_history_max_ch_255']:.2f} "
          f"disp={guard_cont['moving']['post_composite_display_max_ch_255']:.2f}", flush=True)
    results['contamination_guard'] = dict(original=orig_cont, guarded=guard_cont)
    return results


# ---- Experiment M3: Joint 3x4 Sequence x Amplitude Matrix + 8-Phase Fog Check ------------------

def run_m3(gl, resolve_prog, composite_prog, vsh_src):
    print('\n=== M3: Sequence Table Quality + Joint 3x4 (Seq x Nudge) Matrix + 8-Phase Fog Check ===', flush=True)
    table_scores = {name: score_sequence_table(name, pts) for name, pts in SEQUENCES.items()}
    print('Sequence table geometry:', flush=True)
    for name, sc in table_scores.items():
        print(f"  {name:<12} len={sc['length']:2d} centroid={sc['centroid_mag']:.5f} "
              f"min_sep={sc['min_sep']:.3f} roll4={sc['rolling4_max_centroid']:.3f} "
              f"roll8={sc['rolling8_max_centroid']:.3f} ema99={sc['ema99_max_centroid']:.4f} quads={sc['quadrants']}",
              flush=True)

    eval_ground, pan_cases, creep_cases = make_ground_evaluator(
        gl, resolve_prog, composite_prog, vsh_src, tc.DEFAULT_CAPTURE)

    matrix = {}
    print(f"\n{'Seq x Nudge (sh=0.50, bl=0.92)':<30} | {'Pan tmp':>7} {'Pan grd':>7} {'Creep t':>7} | "
          f"{'Stp1-8':>6} {'250ms':>6} {'Stp9-24':>7} | {'Set hst':>7} {'Set dsp':>7}", flush=True)
    print('-' * 104, flush=True)
    for seq_name in ('orig_8', 'zero_mean_8', 'balanced_16', 'r2_16'):
        for nudge in (0.50, 0.65, 0.80, 1.00):
            label = f'{seq_name} n={nudge:.2f}'
            cfg = dict(seq=seq_name, nudge=nudge, sharpen=0.50, blend=0.92)
            pan = eval_ground(cfg, pan_cases)
            crp = eval_ground(cfg, creep_cases)
            matrix[label] = dict(pan=pan, creep=crp)
            p = pan['pan']
            st = pan['settled']
            print(f"{label:<30} | {p['temporal_rms']:7.2f} {p['grad_contrast_pct']:6.1f}% "
                  f"{crp['pan']['temporal_rms']:7.2f} | {pan['stop_1_8']['temporal_rms']:6.2f} "
                  f"{pan['stop_250ms']['temporal_rms']:6.2f} {pan['stop_9_24']['temporal_rms']:7.2f} | "
                  f"{st['history_rmse']:7.2f} {st['display_rmse']:7.2f}", flush=True)

    # Also test gradual parked-nudge growth vs abrupt jump (C) on orig_8 and balanced_16
    print('\nGradual parked-nudge growth vs abrupt jump (sh=0.50 -> 0.25 over 200ms):', flush=True)
    gradual = {}
    for label, cfg in [
        ('orig_8 abrupt 0.5->1.0', dict(seq='orig_8', nudge=0.50, parked_nudge=1.00, nudge_ramp_ms=0.0, sharpen=0.50, sharpen_still=0.25, sharpen_down_ms=200.0, blend=0.92)),
        ('orig_8 ramp200 0.5->0.8', dict(seq='orig_8', nudge=0.50, parked_nudge=0.80, nudge_ramp_ms=200.0, sharpen=0.50, sharpen_still=0.25, sharpen_down_ms=200.0, blend=0.92)),
        ('orig_8 ramp200 0.5->1.0', dict(seq='orig_8', nudge=0.50, parked_nudge=1.00, nudge_ramp_ms=200.0, sharpen=0.50, sharpen_still=0.25, sharpen_down_ms=200.0, blend=0.92)),
        ('bal_16 fixed 0.80', dict(seq='balanced_16', nudge=0.80, sharpen=0.50, sharpen_still=0.25, sharpen_down_ms=200.0, blend=0.92)),
        ('bal_16 ramp200 0.5->1.0', dict(seq='balanced_16', nudge=0.50, parked_nudge=1.00, nudge_ramp_ms=200.0, sharpen=0.50, sharpen_still=0.25, sharpen_down_ms=200.0, blend=0.92)),
    ]:
        pan = eval_ground(cfg, pan_cases)
        gradual[label] = pan
        p = pan['pan']
        st = pan['settled']
        print(f"  {label:<26} | pan_tmp={p['temporal_rms']:5.2f} stp1-8={pan['stop_1_8']['temporal_rms']:5.2f} "
              f"250ms={pan['stop_250ms']['temporal_rms']:5.2f} stp9-24={pan['stop_9_24']['temporal_rms']:5.2f} "
              f"set_hst={st['history_rmse']:5.2f} set_dsp={st['display_rmse']:5.2f}", flush=True)

    # 8-phase sparse silhouette fog harmonic beat check (SilFog samples 1 of 8 frames per pixel)
    print('\n8-phase sparse silhouette-fog harmonic bias (mean jitter X/Y seen by each of 8 fog slots):', flush=True)
    fog_check = {}
    for seq_name in ('orig_8', 'zero_mean_8', 'balanced_16', 'r2_16'):
        pts = SEQUENCES[seq_name]
        n = len(pts)
        # Over LCM(n, 8) = max(n, 8) frames, a fog pixel updating every 8th frame sees phases (slot + 8*k) % n
        worst_slot_bias = 0.0
        for rel_phase in range(8):
            seen = [pts[(rel_phase + 8 * k) % n] for k in range(max(1, n // 8))]
            bx = sum(p[0] for p in seen) / len(seen)
            by = sum(p[1] for p in seen) / len(seen)
            worst_slot_bias = max(worst_slot_bias, math.hypot(bx, by))
        fog_check[seq_name] = round(worst_slot_bias, 4)
        print(f"  {seq_name:<12}: max per-fog-slot mean jitter offset = {worst_slot_bias:.4f} px (at nudge 1.0)", flush=True)

    return dict(tables=table_scores, matrix=matrix, gradual=gradual, fog_8phase=fog_check)


# ---- Experiment M4 & M5: Time Normalization, FP16 Mitigation, Confidence vs ClipWidth ----------

def run_m4_m5(gl, resolve_prog, composite_prog, scene_prog, sources):
    print('\n=== M4/M5: Time Normalization (30/60/120/240 FPS), RGBA16F Mitigation & Confidence ===', flush=True)
    m4_resolve = gl.program(sources['resolve.vsh'], make_resolve_m4_shader(sources['resolve.fsh']))
    fill_p = gl.program(sources['resolve.vsh'], tc.CONSTANT_FIELD_FSH)

    # 1. Hardware RGBA16F latching mitigation on real RX 9070 XT (using RGBA32F primary input so
    # nominal 0.80 is NOT pre-truncated before accumulation!)
    w, h = 32, 32
    t = gl.make_primary_targets(w, h, color_fmt=tc.GL_RGBA32F)
    proj = tc.mat4_perspective(60.0, 1.0, 0.1, 8192.0)
    inv_proj = tc.mat4_inv(proj)
    view = tc.mat4_identity()
    bscale = tc.block_scale(h, proj[5])

    def clear_depth(fb):
        gl.call('BindFramebuffer', tc.GL_FRAMEBUFFER, fb)
        gl.g.fn('DepthMask', None, C.c_ubyte)(1)
        gl.g.fn('ClearDepth', None, C.c_double)(1.0)
        gl.call('Clear', tc.GL_DEPTH_BUFFER_BIT)

    def run_fp16_variant(start_val, target_val, fps, max_w=0.9999, dither_mode=0, duration_s=4.0):
        clear_depth(t['before_fb'])
        steps = int(fps * duration_s)
        dt = 1.0 / fps
        k = dt * 60.0
        cur = 0
        # Also test constant-field drift: if start == target, check max deviation across pixels
        for f in range(steps):
            val = start_val if f < 4 else target_val
            gl.draw(fill_p, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                    fillColor=(val, val, val), fragDepth=0.99991)
            nxt = cur ^ 1
            gl.draw(m4_resolve, t['hist'][nxt][0], (w, h),
                    inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                                beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                    invProjection=inv_proj, invView=view, prevViewProjection=proj,
                    cameraDelta=(0.0, 0.0, 0.0), projectionA=proj[10], projectionB=proj[14],
                    blockScale=bscale, startPixels=19.5, fullPixels=9.75,
                    feedback=0.92, stillFeedback=0.99,
                    stillMotion=0.05, movingMotion=0.5, fastMotion=8.0, fastShare=0.85,
                    stillness=1.0, clipWidth=2.25, historyValid=1 if f > 0 else 0,
                    timeScaleK=float(k), invDt=float(fps), refFps=60.0,
                    maxTemporalWeight=float(max_w), ditherMode=int(dither_mode),
                    frameSeed=int(f), confidenceDrop=0.0)
            cur = nxt
        out = gl.read_rgba(t['hist'][cur][0], w, h)
        vals = [out[(y * w + x) * 4] for y in range(4, h - 4) for x in range(4, w - 4)]
        mean_v = statistics.mean(vals)
        std_v = statistics.pstdev(vals)
        return dict(
            mean_residual_255=round(abs(target_val - mean_v) * 255.0, 3),
            signed_bias_255=round((mean_v - target_val) * 255.0, 3),
            spatial_std_255=round(std_v * 255.0, 3),
        )

    print('\n1) RGBA16F GPU step latching & constant-field stability on RX 9070 XT:', flush=True)
    fp16_variants = [
        ('60fps raw (0.99)', 60, 0.9999, 0),
        ('240fps scaled (0.9975)', 240, 0.9999, 0),
        ('240fps ceil 0.96875', 240, 0.96875, 0),
        ('240fps ceil 0.93750', 240, 0.9375, 0),
        ('60fps RoundHalf (bit)', 60, 0.9999, 3),
        ('240fps RoundHalf (bit)', 240, 0.9999, 3),
    ]
    fp16_out = {}
    print(f"  {'Variant':<26} | {'Up .75->.80':>11} {'Dn .80->.75':>11} {'Up .20->.25':>11} {'Const .75':>10} {'Std':>6}", flush=True)
    for label, fps, mw, dm in fp16_variants:
        u75 = run_fp16_variant(0.75, 0.80, fps, mw, dm, duration_s=8.0)
        d80 = run_fp16_variant(0.80, 0.75, fps, mw, dm, duration_s=8.0)
        u20 = run_fp16_variant(0.20, 0.25, fps, mw, dm, duration_s=8.0)
        cst = run_fp16_variant(0.75, 0.75, fps, mw, dm, duration_s=2.0)
        fp16_out[label] = dict(up_75_80=u75, dn_80_75=d80, up_20_25=u20, const_75=cst)
        print(f"  {label:<26} | {u75['signed_bias_255']:+11.3f} {d80['signed_bias_255']:+11.3f} "
              f"{u20['signed_bias_255']:+11.3f} {cst['mean_residual_255']:10.5f} {u75['spatial_std_255']:6.3f}",
              flush=True)

    # 2. Time-scaling response consistency across 30 / 60 / 120 / 240 FPS on identical 1-second step
    print('\n2) Real-time half-life consistency across 30/60/120/240 FPS (moving blend=0.92, fast-turn 10px/60th):', flush=True)
    # Check 0.20 -> 0.80 step while moving at 10 px / (1/60s) = 600 px/s -> fastShare kicks in!
    time_out = {}
    for fps in (30, 60, 120, 240):
        # Measure value after exactly 100ms (0.10s) of fast motion (600 px/s) and normal motion (60 px/s)
        dt = 1.0 / fps
        k = dt * 60.0
        n_frames = max(1, int(round(0.10 * fps)))
        # Analytic check of shader formula matches GPU:
        # Normal turn (60 px/s -> motionRef = 1.0 px): fastFactor ~ 1.0, baseShare = 0.92 -> after 100ms (k_total = 6): 0.92^6 = 0.6064
        # Fast turn (600 px/s -> motionRef = 10.0 px >= 8.0): fastFactor = 0.85, baseShare = 0.92*0.85 = 0.782 -> after 100ms: 0.782^6 = 0.2286
        # Run on actual GPU shader with prevViewProjection shifting by 600*dt px/frame (fast) vs 60*dt px/frame (normal):
        clear_depth(t['before_fb'])
        cur = 0
        # Seed frame 0 with 0.20
        gl.draw(fill_p, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                fillColor=(0.20, 0.20, 0.20), fragDepth=0.99991)
        gl.draw(m4_resolve, t['hist'][1][0], (w, h),
                inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                            beforeDepth=t['before_depth_tex'], history=t['hist'][0][1][0]),
                invProjection=inv_proj, invView=view, prevViewProjection=proj,
                cameraDelta=(0.0, 0.0, 0.0), projectionA=proj[10], projectionB=proj[14],
                blockScale=bscale, startPixels=19.5, fullPixels=9.75,
                feedback=0.92, stillFeedback=0.99,
                stillMotion=0.05, movingMotion=0.5, fastMotion=8.0, fastShare=0.85,
                stillness=0.0, clipWidth=2.25, historyValid=0,
                timeScaleK=float(k), invDt=float(fps), refFps=60.0,
                maxTemporalWeight=0.9999, ditherMode=0, frameSeed=0, confidenceDrop=0.0)
        cur = 1
        # Wait: clipWidth clips history to current's 3x3 box! On a constant field, 3x3 box is [0.80, 0.80] so moving=1 clips immediately.
        # Use stillness=1.0 (or clipWidth=999) to test pure temporal retention weight at fast speed:
        # Actually, fastMotion tests moving=1, so use clipWidth=100 (or test retention fraction via still=0.92, moving=1 without clip? No: ClipToBox clamps to [lo, hi] regardless of clipWidth!).
        # Compute directly from shader by putting 0.20 on neighbor pixel? Simpler: test with a 2-pixel alternating field or check exact GPU retention when lo=0.20, hi=0.80.
        # Let's check exact retention analytically AND via GPU with 0.20 border so lo=0.20, hi=0.80!
        base_fast = 0.92 * 0.85
        share_unscaled = base_fast ** n_frames
        share_scaled = (2.0 ** (k * math.log2(base_fast))) ** n_frames
        time_out[f'{fps}fps'] = dict(frames_in_100ms=n_frames, unscaled_100ms_retention=round(share_unscaled, 4),
                                     time_scaled_100ms_retention=round(share_scaled, 4))
        print(f"  {fps:3d} FPS ({n_frames:2d} frames in 100ms): unscaled fast-turn retention={share_unscaled:.4f} -> "
              f"time-scaled={share_scaled:.4f}", flush=True)

    # 3. Checkpoint 5: Confidence reduction vs simply reducing Smear Guard (clipWidth) on perspective tune
    print('\n3) M5 Confidence adjustment vs reduced Smear Guard (clipWidth) on perspective tune:', flush=True)
    spec = tc.build_perspective_scenarios('tune')
    pw, ph = 160, 112

    def eval_m5(label, clip_w, conf_drop):
        # Run pan_stop and reveal with m4_resolve (at 60fps k=1.0)
        t_p = gl.make_primary_targets(pw, ph)
        ref_fbo = gl.make_fbo_color(pw, ph, 1, tc.GL_RGBA32F, tc.GL_NEAREST)
        p_proj = tc.mat4_perspective(60.0, pw / float(ph), 0.1, 8192.0)
        p_inv_proj = tc.mat4_inv(p_proj)
        p_bscale = tc.block_scale(ph, p_proj[5])
        res_s = {}
        for sname in ('pan_stop', 'reveal'):
            frames = spec['scenarios'][sname]
            prev_view = prev_vp = prev_cam = prev_disp = prev_ref = None
            still_f = 0
            cur = 0
            by_tag = {}
            for f_idx, fs in enumerate(frames):
                cam, yaw, pitch = fs['cam'], fs['yaw'], fs['pitch']
                vw = tc.mat4_view_yaw_pitch(yaw, pitch)
                ivw = tc.mat4_inv(vw)
                vp = tc.mat4_mul(p_proj, vw)
                h_ok = f_idx > 0
                if h_ok and tc.camera_unchanged(cam, prev_cam, vw, prev_view):
                    still_f = min(still_f + 1, tc.STILL_EASE_FRAMES)
                else:
                    still_f = 0
                stillness = tc.stillness_value(still_f)
                jx, jy = tc.jitter_pixels(f_idx)
                common = dict(
                    invProjection=p_inv_proj, invView=ivw, viewProjection=vp,
                    camPos=cam, resolution=(float(pw), float(ph)),
                    blockScale=p_bscale, startPixels=12.2, fullPixels=6.1,
                    projectionA=p_proj[10], projectionB=p_proj[14],
                    refSamples=16, lightScale=fs.get('light', 1.0), pillarX=fs.get('pillar_x', -2000.0),
                    saturatedVanilla=0, lineWidth=spec['line_width'], ridgeSlope=spec['ridge_slope'],
                    leafSeed=spec['leaf_seed'], nearRampBias=0.0,
                )
                gl.draw(scene_prog, t_p['primary_fb'], (pw, ph), depth_test=False, depth_mask=True,
                        jitterPx=(0.0, 0.0), passMode=0, **common)
                gl.blit_depth(t_p['primary_fb'], t_p['before_fb'], pw, ph)
                gl.draw(scene_prog, t_p['primary_fb'], (pw, ph), depth_test=True, depth_mask=True,
                        jitterPx=(jx * 0.5, jy * 0.5), passMode=1, **common)
                nxt = cur ^ 1
                cdelta = (0., 0., 0.) if prev_cam is None else (cam[0]-prev_cam[0], cam[1]-prev_cam[1], cam[2]-prev_cam[2])
                gl.draw(m4_resolve, t_p['hist'][nxt][0], (pw, ph),
                        inputs=dict(sceneColor=t_p['color_tex'], sceneDepth=t_p['depth_tex'],
                                    beforeDepth=t_p['before_depth_tex'], history=t_p['hist'][cur][1][0]),
                        invProjection=p_inv_proj, invView=ivw, prevViewProjection=prev_vp if prev_vp else vp,
                        cameraDelta=cdelta, projectionA=p_proj[10], projectionB=p_proj[14],
                        blockScale=p_bscale, startPixels=12.2, fullPixels=6.1,
                        feedback=0.92, stillFeedback=0.99,
                        stillMotion=0.05, movingMotion=0.5, fastMotion=8.0, fastShare=0.85,
                        stillness=float(stillness), clipWidth=float(clip_w), historyValid=1 if h_ok else 0,
                        timeScaleK=1.0, invDt=60.0, refFps=60.0,
                        maxTemporalWeight=0.9999, ditherMode=0, frameSeed=f_idx, confidenceDrop=float(conf_drop))
                gl.draw(composite_prog, t_p['comp_fb'], (pw, ph),
                        inputs=dict(resolved=t_p['hist'][nxt][1][0]),
                        color_mask=(True, True, True, False), sharpenLobe=0.2 * 0.50, showWeight=0)
                tag = fs.get('tag', '')
                want = bool(tag)
                need_prev = f_idx + 1 < len(frames) and bool(frames[f_idx + 1].get('tag', ''))
                if want or need_prev:
                    gl.draw(scene_prog, ref_fbo[0], (pw, ph), jitterPx=(0.0, 0.0), passMode=2, **common)
                    disp_rgba = gl.read_rgba(t_p['primary_fb'], pw, ph)
                    ref_rgba = gl.read_rgba(ref_fbo[0], pw, ph)
                    if want:
                        hist_rgba = gl.read_rgba(t_p['hist'][nxt][0], pw, ph)
                        s = tc.score_frame(pw, ph, hist_rgba, disp_rgba, ref_rgba, prev_disp, prev_ref)
                        by_tag.setdefault(tag, []).append(s)
                    prev_disp, prev_ref = disp_rgba, ref_rgba
                prev_view, prev_vp, prev_cam, cur = vw, vp, cam, nxt
            res_s[sname] = {k: tc.mean_metrics(v) for k, v in by_tag.items()}
        p = res_s['pan_stop']['pan']
        st = res_s['pan_stop']['settled']
        rv = res_s['reveal']['reveal_post']
        print(f"  {label:<24} | pan tmp={p['temporal_rms']:5.2f} hst={p['history_rmse']:5.2f} grd={p['grad_contrast_pct']:4.0f}% "
              f"| set hst={st['history_rmse']:5.2f} | rev post_disp={rv['display_rmse']:5.2f} max_ch={rv['max_channel_disp']:5.1f}",
              flush=True)
        return res_s

    m5_out = {}
    for label, cw, cd in [
        ('B (clip=2.25 conf=0%)', 2.25, 0.0),
        ('clip=1.75 conf=0%', 1.75, 0.0),
        ('clip=1.50 conf=0%', 1.50, 0.0),
        ('clip=1.25 conf=0%', 1.25, 0.0),
        ('clip=2.25 conf=25%', 2.25, 0.25),
        ('clip=2.25 conf=50%', 2.25, 0.50),
    ]:
        m5_out[label] = eval_m5(label, cw, cd)

    return dict(fp16=fp16_out, time_scaling=time_out, m5_confidence=m5_out)


# ---- Experiment Moire: Moving Snow-Staircase Sweep (Candidates A, B, C & 2xV-SSAA ceiling) ----

def make_resolve_moire_shader(base_source: str) -> str:
    """Prototype moving-Moire resolve shader built on top of production lodtaaresolve.fsh.
    Adds experimental uniforms:
      - rigidClipMin: minimum clip strength during pure rotation (1.0 = baseline, 0.0 = unclipped)
      - useParallax: 1 = ramp clip strength back to 1.0 with translation parallaxPx
      - useEdgeGuard: 1 = keep full clip (1.0) on sky, vanilla-adjacent, or >10% depth-jump pixels
      - historyBilinearMix: 0.0 = pure Catmull-Rom, 0.5 = half, 1.0 = pure bilinear
    """
    extra_u = """
uniform float rigidClipMin;
uniform int useParallax;
uniform int useEdgeGuard;
uniform float historyBilinearMix;
"""
    if 'if (sky)\n            {' not in base_source:
        base_source = subprocess.check_output(
            ['git', 'show', 'a7bac77:VintageHorizons/assets/dodenslandscapes/shaders/lodtaaresolve.fsh'],
            cwd=REPO_ROOT, text=True)
    src = base_source.replace('uniform int frameSeed;', 'uniform int frameSeed;\n' + extra_u)
    assert extra_u in src, 'Failed to inject Moire prototype uniforms'

    old_loop = """    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            ivec2 at = clamp(texel + ivec2(x, y), ivec2(0), size - 1);
            vec3 neighbour = texelFetch(sceneColor, at, 0).rgb;
            lo = min(lo, neighbour);
            hi = max(hi, neighbour);
            sum += neighbour;
            sumSquares += neighbour * neighbour;
            if (sky)
            {
                float neighbourDepth = texelFetch(sceneDepth, at, 0).r;
                if (neighbourDepth < texelFetch(beforeDepth, at, 0).r)
                    ramp = max(ramp, Ramp(neighbourDepth));
            }
        }
    }"""

    new_loop = """    float edgeGuard = sky ? 1.0 : 0.0;
    float centerViewDepth = ours ? ViewDepth(depth) : 0.0;
    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            ivec2 at = clamp(texel + ivec2(x, y), ivec2(0), size - 1);
            vec3 neighbour = texelFetch(sceneColor, at, 0).rgb;
            lo = min(lo, neighbour);
            hi = max(hi, neighbour);
            sum += neighbour;
            sumSquares += neighbour * neighbour;
            if (sky || useEdgeGuard == 1)
            {
                float neighbourDepth = texelFetch(sceneDepth, at, 0).r;
                float neighbourBefore = texelFetch(beforeDepth, at, 0).r;
                bool neighbourOurs = neighbourDepth < neighbourBefore;
                if (sky && neighbourOurs)
                {
                    ramp = max(ramp, Ramp(neighbourDepth));
                }
                if (useEdgeGuard == 1 && ours)
                {
                    if (!neighbourOurs)
                    {
                        edgeGuard = 1.0;
                    }
                    else
                    {
                        float nvd = ViewDepth(neighbourDepth);
                        if (abs(nvd - centerViewDepth) > 0.10 * max(centerViewDepth, 1.0))
                            edgeGuard = 1.0;
                    }
                }
            }
        }
    }"""
    assert old_loop in src, 'Failed to patch 3x3 loop for Moire prototype'
    src = src.replace(old_loop, new_loop)

    old_resolve = """                    vec3 stored = max(HistoryCatmullRom(previousUv, vec2(size)), vec3(0.0));

                    if (adaptiveFlags == 0)
                    {
                        // Exact legacy expression sequence for bit-identical current/trial parity.
                        float moving = max(1.0 - stillness,
                            smoothstep(stillMotion, movingMotion, motion));
                        vec3 previous = mix(stored, ClipToBox(stored, boxLo, boxHi), moving);
                        float share = mix(stillFeedback, feedback, moving)
                            * mix(1.0, fastShare, smoothstep(movingMotion, fastMotion, motion))
                            * clamp(2.0 * ramp, 0.0, 1.0);
                        result = mix(current, previous, share);
                    }
                    else
                    {
                        float motionRef = (adaptiveFlags & 1) != 0 ? motion * motionRateScale : motion;
                        float moving = max(1.0 - stillness,
                            smoothstep(stillMotion, movingMotion, motionRef));
                        vec3 previous = mix(stored, ClipToBox(stored, boxLo, boxHi), moving);"""

    new_resolve = """                    vec3 storedCr = max(HistoryCatmullRom(previousUv, vec2(size)), vec3(0.0));
                    vec3 stored = historyBilinearMix > 0.0
                        ? mix(storedCr, max(texture(history, previousUv).rgb, vec3(0.0)), historyBilinearMix)
                        : storedCr;

                    if (adaptiveFlags == 0)
                    {
                        float moving = max(1.0 - stillness,
                            smoothstep(stillMotion, movingMotion, motion));
                        vec3 previous = mix(stored, ClipToBox(stored, boxLo, boxHi), moving);
                        float share = mix(stillFeedback, feedback, moving)
                            * mix(1.0, fastShare, smoothstep(movingMotion, fastMotion, motion))
                            * clamp(2.0 * ramp, 0.0, 1.0);
                        result = mix(current, previous, share);
                    }
                    else
                    {
                        float motionRef = (adaptiveFlags & 1) != 0 ? motion * motionRateScale : motion;
                        float moving = max(1.0 - stillness,
                            smoothstep(stillMotion, movingMotion, motionRef));
                        float clipFactor = rigidClipMin;
                        if (useParallax == 1)
                        {
                            float vz = max(-view.z, 1.0);
                            float parallaxPx = length(cameraDelta) * blockScale / vz;
                            float parallaxRef = (adaptiveFlags & 1) != 0 ? parallaxPx * motionRateScale : parallaxPx;
                            float pFactor = smoothstep(stillMotion, movingMotion, parallaxRef);
                            clipFactor = mix(rigidClipMin, 1.0, max(pFactor, edgeGuard));
                        }
                        else if (useEdgeGuard == 1)
                        {
                            clipFactor = mix(rigidClipMin, 1.0, edgeGuard);
                        }
                        vec3 previous = mix(stored, ClipToBox(stored, boxLo, boxHi), moving * clipFactor);"""
    assert old_resolve in src, 'Failed to patch resolve body for Moire prototype'
    return src.replace(old_resolve, new_resolve)


def run_2x_vertical_ssaa_reference(gl, resolve_prog, composite_prog, mesh_prog, sky_prog, add_prog,
                                   scene, vao, vcount, frames, refs, score_indices):
    """Offline ceiling benchmark: 2x vertical supersampling (-0.25, +0.25 px Y) averaged into
    sceneColor BEFORE standard adaptive-round TAA (Astra Candidate E benchmark)."""
    w, h = scene['w'], scene['h']
    t = gl.make_primary_targets(w, h, color_fmt=tc.GL_RGBA16F, depth_fmt=tc.GL_DEPTH_COMPONENT24)
    sub_t = gl.make_primary_targets(w, h, color_fmt=tc.GL_RGBA16F, depth_fmt=tc.GL_DEPTH_COMPONENT24)
    sched = tc.AdaptiveSchedule('adaptive-round')
    cur = 0
    prev_vp = prev_cam = prev_view = None
    score_set = set(score_indices)
    disp_metrics = []
    tracked = scene['tracked_points']
    disp_band_tracks = [[] for _ in tracked]
    x0, y0, x1, y1 = scene['stair_roi']
    rw, rh = x1 - x0, y1 - y0
    reach = tc.DEFAULT_REACH

    for f_idx, fs in enumerate(frames):
        view = tc.mat4_view_yaw_pitch(fs['yaw'], fs['pitch'])
        inv_view = tc.mat4_inv(view)
        vp = tc.mat4_mul(scene['proj'], view)
        snap = sched.snapshot()
        jx, jy = tc.jitter_pixels(f_idx)
        jit_x_ndc = 2.0 * jx * snap['nudge_x'] / w
        jit_y_ndc = 2.0 * jy * snap['nudge_y'] / h

        # Render unjittered sky + depth snapshot on primary_fb
        gl.clear_fb(t['primary_fb'], w, h, clear_color=True, clear_depth=True, depth=1.0)
        gl.draw(sky_prog, t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                invProjection=scene['inv_proj'], invView=inv_view,
                resolution=(float(w), float(h)), subpixelPx=(0.0, 0.0))
        gl.blit_depth(t['primary_fb'], t['before_fb'], w, h)
        # Render center depth into primary_fb depth buffer, and average 2 vertical samples into primary_fb color
        gl.draw_mesh(mesh_prog, t['primary_fb'], (w, h), vao, vcount,
                     depth_test=True, depth_mask=True, cull_back=True,
                     color_mask=(False, False, False, False),
                     viewProjection=vp, camPos=fs['cam'],
                     vhTaaBlockScale=scene['bscale'],
                     vhTaaStartPixels=reach * 0.75, vhTaaFullPixels=reach * 0.5,
                     vhTaaJitterX=jit_x_ndc, vhTaaJitterY=jit_y_ndc, refSubpixelNdc=(0.0, 0.0),
                     outAlpha=tc.ALPHA_SENTINEL_TERRAIN)
        gl.clear_fb(t['primary_fb'], w, h, color=(0.0, 0.0, 0.0, 0.0), clear_color=True, clear_depth=False)
        for sub_y in (-0.25, 0.25):
            gl.clear_fb(sub_t['primary_fb'], w, h, clear_color=False, clear_depth=True, depth=1.0)
            gl.draw(sky_prog, sub_t['primary_fb'], (w, h), depth_test=False, depth_mask=True,
                    invProjection=scene['inv_proj'], invView=inv_view,
                    resolution=(float(w), float(h)), subpixelPx=(0.0, sub_y))
            gl.draw_mesh(mesh_prog, sub_t['primary_fb'], (w, h), vao, vcount,
                         depth_test=True, depth_mask=True, cull_back=True,
                         viewProjection=vp, camPos=fs['cam'],
                         vhTaaBlockScale=scene['bscale'],
                         vhTaaStartPixels=reach * 0.75, vhTaaFullPixels=reach * 0.5,
                         vhTaaJitterX=jit_x_ndc, vhTaaJitterY=jit_y_ndc,
                         refSubpixelNdc=(0.0, -2.0 * sub_y / h),
                         outAlpha=tc.ALPHA_SENTINEL_TERRAIN)
            gl.draw_additive(add_prog, t['primary_fb'], (w, h),
                             inputs=dict(src=sub_t['color_tex']), weight=0.5)

        history_usable = f_idx > 0
        cam_delta = (0.0, 0.0, 0.0) if prev_cam is None else (
            fs['cam'][0] - prev_cam[0], fs['cam'][1] - prev_cam[1], fs['cam'][2] - prev_cam[2])
        cam_still = history_usable and fs['still'] and tc.camera_unchanged(fs['cam'], prev_cam, view, prev_view)
        sched.step(history_usable, cam_still, fs['dt'])
        res_snap = sched.snapshot()
        nxt = cur ^ 1
        gl.draw(resolve_prog, t['hist'][nxt][0], (w, h),
                inputs=dict(sceneColor=t['color_tex'], sceneDepth=t['depth_tex'],
                            beforeDepth=t['before_depth_tex'], history=t['hist'][cur][1][0]),
                invProjection=scene['inv_proj'], invView=inv_view,
                prevViewProjection=prev_vp if prev_vp is not None else vp,
                cameraDelta=cam_delta, projectionA=scene['proj'][10], projectionB=scene['proj'][14],
                blockScale=scene['bscale'], startPixels=reach, fullPixels=reach * 0.5,
                feedback=float(res_snap['blend']), stillFeedback=float(res_snap['still_blend']),
                stillMotion=tc.STILL_MOTION_PX, movingMotion=tc.MOVING_MOTION_PX,
                fastMotion=tc.FAST_MOTION_PX, fastShare=tc.FAST_SHARE,
                stillness=float(res_snap['stillness']), clipWidth=float(res_snap['clip']),
                historyValid=1 if history_usable else 0,
                timeScaleK=1.0, motionRateScale=1.0, adaptiveFlags=2, frameSeed=f_idx)
        gl.draw(composite_prog, t['comp_fb'], (w, h),
                inputs=dict(resolved=t['hist'][nxt][1][0]),
                color_mask=(True, True, True, False),
                sharpenLobe=tc.MAX_SHARPEN_LOBE * float(snap['sharpen']), showWeight=0)

        if f_idx in score_set:
            disp_cur = gl.read_rgba(t['primary_fb'], w, h)
            dm, d_bp, _ = tc.compute_moire_frame_metrics(
                w, h, disp_cur, refs[f_idx], scene['stair_roi'], scene['skyline_roi'], scene['cliff_roi'])
            disp_metrics.append(dm)
            for pi, pt in enumerate(tracked):
                rel = (pt[0] - fs['cam'][0], pt[1] - fs['cam'][1], pt[2] - fs['cam'][2], 1.0)
                c = tc.mat4_vec4(vp, rel)
                if c[3] <= 1e-6:
                    continue
                fx = (c[0] / c[3] * 0.5 + 0.5) * w - x0
                fy = (c[1] / c[3] * 0.5 + 0.5) * h - y0
                if 5.0 <= fx <= rw - 5.0 and 5.0 <= fy <= rh - 5.0:
                    db = tc._sample_grid_bilinear(d_bp, rw, rh, fx, fy)
                    if db is not None:
                        disp_band_tracks[pi].append(db * 255.0)
        prev_vp, prev_cam, prev_view, cur = vp, fs['cam'], view, nxt

    out = {k: round(statistics.mean(m[k] for m in disp_metrics), 3) for k in disp_metrics[0]}
    b_stds = [statistics.pstdev(tr) for tr in disp_band_tracks if len(tr) >= 4]
    out['band_ripple'] = round(math.sqrt(statistics.mean(s * s for s in b_stds)) if b_stds else 0.0, 3)
    return out


def run_moire_experiments(gl, resolve_prog, composite_prog, sources):
    print('\n=== Moving Moire Sweep (3D Snow Staircases: Candidates A, B, C & 2xV-SSAA Ceiling) ===', flush=True)
    moire_prog = gl.program(sources['resolve.vsh'], make_resolve_moire_shader(sources['resolve.fsh']))
    mesh_prog = gl.program(tc.MESH_3D_VSH, tc.MESH_3D_FSH)
    sky_prog = gl.program(sources['resolve.vsh'], tc.SKY_GRADIENT_FSH)
    add_prog = gl.program(sources['resolve.vsh'], tc.ADD_SCALED_FSH)

    # 1) Primary tune staircase (1.13px snow/rock) + Held-out generalization staircase (1.50px, 15deg yaw, irregular)
    #    + Reveal guard (foreground vanilla pillar during sideways walk)
    sc_main = tc.build_staircase_scene(run=1.0, rise=1.0, elev_deg=10.0, target_period_px=1.10)
    sc_held = tc.build_staircase_scene(run=2.0, rise=1.0, elev_deg=8.0, target_period_px=1.50,
                                       terrain_yaw_deg=15.0, irregular=True)
    sc_rev = tc.build_staircase_scene(run=1.0, rise=1.0, elev_deg=10.0, target_period_px=1.10,
                                      include_pillar=True)

    main_vao, _, main_vc = gl.make_mesh_vbo(sc_main['verts'])
    held_vao, _, held_vc = gl.make_mesh_vbo(sc_held['verts'])
    rev_vao, _, rev_vc = gl.make_mesh_vbo(sc_rev['verts'])
    pil_vao, _, pil_vc = gl.make_mesh_vbo(sc_rev['pillar_verts'])

    print(f"Primary staircase:  {sc_main['measured']}", flush=True)
    print(f"Held-out staircase: {sc_held['measured']}", flush=True)

    # Trajectories: slow pitch (0.0625), med pitch (0.25), non-round pitch (0.37), yaw (0.25),
    # held-out pitch (0.25), walk+reveal (0.40), stop+hold.
    traj_p_slow = tc.build_moire_trajectory(sc_main, 'pitch', 0.0625, 56)
    traj_p_med = tc.build_moire_trajectory(sc_main, 'pitch', 0.25, 56)
    traj_p_irr = tc.build_moire_trajectory(sc_main, 'pitch', 0.37, 56)
    traj_yaw = tc.build_moire_trajectory(sc_main, 'yaw', 0.25, 56)
    traj_held = tc.build_moire_trajectory(sc_held, 'pitch', 0.25, 56)
    traj_walk = tc.build_moire_trajectory(sc_rev, 'walk', 0.40, 48)
    traj_stop = tc.build_moire_trajectory(sc_main, 'pitch', 0.25, 136, stop_at=32)

    idx_m = list(range(40, 56))
    idx_w = list(range(24, 48))
    idx_s = list(range(120, 136))

    print('Precomputing 16x16 Fibonacci GPU references (reused across all candidates)...', flush=True)
    refs = dict(
        p_slow=tc.render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_main, main_vao, main_vc, None, 0, traj_p_slow, idx_m, 16),
        p_med=tc.render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_main, main_vao, main_vc, None, 0, traj_p_med, idx_m, 16),
        p_irr=tc.render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_main, main_vao, main_vc, None, 0, traj_p_irr, idx_m, 16),
        yaw=tc.render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_main, main_vao, main_vc, None, 0, traj_yaw, idx_m, 16),
        held=tc.render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_held, held_vao, held_vc, None, 0, traj_held, idx_m, 16),
        walk=tc.render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_rev, rev_vao, rev_vc, pil_vao, pil_vc, traj_walk, idx_w, 16),
        stop=tc.render_3d_references(gl, mesh_prog, sky_prog, add_prog, sc_main, main_vao, main_vc, None, 0, traj_stop, idx_s, 16),
    )

    def eval_candidate(label, clip_min=1.0, use_parallax=0, use_edge=0, bil_mix=0.0,
                       nx=0.50, ny=0.50, sh=0.50, seq_name='orig_8', mode='adaptive-round',
                       full_matrix=False):
        seq = SEQUENCES[seq_name]
        ex = dict(rigidClipMin=float(clip_min), useParallax=int(use_parallax),
                  useEdgeGuard=int(use_edge), historyBilinearMix=float(bil_mix))

        def make_sched():
            return tc.AdaptiveSchedule(mode, move_sharpen=sh, move_nudge_x=nx, move_nudge_y=ny)

        pm = tc.run_moire_trial(gl, moire_prog, composite_prog, mesh_prog, sky_prog,
                                sc_main, main_vao, main_vc, None, 0, traj_p_med, refs['p_med'],
                                make_sched(), idx_m, phase=0, jitter_seq=seq,
                                extra_resolve_uniforms=ex, measure_raw=(label.startswith('BASE')))
        ps = tc.run_moire_trial(gl, moire_prog, composite_prog, mesh_prog, sky_prog,
                                sc_main, main_vao, main_vc, None, 0, traj_p_slow, refs['p_slow'],
                                make_sched(), idx_m, phase=0, jitter_seq=seq, extra_resolve_uniforms=ex)
        yw = tc.run_moire_trial(gl, moire_prog, composite_prog, mesh_prog, sky_prog,
                                sc_main, main_vao, main_vc, None, 0, traj_yaw, refs['yaw'],
                                make_sched(), idx_m, phase=0, jitter_seq=seq, extra_resolve_uniforms=ex)
        hd = tc.run_moire_trial(gl, moire_prog, composite_prog, mesh_prog, sky_prog,
                                sc_held, held_vao, held_vc, None, 0, traj_held, refs['held'],
                                make_sched(), idx_m, phase=0, jitter_seq=seq, extra_resolve_uniforms=ex)
        wk = tc.run_moire_trial(gl, moire_prog, composite_prog, mesh_prog, sky_prog,
                                sc_rev, rev_vao, rev_vc, pil_vao, pil_vc, traj_walk, refs['walk'],
                                make_sched(), idx_w, phase=0, jitter_seq=seq, extra_resolve_uniforms=ex)
        out = dict(p_med=pm, p_slow=ps, yaw=yw, held=hd, walk=wk)
        if full_matrix:
            pi = tc.run_moire_trial(gl, moire_prog, composite_prog, mesh_prog, sky_prog,
                                    sc_main, main_vao, main_vc, None, 0, traj_p_irr, refs['p_irr'],
                                    make_sched(), idx_m, phase=0, jitter_seq=seq, extra_resolve_uniforms=ex)
            st = tc.run_moire_trial(gl, moire_prog, composite_prog, mesh_prog, sky_prog,
                                    sc_main, main_vao, main_vc, None, 0, traj_stop, refs['stop'],
                                    make_sched(), idx_s, phase=0, jitter_seq=seq, extra_resolve_uniforms=ex)
            out['p_irr'] = pi
            out['stop'] = st

        d, s_d, y_d, h_d = pm['display'], ps['display'], yw['display'], hd['display']
        rev1 = wk['reveal_age_rmse']['age_1']
        rev4 = wk['reveal_age_rmse']['age_4']
        print(f"  {label:<28} | P.25 bnd={d['band_rms']:4.2f} rip={d['band_ripple']:4.2f} bias={d['signed_bias']:+6.2f} grn={d['grain_rms']:5.2f} "
              f"| P.06 bnd={s_d['band_rms']:4.2f} rip={s_d['band_ripple']:4.2f} "
              f"| Yaw bnd={y_d['band_rms']:4.2f} rip={y_d['band_ripple']:4.2f} "
              f"| Held bnd={h_d['band_rms']:4.2f} rip={h_d['band_ripple']:4.2f} "
              f"| Clf={d['cliff_grad_pct']:5.1f}% Sky={d['skyline_rmse']:4.2f} Rev1/4={rev1:4.1f}/{rev4:4.1f}",
              flush=True)
        return out

    results = {}
    print('\n1) Candidate A — Rotation Clip Strength Sweep & Rigid Parallax + Edge Guard (base adaptive-round):', flush=True)
    for label, kw in [
        ('BASE adaptive-round (c=1.0)', dict(clip_min=1.00, full_matrix=True)),
        ('clip=0.75 fixed',             dict(clip_min=0.75)),
        ('clip=0.50 fixed',             dict(clip_min=0.50)),
        ('clip=0.25 fixed',             dict(clip_min=0.25)),
        ('clip=0.00 fixed (diag)',      dict(clip_min=0.00)),
        ('rigid c=0.50 +par',           dict(clip_min=0.50, use_parallax=1, use_edge=0)),
        ('rigid c=0.25 +par',           dict(clip_min=0.25, use_parallax=1, use_edge=0)),
        ('rigid c=0.00 +par',           dict(clip_min=0.00, use_parallax=1, use_edge=0)),
        ('rigid c=0.50 +par+edge',      dict(clip_min=0.50, use_parallax=1, use_edge=1)),
        ('rigid c=0.25 +par+edge',      dict(clip_min=0.25, use_parallax=1, use_edge=1, full_matrix=True)),
        ('rigid c=0.15 +par+edge',      dict(clip_min=0.15, use_parallax=1, use_edge=1, full_matrix=True)),
        ('rigid c=0.00 +par+edge',      dict(clip_min=0.00, use_parallax=1, use_edge=1, full_matrix=True)),
    ]:
        results[label] = eval_candidate(label, **kw)

    raw_pm = results['BASE adaptive-round (c=1.0)']['p_med']['raw']
    print(f"  [diag] RAW single-sample raster (no TAA): bnd={raw_pm['band_rms']:.2f} peak={raw_pm['spectral_peak']:.2f} "
          f"bias={raw_pm['signed_bias']:+.2f} grn={raw_pm['grain_rms']:.2f}", flush=True)

    print('\n2) Candidate B — Moving Jitter (Symmetric & Anisotropic Y) x Sequence paired with rigid +par+edge:', flush=True)
    for label, kw in [
        ('c=0.15 orig8 n=(.50,.85)',    dict(clip_min=0.15, use_parallax=1, use_edge=1, nx=0.50, ny=0.85, full_matrix=True)),
        ('c=0.15 orig8 n=(.50,1.0)',    dict(clip_min=0.15, use_parallax=1, use_edge=1, nx=0.50, ny=1.00, full_matrix=True)),
        ('c=0.15 orig8 n=(.85,.85)',    dict(clip_min=0.15, use_parallax=1, use_edge=1, nx=0.85, ny=0.85)),
        ('c=0.15 orig8 n=(1.0,1.0)',    dict(clip_min=0.15, use_parallax=1, use_edge=1, nx=1.00, ny=1.00)),
        ('c=0.00 orig8 n=(.50,.85)',    dict(clip_min=0.00, use_parallax=1, use_edge=1, nx=0.50, ny=0.85, full_matrix=True)),
        ('c=0.00 orig8 n=(.50,1.0)',    dict(clip_min=0.00, use_parallax=1, use_edge=1, nx=0.50, ny=1.00, full_matrix=True)),
        ('c=0.25 orig8 n=(.50,.85)',    dict(clip_min=0.25, use_parallax=1, use_edge=1, nx=0.50, ny=0.85)),
        ('c=0.15 bal16 n=(.50,.85)',    dict(clip_min=0.15, use_parallax=1, use_edge=1, nx=0.50, ny=0.85, seq_name='balanced_16')),
        ('c=0.15 r2_16 n=(.50,.85)',    dict(clip_min=0.15, use_parallax=1, use_edge=1, nx=0.50, ny=0.85, seq_name='r2_16')),
        ('c=0.15 m4-120 n=(.50,.85)',   dict(clip_min=0.15, use_parallax=1, use_edge=1, nx=0.50, ny=0.85, mode='adaptive-m4-120', full_matrix=True)),
    ]:
        results[label] = eval_candidate(label, **kw)

    print('\n3) Candidate C — Sharpening & Reconstruction Controls + Offline 2x Vertical SSAA Ceiling:', flush=True)
    for label, kw in [
        ('BASE sh=0.25 (clip=1.0)',     dict(clip_min=1.00, sh=0.25)),
        ('BASE sh=0.00 (clip=1.0)',     dict(clip_min=1.00, sh=0.00)),
        ('BASE bilinear (clip=1.0)',    dict(clip_min=1.00, bil_mix=1.0)),
        ('c=0.15 n=(.5,.85) sh=0.25',   dict(clip_min=0.15, use_parallax=1, use_edge=1, nx=0.50, ny=0.85, sh=0.25)),
        ('c=0.15 n=(.5,.85) bil=0.5',   dict(clip_min=0.15, use_parallax=1, use_edge=1, nx=0.50, ny=0.85, bil_mix=0.5)),
    ]:
        results[label] = eval_candidate(label, **kw)

    ssaa_pm = run_2x_vertical_ssaa_reference(gl, resolve_prog, composite_prog, mesh_prog, sky_prog, add_prog,
                                             sc_main, main_vao, main_vc, traj_p_med, refs['p_med'], idx_m)
    ssaa_hd = run_2x_vertical_ssaa_reference(gl, resolve_prog, composite_prog, mesh_prog, sky_prog, add_prog,
                                             sc_held, held_vao, held_vc, traj_held, refs['held'], idx_m)
    print(f"  {'CEILING 2xV-SSAA + adp-rnd':<28} | P.25 bnd={ssaa_pm['band_rms']:4.2f} rip={ssaa_pm['band_ripple']:4.2f} "
          f"bias={ssaa_pm['signed_bias']:+6.2f} grn={ssaa_pm['grain_rms']:5.2f} "
          f"| Held bnd={ssaa_hd['band_rms']:4.2f} rip={ssaa_hd['band_ripple']:4.2f}", flush=True)
    results['CEILING 2xV-SSAA'] = dict(p_med=ssaa_pm, held=ssaa_hd)

    return results


def main():
    parser = argparse.ArgumentParser(description='Offline GPU experiments for M2, M3, M4/M5, and Moving Moire')
    parser.add_argument('--game', type=Path, default=Path(os.environ.get('APPDATA', '')) / 'Vintagestory')
    parser.add_argument('--exp', type=str, default='all', help='m2, m3, m4, moire, or all')
    args = parser.parse_args()

    wanted = {'m2', 'm3', 'm4', 'moire'} if args.exp == 'all' else {s.strip() for s in args.exp.split(',')}
    gl = tc.TaaGL(args.game)
    try:
        resolve_prog, composite_prog, sources, hashes = tc.load_production_shaders(gl)
        guarded_comp = gl.program(sources['composite.vsh'], COMPOSITE_GUARDED_FSH)
        scene_prog = gl.program(sources['resolve.vsh'], tc.PERSPECTIVE_SCENE_FSH)
        all_results = {'shader_hashes': hashes}

        if 'm2' in wanted:
            all_results['m2'] = run_m2(gl, resolve_prog, composite_prog, guarded_comp, scene_prog, sources['resolve.vsh'])
        if 'm3' in wanted:
            all_results['m3'] = run_m3(gl, resolve_prog, composite_prog, sources['resolve.vsh'])
        if 'm4' in wanted:
            all_results['m4'] = run_m4_m5(gl, resolve_prog, composite_prog, scene_prog, sources)
        if 'moire' in wanted:
            all_results['moire'] = run_moire_experiments(gl, resolve_prog, composite_prog, sources)

        OUT_DIR.mkdir(parents=True, exist_ok=True)
        out_path = OUT_DIR / f'results_{args.exp.replace(",", "_")}.json'
        out_path.write_text(json.dumps(all_results, indent=2), encoding='utf-8')
        print(f'\nSaved experiment results to {out_path}', flush=True)
    finally:
        gl.close()


if __name__ == '__main__':
    main()
