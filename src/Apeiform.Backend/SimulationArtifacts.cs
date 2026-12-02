using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend;

internal sealed class SimulationArtifacts(string dataDirectory)
{
    private readonly string _staging = Path.Combine(dataDirectory, "simulation-staging");

    internal AssetSnapshot Import(ProjectStore project, string category, Guid outputId)
    {
        Directory.CreateDirectory(_staging);
        if (!IsLocalDirectory())
            throw new IOException("The simulation staging directory is unavailable.");
        string fileName = StagingPath(category, outputId);
        bool created = false;
        try
        {
            using (var file = new FileStream(fileName, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                switch (category)
                {
                    case "image":
                        WriteImage(file, outputId);
                        break;
                    case "model":
                        WriteModel(file, outputId);
                        break;
                    case "video":
                        using (Stream clip = typeof(SimulationArtifacts).Assembly.GetManifestResourceStream("Apeiform.Simulation.WebM")
                            ?? throw new InvalidDataException("The local simulation clip is missing."))
                            clip.CopyTo(file);
                        break;
                    default:
                        throw new InvalidDataException("Unsupported simulation output type.");
                }
            }
            return project.ImportGeneratedAsset(fileName, category);
        }
        finally
        {
            if (created && IsLocalDirectory()) TryRemove(fileName);
        }
    }

    internal void RemoveInterrupted(GenerationTask task)
    {
        if (!IsLocalDirectory()) return;
        foreach (GenerationOutput output in task.Outputs)
            TryRemove(StagingPath(task.Settings.Category, output.NodeId));
    }

    private bool IsLocalDirectory()
    {
        try
        {
            const FileAttributes expected = FileAttributes.Directory;
            return (File.GetAttributes(_staging) & (expected | FileAttributes.ReparsePoint)) == expected;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string StagingPath(string category, Guid outputId)
    {
        string extension = category switch { "image" => "png", "model" => "glb", "video" => "webm", _ => "asset" };
        return Path.Combine(_staging, $"simulated-{outputId:N}.{extension}");
    }

    private static void TryRemove(string fileName)
    {
        try { File.Delete(fileName); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void WriteImage(Stream destination, Guid outputId)
    {
        const int width = 240, height = 144;
        destination.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        header[9] = 2;
        WritePngChunk(destination, "IHDR"u8, header);
        byte[] colors = SHA256.HashData(outputId.ToByteArray());
        using (var pixels = new MemoryStream())
        {
            using (var compressed = new ZLibStream(pixels, CompressionLevel.Fastest, leaveOpen: true))
            {
                var row = new byte[1 + 3 * width];
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int band = ((x + (y * 2)) / 36 + (y / 18)) % 5;
                        for (int c = 0; c < 3; c++)
                            row[1 + (3 * x) + c] = (byte)((colors[3 * band + c] / 2) + 40 + x / 4);
                    }
                    compressed.Write(row);
                }
            }
            WritePngChunk(destination, "IDAT"u8, pixels.GetBuffer().AsSpan(0, checked((int)pixels.Length)));
        }
        WritePngChunk(destination, "IEND"u8, []);
    }

    private static void WritePngChunk(Stream destination, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        destination.Write(number);
        destination.Write(type);
        destination.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~Crc32(Crc32(uint.MaxValue, type), data));
        destination.Write(number);
    }

    private static uint Crc32(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        return crc;
    }

    private static void WriteModel(Stream destination, Guid outputId)
    {
        float[] vertices = [-1f, -0.7f, 0f, 1f, -0.7f, 0f, 0f, 1f, 0f];
        byte[] colors = SHA256.HashData(outputId.ToByteArray());
        float[] factor = [colors[0] / 255f, colors[1] / 255f, colors[2] / 255f, 1f];
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            asset = new { version = "2.0", generator = "Apeiform simulation" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0 } } },
            nodes = new[] { new { mesh = 0 } },
            meshes = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0 }, material = 0 } } } },
            materials = new[] { new { doubleSided = true, pbrMetallicRoughness = new { baseColorFactor = factor, metallicFactor = 0f } } },
            buffers = new[] { new { byteLength = 36 } },
            bufferViews = new[] { new { buffer = 0, byteLength = 36, target = 34962 } },
            accessors = new[] { new { bufferView = 0, componentType = 5126, count = 3, type = "VEC3",
                min = new[] { -1f, -0.7f, 0f }, max = new[] { 1f, 1f, 0f } } }
        });
        int jsonLength = (json.Length + 3) & ~3;
        using var writer = new BinaryWriter(destination, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("glTF"u8);
        writer.Write(2);
        writer.Write(28 + jsonLength + 36);
        writer.Write(jsonLength);
        writer.Write("JSON"u8);
        writer.Write(json);
        for (int i = json.Length; i < jsonLength; i++) writer.Write((byte)0x20);
        writer.Write(36);
        writer.Write("BIN\0"u8);
        foreach (float vertex in vertices) writer.Write(vertex);
    }
}
