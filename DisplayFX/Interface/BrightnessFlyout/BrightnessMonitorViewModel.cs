using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Caliburn.Micro;
using DisplayFX.Global.Controllers;
using WindowsDisplayAPI;
using WindowsDisplayAPI.DisplayConfig;

namespace DisplayFX.Interface.BrightnessFlyout;

/// <summary>Coalesces slider input and serializes slow monitor writes away from the UI thread.</summary>
public class BrightnessMonitorViewModel : Screen, IDisposable
{
    private static readonly int[] WriteRetryDelays = { 180, 600, 1500 };
    private readonly MonitorBrightnessController _brightnessController;
    private readonly Action<BrightnessMonitorViewModel, double>? _brightnessChanged;
    private readonly Action<Display, int>? _brightnessApplied;
    private readonly BrightnessPersistenceController? _persistence;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _writeDebounce;
    private readonly DispatcherTimer _recoveryTimer;
    private Task _worker = Task.CompletedTask;
    private CancellationTokenSource? _retryDelay;
    private int? _pendingBrightness;
    private bool _writeInFlight;
    private bool _disposed;
    private double _brightness;
    private string _statusMessage = "";
    private bool _hasError;
    private bool _isReconnecting;
    private bool _refreshing;
    private bool _initializing;
    private bool _hasKnownBrightness;
    private int? _confirmedBrightness;
    private long _editVersion;

