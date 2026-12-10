// Pedal Master N — the mastering engine (pure C#, no host types).
//
// A port of the Buzz 1503 native machine's DSP (PedalMasterN.cpp v0.4.0): same
// parameters, same arithmetic, same latency, optimised for ReBuzz. The ReBuzz machine
// class (PedalMasterN.cs) only adapts the host's Sample[] buffers and
// parameter setters to this class; the test harness drives it directly.
//
// Signal chain (every section switches in and out click-free):
//
//   In → DC blocker → Input trim → EQ (Low Cut, Low Shelf, Low Dip, High Shelf, Tilt)
//      → Glue compressor (stereo-linked, SC high-pass, parallel Mix, Makeup)
//      → Stereo (Low Mono, Width — M/S)
//      → True-peak limiter (Gain, Ceiling in dBTP, Release, 2 ms look-ahead)
//      → [master meters] → Match / Bypass → Dither → Out
//
// Differences from the native machine, all below audibility (tests/equivalence.py:
// within -97 dBFS of it, -132 dBFS in most cases):
//   - sections that are off or exactly flat are skipped and restart from rest
//     when needed again (see "Section skipping");
//   - the limiter detector evaluates all 8 phases at once (different rounding in
//     the last bit) and is skipped when a bound shows no peak can reach the
//     ceiling (same attenuation);
//   - while the compressor is off its envelopes are tracked every EQ_STEP samples;
//   - Tilt is a trapezoidal one-pole with coefficient ramps (same response; the
//     native biquad jolted a little while gliding);
//   - no MXCSR flush-to-zero (the host owns the thread); the two float
//     envelopes that can decay into the denormal range are flushed explicitly
//     (Core §30);
//   - the meter link is a direct method call (ReadMeters) instead of a GUI
//     message, filling the same values the protocol v2 reply carried;
//   - v1.2: stereo filters run both channels in one Vector128<double> (bit-
//     identical); Low Mono's mid LR4 sum is one all-pass; the limiter detector
//     and the true-peak meter test a tighter bound (central taps exact) before
//     their full search; metering runs only while it is read or Match is on;
//     the dry and master K-weighting run as one 4-lane filter;
//   - v1.2.1: NaN and infinite input samples become 0 and the input is clamped at
//     +60 dBFS (the native machine would stick on NaN), and the engine restarts
//     itself if non-finite state is ever found (see Sanitize, Healthy).
//
// MIT License — Copyright (c) 2026 thepedal. See LICENSE.

using System;
using System.Runtime.Intrinsics;
using System.Threading;

namespace PedalMasterN
{
    // One meter reading: every value covers the time since that slot was last read.
    // The output values measure the master: after the limiter, before Bypass,
    // Match and Dither.
    public sealed class MeterFrame
    {
        public int   SampleRate, Latency;
        public float InPkL, InPkR, InMsL, InMsR;       // input: sample peak, mean square (1.0 = 0 dBFS)
        public float OutTpL, OutTpR, OutMsL, OutMsR;   // output: true peak, mean square
        public float CompGr, LimGr;                    // max gain reduction, dB (>= 0)
        public float MatchDb;                          // master loudness minus dry loudness, LU
        public readonly float[] Blocks = new float[MasterEngine.LOUD_BLOCK_CAP];
        public int   BlockCount, Dropped;
        public float LL, LR, RR;                       // output correlation means
    }

    public sealed class MasterEngine
    {
        // ── Parameter indices (order = the machine's parameter order) ─────────
        public const int P_INPUT = 0,
            P_EQ = 1, P_LOWCUT = 2, P_LOWFREQ = 3, P_LOWGAIN = 4, P_HIGHFREQ = 5, P_HIGHGAIN = 6, P_TILT = 7,
            P_COMP = 8, P_THRESH = 9, P_RATIO = 10, P_ATTACK = 11, P_RELEASE = 12, P_SCHPF = 13, P_MAKEUP = 14, P_MIX = 15,
            P_LOWMONO = 16, P_WIDTH = 17,
            P_LIMITER = 18, P_LIMGAIN = 19, P_CEILING = 20, P_LIMREL = 21,
            P_BYPASS = 22,
            P_SLOPE = 23, P_MATCH = 24, P_DITHER = 25,
            P_LOWDIP = 26, P_LOWSHAPE = 27,
            P_COUNT = 28;

        // Defaults, in parameter order (mirrors the ParameterDecls).
        public static readonly int[] Defaults =
        {
            240,                         // Input 0 dB
            1, 0, 50, 120, 75, 120, 60,  // EQ on, Low Cut off, 100 Hz, 0 dB, 10 kHz, 0 dB, flat
            0, 60, 1, 4, 4, 0, 0, 100,   // Comp off, -10 dB, 2:1, 10 ms, Auto, SC off, 0 dB, 100 %
            0, 100,                      // Low Mono off, Width 100 %
            1, 0, 50, 50,                // Limiter on, Gain 0 dB, Ceiling -1.0 dBTP, Release 100 ms
            0,                           // Bypass off
            1, 0, 0,                     // Slope 24 dB/oct, Match off, Dither off
            0, 0,                        // Low Dip off, Low Shape Clean
        };

        // ── Constants ─────────────────────────────────────────────────────────
        const float FULL_SCALE = 32768.0f;           // ±32768 → 1.0 = 0 dBFS
        const float SMOOTH_SECONDS = 0.010f;         // parameter glides, ~10 ms

        static readonly float[] RATIOS      = { 1.5f, 2.0f, 3.0f, 4.0f, 6.0f, 10.0f };
        static readonly float[] ATTACKS_MS  = { 0.1f, 0.3f, 1.0f, 3.0f, 10.0f, 30.0f };
        static readonly float[] RELEASES_MS = { 100.0f, 300.0f, 600.0f, 1200.0f };
        const int REL_AUTO = 4;
        static readonly float[] SC_HPF_HZ   = { 0.0f, 60.0f, 90.0f, 120.0f, 150.0f };

        // Vintage-style low end.
        const double DIP_RATIO = 3.0;                // dip centre = 3 × Low Freq
        const double DIP_Q = 0.9;                    // broad, like a passive network
        const double SHELF_K_CLEAN = 1.4142135623730951;   // sqrt(2): Q 0.707, no overshoot
        const double SHELF_K_VINTAGE = 1.0 / 1.2;          // Q 1.2: resonant corner

        // Limiter geometry.
        const double LOOKAHEAD_S = 0.002;
        const int TP_DELAY = Interp.DET_HALF - 1;    // detector interval delay
        const int RING = 2048;                       // delay rings (power of two)
        const int MAX_LOOK = 1000;                   // look-ahead cap (192 kHz → 384)
        const int EQ_STEP = 16;                      // samples between filter redesigns while gliding
        const double MATCH_TAU = 2.0;                // loudness averaging for Match, seconds
        const double MATCH_MAX_DB = 30.0;
        public const int MAX_BLOCK = 256;            // processing chunk (as MAX_BUFFER_LENGTH)

