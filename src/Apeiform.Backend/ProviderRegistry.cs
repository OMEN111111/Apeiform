using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Apeiform.Contracts;

namespace Apeiform.Backend;

internal sealed class ProviderRegistry(string dataDirectory)
{
    private readonly string directory = Path.Combine(dataDirectory, "providers");
    private string FilePath => Path.Combine(directory, "accounts.json");

    internal ProviderProfile[] List() => Read().Select(entry => Normalize(entry).Profile).ToArray();

    internal ProviderAccount Require(Guid id)
    {
        ProviderAccount entry = Read().SingleOrDefault(entry => entry.Profile.Id == id)
            ?? throw new BackendException("provider-unavailable", "The selected channel or account does not exist.");
        return Normalize(entry);
    }

    internal ProviderAccount Require(FrozenProvider binding)
    {
        var account = Require(binding.Id);
        if (account.Profile.Revision != binding.Revision)
            throw new BackendException("provider-changed", "The channel's configuration changed since submission. Check the original task before running again.");
        return account;
    }

    internal ProviderProfile Save(SaveProviderRequest request)
    {
        var profiles = Read();
        var next = request.Profile ?? throw Invalid("A channel profile is required.");
        var existing = profiles.SingleOrDefault(entry => entry.Profile.Id == next.Id);
        if (next.Id != Guid.Empty && (existing is null || existing.Profile.Revision != next.Revision))
            throw new BackendException("provider-revision-conflict", "Refresh the account settings before saving.");
        if (request.ClearCredential && request.Credential is not null)
            throw Invalid("Choose whether to replace or clear the credential.");
        string? credential = request.ClearCredential ? null : request.Credential ?? existing?.Credential;
        if (credential is not null && (credential.Length is < 1 or > 4096 || credential.Any(char.IsControl)))
            throw Invalid("The authentication header requires a single value.");

        next = Validate(next with { Enabled = next.Enabled ?? true }, credential) with
        {
            Id = existing?.Profile.Id ?? Guid.NewGuid(),
            Revision = Guid.NewGuid(),
            HasCredential = credential is not null,
            Enabled = next.Enabled ?? true,
        };
        if (existing is not null)
        {
            var equivalent = next with { Revision = existing.Profile.Revision };
            if (string.Equals(credential, existing.Credential, StringComparison.Ordinal) &&
                JsonSerializer.Serialize(equivalent, PipeProtocol.Json) == JsonSerializer.Serialize(existing.Profile, PipeProtocol.Json))
                next = equivalent;
        }
        Write([.. profiles.Where(entry => entry.Profile.Id != next.Id), new ProviderAccount(next, credential)]);
        return next;
    }

