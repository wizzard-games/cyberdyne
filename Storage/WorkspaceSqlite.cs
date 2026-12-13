using Microsoft.Data.Sqlite;

namespace Cyberdyne.Storage;

/// <summary>
/// Shared SQLite connection helper for workspace-scoped databases under
/// <c>{dataRoot}/workspaces/{workspaceKey}/{fileName}</c>.
/// </summary>
internal static class WorkspaceSqlite
{
    public const int BusyTimeoutMs = 5000;

    public static string GetDatabasePath(string dataRoot, string workspaceKey, string fileName) =>
        Path.Combine(dataRoot, "workspaces", workspaceKey, fileName);

    public static async Task<SqliteConnection> OpenForWriteAsync(
        string dataRoot,
        string workspaceKey,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey))
        {
            throw new ArgumentException("Workspace key is invalid.", nameof(workspaceKey));
        }

        var path = GetDatabasePath(dataRoot, workspaceKey, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());

        try
        {
            await connection.OpenAsync(cancellationToken);
            await ExecutePragmasAsync(
                connection,
                $"PRAGMA busy_timeout = {BusyTimeoutMs}; PRAGMA journal_mode = WAL;",
                cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public static async Task<SqliteConnection?> TryOpenForReadAsync(
        string dataRoot,
        string workspaceKey,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        if (!WorkspaceKeys.IsValid(workspaceKey))
        {
            return null;
        }

        var path = GetDatabasePath(dataRoot, workspaceKey, fileName);
        if (!File.Exists(path))
        {
            return null;
        }

        // Open ReadWrite (never ReadWriteCreate) + query_only so WAL -shm creation still works
        // on uncheckpointed databases while preventing both file creation and writes.
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());

        try
        {
            await connection.OpenAsync(cancellationToken);
            await ExecutePragmasAsync(
                connection,
                $"PRAGMA busy_timeout = {BusyTimeoutMs}; PRAGMA query_only = on;",
                cancellationToken);
            return connection;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 14 && !File.Exists(path))
        {
            await connection.DisposeAsync();
            return null;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public static ValueTask<SqliteTransaction> BeginImmediateTransactionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(connection.BeginTransaction(deferred: false));
    }

    private static async Task ExecutePragmasAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