        public const int METER_SLOTS = 4;            // 0 = panel, 1..3 = meter windows
        public const int LOUD_BLOCK_CAP = 64;

        // ── Value mappings (shared with DescribeValue) ────────────────────────
        static double LogMap(int v, int vmin, int vmax, double lo, double hi)
        {
            double t = (double)(v - vmin) / (vmax - vmin);
            return lo * Math.Pow(hi / lo, t);
        }
        public static double LowCutHz   (int v) => LogMap(v, 1, 100, 10.0, 250.0);
        public static double LowShelfHz (int v) => LogMap(v, 0, 100, 25.0, 400.0);
        public static double HighShelfHz(int v) => LogMap(v, 0, 100, 1250.0, 20000.0);
        public static double LowMonoHz  (int v) => LogMap(v, 1, 100, 40.0, 300.0);
        public static double LimRelMs   (int v) => LogMap(v, 0, 100, 10.0, 1000.0);
        public static float InputDb  (int v) => (v - 240) * 0.1f;
        public static float DipDb    (int v) => v * 0.1f;
        public static float ShelfDb  (int v) => (v - 120) * 0.1f;
        public static float TiltDb   (int v) => (v - 60) * 0.1f;
        public static float ThreshDb (int v) => -40.0f + v * 0.5f;
        public static float MakeupDb (int v) => v * 0.1f;
        public static float LimGainDb(int v) => v * 0.1f;
        public static float CeilingDb(int v) => (v - 60) * 0.1f;
        static float DbToLin(float db) => MathF.Pow(10.0f, db / 20.0f);

        public static int LatencyFor(int rate)
        {
            if (rate <= 0) rate = 44100;
            int look = (int)(LOOKAHEAD_S * rate + 0.5);
            if (look < 1) look = 1;
            if (look > MAX_LOOK) look = MAX_LOOK;
            return look - 1 + TP_DELAY + 1;
        }

        // ── State ─────────────────────────────────────────────────────────────
        // Parameter values (written by the machine's setters, read in Process).
        public readonly int[] V = (int[])Defaults.Clone();

        int sr;
        volatile int latency;
        bool first = true;
        bool anyAudible;

        // Glided per-sample values.
        float gIn = 1, eqMix = 1, lcMix = 0, compOn = 0, makeup = 1, mix = 1;
        float lmMix = 0, width = 1, limOn = 1, limGain = 1, ceilLin = 1, bypass = 0;
        float slopeMix = 1, gMaster = 1, gDry = 1;          // 24 dB/oct share; Match gains
        float kGlide = 1;

        // EQ (block-rate glide of the design values).
        double lcHz = 20, lsHz = 100, lsDb = 0, hsHz = 10000, hsDb = 0, tiltDb = 0;
        double lsK = SHELF_K_CLEAN, dipDb = 0;               // shelf corner, dip depth (<= 0)
        double lmHz = 120;
        // Stereo filters run left and right together (two-lane vectors, Dsp.cs).
        readonly SvfV lowCut = new SvfV(), lowCut24a = new SvfV(), lowCut24b = new SvfV();
        readonly SvfV lowShelf = new SvfV(), highShelf = new SvfV(), lowDip = new SvfV();
        readonly SvfV dcBlock = new SvfV();                   // 5 Hz, always on
        readonly Tilt1V tilt = new Tilt1V();                  // first order, fixed 1 kHz pivot
        // Low Mono, on (mid, side): an LR4 crossover's low and high halves summed are
        // exactly a 2nd-order all-pass, so the mid channel needs one filter (lane 0
        // of lmA; lmB passes it through) while the side channel gets the LR4 high-pass
        // (lane 1 of both).
        readonly SvfV lmA = new SvfV(), lmB = new SvfV();
        int scHpfSel = -1;
        readonly BiquadV scHpf = new BiquadV();

        // Compressor (gain reduction in dB, >= 0).
        float grFast, grSlow;
        double detMs;

        // Limiter.
        int look = 96;                                        // look-ahead, samples
        readonly Mirror hist = new Mirror(Interp.DET_TAPS);   // detector history
        // max(|L|, |R|) of the same samples, mirrored like hist: the bound test reads
        // one window instead of two.
        readonly float[] pkRing = new float[2 * Interp.DET_TAPS];
        float prevPk;
        readonly float[] dqVal = new float[RING];
        readonly int[] dqIdx = new int[RING];
        int dqHead, dqTail;                                   // monotonic min deque
        readonly float[] box = new float[RING];
        double boxSum; int boxPos;
        float relState = 1;
        int sampleIdx;
        readonly float[] dPreL = new float[RING], dPreR = new float[RING];
        readonly float[] dLimL = new float[RING], dLimR = new float[RING];
        readonly float[] dRawL = new float[RING], dRawR = new float[RING];
        int dw;

        // Output metering.
        readonly Mirror mh = new Mirror(Interp.TP_TAPS);      // output true-peak meter history
        // K-weighting (BS.1770): lanes = dry L, dry R (for Match), master L, master R.
        readonly BiquadV4 kS = new BiquadV4(), kH = new BiquadV4();
        int blockLen, blockFill;
        double blockSum;

        // Match: K-weighted loudness of the dry input vs the master, per 100 ms block.
        double inBlockSum;
        double avgIn, avgOut;
        volatile float matchDb;

        // Dither.
        uint rng = 0x9E3779B9u;
        float e0L, e1L, e2L, e0R, e1R, e2R;

        // Meter accumulators, one per reader slot.
        sealed class MeterAcc
        {
            public float inPkL, inPkR, outTpL, outTpR;
            public double inSqL, inSqR, outSqL, outSqR;
            public float compGr, limGr;
            public double count;
            public readonly float[] blocks = new float[LOUD_BLOCK_CAP];
            public int nBlocks, dropped;
            public double cLL, cLR, cRR;

            public void Clear()
            {
                inPkL = inPkR = outTpL = outTpR = 0.0f;
                inSqL = inSqR = outSqL = outSqR = 0.0;
                compGr = limGr = 0.0f;
                count = 0.0;
                nBlocks = dropped = 0;
                cLL = cLR = cRR = 0.0;
            }
        }
        readonly MeterAcc[] meterAcc = new MeterAcc[METER_SLOTS];
        int meterLock;

        // Metering (levels, true peak, K-weighted loudness, correlation, the dry
        // loudness for Match) only runs while somebody uses it: a meter display read
        // it within the last second, or Match is on. With the parameter window and
        // the meter window closed it costs nothing.
        long clock;                     // samples processed
        // The highest master true peak since any slot was last read: every slot's
        // peak is at least this, so a window that can't exceed it can't change any
        // slot, and its interpolation is skipped. Reset by every read.
        float tpFloorL, tpFloorR;
        int readSeq, readSeqSeen;
        long lastReadClock = long.MinValue / 2;
        bool meteringWas, settling;
        readonly float[] doneBlocks = new float[4];

