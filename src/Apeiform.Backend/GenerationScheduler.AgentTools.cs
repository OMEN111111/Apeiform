using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend;

internal sealed partial class GenerationScheduler
{
    internal (Guid ProviderId, string ModelId) ResolveImageProvider(Guid? providerId, string? modelId)
    {
        ProviderProfile[] profiles = providers.List()
            .Where(profile => profile.Category == "image" && profile.Enabled == true && profile.Models.Length > 0)
            .ToArray();
        ProviderProfile? profile = providerId is Guid id
            ? profiles.FirstOrDefault(item => item.Id == id)
            : profiles
                .OrderBy(item => ProviderRegistry.IsWorkflow(item.Kind) && item.Kind == "comfyui" ? 0 :
                    item.Models.Any(model => model.Price is not null) ? 1 : 2)
                .ThenBy(item => item.Models.Where(model => model.Price is not null)
                    .Select(model => model.Price!.PerOutput)
                    .DefaultIfEmpty(decimal.MaxValue)
                    .Min())
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        if (profile is null)
        {
            throw new BackendException(
                "material-image-provider-missing",
                providerId is Guid
                    ? "The selected image generation channel is disabled, missing, or has no model."
                    : "No enabled image generation channel is configured. Add an image channel in Settings before creating material textures.");
        }
        string selectedModel = string.IsNullOrWhiteSpace(modelId)
            ? (profile.Models.Where(item => item.Price is not null)
                .OrderBy(item => item.Price!.PerOutput)
                .ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault()?.Id ?? profile.Models[0].Id)
            : modelId.Trim();
        if (profile.Models.All(item => item.Id != selectedModel))
            throw new BackendException("material-image-model-missing", "The selected image model is not available on this channel.");
        return (profile.Id, selectedModel);
    }

    internal async Task<GenerationTask> RunProviderImageTaskAsync(
        string manifestPath,
        Guid canvasId,
        GeneratorSettings settings,
        FrozenInput[] inputs,
        CancellationToken ct)
    {
        if (settings.Category != "image" || settings.Count != 1)
            throw new BackendException("material-image-invalid", "Material texture generation requires exactly one image output.");

        FrozenProvider frozen = providerExecution.Freeze(settings);
        DateTimeOffset now = _clock.GetUtcNow();
        Guid taskId = Guid.NewGuid();
        Guid requestId = Guid.NewGuid();
        Guid projectId;
        using (ProjectStore store = ProjectStore.Open(manifestPath))
        {
            if (store.IsCanvasQueuePaused(canvasId))
                throw new BackendException("material-image-queue-paused", "The canvas task queue is paused. Resume it before generating material textures.");
            projectId = store.GetSnapshot().ProjectId;
            var task = new GenerationTask(
                TaskId: taskId,
                RequestId: requestId,
                ProjectId: projectId,
                CanvasId: canvasId,
                GeneratorId: Guid.NewGuid(),
                Settings: settings,
                Inputs: inputs,
                Outputs: [new GenerationOutput(Guid.NewGuid(), 0, 0, 1, 1, "queued")],
                Status: "queued",
                Priority: 0,
                CreatedAt: now,
                UpdatedAt: now,
                EstimatedCost: frozen.Price?.PerOutput,
                Provider: frozen);
            store.WriteGenerationTasks([providerExecution.Seal(manifestPath, task)]);
        }

        Register(manifestPath);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        while (!deadline.IsCancellationRequested)
        {
            Advance(static (_, _) => { });
            using ProjectStore store = ProjectStore.Open(manifestPath);
            GenerationTask? current = store.GetGenerationTasks(canvasId).FirstOrDefault(item => item.TaskId == taskId);
            if (current is null)
                throw new BackendException("material-image-task-missing", "The material texture generation task disappeared before completion.");
            if (!IsActive(current))
                return current;
            await Task.Delay(200, deadline.Token).ConfigureAwait(false);
        }
        throw new BackendException("material-image-timeout", "Material texture generation timed out before the provider returned a result.");
    }
}
