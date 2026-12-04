using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NModbus;

namespace PlcInspector.Core.Modbus;

public enum ModbusRegisterArea
{
    HoldingRegistersFc03,
    InputRegistersFc04
}

public sealed record RegisterInspectionRow(
    ushort Offset,
    string ModiconAddress,
    ushort RawUInt16,
    short SignedInt16,
    string Hex,
    string Binary16,
    string FloatAbcd,
    string FloatCdab,
    string FloatBadc,
    string FloatDcba,
    string Int32Abcd,
    string Int32Cdab);

public sealed record ModbusPollResult(
    IReadOnlyList<RegisterInspectionRow> Rows,
    long RoundTripMs,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Live Modbus TCP reader and simultaneous 4-endian (<c>ABCD</c>/<c>CDAB</c>/<c>BADC</c>/<c>DCBA</c>)
/// commissioning decoder. Designed to eliminate endianness guesswork during PLC/SCADA integration.
/// </summary>
public static class ModbusLiveInspector
{
    public static async Task<ModbusPollResult> PollAsync(
        string host,
        int port,
        byte slaveId,
        ModbusRegisterArea area,
        ushort startAddress,
        ushort count,
        int timeoutMs = 2500,
        CancellationToken cancellationToken = default)
    {
        if (count == 0 || count > 125)
            throw new ArgumentOutOfRangeException(nameof(count), "Modbus TCP read count must be between 1 and 125.");

        var sw = Stopwatch.StartNew();
        using var tcp = new TcpClient();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);

        await tcp.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
        tcp.ReceiveTimeout = timeoutMs;
        tcp.SendTimeout = timeoutMs;

        var factory = new ModbusFactory();
        using var master = factory.CreateMaster(tcp);
        master.Transport.ReadTimeout = timeoutMs;
        master.Transport.WriteTimeout = timeoutMs;

        ushort[] raw = area == ModbusRegisterArea.HoldingRegistersFc03
            ? await master.ReadHoldingRegistersAsync(slaveId, startAddress, count).ConfigureAwait(false)
            : await master.ReadInputRegistersAsync(slaveId, startAddress, count).ConfigureAwait(false);

        sw.Stop();
        var rows = DecodeRegisters(startAddress, raw, area);
        return new ModbusPollResult(rows, sw.ElapsedMilliseconds, DateTimeOffset.UtcNow);
    }

    public static IReadOnlyList<RegisterInspectionRow> DecodeRegisters(
        ushort startAddress,
        IReadOnlyList<ushort> raw,
        ModbusRegisterArea area = ModbusRegisterArea.HoldingRegistersFc03)
    {
        var result = new List<RegisterInspectionRow>(raw.Count);
        int baseModicon = area == ModbusRegisterArea.HoldingRegistersFc03 ? 40001 : 30001;

        for (int i = 0; i < raw.Count; i++)
        {
            ushort offset = (ushort)(startAddress + i);
            ushort val = raw[i];
            short signed = unchecked((short)val);
            string hex = $"0x{val:X4}";
            string bin = EndianCodec.FormatBinary16(val);
            string modicon = $"{baseModicon + offset}";

            string fAbcd = "—", fCdab = "—", fBadc = "—", fDcba = "—", iAbcd = "—", iCdab = "—";
            if (i + 1 < raw.Count)
            {
                ushort next = raw[i + 1];
                fAbcd = FormatFloat(EndianCodec.DecodeFloat32(val, next, EndianOrder.Abcd));
                fCdab = FormatFloat(EndianCodec.DecodeFloat32(val, next, EndianOrder.Cdab));
                fBadc = FormatFloat(EndianCodec.DecodeFloat32(val, next, EndianOrder.Badc));
                fDcba = FormatFloat(EndianCodec.DecodeFloat32(val, next, EndianOrder.Dcba));
                iAbcd = EndianCodec.DecodeInt32(val, next, EndianOrder.Abcd).ToString(CultureInfo.InvariantCulture);
                iCdab = EndianCodec.DecodeInt32(val, next, EndianOrder.Cdab).ToString(CultureInfo.InvariantCulture);
            }

            result.Add(new RegisterInspectionRow(
                Offset: offset,
                ModiconAddress: modicon,
                RawUInt16: val,
                SignedInt16: signed,
                Hex: hex,
                Binary16: bin,
                FloatAbcd: fAbcd,
                FloatCdab: fCdab,
                FloatBadc: fBadc,
                FloatDcba: fDcba,
                Int32Abcd: iAbcd,
                Int32Cdab: iCdab));
        }

        return result;
    }

    private static string FormatFloat(float v)
    {
        if (float.IsNaN(v)) return "NaN";
        if (float.IsInfinity(v)) return v > 0 ? "+Inf" : "-Inf";
        float abs = MathF.Abs(v);
        if (abs > 0f && (abs < 0.001f || abs >= 1_000_000f))
            return v.ToString("E2", CultureInfo.InvariantCulture);
        return v.ToString("F2", CultureInfo.InvariantCulture);
    }
}
