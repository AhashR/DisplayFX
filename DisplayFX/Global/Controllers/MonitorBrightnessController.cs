using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using NLog;
using WindowsDisplayAPI;

namespace DisplayFX.Global.Controllers;

/// <summary>
///     Controls the physical backlight brightness of monitors over DDC/CI,
///     using the Windows Monitor Configuration API (dxva2.dll) - the same
///     mechanism used by Twinkle Tray and Monitorian.
/// </summary>
public partial class MonitorBrightnessController
{
    /// <summary>VCP code for image luminance (backlight brightness).</summary>
    private const byte BrightnessVcpCode = 0x10;

    /// <summary>VCP code for the display power mode.</summary>
    private const byte DisplayPowerModeVcpCode = 0xD6;

    /// <summary>MC_CAPS_BRIGHTNESS: the monitor reports DDC/CI brightness support.</summary>
    private const uint MonitorCapabilitiesBrightness = 0x00000002;

    private readonly ILogger _logger;
    private readonly IInternalPanelBrightness? _internalPanels;
    private readonly ConcurrentDictionary<string, BrightnessStatus> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _lastKnown = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _versions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _responsiveWakeVersions = new(StringComparer.OrdinalIgnoreCase);
    public long GetVersion(Display display) => _versions.TryGetValue(display.DevicePath, out var version) ? version : 0;
    private volatile bool _displaysAsleep;
    private long _wakeVersion;
    public bool IsDisplaySleeping => _displaysAsleep;
    public event Action<bool>? DisplayPowerChanged;
    public int? GetLastKnownBrightness(Display display) => _lastKnown.TryGetValue(display.DevicePath, out var value) ? value : null;
    internal bool IsAwaitingWakeResponse(Display display)
    {
        var wakeVersion = Interlocked.Read(ref _wakeVersion);
        return wakeVersion != 0 && (!_responsiveWakeVersions.TryGetValue(display.DevicePath, out var lastResponse) ||
            lastResponse != wakeVersion);
    }

    public void NotifyDisplayPower(bool awake)
    {
        if (awake && _displaysAsleep) Interlocked.Increment(ref _wakeVersion);
        _displaysAsleep = !awake;
        if (awake) InvalidateTransports();
        DisplayPowerChanged?.Invoke(awake);
    }
    public void InvalidateTransports()
    {
        _internalPanels?.Invalidate();
        foreach (var channel in _channels.Values) channel.Invalidated = true;
    }
    public void InvalidateDisplayTransport(Display display)
    {
        if (_channels.TryGetValue(display.DevicePath, out var channel)) channel.Invalidated = true;
        _internalPanels?.Invalidate();
    }

    private sealed class Channel
    {
        public bool? HighLevel;
        public uint Minimum;
        public uint Maximum = 100;
        public bool HasReadback;
        public bool HasCurrentReadRange;
        public bool? WriteHighLevel;
        public (uint Minimum, uint Maximum)? WriteRange;
        public volatile bool Invalidated;
    }
    private static void RefreshChannel(Channel channel)
    {
        if (!channel.Invalidated) return;
        channel.Invalidated = false;
        channel.HasCurrentReadRange = false;
        channel.WriteRange = null;
    }
    private readonly ConcurrentDictionary<string, Channel> _channels = new(StringComparer.OrdinalIgnoreCase);

    public event Action<Display, BrightnessStatus>? StatusChanged;

    public BrightnessStatus? GetStatus(Display display) =>
        _statuses.TryGetValue(display.DevicePath, out var status) ? status : null;

    protected void RecordStatus(Display display, BrightnessStatus status)
    {
        _statuses[display.DevicePath] = status;
        if (!status.IsError && status.Brightness.HasValue)
        {
            _responsiveWakeVersions[display.DevicePath] = Interlocked.Read(ref _wakeVersion);
            if (!_lastKnown.TryGetValue(display.DevicePath, out var previous) || previous != status.Brightness.Value)
                _versions.AddOrUpdate(display.DevicePath, 1, (_, version) => version + 1);
            _lastKnown[display.DevicePath] = status.Brightness.Value;
        }
        // UI feedback must never turn a successful hardware operation into a failure.
        if (StatusChanged == null) return;
        foreach (Action<Display, BrightnessStatus> subscriber in StatusChanged.GetInvocationList())
        {
            try { subscriber(display, status); }
            catch (Exception exception) { _logger.Warn(exception, "Could not update brightness status."); }
        }
    }

