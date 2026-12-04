using System.Net.Sockets;
using PlcInspector.Core.Diagnostics;
using PlcInspector.Core.Modbus;
using PlcInspector.Core.Siemens;
using PlcInspector.Core.Simulation;
using S7.Net;
using Xunit;

namespace PlcInspector.Tests;

public class PlcInspectorTests
{
    [Theory]
    [InlineData(EndianOrder.Abcd, 123.45f)]
    [InlineData(EndianOrder.Cdab, 678.90f)]
    [InlineData(EndianOrder.Badc, -42.25f)]
    [InlineData(EndianOrder.Dcba, 0.75f)]
    public void EndianCodec_RoundTripsFloat32AcrossAllFourIndustrialOrders(EndianOrder order, float expected)
    {
        var (r0, r1) = EndianCodec.EncodeFloat32(expected, order);
        float decoded = EndianCodec.DecodeFloat32(r0, r1, order);
        Assert.Equal(expected, decoded, precision: 4);
    }

    [Theory]
    [InlineData(EndianOrder.Abcd, 123456789)]
    [InlineData(EndianOrder.Cdab, -98765432)]
    [InlineData(EndianOrder.Badc, 409600)]
    [InlineData(EndianOrder.Dcba, -1024)]
    public void EndianCodec_RoundTripsInt32AcrossAllFourIndustrialOrders(EndianOrder order, int expected)
    {
        var (r0, r1) = EndianCodec.EncodeInt32(expected, order);
        int decoded = EndianCodec.DecodeInt32(r0, r1, order);
        Assert.Equal(expected, decoded);
    }

    [Fact]
    public async Task EmbeddedModbusSimulator_ServesRealLoopbackTcpFrames_DecodedAcrossAllFourEndiansWithHexCapture()
    {
        await using var sim = new EmbeddedModbusSimulator();
        sim.Start(port: 0, slaveId: 1, enableAutoTelemetry: false);
        Assert.True(sim.IsRunning);
        Assert.True(sim.BoundPort > 0);

        var (fAbcd0, fAbcd1) = EndianCodec.EncodeFloat32(72.50f, EndianOrder.Abcd);
        var (fCdab0, fCdab1) = EndianCodec.EncodeFloat32(145.25f, EndianOrder.Cdab);
        var (iAbcd0, iAbcd1) = EndianCodec.EncodeInt32(543210, EndianOrder.Abcd);
        ushort bitmask = 0xA503;
        ushort signedNeg = unchecked((ushort)(short)-125);
        var (fBadc0, fBadc1) = EndianCodec.EncodeFloat32(4.75f, EndianOrder.Badc);
        var (fDcba0, fDcba1) = EndianCodec.EncodeFloat32(19.50f, EndianOrder.Dcba);

        sim.WriteHoldingRegisters(0, [fAbcd0, fAbcd1, fCdab0, fCdab1, iAbcd0, iAbcd1, bitmask, signedNeg, fBadc0, fBadc1, fDcba0, fDcba1]);

        var result = await ModbusLiveInspector.PollAsync(
            host: "127.0.0.1",
            port: sim.BoundPort,
            slaveId: 1,
            function: ModbusReadFunction.ReadHoldingRegistersFc03,
            startAddress: 0,
            count: 12);

        Assert.Equal(12, result.Rows.Count);
        Assert.Equal("40001", result.Rows[0].ModiconAddress);
        Assert.Equal("72.50", result.Rows[0].FloatAbcd);
        Assert.Equal("145.25", result.Rows[2].FloatCdab);
        Assert.Equal("543210", result.Rows[4].Int32Abcd);
        Assert.Equal("0xA503", result.Rows[6].Hex);
        Assert.Equal("1010 0101 0000 0011", result.Rows[6].Binary16);
        Assert.Equal((short)-125, result.Rows[7].SignedInt16);
        Assert.Equal("4.75", result.Rows[8].FloatBadc);
        Assert.Equal("19.50", result.Rows[10].FloatDcba);

        // Verify wire-level MBAP hex frame capture (FC 03 = 0x03)
        Assert.True(result.Frame.IsSuccess);
        Assert.Contains("01 03 00 00 00 0C", result.Frame.TxHex);
        Assert.Contains("01 03 18", result.Frame.RxHex);
    }

