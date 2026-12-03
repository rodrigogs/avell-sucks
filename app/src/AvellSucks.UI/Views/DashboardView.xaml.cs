using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AvellSucks.UI.Controls;
using AvellSucks.UI.Hardware;
using AvellSucks.UI.Localization;
using AvellSucks.UI.Services;

namespace AvellSucks.UI.Views;

public partial class DashboardView : UserControl
{
    private readonly SensorPump _pump;
    private readonly OnScreenGate _gate;
    private bool _gateHooked;
    private Telemetry? _lastTelemetry; // latest sample, applied on return to screen
    private readonly IFanService _fan = HardwareServices.CreateFanService();
    private readonly NetworkMeter _net = new();
    private readonly DiskMeter _disk = new();

    // Disk sampling is slow I/O (off-thread) and storage barely moves, so it runs
    // every Nth pump tick rather than every second. Guarded so overlapping
    // samples never pile up if a disk is briefly slow.
    private const int DiskEveryTicks = 10; // ~10 s at 1 Hz
    private const int CoolEveryTicks = 3;  // re-read fan profile ~3 s (reflects external changes)
    private int _tick;
    private bool _coolBusy;
    private string? _lastCooling;
    private bool _diskBusy;

    // Per-drive identity color, assigned by enumeration order so each drive keeps
    // a stable hue. Color is identity only — bar severity still carries fill.
    private static readonly Color[] DriveColors =
    {
        Brand.Cyan, Brand.Violet, Brand.Magenta, Brand.Ok, Brand.Warn,
    };
    private readonly Dictionary<string, DiskUsageRow> _diskRows = new();

    // The pump is owned and disposed by MainWindow and shared with the Fan view;
    // this view only subscribes/unsubscribes around its own visibility.
    public DashboardView(SensorPump pump, OnScreenGate gate)
    {
        _pump = pump;
        _gate = gate;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _pump.Tick += OnTelemetry;
        if (!_gateHooked) { _gate.Changed += OnScreenChanged; _gateHooked = true; }

        // Re-read the active fan profile on EVERY visit: the Fan tab may have
        // changed the mode (or the OEM app / Fn key did) while this view was off
        // screen. Reading here keeps the dashboard's cooling tile in sync when the
        // user switches back. (EC read is cheap; done once per activation, not per
        // telemetry tick.)
        try { var m = await _fan.GetModeAsync() ?? "auto"; _lastCooling = m; ShowCooling(m); }
        catch { ShowCooling(null); }

        // Idempotent: opens the ring-0 monitor on first call, no-ops afterwards.
        // The open runs OFF-thread, so SensorsAvailable is still false right here on
        // first load — checking it now always (wrongly) fired the notice, which then
        // never got hidden once the monitor opened a beat later and telemetry began
        // flowing. The notice is instead evaluated per tick (see UpdateSensorNotice),
        // which only runs after the open attempt has resolved.
        _pump.Start();

        // First disk snapshot right away (off-thread); refreshed on a slow cadence.
        await SampleDiskAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        // Stop receiving ticks while off-screen; the window owns disposal.
        _pump.Tick -= OnTelemetry;
        if (_gateHooked) { _gate.Changed -= OnScreenChanged; _gateHooked = false; }
    }

    // Window left / returned to the screen while this tab is current.
    private void OnScreenChanged(bool on)
    {
        CpuGauge.SetOnScreen(on);
        GpuGauge.SetOnScreen(on);
        if (!on) return;

        // Back on screen: show current values before the next frame. The network
        // meter is re-primed so the next tick restarts the count and the one after
        // shows a fresh 1 s rate, never the average over the whole hidden period
        // (the last rate stays shown until then).
        _net.Reset();
        UpdateSensorNotice(_pump.SensorsAvailable);
        if (_lastTelemetry is not null) ApplyTelemetry(_lastTelemetry);
        CpuTrend.InvalidateVisual();
        GpuTrend.InvalidateVisual();
        // Fan mode may have changed (Fn key / OEM app) and disks moved while hidden.
        _ = RefreshCoolingAsync();
        _ = SampleDiskAsync();
    }