    public MonitorBrightnessController(ILogger logger, IInternalPanelBrightness? internalPanels = null)
    {
        _logger = logger;
        _internalPanels = internalPanels;
    }

    /// <summary>Relative changes share the same monitor lock as absolute slider writes.</summary>
    public virtual int? AdjustBrightness(Display display, long delta)
    {
        var channel = _channels.GetOrAdd(display.DevicePath, _ => new Channel());
        lock (channel)
        {
            if (IsDisplaySleeping || GetBrightness(display) is not int current) return null;
            var target = (int)Math.Clamp(current + delta, 0L, 100L);
            return SetBrightness(display, target) ? target : null;
        }
    }
    public virtual bool SetBrightnessIfCurrent(Display display, int brightness, long expectedVersion)
    {
        var channel = _channels.GetOrAdd(display.DevicePath, _ => new Channel());
        lock (channel)
            return !IsDisplaySleeping && GetVersion(display) == expectedVersion && SetBrightness(display, brightness);
    }

    internal (bool Applied, bool Readable) RestoreBrightness(Display display, int brightness, CancellationToken cancellationToken)
    {
        var channel = _channels.GetOrAdd(display.DevicePath, _ => new Channel());
        lock (channel)
        {
            if (cancellationToken.IsCancellationRequested || IsDisplaySleeping)
                return (false, false);
            var current = GetBrightness(display);
            if (current == brightness) return (true, true);
            var applied = !cancellationToken.IsCancellationRequested && !IsDisplaySleeping && SetBrightness(display, brightness);
            return (applied, current.HasValue || channel.HasReadback);
        }
    }

    /// <summary>
    ///     Reads the current backlight brightness (0-100) of the given display,
    ///     normalized against the monitor's reported VCP maximum. Returns null
    ///     when the monitor does not expose DDC/CI brightness control.
    /// </summary>
    public virtual int? GetBrightness(Display display)
    {
        if (display is null || IsDisplaySleeping) return null;
        var channel = _channels.GetOrAdd(display.DevicePath, _ => new Channel());
        lock (channel)
        {
            if (IsDisplaySleeping) return null;
            RefreshChannel(channel);
            var brightness = TryGetBrightness(display, channel);
            if (!brightness.HasValue) channel.Invalidated = true;
            RecordStatus(display, brightness.HasValue
                ? new BrightnessStatus("", false, brightness)
                : new BrightnessStatus("Brightness unavailable. Check the monitor connection and DDC/CI setting.", true));
            return brightness;
        }
    }

    private int? TryGetBrightness(Display display, Channel channel)
    {
        if (display is null)
            return null;

        try
        {
            if (_internalPanels?.TryRead(display, out var internalLevel) == true) return internalLevel;
            var monitorHandle = GetMonitorHandle(display);
            if (monitorHandle == IntPtr.Zero)
                return null;

            var physicalMonitors = GetPhysicalMonitors(monitorHandle);
            if (physicalMonitors is null || physicalMonitors.Length == 0)
                return null;

            try
            {
                if (!HasUnambiguousTarget(display, physicalMonitors)) return null;
                foreach (var physicalMonitor in physicalMonitors)
                {
                    if (IsDisplaySleeping) return null;
                    if (ReadBrightness(physicalMonitor.Handle, channel, out var value))
                        return value;
                }
            }
            finally
            {
                ReleasePhysicalMonitors(physicalMonitors);
            }
        }
        catch (Exception e)
        {
            _logger.Warn(e, "Failed to read hardware brightness for {0}.", display.DevicePath);
        }

        return null;
    }

    /// <summary>
    ///     Determines whether the display can have its backlight brightness
    ///     controlled over DDC/CI, based on the monitor's reported capabilities.
    ///     When the capabilities can't be determined the result defaults to true so
    ///     displays that accept writes but fail reads remain adjustable.
    /// </summary>
    public virtual bool SupportsBrightness(Display display)
    {
        if (display is null || IsDisplaySleeping) return false;
        var channel = _channels.GetOrAdd(display.DevicePath, _ => new Channel());
        lock (channel) return !IsDisplaySleeping && (!channel.Invalidated && channel.HighLevel.HasValue || TrySupportsBrightness(display));
    }

