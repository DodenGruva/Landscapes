"""Offline analyzer for .dlframe JSON captures targeting distant anti-aliasing (M1.2 / Section 5).

Pairs `vh:lod anti-aliasing depth copy` and `vh:lod anti-aliasing` strictly by submitted `frame`
identifier (never `gpuReadFrame`), detects duplicate, incomplete, omitted, dropped, disabled and
invalid samples, checks the 64-span budget, checks selective loss during expensive frames even
below 1%, ignores unrelated enclosing spans, and computes paired baseline-vs-candidate deltas.

Usage:
    python scripts/taa-frame-report.py --self-test
    python scripts/taa-frame-report.py path/to/frames.json
    python scripts/taa-frame-report.py --compare baseline.json candidate.json
"""

import argparse
import json
import math
import statistics
import sys
from pathlib import Path

SPAN_COPY = 'vh:lod anti-aliasing depth copy'
SPAN_RESOLVE = 'vh:lod anti-aliasing'
MAX_SPANS = 64
INCOMPLETE_RATE_LIMIT = 0.01  # 1% max missing-pair rate
BUDGET_P95_DELTA_US = 100.0


def percentile(values, p):
    """Inclusive linear-interpolation percentile (p in [0, 1])."""
    if not values:
        return None
    s = sorted(values)
    idx = (len(s) - 1) * p
    lo = int(math.floor(idx))
    hi = min(lo + 1, len(s) - 1)
    frac = idx - lo
    return s[lo] + (s[hi] - s[lo]) * frac