        void LockMeters()   { while (Interlocked.Exchange(ref meterLock, 1) != 0) Thread.SpinWait(1); }
        void UnlockMeters() { Volatile.Write(ref meterLock, 0); }

        public MasterEngine()
        {
            for (int s = 0; s < METER_SLOTS; s++) { meterAcc[s] = new MeterAcc(); meterAcc[s].Clear(); }
        }

        public int SampleRate => sr;
        public int Latency => latency;
        public float MatchDb => matchDb;

        // ── Configure: everything that depends on the sample rate ─────────────
        // Redesigns the fixed filters and resets the limiter, delay lines and
        // loudness blocks.
        public void Configure(int rate)
        {
            if (rate <= 0) rate = 44100;
            sr = rate;
            kGlide = 1.0f - MathF.Exp(-1.0f / (SMOOTH_SECONDS * sr));
            kEq = 1.0 - Math.Exp(-(double)EQ_STEP / (SMOOTH_SECONDS * sr));

            look = (int)(LOOKAHEAD_S * sr + 0.5);
            if (look < 1) look = 1;
            if (look > MAX_LOOK) look = MAX_LOOK;
            latency = look - 1 + TP_DELAY + 1;

            Array.Clear(dPreL); Array.Clear(dPreR); Array.Clear(dLimL); Array.Clear(dLimR);
            Array.Clear(dRawL); Array.Clear(dRawR);
            for (int j = 0; j < RING; j++) box[j] = 1.0f;
            boxSum = look; boxPos = 0; dqHead = dqTail = 0; relState = 1; prevPk = 0;
            hist.Reset(); mh.Reset(); Array.Clear(pkRing); dw = 0; sampleIdx = 0;

            kS.KShelf(sr); kH.KHighPass(sr); kS.Reset(); kH.Reset();
            inBlockSum = 0; avgIn = avgOut = 0; matchDb = 0.0f;
            e0L = e1L = e2L = e0R = e1R = e2R = 0.0f;
            dcBlock.HighPass(sr, 5.0, 0.70710678); dcBlock.Apply(0); dcBlock.Reset();
            blockLen = (sr + 5) / 10; blockFill = 0; blockSum = 0;

            lowCut.Reset(); lowCut24a.Reset(); lowCut24b.Reset(); lowShelf.Reset(); highShelf.Reset(); tilt.Reset();
            lowDip.Reset();
            lmA.Reset(); lmB.Reset();
            scHpf.Reset(); scHpfSel = -1;
            lc12Live = lc24Live = lsLive = dipLive = hsLive = tiltLive = lmLive = false;
            // The loudness filters and blocks were just reset, as if metering had been
            // running: if it is in use from the start nothing needs restarting or settling.
            meteringWas = true; settling = false;
            first = true;
        }

        // After a stretch of idling (see Idle): land every glide straight on its
        // target, so a parameter changed in the silence doesn't sweep through
        // the first notes.
        public void Wake() { first = true; }

        // ── Block-rate glide of the filter design values ──────────────────────
        // Targets are computed once per block (CacheEqTargets); the glide itself
        // runs every EQ_STEP samples and returns at once when everything is settled.
        double tLcHz, tLsHz, tLsDb, tHsHz, tHsDb, tTilt, tLsK, tDip, tLmHz;
        bool tLcOn, tLmOn;
        double kEq;                                   // glide coefficient per EQ_STEP, per sample rate

        void CacheEqTargets()
        {
            var v = V;
            tLcOn = v[P_LOWCUT] > 0;   if (tLcOn) tLcHz = LowCutHz(v[P_LOWCUT]);
            tLsHz = LowShelfHz(v[P_LOWFREQ]);
            tLsDb = ShelfDb(v[P_LOWGAIN]);
            tHsHz = HighShelfHz(v[P_HIGHFREQ]);
            tHsDb = ShelfDb(v[P_HIGHGAIN]);
            tTilt = TiltDb(v[P_TILT]);
            tLsK  = v[P_LOWSHAPE] != 0 ? SHELF_K_VINTAGE : SHELF_K_CLEAN;
            tDip  = -DipDb(v[P_LOWDIP]);
            tLmOn = v[P_LOWMONO] > 0;  if (tLmOn) tLmHz = LowMonoHz(v[P_LOWMONO]);
        }

        void UpdateEq(int n, bool snap, float lcMixNow, float lmMixNow)
        {
            double k = snap ? 1.0 : kEq;

            // A frequency whose section is fully faded out jumps straight to its target,
            // so switching the section on never sweeps the filter through the audio.
            bool dirty = snap;
            if (tLcOn)
            {
                if (lcMixNow == 0.0f && lcHz != tLcHz) { lcHz = tLcHz; dirty = true; }
                else if (GlideLog(ref lcHz, tLcHz, k)) dirty = true;
            }
            dirty |= GlideLog(ref lsHz, tLsHz, k);
            dirty |= GlideLin(ref lsDb, tLsDb, k);
            dirty |= GlideLog(ref hsHz, tHsHz, k);
            dirty |= GlideLin(ref hsDb, tHsDb, k);
            dirty |= GlideLin(ref tiltDb, tTilt, k);
            dirty |= GlideLin(ref lsK, tLsK, k);               // Clean ↔ Vintage morphs
            dirty |= GlideLin(ref dipDb, tDip, k);
            int ramp = snap ? 0 : n;               // coefficients move linearly across the step
            if (dirty)
            {
                double fmax = 0.45 * sr;           // keep designs below Nyquist at low sample rates
                double fc = lcHz < fmax ? lcHz : fmax;
                lowCut.HighPass(sr, fc, 0.70710678);      lowCut.Apply(ramp);
                lowCut24a.HighPass(sr, fc, 0.54119610);   lowCut24a.Apply(ramp);   // 4th-order Butterworth
                lowCut24b.HighPass(sr, fc, 1.30656296);   lowCut24b.Apply(ramp);
                lowShelf.LowShelf(sr, lsHz < fmax ? lsHz : fmax, lsDb, lsK);    lowShelf.Apply(ramp);
                double fd = DIP_RATIO * lsHz;
                lowDip.Bell(sr, fd < fmax ? fd : fmax, dipDb, DIP_Q);           lowDip.Apply(ramp);
                highShelf.HighShelf(sr, hsHz < fmax ? hsHz : fmax, hsDb);       highShelf.Apply(ramp);
                tilt.Design(sr, 1000.0, tiltDb);             tilt.Apply(ramp);
            }

            bool lmDirty = snap;
            if (tLmOn)
            {
                if (lmMixNow == 0.0f && lmHz != tLmHz) { lmHz = tLmHz; lmDirty = true; }
                else if (GlideLog(ref lmHz, tLmHz, k)) lmDirty = true;
            }
            if (lmDirty)
            {
                const double q = 0.70710678;       // Butterworth² = Linkwitz-Riley 4th order
                lmA.AllPass(sr, lmHz, q, 0);  lmA.HighPass(sr, lmHz, q, 1);  lmA.Apply(ramp);
                lmB.Through(sr, lmHz, q, 0);  lmB.HighPass(sr, lmHz, q, 1);  lmB.Apply(ramp);
            }

            int sel = V[P_SCHPF];
            if (sel != scHpfSel)
            {
                if (sel > 0 && sel < SC_HPF_HZ.Length) scHpf.HighPass(sr, SC_HPF_HZ[sel], 0.70710678);
                scHpf.Reset();
                scHpfSel = sel;
            }
        }