    private bool TrySupportsBrightness(Display display)
    {
        if (display is null)
            return false;

        try
        {
            if (_internalPanels?.Supports(display) == true) return true;
            var monitorHandle = GetMonitorHandle(display);
            if (monitorHandle == IntPtr.Zero)
                return false;

            var physicalMonitors = GetPhysicalMonitors(monitorHandle);
            if (physicalMonitors is null || physicalMonitors.Length == 0)
                return false;

            try
            {
                if (!HasUnambiguousTarget(display, physicalMonitors)) return false;
                var hasUnknownCapabilities = false;
                foreach (var physicalMonitor in physicalMonitors)
                {
                    if (GetMonitorCapabilities(physicalMonitor.Handle, out var capabilities, out _))
                    {
                        if ((capabilities & MonitorCapabilitiesBrightness) != 0)
                            return true;
                    }
                    else
                    {
                        hasUnknownCapabilities = true;
                    }
                }

                return hasUnknownCapabilities;
            }
            finally
            {
                ReleasePhysicalMonitors(physicalMonitors);
            }
        }
        catch (Exception e)
        {
            _logger.Warn(e, "Failed to query brightness support for {0}.", display.DevicePath);
        }

        return true;
    }

    /// <summary>
    ///     Sets the hardware brightness (0-100) of the given display, scaling the
    ///     value against the monitor's reported VCP maximum. Failures (e.g.
    ///     monitors that don't support DDC/CI) are logged and ignored so they
    ///     never block the rest of a profile from being applied.
    /// </summary>
    /// <returns>True when a physical monitor accepted the brightness write.</returns>
    public virtual bool SetBrightness(Display display, int brightness)
    {
        if (display is null || IsDisplaySleeping) return false;
        var channel = _channels.GetOrAdd(display.DevicePath, _ => new Channel());
        lock (channel)
        {
            if (IsDisplaySleeping) return false;
            RefreshChannel(channel);
            var applied = TrySetBrightness(display, brightness, channel);
            if (applied) _versions.AddOrUpdate(display.DevicePath, 1, (_, version) => version + 1);
            if (!applied) channel.Invalidated = true;
            RecordStatus(display, new BrightnessStatus(applied ? "" :
                "Brightness change failed. Check the monitor connection and DDC/CI setting.", !applied,
                Math.Clamp(brightness, 0, 100)));
            return applied;
        }
    }

    private bool TrySetBrightness(Display display, int brightness, Channel channel)
    {
        if (display is null)
        {
            _logger.Warn("Cannot set hardware brightness: display has no screen.");
            return false;
        }

        try
        {
            if (_internalPanels?.Supports(display) == true) return _internalPanels.Set(display, Math.Clamp(brightness, 0, 100));
            var monitorHandle = GetMonitorHandle(display);
            if (monitorHandle == IntPtr.Zero)
            {
                _logger.Warn("Could not resolve a monitor handle for {0}.", display.DevicePath);
                return false;
            }

            var physicalMonitors = GetPhysicalMonitors(monitorHandle);
            if (physicalMonitors is null || physicalMonitors.Length == 0)
            {
                _logger.Warn("Monitor {0} does not support DDC/CI brightness.", display.DevicePath);
                return false;
            }

            try
            {
                if (!HasUnambiguousTarget(display, physicalMonitors)) return false;
                var targetBrightness = Math.Clamp(brightness, 0, 100);

                if (IsDisplaySleeping) return false;
                foreach (var monitor in physicalMonitors)
                {
                    var handle = monitor.Handle;
                    if (!channel.WriteHighLevel.HasValue && !channel.HasCurrentReadRange)
                        ReadBrightness(handle, channel, out _);
                    var highLevel = channel.WriteHighLevel ?? channel.HighLevel ?? true;
                    if (TryWriteThrough(handle, highLevel, targetBrightness, channel) ||
                        TryWriteThrough(handle, !highLevel, targetBrightness, channel)) return true;
                }
                _logger.Warn("Failed to set hardware brightness on {0}.", display.DevicePath);
            }
            finally
            {
                ReleasePhysicalMonitors(physicalMonitors);
            }
        }
        catch (Exception e)
        {
            _logger.Warn(e, "Failed to set hardware brightness for {0}.", display.DevicePath);
        }

        return false;
    }

