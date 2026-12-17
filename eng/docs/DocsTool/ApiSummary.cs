using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DocsTool;

/// <summary>Condenses DocFX Markdown API metadata into a compact public API summary.</summary>
/// <remarks>
/// Keeps type and member headings, the first summary paragraph and C# declarations. Drops inheritance
/// lists, parameter tables and other detail available on the rendered API pages.
/// </remarks>
internal static partial class ApiSummary
{
    private static readonly string[] NamespaceOrder =
    [
        "Mauve.Storage",
        "Mauve.Storage.Oci",
        "Mauve.Storage.Trees",
        "Mauve.Storage.Overlay",
        "Mauve.Storage.Btrfs",
        "Mauve.Storage.Reflink",
        "Mauve.Storage.Interop",
    ];

    internal static string Create(DirectoryInfo metadataDirectory)
    {
        StringBuilder output = new();
        IEnumerable<FileInfo> files = metadataDirectory.EnumerateFiles("*.md")
            .Select(static file => (File: file, Lines: File.ReadAllLines(file.FullName)))
            .Where(static entry => entry.Lines.Length > 0 && !CleanHeading(entry.Lines[0]).StartsWith("Namespace ", StringComparison.Ordinal))
            .OrderBy(static entry => NamespaceRank(entry.File.Name))
            .ThenBy(static entry => entry.File.Name, StringComparer.Ordinal)
            .Select(static entry => entry.File);
        foreach (FileInfo file in files)
        {
            AppendType(output, File.ReadAllLines(file.FullName));
        }

        return output.ToString();
    }

    private static void AppendType(StringBuilder output, string[] lines)
    {
        bool skipping = false;
        bool wantSummary = false;
        bool inCode = false;
        foreach (string raw in lines)
        {
            string line = raw.TrimEnd();
            if (inCode)
            {
                _ = output.Append(line).Append('\n');
                if (line.StartsWith("```", StringComparison.Ordinal))
                {
                    inCode = false;
                    _ = output.Append('\n');
                }

                continue;
            }

            if (line.StartsWith("#### ", StringComparison.Ordinal))
            {
                skipping = true;
                wantSummary = false;
                continue;
            }

            if (line.Length > 0 && line[0] == '#')
            {
                skipping = false;
                wantSummary = true;
                int level = line.IndexOf(' ', StringComparison.Ordinal);
                _ = output.Append(line[..level]).Append('#').Append(' ').Append(CleanHeading(line)).Append("\n\n");
                continue;
            }

            if (skipping || line.Length == 0 || line.StartsWith("Namespace:", StringComparison.Ordinal) || line.StartsWith("Assembly:", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                inCode = true;
                wantSummary = false;
                _ = output.Append(line).Append('\n');
                continue;
            }

            if (EnumField().IsMatch(line))
            {
                // Enum fields are listed as "`Name = value`" followed by a description paragraph.
                wantSummary = true;
                _ = output.Append("- ").Append(line).Append('\n');
                continue;
            }

            if (wantSummary)
            {
                wantSummary = false;
                _ = output.Append(Unescape(LinkText().Replace(line, "$1"))).Append("\n\n");
            }
        }
    }

    private static int NamespaceRank(string fileName)
    {
        int index = Array.FindIndex(NamespaceOrder, ns => fileName.StartsWith(ns + ".", StringComparison.Ordinal));
        return index < 0 ? NamespaceOrder.Length : index;
    }

    private static string CleanHeading(string line) => Unescape(Anchor().Replace(line.TrimStart('#').Trim(), string.Empty)).Trim();

    private static string Unescape(string text) => MarkdownEscape().Replace(text, "$1");

    [GeneratedRegex(@"<a id=""[^""]*""></a>\s*", RegexOptions.CultureInvariant)]
    private static partial Regex Anchor();

    [GeneratedRegex(@"^`[^`]+`$", RegexOptions.CultureInvariant)]
    private static partial Regex EnumField();

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex LinkText();

    [GeneratedRegex(@"\\([\\`*_{}\[\]()#+\-.!<>|])", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownEscape();
}
