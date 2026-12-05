using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend;

public static partial class MediaCodec
{
    private const long MaxInspectableBytes = 4L * 1024 * 1024 * 1024;
    private const long ProxySizeThresholdBytes = 64L * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CacheLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object StatusGate = new();
    private static (string Key, FfmpegStatus Status)? _cachedStatus;

    [GeneratedRegex(@"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex DurationRegex();

    [GeneratedRegex(@"Video:\s*([A-Za-z0-9_.-]+)(?:\s*\([^)]*\))?,\s*([a-z0-9_]+)(?:\([^)]*\))?,\s*(\d+)x(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex VideoStreamRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*fps", RegexOptions.CultureInvariant)]
    private static partial Regex FpsRegex();

    [GeneratedRegex(@"Audio:\s*([A-Za-z0-9_.-]+)[^,]*,\s*(\d+)\s*Hz,\s*([^,]+)", RegexOptions.CultureInvariant)]
    private static partial Regex AudioStreamRegex();

    public static FfmpegStatus GetFfmpegStatus(string dataDirectory)
    {
        var (ffmpegPath, ffprobePath) = LocateBinaries(dataDirectory);
        if (ffmpegPath is null)
        {
            return new FfmpegStatus(
                Available: false,
                FfmpegPath: null,
                FfprobePath: null,
                Version: null,
                License: null,
                Gpl: false,
                VideoEncoders: [],
                AudioEncoders: [],
                HwAccels: [],
                PreferredH264Encoder: "",
                PreferredHwAccel: "none",
                Note: "FFmpeg binary was not found. Configure FFmpeg path in Settings or reinstall Apeiform.");
        }

        DateTime modified = File.GetLastWriteTimeUtc(ffmpegPath);
        string key = $"{ffmpegPath}|{modified.Ticks}|{ffprobePath ?? ""}";
        lock (StatusGate)
        {
            if (_cachedStatus is { } cached && cached.Key == key)
                return cached.Status;
        }

        FfmpegStatus probed = ProbeBinaryStatusAsync(ffmpegPath, ffprobePath, CancellationToken.None).GetAwaiter().GetResult();
        lock (StatusGate)
        {
            _cachedStatus = (key, probed);
        }
        return probed;
    }

    public static async Task<MediaInspectResult> InspectAsync(MediaInspectRequest request, string dataDirectory, CancellationToken token)
    {
        ResolvedAssetFile asset = ResolveAsset(request.ManifestPath, request.AssetId);
        if (asset.SizeBytes <= 0 || asset.SizeBytes > MaxInspectableBytes)
            throw new BackendException("invalid-payload", "Media file size is out of supported range.");
        if (asset.Kind is not ("video" or "audio"))
            throw new BackendException("invalid-payload", "Selected asset is not a video or audio file.");

        var status = GetFfmpegStatus(dataDirectory);
        if (!status.Available || status.FfmpegPath is null)
            throw new BackendException("ffmpeg-unavailable", status.Note ?? "FFmpeg is unavailable.");

        ProbeMetadata meta = await ProbeMetadataAsync(status, asset.FullPath, token).ConfigureAwait(false);
        string container = asset.Extension.TrimStart('.').ToLowerInvariant();

        bool browserVideo = asset.Kind == "video" &&
            container is "mp4" or "webm" or "mov" or "m4v" &&
            meta.VideoCodec is "h264" or "vp8" or "vp9" or "av1" &&
            (string.IsNullOrEmpty(meta.PixelFormat) || meta.PixelFormat.StartsWith("yuv420p", StringComparison.OrdinalIgnoreCase));
        bool browserAudio = asset.Kind == "audio" &&
            container is "wav" or "mp3" or "ogg" or "opus" or "flac" or "aac" or "m4a";
        bool browserPlayable = browserVideo || browserAudio;
        bool needsProxy = asset.Kind == "video" && (!browserPlayable || meta.Width > 1920 || meta.Height > 1080 || asset.SizeBytes > ProxySizeThresholdBytes);

        string proxyPath = CacheFilePath(asset.ProjectRoot, "proxies", asset.Sha256, ".mp4");
        bool proxyReady = File.Exists(proxyPath) && new FileInfo(proxyPath).Length > 0;

        float[]? peaks = null;
        if (meta.HasAudio)
            peaks = await EnsureWaveformPeaksAsync(status, asset, token).ConfigureAwait(false);

        var notes = new List<string>(meta.Notes);
        if (asset.Kind == "video" && needsProxy && !proxyReady)
            notes.Add("Recommended to play via local H.264/720p proxy for smooth WebView2 decoding.");
        if (status.Gpl)
            notes.Add("External FFmpeg binary reports GPL configuration.");

        return new MediaInspectResult(
            asset.AssetId,
            asset.Name,
            asset.Kind,
            container,
            asset.SizeBytes,
            meta.DurationSeconds,
            meta.Width,
            meta.Height,
            meta.Fps,
            meta.FrameCount,
            meta.VideoCodec,
            meta.PixelFormat,
            meta.Bitrate,
            meta.HasAudio,
            meta.AudioCodec,
            meta.AudioSampleRate,
            meta.AudioChannels,
            browserPlayable,
            needsProxy,
            proxyReady,
            peaks,
            [.. notes]);
    }

    public static async Task<byte[]> EnsurePosterBytesAsync(string manifestPath, Guid assetId, string dataDirectory, CancellationToken token)
    {
        ResolvedAssetFile asset = ResolveAsset(manifestPath, assetId);
        if (asset.Kind != "video")
            throw new BackendException("invalid-payload", "Posters are only supported for video assets.");

        string posterPath = CacheFilePath(asset.ProjectRoot, "posters", asset.Sha256, ".jpg");
        if (IsValidCachedFile(posterPath))
            return await File.ReadAllBytesAsync(posterPath, token).ConfigureAwait(false);

        SemaphoreSlim gate = CacheLocks.GetOrAdd(posterPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (IsValidCachedFile(posterPath))
                return await File.ReadAllBytesAsync(posterPath, token).ConfigureAwait(false);

            var status = RequireFfmpeg(dataDirectory);
            string cacheDir = Path.GetDirectoryName(posterPath)!;
            EnsureSafeDirectory(cacheDir);
            string temp = Path.Combine(cacheDir, $".poster-{Guid.NewGuid():N}.jpg");
            try
            {
                ProbeMetadata meta = await ProbeMetadataAsync(status, asset.FullPath, token).ConfigureAwait(false);
                double seek = meta.DurationSeconds > 0.2 ? Math.Min(0.5, meta.DurationSeconds * 0.1) : 0;
                bool ok = seek > 0.01 && await TryRunFfmpegAsync(status.FfmpegPath!, [
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-ss", seek.ToString("F3", CultureInfo.InvariantCulture),
                    "-i", asset.FullPath,
                    "-frames:v", "1",
                    "-vf", "scale='min(640,iw)':-2",
                    "-q:v", "4",
                    temp
                ], TimeSpan.FromSeconds(25), token).ConfigureAwait(false) && IsValidCachedFile(temp);

                if (!ok)
                {
                    TryDeleteFile(temp);
                    await RunFfmpegCheckedAsync(status.FfmpegPath!, [
                        "-y", "-hide_banner", "-loglevel", "error",
                        "-i", asset.FullPath,
                        "-frames:v", "1",
                        "-vf", "scale='min(640,iw)':-2",
                        "-q:v", "4",
                        temp
                    ], TimeSpan.FromSeconds(25), token, "Could not render video poster frame.").ConfigureAwait(false);
                }

                CheckNoReparse(posterPath);
                File.Move(temp, posterPath, overwrite: true);
                return await File.ReadAllBytesAsync(posterPath, token).ConfigureAwait(false);
            }
            finally
            {
                TryDeleteFile(temp);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public static async Task<VideoProxyResult> EnsureProxyAsync(VideoProxyRequest request, string dataDirectory, CancellationToken token)
    {
        ResolvedAssetFile asset = ResolveAsset(request.ManifestPath, request.AssetId);
        if (asset.Kind != "video")
            throw new BackendException("invalid-payload", "Proxy transcoding is only supported for video assets.");

        string proxyPath = CacheFilePath(asset.ProjectRoot, "proxies", asset.Sha256, ".mp4");
        if (IsValidCachedFile(proxyPath))
            return new VideoProxyResult(asset.AssetId, true, false, null, "Using cached local playback proxy.");

        SemaphoreSlim gate = CacheLocks.GetOrAdd(proxyPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (IsValidCachedFile(proxyPath))
                return new VideoProxyResult(asset.AssetId, true, false, null, "Using cached local playback proxy.");

            var status = RequireFfmpeg(dataDirectory);
            ProbeMetadata meta = await ProbeMetadataAsync(status, asset.FullPath, token).ConfigureAwait(false);
            string cacheDir = Path.GetDirectoryName(proxyPath)!;
            EnsureSafeDirectory(cacheDir);
            string temp = Path.Combine(cacheDir, $".proxy-{Guid.NewGuid():N}.mp4");
            try
            {
                var (usedHw, encoder, _) = await TranscodeVideoWithFallbackAsync(
                    status,
                    inputPath: asset.FullPath,
                    outputPath: temp,
                    targetFormat: "mp4",
                    quality: "medium",
                    videoFilter: "scale='min(1280,iw)':'min(720,ih)':force_original_aspect_ratio=decrease,pad=ceil(iw/2)*2:ceil(ih/2)*2",
                    hasAudio: meta.HasAudio,
                    copyAudio: false,
                    muteAudio: false,
                    useHw: true,
                    timeout: TimeSpan.FromMinutes(3),
                    token: token).ConfigureAwait(false);

                CheckNoReparse(proxyPath);
                File.Move(temp, proxyPath, overwrite: true);
                return new VideoProxyResult(asset.AssetId, true, usedHw, encoder,
                    usedHw ? "Hardware-accelerated proxy ready." : "CPU-encoded proxy ready.");
            }
            finally
            {
                TryDeleteFile(temp);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public static async Task<(string Path, string ContentType)> ResolveStreamMediaAsync(
        string manifestPath, Guid assetId, bool useProxy, string dataDirectory, CancellationToken token)
    {
        ResolvedAssetFile asset = ResolveAsset(manifestPath, assetId);
        if (useProxy && asset.Kind == "video")
        {
            string proxyPath = CacheFilePath(asset.ProjectRoot, "proxies", asset.Sha256, ".mp4");
            if (!IsValidCachedFile(proxyPath))
                await EnsureProxyAsync(new VideoProxyRequest(manifestPath, assetId), dataDirectory, token).ConfigureAwait(false);
            if (IsValidCachedFile(proxyPath))
            {
                CheckNoReparse(proxyPath);
                return (proxyPath, "video/mp4");
            }
        }

        string mime = MimeForMediaExtension(asset.Extension, asset.Kind)
            ?? throw new BackendException("invalid-payload", "Unsupported media asset format.");
        return (asset.FullPath, mime);
    }

    public static async Task<VideoExtractFramesResult> ExtractFramesAsync(VideoExtractFramesRequest request, string dataDirectory, CancellationToken token)
    {
        ResolvedAssetFile asset = ResolveAsset(request.ManifestPath, request.AssetId);
        if (asset.Kind != "video")
            throw new BackendException("invalid-payload", "Frames can only be extracted from a video asset.");

        var status = RequireFfmpeg(dataDirectory);
        ProbeMetadata meta = await ProbeMetadataAsync(status, asset.FullPath, token).ConfigureAwait(false);
        double fps = meta.Fps > 0.1 ? meta.Fps : 24.0;
        double maxTime = Math.Max(0, meta.DurationSeconds - Math.Min(0.05, 1.0 / fps));

        var times = new List<double>();
        string mode = (request.Mode ?? "current").Trim().ToLowerInvariant();
        switch (mode)
        {
            case "current":
                times.Add(Math.Clamp(request.TimestampSeconds ?? 0, 0, maxTime));
                break;
            case "first_last":
                times.Add(0);
                if (maxTime >= 0.02) times.Add(maxTime);
                break;
            case "specific":
                if (request.Timestamps is { Length: > 0 } tsList)
                {
                    foreach (double t in tsList.Take(16))
                        times.Add(Math.Clamp(double.IsFinite(t) ? t : 0, 0, maxTime));
                }
                else if (request.FrameIndices is { Length: > 0 } frames)
                {
                    foreach (int fi in frames.Take(16))
                        times.Add(Math.Clamp(Math.Max(0, fi) / fps, 0, maxTime));
                }
                else
                {
                    throw new BackendException("invalid-payload", "Provide one or more timestamps or frame indices.");
                }
                break;
            case "equidistant":
                int count = Math.Clamp(request.Count ?? 4, 2, 16);
                for (int i = 0; i < count; i++)
                {
                    double t = count == 1 ? 0 : maxTime * i / (count - 1);
                    times.Add(t);
                }
                break;
            default:
                throw new BackendException("invalid-payload", "Unsupported frame extraction mode.");
        }

        string safePrefix = SanitizeFileBase(request.OutputPrefix, Path.GetFileNameWithoutExtension(asset.Name) + "_frame");
        string stagingDir = CreateStagingJobDir(dataDirectory);
        var warnings = new List<string>();
        var importedAssets = new List<AssetSnapshot>();
        var extractedTimes = new List<double>();
        try
        {
            for (int i = 0; i < times.Count; i++)
            {
                double t = times[i];
                string frameFile = Path.Combine(stagingDir, $"{safePrefix}_{i + 1:D2}_{Math.Round(t * 1000):0}ms.png");
                bool ok = await TryRunFfmpegAsync(status.FfmpegPath!, [
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-ss", t.ToString("F3", CultureInfo.InvariantCulture),
                    "-i", asset.FullPath,
                    "-frames:v", "1",
                    frameFile
                ], TimeSpan.FromSeconds(30), token).ConfigureAwait(false) && IsValidCachedFile(frameFile);

                if (!ok && t > 0)
                {
                    TryDeleteFile(frameFile);
                    double fallbackT = Math.Max(0, maxTime - 0.15);
                    ok = await TryRunFfmpegAsync(status.FfmpegPath!, [
                        "-y", "-hide_banner", "-loglevel", "error",
                        "-ss", fallbackT.ToString("F3", CultureInfo.InvariantCulture),
                        "-i", asset.FullPath,
                        "-frames:v", "1",
                        frameFile
                    ], TimeSpan.FromSeconds(30), token).ConfigureAwait(false) && IsValidCachedFile(frameFile);
                    if (ok)
                    {
                        warnings.Add($"Frame at {t:F2}s clamped to {fallbackT:F2}s near end of stream.");
                        t = fallbackT;
                    }
                }
                if (!ok)
                {
                    TryDeleteFile(frameFile);
                    await RunFfmpegCheckedAsync(status.FfmpegPath!, [
                        "-y", "-hide_banner", "-loglevel", "error",
                        "-i", asset.FullPath,
                        "-frames:v", "1",
                        frameFile
                    ], TimeSpan.FromSeconds(30), token, "Could not extract video frame.").ConfigureAwait(false);
                    warnings.Add($"Frame at {t:F2}s fell back to first available frame.");
                    t = 0;
                }

                importedAssets.Add(await RunProjectWithRetryAsync(request.ManifestPath,
                    s => s.ImportGeneratedAsset(frameFile, "image"), token).ConfigureAwait(false));
                extractedTimes.Add(t);
            }

            var finalSnap = await RunProjectWithRetryAsync(request.ManifestPath, s => s.GetSnapshot(), token).ConfigureAwait(false);
            return new VideoExtractFramesResult(finalSnap, [.. importedAssets], [.. extractedTimes], [.. warnings]);
        }
        finally
        {
            TryDeleteDir(stagingDir);
        }
    }

    public static async Task<MediaOperationResult> ExtractAudioAsync(VideoExtractAudioRequest request, string dataDirectory, CancellationToken token)
    {
        ResolvedAssetFile asset = ResolveAsset(request.ManifestPath, request.AssetId);
        if (asset.Kind != "video")
            throw new BackendException("invalid-payload", "Audio tracks can only be extracted from a video asset.");

        var status = RequireFfmpeg(dataDirectory);
        ProbeMetadata meta = await ProbeMetadataAsync(status, asset.FullPath, token).ConfigureAwait(false);
        if (!meta.HasAudio)
            throw new BackendException("video-no-audio", "The selected video does not contain an audio track.");

        string fmt = NormalizeAudioFormat(request.TargetFormat);
        string safeBase = SanitizeFileBase(request.OutputName, Path.GetFileNameWithoutExtension(asset.Name) + "_audio");
        string stagingDir = CreateStagingJobDir(dataDirectory);
        string outFile = Path.Combine(stagingDir, safeBase + "." + fmt);
        try
        {
            var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", asset.FullPath, "-vn" };
            args.AddRange(AudioEncoderArgs(status, fmt));
            args.Add(outFile);
            await RunFfmpegCheckedAsync(status.FfmpegPath!, args, TimeSpan.FromMinutes(2), token, "Audio extraction failed.").ConfigureAwait(false);

            return await ImportMediaResultAsync(request.ManifestPath, outFile, "audio", fmt, false, AudioEncoderLabel(status, fmt), [], token).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDir(stagingDir);
        }
    }

    public static async Task<MediaOperationResult> ConvertMediaAsync(ConvertMediaRequest request, string dataDirectory, CancellationToken token)
    {
        ResolvedAssetFile asset = ResolveAsset(request.ManifestPath, request.AssetId);
        var status = RequireFfmpeg(dataDirectory);
        string fmt = (request.TargetFormat ?? "").Trim().ToLowerInvariant();
        if (fmt is "wav" or "mp3" or "flac" or "ogg" or "m4a")
        {
            if (asset.Kind != "audio")
                throw new BackendException("invalid-payload", "Audio format conversion requires an audio asset (use Extract Audio for video).");
            string safeBase = SanitizeFileBase(request.OutputName, Path.GetFileNameWithoutExtension(asset.Name) + "_" + fmt);
            string stagingDir = CreateStagingJobDir(dataDirectory);
            string outFile = Path.Combine(stagingDir, safeBase + "." + fmt);
            try
            {
                var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-i", asset.FullPath, "-vn" };
                args.AddRange(AudioEncoderArgs(status, fmt));
                args.Add(outFile);
                await RunFfmpegCheckedAsync(status.FfmpegPath!, args, TimeSpan.FromMinutes(2), token, "Audio format conversion failed.").ConfigureAwait(false);
                return await ImportMediaResultAsync(request.ManifestPath, outFile, "audio", fmt, false, AudioEncoderLabel(status, fmt), [], token).ConfigureAwait(false);
            }
            finally
            {
                TryDeleteDir(stagingDir);
            }
        }

        if (asset.Kind != "video")
            throw new BackendException("invalid-payload", "Video format conversion requires a video asset.");
        if (fmt is not ("mp4" or "mov" or "mov_prores" or "webm"))
            throw new BackendException("invalid-payload", $"Unsupported video conversion target '{fmt}'.");

        ProbeMetadata meta = await ProbeMetadataAsync(status, asset.FullPath, token).ConfigureAwait(false);
        string ext = fmt == "mov_prores" ? ".mov" : "." + fmt;
        string safeVideoBase = SanitizeFileBase(request.OutputName, Path.GetFileNameWithoutExtension(asset.Name) + "_" + fmt);
        string jobDir = CreateStagingJobDir(dataDirectory);
        string outPath = Path.Combine(jobDir, safeVideoBase + ext);
        try
        {
            var filters = new List<string>();
            if (request.Width is > 0 && request.Height is > 0)
            {
                int w = AlignEven(Math.Clamp(request.Width.Value, 64, 4096));
                int h = AlignEven(Math.Clamp(request.Height.Value, 64, 4096));
                filters.Add($"scale={w}:{h}:flags=lanczos");
            }
            if (request.Fps is > 0)
                filters.Add($"fps={Math.Clamp(request.Fps.Value, 1, 120).ToString("F3", CultureInfo.InvariantCulture)}");

            var (usedHw, encoder, warnings) = await TranscodeVideoWithFallbackAsync(
                status,
                inputPath: asset.FullPath,
                outputPath: outPath,
                targetFormat: fmt,
                quality: request.Quality ?? "high",
                videoFilter: filters.Count > 0 ? string.Join(",", filters) : null,
                hasAudio: meta.HasAudio,
                copyAudio: request.CopyAudio,
                muteAudio: request.MuteAudio,
                useHw: request.UseHardwareAccel,
                timeout: TimeSpan.FromMinutes(4),
                token: token).ConfigureAwait(false);

            return await ImportMediaResultAsync(request.ManifestPath, outPath, "video", fmt, usedHw, encoder, warnings, token).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDir(jobDir);
        }
    }

    public static async Task<MediaOperationResult> RoughCutAsync(VideoRoughCutRequest request, string dataDirectory, CancellationToken token)
    {
        if (request.Clips is null || request.Clips.Length is < 1 or > 32)
            throw new BackendException("invalid-payload", "Select between 1 and 32 clips for rough cut.");
        string fmt = (request.TargetFormat ?? "mp4").Trim().ToLowerInvariant();
        if (fmt is not ("mp4" or "mov" or "webm"))
            throw new BackendException("invalid-payload", "Rough cut supports mp4, mov, or webm output.");

        var status = RequireFfmpeg(dataDirectory);
        var resolved = new Dictionary<Guid, (ResolvedAssetFile Asset, ProbeMetadata Meta)>();
        foreach (var clip in request.Clips)
        {
            if (clip.StartSeconds < 0 || clip.EndSeconds <= clip.StartSeconds || !double.IsFinite(clip.StartSeconds) || !double.IsFinite(clip.EndSeconds))
                throw new BackendException("invalid-payload", "Each clip requires valid start and end timestamps (start < end).");
            if (clip.Speed is < 0.25 or > 4.0 || !double.IsFinite(clip.Speed))
                throw new BackendException("invalid-payload", "Clip speed must be between 0.25x and 4.0x.");
            if (!resolved.ContainsKey(clip.AssetId))
            {
                var a = ResolveAsset(request.ManifestPath, clip.AssetId);
                if (a.Kind != "video")
                    throw new BackendException("invalid-payload", "Rough cut timeline clips must be video assets.");
                var m = await ProbeMetadataAsync(status, a.FullPath, token).ConfigureAwait(false);
                resolved[clip.AssetId] = (a, m);
            }
            var meta = resolved[clip.AssetId].Meta;
            if (meta.DurationSeconds > 0 && clip.StartSeconds >= meta.DurationSeconds)
                throw new BackendException("invalid-payload", $"Clip start ({clip.StartSeconds:F2}s) exceeds source duration ({meta.DurationSeconds:F2}s).");
        }

        var firstMeta = resolved[request.Clips[0].AssetId].Meta;
        int outW = AlignEven(Math.Clamp(request.Width ?? (firstMeta.Width > 0 ? firstMeta.Width : 1280), 64, 4096));
        int outH = AlignEven(Math.Clamp(request.Height ?? (firstMeta.Height > 0 ? firstMeta.Height : 720), 64, 4096));
        double outFps = Math.Clamp(request.Fps ?? (firstMeta.Fps > 0.5 ? firstMeta.Fps : 30), 1, 120);
        bool includeAudio = !request.GlobalMute && request.Clips.Any(c => !c.Mute && resolved[c.AssetId].Meta.HasAudio);

        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        foreach (var clip in request.Clips)
        {
            args.Add("-i");
            args.Add(resolved[clip.AssetId].Asset.FullPath);
        }

        var filterParts = new List<string>();
        var concatInputs = new StringBuilder();
        string fpsStr = outFps.ToString("F3", CultureInfo.InvariantCulture);
        for (int i = 0; i < request.Clips.Length; i++)
        {
            var clip = request.Clips[i];
            var meta = resolved[clip.AssetId].Meta;
            double end = meta.DurationSeconds > 0 ? Math.Min(clip.EndSeconds, meta.DurationSeconds) : clip.EndSeconds;
            if (end <= clip.StartSeconds) end = clip.StartSeconds + 0.05;
            double speed = clip.Speed;
            double outDur = Math.Max(0.05, (end - clip.StartSeconds) / speed);
            string sStr = clip.StartSeconds.ToString("F4", CultureInfo.InvariantCulture);
            string eStr = end.ToString("F4", CultureInfo.InvariantCulture);
            string spdStr = speed.ToString("F4", CultureInfo.InvariantCulture);

            filterParts.Add(
                $"[{i}:v]trim=start={sStr}:end={eStr},setpts=(PTS-STARTPTS)/{spdStr}," +
                $"fps={fpsStr},scale={outW}:{outH}:force_original_aspect_ratio=decrease," +
                $"pad={outW}:{outH}:(ow-iw)/2:(oh-ih)/2:black,setsar=1,format=yuv420p[v{i}]");

            if (includeAudio)
            {
                if (request.GlobalMute || clip.Mute || !meta.HasAudio)
                {
                    filterParts.Add(
                        $"anullsrc=channel_layout=stereo:sample_rate=48000," +
                        $"atrim=0:{outDur.ToString("F4", CultureInfo.InvariantCulture)},asetpts=PTS-STARTPTS[a{i}]");
                }
                else
                {
                    string tempo = BuildAtempoChain(speed);
                    filterParts.Add(
                        $"[{i}:a]atrim=start={sStr}:end={eStr},asetpts=PTS-STARTPTS,{tempo}," +
                        $"aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo[a{i}]");
                }
                concatInputs.Append($"[v{i}][a{i}]");
            }
            else
            {
                concatInputs.Append($"[v{i}]");
            }
        }

        filterParts.Add($"{concatInputs}concat=n={request.Clips.Length}:v=1:a={(includeAudio ? 1 : 0)}[vout]{(includeAudio ? "[aout]" : "")}");
        string filterComplex = string.Join(";", filterParts);

        string safeBase = SanitizeFileBase(request.OutputName, "roughcut_" + DateTimeOffset.UtcNow.ToString("HHmmss", CultureInfo.InvariantCulture));
        string jobDir = CreateStagingJobDir(dataDirectory);
        string outPath = Path.Combine(jobDir, safeBase + "." + fmt);
        try
        {
            var (usedHw, encoder, warnings) = await EncodeFilterGraphWithFallbackAsync(
                status,
                prefixArgs: args,
                filterComplex: filterComplex,
                videoMap: "[vout]",
                audioMap: includeAudio ? "[aout]" : null,
                outputPath: outPath,
                targetFormat: fmt,
                quality: "high",
                useHw: request.UseHardwareAccel,
                timeout: TimeSpan.FromMinutes(4),
                token: token).ConfigureAwait(false);

            return await ImportMediaResultAsync(request.ManifestPath, outPath, "video", fmt, usedHw, encoder, warnings, token).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDir(jobDir);
        }
    }

    public static async Task<MediaOperationResult> EnhanceLocalAsync(VideoEnhanceLocalRequest request, string dataDirectory, CancellationToken token)
    {
        ResolvedAssetFile asset = ResolveAsset(request.ManifestPath, request.AssetId);
        if (asset.Kind != "video")
            throw new BackendException("invalid-payload", "Video enhancement requires a video asset.");

        string mode = (request.Mode ?? "upscale").Trim().ToLowerInvariant();
        if (mode is not ("upscale" or "interpolate" or "both"))
            throw new BackendException("invalid-payload", "Enhancement mode must be upscale, interpolate, or both.");
        string fmt = (request.TargetFormat ?? "mp4").Trim().ToLowerInvariant();
        if (fmt is not ("mp4" or "mov" or "webm"))
            throw new BackendException("invalid-payload", "Target format must be mp4, mov, or webm.");

        var status = RequireFfmpeg(dataDirectory);
        ProbeMetadata meta = await ProbeMetadataAsync(status, asset.FullPath, token).ConfigureAwait(false);
        var filters = new List<string>();
        var notes = new List<string>();

        if (mode is "upscale" or "both")
        {
            double scale = Math.Clamp(request.Scale, 1.0, 4.0);
            int srcW = meta.Width > 0 ? meta.Width : 640;
            int srcH = meta.Height > 0 ? meta.Height : 360;
            int targetW = AlignEven(Math.Clamp(request.TargetWidth ?? (int)Math.Round(srcW * scale), 64, 4096));
            int targetH = AlignEven(Math.Clamp(request.TargetHeight ?? (int)Math.Round(srcH * scale), 64, 2160));
            filters.Add($"scale={targetW}:{targetH}:flags=lanczos");
            notes.Add($"Local Lanczos spatial upscale to {targetW}x{targetH}.");
        }
        if (mode is "interpolate" or "both")
        {
            double targetFps = Math.Clamp(request.TargetFps ?? (meta.Fps > 0 ? meta.Fps * 2 : 60), 12, 120);
            string fpsText = targetFps.ToString("F3", CultureInfo.InvariantCulture);
            string iq = (request.InterpolationQuality ?? "balanced").Trim().ToLowerInvariant();
            string interp = iq switch
            {
                "fast" => $"framerate=fps={fpsText}",
                "blend" or "sharp" => $"minterpolate=fps={fpsText}:mi_mode=blend",
                _ => $"minterpolate=fps={fpsText}:mi_mode=mci:mc_mode=aobmc:vsbmc=1",
            };
            filters.Add(interp);
            notes.Add($"Local frame interpolation ({iq}) to {targetFps:F1} fps.");
        }

        string safeBase = SanitizeFileBase(request.OutputName, Path.GetFileNameWithoutExtension(asset.Name) + "_" + mode);
        string jobDir = CreateStagingJobDir(dataDirectory);
        string outPath = Path.Combine(jobDir, safeBase + "." + fmt);
        try
        {
            var (usedHw, encoder, warnings) = await TranscodeVideoWithFallbackAsync(
                status,
                inputPath: asset.FullPath,
                outputPath: outPath,
                targetFormat: fmt,
                quality: "high",
                videoFilter: string.Join(",", filters),
                hasAudio: meta.HasAudio,
                copyAudio: fmt != "webm",
                muteAudio: false,
                useHw: request.UseHardwareAccel,
                timeout: TimeSpan.FromMinutes(4),
                token: token).ConfigureAwait(false);

            return await ImportMediaResultAsync(request.ManifestPath, outPath, "video", fmt, usedHw, encoder, [.. notes, .. warnings], token).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDir(jobDir);
        }
    }

    public static async Task<VideoTrackMaskResult> TrackMaskAsync(VideoTrackMaskRequest request, string dataDirectory, CancellationToken token)
    {
        ResolvedAssetFile asset = ResolveAsset(request.ManifestPath, request.AssetId);
        if (asset.Kind != "video")
            throw new BackendException("invalid-payload", "Keyframe mask tracking requires a video asset.");
        if (request.Keyframes is null || request.Keyframes.Length is < 1 or > 32)
            throw new BackendException("invalid-payload", "Provide between 1 and 32 keyframe masks.");

        var status = RequireFfmpeg(dataDirectory);
        ProbeMetadata meta = await ProbeMetadataAsync(status, asset.FullPath, token).ConfigureAwait(false);
        var sortedKfs = request.Keyframes.OrderBy(k => k.TimestampSeconds).ToArray();
        string jobDir = CreateStagingJobDir(dataDirectory);
        var warnings = new List<string>();
        var importedKfAssets = new List<AssetSnapshot>();

        try
        {
            var kfFiles = new List<(KeyframeMaskItem Item, string Path)>(sortedKfs.Length);
            for (int i = 0; i < sortedKfs.Length; i++)
            {
                var kf = sortedKfs[i];
                byte[] pngBytes;
                try { pngBytes = Convert.FromBase64String(kf.MaskPngBase64); }
                catch (FormatException) { throw new BackendException("invalid-payload", "A keyframe mask payload is not valid Base64."); }
                if (pngBytes.Length < 16 || pngBytes.Length > 16 * 1024 * 1024 ||
                    !pngBytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                    throw new BackendException("invalid-payload", "Keyframe masks must be valid PNG images up to 16 MiB.");

                string kfPath = Path.Combine(jobDir, $"kf_{i + 1:D2}_{Math.Max(0, kf.FrameIndex)}.png");
                await File.WriteAllBytesAsync(kfPath, pngBytes, token).ConfigureAwait(false);
                kfFiles.Add((kf, kfPath));

                importedKfAssets.Add(await RunProjectWithRetryAsync(request.ManifestPath,
                    s => s.ImportGeneratedAsset(kfPath, "mask"), token).ConfigureAwait(false));
            }

            if (!request.ExportMaskVideo)
            {
                var snapOnly = await RunProjectWithRetryAsync(request.ManifestPath, s => s.GetSnapshot(), token).ConfigureAwait(false);
                return new VideoTrackMaskResult(snapOnly, null, [.. importedKfAssets], importedKfAssets.Count,
                    "keyframes-only", ["Keyframe masks saved as project assets."]);
            }

            int srcW = meta.Width > 0 ? meta.Width : 320;
            int srcH = meta.Height > 0 ? meta.Height : 180;
            int trackW = AlignEven(Math.Clamp(srcW >= 160 ? 160 : srcW, 64, 160));
            int trackH = AlignEven(Math.Max(32, (int)Math.Round(srcH * (double)trackW / srcW)));
            double workFps = Math.Clamp(request.TargetFps ?? (meta.Fps > 0 ? Math.Min(meta.Fps, 24) : 12), 4, 30);

            byte[] grayStream = await RunFfmpegStdoutBytesAsync(status.FfmpegPath!, [
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", asset.FullPath,
                "-vf", $"fps={workFps.ToString("F3", CultureInfo.InvariantCulture)},scale={trackW}:{trackH}:flags=bilinear,format=gray",
                "-frames:v", "600",
                "-f", "rawvideo",
                "pipe:1"
            ], TimeSpan.FromMinutes(2), token).ConfigureAwait(false);

            int framePixels = trackW * trackH;
            int totalFrames = grayStream.Length / framePixels;
            if (totalFrames == 0)
                throw new BackendException("ffmpeg-failed", "Could not decode video frames for mask tracking.");

            var kfMasks = new (int FrameIdx, byte[] Mask)[kfFiles.Count];
            for (int i = 0; i < kfFiles.Count; i++)
            {
                byte[] rgba = await RunFfmpegStdoutBytesAsync(status.FfmpegPath!, [
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-i", kfFiles[i].Path,
                    "-vf", $"scale={trackW}:{trackH}:flags=bilinear,format=rgba",
                    "-frames:v", "1",
                    "-f", "rawvideo",
                    "pipe:1"
                ], TimeSpan.FromSeconds(20), token).ConfigureAwait(false);

                byte[] maskGray = new byte[framePixels];
                for (int p = 0; p < framePixels && (p * 4 + 3) < rgba.Length; p++)
                {
                    int o = p * 4;
                    int luma = Math.Max(rgba[o], Math.Max(rgba[o + 1], rgba[o + 2]));
                    int alpha = rgba[o + 3];
                    maskGray[p] = (byte)((luma * alpha + 127) / 255);
                }
                int fIdx = Math.Clamp((int)Math.Round(kfFiles[i].Item.TimestampSeconds * workFps), 0, totalFrames - 1);
                kfMasks[i] = (fIdx, maskGray);
            }
            Array.Sort(kfMasks, (a, b) => a.FrameIdx.CompareTo(b.FrameIdx));

            byte[][] tracked = PropagateMasksAcrossFrames(grayStream, trackW, trackH, totalFrames, kfMasks);

            string rawMaskOut = Path.Combine(jobDir, "tracked_mask_raw.mp4");
            string safeMaskBase = SanitizeFileBase(request.OutputName, Path.GetFileNameWithoutExtension(asset.Name) + "_mask_track");
            string finalMaskOut = Path.Combine(jobDir, safeMaskBase + ".mp4");
            int outW = AlignEven(Math.Clamp(srcW, 64, 1920));
            int outH = AlignEven(Math.Clamp(srcH, 64, 1080));

            byte[] concatenated = new byte[totalFrames * framePixels];
            for (int f = 0; f < totalFrames; f++)
                Buffer.BlockCopy(tracked[f], 0, concatenated, f * framePixels, framePixels);

            string enc = string.IsNullOrEmpty(status.PreferredH264Encoder) ? "libopenh264" : status.PreferredH264Encoder;
            var encArgs = BuildEncoderArgs(enc, "medium");
            var rawArgs = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "rawvideo", "-pix_fmt", "gray", "-s", $"{trackW}x{trackH}",
                "-r", workFps.ToString("F3", CultureInfo.InvariantCulture),
                "-i", "pipe:0",
                "-vf", $"scale={outW}:{outH}:flags=bilinear,format=yuv420p",
                "-c:v", enc,
            };
            rawArgs.AddRange(encArgs);
            rawArgs.AddRange(["-movflags", "+faststart", finalMaskOut]);

            bool encoded = await TryRunFfmpegWithStdinAsync(status.FfmpegPath!, rawArgs, concatenated, TimeSpan.FromMinutes(2), token).ConfigureAwait(false);
            if (!encoded)
            {
                string fallbackEnc = status.VideoEncoders.Contains("libopenh264") ? "libopenh264" : "mpeg4";
                var fbArgs = new List<string>
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-f", "rawvideo", "-pix_fmt", "gray", "-s", $"{trackW}x{trackH}",
                    "-r", workFps.ToString("F3", CultureInfo.InvariantCulture),
                    "-i", "pipe:0",
                    "-vf", $"scale={outW}:{outH}:flags=bilinear,format=yuv420p",
                    "-c:v", fallbackEnc,
                };
                fbArgs.AddRange(BuildEncoderArgs(fallbackEnc, "medium"));
                fbArgs.AddRange(["-movflags", "+faststart", finalMaskOut]);
                await RunFfmpegWithStdinCheckedAsync(status.FfmpegPath!, fbArgs, concatenated, TimeSpan.FromMinutes(2), token,
                    "Failed to encode propagated mask video.").ConfigureAwait(false);
            }

            warnings.Add("Local block-matching optical displacement tracking applied. For complex occlusions or non-rigid motion, submit to an AI video editing channel or ComfyUI workflow.");
            var (finalSnap, maskVideoAsset) = await RunProjectWithRetryAsync(request.ManifestPath, s =>
            {
                AssetSnapshot mv = s.ImportGeneratedAsset(finalMaskOut, "video");
                return (s.GetSnapshot(), mv);
            }, token).ConfigureAwait(false);
            return new VideoTrackMaskResult(finalSnap, maskVideoAsset, [.. importedKfAssets], totalFrames,
                "local-block-tracking", [.. warnings]);
        }
        finally
        {
            TryDeleteDir(jobDir);
        }
    }

    private static byte[][] PropagateMasksAcrossFrames(
        byte[] grayFrames, int width, int height, int totalFrames, (int FrameIdx, byte[] Mask)[] keyMasks)
    {
        int pixels = width * height;
        byte[][] output = new byte[totalFrames][];
        for (int i = 0; i < totalFrames; i++) output[i] = new byte[pixels];

        // Forward pass from first keyframe, and backward pass before first keyframe
        int firstKf = keyMasks[0].FrameIdx;
        Buffer.BlockCopy(keyMasks[0].Mask, 0, output[firstKf], 0, pixels);

        for (int f = firstKf - 1; f >= 0; f--)
        {
            var (dx, dy) = EstimateMaskShift(grayFrames, width, height, f + 1, f, output[f + 1]);
            output[f] = ShiftMask(output[f + 1], width, height, dx, dy);
        }

        for (int k = 0; k < keyMasks.Length; k++)
        {
            int startF = keyMasks[k].FrameIdx;
            Buffer.BlockCopy(keyMasks[k].Mask, 0, output[startF], 0, pixels);
            int endF = k + 1 < keyMasks.Length ? keyMasks[k + 1].FrameIdx : totalFrames - 1;
            if (endF <= startF) continue;

            byte[][] fwd = new byte[endF - startF + 1][];
            fwd[0] = keyMasks[k].Mask;
            for (int f = startF + 1; f <= endF; f++)
            {
                var (dx, dy) = EstimateMaskShift(grayFrames, width, height, f - 1, f, fwd[f - startF - 1]);
                fwd[f - startF] = ShiftMask(fwd[f - startF - 1], width, height, dx, dy);
            }

            if (k + 1 < keyMasks.Length)
            {
                byte[][] bwd = new byte[endF - startF + 1][];
                bwd[^1] = keyMasks[k + 1].Mask;
                for (int f = endF - 1; f >= startF; f--)
                {
                    var (dx, dy) = EstimateMaskShift(grayFrames, width, height, f + 1, f, bwd[f - startF + 1]);
                    bwd[f - startF] = ShiftMask(bwd[f - startF + 1], width, height, dx, dy);
                }

                int span = endF - startF;
                for (int i = 1; i < span; i++)
                {
                    double alpha = (double)i / span;
                    byte[] blended = new byte[pixels];
                    byte[] fArr = fwd[i];
                    byte[] bArr = bwd[i];
                    for (int p = 0; p < pixels; p++)
                    {
                        double val = fArr[p] * (1.0 - alpha) + bArr[p] * alpha;
                        blended[p] = val >= 128 ? (byte)255 : (byte)Math.Clamp(Math.Round(val), 0, 255);
                    }
                    output[startF + i] = blended;
                }
                Buffer.BlockCopy(keyMasks[k + 1].Mask, 0, output[endF], 0, pixels);
            }
            else
            {
                for (int i = 1; i <= endF - startF; i++)
                    Buffer.BlockCopy(fwd[i], 0, output[startF + i], 0, pixels);
            }
        }
        return output;
    }

    private static (int Dx, int Dy) EstimateMaskShift(byte[] grayFrames, int width, int height, int srcFrame, int dstFrame, byte[] mask)
    {
        int pixels = width * height;
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            for (int x = 0; x < width; x++)
            {
                if (mask[row + x] > 32)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX < minX || maxY < minY) return (0, 0);

        int srcOff = srcFrame * pixels;
        int dstOff = dstFrame * pixels;
        int stepX = Math.Max(1, (maxX - minX + 1) / 16);
        int stepY = Math.Max(1, (maxY - minY + 1) / 16);
        const int radius = 10;

        long bestSad = long.MaxValue;
        int bestDx = 0, bestDy = 0;

        for (int dy = -radius; dy <= radius; dy += 2)
        {
            for (int dx = -radius; dx <= radius; dx += 2)
            {
                long sad = ComputeSad(grayFrames, width, height, srcOff, dstOff, mask, minX, maxX, minY, maxY, stepX, stepY, dx, dy);
                if (sad < bestSad || (sad == bestSad && Math.Abs(dx) + Math.Abs(dy) < Math.Abs(bestDx) + Math.Abs(bestDy)))
                {
                    bestSad = sad;
                    bestDx = dx;
                    bestDy = dy;
                }
            }
        }

        // Fine +-1 refinement around best coarse candidate
        int baseX = bestDx, baseY = bestDy;
        for (int dy = baseY - 1; dy <= baseY + 1; dy++)
        {
            for (int dx = baseX - 1; dx <= baseX + 1; dx++)
            {
                long sad = ComputeSad(grayFrames, width, height, srcOff, dstOff, mask, minX, maxX, minY, maxY, stepX, stepY, dx, dy);
                if (sad < bestSad)
                {
                    bestSad = sad;
                    bestDx = dx;
                    bestDy = dy;
                }
            }
        }
        return (bestDx, bestDy);
    }

    private static long ComputeSad(
        byte[] grayFrames, int width, int height, int srcOff, int dstOff, byte[] mask,
        int minX, int maxX, int minY, int maxY, int stepX, int stepY, int dx, int dy)
    {
        long sad = 0;
        int samples = 0;
        for (int y = minY; y <= maxY; y += stepY)
        {
            int ny = y + dy;
            if (ny < 0 || ny >= height) { sad += 2000; continue; }
            for (int x = minX; x <= maxX; x += stepX)
            {
                if (mask[y * width + x] <= 32) continue;
                int nx = x + dx;
                if (nx < 0 || nx >= width) { sad += 200; continue; }
                sad += Math.Abs(grayFrames[srcOff + y * width + x] - grayFrames[dstOff + ny * width + nx]);
                samples++;
            }
        }
        return samples == 0 ? long.MaxValue : sad;
    }

    private static byte[] ShiftMask(byte[] mask, int width, int height, int dx, int dy)
    {
        byte[] result = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            int sy = y - dy;
            if (sy < 0 || sy >= height) continue;
            int dstRow = y * width;
            int srcRow = sy * width;
            for (int x = 0; x < width; x++)
            {
                int sx = x - dx;
                if (sx >= 0 && sx < width) result[dstRow + x] = mask[srcRow + sx];
            }
        }
        return result;
    }

    private static async Task<float[]> EnsureWaveformPeaksAsync(FfmpegStatus status, ResolvedAssetFile asset, CancellationToken token)
    {
        string wavePath = CacheFilePath(asset.ProjectRoot, "waveforms", asset.Sha256, ".json");
        if (IsValidCachedFile(wavePath))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<float[]>(await File.ReadAllBytesAsync(wavePath, token).ConfigureAwait(false));
                if (parsed is { Length: > 0 }) return parsed;
            }
            catch { }
        }

        SemaphoreSlim gate = CacheLocks.GetOrAdd(wavePath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (IsValidCachedFile(wavePath))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<float[]>(await File.ReadAllBytesAsync(wavePath, token).ConfigureAwait(false));
                    if (parsed is { Length: > 0 }) return parsed;
                }
                catch { }
            }

            byte[] pcm = await RunFfmpegStdoutBytesAsync(status.FfmpegPath!, [
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", asset.FullPath,
                "-vn", "-ac", "1", "-ar", "8000", "-f", "f32le", "pipe:1"
            ], TimeSpan.FromSeconds(30), token).ConfigureAwait(false);

            const int bucketCount = 160;
            float[] peaks = new float[bucketCount];
            int sampleCount = pcm.Length / 4;
            if (sampleCount > 0)
            {
                float maxPeak = 0.0001f;
                for (int b = 0; b < bucketCount; b++)
                {
                    int start = (int)((long)b * sampleCount / bucketCount);
                    int end = (int)((long)(b + 1) * sampleCount / bucketCount);
                    if (end <= start) end = Math.Min(sampleCount, start + 1);
                    float localMax = 0f;
                    for (int s = start; s < end; s++)
                    {
                        float sample = Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(pcm.AsSpan(s * 4, 4)));
                        if (float.IsFinite(sample) && sample > localMax) localMax = sample;
                    }
                    peaks[b] = localMax;
                    if (localMax > maxPeak) maxPeak = localMax;
                }
                for (int b = 0; b < bucketCount; b++)
                    peaks[b] = MathF.Round(Math.Clamp(peaks[b] / maxPeak, 0f, 1f), 4);
            }

            string dir = Path.GetDirectoryName(wavePath)!;
            EnsureSafeDirectory(dir);
            string temp = Path.Combine(dir, $".wave-{Guid.NewGuid():N}.json");
            try
            {
                await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(peaks), token).ConfigureAwait(false);
                CheckNoReparse(wavePath);
                File.Move(temp, wavePath, overwrite: true);
            }
            finally
            {
                TryDeleteFile(temp);
            }
            return peaks;
        }
        finally
        {
            gate.Release();
        }
    }

