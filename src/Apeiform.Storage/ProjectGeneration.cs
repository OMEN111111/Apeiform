using System.Text;
using Apeiform.Contracts;

namespace Apeiform.Storage;

public sealed partial class ProjectStore
{
    private static void CreateTaskTables(SqliteDatabase database) => database.Execute("""
        CREATE TABLE generation_task(
            id TEXT PRIMARY KEY, request_id TEXT NOT NULL, generator_id TEXT NOT NULL,
            canvas_id TEXT NOT NULL REFERENCES canvas(id) ON DELETE RESTRICT, document TEXT NOT NULL,
            UNIQUE(request_id, generator_id)
        ) STRICT;
        CREATE INDEX generation_task_canvas ON generation_task(canvas_id);
        CREATE TABLE generation_output_node(
            node_id TEXT PRIMARY KEY, task_id TEXT NOT NULL REFERENCES generation_task(id) ON DELETE RESTRICT
        ) STRICT;
        CREATE TABLE canvas_queue_pause(
            canvas_id TEXT PRIMARY KEY REFERENCES canvas(id) ON DELETE CASCADE
        ) STRICT;
        """);

    private const string ReadTasksSql = "SELECT id, request_id, generator_id, canvas_id, document FROM generation_task";

    public GenerationTask[] GetGenerationTasks(Guid? canvasId = null) => InProject(() =>
        (canvasId is Guid id
            ? database.Query(ReadTasksSql + " WHERE canvas_id=? ORDER BY rowid", ReadStoredTask, Id(id))
            : database.Query(ReadTasksSql + " ORDER BY rowid", ReadStoredTask)).ToArray());

    public void WriteGenerationTasks(IReadOnlyList<GenerationTask> tasks) => InProject(() =>
    {
        if (tasks is null || tasks.Any(task => task is null) ||
            tasks.Select(task => task.TaskId).Distinct().Count() != tasks.Count)
        {
            throw InvalidTask("Task updates must contain distinct task identifiers.");
        }
        if (tasks.Count > 0)
        {
            database.Transaction(() =>
            {
                foreach (var task in tasks)
                    WriteTask(task);
            });
        }
        return true;
    });

    public bool IsCanvasQueuePaused(Guid canvasId) => InProject(() =>
        database.Query("SELECT 1 FROM canvas_queue_pause WHERE canvas_id=?", row => row.Integer(0), Id(canvasId)).Count > 0);

    public void SetCanvasQueuePaused(Guid canvasId, bool paused) => InProject(() =>
    {
        RequireTaskCanvas(canvasId);
        if (paused)
            database.Execute("INSERT INTO canvas_queue_pause(canvas_id) VALUES(?) ON CONFLICT(canvas_id) DO NOTHING", Id(canvasId));
        else
            database.Execute("DELETE FROM canvas_queue_pause WHERE canvas_id=?", Id(canvasId));
        return true;
    });

    private GenerationTask ReadStoredTask(SqliteDatabase.Statement row)
    {
        var task = Decode<GenerationTask>(Encoding.UTF8.GetBytes(row.Text(4)));
        if (task.TaskId != ReadId(row.Text(0)) || task.RequestId != ReadId(row.Text(1)) ||
            task.GeneratorId != ReadId(row.Text(2)) || task.CanvasId != ReadId(row.Text(3)) || task.ProjectId != manifest.ProjectId)
        {
            throw Corrupt("A stored generation task does not match its index.");
        }
        try { ValidateTaskShape(task); }
        catch (ProjectException) { throw Corrupt("A stored generation task has invalid information."); }
        return task;
    }

