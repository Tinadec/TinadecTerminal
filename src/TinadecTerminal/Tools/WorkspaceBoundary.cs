using TinadecTerminal.Security;

namespace TinadecTerminal.Tools;

/// <summary>
/// Immutable workspace containment boundary matching TinadecTools WorkspaceRootSet + WorkspaceStoragePolicy invariants:
/// - Strict root containment (relative & absolute resolution)
/// - Symbolic link / junction traversal refusal along path segments
/// - Non-overridable .git metadata write denial
/// - Non-overridable .tinadec internal/managed storage protection (except config/skills)
/// - Broad write target refusal
/// </summary>
public sealed class WorkspaceBoundary
{
    public string WorkspaceId { get; }
    public string WritableRoot { get; }
    public IReadOnlyList<string> ReadOnlyRoots { get; }

    public WorkspaceBoundary(string workspaceId, string writableRoot, IReadOnlyList<string>? readOnlyRoots = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(writableRoot);

        WorkspaceId = workspaceId;
        WritableRoot = SecurityGuards.NormalizePath(writableRoot);
        SecurityGuards.EnsureNotBroadWriteTarget(WritableRoot);

        var ro = new List<string>();
        if (readOnlyRoots is not null)
        {
            foreach (var r in readOnlyRoots)
            {
                if (string.IsNullOrWhiteSpace(r)) continue;
                var normalized = SecurityGuards.NormalizePath(r);
                if (!SecurityGuards.IsWithinPath(WritableRoot, normalized))
                    ro.Add(normalized);
            }
        }
        ReadOnlyRoots = ro;
    }

    public string ResolvePath(string rawPath, bool writable)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new UnauthorizedAccessException("Path must not be empty.");
        if (rawPath.Contains('\0'))
            throw new UnauthorizedAccessException("Path must not contain NUL bytes.");

        var resolved = SecurityGuards.NormalizePath(Path.GetFullPath(rawPath, WritableRoot));

        var inWritable = SecurityGuards.IsWithinPath(WritableRoot, resolved);
        var inReadOnly = !writable && ReadOnlyRoots.Any(r => SecurityGuards.IsWithinPath(r, resolved));

        if (!inWritable && !inReadOnly)
        {
            throw new UnauthorizedAccessException(
                $"Path '{rawPath}' (resolved to '{resolved}') escapes workspace root '{WritableRoot}'.");
        }

        if (writable && SecurityGuards.IsGitMetadataPath(resolved))
        {
            throw new UnauthorizedAccessException(
                $"Writing to Git metadata path '{rawPath}' is forbidden (hooks/config execution boundary).");
        }

        if (SecurityGuards.IsProtectedTinadecInternalPath(WritableRoot, resolved))
        {
            throw new UnauthorizedAccessException(
                $"Access to protected Tinadec internal storage path '{rawPath}' is forbidden.");
        }

        var owningRoot = inWritable
            ? WritableRoot
            : ReadOnlyRoots.First(r => SecurityGuards.IsWithinPath(r, resolved));

        EnsureNoSymlinkOrJunctionEscape(owningRoot, resolved);
        return resolved;
    }

    public string ResolveDirectory(string? rawDirectory, bool writable = false)
    {
        var target = string.IsNullOrWhiteSpace(rawDirectory) ? "." : rawDirectory;
        var resolved = ResolvePath(target, writable);
        if (!Directory.Exists(resolved))
            throw new DirectoryNotFoundException($"Directory '{target}' does not exist inside workspace.");
        return resolved;
    }

    public string ToRelativePath(string fullPath)
    {
        var rel = Path.GetRelativePath(WritableRoot, fullPath);
        return rel == "." ? "." : rel.Replace(Path.DirectorySeparatorChar, '/');
    }

    private static void EnsureNoSymlinkOrJunctionEscape(string root, string target)
    {
        var relative = Path.GetRelativePath(root, target);
        if (relative == ".")
            return;

        var current = root;
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            if (!PathExists(current))
                break;

            var attrs = File.GetAttributes(current);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException(
                    $"Symbolic link or junction traversal at '{segment}' is forbidden.");
            }
        }
    }

    private static bool PathExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }
}
