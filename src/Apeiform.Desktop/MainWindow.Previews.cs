using Apeiform.Contracts;
using Apeiform.Storage;
using Microsoft.Web.WebView2.Core;

namespace Apeiform.Desktop;

internal sealed partial class MainWindow
{
    private const string PreviewHost = "media.apeiform.local.invalid";
    private const int PreviewByteLimit = 8 * 1024 * 1024;
    private const int ModelByteLimit = 48 * 1024 * 1024;
    private readonly SemaphoreSlim previewReaders = new(2);

    private async void ServeAppResource(CoreWebView2Environment environment, CoreWebView2WebResourceRequestedEventArgs args)
    {
        if (IsAppOrigin(args.Request.Uri))
            return;

        var manifest = activeManifest;
        bool validContext = args.ResourceContext is CoreWebView2WebResourceContext.Image or
            CoreWebView2WebResourceContext.Media or
            CoreWebView2WebResourceContext.Fetch or CoreWebView2WebResourceContext.XmlHttpRequest;
        if (manifest is null || args.Request.Method != "GET" || !validContext ||
            !Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host != PreviewHost || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !Guid.TryParseExact(uri.AbsolutePath.AsSpan(1), "D", out var assetId))
        {
            args.Response = environment.CreateWebResourceResponse(Stream.Null, 403, "Forbidden", "");
            return;
        }

        var deferral = args.GetDeferral();
        try
        {
            await previewReaders.WaitAsync(lifetime.Token);
            try
            {
                var image = await ReadActivePreview(manifest, assetId);
                if (image is null || !string.Equals(activeManifest, manifest, StringComparison.OrdinalIgnoreCase))
                {
                    args.Response = environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
                    return;
                }
                var headers = $"Content-Type: {image.Value.ContentType}\r\nX-Content-Type-Options: nosniff\r\n" +
                    $"Access-Control-Allow-Origin: {AppOrigin}\r\nCache-Control: no-store";
                args.Response = environment.CreateWebResourceResponse(new MemoryStream(image.Value.Bytes, writable: false), 200, "OK", headers);
            }
            finally
            {
                previewReaders.Release();
            }
        }
        catch (Exception error) when (error is ProjectException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!IsDisposed)
                args.Response = environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
        }
        finally
        {
            deferral.Complete();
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