    private async void OnTelemetry(Telemetry? t)
    {
        // Nobody can see the window (tray, minimized, locked, RDP disconnected):
        // keep the 60 s trend history exactly as it would be, skip everything that
        // only paints. OnScreenChanged(true) catches the view up in one go.
        if (!_gate.IsOnScreen)
        {
            if (t is not null)
            {
                _lastTelemetry = t;
                CpuTrend.PushSample(t.CpuLoadTotal, t.CpuTempC, invalidate: false);
                GpuTrend.PushSample(t.GpuLoad, t.GpuTempC, invalidate: false);
            }
            return;
        }

        // Reflect real sensor availability every tick (the monitor opens async, so
        // this can only be judged once ticks are flowing). Shown only when the
        // backend genuinely failed to open — a transient null sample with the
        // monitor still open does NOT flip it on.
        UpdateSensorNotice(_pump.SensorsAvailable);

        // Network throughput is independent of the sensor library.
        _net.Sample();
        NetDown.Text = NetworkMeter.FormatBitsPerSec(_net.DownBytesPerSec);
        NetUp.Text = NetworkMeter.FormatBitsPerSec(_net.UpBytesPerSec);

        // Disk: slow off-thread sample every Nth tick (storage moves slowly).
        if (++_tick % DiskEveryTicks == 0) await SampleDiskAsync();

        // Cooling profile: re-read a few seconds apart so a fan change made on the
        // Fan tab, the OEM app, or the Fn key shows up live here too.
        if (_tick % CoolEveryTicks == 0) await RefreshCoolingAsync();

        if (t is null) return;
        _lastTelemetry = t;

        // ---- 60 s trend: feed the same 1 Hz sample to the per-processor charts ----
        CpuTrend.PushSample(t.CpuLoadTotal, t.CpuTempC);
        GpuTrend.PushSample(t.GpuLoad, t.GpuTempC);

        ApplyTelemetry(t);
    }

    // Everything the dashboard paints from one telemetry sample (no trend push, so
    // re-applying the cached sample on return to screen never duplicates history).
    private void ApplyTelemetry(Telemetry t)
    {
        // ---- CPU tile ----
        CpuName.Text = t.CpuName ?? "—";
        CpuGauge.Load = t.CpuLoadTotal ?? 0;
        CpuGauge.TempC = t.CpuTempC; // null → gauge shows load-only center + "temp n/a"
        CpuClock.Text = Mhz(t.CpuClockMhz);

        // ---- GPU tile ----
        GpuGauge.Load = t.GpuLoad ?? 0;
        GpuGauge.TempC = t.GpuTempC;
        GpuName.Text = t.GpuName ?? "—";
        IGpuGauge.Load = t.IGpuLoad ?? 0;
        GpuClock.Text = Mhz(t.GpuClockMhz);
        GpuPower.Text = Watts(t.GpuPowerW);
        GpuHotSpot.Text = t.GpuHotSpotC is double hs ? $"{hs:0}°" : "—";

        // ---- Memory: RAM / Committed / VRAM ----
        SetCapacity(RamBar, RamPct, RamText, t.RamLoad, t.RamUsedGb, t.RamTotalGb, "GB");
        SetCapacity(SwapBar, SwapPct, SwapText, t.SwapLoad, t.SwapUsedGb, t.SwapTotalGb, "GB");
        // Self-teaching tick on the Committed bar: mark where physical RAM ends, so
        // fill left of the tick = RAM-backed and right = leaning on the pagefile.
        SwapBar.TickAt = (t.RamTotalGb is double rt && t.SwapTotalGb is double st && st > 0)
            ? Math.Clamp(rt / st, 0, 1) : double.NaN;

        if (t.GpuVramUsedMb is double vu && t.GpuVramTotalMb is double vt && vt > 0)
        {
            VramBar.Fraction = Math.Clamp(vu / vt, 0, 1);
            VramPct.Text = $"{vu / vt * 100:0}%";
            // Show MB below 1 GB so light idle use (e.g. 113 MB) doesn't read as "0.0 GB".
            VramText.Text = vu < 1024
                ? $"{vu:0} MB / {vt / 1024.0:0.0} GB"
                : $"{vu / 1024.0:0.0} / {vt / 1024.0:0.0} GB";
        }
        else { VramPct.Text = "—"; VramText.Text = Loc.T("Dash.Na"); }
    }

    private static void SetCapacity(Controls.CapacityBar bar, TextBlock pct, TextBlock text,
        double? loadPct, double? usedGb, double? totalGb, string unit)
    {
        if (loadPct is double p)
        {
            bar.Fraction = Math.Clamp(p / 100.0, 0, 1);
            pct.Text = $"{p:0}%";
        }
        else { pct.Text = "—"; }

        text.Text = usedGb is double u && totalGb is double tot
            ? $"{u:0.0} / {tot:0.0} {unit}"
            : Loc.T("Dash.Na");
    }

    private static string Mhz(double? v) => v is double d && d > 0 ? $"{d:0} MHz" : "—";
    private static string Watts(double? v) => v is double d && d > 0 ? $"{d:0.0} W" : "—";

