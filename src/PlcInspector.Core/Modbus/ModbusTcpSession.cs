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

/// <summary>
/// Persistent Modbus TCP client session with explicit <see cref="ConnectAsync"/> / <see cref="Disconnect"/>
/// lifecycle, thread-safe serialized transactions, full <c>FC01</c>–<c>FC16</c> support, and exact
/// per-transaction wire-level MBAP TX/RX hex frame capture.
/// </summary>
public sealed class ModbusTcpSession : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TcpClient? _tcp;
    private CapturingTcpStreamResource? _tap;
    private IModbusMaster? _master;

    public bool IsConnected => _tcp is { Connected: true } && _master is not null;
    public string? Host { get; private set; }
    public int Port { get; private set; }
    public string Endpoint => IsConnected ? $"{Host}:{Port}" : "Disconnected";

    public async Task ConnectAsync(string host, int port, int timeoutMs = 2500, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DisconnectInternal();

            var tcp = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeoutMs);

            try
            {
                await tcp.ConnectAsync(host.Trim(), port, timeoutCts.Token).ConfigureAwait(false);
                tcp.ReceiveTimeout = timeoutMs;
                tcp.SendTimeout = timeoutMs;
                tcp.NoDelay = true;

                var tap = new CapturingTcpStreamResource(tcp, timeoutMs);
                var factory = new ModbusFactory();
                var transport = factory.CreateIpTransport(tap);
                transport.ReadTimeout = timeoutMs;
                transport.WriteTimeout = timeoutMs;

                _tcp = tcp;
                _tap = tap;
                _master = new ModbusIpMaster(transport);
                Host = host.Trim();
                Port = port;
            }
            catch
            {
                tcp.Dispose();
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

    public async Task<ModbusPollResult> PollAsync(
        byte slaveId,
        ModbusReadFunction function,
        ushort startAddress,
        ushort count,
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

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            _tap!.ResetBuffers();
            var sw = Stopwatch.StartNew();

            try
            {
                IReadOnlyList<RegisterInspectionRow> rows;
                if (function is ModbusReadFunction.ReadCoilsFc01 or ModbusReadFunction.ReadDiscreteInputsFc02)
                {
                    bool[] bits = function == ModbusReadFunction.ReadCoilsFc01
                        ? await _master!.ReadCoilsAsync(slaveId, startAddress, count).ConfigureAwait(false)
                        : await _master!.ReadInputsAsync(slaveId, startAddress, count).ConfigureAwait(false);
                    rows = ModbusLiveInspector.DecodeBits(startAddress, bits, function);
                }
                else
                {
                    ushort[] raw = function == ModbusReadFunction.ReadHoldingRegistersFc03
                        ? await _master!.ReadHoldingRegistersAsync(slaveId, startAddress, count).ConfigureAwait(false)
                        : await _master!.ReadInputRegistersAsync(slaveId, startAddress, count).ConfigureAwait(false);
                    rows = ModbusLiveInspector.DecodeRegisters(startAddress, raw, function);
                }

                sw.Stop();
                var now = DateTimeOffset.UtcNow;
                var frame = new ModbusFrameCapture(now, opName, _tap.GetTxHex(), _tap.GetRxHex(), sw.ElapsedMilliseconds, true, $"OK ({rows.Count} pts)");
                return new ModbusPollResult(rows, sw.ElapsedMilliseconds, now, frame);
            }
            catch (Exception ex)
            {
                sw.Stop();
                var frame = new ModbusFrameCapture(DateTimeOffset.UtcNow, opName, _tap.GetTxHex(), _tap.GetRxHex(), sw.ElapsedMilliseconds, false, ex.Message);
                if (ex is not SlaveException)
                    DisconnectInternal();
                throw new ModbusOperationException(ex.Message, frame, ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<ModbusWriteResult> WriteSingleCoilAsync(byte slaveId, ushort address, bool value, CancellationToken ct = default) =>
        ExecuteWriteAsync($"FC05 Write Coil @{address} = {(value ? "ON (1)" : "OFF (0)")}",
            m => m.WriteSingleCoilAsync(slaveId, address, value), ct);

    public Task<ModbusWriteResult> WriteSingleRegisterAsync(byte slaveId, ushort address, ushort value, CancellationToken ct = default) =>
        ExecuteWriteAsync($"FC06 Write Reg @{address} = {value} (0x{value:X4})",
            m => m.WriteSingleRegisterAsync(slaveId, address, value), ct);

    public Task<ModbusWriteResult> WriteMultipleCoilsAsync(byte slaveId, ushort startAddress, bool[] values, CancellationToken ct = default)
    {
        if (values is null || values.Length == 0 || values.Length > 1968)
            throw new ArgumentOutOfRangeException(nameof(values), "FC15 coil count must be between 1 and 1968.");
        return ExecuteWriteAsync($"FC15 Write {values.Length} Coils @{startAddress}",
            m => m.WriteMultipleCoilsAsync(slaveId, startAddress, values), ct);
    }

    public Task<ModbusWriteResult> WriteMultipleRegistersAsync(byte slaveId, ushort startAddress, ushort[] values, CancellationToken ct = default)
    {
        if (values is null || values.Length == 0 || values.Length > 123)
            throw new ArgumentOutOfRangeException(nameof(values), "FC16 register count must be between 1 and 123.");
        return ExecuteWriteAsync($"FC16 Write {values.Length} Regs @{startAddress} [{string.Join(", ", values.Take(4))}{(values.Length > 4 ? "..." : "")}]",
            m => m.WriteMultipleRegistersAsync(slaveId, startAddress, values), ct);
    }

    public Task<ModbusWriteResult> WriteFloat32Async(byte slaveId, ushort startAddress, float value, EndianOrder order, CancellationToken ct = default)
    {
        var (r0, r1) = EndianCodec.EncodeFloat32(value, order);
        return ExecuteWriteAsync($"FC16 Write Float32 ({order}) @{startAddress} = {value.ToString("F3", CultureInfo.InvariantCulture)} [0x{r0:X4}, 0x{r1:X4}]",
            m => m.WriteMultipleRegistersAsync(slaveId, startAddress, [r0, r1]), ct);
    }

    public Task<ModbusWriteResult> WriteInt32Async(byte slaveId, ushort startAddress, int value, EndianOrder order, CancellationToken ct = default)
    {
        var (r0, r1) = EndianCodec.EncodeInt32(value, order);
        return ExecuteWriteAsync($"FC16 Write Int32 ({order}) @{startAddress} = {value} [0x{r0:X4}, 0x{r1:X4}]",
            m => m.WriteMultipleRegistersAsync(slaveId, startAddress, [r0, r1]), ct);
    }

    private async Task<ModbusWriteResult> ExecuteWriteAsync(string opName, Func<IModbusMaster, Task> action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureConnected();
            _tap!.ResetBuffers();
            var sw = Stopwatch.StartNew();

            try
            {
                await action(_master!).ConfigureAwait(false);
                sw.Stop();
                var now = DateTimeOffset.UtcNow;
                var frame = new ModbusFrameCapture(now, opName, _tap.GetTxHex(), _tap.GetRxHex(), sw.ElapsedMilliseconds, true, "Write OK");
                return new ModbusWriteResult(opName, sw.ElapsedMilliseconds, now, frame);
            }
            catch (Exception ex)
            {
                sw.Stop();
                var frame = new ModbusFrameCapture(DateTimeOffset.UtcNow, opName, _tap.GetTxHex(), _tap.GetRxHex(), sw.ElapsedMilliseconds, false, ex.Message);
                if (ex is not SlaveException)
                    DisconnectInternal();
                throw new ModbusOperationException(ex.Message, frame, ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void EnsureConnected()
    {
        if (!IsConnected)
            throw new InvalidOperationException("Not connected to any Modbus TCP server. Click Connect first.");
    }

    private void DisconnectInternal()
    {
        try { _master?.Dispose(); } catch { }
        try { _tap?.Dispose(); } catch { }
        try { _tcp?.Close(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        _master = null;
        _tap = null;
        _tcp = null;
        Host = null;
        Port = 0;
    }

    public void Dispose()
    {
        DisconnectInternal();
        _gate.Dispose();
    }

    private sealed class CapturingTcpStreamResource(TcpClient tcp, int timeoutMs) : IStreamResource
    {
        private readonly List<byte> _tx = [];
        private readonly List<byte> _rx = [];

        public int InfiniteTimeout => Timeout.Infinite;
        public int ReadTimeout { get; set; } = timeoutMs;
        public int WriteTimeout { get; set; } = timeoutMs;

        public void ResetBuffers()
        {
            _tx.Clear();
            _rx.Clear();
        }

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
