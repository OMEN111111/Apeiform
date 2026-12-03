using System.Text;
using Apeiform.Contracts;

namespace Apeiform.Storage;

public static class AssetFormats
{
    public static string? InferKind(string extension) => extension.ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".tif" or ".tiff" or ".exr" or ".gif" or ".bmp" => "image",
        ".obj" or ".glb" or ".gltf" or ".fbx" or ".usd" or ".usda" or ".usdc" or ".usdz" or ".stl" or ".3mf" => "model",
        ".mp4" or ".mov" or ".mkv" or ".webm" or ".avi" or ".mpeg" or ".mpg" => "video",
        ".wav" or ".mp3" or ".flac" or ".ogg" or ".opus" or ".m4a" or ".aac" => "audio",
        _ => null,
    };

    internal static bool Supports(string kind, string extension) => kind switch
    {
        "image" or "mask" => extension is ".png" or ".jpg" or ".jpeg" or ".webp" or ".tif" or ".tiff" or ".exr" or ".gif" or ".bmp",
        "model" => extension is ".obj" or ".glb" or ".gltf" or ".fbx" or ".usd" or ".usda" or ".usdc" or ".usdz" or ".stl" or ".3mf",
        "video" => extension is ".mp4" or ".mov" or ".mkv" or ".webm" or ".avi" or ".mpeg" or ".mpg",
        "audio" => extension is ".wav" or ".mp3" or ".flac" or ".ogg" or ".opus" or ".m4a" or ".aac",
        _ => false,
    };

    internal static void CheckHeader(string extension, ReadOnlySpan<byte> header, long length)
    {
        var hasMpegFrame = header.Length >= 2 && header[0] == 0xff && (header[1] & 0xe0) == 0xe0;
        var valid = extension switch
        {
            ".png" => header.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
            ".jpg" or ".jpeg" => header.StartsWith(new byte[] { 0xff, 0xd8, 0xff }),
            ".gif" => header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8),
            ".bmp" => header.StartsWith("BM"u8),
            ".webp" => HasRiffType(header, "WEBP"u8),
            ".tif" or ".tiff" => header.StartsWith("II*\0"u8) || header.StartsWith("MM\0*"u8) ||
                header.StartsWith("II+\0"u8) || header.StartsWith("MM\0+"u8),
            ".exr" => header.StartsWith(new byte[] { 0x76, 0x2f, 0x31, 0x01 }),
            ".glb" => header.StartsWith("glTF"u8),
            ".gltf" => StartsText(header, "{"),
            ".fbx" => header.StartsWith("Kaydara FBX Binary"u8) || StartsText(header, "; FBX"),
            ".usd" => StartsText(header, "#usda") || header.StartsWith("PXR-USDC"u8),
            ".usda" => StartsText(header, "#usda"),
            ".usdc" => header.StartsWith("PXR-USDC"u8),
            ".usdz" or ".3mf" => header.StartsWith(new byte[] { 0x50, 0x4b, 0x03, 0x04 }),
            ".obj" => IsObjHeader(header),
            ".stl" => StartsText(header, "solid") || IsBinaryStl(header, length),
            ".mp4" or ".mov" or ".m4a" => header.Length >= 8 &&
                (header[4..].StartsWith("ftyp"u8) || header[4..].StartsWith("moov"u8) ||
                 header[4..].StartsWith("mdat"u8) || header[4..].StartsWith("wide"u8) || header[4..].StartsWith("free"u8)),
            ".webm" or ".mkv" => header.StartsWith(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }),
            ".avi" => HasRiffType(header, "AVI "u8),
            ".mpeg" or ".mpg" => header.StartsWith(new byte[] { 0, 0, 1, 0xba }) || header.StartsWith(new byte[] { 0, 0, 1, 0xb3 }),
            ".wav" => header.Length >= 12 && header.Slice(8, 4).SequenceEqual("WAVE"u8) &&
                (header.StartsWith("RIFF"u8) || header.StartsWith("RF64"u8) || header.StartsWith("RIFX"u8)),
            ".flac" => header.StartsWith("fLaC"u8),
            ".ogg" or ".opus" => header.StartsWith("OggS"u8),
            ".mp3" or ".aac" => header.StartsWith("ID3"u8) || hasMpegFrame,
            _ => false,
        };
        if (!valid)
            throw new ProjectException("invalid_asset", "The asset contents do not match the selected file format.");
    }

    private static bool HasRiffType(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> kind) =>
        bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual(kind);

    private static bool IsBinaryStl(ReadOnlySpan<byte> bytes, long length) =>
        bytes.Length >= 84 &&
        length == 84L + 50L * System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[80..]);

    private static bool StartsText(ReadOnlySpan<byte> bytes, string prefix) =>
        Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith(prefix, StringComparison.Ordinal);

    private static bool IsObjHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Contains((byte)0))
            return false;
        foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n'))
        {
            var text = line.TrimStart('\uFEFF', ' ', '\t');
            if (text.StartsWith('#') || text.Length == 0)
                continue;
            var separator = text.IndexOfAny([' ', '\t', '\r']);
            if (separator > 0 && text[..separator] is "v" or "vn" or "vt" or "f" or "o" or "g" or "mtllib" or "usemtl" or "s" or "vp" or "l" or "p")
                return true;
        }
        return false;
    }
}
