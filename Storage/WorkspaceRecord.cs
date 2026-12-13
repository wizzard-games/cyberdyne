namespace Cyberdyne.Storage;

public sealed record WorkspaceRecord(
    string Key,
    string Name,
    string? RootPath,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    WorkspaceKnowledgeConfig? Knowledge = null);