    /// <summary>
    ///     Turns off the given displays using the DDC/CI display power mode VCP
    ///     feature. Monitors wake again on mouse or keyboard input.
    /// </summary>
    public void TurnOffDisplays(IEnumerable<Display> displays)
    {
        foreach (var display in displays)
        {
            var channel = _channels.GetOrAdd(display.DevicePath, _ => new Channel());
            lock (channel) SetPowerState(display, 5);
        }
    }

    private void SetPowerState(Display display, uint powerState)
    {
        if (display is null)
            return;

        try
        {
            var monitorHandle = GetMonitorHandle(display);
            if (monitorHandle == IntPtr.Zero)
                return;

            var physicalMonitors = GetPhysicalMonitors(monitorHandle);
            if (physicalMonitors is null || physicalMonitors.Length == 0)
                return;

            try
            {
                foreach (var physicalMonitor in physicalMonitors)
                    SetVCPFeature(physicalMonitor.Handle, DisplayPowerModeVcpCode, powerState);
            }
            finally
            {
                ReleasePhysicalMonitors(physicalMonitors);
            }
        }
        catch (Exception e)
        {
            _logger.Warn(e, "Failed to change power state for {0}.", display.DevicePath);
        }
    }

    private bool ReadBrightness(IntPtr handle, Channel channel, out int brightness, bool? onlyHighLevel = null)
    {
        var preferred = onlyHighLevel ?? channel.HighLevel ?? true;
        foreach (var highLevel in onlyHighLevel.HasValue ? new[] { preferred } : new[] { preferred, !preferred })
        {
            uint min = 0, current, max;
            var read = highLevel ? ReadHighLevel(handle, out min, out current, out max) : ReadVcp(handle, out current, out max);
            if (!read) continue;
            channel.HighLevel = highLevel;
            channel.Minimum = max <= min ? 0 : min;
            channel.Maximum = max <= min ? 100 : max;
            channel.HasReadback = true;
            channel.HasCurrentReadRange = true;
            brightness = highLevel ? NormalizeBrightness(min, current, max) : NormalizeBrightness(current, max);
            return true;
        }
        brightness = 0;
        return false;
    }

    protected virtual bool HasUnambiguousTarget(Display display, PhysicalMonitor[] monitors)
    {
        if (monitors.Length == 1) return true;
        _logger.Warn("Independent brightness is disabled for ambiguous physical outputs: {0} ({1} targets).", display.DevicePath, monitors.Length);
        return false;
    }

    private bool TryWriteThrough(IntPtr handle, bool highLevel, int target, Channel channel)
    {
        if (IsDisplaySleeping) return false;
        var range = channel.WriteHighLevel == highLevel ? channel.WriteRange : null;
        if (!range.HasValue)
        {
            // Some monitors use different Windows APIs for reading and writing.
            var probe = new Channel();
            if (!channel.HasCurrentReadRange || channel.HighLevel != highLevel)
                ReadBrightness(handle, probe, out _, highLevel);
            else
                probe = channel;
            channel.HasReadback |= probe.HasReadback;
            range = (probe.Minimum, probe.Maximum);
        }

        var (minimum, maximum) = range.Value;
        if (IsDisplaySleeping || !WriteAndCheckBrightness(handle, highLevel,
                ScaleBrightness(target, minimum, maximum), target, channel)) return false;

        channel.WriteHighLevel = highLevel;
        channel.WriteRange = range;
        return true;
    }

    private bool WriteAndCheckBrightness(IntPtr handle, bool highLevel, uint value, int target, Channel channel)
    {
        if (!(highLevel ? WriteHighLevel(handle, value) : WriteVcp(handle, value)))
            return false;

        for (var attempt = 0; attempt < 2 && !IsDisplaySleeping; attempt++)
        {
            if (ReadBrightness(handle, channel, out var actual))
            {
                var expected = ScaleBrightness(target, channel.Minimum, channel.Maximum);
                if (actual == NormalizeBrightness(channel.Minimum, expected, channel.Maximum))
                    return true;
            }
            else if (!channel.HasReadback)
            {
                // Some displays support writes without exposing a readable brightness level.
                return true;
            }

            if (attempt == 0) Thread.Sleep(60);
        }

        return false;
    }

