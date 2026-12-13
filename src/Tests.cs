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
            var rnd = new Random(1);
            // 125 Hz reports with +-2 ms jitter, 8 px each (1000 px/s), for 1 s, then the mouse stops.
            var ts = new List<double>(); var xs = new List<double>();
            double tt = 100, px = 0;
            for (int i = 0; i < 125; i++) { tt += 8 + (rnd.NextDouble() * 4 - 2); px += 8; ts.Add(tt); xs.Add(px); }
            double stopT = tt;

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
                    if (now > 150 && now < stopT - 20) { raw.Add(lastRaw); sm.Add(Math.Round(ox)); }
                    maxOver = Math.Max(maxOver, Math.Round(ox) - xs[xs.Count - 1]);
                    if (now > stopT + 150 && Math.Abs(Math.Round(ox) - xs[xs.Count - 1]) > 0.0)
                    { Console.WriteLine("  FAIL: did not settle on final position"); ok = false; break; }
                }
                string name = low ? "Lower lag" : "Smoothest";
                Report(name + " raw     ", raw);
                Report(name + " smoothed", sm);
                Console.WriteLine("  {0}: max overshoot after stop = {1} px", name, maxOver);
                if (Cv(sm) > 0.25) { Console.WriteLine("  FAIL: smoothed motion not even enough"); ok = false; }
                if (!low && maxOver > 0) { Console.WriteLine("  FAIL: smoothest mode overshot"); ok = false; }
                if (low && maxOver > 6) { Console.WriteLine("  FAIL: lower-lag overshoot too big"); ok = false; }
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
                // Moves go diagonally (+4, +2 px per report).
                int[][] spots = { new[] { 300, 400, 500, 250 } }; // start x, y, expected dx, dy on the main screen (needs pointer speed 10, acceleration off)
                foreach (var s in spots)
                {
                    string where = "main screen";
                    e.Enabled = false; Thread.Sleep(150);
                    Console.WriteLine("[{0}] Engine OFF:", where);
                    ExpX = s[2]; ExpY = s[3];
                    var off = Run(e, s[0], s[1]);
                    e.Enabled = true; e.LowLag = false; Thread.Sleep(200);
                    Console.WriteLine("[{0}] Engine ON (smoothest), hooked={1}:", where, e.IsHooked);
                    int sw0 = e.Swallowed, pt0 = e.PassedThrough;
                    var on = Run(e, s[0], s[1]); bool onOk = LastOk;
                    Console.WriteLine("  hook smoothed {0} moves, left {1} to Windows", e.Swallowed - sw0, e.PassedThrough - pt0);
                    e.LowLag = true;
                    Console.WriteLine("[{0}] Engine ON (lower lag):", where);
                    var low = Run(e, s[0], s[1]); bool lowOk = LastOk;
                    bool scaled = s[2] != 500;
                    if (!onOk || !lowOk) ok = false;
                    if (!scaled && (e.Swallowed - sw0 < 200 || Cv(on) > 0.3 || Cv(low) > 0.3)) ok = false; // smoothed on the 1:1 screen
                    if (scaled && e.PassedThrough - pt0 < 200) ok = false;                               // left to Windows on the scaled screen

                    // Idle: with the cursor at rest the engine must send nothing.
                    Native.SetCursorPos(s[0] + 37, s[1] + 23); Thread.Sleep(300);
                    int inj0 = e.Injected, swl0 = e.Swallowed; Thread.Sleep(1000);
                    int idle = e.Injected - inj0, realMoves = e.Swallowed - swl0;
                    if (realMoves > 0) Console.WriteLine("  idle: INCONCLUSIVE, the real mouse moved {0} times during the check", realMoves);
                    else Console.WriteLine("  idle: {0} moves sent in 1 s at rest (must be 0)", idle);
                    if (idle != 0 && realMoves == 0) ok = false;
                }
                Console.WriteLine("  fallbacks to SetCursorPos: {0}", e.Fallbacks);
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

        // Inject (+4, +2) px moves at 125 Hz for 1 s and sample the cursor at 185 Hz.
        static bool LastOk; static int ExpX, ExpY;
        static List<double> Run(Engine e, int sx, int sy)
        {
            Native.SetCursorPos(sx, sy);
            Thread.Sleep(150);
            var samples = new List<double>();
            var stopwatch = Stopwatch.StartNew();
            var inj = new Thread(() =>
            {
                var inp = new INPUT[1];
                inp[0].type = 0; inp[0].mi.dx = 4; inp[0].mi.dy = 2; inp[0].mi.dwFlags = 0x0001; // MOUSEEVENTF_MOVE
                double next = 0;
                for (int i = 0; i < 125; i++)
                {
                    next += 8;
                    while (stopwatch.Elapsed.TotalMilliseconds < next) { if (next - stopwatch.Elapsed.TotalMilliseconds > 1.5) Thread.Sleep(1); }
                    SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
                }
            });
            inj.Priority = ThreadPriority.Highest;
            inj.Start();
            double nextS = 100;
            while (nextS < 950)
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
            int mx = end.X - sx, my = end.Y - sy;
            LastOk = Math.Abs(mx - ExpX) <= 3 && Math.Abs(my - ExpY) <= 3;
            Console.WriteLine("  moved ({0}, {1}) px, expected ({3}, {4}){2}", mx, my, LastOk ? "" : "  <-- off (if Engine OFF is off too, something else moved the mouse)", ExpX, ExpY);
            return samples;
        }
    }
}