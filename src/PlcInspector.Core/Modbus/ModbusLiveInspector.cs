using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NModbus;
using NModbus.Device;
using NModbus.IO;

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
/// Full Modbus TCP commissioning client supporting all standard read/write function codes
/// (<c>FC01</c>, <c>FC02</c>, <c>FC03</c>, <c>FC04</c>, <c>FC05</c>, <c>FC06</c>, <c>FC15</c>, <c>FC16</c>),
/// simultaneous 4-endian (<c>ABCD</c>/<c>CDAB</c>/<c>BADC</c>/<c>DCBA</c>) decoding/encoding,
/// and exact wire-level MBAP TX/RX hex frame capture.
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
        int maxCount = function is ModbusReadFunction.ReadCoilsFc01 or ModbusReadFunction.ReadDiscreteInputsFc02 ? 2000 : 125;
        if (count == 0 || count > maxCount)
            throw new ArgumentOutOfRangeException(nameof(count), $"Modbus TCP count for {function} must be between 1 and {maxCount}.");

        string opName = function switch
        {
            ModbusReadFunction.ReadCoilsFc01 => $"FC01 Read Coils @{startAddress} [{count}]",
            ModbusReadFunction.ReadDiscreteInputsFc02 => $"FC02 Read Discrete @{startAddress} [{count}]",
            ModbusReadFunction.ReadHoldingRegistersFc03 => $"FC03 Read Holding @{startAddress} [{count}]",
            ModbusReadFunction.ReadInputRegistersFc04 => $"FC04 Read Input @{startAddress} [{count}]",
            _ => "Read"
        };

        var sw = Stopwatch.StartNew();
        using var tcp = new TcpClient();
        using var tap = new CapturingTcpStreamResource(tcp, timeoutMs);

        try
        {
            await ConnectWithTimeoutAsync(tcp, host, port, timeoutMs, cancellationToken).ConfigureAwait(false);
            using var master = CreateCapturingMaster(tap, timeoutMs);

            IReadOnlyList<RegisterInspectionRow> rows;
            if (function is ModbusReadFunction.ReadCoilsFc01 or ModbusReadFunction.ReadDiscreteInputsFc02)
            {
                bool[] bits = function == ModbusReadFunction.ReadCoilsFc01
                    ? await master.ReadCoilsAsync(slaveId, startAddress, count).ConfigureAwait(false)
                    : await master.ReadInputsAsync(slaveId, startAddress, count).ConfigureAwait(false);
                rows = DecodeBits(startAddress, bits, function);
            }
            else
            {
                ushort[] raw = function == ModbusReadFunction.ReadHoldingRegistersFc03
                    ? await master.ReadHoldingRegistersAsync(slaveId, startAddress, count).ConfigureAwait(false)
                    : await master.ReadInputRegistersAsync(slaveId, startAddress, count).ConfigureAwait(false);
                rows = DecodeRegisters(startAddress, raw, function);
            }

            sw.Stop();
            var now = DateTimeOffset.UtcNow;
            var frame = new ModbusFrameCapture(now, opName, tap.GetTxHex(), tap.GetRxHex(), sw.ElapsedMilliseconds, true, $"OK ({rows.Count} pts)");
            return new ModbusPollResult(rows, sw.ElapsedMilliseconds, now, frame);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var frame = new ModbusFrameCapture(DateTimeOffset.UtcNow, opName, tap.GetTxHex(), tap.GetRxHex(), sw.ElapsedMilliseconds, false, ex.Message);
            throw new ModbusOperationException(ex.Message, frame, ex);
        }
    }

    public static async Task<ModbusWriteResult> WriteSingleCoilAsync(
        string host, int port, byte slaveId, ushort address, bool value,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        return await ExecuteWriteAsync(
            host, port, timeoutMs,
            $"FC05 Write Coil @{address} = {(value ? "ON (1)" : "OFF (0)")}",
            master => master.WriteSingleCoilAsync(slaveId, address, value),
            cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ModbusWriteResult> WriteSingleRegisterAsync(
        string host, int port, byte slaveId, ushort address, ushort value,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        return await ExecuteWriteAsync(
            host, port, timeoutMs,
            $"FC06 Write Reg @{address} = {value} (0x{value:X4})",
            master => master.WriteSingleRegisterAsync(slaveId, address, value),
            cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ModbusWriteResult> WriteMultipleCoilsAsync(
        string host, int port, byte slaveId, ushort startAddress, bool[] values,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        if (values is null || values.Length == 0 || values.Length > 1968)
            throw new ArgumentOutOfRangeException(nameof(values), "FC15 coil count must be between 1 and 1968.");

        return await ExecuteWriteAsync(
            host, port, timeoutMs,
            $"FC15 Write {values.Length} Coils @{startAddress}",
            master => master.WriteMultipleCoilsAsync(slaveId, startAddress, values),
            cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ModbusWriteResult> WriteMultipleRegistersAsync(
        string host, int port, byte slaveId, ushort startAddress, ushort[] values,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        if (values is null || values.Length == 0 || values.Length > 123)
            throw new ArgumentOutOfRangeException(nameof(values), "FC16 register count must be between 1 and 123.");

        return await ExecuteWriteAsync(
            host, port, timeoutMs,
            $"FC16 Write {values.Length} Regs @{startAddress} [{string.Join(", ", values.Take(4))}{(values.Length > 4 ? "..." : "")}]",
            master => master.WriteMultipleRegistersAsync(slaveId, startAddress, values),
            cancellationToken).ConfigureAwait(false);
    }

    public static Task<ModbusWriteResult> WriteFloat32Async(
        string host, int port, byte slaveId, ushort startAddress, float value, EndianOrder order,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        var (r0, r1) = EndianCodec.EncodeFloat32(value, order);
        return ExecuteWriteAsync(
            host, port, timeoutMs,
            $"FC16 Write Float32 ({order}) @{startAddress} = {value.ToString("F3", CultureInfo.InvariantCulture)} [0x{r0:X4}, 0x{r1:X4}]",
            master => master.WriteMultipleRegistersAsync(slaveId, startAddress, [r0, r1]),
            cancellationToken);
    }

    public static Task<ModbusWriteResult> WriteInt32Async(
        string host, int port, byte slaveId, ushort startAddress, int value, EndianOrder order,
        int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        var (r0, r1) = EndianCodec.EncodeInt32(value, order);
        return ExecuteWriteAsync(
            host, port, timeoutMs,
            $"FC16 Write Int32 ({order}) @{startAddress} = {value} [0x{r0:X4}, 0x{r1:X4}]",
            master => master.WriteMultipleRegistersAsync(slaveId, startAddress, [r0, r1]),
            cancellationToken);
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

    private static async Task<ModbusWriteResult> ExecuteWriteAsync(
        string host,
        int port,
        int timeoutMs,
        string opName,
        Func<IModbusMaster, Task> action,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        using var tcp = new TcpClient();
        using var tap = new CapturingTcpStreamResource(tcp, timeoutMs);

        try
        {
            await ConnectWithTimeoutAsync(tcp, host, port, timeoutMs, cancellationToken).ConfigureAwait(false);
            using var master = CreateCapturingMaster(tap, timeoutMs);
            await action(master).ConfigureAwait(false);

            sw.Stop();
            var now = DateTimeOffset.UtcNow;
            var frame = new ModbusFrameCapture(now, opName, tap.GetTxHex(), tap.GetRxHex(), sw.ElapsedMilliseconds, true, "Write OK");
            return new ModbusWriteResult(opName, sw.ElapsedMilliseconds, now, frame);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var frame = new ModbusFrameCapture(DateTimeOffset.UtcNow, opName, tap.GetTxHex(), tap.GetRxHex(), sw.ElapsedMilliseconds, false, ex.Message);
            throw new ModbusOperationException(ex.Message, frame, ex);
        }
    }

    private static async Task ConnectWithTimeoutAsync(
        TcpClient tcp, string host, int port, int timeoutMs, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);
        await tcp.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
        tcp.ReceiveTimeout = timeoutMs;
        tcp.SendTimeout = timeoutMs;
    }

    private static IModbusMaster CreateCapturingMaster(CapturingTcpStreamResource tap, int timeoutMs)
    {
        var factory = new ModbusFactory();
        var transport = factory.CreateIpTransport(tap);
        transport.ReadTimeout = timeoutMs;
        transport.WriteTimeout = timeoutMs;
        return new ModbusIpMaster(transport);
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

    /// <summary>
    /// Socket-level <see cref="IStreamResource"/> wrapper that taps every transmitted (TX) and received (RX)
    /// Modbus TCP MBAP byte for the live hex frame monitor without altering protocol behavior.
    /// </summary>
    private sealed class CapturingTcpStreamResource(TcpClient tcp, int timeoutMs) : IStreamResource
    {
        private readonly List<byte> _tx = [];
        private readonly List<byte> _rx = [];

        public int InfiniteTimeout => Timeout.Infinite;
        public int ReadTimeout { get; set; } = timeoutMs;
        public int WriteTimeout { get; set; } = timeoutMs;

        public void DiscardInBuffer()
        {
            var stream = tcp.GetStream();
            while (stream.DataAvailable)
                stream.ReadByte();
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            var stream = tcp.GetStream();
            stream.ReadTimeout = ReadTimeout;
            int n = stream.Read(buffer, offset, count);
            for (int i = 0; i < n; i++)
                _rx.Add(buffer[offset + i]);
            return n;
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            var stream = tcp.GetStream();
            stream.WriteTimeout = WriteTimeout;
            for (int i = 0; i < count; i++)
                _tx.Add(buffer[offset + i]);
            stream.Write(buffer, offset, count);
        }

        public string GetTxHex() => FormatHex(_tx);
        public string GetRxHex() => FormatHex(_rx);

        private static string FormatHex(List<byte> bytes)
        {
            if (bytes.Count == 0) return "—";
            var sb = new StringBuilder(bytes.Count * 3);
            for (int i = 0; i < bytes.Count; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public void Dispose() { }
    }
}

public sealed class ModbusOperationException(string message, ModbusFrameCapture frame, Exception inner)
    : Exception(message, inner)
{
    public ModbusFrameCapture Frame { get; } = frame;
}
