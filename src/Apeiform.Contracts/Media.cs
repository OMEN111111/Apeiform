namespace Apeiform.Contracts;

public sealed record FfmpegStatus(
    bool Available,
    string? FfmpegPath,
    string? FfprobePath,
    string? Version,
    string? License,
    bool Gpl,
    string[] VideoEncoders,
    string[] AudioEncoders,
    string[] HwAccels,
    string PreferredH264Encoder,
    string PreferredHwAccel,
    string? Note = null);

public sealed record MediaInspectRequest(string ManifestPath, Guid AssetId);

public sealed record MediaInspectResult(
    Guid AssetId,
    string Name,
    string Kind,
    string Container,
    long SizeBytes,
    double DurationSeconds,
    int Width,
    int Height,
    double Fps,
    int FrameCount,
    string? VideoCodec,
    string? PixelFormat,
    long? Bitrate,
    bool HasAudio,
    string? AudioCodec,
    int? AudioSampleRate,
    int? AudioChannels,
    bool BrowserPlayable,
    bool NeedsProxy,
    bool ProxyReady,
    float[]? WaveformPeaks,
    string[] Notes);

public sealed record VideoProxyRequest(string ManifestPath, Guid AssetId);

public sealed record VideoProxyResult(
    Guid AssetId,
    bool Ready,
    bool UsedHardwareAccel,
    string? Encoder,
    string? Note = null);

public sealed record VideoExtractFramesRequest(
    string ManifestPath,
    Guid AssetId,
    string Mode,
    double? TimestampSeconds = null,
    double[]? Timestamps = null,
    int[]? FrameIndices = null,
    int? Count = null,
    string? OutputPrefix = null);

public sealed record VideoExtractFramesResult(
    ProjectSnapshot Project,
    AssetSnapshot[] Assets,
    double[] ExtractedTimestamps,
    string[] Warnings);

public sealed record VideoExtractAudioRequest(
    string ManifestPath,
    Guid AssetId,
    string TargetFormat = "wav",
    string? OutputName = null);

public sealed record ConvertMediaRequest(
    string ManifestPath,
    Guid AssetId,
    string TargetFormat,
    string Quality = "high",
    bool CopyAudio = true,
    bool MuteAudio = false,
    bool UseHardwareAccel = true,
    int? Width = null,
    int? Height = null,
    double? Fps = null,
    string? OutputName = null);

public sealed record MediaOperationResult(
    ProjectSnapshot Project,
    AssetSnapshot Asset,
    string Format,
    bool UsedHardwareAccel,
    string? Encoder,
    string[] Warnings);

public sealed record RoughCutClip(
    Guid AssetId,
    double StartSeconds,
    double EndSeconds,
    double Speed = 1.0,
    bool Mute = false);

public sealed record VideoRoughCutRequest(
    string ManifestPath,
    RoughCutClip[] Clips,
    string TargetFormat = "mp4",
    bool GlobalMute = false,
    bool UseHardwareAccel = true,
    int? Width = null,
    int? Height = null,
    double? Fps = null,
    string? OutputName = null);

public sealed record VideoEnhanceLocalRequest(
    string ManifestPath,
    Guid AssetId,
    string Mode,
    double Scale = 2.0,
    int? TargetWidth = null,
    int? TargetHeight = null,
    double? TargetFps = null,
    string InterpolationQuality = "balanced",
    string TargetFormat = "mp4",
    bool UseHardwareAccel = true,
    string? OutputName = null);

public sealed record KeyframeMaskItem(
    double TimestampSeconds,
    int FrameIndex,
    string MaskPngBase64);

public sealed record VideoTrackMaskRequest(
    string ManifestPath,
    Guid AssetId,
    KeyframeMaskItem[] Keyframes,
    double? TargetFps = null,
    bool ExportMaskVideo = true,
    string? OutputName = null);

public sealed record VideoTrackMaskResult(
    ProjectSnapshot Project,
    AssetSnapshot? MaskVideoAsset,
    AssetSnapshot[] KeyframeMaskAssets,
    int PropagatedFrameCount,
    string Method,
    string[] Warnings);

public sealed record AssetDeleteInspectRequest(string ManifestPath, Guid AssetId);

public sealed record CanvasAssetUsage(Guid CanvasId, string CanvasName, int NodeCount);

public sealed record AssetDeletePlan(
    Guid AssetId,
    string Name,
    string Kind,
    string StorageMode,
    string Path,
    CanvasAssetUsage[] CanvasRefs,
    int HistoryRefCount,
    int ActiveTaskCount,
    bool SupportsRecycleBin);

public sealed record DeleteAssetRequest(
    string ManifestPath,
    Guid AssetId,
    bool DetachCanvasRefs = false,
    bool DetachHistoryRefs = false,
    string DeleteMode = "recycle");

public sealed record DeleteAssetResult(
    ProjectSnapshot Project,
    bool FileDeleted,
    string DeleteDisposition);
