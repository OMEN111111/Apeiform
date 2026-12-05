using System.Globalization;
using Apeiform.Backend;
using Apeiform.Contracts;
using Apeiform.Storage;
using Microsoft.Web.WebView2.Core;

namespace Apeiform.Desktop;

internal sealed partial class MainWindow
{
    private const string PreviewHost = "media.apeiform.local.invalid";
    private const int PreviewByteLimit = 8 * 1024 * 1024;
    private const int ModelByteLimit = 48 * 1024 * 1024;
    private const int MediaChunkLimit = 2 * 1024 * 1024;
    private readonly SemaphoreSlim previewReaders = new(4);
    private readonly SemaphoreSlim mediaStreamReaders = new(4);

    private async void ServeAppResource(CoreWebView2Environment environment, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (IsAppOrigin(args.Request.Uri))
            return;

        var manifest = activeManifest;
        bool validContext = args.ResourceContext is CoreWebView2WebResourceContext.Image or
            CoreWebView2WebResourceContext.Media or
            CoreWebView2WebResourceContext.Fetch or CoreWebView2WebResourceContext.XmlHttpRequest;
        bool isHead = args.Request.Method == "HEAD";
        if (manifest is null || (!isHead && args.Request.Method != "GET") || !validContext ||
            !Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host != PreviewHost || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !Guid.TryParseExact(uri.AbsolutePath.AsSpan(1), "D", out var assetId))
        {
            args.Response = environment.CreateWebResourceResponse(Stream.Null, 403, "Forbidden", "");
            return;
        }

        ParsePreviewQuery(uri.Query, out bool wantPoster, out bool wantProxy);
        var deferral = args.GetDeferral();
        try
        {
            if (wantPoster)
            {
                await previewReaders.WaitAsync(lifetime.Token);
                try
                {
                    var posterBytes = await RunWithBusyRetryAsync(manifest,
                        () => MediaCodec.EnsurePosterBytesAsync(manifest, assetId, launch.DataDirectory, lifetime.Token));
                    if (!string.Equals(activeManifest, manifest, StringComparison.OrdinalIgnoreCase))
                    {
                        args.Response = environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
                        return;
                    }
                    var headers = $"Content-Type: image/jpeg\r\nContent-Length: {posterBytes.Length}\r\n" +
                        $"X-Content-Type-Options: nosniff\r\nAccess-Control-Allow-Origin: {AppOrigin}\r\nCache-Control: no-store";
                    Stream body = isHead ? Stream.Null : new MemoryStream(posterBytes, writable: false);
                    args.Response = environment.CreateWebResourceResponse(body, 200, "OK", headers);
                    return;
                }
                finally
                {
                    previewReaders.Release();
                }
            }

            string? kind = await RunWithBusyRetryAsync(manifest, () => Task.Run(() =>
            {
                using var project = ProjectStore.Open(manifest);
                return project.ResolveAssetForProcessing(assetId).Kind;
            }, lifetime.Token));
            if (kind is null || !string.Equals(activeManifest, manifest, StringComparison.OrdinalIgnoreCase))
            {
                args.Response = environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
                return;
            }

            if (kind is "video" or "audio")
            {
                await mediaStreamReaders.WaitAsync(lifetime.Token);
                try
                {
                    var resolved = await RunWithBusyRetryAsync(manifest,
                        () => MediaCodec.ResolveStreamMediaAsync(manifest, assetId, wantProxy, launch.DataDirectory, lifetime.Token));
                    if (!string.Equals(activeManifest, manifest, StringComparison.OrdinalIgnoreCase))
                    {
                        args.Response = environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
                        return;
                    }

                    string? rangeHeader = null;
                    try
                    {
                        if (args.Request.Headers.Contains("Range"))
                            rangeHeader = args.Request.Headers.GetHeader("Range");
                    }
                    catch { }

                    using var fs = new FileStream(resolved.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    long totalLength = fs.Length;
                    if (totalLength <= 0)
                    {
                        args.Response = environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
                        return;
                    }

                    string baseHeaders = $"Content-Type: {resolved.ContentType}\r\nAccept-Ranges: bytes\r\n" +
                        $"X-Content-Type-Options: nosniff\r\nAccess-Control-Allow-Origin: {AppOrigin}\r\nCache-Control: no-store";

                    if (isHead)
                    {
                        args.Response = environment.CreateWebResourceResponse(
                            Stream.Null, 200, "OK", $"{baseHeaders}\r\nContent-Length: {totalLength}");
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(rangeHeader))
                    {
                        if (!TryParseByteRange(rangeHeader, totalLength, out long start, out long end))
                        {
                            args.Response = environment.CreateWebResourceResponse(
                                Stream.Null, 416, "Range Not Satisfiable", $"{baseHeaders}\r\nContent-Range: bytes */{totalLength}");
                            return;
                        }
                        end = Math.Min(end, start + MediaChunkLimit - 1);
                        int count = checked((int)(end - start + 1));
                        fs.Seek(start, SeekOrigin.Begin);
                        byte[] chunk = await ReadExactUpToAsync(fs, count, lifetime.Token);
                        if (chunk.Length == 0)
                        {
                            args.Response = environment.CreateWebResourceResponse(
                                Stream.Null, 416, "Range Not Satisfiable", $"{baseHeaders}\r\nContent-Range: bytes */{totalLength}");
                            return;
                        }
                        long actualEnd = start + chunk.Length - 1;
                        var headers = $"{baseHeaders}\r\nContent-Range: bytes {start}-{actualEnd}/{totalLength}\r\nContent-Length: {chunk.Length}";
                        args.Response = environment.CreateWebResourceResponse(new MemoryStream(chunk, writable: false), 206, "Partial Content", headers);
                        return;
                    }

                    if (totalLength <= PreviewByteLimit)
                    {
                        byte[] full = await ReadExactUpToAsync(fs, checked((int)totalLength), lifetime.Token);
                        var headers = $"{baseHeaders}\r\nContent-Length: {full.Length}";
                        args.Response = environment.CreateWebResourceResponse(new MemoryStream(full, writable: false), 200, "OK", headers);
                        return;
                    }

                    int initialCount = (int)Math.Min(MediaChunkLimit, totalLength);
                    byte[] initialChunk = await ReadExactUpToAsync(fs, initialCount, lifetime.Token);
                    var partialHeaders = $"{baseHeaders}\r\nContent-Range: bytes 0-{initialChunk.Length - 1}/{totalLength}\r\nContent-Length: {initialChunk.Length}";
                    args.Response = environment.CreateWebResourceResponse(new MemoryStream(initialChunk, writable: false), 206, "Partial Content", partialHeaders);
                    return;
                }
                finally
                {
                    mediaStreamReaders.Release();
                }
            }

            await previewReaders.WaitAsync(lifetime.Token);
            try
            {
                var image = await ReadActivePreview(manifest, assetId);
                if (image is null || !string.Equals(activeManifest, manifest, StringComparison.OrdinalIgnoreCase))
                {
                    args.Response = environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
                    return;
                }
                var headers = $"Content-Type: {image.Value.ContentType}\r\nContent-Length: {image.Value.Bytes.Length}\r\n" +
                    $"X-Content-Type-Options: nosniff\r\nAccess-Control-Allow-Origin: {AppOrigin}\r\nCache-Control: no-store";
                Stream body = isHead ? Stream.Null : new MemoryStream(image.Value.Bytes, writable: false);
                args.Response = environment.CreateWebResourceResponse(body, 200, "OK", headers);
            }
            finally
            {
                previewReaders.Release();
            }
        }
        catch (Exception error) when (error is BackendException or ProjectException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!IsDisposed)
                args.Response = environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private static void ParsePreviewQuery(string query, out bool wantPoster, out bool wantProxy)
    {
        wantPoster = false;
        wantProxy = false;
        if (string.IsNullOrEmpty(query)) return;
        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string key = eq >= 0 ? part[..eq] : part;
            string val = eq >= 0 ? part[(eq + 1)..] : "";
            if (key.Equals("poster", StringComparison.OrdinalIgnoreCase) && val is "1" or "true" or "")
                wantPoster = true;
            else if (key.Equals("proxy", StringComparison.OrdinalIgnoreCase) && val is "1" or "true" or "")
                wantProxy = true;
        }
    }

    private static bool TryParseByteRange(string header, long totalLength, out long start, out long end)
    {
        start = 0;
        end = totalLength - 1;
        if (totalLength <= 0 || string.IsNullOrWhiteSpace(header)) return false;
        string trimmed = header.Trim();
        if (!trimmed.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || trimmed.Contains(','))
            return false;
        string spec = trimmed["bytes=".Length..].Trim();
        int dash = spec.IndexOf('-');
        if (dash < 0) return false;
        string startPart = spec[..dash].Trim();
        string endPart = spec[(dash + 1)..].Trim();
        if (startPart.Length == 0)
        {
            if (!long.TryParse(endPart, NumberStyles.None, CultureInfo.InvariantCulture, out long suffixLen) || suffixLen <= 0)
                return false;
            start = Math.Max(0, totalLength - suffixLen);
            end = totalLength - 1;
            return true;
        }
        if (!long.TryParse(startPart, NumberStyles.None, CultureInfo.InvariantCulture, out start) || start < 0 || start >= totalLength)
            return false;
        if (endPart.Length == 0)
        {
            end = totalLength - 1;
            return true;
        }
        if (!long.TryParse(endPart, NumberStyles.None, CultureInfo.InvariantCulture, out end) || end < start)
            return false;
        end = Math.Min(end, totalLength - 1);
        return true;
    }

    private static async Task<byte[]> ReadExactUpToAsync(Stream stream, int maxBytes, CancellationToken token)
    {
        byte[] buffer = new byte[maxBytes];
        int totalRead = 0;
        while (totalRead < maxBytes)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead, maxBytes - totalRead), token);
            if (read == 0) break;
            totalRead += read;
        }
        return totalRead == maxBytes ? buffer : buffer[..totalRead];
    }

    private async Task<T> RunWithBusyRetryAsync<T>(string manifest, Func<Task<T>> action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return await action(); }
            catch (ProjectException error) when (error.Code == "project_busy" && attempt < 3)
            {
                if (!string.Equals(activeManifest, manifest, StringComparison.OrdinalIgnoreCase))
                    throw new OperationCanceledException();
                await Task.Delay(35 << attempt, lifetime.Token);
            }
        }
    }

    private async Task<(byte[] Bytes, string ContentType)?> ReadActivePreview(string manifest, Guid assetId)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return await Task.Run(() => ReadPreview(manifest, assetId), lifetime.Token); }
            catch (ProjectException error) when (error.Code == "project_busy" && attempt < 3)
            {
                if (!string.Equals(activeManifest, manifest, StringComparison.OrdinalIgnoreCase)) return null;
                await Task.Delay(35 << attempt, lifetime.Token);
            }
        }
    }

    private static (byte[] Bytes, string ContentType)? ReadPreview(string manifest, Guid assetId)
    {
        Stream source;
        string extension;
        string kind;
        using (var project = ProjectStore.Open(manifest))
            source = project.OpenAssetRead(assetId, out extension, out kind);
        using (source)
        {
            if (kind == "model")
            {
                var modelMime = extension.ToLowerInvariant() switch
                {
                    ".glb" => "model/gltf-binary",
                    ".gltf" => "model/gltf+json",
                    ".obj" or ".stl" or ".usdz" or ".usda" or ".fbx" => "application/octet-stream",
                    _ => null,
                };
                if (modelMime is null || source.Length is <= 0 or > ModelByteLimit)
                    return null;
                var modelBytes = new byte[(int)source.Length];
                source.ReadExactly(modelBytes);
                return (modelBytes, modelMime);
            }
            if (kind == "video")
            {
                var videoMime = extension.ToLowerInvariant() switch
                {
                    ".mp4" or ".m4v" => "video/mp4",
                    ".webm" => "video/webm",
                    ".mov" => "video/quicktime",
                    ".mkv" => "video/x-matroska",
                    ".avi" => "video/x-msvideo",
                    _ => null,
                };
                if (videoMime is null || source.Length is <= 0 or > ModelByteLimit)
                    return null;
                var videoBytes = new byte[(int)source.Length];
                source.ReadExactly(videoBytes);
                return (videoBytes, videoMime);
            }
            if (kind == "audio")
            {
                var audioMime = extension.ToLowerInvariant() switch
                {
                    ".wav" => "audio/wav",
                    ".mp3" => "audio/mpeg",
                    ".ogg" or ".opus" => "audio/ogg",
                    ".m4a" => "audio/mp4",
                    ".flac" => "audio/flac",
                    ".aac" => "audio/aac",
                    _ => null,
                };
                if (audioMime is null || source.Length is <= 0 or > ModelByteLimit)
                    return null;
                var audioBytes = new byte[(int)source.Length];
                source.ReadExactly(audioBytes);
                return (audioBytes, audioMime);
            }
            var contentType = extension.ToLowerInvariant() switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                ".bmp" => "image/bmp",
                _ => null,
            };
            if ((kind != "image" && kind != "mask") || contentType is null || source.Length is <= 0 or > PreviewByteLimit)
                return null;

            var bytes = new byte[(int)source.Length];
            source.ReadExactly(bytes);
            return (bytes, contentType);
        }
    }
}
