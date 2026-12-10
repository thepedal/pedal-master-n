# Bad input (v1.2.1): a NaN, an infinite or a huge sample from upstream must not
# stick in the engine. Before v1.2.1 one NaN sample made the output NaN for good.
# The output must stay finite throughout and, once the delay lines have flushed,
# match a run on the clean signal. Run with and without the silent-input sleep.
# usage: python3 bad_input.py <cs-harness>
import numpy as np, subprocess, sys, tempfile
exe = sys.argv[1]; tmp = tempfile.mkdtemp(); sr = 48000
rng = np.random.default_rng(5)
n = 4 * sr; t = np.arange(n) / sr
L = (0.3 * np.sin(2*np.pi*110*t) + 0.1 * rng.standard_normal(n)) * 32768 * 0.5
clean = np.stack([L, 0.9 * L], 1)
def run(x, extra):
    x.astype(np.float32).tofile(f'{tmp}/i')
    # Lim Gain +11.9 dB, ceiling -1.0 dBTP: the settings of the song that showed the bug.
    subprocess.run([exe, f'{tmp}/i', f'{tmp}/o', f'{tmp}/m', str(sr), '256', '19=119', '20=50'] + extra,
                   check=True, capture_output=True)
    y = np.fromfile(f'{tmp}/o', np.float32).reshape(-1, 2)
    m = open(f'{tmp}/m').read()
    return y, ('nan' not in m.lower() and 'inf' not in m.lower())
ok_all = True
for extra in ([], ['--sleep']):
    ref, _ = run(clean, extra)
    for name in ('NaN', '+Inf', '-Inf', '1e30', 'NaN burst 0.1 s', 'NaN for 1 s'):
        x = clean.copy()
        if name == 'NaN burst 0.1 s': x[sr:sr + sr // 10] = np.nan
        elif name == 'NaN for 1 s':   x[sr:2 * sr] = np.nan
        else: x[sr, 0] = {'NaN': np.nan, '+Inf': np.inf, '-Inf': -np.inf, '1e30': 1e30}[name]
        y, meters_ok = run(x, extra)
        finite = bool(np.isfinite(y).all())
        late = float(np.abs(y[3 * sr:] - ref[3 * sr:]).max())
        ok = finite and meters_ok and late < 0.01
        ok_all &= ok
        print(f'{name:16s} {"sleep" if extra else "     "}  output finite: {finite}  meters finite: {meters_ok}  '
              f'max |diff| vs clean after 3 s: {late:.3g}  {"OK" if ok else "FAIL"}')
print('all OK' if ok_all else 'FAILED')
sys.exit(0 if ok_all else 1)
