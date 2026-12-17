using System.Security.Cryptography;
using System.Text;

namespace TinadecTerminal.Security;

/// <summary>
/// Non-overridable system security invariants shared across CLI, Tool Host, and Unified Node Bus.
/// Matches TinadecTools safety invariants (path traversal, symlink walk, .git metadata protection,
/// .tinadec managed storage protection, broad write target refusal, header-only token auth, guest isolation).
/// </summary>
public static class SecurityGuards
{
    public static readonly IReadOnlyList<string> InternalStorageDirectories =
        ["data", "state", "logs", "cache", "temp", "packages", "worktrees", "security"];

    private static readonly string[] ForbiddenQueryTokenKeys =
        ["token", "access_token", "node_token", "bearer", "api_key", "apikey", "secret"];

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    /// <summary>
    /// Ensures a URL never leaks bearer/node tokens in query parameters (ErrTokenQueryForbidden parity).
    /// </summary>
    public static void EnsureNoTokenInUrlQuery(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new ArgumentException($"Invalid URI: '{url}'.", nameof(url));

        if (string.IsNullOrEmpty(uri.Query))
            return;

        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString(eq >= 0 ? pair[..eq] : pair).Trim().ToLowerInvariant();
            if (ForbiddenQueryTokenKeys.Contains(key, StringComparer.Ordinal))
            {
                throw new UnauthorizedAccessException(
                    $"Passing credential parameter '{key}' in URL query string is forbidden; use Authorization: Bearer header or ?ticket=.");
            }
        }
    }

    /// <summary>
    /// Validates bearer / node token syntax (non-empty, no whitespace/control chars).
    /// </summary>
    public static string ValidateBearerToken(string? token, string parameterName = "token")
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new UnauthorizedAccessException($"{parameterName} is required and cannot be empty.");
        if (token.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)))
            throw new UnauthorizedAccessException($"{parameterName} contains invalid whitespace or control characters.");
        return token;
    }

    /// <summary>
    /// Constant-time token verification to prevent timing side-channels.
    /// </summary>
    public static bool VerifyTokenConstantTime(string? expected, string? provided)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(provided))
            return false;

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    /// <summary>
    /// Validates a normalized relative path with no traversal segments, NUL bytes, or root escapes.
    /// Matches Denv ErrInvalidFilePath invariant.
    /// </summary>
    public static string ValidateRelativeWorkspacePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new UnauthorizedAccessException("File path must not be empty.");
        if (rawPath.Contains('\0'))
            throw new UnauthorizedAccessException("File path must not contain NUL bytes.");
        if (Path.IsPathRooted(rawPath) || rawPath.StartsWith("\\\\", StringComparison.Ordinal))
            throw new UnauthorizedAccessException($"Path '{rawPath}' must be a relative workspace path.");

        var normalized = rawPath.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg == ".." || seg == ".")
            {
                if (seg == "..")
                    throw new UnauthorizedAccessException($"Path traversal segment '..' is forbidden in '{rawPath}'.");
            }
        }

        return string.Join('/', segments.Where(s => s != "."));
    }

    /// <summary>
    /// True when any path segment is ".git" (blocks writes to .git/hooks, .git/config, worktree .git file).
    /// Matches TinadecTools WorkspaceStoragePolicy.IsGitMetadata.
    /// </summary>
    public static bool IsGitMetadataPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        return path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment.Equals(".git", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// True when path targets protected internal .tinadec managed storage (except config/skills).
    /// Matches TinadecTools WorkspaceStoragePolicy.IsInternal.
    /// </summary>
    public static bool IsProtectedTinadecInternalPath(string workspaceRoot, string fullPath)
    {
        var normalizedRoot = NormalizePath(workspaceRoot);
        var normalizedPath = NormalizePath(fullPath);

        // Permanent host protected paths: ~/.tinadec/security, ~/.tinadec/state
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var hostSecurity = NormalizePath(Path.Combine(home, ".tinadec", "security"));
            var hostState = NormalizePath(Path.Combine(home, ".tinadec", "state"));
            if (IsWithinPath(hostSecurity, normalizedPath) || IsWithinPath(hostState, normalizedPath))
                return true;
        }

        var storageRoot = NormalizePath(Path.Combine(normalizedRoot, ".tinadec"));
        if (!IsWithinPath(storageRoot, normalizedPath))
            return false;

        var relative = Path.GetRelativePath(storageRoot, normalizedPath);
        if (relative == ".")
            return false;

        var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        if (first.Equals("project.toml", StringComparison.OrdinalIgnoreCase))
            return true;

        return !first.Equals("config", StringComparison.OrdinalIgnoreCase)
            && !first.Equals("skills", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Refuses overly broad write roots (disk root, $HOME, Windows, ProgramFiles, /etc, /usr, etc.).
    /// Matches TinadecTools SandboxPaths.EnsureNotBroadWriteTarget.
    /// </summary>
    public static void EnsureNotBroadWriteTarget(string fullPath)
    {
        var normalized = NormalizePath(fullPath);
        var root = Path.GetPathRoot(normalized);
        if (!string.IsNullOrEmpty(root) && string.Equals(normalized, Path.TrimEndingDirectorySeparator(root), PathComparison)
            || (!string.IsNullOrEmpty(root) && string.Equals(normalized, root, PathComparison)))
        {
            throw new UnauthorizedAccessException($"Disk root '{fullPath}' is too broad for write authorization.");
        }

        foreach (var broad in ProhibitedBroadTargets)
        {
            if (string.Equals(normalized, broad, PathComparison))
                throw new UnauthorizedAccessException($"'{fullPath}' is too broad for write authorization.");
        }
    }

    public static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, PathComparison))
            return full;
        return Path.TrimEndingDirectorySeparator(full);
    }

    public static bool IsWithinPath(string root, string candidate)
    {
        var normRoot = NormalizePath(root);
        var normCandidate = NormalizePath(candidate);

        if (string.Equals(normRoot, normCandidate, PathComparison))
            return true;

        var prefix = normRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normRoot
            : normRoot + Path.DirectorySeparatorChar;
        return normCandidate.StartsWith(prefix, PathComparison);
    }

    /// <summary>
    /// Non-overridable guest isolation guard: external guests have zero visibility into workspace
    /// files, shell tools, host probes, or node catalog unless explicitly bound to an approved session card.
    /// </summary>
    public static void EnsureGuestCannotAccessWorkspace(PrincipalRole role, string operation)
    {
        if (role == PrincipalRole.Guest)
        {
            throw new UnauthorizedAccessException(
                $"Guest principals have zero visibility and are forbidden from '{operation}'.");
        }
    }

    private static readonly string[] ProhibitedBroadTargets = BuildProhibitedBroadTargets();

    private static string[] BuildProhibitedBroadTargets()
    {
        var list = new List<string>(14);
        if (OperatingSystem.IsWindows())
        {
            AddSpecial(list, () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            AddSpecial(list, () => Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            AddSpecial(list, () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            AddSpecial(list, () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            AddSpecial(list, () => Environment.GetFolderPath(Environment.SpecialFolder.System));
            AddSpecial(list, () => Environment.GetFolderPath(Environment.SpecialFolder.Personal));
            AddSpecial(list, () => Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "..")));
            return list.ToArray();
        }

        AddSpecial(list, () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        AddSpecial(list, () => Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "..")));
        foreach (var p in new[] { "/root", "/usr", "/etc", "/var", "/bin", "/sbin", "/lib", "/opt" })
            list.Add(p);
        return list.ToArray();
    }

    private static void AddSpecial(List<string> list, Func<string> getter)
    {
        try
        {
            var raw = getter();
            if (!string.IsNullOrWhiteSpace(raw))
                list.Add(NormalizePath(raw));
        }
        catch
        {
            // Ignore unavailable OS special folders.
        }
    }
}