    [Fact]
    public async Task ModbusLiveInspector_SupportsFullFc01Fc02Fc05Fc06Fc15Fc16AndEndianFloatWrites()
    {
        await using var sim = new EmbeddedModbusSimulator();
        sim.Start(port: 0, slaveId: 1, enableAutoTelemetry: false);

        // FC05 Write Single Coil + FC01 Read Coils
        var fc05 = await ModbusLiveInspector.WriteSingleCoilAsync("127.0.0.1", sim.BoundPort, 1, 0, true);
        Assert.True(fc05.Frame.IsSuccess);
        Assert.Contains("01 05 00 00 FF 00", fc05.Frame.TxHex);

        // FC15 Write Multiple Coils + FC01 Read back
        var fc15 = await ModbusLiveInspector.WriteMultipleCoilsAsync("127.0.0.1", sim.BoundPort, 1, 2, [true, false, true, true]);
        Assert.True(fc15.Frame.IsSuccess);
        Assert.Contains("01 0F", fc15.Frame.TxHex);

        var fc01 = await ModbusLiveInspector.PollAsync("127.0.0.1", sim.BoundPort, 1, ModbusReadFunction.ReadCoilsFc01, 0, 6);
        Assert.Equal("00001", fc01.Rows[0].ModiconAddress);
        Assert.Equal((ushort)1, fc01.Rows[0].RawUInt16);
        Assert.Equal((ushort)1, fc01.Rows[2].RawUInt16);
        Assert.Equal((ushort)0, fc01.Rows[3].RawUInt16);
        Assert.Equal((ushort)1, fc01.Rows[4].RawUInt16);
        Assert.Equal((ushort)1, fc01.Rows[5].RawUInt16);

        // FC02 Read Discrete Inputs
        sim.WriteDiscreteInputs(0, [true, false, true, false]);
        var fc02 = await ModbusLiveInspector.PollAsync("127.0.0.1", sim.BoundPort, 1, ModbusReadFunction.ReadDiscreteInputsFc02, 0, 4);
        Assert.Equal("10001", fc02.Rows[0].ModiconAddress);
        Assert.Equal((ushort)1, fc02.Rows[0].RawUInt16);
        Assert.Equal((ushort)0, fc02.Rows[1].RawUInt16);
        Assert.Equal((ushort)1, fc02.Rows[2].RawUInt16);

        // FC06 Write Single Register
        var fc06 = await ModbusLiveInspector.WriteSingleRegisterAsync("127.0.0.1", sim.BoundPort, 1, 10, 0x1234);
        Assert.True(fc06.Frame.IsSuccess);
        Assert.Contains("01 06 00 0A 12 34", fc06.Frame.TxHex);

        // FC16 Write Float32 CDAB + FC16 Write Int32 ABCD + Read back via FC03
        var fc16Float = await ModbusLiveInspector.WriteFloat32Async("127.0.0.1", sim.BoundPort, 1, 12, 88.25f, EndianOrder.Cdab);
        Assert.True(fc16Float.Frame.IsSuccess);
        Assert.Contains("01 10", fc16Float.Frame.TxHex);

        var fc16Int = await ModbusLiveInspector.WriteInt32Async("127.0.0.1", sim.BoundPort, 1, 14, -765432, EndianOrder.Abcd);
        Assert.True(fc16Int.Frame.IsSuccess);

        var readBack = await ModbusLiveInspector.PollAsync("127.0.0.1", sim.BoundPort, 1, ModbusReadFunction.ReadHoldingRegistersFc03, 10, 6);
        Assert.Equal("0x1234", readBack.Rows[0].Hex);
        Assert.Equal("88.25", readBack.Rows[2].FloatCdab);
        Assert.Equal("-765432", readBack.Rows[4].Int32Abcd);
    }

