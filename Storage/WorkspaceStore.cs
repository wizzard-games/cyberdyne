using System.Text.Json;
namespace Cyberdyne.Storage;

public sealed class WorkspaceStore
{
    private readonly string _dataRoot;
    private readonly TimeProvider _timeProvider;

    public WorkspaceStore(CyberdyneStorageOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _dataRoot = options.DataRoot;
        _timeProvider = timeProvider;
    }

    public string DataRoot => _dataRoot;

    public async Task<IReadOnlyList<WorkspaceRecord>> ListWorkspacesAsync(CancellationToken cancellationToken = default)
    {
        var root = WorkspacesRoot();
        if (!Directory.Exists(root))
        {
            return [];
        }

        var workspaces = new List<WorkspaceRecord>();
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var file = Path.Combine(dir, "workspace.json");
            if (!File.Exists(file))
            {
                continue;
            }

            var workspace = await ReadJsonAsync<WorkspaceRecord>(file, cancellationToken);
            if (workspace is not null)
            {
                workspaces.Add(workspace);
            }
        }

        return workspaces
            .OrderBy(workspace => workspace.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public Task<WorkspaceRecord?> GetWorkspaceAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!WorkspaceKeys.IsValid(key))
        {
            return Task.FromResult<WorkspaceRecord?>(null);
        }

        return ReadJsonAsync<WorkspaceRecord>(WorkspaceFile(key), cancellationToken);
    }

    public async Task<WorkspaceRecord> CreateWorkspaceAsync(
        string name,
        string? requestedKey,
        string? rootPath,
        CancellationToken cancellationToken) =>
        await CreateWorkspaceAsync(name, requestedKey, rootPath, null, cancellationToken);

    public async Task<WorkspaceRecord> CreateWorkspaceAsync(
        string name,
        string? requestedKey,
        string? rootPath,
        WorkspaceKnowledgeConfig? knowledge = null,
        CancellationToken cancellationToken = default)
    {
        name = RequireText(name, "Workspace name is required.");
        var key = string.IsNullOrWhiteSpace(requestedKey) ? WorkspaceKeys.Slugify(name) : requestedKey.Trim();

        if (!WorkspaceKeys.IsValid(key))
        {
            throw new ArgumentException("Workspace key must be 3-64 lowercase letters, numbers, or hyphens.");
        }

        var directory = WorkspaceDirectory(key);
        if (Directory.Exists(directory))
        {
            throw new ArgumentException($"Workspace '{key}' already exists.");
        }

        var now = _timeProvider.GetUtcNow();
        var workspace = new WorkspaceRecord(
            key,
            name,
            string.IsNullOrWhiteSpace(rootPath) ? null : rootPath.Trim(),
            now,
            now,
            knowledge);

        Directory.CreateDirectory(directory);
        await WriteNewJsonAsync(WorkspaceFile(key), workspace, key, cancellationToken);
        return workspace;
    }

    public async Task<WorkspaceRecord> SetStrictValidationAsync(
        string key,
        bool strictValidation,
        CancellationToken cancellationToken = default)
    {
        var existing = await GetWorkspaceAsync(key, cancellationToken)
            ?? throw new ArgumentException($"Workspace '{key}' was not found.");

        var knowledge = (existing.Knowledge ?? new WorkspaceKnowledgeConfig()) with
        {
            StrictValidation = strictValidation
        };
        var updated = existing with
        {
            Knowledge = knowledge,
            UpdatedAt = _timeProvider.GetUtcNow()
        };

        await WriteReplaceJsonAsync(WorkspaceFile(existing.Key), updated, cancellationToken);
        return updated;
    }

    private string WorkspacesRoot() => Path.Combine(_dataRoot, "workspaces");

    private string WorkspaceDirectory(string key) => Path.Combine(WorkspacesRoot(), key);

    private string WorkspaceFile(string key) => Path.Combine(WorkspaceDirectory(key), "workspace.json");

    private static string RequireText(string? value, string message)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(message);
        }

        return value.Trim();
    }

    private static async Task<T?> ReadJsonAsync<T>(string file, CancellationToken cancellationToken)
    {
        if (!File.Exists(file))
        {
            return default;
        }

        await using var stream = File.OpenRead(file);
        return await JsonSerializer.DeserializeAsync<T>(stream, CyberdyneJson.Indented, cancellationToken);
    }

    private static async Task WriteNewJsonAsync<T>(string file, T value, string key, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(file);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("File path must include a directory.", nameof(file));
        }

        Directory.CreateDirectory(directory);
        var tempFile = Path.Combine(directory, $"{Path.GetFileName(file)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = File.Create(tempFile))
            {
                await JsonSerializer.SerializeAsync(stream, value, CyberdyneJson.Indented, cancellationToken);
            }

            File.Move(tempFile, file, overwrite: false);
        }
        catch (IOException) when (File.Exists(file))
        {
            TryDeleteFile(tempFile);
            throw new ArgumentException($"Workspace '{key}' already exists.");
        }
        catch
        {
            TryDeleteFile(tempFile);
            throw;
        }
    }

    private static async Task WriteReplaceJsonAsync<T>(string file, T value, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(file);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException("File path must include a directory.", nameof(file));
        }

        Directory.CreateDirectory(directory);
        var tempFile = Path.Combine(directory, $"{Path.GetFileName(file)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = File.Create(tempFile))
            {
                await JsonSerializer.SerializeAsync(stream, value, CyberdyneJson.Indented, cancellationToken);
            }

            File.Move(tempFile, file, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempFile);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