    private void WriteTask(GenerationTask task)
    {
        ValidateTaskShape(task);
        if (task.ProjectId != manifest.ProjectId)
            throw InvalidTask("The generation task belongs to a different project.");
        RequireTaskCanvas(task.CanvasId);
        var taskId = Id(task.TaskId);
        var previous = database.Query(ReadTasksSql + " WHERE id=?", ReadStoredTask, taskId).SingleOrDefault();
        var payload = Encoding.UTF8.GetString(Encode(task));
        if (previous is null)
        {
            var sameRequest = database.Query("SELECT id FROM generation_task WHERE request_id=? AND generator_id=?",
                row => row.Text(0), Id(task.RequestId), Id(task.GeneratorId));
            if (sameRequest.Count != 0)
                throw TaskConflict();
            database.Execute("INSERT INTO generation_task(id, request_id, generator_id, canvas_id, document) VALUES(?, ?, ?, ?, ?)",
                taskId, Id(task.RequestId), Id(task.GeneratorId), Id(task.CanvasId), payload);
            foreach (var output in task.Outputs)
                database.Execute("INSERT INTO generation_output_node(node_id, task_id) VALUES(?, ?)", Id(output.NodeId), taskId);
        }
        else
        {
            ValidateTaskUpdate(previous, task);
            database.Execute("UPDATE generation_task SET document=? WHERE id=?", payload, taskId);
            for (var index = previous.Outputs.Length; index < task.Outputs.Length; index++)
                database.Execute("INSERT INTO generation_output_node(node_id, task_id) VALUES(?, ?)", Id(task.Outputs[index].NodeId), taskId);
        }
        RecordTaskAssets(task, previous);
    }

    private void RequireTaskCanvas(Guid canvasId)
    {
        if (canvasId == Guid.Empty ||
            database.Query("SELECT 1 FROM canvas WHERE id=?", row => row.Integer(0), Id(canvasId)).Count == 0)
        {
            throw new ProjectException("canvas_missing", "The selected canvas no longer exists.");
        }
    }

    private void RecordTaskAssets(GenerationTask task, GenerationTask? previous)
    {
        for (var index = 0; index < task.Inputs.Length; index++)
        {
            var input = task.Inputs[index];
            if (input.DependencyTaskId is Guid dependency &&
                (previous is null || previous.Inputs[index].AssetId is null && input.AssetId is not null))
            {
                var upstream = database.Query(ReadTasksSql + " WHERE id=? AND canvas_id=?", ReadStoredTask,
                    Id(dependency), Id(task.CanvasId)).SingleOrDefault();
                var output = upstream?.Outputs.SingleOrDefault(row => row.NodeId == input.NodeId);
                if (dependency == task.TaskId || output is null || (input.AssetId.HasValue && input.AssetId != output.AssetId))
                    throw InvalidTask("A pending dependency points to an output outside this canvas.");
            }
            if (input.AssetId is Guid assetId && (previous is null || previous.Inputs[index].AssetId is null))
                InsertTaskAsset(task.TaskId, index, assetId, input.AssetHash!);
        }
        for (var index = 0; index < task.Outputs.Length; index++)
        {
            if (task.Outputs[index].AssetId is Guid assetId && (previous is null || index >= previous.Outputs.Length || previous.Outputs[index].AssetId is null))
            {
                var asset = FindAssetRow(assetId);
                InsertTaskAsset(task.TaskId, task.Inputs.Length + index, assetId, asset.ImportedSha);
            }
        }
    }

    private void InsertTaskAsset(Guid taskId, int position, Guid assetId, string hash) =>
        database.Execute("INSERT INTO history_asset_ref(task_id, position, asset_id, execution_sha) VALUES(?, ?, ?, ?)",
            Id(taskId), position, Id(assetId), hash);

    private static bool IsWorkflowTask(GenerationTask task) => task.Provider?.Kind is "comfyui" or "comfy-v2";