        static bool GlideLog(ref double cur, double tgt, double k)
        {
            if (cur == tgt) return false;
            double lc = Math.Log(cur), lt = Math.Log(tgt);
            lc += (lt - lc) * k;
            cur = Math.Abs(lt - lc) < 1e-4 ? tgt : Math.Exp(lc);
            return true;
        }

        static bool GlideLin(ref double cur, double tgt, double k)
        {
            if (cur == tgt) return false;
            cur += (tgt - cur) * k;
            if (Math.Abs(tgt - cur) < 0.005) cur = tgt;
            return true;
        }

        static float Glide(float cur, float tgt, float k)
        {
            cur += (tgt - cur) * k;
            return MathF.Abs(tgt - cur) < 1e-4f ? tgt : cur;
        }

        // ── Section skipping ──────────────────────────────────────────────────
        // A section that is switched off (fully faded out) or exactly flat is not
        // computed at all. Its filter state is then stale, so it restarts from rest
        // the moment it is needed again; that happens only while its crossfade or
        // its gain is still at (or within a hair of) neutral, so it is inaudible.
        bool lc12Live, lc24Live, lsLive, dipLive, hsLive, tiltLive, lmLive;

        static bool Engage(bool run, ref bool live, SvfV a, SvfV b = null)
        {
            if (run && !live) { a.Reset(); b?.Reset(); }
            live = run;
            return run;
        }

        // ── Work ──────────────────────────────────────────────────────────────
        // io: interleaved L,R (±32768), n frames, processed in place.
        // read = false treats the input as silence (no WM_READ).
        // Returns true if the (pre-dither) output is audible.
        public bool Work(Span<float> io, int n, int rate, bool read)
        {
            if (!read) io.Slice(0, 2 * n).Clear();
            else Sanitize(io.Slice(0, 2 * n));
            if (rate > 0 && rate != sr) Configure(rate);
            if (sr == 0) Configure(44100);

            bool audible = false;
            for (int done = 0; done < n; done += MAX_BLOCK)
            {
                int m = n - done < MAX_BLOCK ? n - done : MAX_BLOCK;
                var chunk = io.Slice(2 * done, 2 * m);
                Process(chunk, m);
                if (!Healthy(chunk)) { Sanitize(chunk); Recover(); }
                if (anyAudible) audible = true;
            }
            return audible;
        }

        // ── Bad input (v1.2.1) ────────────────────────────────────────────────
        // A single NaN or infinite sample from upstream used to stay in the IIR
        // filters for good (the DC blocker first of all): from then on the output was
        // NaN and every meter read nonsense until the song was reloaded. Every input
        // sample is now checked: NaN and ±Inf become 0, and anything beyond +60 dBFS
        // is clamped there (so the input trim and limiter gain can't overflow a
        // float). Returns true if anything had to be changed.
        public const float INPUT_LIMIT = FULL_SCALE * 1024.0f;  // +60 dBFS

        public static bool Sanitize(Span<float> s)
        {
            bool bad = false;
            int i = 0;
            if (Vector256.IsHardwareAccelerated && s.Length >= Vector256<float>.Count)
            {
                var lim = Vector256.Create(INPUT_LIMIT);
                var nlim = Vector256.Create(-INPUT_LIMIT);
                var zero = Vector256<float>.Zero;
                ref float r0 = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(s);
                for (; i <= s.Length - Vector256<float>.Count; i += Vector256<float>.Count)
                {
                    var x = Vector256.LoadUnsafe(ref r0, (nuint)i);
                    // x - x is 0 exactly when x is finite (NaN or Inf give NaN).
                    var finite = Vector256.Equals(x - x, zero);
                    var ok = finite & Vector256.LessThanOrEqual(Vector256.Abs(x), lim);
                    if (ok.ExtractMostSignificantBits() != 0xFFu)
                    {
                        bad = true;
                        var c = Vector256.Min(Vector256.Max(Vector256.ConditionalSelect(finite, x, zero), nlim), lim);
                        c.StoreUnsafe(ref r0, (nuint)i);
                    }
                }
            }
            for (; i < s.Length; i++)
            {
                float x = s[i];
                if (!float.IsFinite(x)) { s[i] = 0.0f; bad = true; }
                else if (x > INPUT_LIMIT) { s[i] = INPUT_LIMIT; bad = true; }
                else if (x < -INPUT_LIMIT) { s[i] = -INPUT_LIMIT; bad = true; }
            }
            return bad;
        }

        // Safety net behind Sanitize: if a non-finite value ever got into the state
        // anyway, start the engine again instead of staying stuck on NaN. A sum is
        // finite only if every term is; the last output pair carries the filters.
        bool Healthy(Span<float> chunk)
        {
            double s = detMs + grFast + grSlow + prevPk + relState + boxSum
                     + blockSum + inBlockSum + avgIn + avgOut
                     + chunk[chunk.Length - 2] + chunk[chunk.Length - 1];
            return double.IsFinite(s);
        }

        void Recover()
        {
            Configure(sr);
            detMs = 0; grFast = grSlow = 0;
            tpFloorL = tpFloorR = 0;
            LockMeters();
            for (int sl = 0; sl < METER_SLOTS; sl++) meterAcc[sl].Clear();
            UnlockMeters();
            Recoveries++;
        }

        // How many times the engine had to restart (shown nowhere; for tests).
        public int Recoveries { get; private set; }

        int Clamp(int v, int max) => v < 0 ? 0 : v > max ? max : v;

        static float StaticGr(double det, float thr, float slope, float knee)
        {
            float db = det > 1e-12 ? 10.0f * (float)Math.Log10(det) : -120.0f;
            float over = db - thr;
            if (2 * over < -knee) return 0.0f;
            if (2 * over > knee) return over * slope;
            float t = over + knee / 2; return slope * t * t / (2 * knee);
        }