def analyze_capture(data: dict, require_copy_span: bool = True) -> dict:
    frames = data.get('frames', [])
    taa_diag = data.get('taaDiagnostics')
    gpu_dropped_frames = int(data.get('gpuFramesDropped', 0))
    gpu_dropped_spans = int(data.get('gpuSpansDropped', 0))
    gpu_omitted_spans = int(data.get('gpuSpansOmitted', 0))
    gpu_pending_frames = int(data.get('gpuFramesStillPending', 0))
    gpu_error = data.get('gpuError')

    seen_frames = set()
    duplicate_frame_ids = 0
    max_spans_seen = 0
    over_span_limit_frames = 0

    disabled_frames = 0
    invalid_frames = 0
    incomplete_frames = 0
    missing_taa_meta_frames = 0
    incomplete_frame_ms = []
    complete_frame_ms = []

    copy_us = []
    resolve_us = []
    total_aa_us = []
    all_frame_ms = []
    stamp_us = []
    poll_us = []

    dims_seen = set()
    variants_seen = set()

    for idx, fr in enumerate(frames):
        fid = fr.get('frame')
        if fid is None:
            invalid_frames += 1
            continue
        if fid in seen_frames:
            duplicate_frame_ids += 1
            continue
        seen_frames.add(fid)

        fms = fr.get('frameMs')
        if isinstance(fms, (int, float)) and math.isfinite(fms) and fms > 0:
            all_frame_ms.append(float(fms))
        if isinstance(fr.get('gpuStampCpuMs'), (int, float)):
            stamp_us.append(float(fr['gpuStampCpuMs']) * 1000.0)
        if isinstance(fr.get('gpuPollCpuMs'), (int, float)):
            poll_us.append(float(fr['gpuPollCpuMs']) * 1000.0)

        taa_meta = fr.get('taa')
        if isinstance(taa_meta, dict):
            w, h = taa_meta.get('w', 0), taa_meta.get('h', 0)
            if isinstance(w, (int, float)) and isinstance(h, (int, float)) and w > 0 and h > 0:
                dims_seen.add((int(w), int(h)))
            else:
                missing_taa_meta_frames += 1
            if taa_meta.get('variant'):
                variants_seen.add(str(taa_meta['variant']))
            else:
                missing_taa_meta_frames += 1
            if 'active' not in taa_meta or 'resolved' not in taa_meta:
                missing_taa_meta_frames += 1
            elif not taa_meta['active'] or not taa_meta['resolved']:
                disabled_frames += 1
                continue
        else:
            missing_taa_meta_frames += 1

        spans = fr.get('gpu')
        if spans is None:
            incomplete_frames += 1
            if isinstance(fms, (int, float)):
                incomplete_frame_ms.append(float(fms))
            continue

        span_count = len(spans)
        if span_count > max_spans_seen:
            max_spans_seen = span_count
        if span_count >= MAX_SPANS:
            over_span_limit_frames += 1

        # Match strictly by exact span name within this submitted `frame` (ignore unrelated/enclosing spans)
        copies = []
        resolves = []
        bad_span = False
        for sp in spans:
            name = sp.get('name')
            ms = sp.get('ms')
            if name not in (SPAN_COPY, SPAN_RESOLVE):
                continue
            if not isinstance(ms, (int, float)) or not math.isfinite(ms) or ms < 0:
                bad_span = True
                continue
            if name == SPAN_COPY:
                copies.append(float(ms) * 1000.0)
            elif name == SPAN_RESOLVE:
                resolves.append(float(ms) * 1000.0)

        if bad_span or len(copies) > 1 or len(resolves) > 1:
            invalid_frames += 1
            continue

        if require_copy_span:
            if len(copies) == 1 and len(resolves) == 1:
                copy_us.append(copies[0])
                resolve_us.append(resolves[0])
                total_aa_us.append(copies[0] + resolves[0])
                if isinstance(fms, (int, float)):
                    complete_frame_ms.append(float(fms))
            else:
                incomplete_frames += 1
                if isinstance(fms, (int, float)):
                    incomplete_frame_ms.append(float(fms))
        else:
            if len(resolves) == 1:
                c = copies[0] if len(copies) == 1 else 0.0
                if len(copies) == 1:
                    copy_us.append(c)
                resolve_us.append(resolves[0])
                total_aa_us.append(c + resolves[0])
                if isinstance(fms, (int, float)):
                    complete_frame_ms.append(float(fms))
            else:
                incomplete_frames += 1
                if isinstance(fms, (int, float)):
                    incomplete_frame_ms.append(float(fms))

    expected_active = max(0, len(seen_frames) - disabled_frames)
    incomplete_rate = (incomplete_frames / expected_active) if expected_active > 0 else 1.0

    # Selective sample loss check: flag if incomplete frames are much slower than complete frames
    selective_loss = False
    if incomplete_frame_ms and complete_frame_ms:
        comp_p95 = percentile(complete_frame_ms, 0.95)
        inc_med = statistics.median(incomplete_frame_ms)
        if comp_p95 and inc_med > comp_p95 * 1.25:
            selective_loss = True

    validity_errors = []
    diagnostic_only = not require_copy_span
    if diagnostic_only:
        validity_errors.append('legacy capture without depth-copy span (diagnostic-only, not budget-valid)')
    if gpu_error:
        validity_errors.append(f'gpuError: {gpu_error}')
    if duplicate_frame_ids > 0:
        validity_errors.append(f'duplicate frame IDs: {duplicate_frame_ids}')
    if invalid_frames > 0:
        validity_errors.append(f'invalid AA span/frame records: {invalid_frames}')
    if not diagnostic_only:
        if missing_taa_meta_frames > 0:
            validity_errors.append(f'missing/incomplete per-frame taa validity metadata on {missing_taa_meta_frames} frames')
        if len(dims_seen) == 0:
            validity_errors.append('missing render dimensions in capture')
        if len(variants_seen) == 0:
            validity_errors.append('missing compare variant in capture')
    if len(dims_seen) > 1:
        validity_errors.append(f'render dimensions changed mid-capture: {sorted(dims_seen)}')
    if len(variants_seen) > 1:
        validity_errors.append(f'compare variant changed mid-capture: {sorted(variants_seen)}')
    if isinstance(taa_diag, dict):
        if not taa_diag.get('enabled', True):
            validity_errors.append('AA reported disabled in taaDiagnostics')
        if taa_diag.get('failure'):
            validity_errors.append(f"AA stopped with failure: {taa_diag['failure']}")
        vs, ve = taa_diag.get('variantStart'), taa_diag.get('variantEnd')
        tw, th = taa_diag.get('width'), taa_diag.get('height')
        if not diagnostic_only:
            if not vs or not ve:
                validity_errors.append('incomplete taaDiagnostics: missing variantStart or variantEnd')
            if not (isinstance(tw, (int, float)) and isinstance(th, (int, float)) and tw > 0 and th > 0):
                validity_errors.append('incomplete taaDiagnostics: missing positive width/height')
        if vs and ve and vs != ve:
            validity_errors.append(f'run variant changed mid-capture: {vs} -> {ve}')
        if vs and variants_seen and (vs not in variants_seen):
            validity_errors.append(f'run variant {vs} disagrees with per-frame variants {sorted(variants_seen)}')
        if ve and variants_seen and (ve not in variants_seen):
            validity_errors.append(f'run end variant {ve} disagrees with per-frame variants {sorted(variants_seen)}')
        if (isinstance(tw, (int, float)) and isinstance(th, (int, float)) and tw > 0 and th > 0
                and dims_seen and (int(tw), int(th)) not in dims_seen):
            validity_errors.append(f'taaDiagnostics dimensions {(int(tw), int(th))} disagree with per-frame dimensions {sorted(dims_seen)}')
    elif not diagnostic_only:
        validity_errors.append('missing top-level taaDiagnostics summary')
    if disabled_frames > 0:
        validity_errors.append(f'AA inactive/unresolved on {disabled_frames} frames')
    if gpu_dropped_spans > 0:
        validity_errors.append(f'gpuSpansDropped={gpu_dropped_spans}')
    if over_span_limit_frames > 0:
        validity_errors.append(f'span budget saturated ({MAX_SPANS} spans on {over_span_limit_frames} frames); repeat with lighter instrumentation')
    if incomplete_rate > INCOMPLETE_RATE_LIMIT:
        validity_errors.append(f'incomplete AA pair rate {incomplete_rate * 100:.2f}% > 1.00%')
    if selective_loss:
        validity_errors.append('selective loss suspected: missing-GPU frames are slower than p95 complete frames')

    # Whole-frame metrics
    worst_1pct_mean = None
    if all_frame_ms:
        s = sorted(all_frame_ms)
        k = max(1, len(s) // 100)
        worst_1pct_mean = statistics.mean(s[-k:])

    return {
        'valid': len(validity_errors) == 0,
        'diagnostic_only': diagnostic_only,
        'validity_errors': validity_errors,
        'frames_total': len(frames),
        'frames_unique': len(seen_frames),
        'frames_paired': len(total_aa_us),
        'frames_incomplete': incomplete_frames,
        'frames_missing_taa_meta': missing_taa_meta_frames,
        'incomplete_rate_pct': round(incomplete_rate * 100.0, 3),
        'frames_disabled': disabled_frames,
        'frames_invalid': invalid_frames,
        'duplicate_frame_ids': duplicate_frame_ids,
        'max_spans_per_frame': max_spans_seen,
        'frames_at_or_above_64_spans': over_span_limit_frames,
        'gpu_dropped_frames': gpu_dropped_frames,
        'gpu_dropped_spans': gpu_dropped_spans,
        'gpu_omitted_spans': gpu_omitted_spans,
        'gpu_pending_frames': gpu_pending_frames,
        'selective_loss_suspected': selective_loss,
        'dimensions': sorted(dims_seen),
        'variants': sorted(variants_seen),
        'aa_total_us': {
            'p50': percentile(total_aa_us, 0.50),
            'p95': percentile(total_aa_us, 0.95),
            'p99': percentile(total_aa_us, 0.99),
            'max': max(total_aa_us) if total_aa_us else None,
        },
        'aa_copy_us': {
            'p50': percentile(copy_us, 0.50),
            'p95': percentile(copy_us, 0.95),
            'p99': percentile(copy_us, 0.99),
        },
        'aa_resolve_us': {
            'p50': percentile(resolve_us, 0.50),
            'p95': percentile(resolve_us, 0.95),
            'p99': percentile(resolve_us, 0.99),
        },
        'capture_overhead_us': {
            'stamp_p95': percentile(stamp_us, 0.95),
            'poll_p95': percentile(poll_us, 0.95),
        },
        'frame_ms': {
            'p50': percentile(all_frame_ms, 0.50),
            'p95': percentile(all_frame_ms, 0.95),
            'p99': percentile(all_frame_ms, 0.99),
            'worst_1pct_mean': worst_1pct_mean,
            'max': max(all_frame_ms) if all_frame_ms else None,
            'ge_10ms': sum(1 for v in all_frame_ms if v >= 10.0),
            'ge_16_7ms': sum(1 for v in all_frame_ms if v >= 16.7),
            'ge_25ms': sum(1 for v in all_frame_ms if v >= 25.0),
        },
    }


def compare_reports(base: dict, cand: dict) -> dict:
    bp95 = base['aa_total_us']['p95']
    cp95 = cand['aa_total_us']['p95']
    delta_p95 = (cp95 - bp95) if (bp95 is not None and cp95 is not None) else None
    bp50 = base['frame_ms']['p50']
    cp50 = cand['frame_ms']['p50']
    frame_p50_pct = ((cp50 - bp50) / bp50 * 100.0) if (bp50 and cp50) else None
    bf95 = base['frame_ms']['p95']
    cf95 = cand['frame_ms']['p95']
    frame_p95_pct = ((cf95 - bf95) / bf95 * 100.0) if (bf95 and cf95) else None

    comparability_errors = []
    b_dims = base.get('dimensions') or []
    c_dims = cand.get('dimensions') or []
    if len(b_dims) != 1 or len(c_dims) != 1:
        comparability_errors.append(f'missing or non-unique dimensions: base={b_dims} cand={c_dims}')
    elif b_dims != c_dims:
        comparability_errors.append(f'render dimension mismatch across captures: base={b_dims[0]} vs cand={c_dims[0]}')
    if not base['valid']:
        comparability_errors.append('baseline capture invalid: ' + '; '.join(base['validity_errors']))
    if not cand['valid']:
        comparability_errors.append('candidate capture invalid: ' + '; '.join(cand['validity_errors']))

    comparable = len(comparability_errors) == 0
    return {
        'both_valid': base['valid'] and cand['valid'],
        'comparable': comparable,
        'comparability_errors': comparability_errors,
        'aa_p95_delta_us': round(delta_p95, 3) if delta_p95 is not None else None,
        'within_100us_budget': (delta_p95 <= BUDGET_P95_DELTA_US) if (comparable and delta_p95 is not None) else None,
        'frame_p50_delta_pct': round(frame_p50_pct, 3) if frame_p50_pct is not None else None,
        'frame_p95_delta_pct': round(frame_p95_pct, 3) if frame_p95_pct is not None else None,
    }


def self_test():
    """Validate report reader against fabricated timing records covering every failure mode."""
    def make_good_frame(fid, copy_ms, res_ms, fms=5.0, read_offset=4):
        return {
            'frame': fid,
            'frameMs': fms,
            'gpuReadFrame': fid + read_offset,
            'gpuStampCpuMs': 0.08,
            'gpuPollCpuMs': 0.02,
            'taa': {'variant': 'current', 'w': 1920, 'h': 1080, 'active': True, 'resolved': True, 'resets': 1, 'phase': fid % 8},
            'gpu': [
                {'name': 'stage:Opaque', 'startMs': 0.0, 'ms': 3.5},  # enclosing span must be ignored
                {'name': SPAN_COPY, 'startMs': 0.2, 'ms': copy_ms},
                {'name': SPAN_RESOLVE, 'startMs': 2.0, 'ms': res_ms},
            ],
        }

    # 1. Valid capture with mismatched gpuReadFrame offsets (must pair by `frame`, not `gpuReadFrame`)
    good = {'gpuFramesDropped': 0, 'gpuSpansDropped': 0, 'gpuSpansOmitted': 0, 'gpuFramesStillPending': 0,
            'taaDiagnostics': {'enabled': True, 'failure': '', 'variantStart': 'current', 'variantEnd': 'current',
                               'width': 1920, 'height': 1080},
            'frames': [make_good_frame(i, 0.020, 0.075, read_offset=(3 + i % 5)) for i in range(1, 201)]}
    r_good = analyze_capture(good)
    assert r_good['valid'], f'Expected valid: {r_good["validity_errors"]}'
    assert r_good['frames_paired'] == 200
    assert abs(r_good['aa_total_us']['p95'] - 95.0) < 1e-6

    # 2. Missing copy span on > 1% of frames -> invalid
    missing = json.loads(json.dumps(good))
    for i in range(5):
        missing['frames'][i]['gpu'] = [{'name': SPAN_RESOLVE, 'startMs': 2.0, 'ms': 0.075}]
    r_miss = analyze_capture(missing)
    assert not r_miss['valid'] and r_miss['frames_incomplete'] == 5

    # 3. Selective loss on slow frames even below 1% (1 slow frame missing out of 200 = 0.5%) -> flagged!
    sel = json.loads(json.dumps(good))
    sel['frames'][10]['frameMs'] = 30.0
    sel['frames'][10]['gpu'] = None
    r_sel = analyze_capture(sel)
    assert r_sel['selective_loss_suspected'] and not r_sel['valid']

    # 4. Duplicate frame IDs & duplicate AA span inside one frame -> invalid
    dup = json.loads(json.dumps(good))
    dup['frames'].append(make_good_frame(1, 0.02, 0.07))
    dup['frames'][2]['gpu'].append({'name': SPAN_RESOLVE, 'startMs': 2.5, 'ms': 0.05})
    r_dup = analyze_capture(dup)
    assert not r_dup['valid'] and r_dup['duplicate_frame_ids'] == 1 and r_dup['frames_invalid'] == 1

    # 5. Disabled AA frame & resolution change -> invalid
    chg = json.loads(json.dumps(good))
    chg['frames'][3]['taa']['active'] = False
    chg['frames'][4]['taa']['w'] = 1280
    r_chg = analyze_capture(chg)
    assert not r_chg['valid'] and r_chg['frames_disabled'] == 1 and len(r_chg['dimensions']) == 2

    # 6. Dropped spans and omitted spans reported
    drop = json.loads(json.dumps(good))
    drop['gpuSpansDropped'] = 2
    drop['gpuSpansOmitted'] = 3
    r_drop = analyze_capture(drop)
    assert not r_drop['valid'] and r_drop['gpu_omitted_spans'] == 3

    # 7. Paired delta check (valid & comparable)
    cand = json.loads(json.dumps(good))
    for fr in cand['frames']:
        fr['gpu'][2]['ms'] = 0.125  # +50 us
    cmp = compare_reports(r_good, analyze_capture(cand))
    assert cmp['both_valid'] and cmp['comparable'] and abs(cmp['aa_p95_delta_us'] - 50.0) < 1e-6 and cmp['within_100us_budget'] is True

    # 8. Cross-capture dimension mismatch (1920x1080 vs 1280x1080) -> incomparable & budget verdict suppressed
    dim_cand = json.loads(json.dumps(good))
    dim_cand['taaDiagnostics']['width'] = 1280
    for fr in dim_cand['frames']:
        fr['taa']['w'] = 1280
    r_dim = analyze_capture(dim_cand)
    assert r_dim['valid'], f'Expected single-capture 1280x1080 valid: {r_dim["validity_errors"]}'
    cmp_dim = compare_reports(r_good, r_dim)
    assert not cmp_dim['comparable'] and cmp_dim['within_100us_budget'] is None

    # 9. Missing per-frame `taa` metadata -> invalid & budget verdict suppressed
    no_meta = json.loads(json.dumps(good))
    for fr in no_meta['frames']:
        del fr['taa']
    r_no_meta = analyze_capture(no_meta)
    assert not r_no_meta['valid'] and compare_reports(r_good, r_no_meta)['within_100us_budget'] is None

    # 10. Candidate reports gpuError -> invalid & budget verdict suppressed (never True!)
    err_cand = json.loads(json.dumps(good))
    err_cand['gpuError'] = 'InvalidOperation'
    r_err = analyze_capture(err_cand)
    assert not r_err['valid'] and compare_reports(r_good, r_err)['within_100us_budget'] is None

    # 11. Exactly 64 spans (saturation) -> flagged invalid & budget verdict suppressed
    sat = json.loads(json.dumps(good))
    sat['frames'][0]['gpu'].extend({'name': f'extra:{k}', 'startMs': 0.1, 'ms': 0.01} for k in range(61))
    assert len(sat['frames'][0]['gpu']) == 64
    r_sat = analyze_capture(sat)
    assert not r_sat['valid'] and r_sat['frames_at_or_above_64_spans'] == 1
    assert compare_reports(r_good, r_sat)['within_100us_budget'] is None

    # 12. Empty top-level taaDiagnostics {} -> invalid
    empty_diag = json.loads(json.dumps(good))
    empty_diag['taaDiagnostics'] = {}
    r_empty_diag = analyze_capture(empty_diag)
    assert not r_empty_diag['valid'] and compare_reports(r_good, r_empty_diag)['within_100us_budget'] is None

    # 13. Top-level taaDiagnostics dimensions disagree with per-frame dimensions -> invalid
    bad_diag_dim = json.loads(json.dumps(good))
    bad_diag_dim['taaDiagnostics']['width'] = 1280
    r_bad_diag_dim = analyze_capture(bad_diag_dim)
    assert not r_bad_diag_dim['valid'] and compare_reports(r_good, r_bad_diag_dim)['within_100us_budget'] is None

    # 14. Missing variantStart/variantEnd in taaDiagnostics -> invalid
    bad_diag_var = json.loads(json.dumps(good))
    del bad_diag_var['taaDiagnostics']['variantEnd']
    r_bad_diag_var = analyze_capture(bad_diag_var)
    assert not r_bad_diag_var['valid'] and compare_reports(r_good, r_bad_diag_var)['within_100us_budget'] is None

    print('[PASS] taa-frame-report self-test (14/14 fabricated scenarios verified)', flush=True)


def main():
    parser = argparse.ArgumentParser(description='Offline .dlframe JSON AA timing analyzer (M1.2)')
    parser.add_argument('files', nargs='*', type=Path, help='One capture JSON, or baseline + candidate with --compare')
    parser.add_argument('--compare', action='store_true', help='Compare baseline and candidate captures')
    parser.add_argument('--legacy-no-copy-span', action='store_true',
                        help='Allow older captures that only recorded vh:lod anti-aliasing (no depth copy span)')
    parser.add_argument('--self-test', action='store_true', help='Run fabricated-record unit tests')
    args = parser.parse_args()

    if args.self_test:
        self_test()
        if not args.files:
            return

    if args.compare:
        if len(args.files) != 2:
            raise SystemExit('--compare requires exactly 2 capture JSON files (baseline candidate)')
        base = analyze_capture(json.loads(args.files[0].read_text('utf-8')), not args.legacy_no_copy_span)
        cand = analyze_capture(json.loads(args.files[1].read_text('utf-8')), not args.legacy_no_copy_span)
        print(json.dumps({'baseline': base, 'candidate': cand, 'comparison': compare_reports(base, cand)}, indent=2))
        return

    for path in args.files:
        rep = analyze_capture(json.loads(path.read_text('utf-8')), not args.legacy_no_copy_span)
        print(json.dumps({'file': str(path), 'report': rep}, indent=2))


if __name__ == '__main__':
    main()
