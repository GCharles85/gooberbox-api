using System.IO.Compression;
using System.Text;

namespace GooberBox.Api.Services;

// Minimal encoder for a solid-black RGB PNG — used as the last-resort frame fallback in
// ImageGenService. Avoids pulling in a full image library (license/CVE surface) just for this.
public static class BlankPng
{
    public static byte[] Create(int width, int height)
    {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]); // PNG signature

        var headerData = new byte[13];
        WriteBigEndian(headerData, offset: 0, value: width);
        WriteBigEndian(headerData, offset: 4, value: height);
        headerData[8] = 8; // bits per channel
        headerData[9] = 2; // color type 2 = truecolor RGB
        // headerData[10..12] stay 0: compression / filter / interlace
        WriteChunk(png, "IHDR", headerData);

        // One scanline per row: a leading filter byte (0 = None) + width*3 color bytes.
        // All-zero bytes = opaque black, which also deflates to almost nothing.
        var scanlines = new byte[height * (1 + width * 3)];
        using var pixelData = new MemoryStream();
        using (var deflate = new ZLibStream(pixelData, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(scanlines, 0, scanlines.Length);
        WriteChunk(png, "IDAT", pixelData.ToArray());

        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteBigEndian(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static void WriteChunk(Stream output, string chunkType, byte[] chunkData)
    {
        var lengthPrefix = new byte[4];
        WriteBigEndian(lengthPrefix, offset: 0, value: chunkData.Length);
        output.Write(lengthPrefix);

        var typeBytes = Encoding.ASCII.GetBytes(chunkType);
        output.Write(typeBytes);
        output.Write(chunkData);

        var checksum = new byte[4];
        WriteBigEndian(checksum, offset: 0, value: (int)Crc32(typeBytes, chunkData));
        output.Write(checksum);
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint index = 0; index < 256; index++)
        {
            var remainder = index;
            for (var bit = 0; bit < 8; bit++)
                remainder = (remainder & 1) != 0 ? 0xEDB88320 ^ (remainder >> 1) : remainder >> 1;
            table[index] = remainder;
        }
        return table;
    }

    // CRC-32 over the chunk type followed by its data (PNG checksums both together).
    private static uint Crc32(byte[] chunkType, byte[] chunkData)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in chunkType) crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        foreach (var value in chunkData) crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFF;
    }
}
