using System.Text;
using System.Text.Json;
using TinadecTerminal.Security;

namespace TinadecTerminal.Tools.BuiltinTools;

public sealed class FileReadTool : ISandboxedTool
{
    public string ToolId => "file_read";
    public string Description => "Read text content from a workspace-bounded file.";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.Read;

    public async Task<ToolInvocationResult> ExecuteAsync(
        WorkspaceBoundary boundary,
        JsonElement args,
        CancellationToken cancellationToken = default)
    {
        var rawPath = JsonArgHelper.GetRequiredString(args, "path");
        var resolved = boundary.ResolvePath(rawPath, writable: false);
        if (!File.Exists(resolved))
            throw new FileNotFoundException($"File not found: '{rawPath}'.");

        var startLine = Math.Max(1, JsonArgHelper.GetOptionalInt(args, "start_line") ?? 1);
        var maxLines = Math.Clamp(JsonArgHelper.GetOptionalInt(args, "max_lines") ?? 200, 1, 500);

        var lines = await File.ReadAllLinesAsync(resolved, cancellationToken).ConfigureAwait(false);
        var slice = lines.Skip(startLine - 1).Take(maxLines);
        var content = string.Join('\n', slice);

        return new ToolInvocationResult { Ok = true, Preview = content };
    }
}

public sealed class FileWriteTool : ISandboxedTool
{
    public string ToolId => "file_write";
    public string Description => "Write text content to a workspace-bounded file (blocks .git and protected .tinadec paths).";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.StandardWrite;

    public async Task<ToolInvocationResult> ExecuteAsync(
        WorkspaceBoundary boundary,
        JsonElement args,
        CancellationToken cancellationToken = default)
    {
        var rawPath = JsonArgHelper.GetRequiredString(args, "path");
        var content = JsonArgHelper.GetOptionalString(args, "content") ?? string.Empty;
        var resolved = boundary.ResolvePath(rawPath, writable: true);

        var dir = Path.GetDirectoryName(resolved);
        if (!string.IsNullOrEmpty(dir))
        {
            // Also verify parent directory is within workspace and has no symlink escape
            _ = boundary.ResolvePath(dir, writable: true);
            Directory.CreateDirectory(dir);
        }

        await File.WriteAllTextAsync(resolved, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
        return new ToolInvocationResult
        {
            Ok = true,
            Preview = $"Wrote {Encoding.UTF8.GetByteCount(content)} bytes to {boundary.ToRelativePath(resolved)}.",
        };
    }
}

public sealed class FileListTool : ISandboxedTool
{
    public string ToolId => "file_list";
    public string Description => "List entries in a workspace-bounded directory.";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.Read;

    public Task<ToolInvocationResult> ExecuteAsync(
        WorkspaceBoundary boundary,
        JsonElement args,
        CancellationToken cancellationToken = default)
    {
        var rawPath = JsonArgHelper.GetOptionalString(args, "path") ?? ".";
        var resolved = boundary.ResolveDirectory(rawPath, writable: false);

        var entries = Directory.EnumerateFileSystemEntries(resolved)
            .Where(e => !SecurityGuards.IsProtectedTinadecInternalPath(boundary.WritableRoot, e))
            .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .Select(e =>
            {
                var rel = boundary.ToRelativePath(e);
                return Directory.Exists(e) ? rel + "/" : rel;
            });

        return Task.FromResult(new ToolInvocationResult
        {
            Ok = true,
            Preview = string.Join('\n', entries),
        });
    }
}

internal static class JsonArgHelper
{
    public static string GetRequiredString(JsonElement args, string name)
    {
        var val = GetOptionalString(args, name);
        if (string.IsNullOrWhiteSpace(val))
            throw new ArgumentException($"Argument '{name}' is required.");
        return val;
    }

    public static string? GetOptionalString(JsonElement args, string name)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        return null;
    }

    public static int? GetOptionalInt(JsonElement args, string name)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val))
            return val;
        return null;
    }

    public static IReadOnlyList<string> GetOptionalStringList(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new ArgumentException($"Argument '{name}' must contain only strings.");
            list.Add(item.GetString() ?? string.Empty);
        }
        return list;
    }
}