    private sealed record ProbeMetadata(
        double DurationSeconds, int Width, int Height, double Fps, int FrameCount,
        string? VideoCodec, string? PixelFormat, long? Bitrate,
        bool HasAudio, string? AudioCodec, int? AudioSampleRate, int? AudioChannels,
        string[] Notes);

    private static async Task<ProbeMetadata> ProbeMetadataAsync(FfmpegStatus status, string mediaPath, CancellationToken token)
    {
        if (!string.IsNullOrEmpty(status.FfprobePath))
        {
            var probe = await RunCaptureAsync(status.FfprobePath, [
                "-v", "quiet", "-print_format", "json", "-show_format", "-show_streams", mediaPath
            ], TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
            if (probe.ExitCode == 0 && !string.IsNullOrWhiteSpace(probe.Stdout))
            {
                try
                {
                    using var doc = JsonDocument.Parse(probe.Stdout);
                    var root = doc.RootElement;
                    double duration = 0;
                    long? bitrate = null;
                    if (root.TryGetProperty("format", out var fmtObj))
                    {
                        if (fmtObj.TryGetProperty("duration", out var durProp) && double.TryParse(durProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d))
                            duration = Math.Max(0, d);
                        if (fmtObj.TryGetProperty("bit_rate", out var brProp) && long.TryParse(brProp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long br) && br > 0)
                            bitrate = br;
                    }
                    int width = 0, height = 0, frameCount = 0;
                    double fps = 0;
                    string? vCodec = null, pixFmt = null, aCodec = null;
                    bool hasAudio = false;
                    int? sampleRate = null, channels = null;
                    if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var stream in streams.EnumerateArray())
                        {
                            string? type = stream.TryGetProperty("codec_type", out var ct) ? ct.GetString() : null;
                            if (type == "video" && vCodec is null)
                            {
                                vCodec = stream.TryGetProperty("codec_name", out var cn) ? cn.GetString() : null;
                                pixFmt = stream.TryGetProperty("pix_fmt", out var pf) ? pf.GetString() : null;
                                if (stream.TryGetProperty("width", out var wp) && wp.TryGetInt32(out int w)) width = w;
                                if (stream.TryGetProperty("height", out var hp) && hp.TryGetInt32(out int h)) height = h;
                                fps = ParseFraction(stream.TryGetProperty("avg_frame_rate", out var afr) ? afr.GetString() : null);
                                if (fps <= 0) fps = ParseFraction(stream.TryGetProperty("r_frame_rate", out var rfr) ? rfr.GetString() : null);
                                if (stream.TryGetProperty("nb_frames", out var nbf) && int.TryParse(nbf.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fc) && fc > 0)
                                    frameCount = fc;
                                if (duration <= 0 && stream.TryGetProperty("duration", out var sd) && double.TryParse(sd.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sdVal) && double.IsFinite(sdVal))
                                    duration = Math.Max(0, sdVal);
                            }
                            else if (type == "audio" && !hasAudio)
                            {
                                hasAudio = true;
                                aCodec = stream.TryGetProperty("codec_name", out var ac) ? ac.GetString() : null;
                                if (stream.TryGetProperty("sample_rate", out var sr) && int.TryParse(sr.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int srVal))
                                    sampleRate = srVal;
                                if (stream.TryGetProperty("channels", out var ch) && ch.TryGetInt32(out int chVal))
                                    channels = chVal;
                                if (duration <= 0 && stream.TryGetProperty("duration", out var ad) && double.TryParse(ad.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double adVal) && double.IsFinite(adVal))
                                    duration = Math.Max(0, adVal);
                            }
                        }
                    }
                    if (frameCount <= 0 && duration > 0 && fps > 0)
                        frameCount = Math.Max(1, (int)Math.Round(duration * fps));
                    return new ProbeMetadata(duration, width, height, Math.Round(fps, 4), frameCount,
                        vCodec, pixFmt, bitrate, hasAudio, aCodec, sampleRate, channels, []);
                }
                catch (JsonException) { }
            }
        }