        void Process(Span<float> ps, int n)
        {
            var v = V;
            // ── Targets ──
            float tIn     = DbToLin(InputDb(v[P_INPUT]));
            float tEq     = v[P_EQ] != 0 ? 1.0f : 0.0f;
            float tLc     = (v[P_EQ] != 0 && v[P_LOWCUT] > 0) ? 1.0f : 0.0f;
            float tComp   = v[P_COMP] != 0 ? 1.0f : 0.0f;
            float tMakeup = DbToLin(MakeupDb(v[P_MAKEUP]));
            float tMix    = v[P_MIX] * 0.01f;
            float tLm     = v[P_LOWMONO] > 0 ? 1.0f : 0.0f;
            float tWidth  = v[P_WIDTH] * 0.01f;
            float tLim    = v[P_LIMITER] != 0 ? 1.0f : 0.0f;
            float tLimG   = DbToLin(LimGainDb(v[P_LIMGAIN]));
            float tCeil   = FULL_SCALE * DbToLin(CeilingDb(v[P_CEILING]));
            float tByp    = v[P_BYPASS] != 0 ? 1.0f : 0.0f;
            float tSlope  = v[P_SLOPE] != 0 ? 1.0f : 0.0f;

            // Match: turn the louder of master and dry down to the other's loudness.
            float mdb = v[P_MATCH] != 0 ? matchDb : 0.0f;
            float tGM = mdb > 0 ? DbToLin(-mdb) : 1.0f;
            float tGD = mdb < 0 ? DbToLin(mdb) : 1.0f;
            float kMatch = 1.0f - MathF.Exp(-1.0f / (0.1f * sr));      // 100 ms glide

            int   dither = v[P_DITHER];
            float qStep  = dither == 1 ? 1.0f / 256.0f : 1.0f;         // ±32768 units: 1.0 = one 16-bit LSB
            float qInv   = 1.0f / qStep;

            CacheEqTargets();
            bool snapEq = first;
            if (first)
            {
                this.gIn = tIn; this.eqMix = tEq; this.lcMix = tLc; this.compOn = tComp; this.makeup = tMakeup; this.mix = tMix;
                this.lmMix = tLm; this.width = tWidth; this.limOn = tLim; this.limGain = tLimG; this.ceilLin = tCeil; this.bypass = tByp;
                this.slopeMix = tSlope; this.gMaster = tGM; this.gDry = tGD;
                first = false;
            }

            // Hot state into locals (the JIT keeps them in registers), written back below.
            float gIn = this.gIn, eqMix = this.eqMix, lcMix = this.lcMix, compOn = this.compOn, makeup = this.makeup,
                  mix = this.mix, lmMix = this.lmMix, width = this.width, limOn = this.limOn, limGain = this.limGain,
                  ceilLin = this.ceilLin, bypass = this.bypass, slopeMix = this.slopeMix, gMaster = this.gMaster, gDry = this.gDry;
            // Glides run per sample only while something is still moving.
            bool gliding = gIn != tIn || eqMix != tEq || lcMix != tLc || compOn != tComp || makeup != tMakeup || mix != tMix
                        || lmMix != tLm || width != tWidth || limOn != tLim || limGain != tLimG || ceilLin != tCeil
                        || bypass != tByp || slopeMix != tSlope || gMaster != tGM || gDry != tGD;

            // Compressor constants.
            float thr   = ThreshDb(v[P_THRESH]);
            float ratio = RATIOS[Clamp(v[P_RATIO], 5)];
            float slope = 1.0f - 1.0f / ratio;
            const float knee = 6.0f;
            float aAtt  = 1.0f - MathF.Exp(-1.0f / (ATTACKS_MS[Clamp(v[P_ATTACK], 5)] * 0.001f * sr));
            bool  autoRel = v[P_RELEASE] >= REL_AUTO;
            float aRel  = 1.0f - MathF.Exp(-1.0f / ((autoRel ? 100.0f : RELEASES_MS[Clamp(v[P_RELEASE], 3)]) * 0.001f * sr));
            // Auto release: a second, slow envelope only builds up under sustained
            // compression (0.8 s) and lets go over 0.4 s, so short peaks recover at the
            // fast rate (~0.1 s) and long passages at roughly 1 s.
            float aSlowAtt = 1.0f - MathF.Exp(-1.0f / (0.8f * sr));
            float aSlowRel = 1.0f - MathF.Exp(-1.0f / (0.4f * sr));
            bool  useSc = v[P_SCHPF] > 0;
            // The same envelope coefficients for one update per EQ_STEP samples.
            float aAttS = 1.0f - MathF.Pow(1.0f - aAtt, EQ_STEP), aRelS = 1.0f - MathF.Pow(1.0f - aRel, EQ_STEP);
            float aSlowAttS = autoRel ? 1.0f - MathF.Pow(1.0f - aSlowAtt, EQ_STEP) : 0.0f;
            float aSlowRelS = autoRel ? 1.0f - MathF.Pow(1.0f - aSlowRel, EQ_STEP) : 1.0f;
            double aDet = 1.0 - Math.Exp(-1.0 / (0.005 * sr));

            float limRelK = 1.0f - MathF.Exp(-1.0f / ((float)LimRelMs(v[P_LIMREL]) * 0.001f * sr));
            int   look = this.look;
            float invLook = 1.0f / look;
            int   D = look - 1 + TP_DELAY + 1;              // output delay, = latency

            double detMs = this.detMs; float grFast = this.grFast, grSlow = this.grSlow;
            float prevPk = this.prevPk, relState = this.relState;
            int dqHead = this.dqHead, dqTail = this.dqTail, boxPos = this.boxPos, sampleIdx = this.sampleIdx, dw = this.dw;
            double boxSum = this.boxSum;
            int blockFill = this.blockFill, blockLen = this.blockLen;
            double blockSum = this.blockSum, inBlockSum = this.inBlockSum;
            float[] box = this.box, dqVal = this.dqVal, pkRing = this.pkRing; int[] dqIdx = this.dqIdx;
            float[] dPreL = this.dPreL, dPreR = this.dPreR, dLimL = this.dLimL, dLimR = this.dLimR, dRawL = this.dRawL, dRawR = this.dRawR;
            Mirror hist = this.hist, mh = this.mh;
            float detBound = Interp.DetBound, tpBound = Interp.TpBound;

            float k = kGlide;
            float inPkL = 0, inPkR = 0, outTpL = 0, outTpR = 0;
            double inSqL = 0, inSqR = 0, outSqL = 0, outSqR = 0;
            float maxCompGr = 0, minLimG = 1;
            anyAudible = false;
            int nDone = 0;
            double cLL = 0, cLR = 0, cRR = 0;
            const double invFs = 1.0 / FULL_SCALE;
            var vFs = Vector128.Create((double)FULL_SCALE);
            bool metering = v[P_MATCH] != 0 || clock - Volatile.Read(ref lastReadClock) < sr;
            if (metering && !meteringWas)
            {
                // Starting again after a pause: the loudness filters and blocks are
                // stale, and so is any Match estimate; start them fresh, and drop the
                // first 100 ms block while the filters settle. (The true-peak history
                // keeps running while metering is off, so it has no jump to ring on.)
                kS.Reset(); kH.Reset();
                blockFill = 0; blockSum = 0; inBlockSum = 0; settling = true;
                avgIn = avgOut = 0; matchDb = 0.0f;
            }
            meteringWas = metering;
            Volatile.Write(ref clock, clock + n);
            int seq = Volatile.Read(ref readSeq);
            if (seq != readSeqSeen) { readSeqSeen = seq; this.tpFloorL = this.tpFloorR = 0; }
            float tpFloorL = this.tpFloorL, tpFloorR = this.tpFloorR;
            const int RM = RING - 1;

            bool eqRun = false, lc12 = false, lc24 = false, ls = false, dip = false, hs = false, tl = false, lm = false;
            bool compRun = false;

            for (int s = 0; s < n; s++)
            {
                // Filter designs glide in steps of EQ_STEP samples: small enough that a
                // live frequency sweep doesn't jolt the filters. Which sections run is
                // decided at the same points.
                if ((s % EQ_STEP) == 0)
                {
                    UpdateEq(EQ_STEP, snapEq && s == 0, lcMix, lmMix);
                    eqRun = !(eqMix == 0.0f && tEq == 0.0f);
                    bool lcRun = eqRun && !(lcMix == 0.0f && tLc == 0.0f);
                    // Both slopes run while the low cut is on, so switching Slope never
                    // starts a high-pass from rest under the bass.
                    lc12 = Engage(lcRun, ref lc12Live, lowCut);
                    lc24 = Engage(lcRun, ref lc24Live, lowCut24a, lowCut24b);
                    ls   = Engage(eqRun && !lowShelf.IsUnity,  ref lsLive,  lowShelf);
                    dip  = Engage(eqRun && !lowDip.IsUnity,    ref dipLive, lowDip);
                    hs   = Engage(eqRun && !highShelf.IsUnity, ref hsLive,  highShelf);
                    bool tRun = eqRun && tiltDb != 0.0;
                    if (tRun && !tiltLive) tilt.Reset();
                    tiltLive = tl = tRun;
                    lm = !(lmMix == 0.0f && tLm == 0.0f);
                    if (lm && !lmLive) { lmA.Reset(); lmB.Reset(); }
                    lmLive = lm;
                    compRun = !(compOn == 0.0f && tComp == 0.0f);
                    if (!compRun)
                    {
                        // Compressor off: keep its envelopes on track at 1/EQ_STEP of the
                        // rate, so switching it on lands where it would have been.
                        float gr = StaticGr(detMs, thr, slope, knee);
                        grFast += (gr - grFast) * (gr > grFast ? aAttS : aRelS);
                        if (grFast < 1e-20f) grFast = 0.0f;
                        grSlow += (gr - grSlow) * (gr > grSlow ? aSlowAttS : aSlowRelS);
                        if (grSlow < 1e-20f) grSlow = 0.0f;
                    }
                }

                float inL = ps[2 * s], inR = ps[2 * s + 1];

                if (metering)
                {
                    float a = MathF.Abs(inL), b = MathF.Abs(inR);
                    if (a > inPkL) inPkL = a;
                    if (b > inPkR) inPkR = b;
                    inSqL += (double)inL * inL;
                    inSqR += (double)inR * inR;
                }

                if (gliding)
                {
                    gIn = Glide(gIn, tIn, k);         eqMix = Glide(eqMix, tEq, k);     lcMix = Glide(lcMix, tLc, k);
                    compOn = Glide(compOn, tComp, k); makeup = Glide(makeup, tMakeup, k); mix = Glide(mix, tMix, k);
                    lmMix = Glide(lmMix, tLm, k);     width = Glide(width, tWidth, k);
                    limOn = Glide(limOn, tLim, k);    limGain = Glide(limGain, tLimG, k); ceilLin = Glide(ceilLin, tCeil, k);
                    bypass = Glide(bypass, tByp, k);  slopeMix = Glide(slopeMix, tSlope, k);
                    gMaster = Glide(gMaster, tGM, kMatch); gDry = Glide(gDry, tGD, kMatch);
                }

                // ── Input trim, DC blocker (5 Hz, 2nd order, always on) ──
                // x = (left, right) from here to the limiter.
                var x = dcBlock.Run(Vector128.Create((double)(inL * gIn), inR * gIn));

                // ── EQ ──
                if (eqRun)
                {
                    var y = x;
                    if (lc12 || lc24)
                    {
                        Vector128<double> h = x, q2 = x;
                        if (lc12) h = lowCut.Run(x);                                // 12 dB/oct
                        if (lc24) q2 = lowCut24b.Run(lowCut24a.Run(x));             // 24 dB/oct
                        if (!lc12) h = q2;
                        else if (lc24) h += (q2 - h) * Vector128.Create((double)slopeMix);
                        y = x + (h - x) * Vector128.Create((double)lcMix);
                    }
                    if (ls)  y = lowShelf.Run(y);
                    if (dip) y = lowDip.Run(y);
                    if (hs)  y = highShelf.Run(y);
                    if (tl)  y = tilt.Run(y);
                    x += (y - x) * Vector128.Create((double)eqMix);
                }

                // ── Glue compressor (feed-forward, log domain, stereo-linked) ──
                // The RMS detector always runs; the per-sample gain computer only while
                // the compressor is on (off, the envelopes are tracked every EQ_STEP).
                {
                    var qv = (useSc ? scHpf.Run(x) : x) / vFs;
                    qv *= qv;
                    double q = Math.Max(qv.GetElement(0), qv.GetElement(1));   // louder side
                    detMs += (q - detMs) * aDet;
                    if (compRun)
                    {
                        float gr = StaticGr(detMs, thr, slope, knee);
                        grFast += (gr - grFast) * (gr > grFast ? aAtt : aRel);
                        if (grFast < 1e-20f) grFast = 0.0f;                 // denormal guard (Core §30)
                        float grTot = grFast;
                        if (autoRel)
                        {
                            grSlow += (gr - grSlow) * (gr > grSlow ? aSlowAtt : aSlowRel);
                            if (grSlow < 1e-20f) grSlow = 0.0f;
                            if (grSlow > grTot) grTot = grSlow;
                        }
                        float gc  = grTot > 0.0f ? DbToLin(-grTot) : 1.0f;
                        float eff = makeup * (1.0f - mix + mix * gc);
                        float g   = 1.0f + (eff - 1.0f) * compOn;
                        x *= Vector128.Create((double)g);
                        float shown = grTot * compOn * mix;
                        if (shown > maxCompGr) maxCompGr = shown;
                    }
                }

                // ── Stereo: Low Mono (LR4 on the side channel) and Width ──
                double xl, xr;
                {
                    double l0 = x.GetElement(0), r0 = x.GetElement(1);
                    double M = (l0 + r0) * 0.5, S = (l0 - r0) * 0.5;
                    if (lm)
                    {
                        var ms = Vector128.Create(M, S);
                        ms += (lmB.Run(lmA.Run(ms)) - ms) * Vector128.Create((double)lmMix);   // (all-pass mid, high-passed side)
                        M = ms.GetElement(0); S = ms.GetElement(1);
                    }
                    S *= width;
                    xl = M + S; xr = M - S;
                }

                // ── True-peak limiter ──
                // Timing, for the sample j that enters now:
                //   the detector sees the interval [j-H, j-H+1) (H = DET_HALF samples of interpolation delay);
                //   need(j-H) = max(interval(j-H), interval(j-H-1)) → attenuation a(j-H);
                //   s = min of a over the last `look` samples, r = s with release, G = mean of r over `look`;
                //   G at this step is safe for sample (j-H) - (look-1), which is what we output,
                //   so the latency is look - 1 + H.
                float pl = (float)xl, pr = (float)xr;
                float gl = pl * limGain, gr2 = pr * limGain;
                // The limiter always runs, also while switched off: restarting it cold
                // would let a burst through the moment it is switched back on.
                float G;
                {
                    hist.Push(gl, gr2);
                    int wo = hist.WinOffset, hp = hist.Pos;
                    pkRing[hp] = pkRing[hp + Interp.DET_TAPS] = MathF.Max(MathF.Abs(gl), MathF.Abs(gr2));
                    // The interpolated peak can't exceed DetBound × the window's largest
                    // sample. Below the ceiling that bound gives exactly the same
                    // attenuation (1) as the full 8-phase search, so the search is skipped.
                    // Loud material fails that bound, so DetPeakTiered tries a tighter one
                    // (the 16 central taps exactly) before completing the full search.
                    float wmax = Interp.MaxAbs(pkRing, wo, Interp.DET_TAPS);
                    float bound = wmax * detBound;
                    float ipk = bound < ceilLin ? bound : Interp.DetPeakTiered(hist.L, hist.R, wo, ceilLin, wmax);
                    float need = ipk > prevPk ? ipk : prevPk;
                    prevPk = ipk;
                    float att = need > ceilLin ? ceilLin / need : 1.0f;

                    int idx = sampleIdx++;
                    while (dqTail != dqHead && dqVal[(dqTail - 1) & RM] >= att) dqTail = (dqTail - 1) & RM;
                    dqVal[dqTail] = att; dqIdx[dqTail] = idx; dqTail = (dqTail + 1) & RM;
                    while (idx - dqIdx[dqHead] >= look) dqHead = (dqHead + 1) & RM;
                    float smin = dqVal[dqHead];

                    relState += (1.0f - relState) * limRelK;
                    if (smin < relState) relState = smin;

                    boxSum += relState - box[boxPos];
                    box[boxPos] = relState;
                    if (++boxPos == look) boxPos = 0;
                    G = (float)(boxSum * invLook);
                    if (G > 1.0f) G = 1.0f;
                }

                dPreL[dw] = pl;  dPreR[dw] = pr;
                dLimL[dw] = gl;  dLimR[dw] = gr2;
                dRawL[dw] = inL; dRawR[dw] = inR;
                int rd = (dw - D) & RM;
                dw = (dw + 1) & RM;

                float ol, orr;
                {
                    ol = dLimL[rd] * G; orr = dLimR[rd] * G;
                    if (limOn >= 1.0f)           // sample-level safety net at the ceiling
                    {
                        if (ol >  ceilLin) ol =  ceilLin; else if (ol < -ceilLin) ol = -ceilLin;
                        if (orr > ceilLin) orr = ceilLin; else if (orr < -ceilLin) orr = -ceilLin;
                    }
                    float pdl = dPreL[rd], pdr = dPreR[rd];
                    ol  = pdl + (ol  - pdl) * limOn;
                    orr = pdr + (orr - pdr) * limOn;
                    if (limOn > 0.0f && G < minLimG) minLimG = G;
                }

                // ── Output metering: the master (before Bypass, Match and Dither) ──
                mh.Push(ol, orr);
                if (metering)
                {
                outSqL += (double)ol * ol;
                outSqR += (double)orr * orr;
                {
                    // A window whose bound can't beat the block's peak so far can't change it.
                    int mo = mh.WinOffset;
                    float mxL = Interp.MaxAbs(mh.L, mo, Interp.TP_TAPS), mxR = Interp.MaxAbs(mh.R, mo, Interp.TP_TAPS);
                    if (mxL * tpBound > tpFloorL)
                    { float t0 = Interp.TpPeakTiered(mh.L, mo, tpFloorL, mxL); if (t0 > outTpL) outTpL = t0; if (t0 > tpFloorL) tpFloorL = t0; }
                    if (mxR * tpBound > tpFloorR)
                    { float t1 = Interp.TpPeakTiered(mh.R, mo, tpFloorR, mxR); if (t1 > outTpR) outTpR = t1; if (t1 > tpFloorR) tpFloorR = t1; }
                }

                {
                    double nl = ol * invFs, nr = orr * invFs;
                    cLL += nl * nl; cLR += nl * nr; cRR += nr * nr;
                    // K-weighted energy of the dry input (for Match) and of the master,
                    // per 100 ms block, in one 4-lane filter.
                    var kw = kH.Run(kS.Run(Vector256.Create((double)(inL / FULL_SCALE), inR / FULL_SCALE, nl, nr)));
                    kw *= kw;
                    inBlockSum += kw.GetElement(0) + kw.GetElement(1);
                    blockSum   += kw.GetElement(2) + kw.GetElement(3);
                }
                if (++blockFill >= blockLen)
                {
                    double eOut = blockSum / blockLen, eIn = inBlockSum / blockLen;
                    if (settling) settling = false;
                    else
                    {
                        if (nDone < 4) doneBlocks[nDone++] = (float)eOut;
                        UpdateMatch(eIn, eOut);
                    }
                    blockSum = 0; inBlockSum = 0; blockFill = 0;
                }
                }

                // ── Bypass (to the delayed dry input), level-matched when Match is on ──
                if (bypass != 0.0f || gMaster != 1.0f || gDry != 1.0f)
                {
                    float rl = dRawL[rd] * gDry, rr = dRawR[rd] * gDry;
                    ol  *= gMaster;
                    orr *= gMaster;
                    ol  += (rl - ol)  * bypass;
                    orr += (rr - orr) * bypass;
                }

                if (MathF.Abs(ol) > 0.5f || MathF.Abs(orr) > 0.5f) anyAudible = true;

                // ── Dither (last): TPDF at the target word length, optionally noise-shaped ──
                if (dither > 0)
                {
                    ol  = DitherOne(ol,  dither, qStep, qInv, ref e0L, ref e1L, ref e2L);
                    orr = DitherOne(orr, dither, qStep, qInv, ref e0R, ref e1R, ref e2R);
                }

                ps[2 * s] = ol; ps[2 * s + 1] = orr;
            }

            // Write the hot state back.
            this.gIn = gIn; this.eqMix = eqMix; this.lcMix = lcMix; this.compOn = compOn; this.makeup = makeup;
            this.mix = mix; this.lmMix = lmMix; this.width = width; this.limOn = limOn; this.limGain = limGain;
            this.ceilLin = ceilLin; this.bypass = bypass; this.slopeMix = slopeMix; this.gMaster = gMaster; this.gDry = gDry;
            this.detMs = detMs; this.grFast = grFast; this.grSlow = grSlow;
            this.prevPk = prevPk; this.relState = relState;
            this.dqHead = dqHead; this.dqTail = dqTail; this.boxPos = boxPos; this.sampleIdx = sampleIdx; this.dw = dw;
            this.boxSum = boxSum; this.blockFill = blockFill; this.blockSum = blockSum; this.inBlockSum = inBlockSum;
            this.tpFloorL = tpFloorL; this.tpFloorR = tpFloorR;

            if (!metering) return;
            float limGrDb = minLimG < 1.0f ? -20.0f * MathF.Log10(minLimG > 1e-6f ? minLimG : 1e-6f) : 0.0f;

            LockMeters();
            for (int sl = 0; sl < METER_SLOTS; sl++)
            {
                var m = meterAcc[sl];
                if (inPkL  > m.inPkL)  m.inPkL  = inPkL;
                if (inPkR  > m.inPkR)  m.inPkR  = inPkR;
                if (outTpL > m.outTpL) m.outTpL = outTpL;
                if (outTpR > m.outTpR) m.outTpR = outTpR;
                m.inSqL += inSqL;  m.inSqR += inSqR;
                m.outSqL += outSqL; m.outSqR += outSqR;
                if (maxCompGr > m.compGr) m.compGr = maxCompGr;
                if (limGrDb   > m.limGr)  m.limGr  = limGrDb;
                m.count += n;
                for (int bi = 0; bi < nDone; bi++)
                {
                    if (m.nBlocks < LOUD_BLOCK_CAP) m.blocks[m.nBlocks++] = doneBlocks[bi];
                    else                            m.dropped++;
                }
                m.cLL += cLL; m.cLR += cLR; m.cRR += cRR;
            }
            UnlockMeters();
        }