    [Fact]
    public void TiaDbAnalyzer_CalculatesExactSiemensNonOptimizedOffsetsForBoolsStructsArraysStrings()
    {
        var report = TiaDbAnalyzer.Analyze(TiaDbAnalyzer.SampleProcessDbSource, dbNumber: 10);

        Assert.Equal("DB_PlantProcess", report.BlockName);
        Assert.False(report.IsOptimized);
        Assert.Empty(report.Warnings);

        Assert.Equal("DB10.DBX0.0", report.Fields.Single(f => f.Path == "EmergencyStopOk").S7Address);
        Assert.Equal("DB10.DBX0.3", report.Fields.Single(f => f.Path == "Pump01RunCmd").S7Address);
        Assert.Equal("DB10.DBW2", report.Fields.Single(f => f.Path == "StatusWord").S7Address);
        Assert.Equal("DB10.DBD4", report.Fields.Single(f => f.Path == "TankLevelPct").S7Address);
        Assert.Equal("DB10.DBD8", report.Fields.Single(f => f.Path == "FlowRateLpm").S7Address);
        Assert.Equal("DB10.DBD12", report.Fields.Single(f => f.Path == "BatchCounter").S7Address);
        Assert.Equal("DB10.DBX16.0", report.Fields.Single(f => f.Path == "Motor01.Running").S7Address);
        Assert.Equal("DB10.DBX16.1", report.Fields.Single(f => f.Path == "Motor01.Fault").S7Address);
        Assert.Equal("DB10.DBW18", report.Fields.Single(f => f.Path == "Motor01.SpeedRpm").S7Address);
        Assert.Equal("DB10.DBD20", report.Fields.Single(f => f.Path == "Motor01.CurrentAmp").S7Address);
        Assert.Equal("DB10.DBD24", report.Fields.Single(f => f.Path == "ZoneTemps[0]").S7Address);
        Assert.Equal("DB10.DBD36", report.Fields.Single(f => f.Path == "ZoneTemps[3]").S7Address);

        var strField = report.Fields.Single(f => f.Path == "ActiveRecipe");
        Assert.Equal(40, strField.ByteOffset);
        Assert.Equal(18, strField.ByteLength);
        Assert.Equal(58, report.TotalByteLength);

        var csv = TiaDbAnalyzer.ExportCsv(report);
        Assert.Contains("Path;DataType;ByteOffset;BitOffset;ByteLength;S7Address;Comment", csv);
        Assert.Contains("TankLevelPct;Real;4;0;4;DB10.DBD4;", csv);
    }

    [Fact]
    public void TiaDbAnalyzer_DetectsScadaHmiByteAndBitAddressOverlaps()
    {
        var mappings = new[]
        {
            ("TankLevel", "DB10.DBD4"),
            ("StatusWord", "DB10.DBW2"),
            ("FaultyWord", "DB10.DBW6"),
            ("FaultyBit", "DB10.DBX5.2")
        };

        var conflicts = TiaDbAnalyzer.DetectExternalTagConflicts(mappings);
        Assert.Equal(2, conflicts.Count);
        Assert.Contains(conflicts, c => c.TagA == "TankLevel" && c.TagB == "FaultyWord");
        Assert.Contains(conflicts, c => c.TagA == "TankLevel" && c.TagB == "FaultyBit");
    }

    [Fact]
    public void S7LiveProbe_ReturnsExpectedDefaultRackAndSlotPerCpuFamily()
    {
        Assert.Equal((0, 1), S7LiveProbe.GetDefaultRackSlot(CpuType.S71500));
        Assert.Equal((0, 1), S7LiveProbe.GetDefaultRackSlot(CpuType.S71200));
        Assert.Equal((0, 2), S7LiveProbe.GetDefaultRackSlot(CpuType.S7300));
        Assert.Equal((0, 2), S7LiveProbe.GetDefaultRackSlot(CpuType.S7400));
    }

