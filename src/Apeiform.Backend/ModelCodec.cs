using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Apeiform.Contracts;

namespace Apeiform.Backend;

internal static partial class ModelCodec
{
    private const int MaxGeometryVertices = 2_000_000;
    private const int PreviewInlineLimit = 10 * 1024 * 1024;

    private sealed record ModelTexture(string Name, string MimeType, byte[] Bytes, int? Width, int? Height);

    private sealed record ModelMaterial(
        string Name,
        float[] BaseColor,
        float Metallic,
        float Roughness,
        float[] Emissive,
        int? BaseColorTexIndex,
        int? MetallicRoughnessTexIndex,
        int? NormalTexIndex,
        int? EmissiveTexIndex);

    private sealed class ModelMesh(
        string name,
        float[] positions,
        float[] normals,
        float[]? uvs,
        float[]? colors,
        uint[] indices,
        int materialIndex)
    {
        internal string Name { get; } = name;
        internal float[] Positions { get; set; } = positions;
        internal float[] Normals { get; set; } = normals;
        internal float[]? Uvs { get; } = uvs;
        internal float[]? Colors { get; } = colors;
        internal uint[] Indices { get; } = indices;
        internal int MaterialIndex { get; } = materialIndex;
    }

    private sealed class ModelScene(
        string sourceFormat,
        List<ModelMesh> meshes,
        List<ModelMaterial> materials,
        List<ModelTexture> textures,
        int nodeCount,
        int skinCount,
        int animationCount,
        int cameraCount,
        string coordinateSystem,
        bool previewSupported = true,
        string[]? extraNotes = null)
    {
        internal string SourceFormat { get; } = sourceFormat;
        internal List<ModelMesh> Meshes { get; } = meshes;
        internal List<ModelMaterial> Materials { get; } = materials;
        internal List<ModelTexture> Textures { get; } = textures;
        internal int NodeCount { get; } = nodeCount;
        internal int SkinCount { get; } = skinCount;
        internal int AnimationCount { get; } = animationCount;
        internal int CameraCount { get; } = cameraCount;
        internal string CoordinateSystem { get; } = coordinateSystem;
        internal bool PreviewSupported { get; } = previewSupported;
        internal string[] ExtraNotes { get; } = extraNotes ?? [];
    }

    internal static ModelInspectResult Inspect(byte[] bytes, string extension, AssetSnapshot asset)
    {
        ModelScene scene = Parse(bytes, extension, out _);
        return BuildInspectResult(scene, asset);
    }

    internal static ModelPreviewResult BuildPreview(byte[] bytes, string extension, AssetSnapshot asset)
    {
        ModelScene scene = Parse(bytes, extension, out bool isOriginalGlb);
        var inspect = BuildInspectResult(scene, asset);
        if (!scene.PreviewSupported)
            return new ModelPreviewResult(inspect);
        if (isOriginalGlb)
        {
            if (bytes.Length > PreviewInlineLimit)
                return new ModelPreviewResult(inspect, UseMediaUrl: true);
            return new ModelPreviewResult(inspect, PreviewGlbBase64: Convert.ToBase64String(bytes));
        }
        byte[] glb = WriteGlb(scene);
        if (glb.Length > PreviewInlineLimit)
            throw new BackendException("model-preview-too-large", "The converted preview geometry exceeds 10 MiB.");
        return new ModelPreviewResult(inspect, PreviewGlbBase64: Convert.ToBase64String(glb));
    }

    internal static (string Extension, byte[] Bytes, string[] Preserved, string[] Dropped, string[] Warnings) ConvertAsset(
        byte[] bytes,
        string extension,
        AssetSnapshot asset,
        string targetFormat,
        string dccPreset,
        bool allowLossy)
    {
        string target = NormalizeTargetFormat(targetFormat);
        string preset = NormalizeDccPreset(dccPreset);
        ModelScene scene = Parse(bytes, extension, out _);
        var support = EvaluateTargetSupport(scene).First(item => item.Format == target);
        if (!support.Supported)
            throw new BackendException("model-convert-unsupported", support.Reason ?? $"Local conversion from {scene.SourceFormat} to {target.ToUpperInvariant()} is not supported.");
        if (support.Lossy && !allowLossy)
        {
            throw new BackendException("model-convert-lossy",
                $"Converting {scene.SourceFormat.ToUpperInvariant()} to {target.ToUpperInvariant()} drops: {string.Join(", ", support.DroppedFeatures)}. Confirm lossy conversion to proceed.");
        }

        ApplyDccPreset(scene, preset);
        var warnings = new List<string>();
        if (preset != "apeiform")
            warnings.Add($"Applied DCC coordinate/unit preset: {preset}.");
        if (support.Lossy)
            warnings.Add($"Dropped non-target features: {string.Join(", ", support.DroppedFeatures)}.");

        byte[] output = target switch
        {
            "glb" => WriteGlb(scene),
            "obj" => WriteObj(scene),
            "usdz" => WriteUsdz(scene, Path.GetFileNameWithoutExtension(asset.Name)),
            "stl" => WriteStl(scene),
            _ => throw new BackendException("model-convert-unsupported", "Unsupported conversion target format."),
        };
        return ("." + target, output, support.PreservedFeatures, support.DroppedFeatures, [.. warnings]);
    }

    private static string NormalizeTargetFormat(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        "glb" or ".glb" => "glb",
        "obj" or ".obj" => "obj",
        "usdz" or ".usdz" => "usdz",
        "stl" or ".stl" => "stl",
        _ => throw new BackendException("model-convert-unsupported", "Choose GLB, OBJ, USDZ or STL as the local conversion target.")
    };

    private static string NormalizeDccPreset(string? preset) => preset?.Trim().ToLowerInvariant() switch
    {
        null or "" or "apeiform" => "apeiform",
        "blender" => "blender",
        "maya" => "maya",
        "3dsmax" => "3dsmax",
        "unreal" => "unreal",
        "unity" => "unity",
        _ => throw new BackendException("invalid-payload", "Unsupported DCC coordinate preset.")
    };

