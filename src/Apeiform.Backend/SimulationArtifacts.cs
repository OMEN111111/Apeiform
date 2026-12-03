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
        // Deterministic 24-vertex beveled/shaded unit cube with normals, UVs and vertex colors.
        const float h = 0.65f;
        float[] pos =
        [
            // +Z
            -h, -h,  h,   h, -h,  h,   h,  h,  h,  -h,  h,  h,
            // -Z
             h, -h, -h,  -h, -h, -h,  -h,  h, -h,   h,  h, -h,
            // +X
             h, -h,  h,   h, -h, -h,   h,  h, -h,   h,  h,  h,
            // -X
            -h, -h, -h,  -h, -h,  h,  -h,  h,  h,  -h,  h, -h,
            // +Y
            -h,  h,  h,   h,  h,  h,   h,  h, -h,  -h,  h, -h,
            // -Y
            -h, -h, -h,   h, -h, -h,   h, -h,  h,  -h, -h,  h,
        ];
        float[] nrm =
        [
            0, 0, 1,  0, 0, 1,  0, 0, 1,  0, 0, 1,
            0, 0,-1,  0, 0,-1,  0, 0,-1,  0, 0,-1,
            1, 0, 0,  1, 0, 0,  1, 0, 0,  1, 0, 0,
           -1, 0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0,
            0, 1, 0,  0, 1, 0,  0, 1, 0,  0, 1, 0,
            0,-1, 0,  0,-1, 0,  0,-1, 0,  0,-1, 0,
        ];
        float[] uvs =
        [
            0, 1, 1, 1, 1, 0, 0, 0,
            0, 1, 1, 1, 1, 0, 0, 0,
            0, 1, 1, 1, 1, 0, 0, 0,
            0, 1, 1, 1, 1, 0, 0, 0,
            0, 1, 1, 1, 1, 0, 0, 0,
            0, 1, 1, 1, 1, 0, 0, 0,
        ];
        byte[] seed = SHA256.HashData(outputId.ToByteArray());
        float r0 = seed[0] / 255f, g0 = seed[1] / 255f, b0 = seed[2] / 255f;
        float r1 = seed[3] / 255f, g1 = seed[4] / 255f, b1 = seed[5] / 255f;
        float[] cols = new float[24 * 3];
        for (int i = 0; i < 24; i++)
        {
            float t = (i % 4) / 3f;
            cols[i * 3] = r0 * (1 - t) + r1 * t;
            cols[i * 3 + 1] = g0 * (1 - t) + g1 * t;
            cols[i * 3 + 2] = b0 * (1 - t) + b1 * t;
        }
        uint[] idx =
        [
             0, 1, 2,  0, 2, 3,
             4, 5, 6,  4, 6, 7,
             8, 9,10,  8,10,11,
            12,13,14, 12,14,15,
            16,17,18, 16,18,19,
            20,21,22, 20,22,23,
        ];

        int posLen = pos.Length * 4;
        int nrmLen = nrm.Length * 4;
        int uvLen = uvs.Length * 4;
        int colLen = cols.Length * 4;
        int idxLen = idx.Length * 4;
        int totalBin = posLen + nrmLen + uvLen + colLen + idxLen;

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            asset = new { version = "2.0", generator = "Apeiform simulation" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0 } } },
            nodes = new[] { new { mesh = 0 } },
            meshes = new[] { new { name = "SimulatedCube", primitives = new[] { new {
                attributes = new { POSITION = 0, NORMAL = 1, TEXCOORD_0 = 2, COLOR_0 = 3 },
                indices = 4,
                material = 0
            } } } },
            materials = new[] { new {
                name = "SimulatedMaterial",
                doubleSided = true,
                pbrMetallicRoughness = new {
                    baseColorFactor = new[] { 0.45f + r0 * 0.5f, 0.45f + g0 * 0.5f, 0.45f + b0 * 0.5f, 1f },
                    metallicFactor = 0.25f,
                    roughnessFactor = 0.45f
                }
            } },
            buffers = new[] { new { byteLength = totalBin } },
            bufferViews = new[] {
                new { buffer = 0, byteOffset = 0, byteLength = posLen, target = 34962 },
                new { buffer = 0, byteOffset = posLen, byteLength = nrmLen, target = 34962 },
                new { buffer = 0, byteOffset = posLen + nrmLen, byteLength = uvLen, target = 34962 },
                new { buffer = 0, byteOffset = posLen + nrmLen + uvLen, byteLength = colLen, target = 34962 },
                new { buffer = 0, byteOffset = posLen + nrmLen + uvLen + colLen, byteLength = idxLen, target = 34963 },
            },
            accessors = new object[] {
                new { bufferView = 0, componentType = 5126, count = 24, type = "VEC3", min = new[] { -h, -h, -h }, max = new[] { h, h, h } },
                new { bufferView = 1, componentType = 5126, count = 24, type = "VEC3" },
                new { bufferView = 2, componentType = 5126, count = 24, type = "VEC2" },
                new { bufferView = 3, componentType = 5126, count = 24, type = "VEC3" },
                new { bufferView = 4, componentType = 5125, count = 36, type = "SCALAR" },
            }
        });
        int jsonLength = (json.Length + 3) & ~3;
        using var writer = new BinaryWriter(destination, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write("glTF"u8);
        writer.Write(2);
        writer.Write(12 + 8 + jsonLength + 8 + totalBin);
        writer.Write(jsonLength);
        writer.Write("JSON"u8);
        writer.Write(json);
        for (int i = json.Length; i < jsonLength; i++) writer.Write((byte)0x20);
        writer.Write(totalBin);
        writer.Write("BIN\0"u8);
        foreach (float v in pos) writer.Write(v);
        foreach (float v in nrm) writer.Write(v);
        foreach (float v in uvs) writer.Write(v);
        foreach (float v in cols) writer.Write(v);
        foreach (uint v in idx) writer.Write(v);
    }
}
