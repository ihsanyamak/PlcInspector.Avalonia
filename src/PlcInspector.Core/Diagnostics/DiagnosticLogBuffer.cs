using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using NModbus;

namespace PlcInspector.Core.Diagnostics;

public enum DiagnosticSeverity
{
    Info,
    Ok,
    Warn,
    Error,
    Tx,
    Rx
}

public sealed record DiagnosticEntry(
    DateTimeOffset TimestampUtc,
    DiagnosticSeverity Severity,
    string Source,
    string Message)
{
    public string SeverityTag => Severity switch
    {
        DiagnosticSeverity.Info => "INF",
        DiagnosticSeverity.Ok => "OK ",
        DiagnosticSeverity.Warn => "WRN",
        DiagnosticSeverity.Error => "ERR",
        DiagnosticSeverity.Tx => "TX ",
        DiagnosticSeverity.Rx => "RX ",
        _ => "INF"
    };

    public string FormatLine()
    {
        var ts = TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        return $"[{ts}] [{SeverityTag}] [{Source,-6}] {Message}";
    }
}

/// <summary>
/// Thread-safe bounded ring buffer for structured industrial commissioning logs with
/// severity/source filtering and deterministic plain-text export for copy/paste and <c>.log</c> archiving.
/// </summary>
public sealed class DiagnosticLogBuffer(int maxEntries = 500)
{
    private readonly object _lock = new();
    private readonly List<DiagnosticEntry> _entries = [];

    public int OkCount { get; private set; }
    public int WarnCount { get; private set; }
    public int ErrorCount { get; private set; }
    public int TotalCount { get { lock (_lock) return _entries.Count; } }

    public DiagnosticEntry Append(DiagnosticSeverity severity, string source, string message)
    {
        var entry = new DiagnosticEntry(DateTimeOffset.UtcNow, severity, source.ToUpperInvariant(), message.Trim());
        lock (_lock)
        {
            _entries.Add(entry);
            if (_entries.Count > maxEntries)
                _entries.RemoveAt(0);

            if (severity == DiagnosticSeverity.Ok) OkCount++;
            else if (severity == DiagnosticSeverity.Warn) WarnCount++;
            else if (severity == DiagnosticSeverity.Error) ErrorCount++;
        }
        return entry;
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            OkCount = 0;
            WarnCount = 0;
            ErrorCount = 0;
        }
    }

    public string RenderText(string filter = "ALL")
    {
        List<DiagnosticEntry> snapshot;
        lock (_lock)
        {
            snapshot = filter.ToUpperInvariant() switch
            {
                "ERRORS" => _entries.Where(e => e.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warn).ToList(),
                "TXRX" => _entries.Where(e => e.Severity is DiagnosticSeverity.Tx or DiagnosticSeverity.Rx).ToList(),
                "MODBUS" => _entries.Where(e => e.Source == "MODBUS").ToList(),
                "S7" => _entries.Where(e => e.Source == "S7").ToList(),
                "TIA-DB" => _entries.Where(e => e.Source == "TIA-DB").ToList(),
                _ => [.. _entries]
            };
        }

        if (snapshot.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(snapshot.Count * 96);
        foreach (var e in snapshot)
            sb.AppendLine(e.FormatLine());
        return sb.ToString();
    }
}

/// <summary>
/// Translates raw .NET socket and NModbus exceptions into concise, actionable industrial diagnostics.
/// </summary>
public static class DiagnosticErrorFormatter
{
    public static string FormatModbusError(Exception ex, string host, int port, ushort startAddress)
    {
        var inner = ex.InnerException ?? ex;

        if (inner is SlaveException slaveEx)
        {
            string codeName = slaveEx.SlaveExceptionCode switch
            {
                1 => "Illegal Function (device does not support this FC)",
                2 => startAddress >= 10001
                    ? "Illegal Data Address — Hint: Modbus PDU offsets are 0-based (try Start=0 for Modicon 40001/30001/10001)"
                    : "Illegal Data Address (offset or count exceeds slave register map)",
                3 => "Illegal Data Value (value out of range for target device)",
                4 => "Slave Device Failure (internal error inside PLC/device)",
                5 => "Acknowledge (device accepted request; processing asynchronously)",
                6 => "Slave Device Busy (retry after delay)",
                10 => "Gateway Path Unavailable",
                11 => "Gateway Target Device Failed to Respond",
                _ => $"Exception Code 0x{slaveEx.SlaveExceptionCode:X2}"
            };
            return $"Modbus Slave Exception 0x{slaveEx.SlaveExceptionCode:X2} on {host}:{port} — {codeName}";
        }

        if (inner is SocketException sockEx)
        {
            return sockEx.SocketErrorCode switch
            {
                SocketError.ConnectionRefused =>
                    $"TCP Connection Refused by {host}:{port} — verify target PLC/simulator is listening on port {port} (or click 'Start Simulator').",
                SocketError.TimedOut =>
                    $"TCP Timeout connecting to {host}:{port} — check IP reachability, firewall, or subnet.",
                SocketError.HostNotFound or SocketError.HostUnreachable or SocketError.NetworkUnreachable =>
                    $"Network/Host unreachable ({host}:{port}) — {sockEx.SocketErrorCode}.",
                _ => $"Socket Error ({sockEx.SocketErrorCode}) on {host}:{port}: {sockEx.Message}"
            };
        }

        if (inner is OperationCanceledException or TimeoutException)
            return $"Modbus TCP Timeout on {host}:{port} — no reply within timeout window (check Slave ID / port).";

        return $"Modbus Error on {host}:{port}: {inner.Message}";
    }
}
