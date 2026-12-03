namespace Apeiform.Contracts;

public sealed record ModelInspectRequest(string ManifestPath, Guid AssetId);

public sealed record ModelPreviewRequest(string ManifestPath, Guid AssetId);

public sealed record ConvertModelRequest(
    string ManifestPath,
    Guid AssetId,
    string TargetFormat,
    string DccPreset = "apeiform",
    bool AllowLossy = false,
    string? OutputName = null);

public sealed record ModelCapabilities(
    bool Geometry,
    bool Uv,
    bool Normals,
    bool VertexColors,
    bool Materials,
    bool Textures,
    bool Hierarchy,
    bool Skeleton,
    bool Animations,
    bool Cameras);

public sealed record ModelMaterialInfo(
    string Name,
    float[] BaseColor,
    float Metallic,
    float Roughness,
    bool HasBaseColorTexture,
    bool HasMetallicRoughnessTexture,
    bool HasNormalTexture,
    bool HasEmissiveTexture);

public sealed record ModelTextureInfo(string Name, string MimeType, int? Width, int? Height, long SizeBytes);

public sealed record ModelConversionSupport(
    string Format,
    bool Supported,
    bool Lossy,
    string[] PreservedFeatures,
    string[] DroppedFeatures,
    string? Reason = null);

public sealed record ModelInspectResult(
    Guid AssetId,
    string Name,
    string Format,
    long SizeBytes,
    bool PreviewSupported,
    int MeshCount,
    int VertexCount,
    int TriangleCount,
    int NodeCount,
    int MaterialCount,
    int TextureCount,
    int SkinCount,
    int AnimationCount,
    int CameraCount,
    double[] BoundsMin,
    double[] BoundsMax,
    string CoordinateSystem,
    ModelCapabilities Capabilities,
    ModelMaterialInfo[] Materials,
    ModelTextureInfo[] Textures,
    ModelConversionSupport[] TargetSupport,
    string[] Notes);

public sealed record ModelPreviewResult(
    ModelInspectResult Inspect,
    string? PreviewGlbBase64 = null,
    bool UseMediaUrl = false);

public sealed record ConvertModelResult(
    ProjectSnapshot Project,
    AssetSnapshot Asset,
    string TargetFormat,
    string DccPreset,
    string[] PreservedFeatures,
    string[] DroppedFeatures,
    string[] Warnings);
