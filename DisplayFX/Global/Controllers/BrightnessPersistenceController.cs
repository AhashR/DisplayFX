using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DisplayFX.Objects.Entities;
using NLog;
using WindowsDisplayAPI;
using Monitor = DisplayFX.Objects.Entities.Monitor;

namespace DisplayFX.Global.Controllers;

/// <summary>
///     Persists confirmed hardware brightness and keeps pending writes across display outages.
/// </summary>
public class BrightnessPersistenceController
{
    private static readonly TimeSpan WakeVerificationWindow = TimeSpan.FromSeconds(12);
    private readonly TimeProvider _clock;
    private readonly DataController _dataController;
    private readonly DisplayCache _displayCache;
    private readonly ILogger _logger;
    private readonly MonitorBrightnessController _monitorBrightnessController;
    private readonly Dictionary<Monitor, PendingBrightness> _pending = new();
    private sealed record PendingBrightness(int Level, bool Remember, CancellationTokenSource Cancellation,
        bool VerifyOnWake = false, long? FirstResponse = null);
    private Computer? _computer;
    private bool _startupRestoreStarted;
    private bool _restoreOnWake;
    private Task _recovery = Task.CompletedTask;
    private CancellationTokenSource? _recoveryWait;
    private bool _recoverNow;

    public BrightnessPersistenceController(
        DataController dataController,
        DisplayCache displayCache,
        MonitorBrightnessController monitorBrightnessController,
        ILogger logger, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _dataController = dataController;
        _displayCache = displayCache;
        _monitorBrightnessController = monitorBrightnessController;
        _logger = logger;
    }

    /// <summary>
    ///     Connects brightness changes to the Computer instance owned by the
    ///     shell so subsequent saves cannot overwrite the remembered values.
    /// </summary>
    public void Attach(Computer computer)
    {
        if (ReferenceEquals(computer, _computer)) return;
        Detach();
        _computer = computer;
        _monitorBrightnessController.DisplayPowerChanged += OnDisplayPowerChanged;
    }

    public void Detach()
    {
        _monitorBrightnessController.DisplayPowerChanged -= OnDisplayPowerChanged;
        foreach (var monitor in _pending.Keys.ToArray()) RemovePending(monitor);
        _computer = null;
        _startupRestoreStarted = false;
        _restoreOnWake = false;
        _recoverNow = false;
        _recoveryWait?.Cancel();
    }

    public bool IsLinked
    {
        get => _computer?.IsBrightnessLinked == true;
        set
        {
            if (_computer is null || _computer.IsBrightnessLinked == value)
                return;
            var previous = _computer.IsBrightnessLinked;
            _computer.IsBrightnessLinked = value;
            try
            {
                _dataController.Write(_computer);
            }
            catch (Exception exception)
            {
                _computer.IsBrightnessLinked = previous;
                _logger.Warn(exception, "Failed to save linked brightness controls.");
                throw;
            }
        }
    }

    public string? GetMonitorName(Display display) => _computer?.Monitors.FirstOrDefault(monitor =>
        string.Equals(monitor.DisplayDevicePath, display.DevicePath, StringComparison.OrdinalIgnoreCase))?.DisplayName;
    public int? GetRememberedBrightness(Display display) => _computer?.Monitors.FirstOrDefault(monitor =>
        string.Equals(monitor.DisplayDevicePath, display.DevicePath, StringComparison.OrdinalIgnoreCase))?.LastBrightness;
    public DisplayFX.Objects.Entities.Monitor? GetMonitor(Display display) => _computer?.Monitors.FirstOrDefault(monitor => string.Equals(monitor.DisplayDevicePath, display.DevicePath, StringComparison.OrdinalIgnoreCase));
    internal void SupersedePendingBrightness(Display display)
    {
        if (GetMonitor(display) is { } monitor) RemovePending(monitor);
        if (_pending.Count == 0) _recoveryWait?.Cancel();
    }

    internal int? GetPendingSliderBrightness(Display display) =>
        GetMonitor(display) is { } monitor && _pending.TryGetValue(monitor, out var pending) && pending.Remember
            ? pending.Level : null;

    internal bool DeferSliderBrightness(Display display, int brightness)
    {
        if (GetMonitor(display) is not { } monitor ||
            (monitor.LastBrightness == null && _monitorBrightnessController.GetLastKnownBrightness(display) == null))
            return false;

        RemovePending(monitor);
        _pending.Add(monitor, new PendingBrightness(brightness, true, new CancellationTokenSource()));
        NotifyDisplaysChanged();
        StartRecovery();
        return true;
    }

    internal Task RestoreOnStartupAsync()
    {
        if (_computer is null || _startupRestoreStarted)
            return _recovery;

        _startupRestoreStarted = true;
        QueueRememberedBrightness(_computer);
        NotifyDisplaysChanged();
        StartRecovery();
        return _recovery;
    }

    private void QueueRememberedBrightness(Computer computer)
    {
        foreach (var monitor in computer.Monitors)
        {
            if (monitor.LastBrightness is int brightness && !_pending.ContainsKey(monitor))
                _pending.Add(monitor, new PendingBrightness(brightness, false, new CancellationTokenSource()));
        }
    }

