// Copyright 2026 Paolo Bonaccorsi (somehippie), https://github.com/somehippie/privacy-curtain
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using System.Net.NetworkInformation;
using Microsoft.Win32;

namespace ClaudeCurtain
{
    /// <summary>
    /// The curtain itself. Three threads:
    ///   UI thread       the windows, the clock, topmost upkeep
    ///   hook thread     blocks physical input (InputHooks)
    ///   control thread  PIN checks, the timer, the remote stop signal, and health checks on the other two
    /// plus a separate watchdog process that kills this one if it overruns or stops responding.
    ///
    /// The rule everywhere: when anything looks wrong, close the curtain. Being open by mistake costs
    /// some privacy; being stuck closed costs the use of the PC.
    /// </summary>
    internal static class CurtainApp
    {
        public const string MutexName = "Local\\ClaudeCurtain.Instance";
        public const string StopEventName = "Local\\ClaudeCurtain.Stop";
        public const string BeatEventPrefix = "Local\\ClaudeCurtain.Beat.";

        /// <summary>The watchdog's own deadline is this much later than the curtain's, as a backstop.</summary>
        public const int WatchdogGraceSeconds = 10;

        private const int UiStaleLimitSeconds = 8;
        private const int HookStaleLimitSeconds = 6;
        private const int RehookEveryMs = 20000;

        /// <summary>Bumped by the UI timer; the control thread watches it to notice a stuck UI thread.</summary>
        public static volatile int UiBeat;

        /// <summary>Alert the user (phone + log) about something behind the curtain. Safe before setup and from any thread.</summary>
        public static void RaiseAlert(string kind, string message)
        {
            Alerter a = alerter;
            if (a != null) a.Raise(kind, message);
        }

        private static Options options;
        /// <summary>In local\ while the curtain rests (RestClock): the weather script then fetches less often.</summary>
        public const string RestFlagName = "resting";
        private static Mutex instanceMutex;
        private static EventWaitHandle stopEvent;
        private static EventWaitHandle beatEvent;
        private static Process watchdog;
        private static PinStore pinStore;
        private static PinGate gate;
        private static KeyQueue queue;
        private static InputHooks hooks;
        private static CurtainUi ui;
        private static Alerter alerter;
        private static SysStats sysStats;
        private static DateTime startUtc;
        private static DateTime deadlineUtc;   // DateTime.MaxValue without a timer
        private static bool timed;
        private static ulong startTick;
        private static long durationMs;
        private static int exiting;

        public static int Run(Options o)
        {
            options = o;
            Native.SetErrorMode(Native.SEM_FAILCRITICALERRORS | Native.SEM_NOGPFAULTERRORBOX | Native.SEM_NOOPENFILEERRORBOX);
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += OnThreadException;

            bool createdNew;
            instanceMutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew)
            {
                Log.Write("a curtain is already running; not starting a second one");
                return ExitCode.AlreadyRunning;
            }

            try
            {
                pinStore = PinStore.Load(o.PinFile);
            }
            catch (Exception ex)
            {
                Log.Write("no usable PIN file at " + o.PinFile + " (" + ex.Message + "); refusing to start without a local unlock");
                return ExitCode.NoPin;
            }

            int pid = Process.GetCurrentProcess().Id;
            string beatName = BeatEventPrefix + pid.ToString(CultureInfo.InvariantCulture);
            bool created;
            stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName, out created);
            stopEvent.Reset();
            beatEvent = new EventWaitHandle(false, EventResetMode.AutoReset, beatName);

            // The event log. First, notice a previous curtain that never logged a close (power cut, crash, kill).
            string openStarted, openLastSeen;
            bool earlierOpen = EventLog.RunIsOpen(o.EventsFile, 0, out openStarted, out openLastSeen);
            EventLog.Init(o.EventsFile, pid);
            if (earlierOpen)
            {
                EventLog.EarlierUnclean = true;
                EventLog.Write("unclean", "an earlier curtain (started " + openStarted + ", last heard from " + openLastSeen +
                               ") ended without a clean close: power cut, crash or kill");
            }