        // Fallback: parse ffmpeg -i stderr
        var fb = await RunCaptureAsync(status.FfmpegPath!, ["-hide_banner", "-i", mediaPath], TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
        string text = fb.Stderr ?? "";
        double fbDur = 0;
        var dm = DurationRegex().Match(text);
        if (dm.Success &&
            double.TryParse(dm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double hh) &&
            double.TryParse(dm.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double mm) &&
            double.TryParse(dm.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ss))
        {
            fbDur = hh * 3600 + mm * 60 + ss;
        }
        int fbW = 0, fbH = 0;
        double fbFps = 0;
        string? fbVc = null, fbPf = null;
        var vm = VideoStreamRegex().Match(text);
        if (vm.Success)
        {
            fbVc = vm.Groups[1].Value;
            fbPf = vm.Groups[2].Value;
            int.TryParse(vm.Groups[3].Value, out fbW);
            int.TryParse(vm.Groups[4].Value, out fbH);
            var fm = FpsRegex().Match(text[vm.Index..]);
            if (fm.Success) double.TryParse(fm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out fbFps);
        }
        bool fbAudio = false;
        string? fbAc = null;
        int? fbSr = null, fbCh = null;
        var am = AudioStreamRegex().Match(text);
        if (am.Success)
        {
            fbAudio = true;
            fbAc = am.Groups[1].Value;
            if (int.TryParse(am.Groups[2].Value, out int sr)) fbSr = sr;
            string chTxt = am.Groups[3].Value.ToLowerInvariant();
            fbCh = chTxt.Contains("mono") ? 1 : chTxt.Contains("stereo") ? 2 : chTxt.Contains("5.1") ? 6 : 2;
        }
        int fbFrames = fbDur > 0 && fbFps > 0 ? Math.Max(1, (int)Math.Round(fbDur * fbFps)) : 0;
        return new ProbeMetadata(fbDur, fbW, fbH, Math.Round(fbFps, 4), fbFrames, fbVc, fbPf, null, fbAudio, fbAc, fbSr, fbCh,
            ["Metadata parsed via FFmpeg fallback (ffprobe unavailable)."]);
    }