    public BrightnessMonitorViewModel(Display display, MonitorBrightnessController brightnessController,
        Action<BrightnessMonitorViewModel, double>? brightnessChanged = null,
        Action<Display, int>? brightnessApplied = null, string? name = null, int? rememberedBrightness = null,
        bool deferInitialization = false, string details = "", BrightnessPersistenceController? persistence = null)
    {
        Display = display;
        Details = details;
        _brightnessController = brightnessController;
        _brightnessChanged = brightnessChanged;
        _brightnessApplied = brightnessApplied;
        _persistence = persistence;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        Name = string.IsNullOrWhiteSpace(name) ? (deferInitialization ? "Monitor" : ResolveName(display)) : name;
        var current = deferInitialization ? null : brightnessController.GetBrightness(display);
        SupportsBrightness = !brightnessController.IsDisplaySleeping && (deferInitialization || current.HasValue || brightnessController.SupportsBrightness(display));
        var known = current ?? brightnessController.GetLastKnownBrightness(display) ?? rememberedBrightness;
        _brightness = known ?? 0;
        _hasKnownBrightness = known.HasValue;
        _confirmedBrightness = known;
        _initializing = deferInitialization;
        if (!deferInitialization && !brightnessController.IsDisplaySleeping)
            UpdateReadStatus(current, SupportsBrightness);
        _writeDebounce = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        { Interval = TimeSpan.FromMilliseconds(120) };
        _writeDebounce.Tick += OnWriteTick;
        _recoveryTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromSeconds(3) };
        _recoveryTimer.Tick += OnRecoveryTick;
        _recoveryTimer.Start();
        brightnessController.StatusChanged += OnStatusChanged;
        brightnessController.DisplayPowerChanged += OnDisplayPowerChanged;
        if (deferInitialization) _ = InitializeAsync(string.IsNullOrWhiteSpace(name));
    }

    private async Task InitializeAsync(bool resolveName)
    {
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (_disposed) return;
            if (resolveName)
            {
                var name = await Task.Run(() => ResolveName(Display));
                if (_disposed) return;
                Name = name;
                NotifyOfPropertyChange(nameof(Name));
            }
            await RefreshBrightnessAsync();
        }
        finally { _initializing = false; }
    }

    public Display Display { get; private set; }
    public string Name { get; private set; }
    public string Details { get; }
    public bool HasDetails => Details.Length > 0;
    public bool SupportsBrightness { get; private set; }
    public bool CanAdjustBrightness => !_brightnessController.IsDisplaySleeping &&
        (SupportsBrightness || (_persistence != null && _confirmedBrightness.HasValue));
    public string BrightnessText => _hasKnownBrightness ? $"{_brightness:0}%" : "—";
    public string StatusMessage
    {
        get => _statusMessage;
        private set { _statusMessage = value; NotifyOfPropertyChange(); }
    }
    public bool HasError
    {
        get => _hasError;
        private set { _hasError = value; NotifyOfPropertyChange(); }
    }
    public bool IsReconnecting
    {
        get => _isReconnecting;
        private set { _isReconnecting = value; NotifyOfPropertyChange(); }
    }
    public double Brightness
    {
        get => _brightness;
        set => QueueBrightness(value, true);
    }

    public void ApplyBrightness(double value) => QueueBrightness(value, false);

    private void QueueBrightness(double value, bool broadcast)
    {
        if (_disposed || !CanAdjustBrightness || !double.IsFinite(value)) return;
        var target = (int)Math.Round(Math.Clamp(value, 0, 100));
        if (target == _brightness && !HasError) return;
        _editVersion++;
        _brightness = target;
        _hasKnownBrightness = true;
        _pendingBrightness = target;
        _persistence?.SupersedePendingBrightness(Display);
        _retryDelay?.Cancel();
        IsReconnecting = false;
        HasError = false;
        StatusMessage = "";
        NotifyOfPropertyChange(nameof(Brightness));
        NotifyOfPropertyChange(nameof(BrightnessText));
        if (broadcast) _brightnessChanged?.Invoke(this, target);
        // Throttle, rather than restarting a debounce indefinitely during a long drag.
        if (!_writeInFlight && !_writeDebounce.IsEnabled) _writeDebounce.Start();
    }

    private void OnWriteTick(object? sender, EventArgs args)
    {
        _writeDebounce.Stop();
        StartWorker();
    }

    private void StartWorker()
    {
        if (_writeInFlight || !_pendingBrightness.HasValue || _disposed) return;
        _writeInFlight = true;
        _worker = WritePendingAsync();
    }

    private async Task WritePendingAsync()
    {
        try
        {
            while (_pendingBrightness.HasValue && !_disposed)
            {
                var target = _pendingBrightness.Value;
                _pendingBrightness = null;
                if (!SupportsBrightness && _persistence?.DeferSliderBrightness(Display, target) == true)
                {
                    ShowPendingBrightness(target);
                    continue;
                }
                var applied = await ApplyToCurrentDisplayAsync(target);
                foreach (var delay in WriteRetryDelays)
                {
                    if (applied || _pendingBrightness.HasValue || _disposed) break;
                    using var retryDelay = new CancellationTokenSource();
                    _retryDelay = retryDelay;
                    try { await Task.Delay(delay, retryDelay.Token); }
                    catch (OperationCanceledException) { break; }
                    finally { _retryDelay = null; }
                    if (_pendingBrightness.HasValue || _disposed) break;
                    applied = await ApplyToCurrentDisplayAsync(target);
                }
                var latest = _brightnessController.GetLastKnownBrightness(Display);
                if (applied && (!latest.HasValue || latest == target))
                {
                    _confirmedBrightness = target;
                    _brightnessApplied?.Invoke(Display, target);
                }
                if (!_pendingBrightness.HasValue && !_disposed)
                {
                    if (!applied && _persistence?.DeferSliderBrightness(Display, target) == true)
                        ShowPendingBrightness(target);
                    else
                    {
                        HasError = !applied;
                        StatusMessage = applied ? "" : "Brightness change failed. Check the monitor connection and DDC/CI setting.";
                    }
                }
                if (_pendingBrightness.HasValue) await Task.Delay(100);
            }
        }
        catch (Exception)
        {
            HasError = true;
            StatusMessage = "Could not apply or remember brightness. Check the monitor connection and settings folder.";
        }
        finally
        {
            _writeInFlight = false;
            NotifyOfPropertyChange(nameof(CanAdjustBrightness));
            if (!_disposed && !_pendingBrightness.HasValue)
            {
                var latest = _brightnessController.GetLastKnownBrightness(Display) ?? _confirmedBrightness;
                _brightness = latest ?? 0;
                _hasKnownBrightness = latest.HasValue;
                NotifyOfPropertyChange(nameof(Brightness));
                NotifyOfPropertyChange(nameof(BrightnessText));
            }
        }
    }

    private Task<bool> ApplyToCurrentDisplayAsync(int brightness)
    {
        var display = Display;
        return Task.Run(() => _brightnessController.SetBrightness(display, brightness));
    }

    /// <summary>Includes in-flight and final pending input, even when closing before the timer fires.</summary>
    public async Task FlushPendingBrightnessAsync()
    {
        _writeDebounce.Stop();
        StartWorker();
        await _worker;
    }

    private async void OnRecoveryTick(object? sender, EventArgs args)
    {
        if (_persistence?.GetPendingSliderBrightness(Display) == null && (IsReconnecting || HasError || !SupportsBrightness))
            await RefreshBrightnessAsync();
    }

    private void OnDisplayPowerChanged(bool awake)
    {
        void Update()
        {
            if (_disposed) return;
            if (!awake)
            {
                SupportsBrightness = false;
                IsReconnecting = false;
                HasError = false;
                StatusMessage = "Display asleep";
                NotifyOfPropertyChange(nameof(SupportsBrightness));
            }
            else _ = RefreshBrightnessAsync();
            NotifyOfPropertyChange(nameof(CanAdjustBrightness));
        }
        if (_dispatcher.CheckAccess()) Update(); else _dispatcher.BeginInvoke(Update);
    }

    public async Task RefreshBrightnessAsync(Display? updatedDisplay = null)
    {
        if (_disposed) return;
        if (updatedDisplay != null && string.Equals(updatedDisplay.DevicePath, Display.DevicePath, StringComparison.OrdinalIgnoreCase)) Display = updatedDisplay;
        if (_refreshing || _writeInFlight || _pendingBrightness.HasValue || _brightnessController.IsDisplaySleeping) return;
        _refreshing = true;
        var editVersion = _editVersion;
        var display = Display;
        try
        {
            var (current, supported, version) = await Task.Run(() =>
            {
                var brightness = _brightnessController.GetBrightness(display);
                return (brightness, brightness.HasValue || _brightnessController.SupportsBrightness(display), _brightnessController.GetVersion(display));
            });
            if (_disposed || editVersion != _editVersion || version != _brightnessController.GetVersion(Display) ||
                _writeInFlight || _pendingBrightness.HasValue || _brightnessController.IsDisplaySleeping) return;
            _confirmedBrightness = current ?? _confirmedBrightness;
            UpdateReadStatus(current, supported);
            current = _brightnessController.GetLastKnownBrightness(Display) ?? current;
            SupportsBrightness = supported;
            if (current.HasValue) { _brightness = current.Value; _hasKnownBrightness = true; }
            NotifyOfPropertyChange(nameof(SupportsBrightness));
            NotifyOfPropertyChange(nameof(CanAdjustBrightness));
            NotifyOfPropertyChange(nameof(Brightness));
            NotifyOfPropertyChange(nameof(BrightnessText));
        }
        catch (Exception) { UpdateReadStatus(null, SupportsBrightness); }
        finally { _refreshing = false; }
    }

    private void ShowPendingBrightness(int level)
    {
        HasError = false;
        StatusMessage = $"Waiting to apply {level}%…";
        IsReconnecting = true;
    }

    private void UpdateReadStatus(int? current, bool supported)
    {
        if (_persistence?.GetPendingSliderBrightness(Display) is int target && target != current)
        {
            ShowPendingBrightness(target);
            return;
        }

        IsReconnecting = !current.HasValue && _confirmedBrightness.HasValue && _brightnessController.IsAwaitingWakeResponse(Display);
        HasError = !current.HasValue && !IsReconnecting;
        StatusMessage = current.HasValue ? "" : IsReconnecting ? "Reconnecting brightness controls…" : supported
            ? "Brightness cannot be read. You can still adjust this monitor."
            : "Monitor is unavailable. Controls reconnect automatically when it responds.";
    }

    private void OnStatusChanged(Display display, BrightnessStatus status)
    {
        if (!string.Equals(display.DevicePath, Display.DevicePath, StringComparison.OrdinalIgnoreCase)) return;
        var version = _brightnessController.GetVersion(display);
        void Update()
        {
            if (_disposed || version != _brightnessController.GetVersion(display) || _initializing || _refreshing || _writeInFlight || _pendingBrightness.HasValue || _brightnessController.IsDisplaySleeping) return;
            if (status.IsError && !status.Brightness.HasValue)
            {
                UpdateReadStatus(null, SupportsBrightness);
                return;
            }
            if (status.IsError && _persistence?.GetPendingSliderBrightness(Display) is int target)
            {
                ShowPendingBrightness(target);
                return;
            }
            IsReconnecting = false;
            HasError = status.IsError;
            StatusMessage = status.IsError ? status.Message : "";
            if (!status.IsError && status.Brightness.HasValue)
            {
                _brightness = status.Brightness.Value;
                _hasKnownBrightness = true;
                _confirmedBrightness = status.Brightness.Value;
                SupportsBrightness = true;
                UpdateReadStatus(status.Brightness, true);
                NotifyOfPropertyChange(nameof(SupportsBrightness));
                NotifyOfPropertyChange(nameof(CanAdjustBrightness));
                NotifyOfPropertyChange(nameof(Brightness));
                NotifyOfPropertyChange(nameof(BrightnessText));
            }
        }
        if (_dispatcher.CheckAccess()) Update();
        else _dispatcher.BeginInvoke(Update);
    }

    public void Dispose()
    {
        _disposed = true;
        _pendingBrightness = null;
        _retryDelay?.Cancel();
        _writeDebounce.Stop();
        _writeDebounce.Tick -= OnWriteTick;
        _recoveryTimer.Stop();
        _recoveryTimer.Tick -= OnRecoveryTick;
        _brightnessController.StatusChanged -= OnStatusChanged;
        _brightnessController.DisplayPowerChanged -= OnDisplayPowerChanged;
    }

    private static string ResolveName(Display display)
    {
        try
        {
            var target = PathDisplayTarget.GetDisplayTargets().FirstOrDefault(t =>
                string.Equals(t.DevicePath, display.DevicePath, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(target?.FriendlyName)) return target.FriendlyName;
        }
        catch { }
        try { if (!string.IsNullOrWhiteSpace(display.DisplayName)) return display.DisplayName; }
        catch { }
        try { if (!string.IsNullOrWhiteSpace(display.ScreenName)) return display.ScreenName; }
        catch { }
        return "Monitor";
    }
}