    internal ProviderAccount BuildTransient(SaveProviderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Profile is null) throw Invalid("Provider settings are required.");
        if (request.ClearCredential && request.Credential is not null)
            throw Invalid("Choose whether to replace or clear the credential.");
        ProviderAccount? existing = request.Profile.Id == Guid.Empty ? null : Read().SingleOrDefault(entry => entry.Profile.Id == request.Profile.Id);
        string? entered = string.IsNullOrEmpty(request.Credential) ? null : request.Credential;
        string? credential = request.ClearCredential ? null : entered ?? existing?.Credential;
        if (credential is not null && (credential.Length is < 1 or > 4096 || credential.Any(char.IsControl)))
            throw Invalid("The authentication header requires a single value.");
        ProviderProfile draft = string.IsNullOrWhiteSpace(request.Profile.Name)
            ? request.Profile with { Name = "Draft" }
            : request.Profile;
        return Normalize(new ProviderAccount(Validate(draft with { Enabled = draft.Enabled ?? true }, credential), credential));
    }

    internal bool Delete(Guid id)
    {
        var profiles = Read();
        if (profiles.All(entry => entry.Profile.Id != id)) return false;
        Write([.. profiles.Where(entry => entry.Profile.Id != id)]);
        return true;
    }

    private static ProviderProfile Validate(ProviderProfile profile, string? credential)
    {
        if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 100 ||
            profile.Kind is not ("json-api" or "comfyui" or "comfy-v2") || profile.Category is not ("image" or "model" or "video") ||
            profile.Models is null || profile.Models.Length > 128)
            throw Invalid("Enter a name, channel type, media category and model list.");
        if (!Uri.TryCreate(profile.Endpoint, UriKind.Absolute, out Uri? endpoint) ||
            endpoint.Scheme is not ("https" or "http") || (endpoint.Scheme == "http" && credential is not null && !endpoint.IsLoopback) ||
            endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0)
            throw Invalid("Enter an HTTP or HTTPS base URL with no user information or query. Non-loopback credentials require HTTPS.");
        if (profile.Header is { } header && (header.Length is < 1 or > 64 ||
            !header.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
            header.ToLowerInvariant() is "host" or "cookie" or "connection" or "content-type" or "content-length" or "transfer-encoding" or "idempotency-key" ||
            header.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)))
            throw Invalid("This authentication header is invalid or reserved.");
        if (credential is not null && profile.Header is null)
            throw Invalid("Choose the header used by the endpoint for this credential.");
        if (profile.Kind == "comfy-v2" && ((credential is not null && (!string.Equals(profile.Header, "Authorization", StringComparison.OrdinalIgnoreCase) ||
            !credential.StartsWith("Bearer ", StringComparison.Ordinal) || credential.Length <= 7)) || (!endpoint.IsLoopback && credential is null)))
            throw Invalid("A remote Comfy API v2 instance requires an Authorization header with its Bearer API key.");
        if (profile.Models.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id) || item.Id.Length > 160 ||
            item.Id.Any(char.IsControl) || string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 160) ||
            profile.Models.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != profile.Models.Length)
            throw Invalid("Model IDs must be unique and have a display name.");

        foreach (var model in profile.Models)
        {
            if (model.Price is { } price && (price.PerOutput is < 0 or > 1_000_000_000m || !CustomJsonApi.CurrencyCode(price.Currency) ||
                price.Version is not { Length: > 0 and <= 80 } || price.Source is not { Length: > 0 and <= 300 } ||
                (profile.Api?.Currency is { } billed && billed != price.Currency)))
                throw Invalid("A per-output estimate requires a currency, source and price-table version matching the account currency.");
            if (IsWorkflow(profile.Kind))
            {
                var graph = ComfyWorkflow.Parse(model);
                ComfyWorkflow.ValidateImportOutputs(model, graph);
                if (profile.Kind == "comfy-v2" && model.Outputs is not { Length: > 0 } && model.OutputEndpoints is not { Length: > 0 })
                    throw Invalid("Choose the formal output nodes when importing a Comfy API v2 workflow.");
            }
            else if (model.Workflow is not null || model.Bindings is not null || model.Outputs is not null ||
                model.OutputEndpoints is not null || model.Ignored is not null || model.Pinned is not null ||
                model.DefaultsOnly is not null || model.BindingVersion is not null || model.Schema is not null)
                throw Invalid("Workflow settings belong to ComfyUI channels.");
        }
        if (profile.Kind == "json-api") CustomJsonApi.Validate(profile.Api);
        else if (profile.Api is not null) throw Invalid("A ComfyUI channel uses its own workflow protocol.");
        if (profile.Managed is { } managed && (profile.Kind != "comfyui" || endpoint.Scheme != "http" || endpoint.Host != "127.0.0.1" ||
            endpoint.AbsolutePath != "/" || credential is not null || managed.IdleSeconds is < 0 or > 86400 ||
            !Path.IsPathFullyQualified(managed.PythonPath) || !Path.IsPathFullyQualified(managed.EntryPoint) ||
            Path.GetFileName(managed.PythonPath) is not ("python.exe" or "python3.exe") || Path.GetFileName(managed.EntryPoint) != "main.py" ||
            !File.Exists(managed.PythonPath) || !File.Exists(managed.EntryPoint) ||
            (managed.PackagesDirectory is { } packages && (!Path.IsPathFullyQualified(packages) || !Directory.Exists(packages))) ||
            (managed.ModelsConfig is { } models && (!Path.IsPathFullyQualified(models) || !File.Exists(models)))))
            throw Invalid("Managed ComfyUI requires an existing Python, a ComfyUI main.py, and an unauthenticated 127.0.0.1 HTTP address.");
        return profile with { Name = profile.Name.Trim(), Endpoint = endpoint.AbsoluteUri.TrimEnd('/') + "/" };
    }

    private static ProviderAccount Normalize(ProviderAccount account) =>
        account with { Profile = account.Profile with { Enabled = account.Profile.Enabled ?? true } };

    private ProviderAccount[] Read()
    {
        if (!Directory.Exists(directory)) return [];
        CheckLocal(directory);
        if (!File.Exists(FilePath)) return [];
        CheckLocal(FilePath);
        using var file = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try
        {
            if (file.Length > 8 * 1024 * 1024) throw new JsonException();
            return JsonSerializer.Deserialize<ProviderAccount[]>(file, PipeProtocol.Json)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new BackendException("provider-config-invalid", "Channel settings could not be read.");
        }
    }

    private void Write(ProviderAccount[] entries)
    {
        Directory.CreateDirectory(directory);
        CheckLocal(directory);
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var owner = identity.User ?? throw new UnauthorizedAccessException();
            var access = new DirectorySecurity();
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            access.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(directory).SetAccessControl(access);
        }
        if (File.Exists(FilePath)) CheckLocal(FilePath);
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, entries, PipeProtocol.Json);
                if (file.Length > 8 * 1024 * 1024) throw Invalid("The combined channel settings exceed the storage limit.");
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static void CheckLocal(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Channel settings cannot use a linked directory or file.");
    }

    internal static BackendException Invalid(string message) => new("invalid-provider", message);
    internal static bool IsWorkflow(string kind) => kind is "comfyui" or "comfy-v2";
}

internal sealed record ProviderAccount(ProviderProfile Profile, string? Credential);