    [Fact]
    public async Task ModbusTcpSession_SupportsPersistentConnectPollWriteAndExplicitDisconnect()
    {
        await using var sim = new EmbeddedModbusSimulator();
        sim.Start(port: 0, slaveId: 1, enableAutoTelemetry: false);

        using var session = new ModbusTcpSession();
        Assert.False(session.IsConnected);

        await session.ConnectAsync("127.0.0.1", sim.BoundPort);
        Assert.True(session.IsConnected);
        Assert.Equal($"127.0.0.1:{sim.BoundPort}", session.Endpoint);

        var wr = await session.WriteFloat32Async(1, 0, 55.25f, EndianOrder.Cdab);
        Assert.True(wr.Frame.IsSuccess);

        var rd = await session.PollAsync(1, ModbusReadFunction.ReadHoldingRegistersFc03, 0, 2);
        Assert.Equal("55.25", rd.Rows[0].FloatCdab);
        Assert.True(session.IsConnected);

        session.Disconnect();
        Assert.False(session.IsConnected);
        Assert.Equal("Disconnected", session.Endpoint);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.PollAsync(1, ModbusReadFunction.ReadHoldingRegistersFc03, 0, 2));
    }

    [Fact]
    public void DiagnosticLogBuffer_FiltersBySeverityAndSource_AndFormatsSocketErrors()
    {
        var buf = new DiagnosticLogBuffer(maxEntries: 50);
        buf.Append(DiagnosticSeverity.Ok, "MODBUS", "FC03 OK");
        buf.Append(DiagnosticSeverity.Tx, "MODBUS", "00 01 00 00 00 06 01 03 00 00 00 02");
        buf.Append(DiagnosticSeverity.Error, "S7", "ISO connect timeout");

        Assert.Equal(1, buf.OkCount);
        Assert.Equal(1, buf.ErrorCount);
        Assert.Contains("[OK ] [MODBUS]", buf.RenderText("ALL"));
        Assert.DoesNotContain("[OK ]", buf.RenderText("ERRORS"));
        Assert.Contains("[ERR] [S7    ]", buf.RenderText("ERRORS"));
        Assert.Contains("[TX ] [MODBUS]", buf.RenderText("TXRX"));

        var refused = new SocketException((int)SocketError.ConnectionRefused);
        string formatted = DiagnosticErrorFormatter.FormatModbusError(refused, "127.0.0.1", 502, 0);
        Assert.Contains("TCP Connection Refused", formatted);
    }

    [Fact]
    public void TiaDbAnalyzer_EmitsExplicitWarningForUnresolvedUdtTypesAndInvalidArrayBounds()
    {
        const string src = """
DATA_BLOCK "DB_WithUdt"
{ S7_Optimized_Access := 'FALSE' }
   VAR
      Flag : Bool;
      Drive : "UDT_MotorDrive";
      BadArr : Array[5..1] of Int;
   END_VAR
BEGIN
END_DATA_BLOCK
""";
        var report = TiaDbAnalyzer.Analyze(src, dbNumber: 20);
        Assert.Equal(2, report.Warnings.Count);
        Assert.Contains(report.Warnings, w => w.Contains("UDT_MotorDrive"));
        Assert.Contains(report.Warnings, w => w.Contains("[5..1]"));
        Assert.Equal("UNRESOLVED (UDT)", report.Fields.Single(f => f.Path == "Drive").S7Address);
    }

    [Fact]
    public void S7LiveProbe_FormatsSignedDIntAlongsideUintHexAndFloat()
    {
        uint rawNeg500 = unchecked((uint)-500);
        string text = S7LiveProbe.FormatS7Value(rawNeg500);
        Assert.Contains("dint: -500", text);
        Assert.Contains("0xFFFFFE0C", text);
    }
}
