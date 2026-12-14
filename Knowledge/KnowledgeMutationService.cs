using System.Text;
using Cyberdyne.Mcp;
using Cyberdyne.Storage;

namespace Cyberdyne.Knowledge;

public sealed record ResolvedWritableKnowledgeTarget(
    ResolvedKnowledgeRoot Root,
    string RelativePath,
    string ConceptId,
    string FullPath);

public sealed record KnowledgeMutationResult(
    bool Applied,
    string LibraryKey,
    string RelativePath,
    string? ConceptId = null,
    string? ContentHash = null,
    bool Created = false,
    string? Error = null,
    KnowledgeValidationResult? Validation = null)
{
    internal KnowledgeIndexSummary? UpdatedIndex { get; init; }
}

public sealed class KnowledgeMutationService
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly KnowledgeIndexService _knowledgeIndex;
    private readonly ResourceChangeNotifier? _notifier;

    public KnowledgeMutationService(KnowledgeIndexService knowledgeIndex, ResourceChangeNotifier? notifier = null)
    {
        ArgumentNullException.ThrowIfNull(knowledgeIndex);
        _knowledgeIndex = knowledgeIndex;
        _notifier = notifier;
    }

    public bool TryResolveWritableTarget(
        WorkspaceRecord workspace,
        string libraryKey,
        string relativePath,
        out ResolvedWritableKnowledgeTarget? target,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        target = null;

        if (string.IsNullOrWhiteSpace(libraryKey))
        {
            error = "libraryKey is required.";
            return false;
        }

        var roots = WorkspaceKnowledgeRoots.Resolve(workspace, _knowledgeIndex.GlobalKbRoot);
        var root = roots.FirstOrDefault(r =>
            string.Equals(r.LibraryKey, libraryKey.Trim(), StringComparison.OrdinalIgnoreCase));
        if (root is null)
        {
            var available = roots.Count == 0
                ? "(none)"
                : string.Join(", ", roots.Select(r => r.LibraryKey));
            error = $"Unknown library '{libraryKey}'. Available libraries: {available}.";
            return false;
        }

        if (!string.Equals(root.Access, "readwrite", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Library '{root.LibraryKey}' is read-only (access='{root.Access}').";
            return false;
        }

        if (!TryNormalizeRelativeMarkdownPath(relativePath, out var normalizedPath, out error))
        {
            return false;
        }

        var rootFullPath = Path.GetFullPath(root.Path);
        var fullPath = Path.GetFullPath(Path.Combine(rootFullPath, normalizedPath.Replace('/', Path.DirectorySeparatorChar)));
        var rootPrefix = rootFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? rootFullPath
            : rootFullPath + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
            || !WorkspaceKnowledgeRoots.IsWithinRoot(FinalPath.Resolve(rootFullPath), FinalPath.Resolve(fullPath)))
        {
            error = $"Path '{relativePath}' escapes library root '{root.LibraryKey}'.";
            return false;
        }

        var conceptId = normalizedPath[..^3]; // strip ".md"
        target = new ResolvedWritableKnowledgeTarget(root, normalizedPath, conceptId, fullPath);
        error = null;
        return true;
    }

    public KnowledgeValidationResult ValidateForTarget(
        string markdown,
        ResolvedWritableKnowledgeTarget target,
        bool strict = false)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        ArgumentNullException.ThrowIfNull(target);
        return _knowledgeIndex.ValidateMarkdown(markdown, target.ConceptId, strict);
    }

    public static bool HasBlockingValidationErrors(KnowledgeValidationResult validation) =>
        validation.FatalCount > 0 || validation.ErrorCount > 0;

    public async Task<KnowledgeMutationResult> WriteAsync(
        WorkspaceRecord workspace,
        string libraryKey,
        string relativePath,
        string markdown,
        CancellationToken cancellationToken = default,
        string? expectedHash = null,
        bool createOnly = false,
        bool? strict = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        if (markdown is null)
        {
            return new KnowledgeMutationResult(false, libraryKey, relativePath, Error: "markdown content is required.");
        }

        if (!TryResolveWritableTarget(workspace, libraryKey, relativePath, out var target, out var error))
        {
            return new KnowledgeMutationResult(false, libraryKey, relativePath, Error: error);
        }

        var useStrict = strict ?? (workspace.Knowledge?.StrictValidation ?? false);
        var validation = ValidateForTarget(markdown, target!, useStrict);
        if (HasBlockingValidationErrors(validation))
        {
            return new KnowledgeMutationResult(
                false,
                target!.Root.LibraryKey,
                target.RelativePath,
                target.ConceptId,
                Error: FormatValidationError(validation),
                Validation: validation);
        }

        var existed = File.Exists(target!.FullPath);
        var skillFilesBefore = CaptureSkillFiles(target);
        var directory = Path.GetDirectoryName(target.FullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (createOnly || expectedHash is not null)
        {
            // Editors must never recreate a deleted file or replace somebody else's edits.
            await using var file = new FileStream(target.FullPath, createOnly ? FileMode.CreateNew : FileMode.Open,
                FileAccess.ReadWrite, FileShare.None, 4096, useAsync: true);
            if (!createOnly)
            {
                using var reader = new StreamReader(file, Utf8NoBom, leaveOpen: true);
                if (KnowledgeHasher.HashText(await reader.ReadToEndAsync(cancellationToken)) != expectedHash)
                {
                    return new(false, libraryKey, relativePath, Error: "File changed on disk. Copy your edits before reloading.");
                }
                file.Position = 0;
            }
            await file.WriteAsync(Utf8NoBom.GetBytes(markdown), cancellationToken);
            file.SetLength(file.Position);
        }
        else
        {
            await File.WriteAllTextAsync(target.FullPath, markdown, Utf8NoBom, cancellationToken);
        }
        await _knowledgeIndex.RebuildWorkspaceAsync(workspace, cancellationToken);
        PublishSkillChanges(workspace, target, skillFilesBefore);

        return new KnowledgeMutationResult(
            Applied: true,
            LibraryKey: target.Root.LibraryKey,
            RelativePath: target.RelativePath,
            ConceptId: target.ConceptId,
            ContentHash: KnowledgeHasher.HashText(markdown),
            Created: !existed,
            Validation: validation);
    }

    public async Task<KnowledgeMutationResult> PatchAsync(
        WorkspaceRecord workspace,
        string libraryKey,
        string relativePath,
        IReadOnlyList<KnowledgePatchEdit> edits,
        CancellationToken cancellationToken = default,
        bool? strict = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        if (!TryResolveWritableTarget(workspace, libraryKey, relativePath, out var target, out var error))
        {
            return new KnowledgeMutationResult(false, libraryKey, relativePath, Error: error);
        }

        if (!File.Exists(target!.FullPath))
        {
            return new KnowledgeMutationResult(
                false,
                target.Root.LibraryKey,
                target.RelativePath,
                target.ConceptId,
                Error: $"Document '{target.Root.LibraryKey}:{target.RelativePath}' does not exist.");
        }

        var original = await File.ReadAllTextAsync(target.FullPath, cancellationToken);
        var patched = KnowledgePatchEngine.Apply(original, edits);
        if (!patched.Applied || patched.Content is null)
        {
            return new KnowledgeMutationResult(
                false,
                target.Root.LibraryKey,
                target.RelativePath,
                target.ConceptId,
                Error: patched.Error ?? "Failed to apply patch.");
        }

        var useStrict = strict ?? (workspace.Knowledge?.StrictValidation ?? false);
        var validation = ValidateForTarget(patched.Content, target, useStrict);
        if (HasBlockingValidationErrors(validation))
        {
            return new KnowledgeMutationResult(
                false,
                target.Root.LibraryKey,
                target.RelativePath,
                target.ConceptId,
                Error: FormatValidationError(validation),
                Validation: validation);
        }

        var skillFilesBefore = CaptureSkillFiles(target);
        await File.WriteAllTextAsync(target.FullPath, patched.Content, Utf8NoBom, cancellationToken);
        await _knowledgeIndex.RebuildWorkspaceAsync(workspace, cancellationToken);
        PublishSkillChanges(workspace, target, skillFilesBefore);

        return new KnowledgeMutationResult(
            Applied: true,
            LibraryKey: target.Root.LibraryKey,
            RelativePath: target.RelativePath,
            ConceptId: target.ConceptId,
            ContentHash: KnowledgeHasher.HashText(patched.Content),
            Created: false,
            Validation: validation);
    }

    public async Task<KnowledgeMutationResult> DeleteAsync(
        WorkspaceRecord workspace,
        string libraryKey,
        string relativePath,
        CancellationToken cancellationToken = default,
        string? expectedHash = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        if (!TryResolveWritableTarget(workspace, libraryKey, relativePath, out var target, out var error))
        {
            return new KnowledgeMutationResult(false, libraryKey, relativePath, Error: error);
        }

        if (!File.Exists(target!.FullPath))
        {
            return new KnowledgeMutationResult(
                false,
                target.Root.LibraryKey,
                target.RelativePath,
                target.ConceptId,
                Error: $"Document '{target.Root.LibraryKey}:{target.RelativePath}' does not exist.");
        }

        if (expectedHash is not null &&
            KnowledgeHasher.HashText(await File.ReadAllTextAsync(target.FullPath, cancellationToken)) != expectedHash)
        {
            return new KnowledgeMutationResult(false, libraryKey, relativePath,
                Error: "The file changed on disk. Reopen it before deleting.");
        }

        var skillFilesBefore = CaptureSkillFiles(target);
        File.Delete(target.FullPath);
        var updatedIndex = await _knowledgeIndex.RebuildWorkspaceAsync(workspace, cancellationToken);
        PublishSkillChanges(workspace, target, skillFilesBefore);

        return new KnowledgeMutationResult(
            Applied: true,
            LibraryKey: target.Root.LibraryKey,
            RelativePath: target.RelativePath,
            ConceptId: target.ConceptId) { UpdatedIndex = updatedIndex };
    }

    private IReadOnlyDictionary<string, string>? CaptureSkillFiles(ResolvedWritableKnowledgeTarget target) =>
        _notifier is null ? null : SkillFileSnapshot.Capture(target.Root.Path, target.FullPath);

    /// <summary>Tells Skills listeners which <c>skill://</c> files the write changed, if it touched a skill.</summary>
    private void PublishSkillChanges(
        WorkspaceRecord workspace,
        ResolvedWritableKnowledgeTarget target,
        IReadOnlyDictionary<string, string>? skillFilesBefore)
    {
        if (_notifier is null || skillFilesBefore is null)
        {
            return;
        }

        var skillFilesAfter = SkillFileSnapshot.Capture(target.Root.Path, target.FullPath);
        _notifier.NotifySkillsChanged(workspace.Key, SkillFileSnapshot.ChangedUris(skillFilesBefore, skillFilesAfter));
    }

    public static bool TryNormalizeRelativeMarkdownPath(
        string? relativePath,
        out string normalized,
        out string? error)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            error = "relativePath is required.";
            return false;
        }

        var trimmed = relativePath.Trim().Replace('\\', '/');
        if (trimmed.StartsWith('/') || Path.IsPathRooted(trimmed) || trimmed.Contains(':', StringComparison.Ordinal))
        {
            error = "relativePath must be relative to the library root (no leading slash or drive prefix).";
            return false;
        }

        var segments = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            error = "relativePath is required.";
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment is "." or "..")
            {
                error = "relativePath must not contain '.' or '..' segments.";
                return false;
            }
        }

        var joined = string.Join('/', segments);
        if (!joined.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            error = "relativePath must end with '.md'.";
            return false;
        }

        normalized = joined;
        error = null;
        return true;
    }

    internal static string FormatValidationError(KnowledgeValidationResult validation)
    {
        var first = validation.Diagnostics.FirstOrDefault(d =>
            string.Equals(d.Severity, "fatal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase));
        return first is null
            ? "Markdown failed OKF validation."
            : $"OKF validation failed ({first.Code}): {first.Message}";
    }
}