        float DitherOne(float x, int dither, float qStep, float qInv, ref float e0, ref float e1, ref float e2)
        {
            rng ^= rng << 13; rng ^= rng >> 17; rng ^= rng << 5;
            float r1 = (rng & 0xFFFF) * (1.0f / 65536.0f), r2 = (rng >> 16) * (1.0f / 65536.0f);
            float tpdf = (r1 - r2) * qStep;                     // triangular, ±1 LSB
            float want = x;
            if (dither == 3)                                     // E-weighted 3-tap error feedback
                want -= 1.623f * e0 - 0.982f * e1 + 0.109f * e2;
            float q = MathF.Floor((want + tpdf) * qInv + 0.5f) * qStep;
            if (dither == 3)
            {
                e2 = e1; e1 = e0;
                e0 = q - want;                                   // shaping error from the unclamped value
            }
            float hi = FULL_SCALE - qStep;                       // 16-bit: +32767, 24-bit: +32767.996
            if (q > hi) q = hi; else if (q < -FULL_SCALE) q = -FULL_SCALE;
            return q;
        }

        // Running K-weighted loudness of dry and master (100 ms blocks, τ = MATCH_TAU),
        // updated only while both are above -70 LUFS so silence doesn't skew it.
        void UpdateMatch(double eIn, double eOut)
        {
            const double gate = 1.17e-7;                        // -70 LUFS as block energy
            if (eIn < gate || eOut < gate) return;
            double a = 1.0 - Math.Exp(-0.1 / MATCH_TAU);
            if (avgIn <= 0 || avgOut <= 0) { avgIn = eIn; avgOut = eOut; }
            else { avgIn += (eIn - avgIn) * a; avgOut += (eOut - avgOut) * a; }
            double d = 10.0 * Math.Log10(avgOut / avgIn);
            if (d >  MATCH_MAX_DB) d =  MATCH_MAX_DB;
            if (d < -MATCH_MAX_DB) d = -MATCH_MAX_DB;
            matchDb = (float)d;
        }

