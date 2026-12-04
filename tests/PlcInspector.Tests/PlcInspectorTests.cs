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
    public async Task EmbeddedModbusSimulator_ServesRealLoopbackTcpFrames_DecodedAcrossAllFourEndians()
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
            area: ModbusRegisterArea.HoldingRegistersFc03,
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
    }

    [Fact]
    public void TiaDbAnalyzer_CalculatesExactSiemensNonOptimizedOffsetsForBoolsStructsArraysStrings()
    {
        var report = TiaDbAnalyzer.Analyze(TiaDbAnalyzer.SampleProcessDbSource, dbNumber: 10);

        Assert.Equal("DB_PlantProcess", report.BlockName);
        Assert.False(report.IsOptimized);
        Assert.Empty(report.Conflicts);

        // 4 packed Bools at byte 0.0..0.3
        Assert.Equal("DB10.DBX0.0", report.Fields.Single(f => f.Path == "EmergencyStopOk").S7Address);
        Assert.Equal("DB10.DBX0.3", report.Fields.Single(f => f.Path == "Pump01RunCmd").S7Address);

        // Next Word aligns to even byte 2
        Assert.Equal("DB10.DBW2", report.Fields.Single(f => f.Path == "StatusWord").S7Address);

        // Real at byte 4, Real at byte 8, DInt at byte 12
        Assert.Equal("DB10.DBD4", report.Fields.Single(f => f.Path == "TankLevelPct").S7Address);
        Assert.Equal("DB10.DBD8", report.Fields.Single(f => f.Path == "FlowRateLpm").S7Address);
        Assert.Equal("DB10.DBD12", report.Fields.Single(f => f.Path == "BatchCounter").S7Address);

        // Nested Struct Motor01 starts at byte 16
        Assert.Equal("DB10.DBX16.0", report.Fields.Single(f => f.Path == "Motor01.Running").S7Address);
        Assert.Equal("DB10.DBX16.1", report.Fields.Single(f => f.Path == "Motor01.Fault").S7Address);
        Assert.Equal("DB10.DBW18", report.Fields.Single(f => f.Path == "Motor01.SpeedRpm").S7Address);
        Assert.Equal("DB10.DBD20", report.Fields.Single(f => f.Path == "Motor01.CurrentAmp").S7Address);

        // Array[0..3] of Real starts at byte 24 -> 24, 28, 32, 36
        Assert.Equal("DB10.DBD24", report.Fields.Single(f => f.Path == "ZoneTemps[0]").S7Address);
        Assert.Equal("DB10.DBD36", report.Fields.Single(f => f.Path == "ZoneTemps[3]").S7Address);

        // String[16] = 2 header bytes + 16 chars = 18 bytes at byte 40..57 -> total 58 bytes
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
            ("TankLevel", "DB10.DBD4"),    // occupies bytes 4..7
            ("StatusWord", "DB10.DBW2"),   // occupies bytes 2..3 (clean)
            ("FaultyWord", "DB10.DBW6"),   // overlaps bytes 6..7 of DBD4!
            ("FaultyBit", "DB10.DBX5.2")   // overlaps byte 5 of DBD4!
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
}
