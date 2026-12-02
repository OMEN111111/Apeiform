using System.Buffers.Binary;

namespace Apeiform.Backend;

internal static class ImageCodec
{
    private const int MaxDimension = 16384;
    private const long MaxPixels = 64_000_000;

    internal static void ValidateRgba(byte[] rgba, int width, int height)
    {
        if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension || (long)width * height > MaxPixels ||
            rgba.LongLength != (long)width * height * 4)
            throw new BackendException("invalid-payload", "Image dimensions and RGBA buffer size are invalid.");
    }

    internal static byte[] EncodeTiff(byte[] rgba, int width, int height)
    {
        ValidateRgba(rgba, width, height);
        int stripBytes = rgba.Length;
        const int headerSize = 8;
        const int entryCount = 10;
        const int ifdOffset = headerSize;
        int ifdSize = 2 + entryCount * 12 + 4;
        int extraOffset = ifdOffset + ifdSize; // 8 bytes for BitsPerSample[4] + 8 bytes for XRes + 8 bytes for YRes
        int pixelOffset = extraOffset + 24;
        byte[] output = new byte[pixelOffset + stripBytes];
        Span<byte> span = output;

        // Little-endian TIFF header ("II", 42, IFD offset)
        span[0] = (byte)'I';
        span[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(span[2..], 42);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], ifdOffset);

        int pos = ifdOffset;
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(pos), entryCount);
        pos += 2;

        void WriteTag(ushort tag, ushort type, uint count, uint valueOrOffset)
        {
            Span<byte> entry = output.AsSpan(pos, 12);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, tag);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], type);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], count);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], valueOrOffset);
            pos += 12;
        }

        // Tags MUST be in ascending numeric order per TIFF 6.0 spec
        WriteTag(256, 4, 1, (uint)width);                 // ImageWidth (LONG)
        WriteTag(257, 4, 1, (uint)height);                // ImageLength (LONG)
        WriteTag(258, 3, 4, (uint)extraOffset);           // BitsPerSample (SHORT[4] -> 8,8,8,8)
        WriteTag(259, 3, 1, 1);                           // Compression = None
        WriteTag(262, 3, 1, 2);                           // PhotometricInterpretation = RGB
        WriteTag(273, 4, 1, (uint)pixelOffset);           // StripOffsets
        WriteTag(277, 3, 1, 4);                           // SamplesPerPixel = 4
        WriteTag(278, 4, 1, (uint)height);                // RowsPerStrip
        WriteTag(279, 4, 1, (uint)stripBytes);            // StripByteCounts
        WriteTag(338, 3, 1, 2);                           // ExtraSamples = Unassociated alpha
        BinaryPrimitives.WriteUInt32LittleEndian(span[pos..], 0); // Next IFD = 0

        for (int i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(span[(extraOffset + i * 2)..], 8);

        Buffer.BlockCopy(rgba, 0, output, pixelOffset, stripBytes);
        return output;
    }

    internal static byte[] EncodeExr(byte[] rgba, int width, int height)
    {
        ValidateRgba(rgba, width, height);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // Magic (0x76, 0x2f, 0x31, 0x01) + version 2 single-part scanline
        bw.Write(new byte[] { 0x76, 0x2f, 0x31, 0x01, 2, 0, 0, 0 });

        void WriteNullTerminated(string text)
        {
            foreach (char c in text) bw.Write((byte)c);
            bw.Write((byte)0);
        }

        void WriteAttribute(string name, string type, byte[] value)
        {
            WriteNullTerminated(name);
            WriteNullTerminated(type);
            bw.Write(value.Length);
            bw.Write(value);
        }

        // channels attribute: A, B, G, R in alphabetical order (EXR convention), HALF (1), pLinear=0, 1x1 sampling
        using (var chStream = new MemoryStream())
        using (var ch = new BinaryWriter(chStream))
        {
            foreach (string channelName in new[] { "A", "B", "G", "R" })
            {
                foreach (char c in channelName) ch.Write((byte)c);
                ch.Write((byte)0);
                ch.Write(1); // HALF
                ch.Write((byte)0); // pLinear
                ch.Write(new byte[3]); // reserved
                ch.Write(1); // xSampling
                ch.Write(1); // ySampling
            }
            ch.Write((byte)0); // end of channel list
            WriteAttribute("channels", "chlist", chStream.ToArray());
        }

        WriteAttribute("compression", "compression", [0]); // NO_COMPRESSION
        byte[] box = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(box.AsSpan(0, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(box.AsSpan(4, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(box.AsSpan(8, 4), width - 1);
        BinaryPrimitives.WriteInt32LittleEndian(box.AsSpan(12, 4), height - 1);
        WriteAttribute("dataWindow", "box2i", box);
        WriteAttribute("displayWindow", "box2i", box);
        WriteAttribute("lineOrder", "lineOrder", [0]); // INCREASING_Y
        WriteAttribute("pixelAspectRatio", "float", BitConverter.GetBytes(1.0f));
        WriteAttribute("screenWindowCenter", "v2f", [0, 0, 0, 0, 0, 0, 0, 0]);
        WriteAttribute("screenWindowWidth", "float", BitConverter.GetBytes(1.0f));
        bw.Write((byte)0); // end of header

        long tableOffset = ms.Position;
        bw.Write(new byte[height * 8]); // reserve offset table

        var offsets = new ulong[height];
        int rowStride = width * 2;
        byte[] scanline = new byte[8 + rowStride * 4];
        Span<byte> lineSpan = scanline;
        BinaryPrimitives.WriteInt32LittleEndian(lineSpan[4..], rowStride * 4);

        // Precompute sRGB byte -> linear Half lookup for fast conversion
        ushort[] srgbHalf = new ushort[256];
        ushort[] linearHalf = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            float s = i / 255.0f;
            float lin = s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
            srgbHalf[i] = BitConverter.HalfToUInt16Bits((Half)lin);
            linearHalf[i] = BitConverter.HalfToUInt16Bits((Half)s);
        }

        for (int y = 0; y < height; y++)
        {
            offsets[y] = (ulong)ms.Position;
            BinaryPrimitives.WriteInt32LittleEndian(lineSpan[0..], y);
            int srcRow = y * width * 4;
            int offA = 8;
            int offB = 8 + rowStride;
            int offG = 8 + rowStride * 2;
            int offR = 8 + rowStride * 3;
            for (int x = 0; x < width; x++)
            {
                int px = srcRow + x * 4;
                int dst = x * 2;
                BinaryPrimitives.WriteUInt16LittleEndian(lineSpan[(offA + dst)..], linearHalf[rgba[px + 3]]);
                BinaryPrimitives.WriteUInt16LittleEndian(lineSpan[(offB + dst)..], srgbHalf[rgba[px + 2]]);
                BinaryPrimitives.WriteUInt16LittleEndian(lineSpan[(offG + dst)..], srgbHalf[rgba[px + 1]]);
                BinaryPrimitives.WriteUInt16LittleEndian(lineSpan[(offR + dst)..], srgbHalf[rgba[px]]);
            }
            bw.Write(scanline);
        }

        ms.Position = tableOffset;
        for (int y = 0; y < height; y++) bw.Write(offsets[y]);
        bw.Flush();
        return ms.ToArray();
    }
}
