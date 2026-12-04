using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using S7.Net;

namespace PlcInspector.Core.Siemens;

public sealed record S7TagProbeResult(
    string Address,
    string DetectedType,
    string Value,
    string Status,
    long RoundTripMs);

/// <summary>
/// Live Siemens S7 ISO-on-TCP (port 102) tag prober built on <c>S7netplus</c>.
/// Supports S7-300, S7-400, S7-1200, and S7-1500 CPUs with per-tag error isolation.
/// </summary>
public static class S7LiveProbe
{
    public static (short Rack, short Slot) GetDefaultRackSlot(CpuType cpuType) => cpuType switch
    {
        CpuType.S71200 => (0, 1),
        CpuType.S71500 => (0, 1),
        CpuType.S7300 => (0, 2),
        CpuType.S7400 => (0, 2),
        _ => (0, 1)
    };

    public static async Task<IReadOnlyList<S7TagProbeResult>> PollTagsAsync(
        CpuType cpuType,
        string ipAddress,
        short rack,
        short slot,
        IEnumerable<string> addresses,
        int timeoutMs = 2500,
        CancellationToken cancellationToken = default)
    {
        var list = new List<S7TagProbeResult>();
        using var plc = new Plc(cpuType, ipAddress.Trim(), rack, slot)
        {
            ReadTimeout = timeoutMs,
            WriteTimeout = timeoutMs
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);

        await plc.OpenAsync(timeoutCts.Token).ConfigureAwait(false);

        foreach (var raw in addresses)
        {
            var addr = raw.Trim();
            if (string.IsNullOrWhiteSpace(addr)) continue;

            var sw = Stopwatch.StartNew();
            try
            {
                var value = await plc.ReadAsync(addr, timeoutCts.Token).ConfigureAwait(false);
                sw.Stop();
                list.Add(new S7TagProbeResult(
                    Address: addr,
                    DetectedType: value?.GetType().Name ?? "null",
                    Value: FormatS7Value(value),
                    Status: "OK",
                    RoundTripMs: sw.ElapsedMilliseconds));
            }
            catch (Exception ex)
            {
                sw.Stop();
                list.Add(new S7TagProbeResult(
                    Address: addr,
                    DetectedType: "—",
                    Value: "—",
                    Status: ex.Message,
                    RoundTripMs: sw.ElapsedMilliseconds));
            }
        }

        plc.Close();
        return list;
    }

    private static string FormatS7Value(object? val) => val switch
    {
        null => "null",
        uint u => $"{u} (0x{u:X8} | float: {BitConverter.Int32BitsToSingle(unchecked((int)u)).ToString("F2", CultureInfo.InvariantCulture)})",
        ushort w => $"{w} (0x{w:X4} | int16: {unchecked((short)w)})",
        byte b => $"{b} (0x{b:X2})",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => val.ToString() ?? string.Empty
    };
}
