using System.IO;
using System.Collections.Concurrent;
using System.Reflection;
using System.Windows.Input;
using System.Windows.Threading;
using System.Threading;
using Action = System.Action;
using Caliburn.Micro;
using DisplayFX.Global.Controllers;
using DisplayFX.Interface.BrightnessFlyout;
using DisplayFX.Interface.Settings;
using DisplayFX.Interface.Shell;
using DisplayFX.Objects.Entities;
using NLog;
using LogManager = NLog.LogManager;
using WindowsDisplayAPI;
using Monitor = DisplayFX.Objects.Entities.Monitor;

internal static class BrightnessFeatureRegressionChecks
{
    public static int Run()
    {
        var count = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            count++;
        }
        var morning = new BrightnessSchedule { Time = "08:00", Brightness = 80 };
        var evening = new BrightnessSchedule { Time = "20:30", Brightness = 30 };
        var schedules = new[] { morning, evening };
        var day = new DateTime(2026, 10, 4);
        BrightnessSchedule? Due(DateTime before, DateTime now) =>
            BrightnessAutomationController.FindLatestDueSchedule(schedules, before, now);
        Check(morning.IsValid && morning.TryGetTime(out var time) && time == TimeSpan.FromHours(8), "HH:mm schedule must parse.");
        foreach (var invalid in new[] { "24:00", "25:01", "12:60", "8:00", "08:0", "", " 08:00", "08:00:00" })
            Check(!new BrightnessSchedule { Time = invalid }.IsValid, "Malformed or out-of-day times must be rejected: " + invalid);
        Check(!new BrightnessSchedule { Brightness = -1 }.IsValid && !new BrightnessSchedule { Brightness = 101 }.IsValid,
            "Schedule levels must stay in the physical brightness range.");
        Check(Due(day.AddHours(7), day.AddHours(8)) == morning, "A schedule is due exactly at its time.");
        Check(Due(day.AddHours(8), day.AddHours(9)) == null, "An occurrence already checked must not repeat.");
        Check(Due(day.AddHours(7), day.AddHours(22)) == evening, "Wake from sleep must apply only the latest due level.");
        Check(Due(day.AddDays(-1).AddHours(20), day.AddHours(1)) == evening, "Midnight must include a due event from yesterday.");
        Check(Due(day.AddDays(-3), day.AddHours(10)) == morning, "Multi-day sleep must apply the latest occurrence only.");
        Check(Due(day.AddHours(10), day.AddHours(7)) == null && Due(day, day) == null, "Backward or unchanged clocks must not trigger.");
        Check(BrightnessAutomationController.FindLatestDueSchedule(new[] { new BrightnessSchedule { Time = "invalid" }, morning },
            day.AddHours(7), day.AddHours(9)) == morning, "Invalid entries must not block valid due schedules.");
        Check(BrightnessAutomationController.FindLatestDueSchedule(null, day, day.AddDays(1)) == null, "Missing schedules must be safe.");

        var computer = new Computer { IsBrightnessShortcutsEnabled = true };
        var monitor = new Monitor("first", "First", new System.Drawing.Size(1920, 1080), 60) { CustomName = "Desk" };
        var other = new Monitor("second", "Second", new System.Drawing.Size(1920, 1080), 60);
        var profile = new Profile(monitor, "Default", new ProfileSetting(0.5, 0.5, 1, 0.5), true, true);
        var otherProfile = new Profile(other, "Default", new ProfileSetting(0.5, 0.5, 1, 0.5), true, true);
        monitor.Profiles.Add(profile);
        other.Profiles.Add(otherProfile);
        computer.Monitors.AddRange(new[] { monitor, other });
        computer.BrightnessDecreaseKey = computer.BrightnessIncreaseKey;
        computer.BrightnessDecreaseKey = Key.PageDown;
        profile.HotkeyKey = computer.BrightnessIncreaseKey;
        profile.HotkeyModifiers = computer.BrightnessIncreaseModifiers;
        Check(ShellViewModel.GetProfileShortcutValidationError(computer, profile) == null,
            "A saved legacy brightness shortcut must not reserve the combination of a retained profile shortcut.");
        computer.IsBrightnessShortcutsEnabled = false;
        Check(ShellViewModel.GetProfileShortcutValidationError(computer, profile) == null, "Disabled brightness shortcuts must release profile combinations.");
        otherProfile.HotkeyKey = profile.HotkeyKey;
        otherProfile.HotkeyModifiers = profile.HotkeyModifiers;
        Check(ShellViewModel.GetProfileShortcutValidationError(computer, profile) != null, "Profile conflicts must span monitors.");
        otherProfile.HotkeyKey = null;
        profile.HotkeyKey = Key.A;
        profile.HotkeyModifiers = null;
        Check(ShellViewModel.GetProfileShortcutValidationError(computer, profile) != null, "Unmodified letter shortcuts must fail validation.");
        profile.HotkeyKey = null;
        profile.HotkeyModifiers = null;
        computer.BrightnessShortcutStep = 0;
        computer.BrightnessShortcutStep = 10;