    protected virtual bool ReadHighLevel(IntPtr handle, out uint min, out uint current, out uint max) =>
        GetMonitorBrightness(handle, out min, out current, out max);
    protected virtual bool ReadVcp(IntPtr handle, out uint current, out uint max) =>
        GetVCPFeatureAndVCPFeatureReply(handle, BrightnessVcpCode, out _, out current, out max);
    protected virtual bool WriteHighLevel(IntPtr handle, uint value) => SetMonitorBrightness(handle, value);
    protected virtual bool WriteVcp(IntPtr handle, uint value) => SetVCPFeature(handle, BrightnessVcpCode, value);
    protected virtual void ReleasePhysicalMonitors(PhysicalMonitor[] monitors) =>
        DestroyPhysicalMonitors((uint)monitors.Length, monitors);

    private static int NormalizeBrightness(uint current, uint max)
    {
        // Some monitors report a maximum of 0; the DDC/CI convention is 0-100.
        if (max == 0)
            max = 100;

        return (int)Math.Clamp(Math.Round(current * 100.0 / max), 0, 100);
    }

    private static int NormalizeBrightness(uint min, uint current, uint max)
    {
        if (max <= min)
            return (int)Math.Clamp(current, 0u, 100u);

        return (int)Math.Clamp(Math.Round(((double)current - min) * 100.0 / (max - min)), 0, 100);
    }

    private static uint ScaleBrightness(int brightness, uint max)
    {
        if (max == 0)
            return (uint)Math.Clamp(brightness, 0, 100);

        return ScaleBrightness(brightness, 0, max);
    }

    private static uint ScaleBrightness(int brightness, uint min, uint max)
    {
        if (max <= min)
            return (uint)Math.Clamp(brightness, 0, 100);

        return (uint)Math.Clamp(Math.Round(min + Math.Clamp(brightness, 0, 100) * (max - min) / 100.0), min, max);
    }

    protected virtual IntPtr GetMonitorHandle(Display display)
    {
        if (!display.IsAvailable)
            return IntPtr.Zero;

        return display.DisplayScreen?.MonitorHandle ?? IntPtr.Zero;
    }

    protected virtual PhysicalMonitor[]? GetPhysicalMonitors(IntPtr monitorHandle)
    {
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitorHandle, out var count) || count == 0)
            return null;

        var physicalMonitors = new PhysicalMonitor[count];
        return GetPhysicalMonitorsFromHMONITOR(monitorHandle, count, physicalMonitors)
            ? physicalMonitors
            : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    protected struct PhysicalMonitor
    {
        public IntPtr Handle;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
    }

    [DllImport("dxva2.dll", EntryPoint = "GetNumberOfPhysicalMonitorsFromHMONITOR")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(
        IntPtr monitorHandle, out uint count);

    [DllImport("dxva2.dll", EntryPoint = "GetPhysicalMonitorsFromHMONITOR")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(
        IntPtr monitorHandle, uint physicalMonitorArraySize,
        [Out] PhysicalMonitor[] physicalMonitorArray);

    [DllImport("dxva2.dll", EntryPoint = "DestroyPhysicalMonitors")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyPhysicalMonitors(
        uint physicalMonitorArraySize, [In] PhysicalMonitor[] physicalMonitorArray);

    [DllImport("dxva2.dll", EntryPoint = "GetVCPFeatureAndVCPFeatureReply")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(
        IntPtr monitorHandle, byte vcpCode, out int vcpCodeType,
        out uint currentValue, out uint maximumValue);

    [DllImport("dxva2.dll", EntryPoint = "GetMonitorCapabilities")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorCapabilities(
        IntPtr monitorHandle, out uint monitorCapabilities, out uint supportedColorTemperatures);

    [DllImport("dxva2.dll", EntryPoint = "GetMonitorBrightness")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorBrightness(
        IntPtr monitorHandle, out uint minimumBrightness, out uint currentBrightness, out uint maximumBrightness);

    [DllImport("dxva2.dll", EntryPoint = "SetMonitorBrightness")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMonitorBrightness(IntPtr monitorHandle, uint newBrightness);

    [DllImport("dxva2.dll", EntryPoint = "SetVCPFeature")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetVCPFeature(IntPtr monitorHandle, byte vcpCode, uint newValue);
}
