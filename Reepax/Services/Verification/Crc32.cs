using System;
using System.Buffers.Binary;

namespace Reepax.Services.Verification;

internal static class Crc32
{
    private static readonly uint[] Table = CreateTable();

    private static uint[] CreateTable()
    {
        var table = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320u : value >> 1;
            table[i] = value;
        }

        // Each slice advances the previous slice by one zero byte.
        for (int i = 256; i < table.Length; i++)
        {
            uint previous = table[i - 256];
            table[i] = (previous >> 8) ^ table[(byte)previous];
        }
        return table;
    }

    // IEEE CRC-32, uncomplemented between chunks. ZIP does not use CRC-32C.
    internal static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        var table = Table;
        while (data.Length >= 8)
        {
            uint first = crc ^ BinaryPrimitives.ReadUInt32LittleEndian(data);
            crc = table[7 * 256 + (byte)first] ^ table[6 * 256 + (byte)(first >> 8)] ^
                  table[5 * 256 + (byte)(first >> 16)] ^ table[4 * 256 + (byte)(first >> 24)] ^
                  table[3 * 256 + data[4]] ^ table[2 * 256 + data[5]] ^
                  table[256 + data[6]] ^ table[data[7]];
            data = data[8..];
        }
        foreach (byte value in data)
            crc = (crc >> 8) ^ table[(byte)(crc ^ value)];
        return crc;
    }
}