    private void RemovePending(Monitor monitor)
    {
        if (!_pending.Remove(monitor, out var pending)) return;
        pending.Cancellation.Cancel();
        pending.Cancellation.Dispose();
    }

    private void StartRecovery()
    {
        if (_recovery.IsCompleted && _pending.Count > 0) _recovery = RecoverAsync();
    }

    internal void NotifyDisplaysChanged()
    {
        if (_pending.Count == 0) return;
        _recoverNow = true;
        _recoveryWait?.Cancel();
    }

    private void OnDisplayPowerChanged(bool awake)
    {
        if (!awake)
        {
            _restoreOnWake = true;
            _recoveryWait?.Cancel();
            return;
        }

        if (_restoreOnWake && _computer != null)
        {
            _restoreOnWake = false;
            QueueRememberedBrightness(_computer);
            // Each monitor can take a different time to start answering DDC requests.
            foreach (var monitor in _pending.Keys.ToArray())
                _pending[monitor] = _pending[monitor] with { VerifyOnWake = true, FirstResponse = null };
        }
        NotifyDisplaysChanged();
        StartRecovery();
    }

    private async Task RecoverAsync()
    {
        var delay = 1;
        while (_pending.Count > 0)
        {
            if (_monitorBrightnessController.IsDisplaySleeping || !_recoverNow)
            {
                using var wait = new CancellationTokenSource();
                _recoveryWait = wait;
                var interval = _monitorBrightnessController.IsDisplaySleeping
                    ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(delay);
                try { await Task.Delay(interval, wait.Token); }
                catch (OperationCanceledException) { }
                finally { _recoveryWait = null; }
            }

            if (_pending.Count == 0 || _monitorBrightnessController.IsDisplaySleeping) continue;
            if (_recoverNow) delay = 1;
            _recoverNow = false;
            try { await TryPendingBrightnessAsync(); }
            catch (Exception exception)
            {
                _logger.Warn(exception, "Could not check pending monitor brightness.");
            }
            var maximumDelay = _pending.Values.Any(pending => pending.Remember) ? 5 : 30;
            if (_pending.Values.Any(pending => pending.FirstResponse is long first &&
                _clock.GetElapsedTime(first) < WakeVerificationWindow)) maximumDelay = 4;
            delay = Math.Min(delay * 2, maximumDelay);
        }
    }

    private async Task TryPendingBrightnessAsync()
    {
        var displays = await Task.Run(() =>
        {
            _displayCache.Refresh();
            return _displayCache.GetDisplays();
        });

        var attempts = _pending.Select(async entry =>
        {
            var (monitor, pending) = entry;
            var display = displays.FirstOrDefault(candidate =>
                string.Equals(candidate.DevicePath, monitor.DisplayDevicePath, StringComparison.OrdinalIgnoreCase));
            if (display == null) return;
            var token = pending.Cancellation.Token;
            try
            {
                var (applied, readable) = await Task.Run(() =>
                    _monitorBrightnessController.RestoreBrightness(display, pending.Level, token));
                if (!applied || _monitorBrightnessController.IsDisplaySleeping) return;
                if (!_pending.TryGetValue(monitor, out var current) || !ReferenceEquals(current, pending)) return;
                // Firmware can reload the OSD level even after several correct readings.
                // Never repeat a successful blind write to a write-only monitor.
                var first = pending.FirstResponse ?? _clock.GetTimestamp();
                if (pending.VerifyOnWake && readable && _clock.GetElapsedTime(first) < WakeVerificationWindow)
                {
                    if (!pending.FirstResponse.HasValue)
                        _pending[monitor] = pending with { FirstResponse = first, Remember = false };
                }
                else RemovePending(monitor);
                if (pending.Remember) Remember(display, pending.Level);
            }
            catch (Exception exception)
            {
                _logger.Warn(exception, "Could not recover brightness for {0}.", monitor.DisplayName);
            }
        }).ToArray();
        await Task.WhenAll(attempts);
    }

    public void Remember(Display display, int brightness)
    {
        if (_computer is null)
            return;
        if (_monitorBrightnessController.GetLastKnownBrightness(display) is int latest && latest != brightness)
            return; // A delayed UI completion must not replace a newer accepted value.

        var monitor = _computer.Monitors.FirstOrDefault(candidate =>
            string.Equals(candidate.DisplayDevicePath, display.DevicePath,
                StringComparison.OrdinalIgnoreCase));

        if (monitor is null)
            return;

        var clampedBrightness = Math.Clamp(brightness, 0, 100);
        if (monitor.LastBrightness == clampedBrightness)
            return;

        var previousBrightness = monitor.LastBrightness;
        monitor.LastBrightness = clampedBrightness;

        try
        {
            _dataController.Write(_computer);
        }
        catch (Exception exception)
        {
            monitor.LastBrightness = previousBrightness;
            _logger.Warn(exception, "Failed to remember monitor brightness.");
        }
    }
}
