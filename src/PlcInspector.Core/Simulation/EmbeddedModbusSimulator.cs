using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NModbus;
using PlcInspector.Core.Modbus;

namespace PlcInspector.Core.Simulation;

/// <summary>
/// Built-in, real <c>NModbus</c> TCP Slave server bound to <c>127.0.0.1</c> supporting all 4 Modbus
/// memory tables (Coils <c>0x</c>, Discrete Inputs <c>1x</c>, Input Registers <c>3x</c>, Holding Registers <c>4x</c>)
/// so engineers can immediately test FC01–FC16 reads, writes, and 4-endian decoding without hardware.
/// </summary>
public sealed class EmbeddedModbusSimulator : IAsyncDisposable
{
    private TcpListener? _listener;
    private IModbusSlaveNetwork? _network;
    private IModbusSlave? _slave;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private Task? _simTask;
    private long _tick;

    public bool IsRunning => _cts is { IsCancellationRequested: false } && _listener is not null;
    public int BoundPort { get; private set; }
    public byte SlaveId { get; private set; } = 1;

    /// <summary>
    /// Starts the Modbus TCP slave on <c>127.0.0.1</c>. Pass <paramref name="port"/> = <c>0</c>
    /// to let the OS choose an available ephemeral port (recommended for automated tests).
    /// </summary>
    public void Start(int port = 5020, byte slaveId = 1, bool enableAutoTelemetry = true)
    {
        if (IsRunning) return;

        SlaveId = slaveId;
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        var factory = new ModbusFactory();
        _network = factory.CreateSlaveNetwork(_listener);
        _slave = factory.CreateSlave(slaveId);
        _network.AddSlave(_slave);

        // Seed writable Coils (0x) once so FC05/FC15 writes persist without being overwritten
        _slave.DataStore.CoilDiscretes.WritePoints(0,
            [true, false, true, true, false, false, true, false, false, true, false, false]);

        UpdateTelemetryFrame(0);

        var token = _cts.Token;
        _listenTask = Task.Run(async () =>
        {
            try
            {
                await _network.ListenAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }, token);

        if (enableAutoTelemetry)
        {
            _simTask = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                try
                {
                    while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                    {
                        var step = Interlocked.Increment(ref _tick);
                        UpdateTelemetryFrame(step);
                    }
                }
                catch (OperationCanceledException) { }
            }, token);
        }
    }

    public void WriteHoldingRegisters(ushort startAddress, ushort[] values)
    {
        if (_slave is null) throw new InvalidOperationException("Simulator is not started.");
        _slave.DataStore.HoldingRegisters.WritePoints(startAddress, values);
    }

    public void WriteInputRegisters(ushort startAddress, ushort[] values)
    {
        if (_slave is null) throw new InvalidOperationException("Simulator is not started.");
        _slave.DataStore.InputRegisters.WritePoints(startAddress, values);
    }

    public void WriteCoils(ushort startAddress, bool[] values)
    {
        if (_slave is null) throw new InvalidOperationException("Simulator is not started.");
        _slave.DataStore.CoilDiscretes.WritePoints(startAddress, values);
    }

    public void WriteDiscreteInputs(ushort startAddress, bool[] values)
    {
        if (_slave is null) throw new InvalidOperationException("Simulator is not started.");
        _slave.DataStore.CoilInputs.WritePoints(startAddress, values);
    }

    private void UpdateTelemetryFrame(long step)
    {
        if (_slave is null) return;

        double t = step * 0.25;
        float tankTempAbcd = (float)(65.0 + 8.5 * Math.Sin(t * 0.7));
        float flowRateCdab = (float)(120.0 + (step % 40) * 1.25);
        int batchCounterAbcd = 10000 + (int)step;
        ushort statusMask = (ushort)(0xA500 | (1 << (int)(step % 8)));
        short trimOffset = (short)Math.Round(250.0 * Math.Cos(t * 0.5));
        float pressureBadc = (float)(4.85 + 0.35 * Math.Sin(t * 0.4));
        float currentDcba = (float)(18.40 + 1.60 * Math.Cos(t * 0.3));

        var (t0, t1) = EndianCodec.EncodeFloat32(tankTempAbcd, EndianOrder.Abcd);
        var (f0, f1) = EndianCodec.EncodeFloat32(flowRateCdab, EndianOrder.Cdab);
        var (c0, c1) = EndianCodec.EncodeInt32(batchCounterAbcd, EndianOrder.Abcd);
        var (p0, p1) = EndianCodec.EncodeFloat32(pressureBadc, EndianOrder.Badc);
        var (i0, i1) = EndianCodec.EncodeFloat32(currentDcba, EndianOrder.Dcba);

        ushort[] frame =
        [
            t0, t1,                       // HR 0..1  : Float32 ABCD (Tank Temp °C)
            f0, f1,                       // HR 2..3  : Float32 CDAB (Flow Rate L/min)
            c0, c1,                       // HR 4..5  : Int32   ABCD (Batch Totalizer)
            statusMask,                   // HR 6     : UInt16  Status Bitmask
            unchecked((ushort)trimOffset),// HR 7     : Int16   Signed Trim Offset
            p0, p1,                       // HR 8..9  : Float32 BADC (Line Pressure bar)
            i0, i1                        // HR 10..11: Float32 DCBA (Motor Current A)
        ];

        _slave.DataStore.HoldingRegisters.WritePoints(0, frame);
        _slave.DataStore.InputRegisters.WritePoints(0, frame);

        // Simulate read-only field discrete inputs (FC02 — e.g. limit switches & safety interlocks)
        bool[] di = new bool[12];
        di[0] = true; // E-Stop healthy
        di[1] = true; // Control power OK
        di[2] = (step % 4) < 2; // Rotating pulse sensor
        di[3] = (step % 8) < 4; // Proximity sensor
        for (int b = 4; b < 12; b++)
            di[b] = ((statusMask >> (b - 4)) & 1) == 1;
        _slave.DataStore.CoilInputs.WritePoints(0, di);
    }

    public async Task StopAsync()
    {
        if (_cts is null) return;
        try { _cts.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }

        if (_simTask is not null)
        {
            try { await _simTask.ConfigureAwait(false); } catch { }
        }
        if (_listenTask is not null)
        {
            try { await _listenTask.ConfigureAwait(false); } catch { }
        }

        _network?.Dispose();
        _cts.Dispose();
        _network = null;
        _slave = null;
        _listener = null;
        _cts = null;
        BoundPort = 0;
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