        // ── Idle: the machine is asleep on silent input ───────────────────────
        // Keeps the meters moving (silent loudness blocks, zero levels) without
        // running the DSP.
        public void Idle(int n)
        {
            Volatile.Write(ref clock, clock + n);
            if (blockLen <= 0 || n <= 0 || !meteringWas) return;
            int nDone = 0;
            blockFill += n;
            while (blockFill >= blockLen)
            {
                if (nDone < 4) doneBlocks[nDone++] = (float)(blockSum / blockLen);
                blockSum = 0; inBlockSum = 0; blockFill -= blockLen;
            }
            LockMeters();
            for (int sl = 0; sl < METER_SLOTS; sl++)
            {
                var m = meterAcc[sl];
                m.count += n;
                for (int bi = 0; bi < nDone; bi++)
                {
                    if (m.nBlocks < LOUD_BLOCK_CAP) m.blocks[m.nBlocks++] = doneBlocks[bi];
                    else                            m.dropped++;
                }
            }
            UnlockMeters();
        }

        // ── Meter link ────────────────────────────────────────────────────────
        // Copies slot `slot` into f and clears the slot. Safe from any thread.
        public bool ReadMeters(int slot, MeterFrame f)
        {
            if (f == null || slot < 0 || slot >= METER_SLOTS) return false;
            Volatile.Write(ref lastReadClock, Volatile.Read(ref clock));
            Interlocked.Increment(ref readSeq);
            const float inv = 1.0f / FULL_SCALE;
            LockMeters();
            var a = meterAcc[slot];
            double norm = a.count > 0 ? 1.0 / ((double)FULL_SCALE * FULL_SCALE * a.count) : 0.0;
            double cn   = a.count > 0 ? 1.0 / a.count : 0.0;
            f.InPkL  = a.inPkL * inv;  f.InPkR  = a.inPkR * inv;
            f.InMsL  = (float)(a.inSqL * norm);  f.InMsR  = (float)(a.inSqR * norm);
            f.OutTpL = a.outTpL * inv; f.OutTpR = a.outTpR * inv;
            f.OutMsL = (float)(a.outSqL * norm); f.OutMsR = (float)(a.outSqR * norm);
            f.CompGr = a.compGr;
            f.LimGr  = a.limGr;
            int nb = Math.Min(a.nBlocks, f.Blocks.Length);
            Array.Copy(a.blocks, f.Blocks, nb);
            f.BlockCount = nb;
            f.Dropped = a.dropped + (a.nBlocks - nb);
            f.LL = (float)(a.cLL * cn);
            f.LR = (float)(a.cLR * cn);
            f.RR = (float)(a.cRR * cn);
            a.Clear();
            UnlockMeters();
            f.SampleRate = sr;
            f.Latency = latency;
            f.MatchDb = matchDb;
            return true;
        }
    }
}
