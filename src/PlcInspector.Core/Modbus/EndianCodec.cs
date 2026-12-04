using System;
using System.Buffers.Binary;

namespace PlcInspector.Core.Modbus;

public enum EndianOrder
{
    /// <summary>Big-Endian (High word first, High byte first — Modicon/Siemens standard).</summary>
    Abcd,
    /// <summary>Word-Swapped Big-Endian (Low word first, High byte first — common on Schneider/PLC gateways).</summary>
    Cdab,
    /// <summary>Byte-Swapped Big-Endian (High word first, Low byte first).</summary>
    Badc,
    /// <summary>Little-Endian (Low word first, Low byte first).</summary>
    Dcba
}

/// <summary>
/// Stateless 32-bit Modbus register pair encoder/decoder supporting all 4 industrial byte/word orders.
/// </summary>
public static class EndianCodec
{
    public static byte[] ToOrderedBigEndianBytes(ushort reg0, ushort reg1, EndianOrder order)
    {
        byte a = (byte)(reg0 >> 8);
        byte b = (byte)(reg0 & 0xFF);
        byte c = (byte)(reg1 >> 8);
        byte d = (byte)(reg1 & 0xFF);

        return order switch
        {
            EndianOrder.Abcd => [a, b, c, d],
            EndianOrder.Cdab => [c, d, a, b],
            EndianOrder.Badc => [b, a, d, c],
            EndianOrder.Dcba => [d, c, b, a],
            _ => [a, b, c, d]
        };
    }

    public static float DecodeFloat32(ushort reg0, ushort reg1, EndianOrder order)
    {
        var be = ToOrderedBigEndianBytes(reg0, reg1, order);
        return BinaryPrimitives.ReadSingleBigEndian(be);
    }

    public static int DecodeInt32(ushort reg0, ushort reg1, EndianOrder order)
    {
        var be = ToOrderedBigEndianBytes(reg0, reg1, order);
        return BinaryPrimitives.ReadInt32BigEndian(be);
    }

    public static (ushort Reg0, ushort Reg1) EncodeFloat32(float value, EndianOrder order)
    {
        Span<byte> be = stackalloc byte[4];
        BinaryPrimitives.WriteSingleBigEndian(be, value);
        return PackFromBigEndian(be, order);
    }

    public static (ushort Reg0, ushort Reg1) EncodeInt32(int value, EndianOrder order)
    {
        Span<byte> be = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(be, value);
        return PackFromBigEndian(be, order);
    }

    public static string FormatBinary16(ushort value)
    {
        var bits = Convert.ToString(value, 2).PadLeft(16, '0');
        return $"{bits[..4]} {bits[4..8]} {bits[8..12]} {bits[12..16]}";
    }

    private static (ushort Reg0, ushort Reg1) PackFromBigEndian(ReadOnlySpan<byte> be, EndianOrder order)
    {
        byte b0 = be[0], b1 = be[1], b2 = be[2], b3 = be[3];
        return order switch
        {
            EndianOrder.Abcd => ((ushort)((b0 << 8) | b1), (ushort)((b2 << 8) | b3)),
            EndianOrder.Cdab => ((ushort)((b2 << 8) | b3), (ushort)((b0 << 8) | b1)),
            EndianOrder.Badc => ((ushort)((b1 << 8) | b0), (ushort)((b3 << 8) | b2)),
            EndianOrder.Dcba => ((ushort)((b3 << 8) | b2), (ushort)((b1 << 8) | b0)),
            _ => ((ushort)((b0 << 8) | b1), (ushort)((b2 << 8) | b3))
        };
    }
}