        var directory = Path.Combine(AppContext.BaseDirectory, "brightness-features-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var platform = PlatformProvider.Current;
        PlatformProvider.Current = new DefaultPlatformProvider();
        try
        {
            var data = new DataController(directory, Path.Combine(directory, "missing.json"));
            var hardware = new FakeBrightness();
            var first = new FakeDisplay("first");
            var second = new FakeDisplay("second");
            hardware.Levels[first.DevicePath] = 20;
            hardware.Levels[second.DevicePath] = 90;
            var cache = new DisplayCache();
            var logger = LogManager.GetLogger("BrightnessFeatures");
            var persistence = new BrightnessPersistenceController(data, cache, hardware, logger);
            persistence.Attach(computer);
            persistence.IsLinked = true;
            Check(data.Load().Value.IsBrightnessLinked && persistence.IsLinked, "Link preference must round-trip.");
            Check(persistence.GetMonitorName(first) == "Desk", "Brightness rows must use saved custom monitor labels.");
            using var automation = new FakeAutomation(cache, hardware, persistence, logger, new[] { first, second });
            automation.Attach(computer);
            Pump(() => automation.AdjustBrightnessAsync(15));
            Check(hardware.Levels["first"] == 35 && hardware.Levels["second"] == 100, "Shortcuts must preserve relative levels and clamp at 100.");
            Check(monitor.LastBrightness == 35 && other.LastBrightness == 100, "Only successful shortcut writes must be remembered.");
            Pump(() => automation.AdjustBrightnessAsync(int.MinValue));
            Check(hardware.Levels.Values.All(level => level == 0), "Large negative steps cannot overflow.");
            hardware.FailReads.Add("first");
            var writes = hardware.Writes;
            Pump(() => automation.AdjustBrightnessAsync(10));
            Check(hardware.Writes == writes + 1 && hardware.Levels["first"] == 0 && hardware.Levels["second"] == 10,
                "A failed read must skip that monitor instead of guessing its level.");
            Check(automation.Status.Contains("1 failed"), "Automation failures must offer a retry route.");
            hardware.FailReads.Clear();
            automation.Detach();
            writes = hardware.Writes;
            Pump(() => automation.AdjustBrightnessAsync(50));
            Check(hardware.Writes == writes, "Detached automation must not write hardware during reset.");

            using (var row = new BrightnessMonitorViewModel(first, hardware, brightnessApplied: persistence.Remember, name: "Desk"))
            {
                hardware.FailWrites = true;
                row.Brightness = 65;
                Pump(() => row.FlushPendingBrightnessAsync());
                Check(row.HasError && row.StatusMessage.Contains("failed") && monitor.LastBrightness == 0,
                    "Failed slider writes must show an error without saving the requested level.");
                hardware.FailWrites = false;
                row.Brightness = 65;
                Pump(() => row.FlushPendingBrightnessAsync());
                Check(!row.HasError && hardware.Levels["first"] == 65 && monitor.LastBrightness == 65,
                    "Moving the slider after failure must apply its requested value without a Retry button.");
                writes = hardware.Writes;
                hardware.FailNextWrites = 2;
                row.Brightness = 70;
                Pump(() => row.FlushPendingBrightnessAsync());
                Check(hardware.Writes == writes + 3 && hardware.Levels["first"] == 70 && !row.HasError,
                    "A monitor that is still busy on the first retry must recover without another slider change.");
                var failedWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var attemptsBeforeEdit = hardware.Writes;
                hardware.BeforeWrite = () => failedWriteStarted.TrySetResult();
                hardware.FailNextWrites = 1;
                Pump(async () =>
                {
                    row.Brightness = 71;
                    var flush = row.FlushPendingBrightnessAsync();
                    await failedWriteStarted.Task;
                    row.Brightness = 72;
                    await flush;
                });
                hardware.BeforeWrite = null;
                Check(hardware.Writes == attemptsBeforeEdit + 2 && monitor.LastBrightness == 72,
                    "New slider input must supersede a failed write waiting to retry.");
                using var started = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                hardware.BeforeWrite = () => { started.Set(); if (!release.Wait(5000)) throw new TimeoutException(); };
                writes = hardware.Writes;
                Pump(async () =>
                {
                    row.Brightness = 10;
                    var flush = row.FlushPendingBrightnessAsync();
                    if (!await Task.Run(() => started.Wait(5000))) throw new TimeoutException("Write never started");
                    row.Brightness = 25;
                    row.Brightness = 60;
                    row.Brightness = 95;
                    Check(row.Brightness == 95, "Slow hardware must not block new slider input.");
                    release.Set();
                    await flush;
                });
                hardware.BeforeWrite = null;
                Check(hardware.Writes == writes + 2 && hardware.Levels["first"] == 95 && row.Brightness == 95 && monitor.LastBrightness == 95,
                    "Queued input must coalesce to the latest value and flush it without stale slider feedback.");
                hardware.ExternalStatus(first, new BrightnessStatus("Shortcut", false, 40));
                Check(row.Brightness == 40, "Open rows must follow successful shortcut or schedule writes.");
                row.ApplyBrightness(double.NaN);
                Check(row.Brightness == 40, "Invalid linked slider values must be ignored.");
                hardware.FailReads.Add("first");
                hardware.FailSupport.Add("first");
                Pump(() => row.RefreshBrightnessAsync());
                Check(row.Brightness == 40 && row.BrightnessText == "40%" && !row.SupportsBrightness,
                    "An unavailable monitor must retain its last known value instead of guessing 50%.");
                using (var sleepingRow = new BrightnessMonitorViewModel(first, hardware, name: "Sleeping"))
                    Check(sleepingRow.Brightness == 40, "Reopening after a failed read must reuse the last successful hardware value.");
                hardware.FailReads.Clear();
                hardware.FailSupport.Clear();
                hardware.Levels["first"] = 30;
                Pump(() => row.RefreshBrightnessAsync(new FakeDisplay("first")));
                Check(row.SupportsBrightness && !row.HasError && row.Brightness == 30,
                    "A returning monitor must reconnect its existing slider and replace its stale display object.");
                row.Brightness = 75;
                Pump(() => row.FlushPendingBrightnessAsync());
                Check(hardware.Levels["first"] == 75, "A recovered slider must accept brightness changes again.");
                // Exercise the row's read-only reconnect state independently of automatic restoration.
                persistence.Detach();
                hardware.NotifyDisplayPower(false);
                Check(!row.SupportsBrightness && row.Brightness == 75, "Display sleep must suspend controls without changing the visible value.");
                hardware.FailReads.Add("first");
                hardware.FailSupport.Add("first");
                Pump(async () => { hardware.NotifyDisplayPower(true); await Task.Delay(50); });
                Check(row.IsReconnecting && !row.HasError && !row.SupportsBrightness && row.Brightness == 75,
                    "During wake recovery, keep the last known level and show reconnecting while DDC is unavailable.");
                hardware.FailReads.Clear();
                hardware.FailSupport.Clear();
                Pump(async () => { await Task.Delay(50); await row.RefreshBrightnessAsync(); });
                Check(row.SupportsBrightness && !row.IsReconnecting && !row.HasError && row.Brightness == 75,
                    "Display wake must automatically recover controls.");
            }
            hardware.FailReads.Add("unknown");
            using (var unknown = new BrightnessMonitorViewModel(new FakeDisplay("unknown"), hardware, name: "Unknown"))
                Check(unknown.BrightnessText == "—" && unknown.Brightness != 50, "A monitor without any known level must show an unknown value, never invent 50%.");
            hardware.FailReads.Clear();
            hardware.StatusChanged += (_, _) => throw new InvalidOperationException("Subscriber failure");
            hardware.ExternalStatus(first, new BrightnessStatus("Saved", false, 40));
            Check(hardware.GetStatus(first)?.Message == "Saved", "A feedback subscriber cannot corrupt recorded hardware status.");

            var settings = new SettingsViewModel(computer, new RegistryController(), data);
            settings.IsStartMinimized = true;
            settings.IsMinimizeToTray = true;
            var savedPreferences = data.Load().Value;
            Check(savedPreferences.IsStartMinimized && savedPreferences.IsMinimizeToTray,
                "Settings switches must write immediately without a Save action.");
            settings.IsStartMinimized = false;
            Check(!data.Load().Value.IsStartMinimized, "Turning a setting off must also save immediately.");

            var blocked = Path.Combine(directory, "blocked");
            File.WriteAllText(blocked, "sentinel");
            var blockedData = new DataController(blocked, Path.Combine(directory, "missing-legacy.json"));
            var blockedSettings = new SettingsViewModel(computer, new RegistryController(), blockedData);
            blockedSettings.IsStartMinimized = true;
            Check(!computer.IsStartMinimized && blockedSettings.SettingsStatus.Contains("Could not save"),
                "Failed option saves must restore their old values and report the error.");

            var editedDisplay = new FakeDisplay("edited");
            var editedMonitor = new Monitor("edited", "Edited", new System.Drawing.Size(1920, 1080), 60)
            {
                LastBrightness = 40
            };
            editedMonitor.Profiles.Add(new Profile(editedMonitor, "Default", new(.5, .5, 1, .5), true, true));
            computer.Monitors.Add(editedMonitor);
            monitor.LastBrightness = 68;
            other.LastBrightness = 100;

            var firstRestoreAttempts = 0;
            const int rejectedRestoreAttempts = 12;
            var startupHardware = new FakeBrightness
            {
                RejectWrite = display => display.DevicePath == first.DevicePath &&
                    Interlocked.Increment(ref firstRestoreAttempts) <= rejectedRestoreAttempts
            };
            startupHardware.Levels[first.DevicePath] = 9;
            startupHardware.Levels[second.DevicePath] = 100;
            startupHardware.Levels[editedDisplay.DevicePath] = 25;

            var startupCache = new FixedDisplayCache(new[] { first, second, editedDisplay });
            var clock = new WakeClock();
            var startupPersistence = new BrightnessPersistenceController(data, startupCache, startupHardware, logger, clock);
            startupPersistence.Attach(computer);
            using var flyout = new BrightnessFlyoutViewModel(startupHardware, startupCache, startupPersistence,
                deferInitialization: false);
            var restoreMethod = typeof(BrightnessPersistenceController).GetMethod("RestoreOnStartupAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var displayChanged = typeof(BrightnessPersistenceController).GetMethod("NotifyDisplaysChanged",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            async Task FinishWakeAsync()
            {
                var recovery = (Task)restoreMethod.Invoke(startupPersistence, null)!;
                while (!recovery.IsCompleted)
                {
                    await Task.WhenAny(recovery, Task.Delay(50));
                    clock.Advance(2);
                    displayChanged.Invoke(startupPersistence, null);
                }
                await recovery;
            }
            Pump(async () =>
            {
                var restore = (Task)restoreMethod.Invoke(startupPersistence, null)!;
                var editedRow = flyout.Monitors.Single(row => row.Display == editedDisplay);
                editedRow.Brightness = 65;
                await editedRow.FlushPendingBrightnessAsync();
                for (var attempt = 1; attempt <= rejectedRestoreAttempts; attempt++)
                {
                    while (Volatile.Read(ref firstRestoreAttempts) < attempt) await Task.Delay(10);
                    displayChanged.Invoke(startupPersistence, null);
                }
                await restore;
            });
            Check(!computer.IsRememberBrightnessOnStart && firstRestoreAttempts == rejectedRestoreAttempts + 1 &&
                startupHardware.Levels[first.DevicePath] == 68,
                "Startup restores the last slider level even after the monitor rejects more attempts than the old retry limit.");
            Check(startupHardware.Levels[second.DevicePath] == 100 && startupHardware.Writes == rejectedRestoreAttempts + 2,
                "Startup must skip a display that already has the saved level and avoid writing a superseded level.");
            Check(data.Load().Value.Monitors.Single(item => item.DisplayDevicePath == editedDisplay.DevicePath).LastBrightness == 65 &&
                startupHardware.Levels[editedDisplay.DevicePath] == 65,
                "A slider change during startup must take precedence on disk and on the display.");

            flyout.Dispose();
            Pump(async () =>
            {
                var beforeWake = startupHardware.Writes;
                startupHardware.Levels[first.DevicePath] = 90;
                startupHardware.NotifyDisplayPower(true);
                await (Task)restoreMethod.Invoke(startupPersistence, null)!;
                Check(startupHardware.Levels[first.DevicePath] == 90 && startupHardware.Writes == beforeWake,
                    "An awake notification without preceding sleep must leave manual OSD changes alone.");

                startupHardware.NotifyDisplayPower(false);
                startupHardware.FailNextWrites = 1;
                startupHardware.NotifyDisplayPower(true);
                await FinishWakeAsync();
                Check(startupHardware.Levels[first.DevicePath] == 68 && monitor.LastBrightness == 68 &&
                      startupHardware.Writes == beforeWake + 2,
                    "With the flyout closed, wake must retry the saved level after an OSD reset and skip unchanged displays.");

                // Simulate a slow first response followed by several good readings and a late OSD reset.
                var matchingReads = 0;
                void ResetAfterRead(Display display, BrightnessStatus status)
                {
                    if (display != first || status.Brightness != 68) return;
                    if (Interlocked.Increment(ref matchingReads) < 3) return;
                    startupHardware.StatusChanged -= ResetAfterRead;
                    startupHardware.Levels[first.DevicePath] = 85;
                }
                startupHardware.NotifyDisplayPower(false);
                startupHardware.StatusChanged += ResetAfterRead;
                startupHardware.NotifyDisplayPower(true);
                clock.Advance(20);
                await FinishWakeAsync();
                Check(matchingReads == 3 && startupHardware.Levels[first.DevicePath] == 68 &&
                      startupHardware.Writes == beforeWake + 3,
                    "Wake must correct a late OSD reset after several successful reads.");

                startupHardware.NotifyDisplayPower(false);
                startupHardware.NotifyDisplayPower(true);
                using var activeRow = new BrightnessMonitorViewModel(editedDisplay, startupHardware,
                    brightnessApplied: startupPersistence.Remember, name: "Edited", persistence: startupPersistence);
                activeRow.Brightness = 35;
                await activeRow.FlushPendingBrightnessAsync();
                await FinishWakeAsync();
                Check(startupHardware.Levels[editedDisplay.DevicePath] == 35 && editedMonitor.LastBrightness == 35,
                    "A manual adjustment during wake must cancel the remaining checks of the old level.");
            });

            Pump(async () =>
            {
                var beforeWake = startupHardware.Writes;
                startupHardware.NotifyDisplayPower(false);
                startupHardware.FailReads.Add(editedDisplay.DevicePath);
                startupHardware.Levels[editedDisplay.DevicePath] = 85;
                startupHardware.NotifyDisplayPower(true);
                await FinishWakeAsync();
                startupHardware.FailReads.Clear();
                Check(startupHardware.Levels[editedDisplay.DevicePath] == 35 && startupHardware.Writes == beforeWake + 1,
                    "A write-only monitor must receive the saved level just once during wake verification.");
            });

            var queuedFlyout = new BrightnessFlyoutViewModel(startupHardware, startupCache, startupPersistence,
                deferInitialization: false);
            Pump(async () =>
            {
                startupHardware.NotifyDisplayPower(false);
                startupHardware.FailReads.Add(first.DevicePath);
                startupHardware.FailSupport.Add(first.DevicePath);
                startupHardware.FailWrites = true;
                startupHardware.NotifyDisplayPower(true);
                var row = queuedFlyout.Monitors.Single(item => item.Display == first);
                while (row.SupportsBrightness || !row.IsReconnecting) await Task.Delay(10);
                Check(row.CanAdjustBrightness, "A previously supported display can accept a new request while it reconnects.");
                row.Brightness = 71;
                await row.FlushPendingBrightnessAsync();
                row.Brightness = 74;
                await row.FlushPendingBrightnessAsync();
                Check(row.StatusMessage.Contains("74%") && monitor.LastBrightness == 68,
                    "Only the latest unconfirmed target is pending and saved brightness stays confirmed.");
                queuedFlyout.Dispose();

                startupHardware.NotifyDisplayPower(false);
                var writesWhileAsleep = startupHardware.Writes;
                await Task.Delay(1100);
                Check(startupHardware.Writes == writesWhileAsleep, "Pending requests must not send commands to sleeping displays.");

                startupHardware.FailReads.Clear();
                startupHardware.FailSupport.Clear();
                startupHardware.FailWrites = false;
                startupHardware.NotifyDisplayPower(true);
                await FinishWakeAsync();
                Check(startupHardware.Levels[first.DevicePath] == 74 && monitor.LastBrightness == 74 &&
                      startupHardware.Writes == writesWhileAsleep + 1,
                    "Wake must finish the latest queued adjustment and persist it even after the flyout closes.");
            });
            startupPersistence.Detach();
        }
        finally
        {
            PlatformProvider.Current = platform;
            Directory.Delete(directory, true);
        }
        return count;
    }

    private sealed class WakeClock : TimeProvider
    {
        private long _seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _seconds;
        public void Advance(int seconds) => _seconds += seconds;
    }

    private sealed class FakeBrightness : MonitorBrightnessController
    {
        public FakeBrightness() : base(LogManager.GetLogger("FakeBrightness")) { }
        public readonly ConcurrentDictionary<string, int> Levels = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> FailReads = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> FailSupport = new(StringComparer.OrdinalIgnoreCase);
        public bool FailWrites;
        public int FailNextWrites;
        public Action? BeforeWrite;
        public Func<Display, bool>? RejectWrite;
        public int Writes;
        public override bool SupportsBrightness(Display display) => !IsDisplaySleeping && !FailSupport.Contains(display.DevicePath);
        public override int? GetBrightness(Display display)
        {
            int? value = FailReads.Contains(display.DevicePath) ? null : Levels[display.DevicePath];
            RecordStatus(display, new BrightnessStatus(value.HasValue ? "Connected" : "Read failed", !value.HasValue, value));
            return value;
        }
        public override bool SetBrightness(Display display, int brightness)
        {
            Interlocked.Increment(ref Writes);
            BeforeWrite?.Invoke();
            var fail = FailWrites || RejectWrite?.Invoke(display) == true || Interlocked.Decrement(ref FailNextWrites) >= 0;
            if (!fail) Levels[display.DevicePath] = brightness;
            RecordStatus(display, new BrightnessStatus(fail ? "Write failed" : "Applied", fail, brightness));
            return !fail;
        }
        public void ExternalStatus(Display display, BrightnessStatus status) => RecordStatus(display, status);
    }

    private sealed class FixedDisplayCache(IReadOnlyList<Display> displays) : DisplayCache
    {
        public override IReadOnlyList<Display> GetDisplays() => displays;
        public override void Refresh() { }
    }

    internal static void Pump(Func<Task> work)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        try
        {
            var task = work();
            var frame = new DispatcherFrame();
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            timeout.Tick += (_, _) => frame.Continue = false;
            timeout.Start();
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            if (!task.IsCompleted) Dispatcher.PushFrame(frame);
            timeout.Stop();
            if (!task.IsCompleted) throw new TimeoutException("Brightness worker did not finish.");
            task.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }
    private sealed class FakeAutomation : BrightnessAutomationController
    {
        private readonly IReadOnlyList<Display> _displays;
        public FakeAutomation(DisplayCache cache, MonitorBrightnessController hardware, BrightnessPersistenceController persistence,
            ILogger logger, IReadOnlyList<Display> displays) : base(cache, hardware, persistence, logger) => _displays = displays;
        protected override IReadOnlyList<Display> GetConnectedDisplays() => _displays;
    }
    private sealed class FakeDisplay : Display
    {
        public FakeDisplay(string path) : base(new FakeDevice(path)) { }
        public override bool IsAvailable => false;
    }
    private sealed class FakeDevice : DisplayDevice
    {
        public FakeDevice(string path) : base(path, "Regression display", "Regression key") { }
    }
}