            startUtc = DateTime.UtcNow;
            startTick = Native.GetTickCount64();
            // --seconds 0 is no timer: the curtain stays up until the PIN,
            // curtain-off, Ctrl+Alt+Del or a shutdown ends it.
            timed = o.Seconds > 0;
            durationMs = timed ? o.Seconds * 1000L : long.MaxValue;
            deadlineUtc = timed ? startUtc.AddSeconds(o.Seconds) : DateTime.MaxValue;

            // Listen for shutdown / sign-out on a thread of its own, set up before any window exists, so that
            // the answer to "may Windows shut down?" never depends on the UI thread being healthy.
            Thread subscribe = new Thread(delegate() { SystemEvents.SessionEnding += OnSessionEnding; });
            subscribe.IsBackground = true;
            subscribe.SetApartmentState(ApartmentState.MTA);
            subscribe.Start();
            subscribe.Join(5000);

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Options.ExePath,
                    "--watchdog --pid " + pid.ToString(CultureInfo.InvariantCulture) +
                    " --seconds " + (timed ? o.Seconds + WatchdogGraceSeconds : 0).ToString(CultureInfo.InvariantCulture) +
                    " --beat \"" + beatName + "\" --local-dir \"" + o.LocalDir + "\"" +
                    (o.LockOnKill ? " --lock-on-kill" : "") +
                    (o.TestLockFile != null ? " --test-lock-file \"" + o.TestLockFile + "\"" : ""));
                KillLock.TestFile = o.TestLockFile;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                watchdog = Process.Start(psi);
            }
            catch (Exception ex)
            {
                Log.Write("could not start the watchdog (" + ex.Message + "); refusing to run without it");
                return ExitCode.WatchdogFailed;
            }

            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }

            string hookPath = o.ResolveNotifyHook();
            if (hookPath != null && !File.Exists(hookPath))
            {
                Log.Write("notify hook not found at " + hookPath + "; curtain alerts will be logged only, not sent");
                hookPath = null;
            }
            alerter = new Alerter(hookPath, o.AlertsFile, "curtain");
            attempts = new AttemptWatch(o.AttemptSeconds * 1000L);

            queue = new KeyQueue();
            gate = new PinGate(new Func<string, bool>(pinStore.Verify));
            hooks = new InputHooks(queue, o.TestPinFromInjected);

            sysStats = new SysStats(o.LocalDir);
            try { sysStats.Sample(); } catch { }   // seed RAM / uptime / weather for the very first paint
            try { sysStats.StartMedia(); } catch { }
            try { sysStats.StartGpu(); } catch { }

            Application.EnableVisualStyles();
            ui = new CurtainUi(gate, hooks, queue, AutoExitText(), sysStats);
            ui.TestElevatedTitle = o.TestElevatedTitle;
            if (o.RestMinutes > 0) ui.Rest = new RestClock(DateTime.UtcNow, o.RestMinutes, o.WakeMinutes);
            ui.RestFlagFile = Path.Combine(o.LocalDir, RestFlagName);
            try { File.Delete(ui.RestFlagFile); } catch { }   // one left by a curtain that was killed
            string error = ui.Create();
            if (error != null)
            {
                Log.Write("window setup failed: " + error);
                StopWatchdog();
                return ExitCode.WindowFailed;
            }

            error = hooks.Start(5000);
            if (error != null)
            {
                Log.Write("input hooks failed: " + error);
                hooks.Stop(300);
                StopWatchdog();
                return ExitCode.HookFailed;
            }

            WriteState(pid);
            Log.Write("ready: " + (timed ? o.Seconds + " s" : "no timer") + ", monitors " + ui.Describe() +
                      (timed ? ", closes at " + deadlineUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "") +
                      ", watchdog pid " + watchdog.Id +
                      (o.TestPinFromInjected ? ", TEST: PIN accepted from injected keys" : "") +
                      (o.TestFreezeTarget != null ? ", TEST: freeze " + o.TestFreezeTarget + "@" + o.TestFreezeAfter : "") +
                      (o.TestKeys != null ? ", TEST: scripted keys@" + o.TestKeysAfter : "") +
                      (o.TestElevatedTitle != null ? ", TEST: windows titled '" + o.TestElevatedTitle + "' count as elevated" : ""));

            EventLog.Write("start", "curtain up on " + ui.MonitorCount + " monitor(s), " +
                           (timed ? "timer " + EventLog.Span(o.Seconds) + ", closes by itself at " +
                                    deadlineUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                                  : "no timer, stays up until it is unlocked"));
            try
            {
                NetworkChange.NetworkAvailabilityChanged += delegate(object s, NetworkAvailabilityEventArgs e)
                {
                    if (e.IsAvailable) { EventLog.NetworkUp++; EventLog.Write("network", "network reconnected"); }
                    else { EventLog.NetworkDown++; EventLog.Write("network", "network disconnected"); }
                };
            }
            catch (Exception ex)
            {
                Log.Write("could not watch the network: " + ex.Message);
            }

            Thread control = new Thread(ControlLoop);
            control.IsBackground = true;
            control.Name = "curtain-control";
            control.Start();

            ui.Start();
            Application.Run();

            ExitNow("message-loop-ended", ExitCode.Crash);
            return ExitCode.Crash;
        }

        /// <summary>
        /// Closes the curtain. Safe to call from any thread, any number of times. Input is released first,
        /// then the process is terminated outright; a second timer thread guarantees that happens even if
        /// a file write or the unhook call stalls.
        /// </summary>
        public static void ExitNow(string reason, int code)
        {
            if (Interlocked.CompareExchange(ref exiting, 1, 0) != 0) return;

            try
            {
                Thread failsafe = new Thread(delegate()
                {
                    Thread.Sleep(2500);
                    Native.TerminateProcess(Native.GetCurrentProcess(), (uint)code);
                });
                failsafe.IsBackground = true;
                failsafe.Priority = ThreadPriority.Highest;
                failsafe.Start();
            }
            catch { }

            // Lock Windows first, before the hooks let go, so an ending that was not the owner's (Task Manager's
            // End task, a lost watchdog, a crash) never leaves an unlocked desktop, even for a moment.
            if (options != null && options.LockOnKill && !IsCleanClose(reason))
            {
                KillLock.Lock("the curtain closed by " + HowClosed(reason));
            }

            try { if (hooks != null) hooks.Stop(300); } catch { }
            try { Log.Write("exit: " + reason + " | " + Stats()); } catch { }
            try
            {
                // The owner's own unlock is not "someone at the keyboard": leave the key presses of the PIN
                // entry that unlocked (and a key pressed just before it to wake the screen) out of every count.
                // (Leaving them in would also show the PIN's length.)
                if (reason == "pin" && gate != null) excludedKeys = gate.UnlockKeys;
                FlushInputCounts(false);
                string how = HowClosed(reason);
                EventLog.Write("stop", how);
                File.WriteAllText(options.SummaryFile, EventLog.BuildSummary(startUtc.ToLocalTime(), how));
                try { EventLog.WriteTimeline(options.TimelineFile, startUtc, DateTime.UtcNow); } catch { }
                // One "all clear" on a clean close, with the totals. Faults and kills skip it (and usually
                // cannot send anyway); the next start still logs an unclean earlier ending.
                if (alerter != null && IsCleanClose(reason))
                {
                    alerter.AllClear("curtain closed by " + how + " after " +
                                     EventLog.Span((DateTime.UtcNow - startUtc).TotalSeconds) + ". " + EventLog.CountsLine());
                }
                if (reason == "pin")
                {
                    // A separate short-lived process shows the summary; this one is about to end.
                    ProcessStartInfo psi = new ProcessStartInfo(Options.ExePath, "--show-summary --local-dir \"" + options.LocalDir + "\"");
                    psi.UseShellExecute = false;
                    Process.Start(psi);
                }
            }
            catch { }
            try { WriteLastExit(reason, code); } catch { }
            try { if (options != null) File.Delete(options.StateFile); } catch { }
            try { if (options != null) File.Delete(Path.Combine(options.LocalDir, RestFlagName)); } catch { }

            Native.TerminateProcess(Native.GetCurrentProcess(), (uint)code);
            Thread.Sleep(Timeout.Infinite);
        }

        private static void ControlLoop()
        {
            try
            {
                // Keep-awake: while the curtain is up the PC must not sleep, hibernate, blank the display or
                // start a screen saver, because any of those can end in the Windows lock screen, where Claude
                // cannot work. This is a request held by this thread, not a settings change: it disappears
                // the instant the process ends, and the normal lock and sleep settings apply again.
                uint previous = Native.SetThreadExecutionState(
                    Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED | Native.ES_DISPLAY_REQUIRED);
                Log.Write(previous != 0 ? "keep-awake request is held (sleep, display-off and screen saver are on hold)"
                                        : "warning: the keep-awake request was refused");

                WaitHandle[] handles = new WaitHandle[] { stopEvent, queue.Signal };
                Stopwatch clock = Stopwatch.StartNew();
                long lastSecond = -1;
                long lastRehookMs = 0;
                int lastUiBeat = UiBeat;
                int uiStale = 0;
                int lastAck = hooks.Ack;
                int hookStale = 0;
                bool freezeDone = false;
                bool keysDone = false;
                int loggedWrong = 0;
                bool onSecureDesktop = false;
                long lastMinute = 0;
                bool testSecureFired = false;
                long testSecureUntil = 0;

                while (true)
                {
                    int signalled = WaitHandle.WaitAny(handles, 250);
                    if (signalled == 0)
                    {
                        ExitNow("remote-stop", ExitCode.Ok);
                        return;
                    }

                    long now = clock.ElapsedMilliseconds;

                    int code;
                    while (queue.TryPop(out code))
                    {
                        bool submit = (code & KeyQueue.FlagSubmit) != 0;
                        if (gate.OnKey(code & 0xFF, (code & KeyQueue.FlagUp) != 0, submit, (code & KeyQueue.FlagCounted) != 0, now))
                        {
                            // The hotkey fallback fires on key-down: let Enter come back up before leaving.
                            if (submit)
                            {
                                Log.Write("the PIN came in through the hotkey fallback");
                                WaitForRelease(Native.VK_RETURN, 1500);
                            }
                            ExitNow("pin", ExitCode.Ok);
                            return;
                        }
                    }
                    gate.Tick(now);

                    try { beatEvent.Set(); } catch { }

                    // The timer. Two independent clocks, either one ends the curtain: wall-clock time (so time
                    // spent asleep counts) and the system tick count (so a changed clock cannot extend it).
                    if (DateTime.UtcNow >= deadlineUtc || (long)(Native.GetTickCount64() - startTick) >= durationMs)
                    {
                        ExitNow("timer", ExitCode.Ok);
                        return;
                    }

                    long second = now / 1000;
                    if (second == lastSecond) continue;
                    lastSecond = second;

                    try { if (sysStats != null) sysStats.Sample(); } catch { }   // refresh the on-screen stats

                    if (watchdog.HasExited)
                    {
                        ExitNow("watchdog-lost", ExitCode.Ok);
                        return;
                    }

                    // ---- event log upkeep ----
                    int wrong = gate.WrongTotal;
                    if (wrong != loggedWrong)
                    {
                        loggedWrong = wrong;
                        EventLog.WrongPin = wrong;
                        EventLog.Write("wrong-pin", "wrong PIN entered (attempt " + wrong + " of this curtain)");
                    }
                    IntPtr desk = Native.OpenInputDesktop(0, false, 0x0100);
                    bool secure = desk == IntPtr.Zero;
                    if (!secure) Native.CloseDesktop(desk);
                    // Test seam: pretend the security screen opens at a set time, for the chosen span, so the
                    // open-alert and close-reassert paths run without a real Ctrl+Alt+Del.
                    if (options.TestSecureAt > 0 && !testSecureFired && now >= options.TestSecureAt * 1000L)
                    {
                        testSecureFired = true;
                        testSecureUntil = now + options.TestSecureOnMs;
                        Log.Write("TEST: simulating the security screen for " + options.TestSecureOnMs + " ms");
                    }
                    if (now < testSecureUntil) secure = true;
                    if (secure != onSecureDesktop)
                    {
                        onSecureDesktop = secure;
                        if (secure)
                        {
                            EventLog.SecurityScreen++;
                            EventLog.Write("security-screen", "Windows security screen opened (Ctrl+Alt+Del, lock screen or an administrator prompt)");
                            RaiseAlert("security-screen", "the Windows security screen opened (Ctrl+Alt+Del, lock screen or an admin prompt)");
                        }
                        else
                        {
                            EventLog.Write("security-screen", "Windows security screen closed, back to the curtain");
                            ui.RequestReassert();   // bring the black screen back on top, without stealing focus
                        }
                    }
                    long minute = now / 60000;
                    if (minute != lastMinute)
                    {
                        lastMinute = minute;
                        FlushInputCounts(true);
                    }
                    // Someone tried the PC: blocked key presses or clicks, then a minute without an unlock.
                    if (attempts != null && attempts.Update(hooks.KeyPresses, hooks.ButtonPresses, now))
                    {
                        string tried = attempts.Keys + " key press" + (attempts.Keys == 1 ? "" : "es") + ", " +
                                       attempts.Clicks + " mouse click" + (attempts.Clicks == 1 ? "" : "s") +
                                       ", and no unlock within " + EventLog.Span(attempts.LastedMs / 1000.0);
                        EventLog.Attempts++;
                        EventLog.Write("attempt", "someone tried to use the PC: " + tried);
                        RaiseAlert("attempt", "someone tried to use the PC: " + tried);
                    }
                    if (hooks.Faulted)
                    {
                        ExitNow("hook-fault", ExitCode.HookFault);
                        return;
                    }
                    if (hooks.RehookFailures >= 3)
                    {
                        ExitNow("hook-reinstall-failed", ExitCode.HookFault);
                        return;
                    }

                    // Staleness is counted in loop passes, not elapsed time, so waking from sleep is not a "hang".
                    int beat = UiBeat;
                    if (beat == lastUiBeat) uiStale++;
                    else { uiStale = 0; lastUiBeat = beat; }
                    if (uiStale >= UiStaleLimitSeconds)
                    {
                        ExitNow("ui-thread-hung", ExitCode.UiHung);
                        return;
                    }

                    int ack = hooks.Ack;
                    if (ack == lastAck) hookStale++;
                    else { hookStale = 0; lastAck = ack; }
                    if (hookStale >= HookStaleLimitSeconds)
                    {
                        ExitNow("hook-thread-hung", ExitCode.HookThreadHung);
                        return;
                    }
                    hooks.Ping();

                    if (now - lastRehookMs >= RehookEveryMs)
                    {
                        lastRehookMs = now;
                        hooks.RequestRehook();
                    }

                    // ---- automated tests only ----
                    if (options.TestKeys != null && !keysDone && now >= options.TestKeysAfter * 1000L)
                    {
                        keysDone = true;
                        Log.Write("TEST: feeding scripted keys");
                        foreach (string part in options.TestKeys.Split(','))
                        {
                            int vk = int.Parse(part.Trim(), CultureInfo.InvariantCulture);
                            queue.Push(vk);
                            if (vk == Native.VK_RETURN) queue.Push(vk | KeyQueue.FlagUp);
                        }
                    }
                    if (options.TestFreezeTarget != null && !freezeDone && now >= options.TestFreezeAfter * 1000L)
                    {
                        freezeDone = true;
                        Log.Write("TEST: freezing " + options.TestFreezeTarget);
                        if (options.TestFreezeTarget == "ui") ui.FreezeForTest();
                        else if (options.TestFreezeTarget == "hook") hooks.FreezeForTest();
                        else if (options.TestFreezeTarget == "control") Thread.Sleep(Timeout.Infinite);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("control thread failed: " + ex);
                ExitNow("control-thread-failed", ExitCode.Crash);
            }
        }

        private static void WaitForRelease(int vk, int maxMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxMs && (Native.GetAsyncKeyState(vk) & 0x8000) != 0)
            {
                Thread.Sleep(15);
            }
        }

        private static void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            SessionEnding(e.Reason == SessionEndReasons.Logoff);
        }

        /// <summary>Windows asked apps to close for a sign-out, or for a shutdown or restart.</summary>
        public static void SessionEnding(bool signOut)
        {
            if (Interlocked.CompareExchange(ref sessionEndLogged, 1, 0) == 0)
            {
                if (signOut) EventLog.Write("signout", "sign-out requested");
                else EventLog.Write("shutdown", "shutdown or restart requested (for example the power button)");
                sessionEndSignOut = signOut;
            }
            ExitNow("windows-session-ending", ExitCode.Ok);
        }

        private static int sessionEndLogged;
        private static bool sessionEndSignOut;
        private static long countedKeys;
        private static long countedClicks;
        private static long countedMoves;
        private static AttemptWatch attempts;
        private static long excludedKeys;   // key presses of the unlocking PIN entry, set just before the last flush

        private static bool IsCleanClose(string reason)
        {
            return reason == "pin" || reason == "remote-stop" || reason == "timer" || reason == "windows-session-ending";
        }

        private static string HowClosed(string reason)
        {
            switch (reason)
            {
                case "pin": return "PIN";
                case "remote-stop": return "curtain-off";
                case "timer": return "timer";
                case "windows-session-ending": return sessionEndSignOut ? "Windows sign-out" : "Windows shutdown or restart";
                case "window-closed": return "close request (taskkill)";
                case "watchdog-lost": return "fault: its watchdog process disappeared";
                default: return "fault: " + reason;
            }
        }

        /// <summary>Records physical keyboard and mouse use since the last call, as counts only.</summary>
        private static void FlushInputCounts(bool heartbeat)
        {
            if (hooks == null) return;
            long keys = Math.Max(0, hooks.KeyPresses - excludedKeys), clicks = hooks.ButtonPresses, moves = hooks.Moves;
            long dk = keys - countedKeys, dc = clicks - countedClicks, dm = moves - countedMoves;
            countedKeys = keys; countedClicks = clicks; countedMoves = moves;
            if (dk < 0)
            {
                // The PIN was typed across a minute mark, so part of it was already tallied: take it back.
                EventLog.KeyPresses = Math.Max(0, EventLog.KeyPresses + dk);
                dk = 0;
            }
            if (dk > 0 || dc > 0 || dm > 0)
            {
                EventLog.KeyPresses += dk;
                EventLog.Clicks += dc;
                if (dm > 0) EventLog.MouseMoved = true;
                EventLog.InputMinutes++;
                string what = dk + " key presses, " + dc + " mouse clicks" + (dm > 0 ? ", mouse moved" : "");
                EventLog.Write("input", "physical input blocked in the last minute: " + what);
                // Recorded in alerts.log but not sent: a single key to wake the screen, or keys typed on the way
                // to an unlock, are the owner's. The phone hears about blocked input through AttemptWatch instead.
                Alerter a = alerter;
                if (a != null) a.Note("input", "blocked keyboard or mouse use (" + what + " in the last minute)");
            }
            else if (heartbeat)
            {
                EventLog.Write("heartbeat", "curtain up, no physical input");
            }
        }

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            try { Log.Write("unhandled exception: " + e.ExceptionObject); } catch { }
            ExitNow("crash", ExitCode.Crash);
        }

        private static void OnThreadException(object sender, ThreadExceptionEventArgs e)
        {
            try { Log.Write("unhandled UI exception: " + e.Exception); } catch { }
            ExitNow("crash", ExitCode.Crash);
        }

        private static void StopWatchdog()
        {
            try { if (watchdog != null && !watchdog.HasExited) watchdog.Kill(); } catch { }
        }

        private static string AutoExitText()
        {
            if (!timed) return "This curtain stays up until it is unlocked.";
            DateTime local = deadlineUtc.ToLocalTime();
            string when = local.ToString("t");
            if (local.Date != DateTime.Now.Date) when += " (" + local.ToString("ddd") + ")";
            return "This curtain closes by itself at " + when + ".";
        }

        private static string Stats()
        {
            long elapsed = (long)(Native.GetTickCount64() - startTick) / 1000;
            return "elapsed=" + elapsed + "s " + (hooks != null ? hooks.Stats() : "") +
                   " wrongPin=" + (gate != null ? gate.WrongTotal : 0);
        }

        private static void WriteState(int pid)
        {
            string json = "{" +
                "\"pid\":" + pid.ToString(CultureInfo.InvariantCulture) + "," +
                "\"watchdogPid\":" + watchdog.Id.ToString(CultureInfo.InvariantCulture) + "," +
                "\"startedUtc\":" + Json.Utc(startUtc) + "," +
                "\"deadlineUtc\":" + (timed ? Json.Utc(deadlineUtc) : "null") + "," +
                "\"seconds\":" + options.Seconds.ToString(CultureInfo.InvariantCulture) + "," +
                "\"monitors\":" + ui.MonitorCount.ToString(CultureInfo.InvariantCulture) + "," +
                "\"layout\":" + Json.Str(ui.Describe()) +
                "}";
            try { File.WriteAllText(options.StateFile, json); }
            catch (Exception ex) { Log.Write("could not write the state file: " + ex.Message); }
        }

        private static void WriteLastExit(string reason, int code)
        {
            string json = "{" +
                "\"reason\":" + Json.Str(reason) + "," +
                "\"code\":" + code.ToString(CultureInfo.InvariantCulture) + "," +
                "\"atUtc\":" + Json.Utc(DateTime.UtcNow) + "," +
                "\"startedUtc\":" + Json.Utc(startUtc) + "," +
                "\"wrongPinAttempts\":" + (gate != null ? gate.WrongTotal : 0).ToString(CultureInfo.InvariantCulture) +
                "}";
            File.WriteAllText(options.LastExitFile, json);
        }
    }

    /// <summary>
    /// A second, tiny process whose only job is to make sure the curtain ends. It kills the curtain if the
    /// curtain outlives its timer (by a few seconds' grace) or stops sending heartbeats, and it leaves as
    /// soon as the curtain is gone. The curtain in turn closes if this process disappears.
    /// </summary>
    internal static class Watchdog
    {
        private const int MissLimit = 20;   // seconds without a heartbeat

        /// <summary>
        /// The curtain is gone. If it never logged a close, it was killed or crashed: record that, and with
        /// --lock-on-kill lock Windows, unless curtain-off.ps1 did the killing (it leaves a fresh marker first).
        /// </summary>
        private static int ParentGone(Options o)
        {
            try
            {
                Thread.Sleep(250);
                string started, lastSeen;
                if (EventLog.RunIsOpen(o.EventsFile, o.ParentPid, out started, out lastSeen))
                {
                    EventLog.Write("killed", "the curtain process was killed or crashed without a clean close");
                    if (o.LockOnKill)
                    {
                        if (KillLock.RemoteStopMarked(o.LocalDir))
                            EventLog.Write("lock-on-kill", "not locking Windows: curtain-off.ps1 ended the curtain");
                        else
                            KillLock.Lock("the curtain process was killed");
                    }
                }
            }
            catch { }
            return ExitCode.Ok;
        }

        public static int Run(Options o)
        {
            Process parent;
            try
            {
                parent = Process.GetProcessById(o.ParentPid);
            }
            catch
            {
                return ExitCode.Ok;
            }

            try
            {
                if (!string.Equals(parent.MainModule.FileName, Options.ExePath, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Write("pid " + o.ParentPid + " is not a curtain; leaving");
                    return ExitCode.Ok;
                }
            }
            catch { }

            EventWaitHandle beat = null;
            try
            {
                beat = EventWaitHandle.OpenExisting(o.BeatName);
            }
            catch (Exception ex)
            {
                Log.Write("no heartbeat event (" + ex.Message + "); watching the deadline only");
            }

            ulong startTick = Native.GetTickCount64();
            // --seconds 0: a curtain with no timer, so no deadline; the heartbeat is still watched.
            long limitMs = o.Seconds > 0 ? o.Seconds * 1000L : long.MaxValue;
            DateTime deadlineUtc = o.Seconds > 0 ? DateTime.UtcNow.AddSeconds(o.Seconds) : DateTime.MaxValue;
            int misses = 0;
            KillLock.TestFile = o.TestLockFile;
            Log.Write("watching curtain pid " + o.ParentPid + (o.Seconds > 0 ? ", hard limit " + o.Seconds + " s" : ", no timer (heartbeat only)") +
                      (o.LockOnKill ? ", lock-on-kill" : ""));
            EventLog.Init(o.EventsFile, o.ParentPid);

            while (true)
            {
                bool beaten = true;
                try
                {
                    // One second per pass, but notice the curtain's end within a quarter of that.
                    beaten = false;
                    for (int i = 0; i < 4; i++)
                    {
                        if (parent.HasExited) return ParentGone(o);
                        if (beat != null) { if (beat.WaitOne(250)) beaten = true; }
                        else { Thread.Sleep(250); beaten = true; }
                    }
                    if (parent.HasExited) return ParentGone(o);
                }
                catch (Exception ex)
                {
                    Log.WriteOnce("watch", "watchdog check failed: " + ex.Message);
                    Thread.Sleep(1000);
                }

                misses = beaten ? 0 : misses + 1;

                string why = null;
                if (misses >= MissLimit) why = "heartbeat-lost";
                else if (DateTime.UtcNow >= deadlineUtc || (long)(Native.GetTickCount64() - startTick) >= limitMs) why = "deadline";
                if (why == null) continue;

                Log.Write("killing curtain pid " + o.ParentPid + ": " + why);
                // A curtain that stops responding may have been suspended on purpose (Resource Monitor can do
                // that without admin rights), so with --lock-on-kill that ending locks Windows too. Overrunning
                // the timer does not: that is the timer.
                if (o.LockOnKill && why == "heartbeat-lost") KillLock.Lock("the curtain stopped responding");
                EventLog.Write("stop", why == "deadline" ? "watchdog (the curtain overran its timer)"
                                                         : "watchdog (the curtain stopped responding)");
                try
                {
                    parent.Kill();
                    parent.WaitForExit(3000);
                }
                catch (Exception ex)
                {
                    Log.Write("kill failed: " + ex.Message);
                }
                try
                {
                    File.WriteAllText(o.LastExitFile, "{\"reason\":" + Json.Str("watchdog-kill:" + why) +
                                      ",\"code\":-1,\"atUtc\":" + Json.Utc(DateTime.UtcNow) + "}");
                }
                catch { }
                try { File.Delete(o.StateFile); } catch { }
                return ExitCode.Ok;
            }
        }
    }

    /// <summary>
    /// Lock-on-kill: Ctrl+Alt+Del > Task Manager could end the curtain and leave the desktop open.
    /// With --lock-on-kill, an ending that is not the owner's locks Windows, so the way past the
    /// curtain leads to the Windows sign-in instead of the desktop. A deterrent, not a boundary: ending the curtain
    /// and its watchdog in one go (taskkill /T) still leaves the desktop open, and the alerts still say so.
    /// Claude Code sessions, Remote Control included, keep running while Windows is locked.
    /// </summary>
    internal static class KillLock
    {
        /// <summary>The file curtain-off.ps1 writes just before it kills a curtain that would not close.</summary>
        public const string RemoteStopName = "remote-stop";
        private const int RemoteStopFreshSeconds = 60;

        /// <summary>Tests only (--test-lock-file): append the reason to this file instead of locking Windows.</summary>
        public static string TestFile;

        public static void Lock(string why)
        {
            bool ok = false;
            if (TestFile != null)
            {
                try { File.AppendAllText(TestFile, why + Environment.NewLine); ok = true; } catch { }
            }
            else
            {
                try { ok = Native.LockWorkStation(); } catch { }
            }
            try { Log.Write("lock-on-kill: " + why + (ok ? "; Windows locked" : "; LockWorkStation failed")); } catch { }
            try { EventLog.Write("lock-on-kill", (ok ? "Windows locked: " : "could not lock Windows: ") + why); } catch { }
        }

        /// <summary>True (and the marker is used up) when curtain-off.ps1 marked a kill in the last minute.</summary>
        public static bool RemoteStopMarked(string localDir)
        {
            try
            {
                string marker = Path.Combine(localDir, RemoteStopName);
                if (!File.Exists(marker)) return false;
                bool fresh = (DateTime.UtcNow - File.GetLastWriteTimeUtc(marker)).TotalSeconds <= RemoteStopFreshSeconds;
                try { File.Delete(marker); } catch { }
                return fresh;
            }
            catch { return false; }
        }
    }
}