    private static void ValidateTaskShape(GenerationTask task)
    {
        if (task.TaskId == Guid.Empty || task.RequestId == Guid.Empty || task.CanvasId == Guid.Empty ||
            task.GeneratorId == Guid.Empty || task.ProjectId == Guid.Empty || task.RetryOf == Guid.Empty ||
            task.SubmissionGroupId == Guid.Empty ||
            task.Settings is null || task.Settings.Category is not ("image" or "model" or "video") ||
            string.IsNullOrWhiteSpace(task.Settings.Channel) || string.IsNullOrWhiteSpace(task.Settings.Model) ||
            task.Settings.Count < 1 || task.Inputs is null || task.Outputs is null ||
            (IsWorkflowTask(task) ? task.Outputs.Length is < 1 or > 8 : task.Outputs.Length != task.Settings.Count) ||
            string.IsNullOrWhiteSpace(task.Status) || task.CreatedAt > task.UpdatedAt ||
            task.EstimatedCost < 0 || task.ActualCost < 0 || task.RemoteTaskId is { Length: > 160 } ||
            task.ExecutionWorkflow is { Length: > 400000 } || task.DispatchProof is { Length: not 64 } ||
            (task.Provider is null && (task.RemoteTaskId is not null || task.ExecutionWorkflow is not null || task.DispatchProof is not null)) ||
            (task.Provider is { } provider && (provider.Id == Guid.Empty || provider.Revision == Guid.Empty || provider.Id != task.Settings.ProviderId)))
        {
            throw InvalidTask("The generation task has invalid identifiers, settings, or timing.");
        }
        if (task.Inputs.Any(input => input is null || input.NodeId == Guid.Empty || string.IsNullOrWhiteSpace(input.Kind) ||
                input.AssetId == Guid.Empty || input.DependencyTaskId == Guid.Empty ||
                (input.AssetId is Guid ? !IsContentHash(input.AssetHash) : input.AssetHash is not null)) ||
            task.Inputs.Select(input => (input.NodeId, Slot: input.Slot ?? string.Empty)).Distinct().Count() != task.Inputs.Length ||
            task.Outputs.Any(output => output is null || output.NodeId == Guid.Empty || output.AssetId == Guid.Empty ||
                !BoundedCoordinate(output.X) || !BoundedCoordinate(output.Y) ||
                !BoundedCoordinate(output.Width) || output.Width <= 0 || !BoundedCoordinate(output.Height) || output.Height <= 0 ||
                string.IsNullOrWhiteSpace(output.Status)) ||
            task.Outputs.Select(output => output.NodeId).Distinct().Count() != task.Outputs.Length)
        {
            throw InvalidTask("The generation task has invalid inputs or outputs.");
        }
    }

    private static bool IsContentHash(string? value) => value?.Length == 64 && value.All(Uri.IsHexDigit);

    private static void ValidateTaskUpdate(GenerationTask previous, GenerationTask next)
    {
        if (previous.RequestId != next.RequestId || previous.SubmissionGroupId != next.SubmissionGroupId || previous.ProjectId != next.ProjectId ||
            previous.CanvasId != next.CanvasId || previous.GeneratorId != next.GeneratorId ||
            previous.CreatedAt != next.CreatedAt || previous.RetryOf != next.RetryOf || previous.Settings != next.Settings ||
            previous.EstimatedCost != next.EstimatedCost || previous.Provider != next.Provider || previous.DispatchProof != next.DispatchProof ||
            (previous.RemoteTaskId is not null && previous.RemoteTaskId != next.RemoteTaskId) ||
            (previous.ExecutionWorkflow is not null && previous.ExecutionWorkflow != next.ExecutionWorkflow) ||
            previous.Inputs.Length != next.Inputs.Length ||
            (IsWorkflowTask(previous) ? next.Outputs.Length < previous.Outputs.Length || next.Outputs.Length > 8 : previous.Outputs.Length != next.Outputs.Length))
        {
            throw TaskConflict();
        }

        for (var index = 0; index < previous.Inputs.Length; index++)
        {
            var before = previous.Inputs[index];
            var after = next.Inputs[index];
            if (before == after)
                continue;
            if (before.AssetId is not null || before.DependencyTaskId is null || after.AssetId is null ||
                before != (after with { AssetId = null, AssetHash = null }))
            {
                throw TaskConflict();
            }
        }

        for (var index = 0; index < previous.Outputs.Length; index++)
        {
            var before = previous.Outputs[index];
            var after = next.Outputs[index];
            if (before.NodeId != after.NodeId || before.X != after.X || before.Y != after.Y ||
                before.Width != after.Width || before.Height != after.Height ||
                (before.AssetId is not null && before.AssetId != after.AssetId))
            {
                throw TaskConflict();
            }
        }
    }

    private static ProjectException InvalidTask(string message) => new("invalid_task", message);

    private static ProjectException TaskConflict() =>
        new("task_conflict", "The generation task differs from its frozen request or reserved outputs.");
}
