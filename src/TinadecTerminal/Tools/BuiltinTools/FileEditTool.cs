using System.Text;
using System.Text.Json;
using TinadecTerminal.Security;

namespace TinadecTerminal.Tools.BuiltinTools;

/// <summary>
/// Atomic surgical file edit tool supporting single or multi-hunk exact-match replacement
/// with unified diff preview and full WorkspaceBoundary containment (.git/.tinadec write guards).
/// </summary>
public sealed class FileEditTool : ISandboxedTool
{
    public string ToolId => "file_edit";
    public string Description => "Apply atomic exact-match search/replace edits to a workspace-bounded file and return a unified diff preview.";
    public OperationRiskLevel RiskLevel => OperationRiskLevel.StandardWrite;

    private sealed record EditSpec(string OldString, string NewString, bool ReplaceAll);

    public async Task<ToolInvocationResult> ExecuteAsync(
        WorkspaceBoundary boundary,
        JsonElement args,
        CancellationToken cancellationToken = default)
    {
        var rawPath = JsonArgHelper.GetRequiredString(args, "path");
        var resolved = boundary.ResolvePath(rawPath, writable: true);
        if (!File.Exists(resolved))
            throw new FileNotFoundException($"File not found: '{rawPath}'.");

        var specs = ParseEdits(args);
        if (specs.Count == 0)
            throw new ArgumentException("Either 'old_string'/'new_string' or a non-empty 'edits' array is required.");

        var original = await File.ReadAllTextAsync(resolved, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        var updated = original;

        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            if (string.IsNullOrEmpty(spec.OldString))
                throw new ArgumentException($"Edit #{i + 1}: 'old_string' must not be empty.");

            var firstIdx = updated.IndexOf(spec.OldString, StringComparison.Ordinal);
            if (firstIdx < 0)
            {
                return new ToolInvocationResult
                {
                    Ok = false,
                    ErrorCode = "edit_target_not_found",
                    ErrorMessage = $"Edit #{i + 1}: target text was not found in '{rawPath}'. No changes were written.",
                };
            }

            if (spec.ReplaceAll)
            {
                updated = updated.Replace(spec.OldString, spec.NewString, StringComparison.Ordinal);
            }
            else
            {
                var secondIdx = updated.IndexOf(spec.OldString, firstIdx + spec.OldString.Length, StringComparison.Ordinal);
                if (secondIdx >= 0)
                {
                    return new ToolInvocationResult
                    {
                        Ok = false,
                        ErrorCode = "edit_target_ambiguous",
                        ErrorMessage = $"Edit #{i + 1}: target text matched multiple locations in '{rawPath}'. Provide more context or set replace_all=true. No changes were written.",
                    };
                }

                updated = string.Concat(
                    updated.AsSpan(0, firstIdx),
                    spec.NewString,
                    updated.AsSpan(firstIdx + spec.OldString.Length));
            }
        }

        if (string.Equals(original, updated, StringComparison.Ordinal))
        {
            return new ToolInvocationResult
            {
                Ok = true,
                Preview = $"No changes needed in {boundary.ToRelativePath(resolved)}.",
            };
        }

        // Atomic write via temp sibling inside same directory
        var tmpPath = resolved + $".tinadec_tmp_{Guid.NewGuid():N}";
        await File.WriteAllTextAsync(tmpPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
        File.Move(tmpPath, resolved, overwrite: true);

        var rel = boundary.ToRelativePath(resolved);
        var diff = BuildCompactUnifiedDiff(rel, original, updated);
        return new ToolInvocationResult
        {
            Ok = true,
            Preview = diff,
        };
    }

    private static List<EditSpec> ParseEdits(JsonElement args)
    {
        var list = new List<EditSpec>();
        if (args.ValueKind != JsonValueKind.Object)
            return list;

        if (args.TryGetProperty("edits", out var editsEl) && editsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in editsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Each entry in 'edits' must be a JSON object.");
                var oldStr = JsonArgHelper.GetRequiredString(item, "old_string");
                var newStr = JsonArgHelper.GetOptionalString(item, "new_string") ?? string.Empty;
                var replaceAll = item.TryGetProperty("replace_all", out var ra) && ra.ValueKind == JsonValueKind.True;
                list.Add(new EditSpec(oldStr, newStr, replaceAll));
            }
            return list;
        }

        var singleOld = JsonArgHelper.GetOptionalString(args, "old_string");
        if (singleOld is not null)
        {
            var singleNew = JsonArgHelper.GetOptionalString(args, "new_string") ?? string.Empty;
            var replaceAll = args.TryGetProperty("replace_all", out var ra) && ra.ValueKind == JsonValueKind.True;
            list.Add(new EditSpec(singleOld, singleNew, replaceAll));
        }

        return list;
    }

    internal static string BuildCompactUnifiedDiff(string relativePath, string before, string after)
    {
        var a = SplitLines(before);
        var b = SplitLines(after);

        // Trim common prefix and suffix to isolate changed span compactly
        var prefix = 0;
        var minLen = Math.Min(a.Length, b.Length);
        while (prefix < minLen && string.Equals(a[prefix], b[prefix], StringComparison.Ordinal))
            prefix++;

        var suffix = 0;
        while (suffix < minLen - prefix
               && string.Equals(a[a.Length - 1 - suffix], b[b.Length - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        var ctxStart = Math.Max(0, prefix - 2);
        var aEnd = Math.Min(a.Length, a.Length - suffix + 2);
        var bEnd = Math.Min(b.Length, b.Length - suffix + 2);
        var aChangeEnd = a.Length - suffix;
        var bChangeEnd = b.Length - suffix;

        var sb = new StringBuilder();
        sb.AppendLine($"--- a/{relativePath}");
        sb.AppendLine($"+++ b/{relativePath}");
        sb.AppendLine($"@@ -{ctxStart + 1},{aEnd - ctxStart} +{ctxStart + 1},{bEnd - ctxStart} @@");

        for (var i = ctxStart; i < prefix; i++)
            sb.Append(' ').AppendLine(a[i]);
        for (var i = prefix; i < aChangeEnd; i++)
            sb.Append('-').AppendLine(a[i]);
        for (var i = prefix; i < bChangeEnd; i++)
            sb.Append('+').AppendLine(b[i]);
        for (var i = aChangeEnd; i < aEnd; i++)
            sb.Append(' ').AppendLine(a[i]);

        return sb.ToString().TrimEnd();
    }

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
}