    private static async Task<(bool UsedHw, string Encoder, string[] Warnings)> TranscodeVideoWithFallbackAsync(
        FfmpegStatus status, string inputPath, string outputPath, string targetFormat, string quality,
        string? videoFilter, bool hasAudio, bool copyAudio, bool muteAudio, bool useHw, TimeSpan timeout, CancellationToken token)
    {
        var prefix = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        if (useHw && !string.IsNullOrEmpty(status.PreferredHwAccel) && status.PreferredHwAccel != "none" && targetFormat is "mp4" or "mov")
        {
            prefix.AddRange(["-hwaccel", status.PreferredHwAccel]);
        }
        prefix.AddRange(["-i", inputPath]);

        var warnings = new List<string>();
        var candidates = CandidateVideoEncoders(status, targetFormat, useHw);
        foreach (var (enc, isHw) in candidates)
        {
            TryDeleteFile(outputPath);
            var args = new List<string>(prefix);
            if (!string.IsNullOrWhiteSpace(videoFilter))
            {
                args.AddRange(["-vf", videoFilter]);
            }
            args.AddRange(["-c:v", enc]);
            args.AddRange(BuildEncoderArgs(enc, quality));
            if (targetFormat is "mp4" or "mov")
                args.AddRange(["-pix_fmt", "yuv420p"]);

            if (!hasAudio || muteAudio)
            {
                args.Add("-an");
            }
            else if (targetFormat == "webm")
            {
                args.AddRange(AudioEncoderArgs(status, "ogg"));
            }
            else if (targetFormat == "mov_prores")
            {
                args.AddRange(copyAudio ? ["-c:a", "copy"] : ["-c:a", "pcm_s16le"]);
            }
            else if (copyAudio)
            {
                args.AddRange(["-c:a", "aac", "-b:a", "192k"]);
            }
            else
            {
                args.AddRange(["-c:a", "aac", "-b:a", "160k"]);
            }

            if (targetFormat is "mp4" or "mov")
                args.AddRange(["-movflags", "+faststart"]);
            args.Add(outputPath);

            var run = await RunCaptureAsync(status.FfmpegPath!, args, timeout, token).ConfigureAwait(false);
            if (run.ExitCode == 0 && IsValidCachedFile(outputPath))
            {
                if (useHw && !isHw && targetFormat is "mp4" or "mov")
                    warnings.Add("Hardware encoder unavailable for this operation; fell back to CPU software encoding.");
                return (isHw, enc, [.. warnings]);
            }

            // If hwaccel decoding caused failure, retry without -hwaccel
            if (prefix.Contains("-hwaccel"))
            {
                int hwIdx = prefix.IndexOf("-hwaccel");
                prefix.RemoveRange(hwIdx, 2);
                TryDeleteFile(outputPath);
                var swInputArgs = new List<string>(prefix);
                if (!string.IsNullOrWhiteSpace(videoFilter)) swInputArgs.AddRange(["-vf", videoFilter]);
                swInputArgs.AddRange(["-c:v", enc]);
                swInputArgs.AddRange(BuildEncoderArgs(enc, quality));
                if (targetFormat is "mp4" or "mov") swInputArgs.AddRange(["-pix_fmt", "yuv420p"]);
                if (!hasAudio || muteAudio) swInputArgs.Add("-an");
                else if (targetFormat == "webm") swInputArgs.AddRange(AudioEncoderArgs(status, "ogg"));
                else if (targetFormat == "mov_prores") swInputArgs.AddRange(copyAudio ? ["-c:a", "copy"] : ["-c:a", "pcm_s16le"]);
                else swInputArgs.AddRange(["-c:a", "aac", "-b:a", "192k"]);
                if (targetFormat is "mp4" or "mov") swInputArgs.AddRange(["-movflags", "+faststart"]);
                swInputArgs.Add(outputPath);
                var retryRun = await RunCaptureAsync(status.FfmpegPath!, swInputArgs, timeout, token).ConfigureAwait(false);
                if (retryRun.ExitCode == 0 && IsValidCachedFile(outputPath))
                {
                    warnings.Add("Hardware decoding skipped for filter compatibility; using software decode.");
                    return (isHw, enc, [.. warnings]);
                }
            }
        }
        throw new BackendException("ffmpeg-failed", "Video encoding failed across available encoders.");
    }

