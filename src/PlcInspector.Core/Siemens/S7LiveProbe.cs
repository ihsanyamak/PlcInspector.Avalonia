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
/// Persistent Siemens S7 ISO-on-TCP (port 102) commissioning session with explicit
/// <see cref="ConnectAsync"/> and <see cref="Disconnect"/> controls.
/// </summary>
public sealed class S7LiveSession : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Plc? _plc;

    public bool IsConnected => _plc is { IsConnected: true };
    public string Endpoint => _plc is { IsConnected: true } ? $"{_plc.IP} (R{_plc.Rack}/S{_plc.Slot})" : "Disconnected";

    public async Task ConnectAsync(CpuType cpuType, string ipAddress, short rack, short slot, int timeoutMs = 2500, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DisconnectInternal();
            var plc = new Plc(cpuType, ipAddress.Trim(), rack, slot)
            {
                ReadTimeout = timeoutMs,
                WriteTimeout = timeoutMs
            };

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            try
            {
                await plc.OpenAsync(timeoutCts.Token).ConfigureAwait(false);
                _plc = plc;
            }
            catch
            {
                try { plc.Close(); } catch { }
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Disconnect()
    {
        _gate.Wait();
        try
        {
            DisconnectInternal();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<S7TagProbeResult>> PollTagsAsync(
        IEnumerable<string> addresses, int timeoutMs = 2500, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_plc is null || !_plc.IsConnected)
                throw new InvalidOperationException("Not connected to Siemens S7 PLC. Click Connect S7 first.");

            var list = new List<S7TagProbeResult>();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            foreach (var raw in addresses)
            {
                var addr = raw.Trim();
                if (string.IsNullOrWhiteSpace(addr)) continue;

                var sw = Stopwatch.StartNew();
                try
                {
                    var value = await _plc.ReadAsync(addr, timeoutCts.Token).ConfigureAwait(false);
                    sw.Stop();
                    list.Add(new S7TagProbeResult(
                        Address: addr,
                        DetectedType: value?.GetType().Name ?? "null",
                        Value: S7LiveProbe.FormatS7Value(value),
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

            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void DisconnectInternal()
    {
        if (_plc is not null)
        {
            try { _plc.Close(); } catch { }
            _plc = null;
        }
    }

    public void Dispose()
    {
        DisconnectInternal();
        _gate.Dispose();
    }
}

/// <summary>
/// Live Siemens S7 ISO-on-TCP (port 102) tag prober helpers built on <c>S7netplus</c>.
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
        using var session = new S7LiveSession();
        await session.ConnectAsync(cpuType, ipAddress, rack, slot, timeoutMs, cancellationToken).ConfigureAwait(false);
        return await session.PollTagsAsync(addresses, timeoutMs, cancellationToken).ConfigureAwait(false);
    }

    public static string FormatS7Value(object? val) => val switch
    {
        null => "null",
        uint u => $"{u} (0x{u:X8} | dint: {unchecked((int)u)} | float: {BitConverter.Int32BitsToSingle(unchecked((int)u)).ToString("F2", CultureInfo.InvariantCulture)})",
        ushort w => $"{w} (0x{w:X4} | int16: {unchecked((short)w)})",
        byte b => $"{b} (0x{b:X2})",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => val.ToString() ?? string.Empty
    };
}
