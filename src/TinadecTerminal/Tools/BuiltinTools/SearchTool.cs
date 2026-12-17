using System.Text.Json;
using TinadecTerminal.Security;

namespace TinadecTerminal.Tools.BuiltinTools;

public sealed class TextSearchTool : ISandboxedTool
{
    public string ToolId => "text_search";
    public string Description => "Search for literal text inside workspace-bounded files.";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.Read;

    public async Task<ToolInvocationResult> ExecuteAsync(
        WorkspaceBoundary boundary,
        JsonElement args,
        CancellationToken cancellationToken = default)
    {
        var query = JsonArgHelper.GetRequiredString(args, "query");
        var rawPath = JsonArgHelper.GetOptionalString(args, "path") ?? ".";
        var maxResults = Math.Clamp(JsonArgHelper.GetOptionalInt(args, "max_results") ?? 40, 1, 100);

        var rootDir = boundary.ResolveDirectory(rawPath, writable: false);
        var matches = new List<string>();

        foreach (var file in EnumerateSafeFiles(boundary, rootDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (matches.Count >= maxResults) break;

            var info = new FileInfo(file);
            if (info.Length > 2 * 1024 * 1024) continue; // skip >2MB files

            string[] lines;
            try
            {
                lines = await File.ReadAllLinesAsync(file, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                continue;
            }

            var rel = boundary.ToRelativePath(file);
            for (var i = 0; i < lines.Length && matches.Count < maxResults; i++)
            {
                if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                    matches.Add($"{rel}:{i + 1}: {lines[i].Trim()}");
            }
        }

        return new ToolInvocationResult
        {
            Ok = true,
            Preview = matches.Count == 0 ? "(no matches)" : string.Join('\n', matches),
        };
    }

    private static IEnumerable<string> EnumerateSafeFiles(WorkspaceBoundary boundary, string directory)
    {
        var stack = new Stack<string>();
        stack.Push(directory);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current); }
            catch { continue; }

            foreach (var f in files)
            {
                if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0) continue;
                if (SecurityGuards.IsGitMetadataPath(f)) continue;
                if (SecurityGuards.IsProtectedTinadecInternalPath(boundary.WritableRoot, f)) continue;
                yield return f;
            }

            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(current); }
            catch { continue; }

            foreach (var d in dirs)
            {
                if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue;
                if (SecurityGuards.IsGitMetadataPath(d)) continue;
                if (SecurityGuards.IsProtectedTinadecInternalPath(boundary.WritableRoot, d)) continue;
                var name = Path.GetFileName(d);
                if (name is "bin" or "obj" or "node_modules") continue;
                stack.Push(d);
            }
        }
    }
}