    private static async Task<(bool UsedHw, string Encoder, string[] Warnings)> EncodeFilterGraphWithFallbackAsync(
        FfmpegStatus status, List<string> prefixArgs, string filterComplex, string videoMap, string? audioMap,
        string outputPath, string targetFormat, string quality, bool useHw, TimeSpan timeout, CancellationToken token)
    {
        var warnings = new List<string>();
        var candidates = CandidateVideoEncoders(status, targetFormat, useHw);
        foreach (var (enc, isHw) in candidates)
        {
            TryDeleteFile(outputPath);
            var args = new List<string>(prefixArgs);
            args.AddRange(["-filter_complex", filterComplex, "-map", videoMap]);
            if (audioMap is not null) args.AddRange(["-map", audioMap]);
            args.AddRange(["-c:v", enc]);
            args.AddRange(BuildEncoderArgs(enc, quality));
            if (targetFormat is "mp4" or "mov") args.AddRange(["-pix_fmt", "yuv420p", "-movflags", "+faststart"]);
            if (audioMap is not null)
                args.AddRange(targetFormat == "webm" ? AudioEncoderArgs(status, "ogg") : ["-c:a", "aac", "-b:a", "192k"]);
            else
                args.Add("-an");
            args.Add(outputPath);

            var run = await RunCaptureAsync(status.FfmpegPath!, args, timeout, token).ConfigureAwait(false);
            if (run.ExitCode == 0 && IsValidCachedFile(outputPath))
            {
                if (useHw && !isHw && targetFormat is "mp4" or "mov")
                    warnings.Add("Hardware encoder unavailable; rough cut completed on CPU encoder.");
                return (isHw, enc, [.. warnings]);
            }
        }
        throw new BackendException("ffmpeg-failed", "Rough cut encoding failed across available encoders.");
    }

