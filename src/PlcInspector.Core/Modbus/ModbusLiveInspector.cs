using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace PlcInspector.Core.Modbus;

public enum ModbusReadFunction
{
    ReadCoilsFc01,
    ReadDiscreteInputsFc02,
    ReadHoldingRegistersFc03,
    ReadInputRegistersFc04
}

public enum ModbusWriteFunction
{
    WriteSingleCoilFc05,
    WriteSingleRegisterFc06,
    WriteMultipleCoilsFc15,
    WriteMultipleRegistersFc16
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
    string Int32Cdab,
    bool IsBitPoint = false);

public sealed record ModbusFrameCapture(
    DateTimeOffset TimestampUtc,
    string Operation,
    string TxHex,
    string RxHex,
    long RoundTripMs,
    bool IsSuccess,
    string Summary)
{
    public string TimestampLocal => TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
}

public sealed record ModbusPollResult(
    IReadOnlyList<RegisterInspectionRow> Rows,
    long RoundTripMs,
    DateTimeOffset TimestampUtc,
    ModbusFrameCapture Frame);

public sealed record ModbusWriteResult(
    string Operation,
    long RoundTripMs,
    DateTimeOffset TimestampUtc,
    ModbusFrameCapture Frame);

/// <summary>
/// Stateless one-shot Modbus TCP helper methods (<c>FC01</c>–<c>FC16</c>) delegating to
/// <see cref="ModbusTcpSession"/>, plus pure register/bit multi-endian row decoders.
/// </summary>
public static class ModbusLiveInspector
{
    public static async Task<ModbusPollResult> PollAsync(
        string host,
        int port,
        byte slaveId,
        ModbusReadFunction function,
        ushort startAddress,
        ushort count,
        int timeoutMs = 2500,
        CancellationToken cancellationToken = default)
    {
        using var session = new ModbusTcpSession();
        await session.ConnectAsync(host, port, timeoutMs, cancellationToken).ConfigureAwait(false);
        return await session.PollAsync(slaveId, function, startAddress, count, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ModbusWriteResult> WriteSingleCoilAsync(
        string host, int port, byte slaveId, ushort address, bool value,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        using var session = new ModbusTcpSession();
        await session.ConnectAsync(host, port, timeoutMs, cancellationToken).ConfigureAwait(false);
        return await session.WriteSingleCoilAsync(slaveId, address, value, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ModbusWriteResult> WriteSingleRegisterAsync(
        string host, int port, byte slaveId, ushort address, ushort value,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        using var session = new ModbusTcpSession();
        await session.ConnectAsync(host, port, timeoutMs, cancellationToken).ConfigureAwait(false);
        return await session.WriteSingleRegisterAsync(slaveId, address, value, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ModbusWriteResult> WriteMultipleCoilsAsync(
        string host, int port, byte slaveId, ushort startAddress, bool[] values,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        using var session = new ModbusTcpSession();
        await session.ConnectAsync(host, port, timeoutMs, cancellationToken).ConfigureAwait(false);
        return await session.WriteMultipleCoilsAsync(slaveId, startAddress, values, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ModbusWriteResult> WriteMultipleRegistersAsync(
        string host, int port, byte slaveId, ushort startAddress, ushort[] values,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        using var session = new ModbusTcpSession();
        await session.ConnectAsync(host, port, timeoutMs, cancellationToken).ConfigureAwait(false);
        return await session.WriteMultipleRegistersAsync(slaveId, startAddress, values, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ModbusWriteResult> WriteFloat32Async(
        string host, int port, byte slaveId, ushort startAddress, float value, EndianOrder order,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        using var session = new ModbusTcpSession();
        await session.ConnectAsync(host, port, timeoutMs, cancellationToken).ConfigureAwait(false);
        return await session.WriteFloat32Async(slaveId, startAddress, value, order, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ModbusWriteResult> WriteInt32Async(
        string host, int port, byte slaveId, ushort startAddress, int value, EndianOrder order,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        using var session = new ModbusTcpSession();
        await session.ConnectAsync(host, port, timeoutMs, cancellationToken).ConfigureAwait(false);
        return await session.WriteInt32Async(slaveId, startAddress, value, order, cancellationToken).ConfigureAwait(false);
    }

    public static IReadOnlyList<RegisterInspectionRow> DecodeBits(
        ushort startAddress,
        IReadOnlyList<bool> bits,
        ModbusReadFunction function = ModbusReadFunction.ReadCoilsFc01)
    {
        var result = new List<RegisterInspectionRow>(bits.Count);
        int baseModicon = function == ModbusReadFunction.ReadCoilsFc01 ? 1 : 10001;

        for (int i = 0; i < bits.Count; i++)
        {
            ushort offset = (ushort)(startAddress + i);
            bool bit = bits[i];
            ushort num = bit ? (ushort)1 : (ushort)0;
            string modicon = (baseModicon + offset).ToString("D5", CultureInfo.InvariantCulture);

            result.Add(new RegisterInspectionRow(
                Offset: offset,
                ModiconAddress: modicon,
                RawUInt16: num,
                SignedInt16: (short)num,
                Hex: bit ? "ON (0xFF00)" : "OFF (0x0000)",
                Binary16: bit ? "1  [TRUE]" : "0  [FALSE]",
                FloatAbcd: "—",
                FloatCdab: "—",
                FloatBadc: "—",
                FloatDcba: "—",
                Int32Abcd: "—",
                Int32Cdab: "—",
                IsBitPoint: true));
        }

        return result;
    }

    public static IReadOnlyList<RegisterInspectionRow> DecodeRegisters(
        ushort startAddress,
        IReadOnlyList<ushort> raw,
        ModbusReadFunction function = ModbusReadFunction.ReadHoldingRegistersFc03)
    {
        var result = new List<RegisterInspectionRow>(raw.Count);
        int baseModicon = function == ModbusReadFunction.ReadHoldingRegistersFc03 ? 40001 : 30001;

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
                Int32Cdab: iCdab,
                IsBitPoint: false));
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

public sealed class ModbusOperationException(string message, ModbusFrameCapture frame, Exception inner)
    : Exception(message, inner)
{
    public ModbusFrameCapture Frame { get; } = frame;
}
