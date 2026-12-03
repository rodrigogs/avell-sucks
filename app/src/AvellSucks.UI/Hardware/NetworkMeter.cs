using System;
using System.Linq;
using System.Net.NetworkInformation;

namespace AvellSucks.UI.Hardware;

/// <summary>
/// Measures live network throughput (up/down) the way the OEM dashboard does —
/// as a byte-count delta per second over the active interface. Pure .NET, no
/// driver dependency. Call <see cref="Sample"/> once per second.
/// </summary>
public sealed class NetworkMeter
{
    private long _lastRx;
    private long _lastTx;
    private DateTime _lastAt;
    private bool _primed;

    // Interface list cache. GetAllNetworkInterfaces() enumerates every adapter
    // (and its addresses) through IP Helper — measurable CPU at 1 Hz. The list is
    // rebuilt when Windows reports an address/availability change, every
    // RefreshEvery as a safety net (OperationalStatus is a snapshot), or when a
    // cached adapter throws. Per-adapter byte counters are still read fresh.
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(30);
    private NetworkInterface[] _nics = Array.Empty<NetworkInterface>();
    private string _nicKey = "";
    private DateTime _nicsAt = DateTime.MinValue;
    private volatile bool _dirty = true;

    public NetworkMeter()
    {
        // Static events on pool threads; the meter lives as long as the window.
        NetworkChange.NetworkAddressChanged += (_, _) => _dirty = true;
        NetworkChange.NetworkAvailabilityChanged += (_, _) => _dirty = true;
    }

    public double DownBytesPerSec { get; private set; }
    public double UpBytesPerSec { get; private set; }

    /// <summary>Forget the previous counters; the next two samples yield a fresh rate
    /// (the last computed rate is kept until then).</summary>
    public void Reset() => _primed = false;

    public void Sample()
    {
        long rx = 0, tx = 0;
        try
        {
            var now0 = DateTime.UtcNow;
            if (_dirty || now0 - _nicsAt >= RefreshEvery) RebuildNics(now0);
            if (!TrySum(_nics, out rx, out tx))
            {
                // An adapter vanished under us: rebuild now rather than freeze rates.
                RebuildNics(now0);
                if (!TrySum(_nics, out rx, out tx)) return;
            }
        }
        catch
        {
            return; // leave last values in place on a transient failure
        }

        var now = DateTime.UtcNow;
        if (_primed)
        {
            double secs = Math.Max(0.001, (now - _lastAt).TotalSeconds);
            DownBytesPerSec = Math.Max(0, (rx - _lastRx) / secs);
            UpBytesPerSec = Math.Max(0, (tx - _lastTx) / secs);
        }
        _lastRx = rx;
        _lastTx = tx;
        _lastAt = now;
        _primed = true;
    }

    private void RebuildNics(DateTime now)
    {
        _dirty = false;
        var nics = NetworkInterface.GetAllNetworkInterfaces()
            .Where(ni => ni.OperationalStatus == OperationalStatus.Up
                && ni.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .ToArray();
        var key = string.Join("|", nics.Select(n => n.Id));
        // A different adapter set changes the counter baseline: re-prime so an
        // added/removed adapter can't show up as a spike (the last rate stays shown).
        if (key != _nicKey) _primed = false;
        _nics = nics;
        _nicKey = key;
        _nicsAt = now;
    }

    private static bool TrySum(NetworkInterface[] nics, out long rx, out long tx)
    {
        rx = 0; tx = 0;
        try
        {
            foreach (var ni in nics)
            {
                var s = ni.GetIPv4Statistics();
                rx += s.BytesReceived;
                tx += s.BytesSent;
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>Human-readable rate, e.g. "6.2 Mbps" / "820 Kbps".</summary>
    public static string FormatBitsPerSec(double bytesPerSec)
    {
        double bits = bytesPerSec * 8;
        if (bits >= 1_000_000) return $"{bits / 1_000_000:0.0} Mbps";
        if (bits >= 1_000) return $"{bits / 1_000:0} Kbps";
        return $"{bits:0} bps";
    }
}
