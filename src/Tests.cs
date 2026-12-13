// Test harness: offline interpolation test, or `--live` to drive the real cursor for ~4 s.
// (Using lines sit inside the namespace so this file can also be appended to Core.cs and compiled as one.)

namespace CursorSmoother
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Runtime.InteropServices;
    using System.Threading;

    static class Tests
    {
        const double Frame = 1000.0 / 185.0;

        static int Main(string[] args)
        {
            Native.MakeDpiAware();
            if (args.Length > 0 && args[0] == "--live") return Live();
            return Offline();
        }

        // ---------- offline ----------
        static int Offline()
        {
            bool ok = true;
            foreach (double hz in new[] { 90.0, 125.0, 250.0 })
            {
                var rnd = new Random(1);
                double iv = 1000.0 / hz;
                int step = (int)Math.Round(iv); // about 1000 px/s
                // Reports with +-25% timing jitter for 1 s, then the mouse stops.
                var ts = new List<double>(); var xs = new List<double>();
                double tt = 100, px = 0;
                for (int i = 0; i < hz; i++) { tt += iv * (1 + (rnd.NextDouble() - 0.5) * 0.5); px += step; ts.Add(tt); xs.Add(px); }
                double stopT = tt;
                Console.WriteLine("{0} Hz mouse:", hz);

                foreach (bool low in new[] { false, true })
                {
                    var ip = new Interp();
                    ip.Reset(0, 0, 0);
                    int si = 0;
                    var raw = new List<double>(); var sm = new List<double>();
                    double maxOver = 0, lastRaw = 0;
                    for (double now = 0; now < stopT + 200; now += Frame)
                    {
                        while (si < ts.Count && ts[si] <= now) { ip.Add(ts[si], xs[si], 0); lastRaw = xs[si]; si++; }
                        double I = ip.IntervalMs, delay = low ? I * 0.5 : I * 1.15 + 0.5, ox, oy;
                        ip.Eval(now, delay, low, out ox, out oy);
                        if (now > 200 && now < stopT - 30) { raw.Add(lastRaw); sm.Add(Math.Round(ox)); }
                        maxOver = Math.Max(maxOver, Math.Round(ox) - xs[xs.Count - 1]);
                        if (now > stopT + 150 && Math.Abs(Math.Round(ox) - xs[xs.Count - 1]) > 0.0)
                        { Console.WriteLine("  FAIL: did not settle on final position"); ok = false; break; }
                    }
                    string name = low ? "Lower lag" : "Smoothest";
                    Report(name + " raw     ", raw);
                    Report(name + " smoothed", sm);
                    Console.WriteLine("  {0}: measured interval {1:0.0} ms, max overshoot after stop = {2} px", name, ip.IntervalMs, maxOver);
                    if (Cv(sm) > 0.25) { Console.WriteLine("  FAIL: smoothed motion not even enough"); ok = false; }
                    if (Cv(sm) > Cv(raw)) { Console.WriteLine("  FAIL: smoothing made it less even"); ok = false; }
                    if (Math.Abs(ip.IntervalMs - iv) > iv * 0.3) { Console.WriteLine("  FAIL: report interval not learned"); ok = false; }
                    if (!low && maxOver > 0) { Console.WriteLine("  FAIL: smoothest mode overshot"); ok = false; }
                    if (low && maxOver > step * 0.8) { Console.WriteLine("  FAIL: lower-lag overshoot too big"); ok = false; }
                }
            }
            Console.WriteLine(ok ? "OFFLINE: PASS" : "OFFLINE: FAIL");
            return ok ? 0 : 1;
        }
        static double Cv(List<double> pos)
        {
            var d = new List<double>();
            for (int i = 1; i < pos.Count; i++) d.Add(pos[i] - pos[i - 1]);
            double m = 0; foreach (var v in d) m += v; m /= d.Count;
            double s = 0; foreach (var v in d) s += (v - m) * (v - m); s = Math.Sqrt(s / d.Count);
            return s / m;
        }

        static void Report(string name, List<double> pos)
        {
            int still = 0;
            for (int i = 1; i < pos.Count; i++) if (pos[i] == pos[i - 1]) still++;
            Console.WriteLine("  {0}: frames with no movement = {1,3} of {2}, step unevenness (CV) = {3:0.00}",
                name, still, pos.Count - 1, Cv(pos));
        }

        // ---------- live ----------
        [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] struct INPUT { public int type; public MOUSEINPUT mi; }
        [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);

        static int Live()
        {
            var e = new Engine();
            e.Enabled = false;
            e.Start();
            bool ok = true;
            try
            {
                Native.timeBeginPeriod(1);
                var mix = new Native.MONITORINFOEX(); mix.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFOEX));
                Native.POINT origin; origin.X = 1; origin.Y = 1;
                if (Native.GetMonitorInfoEx(Native.MonitorFromPoint(origin, 1), ref mix) && Engine.OpenAdapter(mix.szDevice, out vbAdapter, out vbSource))
                    Console.WriteLine("sampling at each real refresh of {0}", mix.szDevice);
                else Console.WriteLine("refresh signal unavailable: sampling on a 185 Hz timer");
                Console.WriteLine("Engine OFF, 125 Hz:");
                Run(e, 8, 125, 4, 2);
                e.Enabled = true; e.LowLag = false; Thread.Sleep(200);
                Console.WriteLine("hooked={0}", e.IsHooked);
                // (report interval ms, reports, dx, dy, should smooth, allowed error px)
                object[][] cases = {
                    new object[] { 8.0, 125, 4, 2, true, 3 },
                    new object[] { 4.0, 250, 2, 1, true, 3 },
                    new object[] { 8.0, 125, 16, 0, true, 3 },  // fast flick, about 2000 px/s: above the whole-pixel limit
                };
                foreach (bool vs in new[] { false, true })
                foreach (var c in cases)
                {
                    e.DisableVsync = !vs; Thread.Sleep(300);
                    Console.WriteLine("--- cursor timing: {0} ---", vs ? (e.VsyncActive ? "synced to refresh (" + e.RefreshHz.ToString("0") + " Hz)" : "SYNC REQUESTED BUT NOT ACTIVE") : "1000 Hz timer");
                    if (vs && !e.VsyncActive) ok = false;
                    double iv = (double)c[0]; int n = (int)c[1], dx = (int)c[2], dy = (int)c[3]; bool smooth = (bool)c[4]; Tolerance = (int)c[5];
                    Console.WriteLine("Engine ON, {0:0} Hz mouse (expect {1}):", 1000 / iv, smooth ? "smoothed" : "left to Windows");
                    int sw0 = e.Swallowed, pt0 = e.PassedThrough;
                    var samples = Run(e, iv, n, dx, dy);
                    int sm = e.Swallowed - sw0, pass = e.PassedThrough - pt0;
                    Console.WriteLine("  smoothed {0} moves, left {1} to Windows; detected {2} Hz", sm, pass, e.MouseHz);
                    if (!LastOk && !LastInvalid) ok = false;
                    if (LastInvalid) continue;
                    if (smooth && (pass > n / 10 || Cv(samples) > 0.3)) { Console.WriteLine("  FAIL: should have smoothed"); ok = false; }
                    if (!smooth && pass < n * 0.8) { Console.WriteLine("  FAIL: should have stepped aside for a fast mouse"); ok = false; }
                }

                // Idle: with the cursor at rest the engine must send nothing.
                Native.SetCursorPos(337, 423); Thread.Sleep(300);
                int inj0 = e.Injected, swl0 = e.Swallowed; Thread.Sleep(1000);
                int idle = e.Injected - inj0, realMoves = e.Swallowed - swl0;
                if (realMoves > 0) Console.WriteLine("idle: INCONCLUSIVE, the real mouse moved {0} times during the check", realMoves);
                else Console.WriteLine("idle: {0} moves sent in 1 s at rest (must be 0)", idle);
                if (idle != 0 && realMoves == 0) ok = false;
                Console.WriteLine("fallbacks to SetCursorPos: {0}", e.Fallbacks);
                Console.WriteLine(ok ? "LIVE: PASS" : "LIVE: FAIL");
                return ok ? 0 : 1;
            }
            finally
            {
                e.Enabled = false; Thread.Sleep(100);
                e.Stop();
                Native.timeEndPeriod(1);
            }
        }

        // Inject n moves of (dx, dy) px, one every `iv` ms, on the main screen, and sample the cursor at 185 Hz.
        static bool LastOk, LastInvalid; static int Tolerance = 3; static uint vbAdapter, vbSource;
        static readonly IntPtr TestTag = new IntPtr(0x7E570001);
        static List<double> Run(Engine e, double iv, int n, int dx, int dy)
        {
            const int sx = 300, sy = 400;
            e.TestTag = TestTag;
            Native.SetCursorPos(sx, sy);
            Thread.Sleep(150);
            int foreign0 = e.ForeignMoves; long ax0 = e.AcceptedX, ay0 = e.AcceptedY;
            var samples = new List<double>();
            var stopwatch = Stopwatch.StartNew();
            var inj = new Thread(() =>
            {
                var inp = new INPUT[1];
                inp[0].type = 0; inp[0].mi.dx = dx; inp[0].mi.dy = dy; inp[0].mi.dwFlags = 0x0001; // MOUSEEVENTF_MOVE
                inp[0].mi.extra = TestTag;
                double next = 0;
                for (int i = 0; i < n; i++)
                {
                    next += iv;
                    while (stopwatch.Elapsed.TotalMilliseconds < next) { if (next - stopwatch.Elapsed.TotalMilliseconds > 1.5) Thread.Sleep(1); }
                    SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
                }
            });
            inj.Priority = ThreadPriority.Highest;
            inj.Start();
            double nextS = 100, endS = n * iv - 50;
            if (vbAdapter != 0)
            {
                // Sample right after each real screen refresh of the main monitor: what each frame showed.
                var w = new Native.D3DKMT_WAITFORVERTICALBLANKEVENT(); w.hAdapter = vbAdapter; w.VidPnSourceId = vbSource;
                while (stopwatch.Elapsed.TotalMilliseconds < nextS) Thread.Sleep(1);
                while (stopwatch.Elapsed.TotalMilliseconds < endS)
                {
                    Native.D3DKMTWaitForVerticalBlankEvent(ref w);
                    Native.POINT p; Native.GetCursorPos(out p);
                    samples.Add(p.X);
                }
            }
            else
            while (nextS < endS)
            {
                while (stopwatch.Elapsed.TotalMilliseconds < nextS) { if (nextS - stopwatch.Elapsed.TotalMilliseconds > 1.5) Thread.Sleep(1); }
                Native.POINT p; Native.GetCursorPos(out p);
                samples.Add(p.X);
                nextS += Frame;
            }
            inj.Join();
            Thread.Sleep(100);
            Native.POINT end; Native.GetCursorPos(out end);
            Report("cursor", samples);
            int mx = end.X - sx, my = end.Y - sy, ex = n * dx, ey = n * dy;
            LastInvalid = e.ForeignMoves != foreign0;
            if (e.Enabled && !LastInvalid)
            {
                // Smoothing must land exactly where the movement it took over adds up to...
                long ax = e.AcceptedX - ax0, ay = e.AcceptedY - ay0;
                bool lands = Math.Abs(mx - ax) <= 1 && Math.Abs(my - ay) <= 1;
                // ...and that must match what was sent. Known limit: when a real move arrives while our own move is
                // still in flight, Windows' position is ambiguous and it can count 1-3 px extra (rare when synced).
                double bias = (Math.Abs(ax - ex) + Math.Abs(ay - ey)) * 100.0 / (Math.Abs(ex) + Math.Abs(ey));
                LastOk = lands && bias <= 2.0;
                Console.WriteLine("  moved ({0}, {1}) px, sent ({2}, {3}); accepted ({4}, {5}) = {6:0.0}% off{7}", mx, my, ex, ey, ax, ay, bias,
                    lands ? (bias <= 2.0 ? "" : "  <-- FAIL: more than 2% off") : "  <-- FAIL: didn't land where the accepted movement adds up to");
            }
            else
            {
                LastOk = !LastInvalid && Math.Abs(mx - ex) <= Tolerance && Math.Abs(my - ey) <= Tolerance;
                Console.WriteLine("  moved ({0}, {1}) px, expected ({2}, {3}){4}", mx, my, ex, ey,
                    LastInvalid ? "  <-- INVALID: the real mouse moved during this run" : LastOk ? "" : "  <-- off");
            }
            e.TestTag = IntPtr.Zero;
            return samples;
        }
    }
}