    // The active cooling profile as a status instrument: label + one-line meaning
    // + an accent that tracks intensity (cyan = balanced, magenta = max cooling,
    // violet = user/fixed). No pill — the tinted glyph carries the color.
    private void ShowCooling(string? mode)
    {
        var m = mode?.Trim().ToLowerInvariant();
        (string label, string hint, Color accent) = m switch
        {
            "auto"   => (Loc.T("Common.Auto"), Loc.T("Cool.Auto.Hint"), Brand.Cyan),
            "boost"  => (Loc.T("Common.Boost"), Loc.T("Cool.Boost.Hint"), Brand.Magenta),
            "custom" => (Loc.T("Common.Custom"), Loc.T("Cool.Custom.Hint"), Brand.Violet),
            not null when m.StartsWith("l") && m.Length <= 3
                     => (m.ToUpperInvariant(), Loc.T("Cool.Fixed.Hint"), Brand.Violet),
            null     => ("—", Loc.T("Cool.None.Hint"), Brand.Ink3),
            _        => (mode!, Loc.T("Cool.Other.Hint"), Brand.Cyan),
        };

        FanMode.Text = label;
        CoolHint.Text = hint;

        var accentBrush = Brand.Frozen(accent);
        FanMode.Foreground = accentBrush;
        CoolIcon.Foreground = accentBrush;
        CoolIconBg.Background = Brand.Frozen(Color.FromArgb(0x26, accent.R, accent.G, accent.B));
    }

    // Re-read the active fan profile and refresh the cooling tile. Overlap-guarded
    // (the EC read is async); failures leave the last-known label untouched.
    private async System.Threading.Tasks.Task RefreshCoolingAsync()
    {
        if (_coolBusy) return;
        _coolBusy = true;
        try
        {
            var mode = await _fan.GetModeAsync();
            if (mode is not null && !string.Equals(mode, _lastCooling, System.StringComparison.OrdinalIgnoreCase))
            {
                _lastCooling = mode;
                App.Trace($"Dashboard cooling refreshed → {mode}");
                ShowCooling(mode);
            }
        }
        catch { /* transient EC read error — keep prior label */ }
        finally { _coolBusy = false; }
    }

    // Off-thread disk sample → UI update. Overlap-guarded so a slow disk can't
    // queue up samples; failures leave the last-known rows untouched.
    private async System.Threading.Tasks.Task SampleDiskAsync()
    {
        if (_diskBusy) return;
        _diskBusy = true;
        try
        {
            var drives = await _disk.SampleAsync();
            UpdateDisk(drives);
        }
        catch { /* transient disk error — keep prior rows */ }
        finally { _diskBusy = false; }
    }

    private void UpdateDisk(IReadOnlyList<DriveUsage> drives)
    {
        if (drives.Count == 0)
        {
            DiskFree.Text = Loc.T("Dash.Na");
            return;
        }

        // Header headline: total free across all fixed drives (the "available" ask).
        long totalFree = 0;
        foreach (var d in drives) totalFree += d.FreeBytes;
        DiskFree.Text = string.Format(Loc.T("Dash.Free"), DiskUsageRow.FormatBytes(totalFree));

        // Build/refresh one row per drive, keyed by name so rows are reused (no
        // flicker) and a drive that vanishes (USB unplug) is dropped.
        var seen = new HashSet<string>();
        for (int i = 0; i < drives.Count; i++)
        {
            var d = drives[i];
            seen.Add(d.Name);
            if (!_diskRows.TryGetValue(d.Name, out var row))
            {
                var color = DriveColors[i % DriveColors.Length];
                row = new DiskUsageRow(d.Name, color);
                _diskRows[d.Name] = row;
                DiskRows.Children.Add(row);
            }
            row.Update(d);
        }

        // Remove rows for drives no longer present.
        if (_diskRows.Count > seen.Count)
        {
            var gone = new List<string>();
            foreach (var kv in _diskRows) if (!seen.Contains(kv.Key)) gone.Add(kv.Key);
            foreach (var name in gone)
            {
                DiskRows.Children.Remove(_diskRows[name]);
                _diskRows.Remove(name);
            }
        }
    }

    // Show the "sensors unavailable" notice only when the ring-0 monitor genuinely
    // failed to open (not elevated / driver blocked). Idempotent per tick.
    private void UpdateSensorNotice(bool sensorsAvailable)
    {
        if (!sensorsAvailable)
        {
            SensorNotice.Text = Loc.T("Dash.SensorNotice");
            SensorNotice.Visibility = Visibility.Visible;
        }
        else if (SensorNotice.Visibility != Visibility.Collapsed)
        {
            SensorNotice.Visibility = Visibility.Collapsed;
        }
    }
}