    private static List<(string Encoder, bool IsHw)> CandidateVideoEncoders(FfmpegStatus status, string targetFormat, bool useHw)
    {
        var list = new List<(string, bool)>();
        var avail = status.VideoEncoders.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targetFormat == "mov_prores")
        {
            if (avail.Contains("prores_ks")) list.Add(("prores_ks", false));
            if (avail.Contains("prores")) list.Add(("prores", false));
            return list;
        }
        if (targetFormat == "webm")
        {
            if (avail.Contains("libvpx-vp9")) list.Add(("libvpx-vp9", false));
            if (avail.Contains("libvpx")) list.Add(("libvpx", false));
            return list;
        }
        if (useHw)
        {
            if (!string.IsNullOrEmpty(status.PreferredH264Encoder) &&
                status.PreferredH264Encoder is "h264_nvenc" or "h264_qsv" or "h264_amf" or "h264_mf")
                list.Add((status.PreferredH264Encoder, status.PreferredH264Encoder != "h264_mf"));
            foreach (string hw in new[] { "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf" })
                if (avail.Contains(hw) && list.All(x => x.Item1 != hw))
                    list.Add((hw, hw != "h264_mf"));
        }
        foreach (string sw in new[] { "libx264", "libopenh264", "h264_mf", "mpeg4" })
            if (avail.Contains(sw) && list.All(x => x.Item1 != sw))
                list.Add((sw, false));
        return list;
    }

    private static string[] BuildEncoderArgs(string encoder, string quality)
    {
        bool high = quality == "high";
        bool compact = quality == "compact";
        return encoder switch
        {
            "libx264" => ["-preset", high ? "slow" : "medium", "-crf", high ? "18" : compact ? "26" : "22"],
            "h264_nvenc" => ["-preset", high ? "p5" : "p4", "-cq", high ? "19" : compact ? "27" : "23"],
            "h264_qsv" => ["-global_quality", high ? "20" : compact ? "28" : "24"],
            "h264_amf" => ["-quality", high ? "quality" : "balanced"],
            "h264_mf" => ["-b:v", high ? "6M" : compact ? "2M" : "4M"],
            "libopenh264" => ["-b:v", high ? "5M" : compact ? "1800k" : "3M"],
            "mpeg4" => ["-q:v", high ? "3" : compact ? "7" : "5"],
            "prores_ks" => ["-profile:v", "3", "-pix_fmt", "yuv422p10le"],
            "prores" => ["-profile:v", "3", "-pix_fmt", "yuv422p10le"],
            "libvpx-vp9" => ["-b:v", "0", "-crf", high ? "28" : compact ? "36" : "32", "-row-mt", "1"],
            "libvpx" => ["-b:v", high ? "4M" : "2M"],
            _ => [],
        };
    }

    private static string[] AudioEncoderArgs(FfmpegStatus status, string fmt)
    {
        var avail = status.AudioEncoders.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return fmt switch
        {
            "wav" => ["-c:a", "pcm_s16le"],
            "mp3" => avail.Contains("libmp3lame") ? ["-c:a", "libmp3lame", "-q:a", "2"] : ["-c:a", "mp3_mf"],
            "flac" => ["-c:a", "flac"],
            "ogg" => avail.Contains("libopus") ? ["-c:a", "libopus", "-b:a", "128k"] : ["-c:a", "libvorbis", "-q:a", "4"],
            "m4a" => ["-c:a", "aac", "-b:a", "192k"],
            _ => ["-c:a", "aac", "-b:a", "192k"],
        };
    }

    private static string AudioEncoderLabel(FfmpegStatus status, string fmt) => AudioEncoderArgs(status, fmt)[1];

    private static string BuildAtempoChain(double speed)
    {
        var filters = new List<string>();
        double rem = speed;
        while (rem > 2.0 + 1e-6)
        {
            filters.Add("atempo=2.0");
            rem /= 2.0;
        }
        while (rem < 0.5 - 1e-6)
        {
            filters.Add("atempo=0.5");
            rem /= 0.5;
        }
        filters.Add($"atempo={rem.ToString("F4", CultureInfo.InvariantCulture)}");
        return string.Join(",", filters);
    }

    private static async Task<FfmpegStatus> ProbeBinaryStatusAsync(string ffmpegPath, string? ffprobePath, CancellationToken token)
    {
        var verRun = await RunCaptureAsync(ffmpegPath, ["-version"], TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        if (verRun.ExitCode != 0)
        {
            return new FfmpegStatus(false, ffmpegPath, ffprobePath, null, null, false, [], [], [], "", "none",
                "FFmpeg failed to respond to -version.");
        }
        string verText = verRun.Stdout ?? "";
        string firstLine = verText.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "ffmpeg";
        string version = firstLine.StartsWith("ffmpeg version ", StringComparison.OrdinalIgnoreCase)
            ? firstLine[15..].Split(' ', 2)[0]
            : firstLine;
        bool gpl = verText.Contains("--enable-gpl", StringComparison.OrdinalIgnoreCase);

        var encRun = await RunCaptureAsync(ffmpegPath, ["-hide_banner", "-encoders"], TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        var videoEncs = new List<string>();
        var audioEncs = new List<string>();
        foreach (string line in (encRun.Stdout ?? "").Split('\n'))
        {
            string t = line.TrimStart();
            if (t.Length < 8) continue;
            if ((t[0] == 'V' || t[0] == 'A') && t.IndexOf(' ', 7) is int sp && sp > 7)
            {
                string name = t[7..sp].Trim();
                if (t[0] == 'V') videoEncs.Add(name);
                else audioEncs.Add(name);
            }
        }

        var hwRun = await RunCaptureAsync(ffmpegPath, ["-hide_banner", "-hwaccels"], TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        var hwAccels = (hwRun.Stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("Hardware", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string preferredHw = new[] { "d3d11va", "dxva2", "cuda", "qsv" }
            .FirstOrDefault(h => hwAccels.Contains(h, StringComparer.OrdinalIgnoreCase)) ?? "none";

        string preferredH264 = "";
        foreach (string candidate in new[] { "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264", "libopenh264", "mpeg4" })
        {
            if (!videoEncs.Contains(candidate, StringComparer.OrdinalIgnoreCase)) continue;
            var test = await RunCaptureAsync(ffmpegPath, [
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "color=c=black:s=128x128:d=0.04",
                "-pix_fmt", "yuv420p", "-c:v", candidate, "-f", "null", "-"
            ], TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
            if (test.ExitCode == 0)
            {
                preferredH264 = candidate;
                break;
            }
        }

        return new FfmpegStatus(
            Available: true,
            FfmpegPath: ffmpegPath,
            FfprobePath: ffprobePath,
            Version: version,
            License: gpl ? "GPL" : "LGPL-3.0",
            Gpl: gpl,
            VideoEncoders: [.. videoEncs.Where(v => v.Contains("h264", StringComparison.OrdinalIgnoreCase) || v.Contains("prores", StringComparison.OrdinalIgnoreCase) || v.Contains("vpx", StringComparison.OrdinalIgnoreCase) || v == "mpeg4")],
            AudioEncoders: [.. audioEncs.Where(a => a is "aac" or "aac_mf" or "libmp3lame" or "mp3_mf" or "flac" or "libopus" or "libvorbis" or "pcm_s16le")],
            HwAccels: hwAccels,
            PreferredH264Encoder: preferredH264,
            PreferredHwAccel: preferredHw);
    }

    private static (string? FfmpegPath, string? FfprobePath) LocateBinaries(string dataDirectory)
    {
        string? custom = ReadConfiguredFfmpegPath(dataDirectory);
        if (IsSafeExecutable(custom, "ffmpeg.exe"))
            return (custom, FindSiblingProbe(custom!));

        string bundled = Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", "ffmpeg.exe");
        if (IsSafeExecutable(bundled, "ffmpeg.exe"))
            return (bundled, FindSiblingProbe(bundled));

        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
            if (IsSafeExecutable(candidate, "ffmpeg.exe"))
                return (candidate, FindSiblingProbe(candidate));
        }
        return (null, null);
    }

    private static string? FindSiblingProbe(string ffmpegPath)
    {
        string sibling = Path.Combine(Path.GetDirectoryName(ffmpegPath)!, "ffprobe.exe");
        return IsSafeExecutable(sibling, "ffprobe.exe") ? sibling : null;
    }

    private static bool IsSafeExecutable(string? path, string expectedFile)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        if (!string.Equals(Path.GetFileName(path), expectedFile, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            if (!File.Exists(path)) return false;
            CheckNoReparse(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadConfiguredFfmpegPath(string dataDirectory)
    {
        try
        {
            string settingsFile = Path.Combine(dataDirectory, "settings.json");
            if (!File.Exists(settingsFile)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(settingsFile));
            if (doc.RootElement.TryGetProperty("ffmpegPath", out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        }
        catch { }
        return null;
    }

    private static FfmpegStatus RequireFfmpeg(string dataDirectory)
    {
        var status = GetFfmpegStatus(dataDirectory);
        if (!status.Available || status.FfmpegPath is null)
            throw new BackendException("ffmpeg-unavailable", status.Note ?? "FFmpeg is unavailable.");
        return status;
    }

    private static async Task<MediaOperationResult> ImportMediaResultAsync(
        string manifestPath, string outputPath, string kind, string format,
        bool usedHw, string? encoder, string[] warnings, CancellationToken token)
    {
        var (snap, asset) = await RunProjectWithRetryAsync(manifestPath, store =>
        {
            AssetSnapshot imported = store.ImportGeneratedAsset(outputPath, kind);
            return (store.GetSnapshot(), imported);
        }, token).ConfigureAwait(false);
        return new MediaOperationResult(snap, asset, format, usedHw, encoder, warnings);
    }

    private static async Task<T> RunProjectWithRetryAsync<T>(string manifestPath, Func<ProjectStore, T> action, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var project = ProjectStore.Open(manifestPath);
                return action(project);
            }
            catch (ProjectException error) when (error.Code == "project_busy" && attempt < 15)
            {
                await Task.Delay(Math.Min(250, 20 << Math.Min(attempt, 4)), token).ConfigureAwait(false);
            }
        }
    }

    private static ResolvedAssetFile ResolveAsset(string manifestPath, Guid assetId)
    {
        if (string.IsNullOrWhiteSpace(manifestPath) || assetId == Guid.Empty)
            throw new BackendException("invalid-payload", "A valid project manifest and asset ID are required.");
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var project = ProjectStore.Open(manifestPath);
                return project.ResolveAssetForProcessing(assetId);
            }
            catch (ProjectException error) when (error.Code == "project_busy" && attempt < 15)
            {
                Thread.Sleep(Math.Min(200, 15 << Math.Min(attempt, 4)));
            }
        }
    }

    private static string CacheFilePath(string projectRoot, string folder, string sha256, string extension)
    {
        string safeSha = string.Concat((sha256 ?? "").Where(Uri.IsHexDigit));
        if (safeSha.Length < 16) safeSha = Guid.NewGuid().ToString("N");
        return Path.Combine(projectRoot, ".apeiform", "cache", folder, safeSha + extension);
    }

    private static bool IsValidCachedFile(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length > 0; }
        catch { return false; }
    }

    private static string CreateStagingJobDir(string dataDirectory)
    {
        string root = Path.Combine(dataDirectory, "media-staging");
        EnsureSafeDirectory(root);
        string jobDir = Path.Combine(root, Guid.NewGuid().ToString("N"));
        EnsureSafeDirectory(jobDir);
        return jobDir;
    }

    private static void EnsureSafeDirectory(string path)
    {
        CheckNoReparse(path);
        Directory.CreateDirectory(path);
        CheckNoReparse(path);
    }

    private static void CheckNoReparse(string fullPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) throw new IOException("Invalid path.");
        string cursor = root;
        foreach (string seg in fullPath[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            cursor = Path.Combine(cursor, seg);
            if (!Directory.Exists(cursor) && !File.Exists(cursor)) break;
            if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Reparse points are not allowed in media processing paths.");
        }
    }

    private static string NormalizeAudioFormat(string? format) => (format ?? "wav").Trim().ToLowerInvariant() switch
    {
        "wav" or "mp3" or "flac" or "ogg" or "m4a" => format!.Trim().ToLowerInvariant(),
        _ => throw new BackendException("invalid-payload", "Audio target format must be wav, mp3, flac, ogg, or m4a."),
    };

    private static string SanitizeFileBase(string? raw, string fallback)
    {
        string source = string.IsNullOrWhiteSpace(raw) ? fallback : Path.GetFileNameWithoutExtension(raw.Trim());
        string cleaned = string.Concat(source.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_'));
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = "media_output";
        return cleaned.Length > 72 ? cleaned[..72] : cleaned;
    }

    private static int AlignEven(int v) => Math.Max(2, (v + 1) & ~1);

    private static double ParseFraction(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        string[] parts = raw.Split('/', 2);
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
            den > 0 && double.IsFinite(num / den))
            return num / den;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) && double.IsFinite(val) ? val : 0;
    }

    public static string? MimeForMediaExtension(string extension, string kind)
    {
        string ext = extension.ToLowerInvariant();
        if (kind == "video")
        {
            return ext switch
            {
                ".mp4" or ".m4v" => "video/mp4",
                ".webm" => "video/webm",
                ".mov" => "video/quicktime",
                ".mkv" => "video/x-matroska",
                ".avi" => "video/x-msvideo",
                ".mpeg" or ".mpg" => "video/mpeg",
                _ => null,
            };
        }
        if (kind == "audio")
        {
            return ext switch
            {
                ".wav" => "audio/wav",
                ".mp3" => "audio/mpeg",
                ".ogg" or ".opus" => "audio/ogg",
                ".m4a" => "audio/mp4",
                ".flac" => "audio/flac",
                ".aac" => "audio/aac",
                _ => null,
            };
        }
        return null;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }

    private static async Task<bool> TryRunFfmpegAsync(string exe, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken token)
    {
        var res = await RunCaptureAsync(exe, args, timeout, token).ConfigureAwait(false);
        return res.ExitCode == 0;
    }

    private static async Task RunFfmpegCheckedAsync(string exe, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken token, string errorPrefix)
    {
        var res = await RunCaptureAsync(exe, args, timeout, token).ConfigureAwait(false);
        if (res.ExitCode != 0)
        {
            string tail = string.IsNullOrWhiteSpace(res.Stderr) ? "" : " " + TailSummary(res.Stderr);
            throw new BackendException("ffmpeg-failed", errorPrefix + tail);
        }
    }

    private static async Task<bool> TryRunFfmpegWithStdinAsync(string exe, IReadOnlyList<string> args, byte[] stdinBytes, TimeSpan timeout, CancellationToken token)
    {
        var res = await RunCaptureBytesAsync(exe, args, stdinBytes, timeout, token).ConfigureAwait(false);
        return res.ExitCode == 0;
    }

    private static async Task RunFfmpegWithStdinCheckedAsync(string exe, IReadOnlyList<string> args, byte[] stdinBytes, TimeSpan timeout, CancellationToken token, string errorPrefix)
    {
        var res = await RunCaptureBytesAsync(exe, args, stdinBytes, timeout, token).ConfigureAwait(false);
        if (res.ExitCode != 0)
        {
            string tail = string.IsNullOrWhiteSpace(res.Stderr) ? "" : " " + TailSummary(res.Stderr);
            throw new BackendException("ffmpeg-failed", errorPrefix + tail);
        }
    }

    private static async Task<byte[]> RunFfmpegStdoutBytesAsync(string exe, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken token)
    {
        var res = await RunCaptureBytesAsync(exe, args, null, timeout, token).ConfigureAwait(false);
        if (res.ExitCode != 0)
            throw new BackendException("ffmpeg-failed", "FFmpeg media stream extraction failed. " + TailSummary(res.Stderr));
        return res.Stdout;
    }

    private sealed record ProcessTextResult(int ExitCode, string Stdout, string Stderr);
    private sealed record ProcessBytesResult(int ExitCode, byte[] Stdout, string Stderr);

    private static async Task<ProcessTextResult> RunCaptureAsync(string exe, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken token)
    {
        var bytesRes = await RunCaptureBytesAsync(exe, args, null, timeout, token).ConfigureAwait(false);
        return new ProcessTextResult(bytesRes.ExitCode, Encoding.UTF8.GetString(bytesRes.Stdout), bytesRes.Stderr);
    }

    private static async Task<ProcessBytesResult> RunCaptureBytesAsync(
        string exe, IReadOnlyList<string> args, byte[]? stdinBytes, TimeSpan timeout, CancellationToken token)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = stdinBytes is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string a in args) start.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = start };
        if (!proc.Start())
            throw new BackendException("ffmpeg-unavailable", "Could not start FFmpeg subprocess.");

        using var job = TryOwnJob(proc);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);

        Task writeTask = Task.CompletedTask;
        if (stdinBytes is not null)
        {
            writeTask = Task.Run(async () =>
            {
                try
                {
                    await proc.StandardInput.BaseStream.WriteAsync(stdinBytes, cts.Token).ConfigureAwait(false);
                    await proc.StandardInput.BaseStream.FlushAsync(cts.Token).ConfigureAwait(false);
                }
                catch { }
                finally
                {
                    try { proc.StandardInput.Close(); } catch { }
                }
            }, CancellationToken.None);
        }

        Task<byte[]> outTask = ReadAllBytesAsync(proc.StandardOutput.BaseStream, cts.Token);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(cts.Token);

        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            await writeTask.ConfigureAwait(false);
            byte[] stdout = await outTask.ConfigureAwait(false);
            string stderr = await errTask.ConfigureAwait(false);
            return new ProcessBytesResult(proc.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            if (token.IsCancellationRequested) throw;
            throw new BackendException("ffmpeg-timeout", "FFmpeg processing exceeded its time limit.", retryable: true);
        }
    }

    private static IDisposable? TryOwnJob(Process proc)
    {
        try { return OperatingSystem.IsWindows() ? ManagedProcessLifetime.Own(proc) : null; }
        catch { return null; }
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream, CancellationToken token)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, 65536, token).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static string TailSummary(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return "";
        string cleaned = string.Join(" ", stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(3).Select(s => s.Trim()));
        return cleaned.Length > 240 ? cleaned[^240..] : cleaned;
    }
}
