// Cursor Smoother - core: interpolation buffer, mouse hook engine, Win32 interop.
// C# 5 (builds with the csc.exe that ships with Windows / .NET Framework 4.x).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace CursorSmoother
{
    // Pure interpolation buffer: timestamped target positions in, smooth position out.
    public sealed class Interp
    {
        const int N = 64;
        readonly double[] t = new double[N], x = new double[N], y = new double[N];
        int head = -1, count = 0;

        // Running estimate of the time between mouse reports (ms). ~8 for a 125 Hz mouse.
        public double IntervalMs = 8.0;

        public int Count { get { return count; } }

        void Push(double tt, double xx, double yy)
        {
            head = (head + 1) % N;
            t[head] = tt; x[head] = xx; y[head] = yy;
            if (count < N) count++;
        }

        public void Reset(double now, double px, double py)
        {
            count = 0; head = -1;
            Push(now, px, py);
        }

        public void Add(double now, double px, double py)
        {
            if (count > 0)
            {
                double gap = now - t[head];
                if (gap > 2.5 * IntervalMs)
                {
                    // Mouse was resting: pretend the previous position was reported one interval ago,
                    // so the first movement glides instead of jumping.
                    double st = now - IntervalMs;
                    if (st > t[head]) Push(st, x[head], y[head]);
                }
                else if (gap >= 1.0)
                {
                    IntervalMs = IntervalMs * 0.9 + gap * 0.1;
                    if (IntervalMs < 2) IntervalMs = 2;
                    if (IntervalMs > 25) IntervalMs = 25;
                }
                if (now <= t[head]) now = t[head] + 0.01; // keep timestamps strictly increasing
            }
            Push(now, px, py);
        }

        // Position to show at time `now`, rendered `delay` ms in the past.
        // predict: extrapolate past the newest sample (lower lag, may overshoot slightly).
        public bool Eval(double now, double delay, bool predict, out double ox, out double oy)
        {
            ox = 0; oy = 0;
            if (count == 0) return false;
            double tr = now - delay;

            if (tr >= t[head])
            {
                ox = x[head]; oy = y[head];
                if (predict && count >= 2)
                {
                    int prev = (head - 1 + N) % N;
                    double dt = t[head] - t[prev];
                    if (dt > 0.5 && dt < 3 * IntervalMs)
                    {
                        double vx = (x[head] - x[prev]) / dt, vy = (y[head] - y[prev]) / dt;
                        double e = Math.Min(tr - t[head], delay);
                        // If the next report is overdue the mouse probably stopped: fade the prediction out.
                        double overdue = now - t[head] - IntervalMs * 1.3;
                        double fade = overdue <= 0 ? 1.0 : Math.Max(0.0, 1.0 - overdue / Math.Max(delay, 1.0));
                        ox += vx * e * fade; oy += vy * e * fade;
                    }
                }
                return true;
            }

            int i = head;
            for (int k = 0; k < count; k++)
            {
                if (k == count - 1) { ox = x[i]; oy = y[i]; return true; } // older than everything we have
                int j = (i - 1 + N) % N;
                if (t[j] <= tr)
                {
                    double f = (tr - t[j]) / (t[i] - t[j]);
                    ox = x[j] + (x[i] - x[j]) * f;
                    oy = y[j] + (y[i] - y[j]) * f;
                    return true;
                }
                i = j;
            }
            ox = x[head]; oy = y[head];
            return true;
        }

        public bool NewestPos(out double ox, out double oy)
        {
            ox = 0; oy = 0;
            if (count == 0) return false;
            ox = x[head]; oy = y[head];
            return true;
        }
    }

    // Swallows real mouse moves with a low-level hook and replays them smoothly at ~1000 Hz.
    // Two threads: the hook thread only answers the hook (it must never wait), the render thread moves the cursor.
    // Smoothed moves are injected through Windows' input queue, so they stay in order with real moves and
    // every real move can be measured exactly against the position Windows last applied.
    public sealed class Engine
    {
        public volatile bool Enabled = true;   // user toggle
        public volatile bool LowLag = false;   // false = smoothest, true = lower lag
        public volatile bool Paused = false;   // e.g. fullscreen app in front
        public volatile int Swallowed = 0;     // diagnostics / tests
        public volatile int Injected = 0;      // diagnostics / tests
        public volatile int PassedThrough = 0; // moves left to Windows (fractional movement there)
        public volatile int BlockedByOthers = 0; // moves another program's hook kept for itself
        public long AcceptedX, AcceptedY;        // sum of the mouse movement it took over (tests)
        public IntPtr TestTag = IntPtr.Zero;     // tests: moves without this tag are the real mouse
        public volatile int ForeignMoves = 0;

        // Measured mouse report rate, for display only (hook thread, under `gate`). It doesn't change behaviour.
        double lastMoveTime = -1;
        double rateIntervalMs = 8.0;
        public int MouseHz { get { return lastMoveTime < 0 ? 0 : (int)Math.Round(1000.0 / rateIntervalMs); } }

        void MeasureRate(double now)
        {
            if (lastMoveTime >= 0)
            {
                double gap = now - lastMoveTime;
                if (gap < 40) rateIntervalMs = rateIntervalMs * 0.9 + gap * 0.1; // ignore pauses between movements
            }
            lastMoveTime = now;
        }
        public volatile int Fallbacks = 0;     // times injection didn't work and SetCursorPos was used

        public static readonly IntPtr PassMagic = new IntPtr(0x5C5C0FF);

        Thread hookThread, renderThread;
        volatile uint hookThreadId;
        volatile bool stopping;
        volatile bool hooked;
        IntPtr hook = IntPtr.Zero;
        Native.LowLevelMouseProc proc;
        readonly object gate = new object();
        readonly Interp ip = new Interp();
        readonly Stopwatch sw = Stopwatch.StartNew();

        // All of these are guarded by `gate`.
        int tgtX, tgtY;            // where the cursor should end up (sum of all real mouse moves)
        int ritX, ritY;            // cursor position as Windows' input thread last applied it
        int sentX, sentY;          // last position we asked for
        int pending;               // our injected moves not yet seen by the hook
        double pendingSince;
        double injectBlockedUntil; // use SetCursorPos until then
        double cooldownUntil;      // fully out of the way until then
        Native.MONITORINFO mi;

        // Render thread only.
        int failCount;
        double mismatchSince = -1;
        double vdRefresh;
        int vdX, vdY, vdW = 2, vdH = 2;
        readonly Native.INPUT[] inp = new Native.INPUT[1];
        readonly int inputSize = Marshal.SizeOf(typeof(Native.INPUT));
        readonly int extraOffset = IntPtr.Size == 8 ? 24 : 20;

        double Now { get { return sw.ElapsedTicks * 1000.0 / Stopwatch.Frequency; } }

        public bool IsHooked { get { return hooked; } }

        public void Start()
        {
            mi = new Native.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            proc = HookProc;
            stopping = false;
            var ready = new ManualResetEvent(false);
            hookThread = new Thread(() => HookRun(ready));
            hookThread.IsBackground = true;
            hookThread.Priority = ThreadPriority.Highest;
            hookThread.Name = "CursorSmoother hook";
            hookThread.Start();
            ready.WaitOne(2000);
            renderThread = new Thread(RenderRun);
            renderThread.IsBackground = true;
            renderThread.Priority = ThreadPriority.Highest;
            renderThread.Name = "CursorSmoother render";
            renderThread.Start();
            vsyncThread = new Thread(VsyncRun);
            vsyncThread.IsBackground = true;
            vsyncThread.Priority = ThreadPriority.Highest;
            vsyncThread.Name = "CursorSmoother vblank";
            vsyncThread.Start();
        }

        public void Stop()
        {
            if (hookThread == null) return;
            stopping = true;
            if (renderThread != null && !renderThread.Join(2000)) { try { renderThread.Abort(); } catch { } }
            // The vblank thread may sit in a driver wait for up to a frame; it's a background thread, so don't block on it.
            if (vsyncThread != null) vsyncThread.Join(200);
            vsyncThread = null;
            Native.PostThreadMessage(hookThreadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            if (!hookThread.Join(2000)) { try { hookThread.Abort(); } catch { } }
            hookThread = renderThread = null;
        }

        // ---------------- hook thread ----------------

        void HookRun(ManualResetEvent ready)
        {
            hookThreadId = Native.GetCurrentThreadId();
            Native.MSG msg;
            Native.PeekMessage(out msg, IntPtr.Zero, 0, 0, 0); // create the message queue
            ready.Set();
            try
            {
                while (true)
                {
                    if (Now >= nextSettingsCheck) { ReadPointerSettings(); nextSettingsCheck = Now + 2000; }
                    bool want = Enabled && !Paused && Now >= cooldownUntil;
                    if (want && hook == IntPtr.Zero) Install();
                    else if (!want && hook != IntPtr.Zero) Uninstall();

                    Native.MsgWaitForMultipleObjectsEx(0, null, 100, Native.QS_ALLINPUT, Native.MWMO_INPUTAVAILABLE);
                    while (Native.PeekMessage(out msg, IntPtr.Zero, 0, 0, Native.PM_REMOVE))
                    {
                        if (msg.message == Native.WM_QUIT) return;
                        Native.TranslateMessage(ref msg);
                        Native.DispatchMessage(ref msg);
                    }
                }
            }
            finally { Uninstall(); }
        }

        // ---- where Windows moves the cursor in whole pixels (hook thread only) ----
        double nextSettingsCheck;
        volatile bool fractionalPointer;   // acceleration on, or pointer speed other than 1:1
        uint primaryDpi = 96;
        IntPtr lastMon = IntPtr.Zero;
        bool lastMonScaled;

        public bool FractionalPointer { get { return fractionalPointer; } }

        void ReadPointerSettings()
        {
            var m = new int[3];
            var s = new int[1];
            bool accel = Native.SystemParametersInfo(Native.SPI_GETMOUSE, 0, m, 0) && m[2] != 0;
            bool speedNot1to1 = Native.SystemParametersInfo(Native.SPI_GETMOUSESPEED, 0, s, 0) && s[0] != 10;
            fractionalPointer = accel || speedNot1to1;
            Native.POINT origin; origin.X = 0; origin.Y = 0;
            primaryDpi = MonitorDpi(Native.MonitorFromPoint(origin, Native.MONITOR_DEFAULTTOPRIMARY));
            lastMon = IntPtr.Zero; // re-check screens too
        }

        static uint MonitorDpi(IntPtr mon)
        {
            uint dx, dy;
            try { if (mon != IntPtr.Zero && Native.GetDpiForMonitor(mon, 0, out dx, out dy) == 0) return dx; } catch { }
            return 96;
        }

        bool FractionalAt(Native.POINT p)
        {
            if (fractionalPointer) return true;
            IntPtr mon = Native.MonitorFromPoint(p, Native.MONITOR_DEFAULTTONEAREST);
            if (mon != lastMon) { lastMon = mon; lastMonScaled = MonitorDpi(mon) != primaryDpi; }
            return lastMonScaled;
        }

        void Install()
        {
            Native.POINT cur;
            Native.GetCursorPos(out cur);
            lock (gate) Resync(cur);
            hook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, proc, Native.GetModuleHandle(null), 0);
            hooked = hook != IntPtr.Zero;
        }

        void Uninstall()
        {
            if (hook == IntPtr.Zero) return;
            hooked = false;
            Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
            // Hand the cursor its final destination so no movement is lost.
            int x, y;
            lock (gate) { x = tgtX; y = tgtY; }
            Native.SetCursorPos(x, y);
        }

        IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && hooked)
                {
                    IntPtr extra = Marshal.ReadIntPtr(lParam, extraOffset);
                    int px = Marshal.ReadInt32(lParam, 0), py = Marshal.ReadInt32(lParam, 4);
                    int smoothDx = 0, smoothDy = 0;
                    lock (gate)
                    {
                        if (extra == PassMagic)
                        {
                            // One of our own smoothed moves: Windows is about to put the cursor at pt.
                            if (pending > 0) pending--;
                            ritX = px; ritY = py;
                        }
                        else
                        {
                            // Windows computed pt from the cursor position it has actually applied so far.
                            // Because our moves travel the same input queue, that position can't change under us here.
                            // (Moves by other programs are detected in Tick, not here.)
                            Native.POINT cur;
                            Native.GetCursorPos(out cur);
                            int dx = px - cur.X, dy = py - cur.Y;
                            if (wParam.ToInt32() == Native.WM_MOUSEMOVE && (dx != 0 || dy != 0)) MeasureRate(Now);
                            if (TestTag != IntPtr.Zero && extra != TestTag && wParam.ToInt32() == Native.WM_MOUSEMOVE) ForeignMoves++;
                            if ((dx != 0 || dy != 0) && FractionalAt(cur))
                            {
                                // Windows moves the cursor in fractions of a pixel here (acceleration, pointer speed
                                // other than 1:1, or a screen scaled differently from the main one). Placing the
                                // cursor would throw those fractions away, so step aside and let Windows move it.
                                Resync(cur);
                                PassedThrough++;
                            }
                            else if (dx != 0 || dy != 0)
                            {
                                if (wParam.ToInt32() == Native.WM_MOUSEMOVE) { smoothDx = dx; smoothDy = dy; }
                                else
                                {
                                    // Click/wheel that also carries movement: Windows moves the cursor to pt. Follow it.
                                    tgtX = ritX = sentX = px; tgtY = ritY = sentY = py;
                                    ip.Reset(Now, px, py);
                                }
                            }
                        }
                    }

                    if (smoothDx != 0 || smoothDy != 0)
                    {
                        // Let every other mouse hook see this move first (Logi Options+ gestures and shortcuts,
                        // other mouse tools). Done outside the lock: those hooks live in other processes.
                        // The cursor can't move meanwhile: Windows' input thread is waiting on this hook.
                        IntPtr next = Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                        if (next != IntPtr.Zero)
                        {
                            BlockedByOthers++;
                            return next; // another program wanted this move (e.g. gesture button held): stay out of it
                        }
                        lock (gate)
                        {
                            AcceptedX += smoothDx; AcceptedY += smoothDy;
                            tgtX += smoothDx; tgtY += smoothDy;
                            ClampTarget();
                            ip.Add(Now, tgtX, tgtY);
                            Swallowed++;
                        }
                        return new IntPtr(1); // eat it; the render thread glides there
                    }
                }
            }
            catch { }
            return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        // Caller holds `gate`.
        void Resync(Native.POINT cur)
        {
            tgtX = ritX = sentX = cur.X;
            tgtY = ritY = sentY = cur.Y;
            pending = 0;
            ip.Reset(Now, cur.X, cur.Y);
        }

        // Caller holds `gate`.
        void ClampTarget()
        {
            Native.POINT p; p.X = tgtX; p.Y = tgtY;
            IntPtr mon = Native.MonitorFromPoint(p, Native.MONITOR_DEFAULTTONEAREST);
            if (mon != IntPtr.Zero && Native.GetMonitorInfo(mon, ref mi))
            {
                if (tgtX < mi.rcMonitor.Left) tgtX = mi.rcMonitor.Left;
                if (tgtX > mi.rcMonitor.Right - 1) tgtX = mi.rcMonitor.Right - 1;
                if (tgtY < mi.rcMonitor.Top) tgtY = mi.rcMonitor.Top;
                if (tgtY > mi.rcMonitor.Bottom - 1) tgtY = mi.rcMonitor.Bottom - 1;
            }
            Native.RECT clip;
            if (Native.GetClipCursor(out clip))
            {
                if (tgtX < clip.Left) tgtX = clip.Left;
                if (tgtX > clip.Right - 1) tgtX = clip.Right - 1;
                if (tgtY < clip.Top) tgtY = clip.Top;
                if (tgtY > clip.Bottom - 1) tgtY = clip.Bottom - 1;
            }
        }

        // ---------------- render thread ----------------

        // Refresh-synced mode: the cursor is placed once per screen refresh, LatchMarginMs before the refresh,
        // at the position for the moment that frame is shown. Frames are evenly spaced, so the steps are too.
        // If refreshes stop arriving (display off, remote desktop, driver doesn't support it), it falls back
        // to the 1000 Hz timer.
        const double LatchMarginMs = 2.0;
        public volatile bool DisableVsync = false; // tests / troubleshooting
        volatile bool vsyncActive;
        public bool VsyncActive { get { return vsyncActive; } }

        void RenderRun()
        {
            Native.timeBeginPeriod(1);
            IntPtr timer = Native.CreateWaitableTimerExW(IntPtr.Zero, null, Native.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, Native.TIMER_ALL_ACCESS);
            if (timer == IntPtr.Zero) timer = Native.CreateWaitableTimerExW(IntPtr.Zero, null, 0, Native.TIMER_ALL_ACCESS);
            IntPtr oneShot = Native.CreateWaitableTimerExW(IntPtr.Zero, null, Native.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, Native.TIMER_ALL_ACCESS);
            if (oneShot == IntPtr.Zero) oneShot = Native.CreateWaitableTimerExW(IntPtr.Zero, null, 0, Native.TIMER_ALL_ACCESS);
            long due = -10000; // 1 ms
            Native.SetWaitableTimer(timer, ref due, 1, IntPtr.Zero, IntPtr.Zero, false);
            try
            {
                while (!stopping)
                {
                    if (!hooked) { vsyncActive = false; Native.WaitForSingleObject(timer, 100); continue; }

                    bool useVsync = !DisableVsync;
                    bool gotVblank = useVsync && vblankEvent.WaitOne(vsyncActive ? 25 : 0);
                    if (gotVblank)
                    {
                        vsyncActive = true;
                        double period = vperiod;
                        double show = lastVblank + period;          // when the next frame is shown
                        double wait = show - LatchMarginMs - Now;   // wake a little before it
                        if (wait > 0.2 && wait < 50)
                        {
                            long d = -(long)(wait * 10000);
                            Native.SetWaitableTimer(oneShot, ref d, 0, IntPtr.Zero, IntPtr.Zero, false);
                            Native.WaitForSingleObject(oneShot, (uint)wait + 5);
                        }
                        // If the cursor is briefly in flux (our previous move still settling), retry within this
                        // frame rather than skip it, which would show as a stutter.
                        while (hooked)
                        {
                            bool retry = false;
                            try { retry = Tick(show, LatchMarginMs); } catch { }
                            if (!retry || Now > show - 0.3 || stopping) break;
                            Thread.Sleep(0); Thread.SpinWait(2000);
                        }
                    }
                    else
                    {
                        // No refresh signal (yet): plain 1000 Hz timer.
                        if (vsyncActive) vsyncActive = false; // turned off, or refreshes stopped
                        Native.WaitForSingleObject(timer, 100);
                        if (hooked) { try { Tick(Now, 0); } catch { } }
                    }
                }
            }
            finally
            {
                Native.CancelWaitableTimer(timer);
                Native.CloseHandle(timer);
                Native.CancelWaitableTimer(oneShot);
                Native.CloseHandle(oneShot);
                Native.timeEndPeriod(1);
            }
        }

        // ---------------- refresh (vblank) watcher thread ----------------

        readonly AutoResetEvent vblankEvent = new AutoResetEvent(false);
        Thread vsyncThread;
        volatile float vperiodF = 1000f / 60f;
        double vperiod { get { return vperiodF; } }
        double lastVblankD;
        double lastVblank { get { return Interlocked.CompareExchange(ref lastVblankD, 0, 0); } }

        public double RefreshHz { get { return vsyncActive ? 1000.0 / vperiod : 0; } }

        void VsyncRun()
        {
            IntPtr openMon = IntPtr.Zero;
            uint hAdapter = 0, source = 0;
            double prev = -1;
            int samples = 0;
            var mix = new Native.MONITORINFOEX();
            try
            {
                while (!stopping)
                {
                    if (!hooked || DisableVsync)
                    {
                        if (openMon != IntPtr.Zero) { CloseAdapter(hAdapter); openMon = IntPtr.Zero; }
                        Thread.Sleep(50);
                        continue;
                    }
                    // Follow the monitor the cursor is on.
                    Native.POINT c;
                    Native.GetCursorPos(out c);
                    IntPtr mon = Native.MonitorFromPoint(c, Native.MONITOR_DEFAULTTONEAREST);
                    if (mon != openMon)
                    {
                        if (openMon != IntPtr.Zero) { CloseAdapter(hAdapter); openMon = IntPtr.Zero; }
                        mix.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFOEX));
                        if (!Native.GetMonitorInfoEx(mon, ref mix) || !OpenAdapter(mix.szDevice, out hAdapter, out source))
                        {
                            Thread.Sleep(500);
                            continue;
                        }
                        openMon = mon; prev = -1; samples = 0;
                    }
                    var w = new Native.D3DKMT_WAITFORVERTICALBLANKEVENT();
                    w.hAdapter = hAdapter; w.hDevice = 0; w.VidPnSourceId = source;
                    if (Native.D3DKMTWaitForVerticalBlankEvent(ref w) != 0)
                    {
                        CloseAdapter(hAdapter); openMon = IntPtr.Zero;
                        Thread.Sleep(100);
                        continue;
                    }
                    double t = Now;
                    if (prev >= 0)
                    {
                        double d = t - prev;
                        if (samples == 0 && d > 1.5 && d < 50) { vperiodF = (float)d; samples = 1; }
                        else if (d > 1.5 && d < vperiod * 1.5) { vperiodF = (float)(vperiod * 0.9 + d * 0.1); samples++; }
                    }
                    prev = t;
                    if (samples > 0)
                    {
                        Interlocked.Exchange(ref lastVblankD, t);
                        vblankEvent.Set();
                    }
                }
            }
            catch { }
            finally { if (openMon != IntPtr.Zero) CloseAdapter(hAdapter); }
        }

        public static bool OpenAdapter(string device, out uint hAdapter, out uint source)
        {
            hAdapter = 0; source = 0;
            IntPtr dc = Native.CreateDC(null, device, null, IntPtr.Zero);
            if (dc == IntPtr.Zero) return false;
            try
            {
                var o = new Native.D3DKMT_OPENADAPTERFROMHDC();
                o.hDc = dc;
                if (Native.D3DKMTOpenAdapterFromHdc(ref o) != 0) return false;
                hAdapter = o.hAdapter; source = o.VidPnSourceId;
                return true;
            }
            catch { return false; }
            finally { Native.DeleteDC(dc); }
        }

        public static void CloseAdapter(uint hAdapter)
        {
            try { var c = new Native.D3DKMT_CLOSEADAPTER(); c.hAdapter = hAdapter; Native.D3DKMTCloseAdapter(ref c); } catch { }
        }

        // evalTime: the moment the result will be on screen; extraDelay: added so that, with evalTime in the
        // near future, the position comes from mouse reports that have already arrived.
        // Returns true if it couldn't place the cursor yet because the position is briefly in flux.
        bool Tick(double evalTime, double extraDelay)
        {
            double now = Now;
            int nx, ny;
            bool inject;
            Native.POINT cur;

            lock (gate)
            {
                if (pending > 0)
                {
                    if (now - pendingSince < 25) return true; // our moves normally come back through the hook within ~1 ms
                    Native.GetCursorPos(out cur);
                    if (cur.X != sentX || cur.Y != sentY)
                    {
                        // The move never happened (injection blocked, e.g. over an admin window): use SetCursorPos for a while.
                        Fallbacks++;
                        injectBlockedUntil = now + 2000;
                    }
                    pending = 0; ritX = sentX = cur.X; ritY = sentY = cur.Y;
                }
                else
                {
                    // Right after our move echoes, Windows may not have applied it yet, so a brief mismatch is normal.
                    // Only a mismatch that lasts a few ms means something else moved the cursor.
                    Native.GetCursorPos(out cur);
                    if (cur.X != ritX || cur.Y != ritY)
                    {
                        if (mismatchSince < 0) mismatchSince = now;
                        else if (now - mismatchSince > 4) { Resync(cur); mismatchSince = -1; return false; }
                        return true;
                    }
                    mismatchSince = -1;
                }

                double I = ip.IntervalMs;
                bool low = LowLag;
                double delay = low ? I * 0.5 : I * 1.15 + 0.5;
                double ox, oy;
                if (!ip.Eval(evalTime, delay + extraDelay, low, out ox, out oy)) return false;
                nx = (int)Math.Round(ox); ny = (int)Math.Round(oy);
                if (nx == ritX && ny == ritY) { sentX = nx; sentY = ny; return false; } // already there

                inject = now >= injectBlockedUntil;
                sentX = nx; sentY = ny;
                if (inject) { if (pending == 0) pendingSince = now; pending++; }
            }

            if (inject)
            {
                if (SendAbsolute(now, nx, ny)) return false;
                lock (gate) { if (pending > 0) pending--; injectBlockedUntil = now + 2000; Fallbacks++; }
            }

            // Fallback: SetCursorPos (outside the lock: it may wake the hook).
            if (Native.SetCursorPos(nx, ny))
            {
                failCount = 0;
                Native.GetCursorPos(out cur);
                lock (gate) { ritX = cur.X; ritY = cur.Y; }
            }
            else if (++failCount > 25)
            {
                // Can't move the cursor at all (secure desktop, etc.): get out of the way for a bit.
                failCount = 0;
                cooldownUntil = now + 2000;
            }
            return false;
        }

        bool SendAbsolute(double now, int x, int y)
        {
            if (now >= vdRefresh)
            {
                vdX = Native.GetSystemMetrics(76); vdY = Native.GetSystemMetrics(77);
                vdW = Math.Max(2, Native.GetSystemMetrics(78)); vdH = Math.Max(2, Native.GetSystemMetrics(79));
                vdRefresh = now + 1000;
            }
            inp[0].type = 0;
            // Windows maps absolute coords as pixel = coord * size / 65536 (rounded down): aim at the pixel's centre.
            inp[0].mi.dx = (int)((((long)(x - vdX) * 65536) + 32768) / vdW);
            inp[0].mi.dy = (int)((((long)(y - vdY) * 65536) + 32768) / vdH);
            inp[0].mi.mouseData = 0;
            inp[0].mi.dwFlags = Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK;
            inp[0].mi.time = 0;
            inp[0].mi.dwExtraInfo = PassMagic;
            Injected++;
            return Native.SendInput(1, inp, inputSize) == 1;
        }
    }

    public static class Native
    {
        public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

        public const int WH_MOUSE_LL = 14;
        public const int WM_MOUSEMOVE = 0x0200;
        public const uint WM_QUIT = 0x0012;
        public const uint PM_REMOVE = 1;
        public const uint PM_NOREMOVE = 0;
        public const uint QS_ALLINPUT = 0x04FF;
        public const uint MWMO_INPUTAVAILABLE = 0x0004;
        public const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2;
        public const uint TIMER_ALL_ACCESS = 0x1F0003;
        public const uint MONITOR_DEFAULTTONEAREST = 2, MONITOR_DEFAULTTOPRIMARY = 1;
        public const uint SPI_GETMOUSE = 0x0003, SPI_GETMOUSESPEED = 0x0070;
        [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint action, uint param, int[] data, uint winIni);
        [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr mon, int type, out uint dpiX, out uint dpiY);

        public const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_ABSOLUTE = 0x8000, MOUSEEVENTF_VIRTUALDESK = 0x4000;
        [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] public struct INPUT { public int type; public MOUSEINPUT mi; }
        [DllImport("user32.dll", SetLastError = true)] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
        [StructLayout(LayoutKind.Sequential)]
        public struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc fn, IntPtr hMod, uint threadId);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern bool GetClipCursor(out RECT r);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFO mi);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFOEX
        {
            public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
        }
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")] public static extern bool GetMonitorInfoEx(IntPtr hMon, ref MONITORINFOEX mi);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateDC(string driver, string device, string output, IntPtr initData);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);

        [StructLayout(LayoutKind.Sequential)] public struct D3DKMT_OPENADAPTERFROMHDC { public IntPtr hDc; public uint hAdapter; public uint LuidLow; public int LuidHigh; public uint VidPnSourceId; }
        [StructLayout(LayoutKind.Sequential)] public struct D3DKMT_WAITFORVERTICALBLANKEVENT { public uint hAdapter; public uint hDevice; public uint VidPnSourceId; }
        [StructLayout(LayoutKind.Sequential)] public struct D3DKMT_CLOSEADAPTER { public uint hAdapter; }
        [DllImport("gdi32.dll")] public static extern int D3DKMTOpenAdapterFromHdc(ref D3DKMT_OPENADAPTERFROMHDC p);
        [DllImport("gdi32.dll")] public static extern int D3DKMTWaitForVerticalBlankEvent(ref D3DKMT_WAITFORVERTICALBLANKEVENT p);
        [DllImport("gdi32.dll")] public static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER p);
        [DllImport("user32.dll")] public static extern bool PeekMessage(out MSG m, IntPtr hwnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG m);
        [DllImport("user32.dll")] public static extern IntPtr DispatchMessage(ref MSG m);
        [DllImport("user32.dll")] public static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern uint MsgWaitForMultipleObjectsEx(uint n, IntPtr[] handles, uint ms, uint wakeMask, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] public static extern IntPtr GetDesktopWindow();
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr hwnd, int id);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateWaitableTimerExW(IntPtr attr, string name, uint flags, uint access);
        [DllImport("kernel32.dll")] public static extern bool SetWaitableTimer(IntPtr h, ref long due, int periodMs, IntPtr fn, IntPtr arg, bool resume);
        [DllImport("kernel32.dll")] public static extern bool CancelWaitableTimer(IntPtr h);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint ms);

        public static void MakeDpiAware()
        {
            try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch (EntryPointNotFoundException) { }
            try { SetProcessDPIAware(); } catch { }
        }
    }
}