    private static void ApplyDccPreset(ModelScene scene, string preset)
    {
        float scale = preset is "maya" or "3dsmax" or "unreal" ? 100f : 1f;
        bool zUp = preset is "blender" or "3dsmax" or "unreal";
        if (scale == 1f && !zUp) return;

        foreach (var mesh in scene.Meshes)
        {
            float[] pos = mesh.Positions;
            float[] nrm = mesh.Normals;
            for (int i = 0; i + 2 < pos.Length; i += 3)
            {
                float x = pos[i] * scale;
                float y = pos[i + 1] * scale;
                float z = pos[i + 2] * scale;
                if (zUp)
                {
                    pos[i] = x;
                    pos[i + 1] = -z;
                    pos[i + 2] = y;
                }
                else
                {
                    pos[i] = x;
                    pos[i + 1] = y;
                    pos[i + 2] = z;
                }
            }
            for (int i = 0; i + 2 < nrm.Length; i += 3)
            {
                float nx = nrm[i], ny = nrm[i + 1], nz = nrm[i + 2];
                if (zUp) (ny, nz) = (-nz, ny);
                float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len > 1e-6f)
                {
                    nrm[i] = nx / len;
                    nrm[i + 1] = ny / len;
                    nrm[i + 2] = nz / len;
                }
            }
        }
    }

    private static ModelInspectResult BuildInspectResult(ModelScene scene, AssetSnapshot asset)
    {
        int vertices = scene.Meshes.Sum(m => m.Positions.Length / 3);
        int triangles = scene.Meshes.Sum(m => m.Indices.Length / 3);
        bool hasGeom = vertices > 0 && triangles > 0;
        bool hasUv = scene.Meshes.Any(m => m.Uvs is { Length: > 0 });
        bool hasNormals = scene.Meshes.Any(m => m.Normals.Length > 0);
        bool hasVertexColors = scene.Meshes.Any(m => m.Colors is { Length: > 0 });
        bool hasMaterials = scene.Materials.Count > 0;
        bool hasTextures = scene.Textures.Count > 0;

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        foreach (var mesh in scene.Meshes)
        {
            for (int i = 0; i + 2 < mesh.Positions.Length; i += 3)
            {
                double x = mesh.Positions[i], y = mesh.Positions[i + 1], z = mesh.Positions[i + 2];
                if (x < minX) minX = x; if (y < minY) minY = y; if (z < minZ) minZ = z;
                if (x > maxX) maxX = x; if (y > maxY) maxY = y; if (z > maxZ) maxZ = z;
            }
        }
        double[] bMin = double.IsFinite(minX) ? [minX, minY, minZ] : [0, 0, 0];
        double[] bMax = double.IsFinite(maxX) ? [maxX, maxY, maxZ] : [0, 0, 0];

        var caps = new ModelCapabilities(
            hasGeom,
            hasUv,
            hasNormals,
            hasVertexColors,
            hasMaterials,
            hasTextures,
            scene.NodeCount > 1,
            scene.SkinCount > 0,
            scene.AnimationCount > 0,
            scene.CameraCount > 0);

        var mats = scene.Materials.Select(m => new ModelMaterialInfo(
            m.Name,
            m.BaseColor,
            m.Metallic,
            m.Roughness,
            m.BaseColorTexIndex is not null,
            m.MetallicRoughnessTexIndex is not null,
            m.NormalTexIndex is not null,
            m.EmissiveTexIndex is not null)).ToArray();

        var texs = scene.Textures.Select(t => new ModelTextureInfo(t.Name, t.MimeType, t.Width, t.Height, t.Bytes.Length)).ToArray();
        var support = EvaluateTargetSupport(scene);

        return new ModelInspectResult(
            asset.AssetId,
            asset.Name,
            scene.SourceFormat,
            asset.SizeBytes,
            scene.PreviewSupported,
            scene.Meshes.Count,
            vertices,
            triangles,
            scene.NodeCount,
            scene.Materials.Count,
            scene.Textures.Count,
            scene.SkinCount,
            scene.AnimationCount,
            scene.CameraCount,
            bMin,
            bMax,
            scene.CoordinateSystem,
            caps,
            mats,
            texs,
            support,
            scene.ExtraNotes);
    }

    private static ModelConversionSupport[] EvaluateTargetSupport(ModelScene scene)
    {
        if (!scene.PreviewSupported)
        {
            string reason = scene.ExtraNotes.FirstOrDefault() ??
                $"Format '{scene.SourceFormat.ToUpperInvariant()}' cannot be parsed locally without an external vendor converter.";
            return
            [
                new("glb", false, false, [], [], reason),
                new("obj", false, false, [], [], reason),
                new("usdz", false, false, [], [], reason),
                new("stl", false, false, [], [], reason),
            ];
        }

        bool hasUv = scene.Meshes.Any(m => m.Uvs is { Length: > 0 });
        bool hasNormals = scene.Meshes.Any(m => m.Normals.Length > 0);
        bool hasVertexColors = scene.Meshes.Any(m => m.Colors is { Length: > 0 });
        bool hasMaterials = scene.Materials.Count > 0;
        bool hasTextures = scene.Textures.Count > 0;
        bool hasSkeleton = scene.SkinCount > 0;
        bool hasAnim = scene.AnimationCount > 0;
        bool hasCam = scene.CameraCount > 0;
        bool hasHierarchy = scene.NodeCount > 1;

        var glbPreserved = new List<string> { "Geometry" };
        var glbDropped = new List<string>();
        if (hasNormals) glbPreserved.Add("Normals");
        if (hasUv) glbPreserved.Add("UV");
        if (hasVertexColors) glbPreserved.Add("VertexColors");
        if (hasMaterials) glbPreserved.Add("Materials");
        if (hasTextures) glbPreserved.Add("Textures");
        if (hasHierarchy) glbDropped.Add("Hierarchy");
        if (hasSkeleton) glbDropped.Add("Skeleton");
        if (hasAnim) glbDropped.Add("Animations");
        if (hasCam) glbDropped.Add("Cameras");

        var objPreserved = new List<string> { "Geometry" };
        var objDropped = new List<string>();
        if (hasNormals) objPreserved.Add("Normals");
        if (hasUv) objPreserved.Add("UV");
        if (hasMaterials) objPreserved.Add("MaterialGroups");
        if (hasVertexColors) objDropped.Add("VertexColors");
        if (hasTextures) objDropped.Add("EmbeddedTextures");
        if (hasHierarchy) objDropped.Add("Hierarchy");
        if (hasSkeleton) objDropped.Add("Skeleton");
        if (hasAnim) objDropped.Add("Animations");
        if (hasCam) objDropped.Add("Cameras");

        var usdzPreserved = new List<string> { "Geometry" };
        var usdzDropped = new List<string>();
        if (hasNormals) usdzPreserved.Add("Normals");
        if (hasUv) usdzPreserved.Add("UV");
        if (hasVertexColors) usdzDropped.Add("VertexColors");
        if (hasMaterials) usdzDropped.Add("PBRMaterials");
        if (hasTextures) usdzDropped.Add("Textures");
        if (hasHierarchy) usdzDropped.Add("Hierarchy");
        if (hasSkeleton) usdzDropped.Add("Skeleton");
        if (hasAnim) usdzDropped.Add("Animations");
        if (hasCam) usdzDropped.Add("Cameras");

        var stlPreserved = new List<string> { "Geometry", "FaceNormals" };
        var stlDropped = new List<string>();
        if (hasUv) stlDropped.Add("UV");
        if (hasVertexColors) stlDropped.Add("VertexColors");
        if (hasMaterials) stlDropped.Add("Materials");
        if (hasTextures) stlDropped.Add("Textures");
        if (hasHierarchy) stlDropped.Add("Hierarchy");
        if (hasSkeleton) stlDropped.Add("Skeleton");
        if (hasAnim) stlDropped.Add("Animations");
        if (hasCam) stlDropped.Add("Cameras");

        return
        [
            new("glb", true, glbDropped.Count > 0, [.. glbPreserved], [.. glbDropped]),
            new("obj", true, objDropped.Count > 0, [.. objPreserved], [.. objDropped]),
            new("usdz", true, usdzDropped.Count > 0, [.. usdzPreserved], [.. usdzDropped]),
            new("stl", true, stlDropped.Count > 0, [.. stlPreserved], [.. stlDropped]),
        ];
    }

    private static ModelScene Parse(byte[] bytes, string extension, out bool isOriginalGlb)
    {
        isOriginalGlb = false;
        string ext = extension.Trim().ToLowerInvariant();
        switch (ext)
        {
            case ".glb":
                isOriginalGlb = true;
                return ParseGlb(bytes);
            case ".gltf":
                return ParseGltfEmbedded(bytes);
            case ".obj":
                return ParseObj(bytes);
            case ".stl":
                return ParseStl(bytes);
            case ".usdz":
                return ParseUsdz(bytes);
            case ".usda":
                return ParseUsda(bytes);
            case ".fbx":
            case ".usd":
            case ".usdc":
            case ".3mf":
                return InspectMetadataOnly(bytes, ext);
            default:
                throw new BackendException("model-convert-unsupported", $"Format '{ext}' is not supported by the local 3D parser.");
        }
    }

    private static ModelScene InspectMetadataOnly(byte[] bytes, string ext)
    {
        string note;
        if (ext == ".fbx")
        {
            bool binary = bytes.Length >= 27 && Encoding.ASCII.GetString(bytes, 0, 18) == "Kaydara FBX Binary";
            uint version = binary ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(23, 4)) : 0;
            note = binary
                ? $"Kaydara FBX Binary (v{version / 1000.0:0.0}) requires an external converter or manual vendor conversion node."
                : "ASCII FBX requires an external converter or manual vendor conversion node.";
        }
        else if (ext == ".usdc" || (ext == ".usd" && bytes.AsSpan().StartsWith("PXR-USDC"u8)))
        {
            note = "Binary Crate (PXR-USDC) cannot be decoded locally without OpenUSD; use a manual vendor conversion node.";
        }
        else if (ext == ".usd")
        {
            return ParseUsda(bytes);
        }
        else
        {
            note = $"Format '{ext}' cannot be decoded locally; use a manual vendor conversion node.";
        }
        return new ModelScene(ext.TrimStart('.'), [], [], [], 0, 0, 0, 0, "External / Unparsed", previewSupported: false, [note]);
    }

    private static ModelScene ParseGlb(byte[] bytes)
    {
        if (bytes.Length < 20 || BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4)) != 0x46546C67u)
            throw new BackendException("model-convert-unsupported", "Invalid GLB 2.0 header.");
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        if (version != 2)
            throw new BackendException("model-convert-unsupported", $"Unsupported GLB version {version}.");

        int offset = 12;
        byte[]? jsonChunk = null;
        byte[]? binChunk = null;
        while (offset + 8 <= bytes.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
            offset += 8;
            if (len > (uint)(bytes.Length - offset))
                throw new BackendException("model-convert-unsupported", "Truncated GLB chunk.");
            if (type == 0x4E4F534Au && jsonChunk is null)
                jsonChunk = bytes.AsSpan(offset, (int)len).ToArray();
            else if (type == 0x004E4942u && binChunk is null)
                binChunk = bytes.AsSpan(offset, (int)len).ToArray();
            offset += (int)len;
        }
        if (jsonChunk is null)
            throw new BackendException("model-convert-unsupported", "GLB has no JSON chunk.");
        JsonObject doc;
        try { doc = JsonNode.Parse(jsonChunk) as JsonObject ?? throw new JsonException(); }
        catch (JsonException) { throw new BackendException("model-convert-unsupported", "GLB JSON chunk is malformed."); }
        return ParseGltfDocument(doc, binChunk ?? [], "glb");
    }

    private static ModelScene ParseGltfEmbedded(byte[] bytes)
    {
        JsonObject doc;
        try { doc = JsonNode.Parse(bytes) as JsonObject ?? throw new JsonException(); }
        catch (JsonException) { throw new BackendException("model-convert-unsupported", "glTF JSON is malformed."); }

        byte[] bin = [];
        if (doc["buffers"] is JsonArray buffers && buffers.Count > 0 &&
            ProviderHttp.String(buffers[0]?["uri"]) is { } uri &&
            uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            int comma = uri.IndexOf(',');
            if (comma > 0) bin = Convert.FromBase64String(uri[(comma + 1)..]);
        }
        else if (doc["buffers"] is JsonArray bArr && bArr.Count > 0 && ProviderHttp.String(bArr[0]?["uri"]) is not null)
        {
            throw new BackendException("model-convert-unsupported", "External .gltf binary/texture URIs are not self-contained; import a packed .glb.");
        }
        return ParseGltfDocument(doc, bin, "gltf");
    }

    private static ModelScene ParseGltfDocument(JsonObject doc, byte[] binChunk, string sourceFormat)
    {
        if (doc["extensionsRequired"] is JsonArray reqExt && reqExt.Select(ProviderHttp.String)
            .Any(e => e is "KHR_draco_mesh_compression" or "EXT_meshopt_compression"))
        {
            throw new BackendException("model-convert-unsupported", "Compressed glTF/GLB (Draco/Meshopt) is not supported locally.");
        }

        var bufferViews = doc["bufferViews"] as JsonArray ?? [];
        var accessors = doc["accessors"] as JsonArray ?? [];
        var images = doc["images"] as JsonArray ?? [];
        var texturesJson = doc["textures"] as JsonArray ?? [];
        var materialsJson = doc["materials"] as JsonArray ?? [];
        var meshesJson = doc["meshes"] as JsonArray ?? [];
        var nodesJson = doc["nodes"] as JsonArray ?? [];
        var scenesJson = doc["scenes"] as JsonArray ?? [];
        var skinsJson = doc["skins"] as JsonArray ?? [];
        var animsJson = doc["animations"] as JsonArray ?? [];
        var camsJson = doc["cameras"] as JsonArray ?? [];

        ReadOnlySpan<byte> ViewBytes(int viewIdx)
        {
            if (viewIdx < 0 || viewIdx >= bufferViews.Count || bufferViews[viewIdx] is not JsonObject bv)
                throw new BackendException("model-convert-unsupported", "Invalid glTF bufferView reference.");
            int bo = bv["byteOffset"]?.GetValue<int>() ?? 0;
            int bl = bv["byteLength"]?.GetValue<int>() ?? 0;
            if (bo < 0 || bl < 0 || bo + bl > binChunk.Length)
                throw new BackendException("model-convert-unsupported", "glTF bufferView exceeds binary buffer length.");
            return binChunk.AsSpan(bo, bl);
        }

        var textures = new List<ModelTexture>();
        var imageToTextureIndex = new Dictionary<int, int>();
        for (int ti = 0; ti < texturesJson.Count; ti++)
        {
            int? src = texturesJson[ti]?["source"]?.GetValue<int>();
            if (src is not int imgIdx || imgIdx < 0 || imgIdx >= images.Count || images[imgIdx] is not JsonObject imgObj) continue;
            if (imageToTextureIndex.ContainsKey(imgIdx)) continue;
            byte[] imgBytes;
            string mime = ProviderHttp.String(imgObj["mimeType"]) ?? "image/png";
            if (imgObj["bufferView"]?.GetValue<int>() is int bvIdx)
            {
                imgBytes = ViewBytes(bvIdx).ToArray();
            }
            else if (ProviderHttp.String(imgObj["uri"]) is { } uri && uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = uri.IndexOf(',');
                if (comma < 0) continue;
                imgBytes = Convert.FromBase64String(uri[(comma + 1)..]);
                if (uri.Contains("image/jpeg", StringComparison.OrdinalIgnoreCase)) mime = "image/jpeg";
            }
            else continue;
            string imgName = ProviderHttp.String(imgObj["name"]) ?? $"texture_{textures.Count}";
            var (tw, th) = ProbeImageDimensions(imgBytes, mime);
            imageToTextureIndex[imgIdx] = textures.Count;
            textures.Add(new ModelTexture(imgName, mime, imgBytes, tw, th));
        }

        int? TexIndex(JsonNode? texInfo)
        {
            int? ti = texInfo?["index"]?.GetValue<int>();
            if (ti is null || ti < 0 || ti >= texturesJson.Count) return null;
            int? src = texturesJson[ti.Value]?["source"]?.GetValue<int>();
            return src is int idx && imageToTextureIndex.TryGetValue(idx, out int mapped) ? mapped : null;
        }

        var materials = new List<ModelMaterial>();
        for (int mi = 0; mi < materialsJson.Count; mi++)
        {
            if (materialsJson[mi] is not JsonObject matObj) continue;
            var pbr = matObj["pbrMetallicRoughness"] as JsonObject;
            float[] baseColor = ReadVec4(pbr?["baseColorFactor"], [1f, 1f, 1f, 1f]);
            float metallic = pbr?["metallicFactor"]?.GetValue<float>() ?? 1f;
            float roughness = pbr?["roughnessFactor"]?.GetValue<float>() ?? 1f;
            float[] emissive = ReadVec3(matObj["emissiveFactor"], [0f, 0f, 0f]);
            string matName = SanitizeName(ProviderHttp.String(matObj["name"]) ?? $"material_{mi}", $"material_{mi}");
            materials.Add(new ModelMaterial(
                matName,
                baseColor,
                metallic,
                roughness,
                emissive,
                TexIndex(pbr?["baseColorTexture"]),
                TexIndex(pbr?["metallicRoughnessTexture"]),
                TexIndex(matObj["normalTexture"]),
                TexIndex(matObj["emissiveTexture"])));
        }
        if (materials.Count == 0)
            materials.Add(new ModelMaterial("default", [0.8f, 0.8f, 0.8f, 1f], 0f, 0.8f, [0f, 0f, 0f], null, null, null, null));

        // Traverse scene hierarchy to gather mesh transforms
        var meshInstances = new List<(int MeshIndex, Matrix4x4 Transform)>();
        void VisitNode(int nodeIdx, Matrix4x4 parent)
        {
            if (nodeIdx < 0 || nodeIdx >= nodesJson.Count || nodesJson[nodeIdx] is not JsonObject nodeObj) return;
            Matrix4x4 local = ReadNodeMatrix(nodeObj);
            Matrix4x4 world = local * parent;
            if (nodeObj["mesh"]?.GetValue<int>() is int meshIdx)
                meshInstances.Add((meshIdx, world));
            if (nodeObj["children"] is JsonArray children)
                foreach (var c in children)
                    if (c?.GetValue<int>() is int cid) VisitNode(cid, world);
        }

        if (scenesJson.Count > 0)
        {
            int sceneIdx = doc["scene"]?.GetValue<int>() ?? 0;
            if (sceneIdx >= 0 && sceneIdx < scenesJson.Count && scenesJson[sceneIdx]?["nodes"] is JsonArray roots)
                foreach (var r in roots)
                    if (r?.GetValue<int>() is int rid) VisitNode(rid, Matrix4x4.Identity);
        }
        if (meshInstances.Count == 0 && meshesJson.Count > 0)
        {
            for (int m = 0; m < meshesJson.Count; m++) meshInstances.Add((m, Matrix4x4.Identity));
        }

        var meshes = new List<ModelMesh>();
        int totalVertices = 0;
        foreach (var (meshIdx, world) in meshInstances)
        {
            if (meshIdx < 0 || meshIdx >= meshesJson.Count || meshesJson[meshIdx] is not JsonObject meshObj) continue;
            string meshName = ProviderHttp.String(meshObj["name"]) ?? $"mesh_{meshes.Count}";
            if (meshObj["primitives"] is not JsonArray prims) continue;

            Matrix4x4.Invert(world, out Matrix4x4 invWorld);
            Matrix4x4 normalMat = Matrix4x4.Transpose(invWorld);

            foreach (var pNode in prims)
            {
                if (pNode is not JsonObject prim) continue;
                int mode = prim["mode"]?.GetValue<int>() ?? 4;
                if (mode != 4 || prim["attributes"] is not JsonObject attrs || attrs["POSITION"]?.GetValue<int>() is not int posAccIdx)
                    continue;
                if (prim["extensions"] is JsonObject pExt && (pExt.ContainsKey("KHR_draco_mesh_compression") || pExt.ContainsKey("EXT_meshopt_compression")))
                    throw new BackendException("model-convert-unsupported", "Compressed mesh primitives are not supported locally.");

                float[] pos = ReadFloatAccessor(accessors, bufferViews, binChunk, posAccIdx, 3);
                int vCount = pos.Length / 3;
                if (vCount == 0 || (totalVertices += vCount) > MaxGeometryVertices)
                    throw new BackendException("model-convert-unsupported", "Model vertex count exceeds 2,000,000 limit or is empty.");

                float[]? uvs = attrs["TEXCOORD_0"]?.GetValue<int>() is int uvIdx ? ReadFloatAccessor(accessors, bufferViews, binChunk, uvIdx, 2) : null;
                float[]? colors = attrs["COLOR_0"]?.GetValue<int>() is int colIdx ? ReadColorAccessor(accessors, bufferViews, binChunk, colIdx) : null;
                uint[] indices = prim["indices"]?.GetValue<int>() is int idxAcc
                    ? ReadIndexAccessor(accessors, bufferViews, binChunk, idxAcc)
                    : Enumerable.Range(0, vCount).Select(i => (uint)i).ToArray();

                if (indices.Length < 3 || indices.Any(ix => ix >= (uint)vCount))
                    throw new BackendException("model-convert-unsupported", "Model contains invalid triangle indices.");

                float[]? normals = attrs["NORMAL"]?.GetValue<int>() is int nrmIdx ? ReadFloatAccessor(accessors, bufferViews, binChunk, nrmIdx, 3) : null;
                if (normals is null || normals.Length != pos.Length)
                    normals = ComputeNormals(pos, indices);

                if (world != Matrix4x4.Identity)
                {
                    for (int i = 0; i < vCount; i++)
                    {
                        var v = Vector3.Transform(new Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]), world);
                        pos[i * 3] = v.X; pos[i * 3 + 1] = v.Y; pos[i * 3 + 2] = v.Z;
                        var n = Vector3.TransformNormal(new Vector3(normals[i * 3], normals[i * 3 + 1], normals[i * 3 + 2]), normalMat);
                        float len = n.Length();
                        if (len > 1e-6f) n /= len;
                        normals[i * 3] = n.X; normals[i * 3 + 1] = n.Y; normals[i * 3 + 2] = n.Z;
                    }
                }

                int matIndex = prim["material"]?.GetValue<int>() ?? 0;
                if (matIndex < 0 || matIndex >= materials.Count) matIndex = 0;
                meshes.Add(new ModelMesh(meshName, pos, normals, uvs, colors, indices, matIndex));
            }
        }

        return new ModelScene(
            sourceFormat,
            meshes,
            materials,
            textures,
            nodesJson.Count,
            skinsJson.Count,
            animsJson.Count,
            camsJson.Count,
            "Y-up Right-Handed (Meters)");
    }

    private static float[] ReadFloatAccessor(JsonArray accessors, JsonArray bufferViews, byte[] binChunk, int accIdx, int components)
    {
        if (accIdx < 0 || accIdx >= accessors.Count || accessors[accIdx] is not JsonObject acc)
            throw new BackendException("model-convert-unsupported", "Invalid accessor index.");
        int count = acc["count"]?.GetValue<int>() ?? 0;
        int compType = acc["componentType"]?.GetValue<int>() ?? 5126;
        bool normalized = acc["normalized"]?.GetValue<bool>() ?? false;
        int accOffset = acc["byteOffset"]?.GetValue<int>() ?? 0;
        if (acc["bufferView"]?.GetValue<int>() is not int bvIdx || bvIdx < 0 || bvIdx >= bufferViews.Count || bufferViews[bvIdx] is not JsonObject bv)
            return new float[count * components];

        int bvOffset = bv["byteOffset"]?.GetValue<int>() ?? 0;
        int compBytes = compType switch { 5126 => 4, 5123 or 5122 => 2, 5121 or 5120 => 1, _ => 4 };
        int defaultStride = compBytes * components;
        int stride = bv["byteStride"]?.GetValue<int>() ?? defaultStride;
        int start = bvOffset + accOffset;
        if (start < 0 || (count > 0 && start + (count - 1) * stride + defaultStride > binChunk.Length))
            throw new BackendException("model-convert-unsupported", "Accessor exceeds binary buffer bounds.");

        var result = new float[count * components];
        var span = binChunk.AsSpan();
        for (int i = 0; i < count; i++)
        {
            int elem = start + i * stride;
            for (int c = 0; c < components; c++)
            {
                int off = elem + c * compBytes;
                result[i * components + c] = compType switch
                {
                    5126 => BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off, 4)),
                    5123 => normalized ? BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(off, 2)) / 65535f : BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(off, 2)),
                    5122 => normalized ? Math.Max(-1f, BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off, 2)) / 32767f) : BinaryPrimitives.ReadInt16LittleEndian(span.Slice(off, 2)),
                    5121 => normalized ? span[off] / 255f : span[off],
                    5120 => normalized ? Math.Max(-1f, unchecked((sbyte)span[off]) / 127f) : unchecked((sbyte)span[off]),
                    _ => 0f
                };
            }
        }
        return result;
    }

    private static float[] ReadColorAccessor(JsonArray accessors, JsonArray bufferViews, byte[] binChunk, int accIdx)
    {
        if (accIdx < 0 || accIdx >= accessors.Count || accessors[accIdx] is not JsonObject acc) return [];
        string? type = ProviderHttp.String(acc["type"]);
        int comps = type == "VEC4" ? 4 : 3;
        float[] raw = ReadFloatAccessor(accessors, bufferViews, binChunk, accIdx, comps);
        if (comps == 3) return raw;
        int count = raw.Length / 4;
        var rgb = new float[count * 3];
        for (int i = 0; i < count; i++)
        {
            rgb[i * 3] = raw[i * 4];
            rgb[i * 3 + 1] = raw[i * 4 + 1];
            rgb[i * 3 + 2] = raw[i * 4 + 2];
        }
        return rgb;
    }

    private static uint[] ReadIndexAccessor(JsonArray accessors, JsonArray bufferViews, byte[] binChunk, int accIdx)
    {
        if (accIdx < 0 || accIdx >= accessors.Count || accessors[accIdx] is not JsonObject acc)
            throw new BackendException("model-convert-unsupported", "Invalid index accessor.");
        int count = acc["count"]?.GetValue<int>() ?? 0;
        int compType = acc["componentType"]?.GetValue<int>() ?? 5123;
        int accOffset = acc["byteOffset"]?.GetValue<int>() ?? 0;
        int bvIdx = acc["bufferView"]?.GetValue<int>() ?? -1;
        if (bvIdx < 0 || bvIdx >= bufferViews.Count || bufferViews[bvIdx] is not JsonObject bv)
            throw new BackendException("model-convert-unsupported", "Missing index bufferView.");
        int bvOffset = bv["byteOffset"]?.GetValue<int>() ?? 0;
        int compBytes = compType switch { 5125 => 4, 5123 => 2, 5121 => 1, _ => throw new BackendException("model-convert-unsupported", "Unsupported index componentType.") };
        int stride = bv["byteStride"]?.GetValue<int>() ?? compBytes;
        int start = bvOffset + accOffset;
        if (start < 0 || (count > 0 && start + (count - 1) * stride + compBytes > binChunk.Length))
            throw new BackendException("model-convert-unsupported", "Index accessor out of bounds.");

        var indices = new uint[count];
        var span = binChunk.AsSpan();
        for (int i = 0; i < count; i++)
        {
            int off = start + i * stride;
            indices[i] = compType switch
            {
                5125 => BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(off, 4)),
                5123 => BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(off, 2)),
                5121 => span[off],
                _ => 0u
            };
        }
        return indices;
    }

    private static Matrix4x4 ReadNodeMatrix(JsonObject nodeObj)
    {
        if (nodeObj["matrix"] is JsonArray m && m.Count == 16)
        {
            float[] v = m.Select(item => item?.GetValue<float>() ?? 0f).ToArray();
            return new Matrix4x4(
                v[0], v[1], v[2], v[3],
                v[4], v[5], v[6], v[7],
                v[8], v[9], v[10], v[11],
                v[12], v[13], v[14], v[15]);
        }
        var t = nodeObj["translation"] is JsonArray ta && ta.Count == 3
            ? new Vector3(ta[0]!.GetValue<float>(), ta[1]!.GetValue<float>(), ta[2]!.GetValue<float>())
            : Vector3.Zero;
        var r = nodeObj["rotation"] is JsonArray ra && ra.Count == 4
            ? new Quaternion(ra[0]!.GetValue<float>(), ra[1]!.GetValue<float>(), ra[2]!.GetValue<float>(), ra[3]!.GetValue<float>())
            : Quaternion.Identity;
        var s = nodeObj["scale"] is JsonArray sa && sa.Count == 3
            ? new Vector3(sa[0]!.GetValue<float>(), sa[1]!.GetValue<float>(), sa[2]!.GetValue<float>())
            : Vector3.One;
        return Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(t);
    }

    private static float[] ReadVec3(JsonNode? node, float[] fallback) =>
        node is JsonArray a && a.Count >= 3 ? [a[0]!.GetValue<float>(), a[1]!.GetValue<float>(), a[2]!.GetValue<float>()] : fallback;

    private static float[] ReadVec4(JsonNode? node, float[] fallback) =>
        node is JsonArray a && a.Count >= 4 ? [a[0]!.GetValue<float>(), a[1]!.GetValue<float>(), a[2]!.GetValue<float>(), a[3]!.GetValue<float>()] : fallback;

    private static ModelScene ParseObj(byte[] bytes)
    {
        string text = Encoding.UTF8.GetString(bytes);
        var positions = new List<Vector3>();
        var uvs = new List<Vector2>();
        var normals = new List<Vector3>();
        var materialNames = new Dictionary<string, int>(StringComparer.Ordinal);
        var materials = new List<ModelMaterial>();
        var groups = new Dictionary<int, (List<float> Pos, List<float> Nrm, List<float> Uv, List<uint> Idx, bool HasNrm, bool HasUv)>();

        int EnsureMaterial(string name)
        {
            if (materialNames.TryGetValue(name, out int idx)) return idx;
            idx = materials.Count;
            materialNames[name] = idx;
            materials.Add(new ModelMaterial(name, [0.82f, 0.82f, 0.82f, 1f], 0f, 0.85f, [0f, 0f, 0f], null, null, null, null));
            groups[idx] = ([], [], [], [], true, true);
            return idx;
        }

        int currentMat = EnsureMaterial("default");

        foreach (string rawLine in text.Split('\n'))
        {
            int comment = rawLine.IndexOf('#');
            string line = (comment >= 0 ? rawLine[..comment] : rawLine).Trim();
            if (line.Length == 0) continue;
            string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;

            switch (parts[0])
            {
                case "v" when parts.Length >= 4:
                    positions.Add(new Vector3(F(parts[1]), F(parts[2]), F(parts[3])));
                    break;
                case "vt" when parts.Length >= 3:
                    // Flip bottom-left OBJ UV V coordinate to top-left glTF convention.
                    uvs.Add(new Vector2(F(parts[1]), 1f - F(parts[2])));
                    break;
                case "vn" when parts.Length >= 4:
                    normals.Add(Vector3.Normalize(new Vector3(F(parts[1]), F(parts[2]), F(parts[3]))));
                    break;
                case "usemtl" when parts.Length >= 2:
                    currentMat = EnsureMaterial(parts[1]);
                    break;
                case "f" when parts.Length >= 4:
                {
                    var grp = groups[currentMat];
                    var corners = new (int V, int T, int N)[parts.Length - 1];
                    for (int i = 1; i < parts.Length; i++)
                    {
                        string[] sub = parts[i].Split('/');
                        int vi = ObjIdx(sub[0], positions.Count);
                        int ti = sub.Length > 1 && sub[1].Length > 0 ? ObjIdx(sub[1], uvs.Count) : -1;
                        int ni = sub.Length > 2 && sub[2].Length > 0 ? ObjIdx(sub[2], normals.Count) : -1;
                        if (ti < 0) grp.HasUv = false;
                        if (ni < 0) grp.HasNrm = false;
                        corners[i - 1] = (vi, ti, ni);
                    }
                    groups[currentMat] = grp;

                    for (int tri = 1; tri + 1 < corners.Length; tri++)
                    {
                        foreach (var c in new[] { corners[0], corners[tri], corners[tri + 1] })
                        {
                            uint nextIdx = (uint)(grp.Pos.Count / 3);
                            var p = positions[c.V];
                            grp.Pos.Add(p.X); grp.Pos.Add(p.Y); grp.Pos.Add(p.Z);
                            if (c.T >= 0) { var t = uvs[c.T]; grp.Uv.Add(t.X); grp.Uv.Add(t.Y); }
                            if (c.N >= 0) { var n = normals[c.N]; grp.Nrm.Add(n.X); grp.Nrm.Add(n.Y); grp.Nrm.Add(n.Z); }
                            grp.Idx.Add(nextIdx);
                        }
                    }
                    break;
                }
            }
        }

        var meshes = new List<ModelMesh>();
        foreach (var (matIdx, grp) in groups)
        {
            if (grp.Idx.Count == 0) continue;
            float[] posArr = [.. grp.Pos];
            uint[] idxArr = [.. grp.Idx];
            float[] nrmArr = grp.HasNrm && grp.Nrm.Count == posArr.Length ? [.. grp.Nrm] : ComputeNormals(posArr, idxArr);
            float[]? uvArr = grp.HasUv && grp.Uv.Count == (posArr.Length / 3) * 2 ? [.. grp.Uv] : null;
            meshes.Add(new ModelMesh(materials[matIdx].Name, posArr, nrmArr, uvArr, null, idxArr, matIdx));
        }

        if (meshes.Count == 0)
            throw new BackendException("model-convert-unsupported", "The OBJ file contains no triangle faces.");
        return new ModelScene("obj", meshes, materials, [], 1, 0, 0, 0, "Y-up Right-Handed (Meters)");
    }

    private static int ObjIdx(string token, int count)
    {
        if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int raw) || raw == 0)
            throw new BackendException("model-convert-unsupported", "Invalid OBJ vertex index.");
        int idx = raw > 0 ? raw - 1 : count + raw;
        if (idx < 0 || idx >= count)
            throw new BackendException("model-convert-unsupported", "OBJ vertex index out of bounds.");
        return idx;
    }

    private static float F(string s) => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static ModelScene ParseStl(byte[] bytes)
    {
        var pos = new List<float>();
        var nrm = new List<float>();
        var idx = new List<uint>();

        bool looksAscii = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 128))
            .TrimStart('\uFEFF', ' ', '\t', '\r', '\n').StartsWith("solid", StringComparison.OrdinalIgnoreCase);
        bool matchesBinarySize = bytes.Length >= 84 &&
            bytes.Length == 84L + 50L * BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(80, 4));

        if (!looksAscii || matchesBinarySize)
        {
            if (bytes.Length < 84) throw new BackendException("model-convert-unsupported", "Invalid STL file.");
            uint triCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(80, 4));
            if (bytes.Length < 84L + 50L * triCount || triCount * 3 > MaxGeometryVertices)
                throw new BackendException("model-convert-unsupported", "Invalid binary STL triangle count.");
            var span = bytes.AsSpan();
            for (uint t = 0; t < triCount; t++)
            {
                int off = 84 + (int)t * 50;
                float nx = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off, 4));
                float ny = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 4, 4));
                float nz = BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 8, 4));
                var v0 = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 12, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 16, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 20, 4)));
                var v1 = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 24, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 28, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 32, 4)));
                var v2 = new Vector3(BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 36, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 40, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(span.Slice(off + 44, 4)));
                var fn = new Vector3(nx, ny, nz);
                if (fn.LengthSquared() < 1e-8f) fn = Vector3.Cross(v1 - v0, v2 - v0);
                if (fn.LengthSquared() > 1e-12f) fn = Vector3.Normalize(fn);
                else fn = Vector3.UnitY;
                uint baseIdx = (uint)(pos.Count / 3);
                foreach (var v in new[] { v0, v1, v2 })
                {
                    pos.Add(v.X); pos.Add(v.Y); pos.Add(v.Z);
                    nrm.Add(fn.X); nrm.Add(fn.Y); nrm.Add(fn.Z);
                }
                idx.Add(baseIdx); idx.Add(baseIdx + 1); idx.Add(baseIdx + 2);
            }
        }
        else
        {
            string text = Encoding.UTF8.GetString(bytes);
            var verts = new List<Vector3>(3);
            Vector3 curNormal = Vector3.UnitY;
            foreach (string rawLine in text.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("facet normal", StringComparison.OrdinalIgnoreCase))
                {
                    string[] p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length >= 5) curNormal = new Vector3(F(p[2]), F(p[3]), F(p[4]));
                    verts.Clear();
                }
                else if (line.StartsWith("vertex", StringComparison.OrdinalIgnoreCase))
                {
                    string[] p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length >= 4) verts.Add(new Vector3(F(p[1]), F(p[2]), F(p[3])));
                }
                else if (line.StartsWith("endfacet", StringComparison.OrdinalIgnoreCase) && verts.Count == 3)
                {
                    var fn = curNormal.LengthSquared() > 1e-8f ? Vector3.Normalize(curNormal) : Vector3.Cross(verts[1] - verts[0], verts[2] - verts[0]);
                    if (fn.LengthSquared() > 1e-12f) fn = Vector3.Normalize(fn); else fn = Vector3.UnitY;
                    uint baseIdx = (uint)(pos.Count / 3);
                    foreach (var v in verts) { pos.Add(v.X); pos.Add(v.Y); pos.Add(v.Z); nrm.Add(fn.X); nrm.Add(fn.Y); nrm.Add(fn.Z); }
                    idx.Add(baseIdx); idx.Add(baseIdx + 1); idx.Add(baseIdx + 2);
                }
            }
        }

        if (idx.Count == 0)
            throw new BackendException("model-convert-unsupported", "The STL file contains no triangles.");
        return new ModelScene(
            "stl",
            [new ModelMesh("stl_mesh", [.. pos], [.. nrm], null, null, [.. idx], 0)],
            [new ModelMaterial("default", [0.8f, 0.8f, 0.8f, 1f], 0f, 0.7f, [0f, 0f, 0f], null, null, null, null)],
            [], 1, 0, 0, 0, "Z-up Right-Handed");
    }

    private static ModelScene ParseUsdz(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var usdaEntry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".usda", StringComparison.OrdinalIgnoreCase));
        if (usdaEntry is null)
        {
            if (zip.Entries.Any(e => e.FullName.EndsWith(".usdc", StringComparison.OrdinalIgnoreCase)))
                throw new BackendException("model-convert-unsupported", "USDZ contains binary Crate (.usdc) layers which require an external converter.");
            throw new BackendException("model-convert-unsupported", "USDZ contains no readable .usda geometry layer.");
        }
        using var entryStream = usdaEntry.Open();
        using var copy = new MemoryStream();
        entryStream.CopyTo(copy);
        var scene = ParseUsda(copy.ToArray());
        return new ModelScene("usdz", scene.Meshes, scene.Materials, scene.Textures, scene.NodeCount, scene.SkinCount, scene.AnimationCount, scene.CameraCount, scene.CoordinateSystem);
    }

    [GeneratedRegex(@"int\[\]\s+faceVertexCounts\s*=\s*\[(.*?)\]", RegexOptions.Singleline)]
    private static partial Regex UsdaCountsPattern();

    [GeneratedRegex(@"int\[\]\s+faceVertexIndices\s*=\s*\[(.*?)\]", RegexOptions.Singleline)]
    private static partial Regex UsdaIndicesPattern();

    [GeneratedRegex(@"point3f\[\]\s+points\s*=\s*\[(.*?)\]", RegexOptions.Singleline)]
    private static partial Regex UsdaPointsPattern();

    [GeneratedRegex(@"normal3f\[\]\s+normals\s*=\s*\[(.*?)\]", RegexOptions.Singleline)]
    private static partial Regex UsdaNormalsPattern();

    [GeneratedRegex(@"texCoord2f\[\]\s+primvars:st\s*=\s*\[(.*?)\]", RegexOptions.Singleline)]
    private static partial Regex UsdaUvPattern();

    private static ModelScene ParseUsda(byte[] bytes)
    {
        string text = Encoding.UTF8.GetString(bytes);
        var countsMatch = UsdaCountsPattern().Match(text);
        var idxMatch = UsdaIndicesPattern().Match(text);
        var ptsMatch = UsdaPointsPattern().Match(text);
        if (!countsMatch.Success || !idxMatch.Success || !ptsMatch.Success)
            throw new BackendException("model-convert-unsupported", "The USDA layer does not contain a static UsdGeom.Mesh.");

        int[] counts = ParseIntList(countsMatch.Groups[1].Value);
        int[] rawIndices = ParseIntList(idxMatch.Groups[1].Value);
        float[] rawPoints = ParseTupleFloats(ptsMatch.Groups[1].Value);
        float[]? rawNormals = UsdaNormalsPattern().Match(text) is { Success: true } nm ? ParseTupleFloats(nm.Groups[1].Value) : null;
        float[]? rawUvs = UsdaUvPattern().Match(text) is { Success: true } um ? ParseTupleFloats(um.Groups[1].Value) : null;

        // Unroll polygons into triangle vertices (supporting per-vertex or face-varying attributes)
        var pos = new List<float>();
        var nrm = new List<float>();
        var uv = new List<float>();
        var triIndices = new List<uint>();
        int pointCount = rawPoints.Length / 3;
        bool hasVertexNormals = rawNormals is not null && rawNormals.Length == rawPoints.Length;
        bool hasFaceVaryingNormals = rawNormals is not null && rawNormals.Length == rawIndices.Length * 3;
        bool hasVertexUvs = rawUvs is not null && rawUvs.Length == pointCount * 2;
        bool hasFaceVaryingUvs = rawUvs is not null && rawUvs.Length == rawIndices.Length * 2;

        int cursor = 0;
        foreach (int polySides in counts)
        {
            if (polySides < 3 || cursor + polySides > rawIndices.Length)
                throw new BackendException("model-convert-unsupported", "Invalid USDA faceVertexCounts.");
            for (int t = 1; t + 1 < polySides; t++)
            {
                foreach (int cornerOffset in new[] { cursor, cursor + t, cursor + t + 1 })
                {
                    int pi = rawIndices[cornerOffset];
                    if (pi < 0 || pi >= pointCount) throw new BackendException("model-convert-unsupported", "USDA point index out of bounds.");
                    uint next = (uint)(pos.Count / 3);
                    pos.Add(rawPoints[pi * 3]); pos.Add(rawPoints[pi * 3 + 1]); pos.Add(rawPoints[pi * 3 + 2]);
                    if (hasFaceVaryingNormals)
                    {
                        nrm.Add(rawNormals![cornerOffset * 3]); nrm.Add(rawNormals[cornerOffset * 3 + 1]); nrm.Add(rawNormals[cornerOffset * 3 + 2]);
                    }
                    else if (hasVertexNormals)
                    {
                        nrm.Add(rawNormals![pi * 3]); nrm.Add(rawNormals[pi * 3 + 1]); nrm.Add(rawNormals[pi * 3 + 2]);
                    }
                    if (hasFaceVaryingUvs)
                    {
                        uv.Add(rawUvs![cornerOffset * 2]); uv.Add(1f - rawUvs[cornerOffset * 2 + 1]);
                    }
                    else if (hasVertexUvs)
                    {
                        uv.Add(rawUvs![pi * 2]); uv.Add(1f - rawUvs[pi * 2 + 1]);
                    }
                    triIndices.Add(next);
                }
            }
            cursor += polySides;
        }

        float[] posArr = [.. pos];
        uint[] idxArr = [.. triIndices];
        float[] nrmArr = nrm.Count == posArr.Length ? [.. nrm] : ComputeNormals(posArr, idxArr);
        float[]? uvArr = uv.Count == (posArr.Length / 3) * 2 ? [.. uv] : null;
        return new ModelScene(
            "usda",
            [new ModelMesh("StaticGeometry", posArr, nrmArr, uvArr, null, idxArr, 0)],
            [new ModelMaterial("default", [0.8f, 0.8f, 0.8f, 1f], 0f, 0.8f, [0f, 0f, 0f], null, null, null, null)],
            [], 1, 0, 0, 0, "Y-up Right-Handed (Meters)");
    }

    private static int[] ParseIntList(string body) => body.Split([',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();

    private static float[] ParseTupleFloats(string body) => body.Split([',', '(', ')', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(F).ToArray();

    private static float[] ComputeNormals(float[] pos, uint[] indices)
    {
        var acc = new Vector3[pos.Length / 3];
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint a = indices[i], b = indices[i + 1], c = indices[i + 2];
            var p0 = new Vector3(pos[a * 3], pos[a * 3 + 1], pos[a * 3 + 2]);
            var p1 = new Vector3(pos[b * 3], pos[b * 3 + 1], pos[b * 3 + 2]);
            var p2 = new Vector3(pos[c * 3], pos[c * 3 + 1], pos[c * 3 + 2]);
            var fn = Vector3.Cross(p1 - p0, p2 - p0);
            acc[a] += fn; acc[b] += fn; acc[c] += fn;
        }
        var outNrm = new float[pos.Length];
        for (int i = 0; i < acc.Length; i++)
        {
            var n = acc[i].LengthSquared() > 1e-12f ? Vector3.Normalize(acc[i]) : Vector3.UnitY;
            outNrm[i * 3] = n.X; outNrm[i * 3 + 1] = n.Y; outNrm[i * 3 + 2] = n.Z;
        }
        return outNrm;
    }

    private static byte[] WriteGlb(ModelScene scene)
    {
        var bin = new MemoryStream();
        var bufferViews = new JsonArray();
        var accessors = new JsonArray();

        int AppendView(byte[] data, int? target = null)
        {
            while (bin.Length % 4 != 0) bin.WriteByte(0);
            int offset = checked((int)bin.Length);
            bin.Write(data);
            var view = new JsonObject { ["buffer"] = 0, ["byteOffset"] = offset, ["byteLength"] = data.Length };
            if (target is int t) view["target"] = t;
            bufferViews.Add(view);
            return bufferViews.Count - 1;
        }

        int AppendFloatAccessor(float[] values, string type, bool bounds = false)
        {
            byte[] raw = new byte[values.Length * 4];
            for (int i = 0; i < values.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 4, 4), values[i]);
            int bv = AppendView(raw, 34962);
            int comps = type switch { "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, _ => 1 };
            var acc = new JsonObject { ["bufferView"] = bv, ["componentType"] = 5126, ["count"] = values.Length / comps, ["type"] = type };
            if (bounds && comps == 3 && values.Length >= 3)
            {
                float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
                float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
                for (int i = 0; i < values.Length; i += 3)
                {
                    if (values[i] < minX) minX = values[i]; if (values[i + 1] < minY) minY = values[i + 1]; if (values[i + 2] < minZ) minZ = values[i + 2];
                    if (values[i] > maxX) maxX = values[i]; if (values[i + 1] > maxY) maxY = values[i + 1]; if (values[i + 2] > maxZ) maxZ = values[i + 2];
                }
                acc["min"] = new JsonArray(minX, minY, minZ);
                acc["max"] = new JsonArray(maxX, maxY, maxZ);
            }
            accessors.Add(acc);
            return accessors.Count - 1;
        }

        int AppendIndexAccessor(uint[] indices)
        {
            byte[] raw = new byte[indices.Length * 4];
            for (int i = 0; i < indices.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(i * 4, 4), indices[i]);
            int bv = AppendView(raw, 34963);
            accessors.Add(new JsonObject { ["bufferView"] = bv, ["componentType"] = 5125, ["count"] = indices.Length, ["type"] = "SCALAR" });
            return accessors.Count - 1;
        }

        var imagesJson = new JsonArray();
        var texturesJson = new JsonArray();
        foreach (var tex in scene.Textures)
        {
            int bv = AppendView(tex.Bytes);
            imagesJson.Add(new JsonObject { ["bufferView"] = bv, ["mimeType"] = tex.MimeType, ["name"] = tex.Name });
            texturesJson.Add(new JsonObject { ["source"] = imagesJson.Count - 1 });
        }

        var materialsJson = new JsonArray();
        foreach (var mat in scene.Materials)
        {
            var pbr = new JsonObject
            {
                ["baseColorFactor"] = new JsonArray(mat.BaseColor[0], mat.BaseColor[1], mat.BaseColor[2], mat.BaseColor[3]),
                ["metallicFactor"] = mat.Metallic,
                ["roughnessFactor"] = mat.Roughness,
            };
            if (mat.BaseColorTexIndex is int bt && bt < texturesJson.Count)
                pbr["baseColorTexture"] = new JsonObject { ["index"] = bt };
            if (mat.MetallicRoughnessTexIndex is int mr && mr < texturesJson.Count)
                pbr["metallicRoughnessTexture"] = new JsonObject { ["index"] = mr };
            var matObj = new JsonObject { ["name"] = mat.Name, ["doubleSided"] = true, ["pbrMetallicRoughness"] = pbr };
            if (mat.NormalTexIndex is int nt && nt < texturesJson.Count)
                matObj["normalTexture"] = new JsonObject { ["index"] = nt };
            if (mat.EmissiveTexIndex is int et && et < texturesJson.Count)
                matObj["emissiveTexture"] = new JsonObject { ["index"] = et };
            if (mat.Emissive.Any(v => v > 0f))
                matObj["emissiveFactor"] = new JsonArray(mat.Emissive[0], mat.Emissive[1], mat.Emissive[2]);
            materialsJson.Add(matObj);
        }

        var primitives = new JsonArray();
        foreach (var mesh in scene.Meshes)
        {
            var attrs = new JsonObject
            {
                ["POSITION"] = AppendFloatAccessor(mesh.Positions, "VEC3", bounds: true),
                ["NORMAL"] = AppendFloatAccessor(mesh.Normals, "VEC3"),
            };
            if (mesh.Uvs is { Length: > 0 } uvs)
                attrs["TEXCOORD_0"] = AppendFloatAccessor(uvs, "VEC2");
            if (mesh.Colors is { Length: > 0 } cols)
                attrs["COLOR_0"] = AppendFloatAccessor(cols, "VEC3");
            primitives.Add(new JsonObject
            {
                ["attributes"] = attrs,
                ["indices"] = AppendIndexAccessor(mesh.Indices),
                ["material"] = mesh.MaterialIndex,
            });
        }

        while (bin.Length % 4 != 0) bin.WriteByte(0);
        byte[] binBytes = bin.ToArray();

        var doc = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "Apeiform ModelCodec" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) }),
            ["nodes"] = new JsonArray(new JsonObject { ["mesh"] = 0 }),
            ["meshes"] = new JsonArray(new JsonObject { ["primitives"] = primitives }),
            ["materials"] = materialsJson,
            ["bufferViews"] = bufferViews,
            ["accessors"] = accessors,
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = binBytes.Length }),
        };
        if (imagesJson.Count > 0) doc["images"] = imagesJson;
        if (texturesJson.Count > 0) doc["textures"] = texturesJson;

        byte[] rawJson = Encoding.UTF8.GetBytes(doc.ToJsonString());
        int paddedJsonLen = (rawJson.Length + 3) & ~3;
        using var glb = new MemoryStream();
        using var w = new BinaryWriter(glb, Encoding.UTF8, leaveOpen: true);
        w.Write("glTF"u8);
        w.Write(2u);
        w.Write((uint)(12 + 8 + paddedJsonLen + 8 + binBytes.Length));
        w.Write((uint)paddedJsonLen);
        w.Write("JSON"u8);
        w.Write(rawJson);
        for (int i = rawJson.Length; i < paddedJsonLen; i++) w.Write((byte)0x20);
        w.Write((uint)binBytes.Length);
        w.Write("BIN\0"u8);
        w.Write(binBytes);
        return glb.ToArray();
    }

    private static byte[] WriteObj(ModelScene scene)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Apeiform OBJ Export");
        int vOffset = 1, vtOffset = 1, vnOffset = 1;
        foreach (var mesh in scene.Meshes)
        {
            string groupName = SanitizeName(mesh.Name, "mesh");
            sb.AppendLine($"o {groupName}");
            if (mesh.MaterialIndex >= 0 && mesh.MaterialIndex < scene.Materials.Count)
                sb.AppendLine($"usemtl {SanitizeName(scene.Materials[mesh.MaterialIndex].Name, "default")}");

            int vCount = mesh.Positions.Length / 3;
            for (int i = 0; i < vCount; i++)
                sb.AppendLine(FormattableString.Invariant($"v {mesh.Positions[i * 3]:G9} {mesh.Positions[i * 3 + 1]:G9} {mesh.Positions[i * 3 + 2]:G9}"));
            bool hasUv = mesh.Uvs is { Length: > 0 };
            if (hasUv)
            {
                for (int i = 0; i < vCount; i++)
                    sb.AppendLine(FormattableString.Invariant($"vt {mesh.Uvs![i * 2]:G9} {1f - mesh.Uvs[i * 2 + 1]:G9}"));
            }
            for (int i = 0; i < vCount; i++)
                sb.AppendLine(FormattableString.Invariant($"vn {mesh.Normals[i * 3]:G9} {mesh.Normals[i * 3 + 1]:G9} {mesh.Normals[i * 3 + 2]:G9}"));

            for (int i = 0; i + 2 < mesh.Indices.Length; i += 3)
            {
                int a = (int)mesh.Indices[i];
                int b = (int)mesh.Indices[i + 1];
                int c = (int)mesh.Indices[i + 2];
                sb.Append("f ");
                foreach (int idx in new[] { a, b, c })
                {
                    int v = vOffset + idx;
                    int vn = vnOffset + idx;
                    if (hasUv) sb.Append(FormattableString.Invariant($"{v}/{vtOffset + idx}/{vn} "));
                    else sb.Append(FormattableString.Invariant($"{v}//{vn} "));
                }
                sb.AppendLine();
            }

            vOffset += vCount;
            if (hasUv) vtOffset += vCount;
            vnOffset += vCount;
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static byte[] WriteUsdz(ModelScene scene, string baseName)
    {
        var points = new List<string>();
        var normals = new List<string>();
        var uvs = new List<string>();
        var counts = new List<int>();
        var indices = new List<int>();
        int nextIndex = 0;
        bool allHaveUv = scene.Meshes.All(m => m.Uvs is { Length: > 0 });

        foreach (var mesh in scene.Meshes)
        {
            for (int i = 0; i + 2 < mesh.Indices.Length; i += 3)
            {
                counts.Add(3);
                for (int corner = 0; corner < 3; corner++)
                {
                    int idx = (int)mesh.Indices[i + corner];
                    points.Add(FormattableString.Invariant($"({mesh.Positions[idx * 3]:G9}, {mesh.Positions[idx * 3 + 1]:G9}, {mesh.Positions[idx * 3 + 2]:G9})"));
                    normals.Add(FormattableString.Invariant($"({mesh.Normals[idx * 3]:G9}, {mesh.Normals[idx * 3 + 1]:G9}, {mesh.Normals[idx * 3 + 2]:G9})"));
                    if (allHaveUv)
                        uvs.Add(FormattableString.Invariant($"({mesh.Uvs![idx * 2]:G9}, {1f - mesh.Uvs[idx * 2 + 1]:G9})"));
                    indices.Add(nextIndex++);
                }
            }
        }

        string safePrim = SanitizeName(baseName, "Asset");
        var usda = new StringBuilder();
        usda.AppendLine("#usda 1.0");
        usda.AppendLine("(");
        usda.AppendLine($"    defaultPrim = \"{safePrim}\"");
        usda.AppendLine("    metersPerUnit = 1");
        usda.AppendLine("    upAxis = \"Y\"");
        usda.AppendLine(")");
        usda.AppendLine($"def Xform \"{safePrim}\"");
        usda.AppendLine("{");
        usda.AppendLine("    def Mesh \"StaticGeometry\"");
        usda.AppendLine("    {");
        usda.AppendLine("        uniform token subdivisionScheme = \"none\"");
        usda.AppendLine($"        int[] faceVertexCounts = [{string.Join(", ", counts)}]");
        usda.AppendLine($"        int[] faceVertexIndices = [{string.Join(", ", indices)}]");
        usda.AppendLine($"        point3f[] points = [{string.Join(", ", points)}]");
        usda.AppendLine($"        normal3f[] normals = [{string.Join(", ", normals)}] (");
        usda.AppendLine("            interpolation = \"vertex\"");
        usda.AppendLine("        )");
        if (allHaveUv)
        {
            usda.AppendLine($"        texCoord2f[] primvars:st = [{string.Join(", ", uvs)}] (");
            usda.AppendLine("            interpolation = \"vertex\"");
            usda.AppendLine("        )");
        }
        usda.AppendLine("    }");
        usda.AppendLine("}");

        byte[] payload = Encoding.UTF8.GetBytes(usda.ToString());
        byte[] nameBytes = Encoding.UTF8.GetBytes("model.usda");
        uint crc = ComputeCrc32(payload);

        // Local file header is 30 bytes + filename + extra; align data payload start to 64 bytes per USDZ spec.
        int padding = (64 - ((30 + nameBytes.Length + 4) % 64)) % 64;
        byte[] extra = new byte[4 + padding];
        BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(0, 2), 0x1986);
        BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(2, 2), (ushort)padding);

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // Local File Header
        w.Write(0x04034B50u);
        w.Write((ushort)20); // version needed
        w.Write((ushort)0);  // flags
        w.Write((ushort)0);  // method: STORE (uncompressed)
        w.Write((ushort)0);  // time
        w.Write((ushort)0x5421); // date
        w.Write(crc);
        w.Write((uint)payload.Length);
        w.Write((uint)payload.Length);
        w.Write((ushort)nameBytes.Length);
        w.Write((ushort)extra.Length);
        w.Write(nameBytes);
        w.Write(extra);
        w.Write(payload);

        uint cdOffset = (uint)ms.Position;
        // Central Directory Header
        w.Write(0x02014B50u);
        w.Write((ushort)20); // made by
        w.Write((ushort)20); // needed
        w.Write((ushort)0);
        w.Write((ushort)0);  // STORE
        w.Write((ushort)0);
        w.Write((ushort)0x5421);
        w.Write(crc);
        w.Write((uint)payload.Length);
        w.Write((uint)payload.Length);
        w.Write((ushort)nameBytes.Length);
        w.Write((ushort)0); // cd extra len
        w.Write((ushort)0); // comment len
        w.Write((ushort)0); // disk start
        w.Write((ushort)0); // internal attrs
        w.Write(0u);        // external attrs
        w.Write(0u);        // local header offset
        w.Write(nameBytes);

        uint cdSize = (uint)ms.Position - cdOffset;
        // End of Central Directory
        w.Write(0x06054B50u);
        w.Write((ushort)0);
        w.Write((ushort)0);
        w.Write((ushort)1);
        w.Write((ushort)1);
        w.Write(cdSize);
        w.Write(cdOffset);
        w.Write((ushort)0);
        return ms.ToArray();
    }

    private static byte[] WriteStl(ModelScene scene)
    {
        uint totalTris = (uint)scene.Meshes.Sum(m => m.Indices.Length / 3);
        byte[] result = new byte[84 + totalTris * 50];
        Encoding.ASCII.GetBytes("Apeiform Binary STL Export").CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(80, 4), totalTris);
        var span = result.AsSpan();
        int offset = 84;
        foreach (var mesh in scene.Meshes)
        {
            for (int i = 0; i + 2 < mesh.Indices.Length; i += 3)
            {
                int a = (int)mesh.Indices[i], b = (int)mesh.Indices[i + 1], c = (int)mesh.Indices[i + 2];
                var v0 = new Vector3(mesh.Positions[a * 3], mesh.Positions[a * 3 + 1], mesh.Positions[a * 3 + 2]);
                var v1 = new Vector3(mesh.Positions[b * 3], mesh.Positions[b * 3 + 1], mesh.Positions[b * 3 + 2]);
                var v2 = new Vector3(mesh.Positions[c * 3], mesh.Positions[c * 3 + 1], mesh.Positions[c * 3 + 2]);
                var fn = Vector3.Cross(v1 - v0, v2 - v0);
                fn = fn.LengthSquared() > 1e-12f ? Vector3.Normalize(fn) : Vector3.UnitY;
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset, 4), fn.X);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 4, 4), fn.Y);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 8, 4), fn.Z);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 12, 4), v0.X);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 16, 4), v0.Y);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 20, 4), v0.Z);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 24, 4), v1.X);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 28, 4), v1.Y);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 32, 4), v1.Z);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 36, 4), v2.X);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 40, 4), v2.Y);
                BinaryPrimitives.WriteSingleLittleEndian(span.Slice(offset + 44, 4), v2.Z);
                offset += 50;
            }
        }
        return result;
    }

    private static (int? Width, int? Height) ProbeImageDimensions(byte[] bytes, string mime)
    {
        if (mime.Contains("png", StringComparison.OrdinalIgnoreCase) && bytes.Length >= 24 &&
            bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
        {
            return (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)), BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)));
        }
        if (mime.Contains("jpeg", StringComparison.OrdinalIgnoreCase) && bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
        {
            int pos = 2;
            while (pos + 9 < bytes.Length)
            {
                if (bytes[pos] != 0xFF) break;
                byte marker = bytes[pos + 1];
                if (marker is >= 0xC0 and <= 0xC3)
                    return (BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos + 7, 2)), BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos + 5, 2)));
                if (marker == 0xD9 || marker == 0xDA) break;
                int segLen = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(pos + 2, 2));
                pos += 2 + segLen;
            }
        }
        return (null, null);
    }

    private static string SanitizeName(string raw, string fallback)
    {
        var chars = raw.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray();
        string cleaned = new(chars);
        if (cleaned.Length == 0 || !char.IsAsciiLetter(cleaned[0]) && cleaned[0] != '_')
            cleaned = "_" + cleaned;
        return cleaned == "_" ? fallback : cleaned;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xEDB88320u);
        }
        return ~crc;
    }
}
