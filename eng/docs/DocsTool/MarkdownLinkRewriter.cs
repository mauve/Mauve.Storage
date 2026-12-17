using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DocsTool;

/// <summary>Rewrites relative Markdown links from repository paths to staged site paths.</summary>
/// <remarks>
/// Links to staged documents stay relative (or become absolute site URLs); directory links resolve to
/// the directory's README; links to anything that is not part of the site point to the repository at
/// the documented Git reference.
/// </remarks>
internal sealed partial class MarkdownLinkRewriter(
    string sourceRoot,
    IReadOnlyDictionary<string, string> stagedPaths,
    string repositoryUrl,
    string gitRef,
    TextWriter warnings)
{
    /// <summary>Rewrites links in a document located at <paramref name="documentPath"/> (repository-relative).</summary>
    /// <param name="markdown">The document text.</param>
    /// <param name="documentPath">Repository-relative path of the document, using '/' separators.</param>
    /// <param name="absoluteBase">When set, staged targets become absolute URLs below this base.</param>
    internal string Rewrite(string markdown, string documentPath, string? absoluteBase)
    {
        StringBuilder output = new(markdown.Length);
        bool inFence = false;
        foreach (string line in markdown.Split('\n'))
        {
            if (output.Length > 0)
            {
                _ = output.Append('\n');
            }

            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                _ = output.Append(line);
                continue;
            }

            if (inFence)
            {
                _ = output.Append(line);
                continue;
            }

            string rewritten = InlineLink().Replace(line, match =>
                match.Groups["open"].Value + Resolve(match.Groups["target"].Value, documentPath, absoluteBase) + match.Groups["close"].Value);
            rewritten = ReferenceLink().Replace(rewritten, match =>
                match.Groups["label"].Value + Resolve(match.Groups["target"].Value, documentPath, absoluteBase));
            _ = output.Append(rewritten);
        }

        return output.ToString();
    }

    private string Resolve(string target, string documentPath, string? absoluteBase)
    {
        if (target.Length == 0 || target[0] == '#' || HasScheme(target))
        {
            return target;
        }

        int hash = target.IndexOf('#', StringComparison.Ordinal);
        string path = hash < 0 ? target : target[..hash];
        string fragment = hash < 0 ? string.Empty : target[hash..];
        string? resolved = Normalize(DirectoryOf(documentPath), path);
        if (resolved is null)
        {
            return target;
        }

        bool isDirectory = (path.Length > 0 && path[^1] == '/') || Directory.Exists(Path.Combine(sourceRoot, resolved));
        string? stagedTarget = isDirectory
            ? stagedPaths.GetValueOrDefault(resolved.Length == 0 ? "README.md" : resolved + "/README.md")
            : stagedPaths.GetValueOrDefault(resolved);
        if (stagedTarget is not null)
        {
            if (absoluteBase is not null)
            {
                return absoluteBase + stagedTarget + fragment;
            }

            string from = DirectoryOf(stagedPaths[documentPath]);
            return Path.GetRelativePath(from.Length == 0 ? "." : from, stagedTarget).Replace('\\', '/') + fragment;
        }

        if (!isDirectory && !File.Exists(Path.Combine(sourceRoot, resolved)))
        {
            warnings.WriteLine($"warning: {documentPath}: link target '{target}' does not exist; linking to the repository.");
        }

        string kind = isDirectory ? "tree" : "blob";
        return $"{repositoryUrl}/{kind}/{gitRef}/{resolved.TrimEnd('/')}{fragment}";
    }

    private static bool HasScheme(string target)
    {
        int colon = target.IndexOf(':', StringComparison.Ordinal);
        int slash = target.IndexOf('/', StringComparison.Ordinal);
        return colon > 0 && (slash < 0 || colon < slash);
    }

    private static string DirectoryOf(string path)
    {
        int slash = path.AsSpan().LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    private static string? Normalize(string baseDirectory, string relative)
    {
        List<string> segments = [.. baseDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries)];
        foreach (string segment in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
            }
            else if (segment != ".")
            {
                segments.Add(segment);
            }
        }

        return string.Join('/', segments);
    }

    [GeneratedRegex(@"(?<open>\]\()(?<target>[^)\s]+)(?<close>(\s+""[^""]*"")?\))", RegexOptions.CultureInvariant)]
    private static partial Regex InlineLink();

    [GeneratedRegex(@"^(?<label>\s{0,3}\[[^\]]+\]:\s*)(?<target>\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceLink();
}
