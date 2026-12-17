using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Mauve.Cli.Declarations;
using Mauve.Cli.Invocation;

namespace DocsTool;

/// <summary>Publishes one built version into a GitHub Pages tree and refreshes <c>latest</c> and the root mirror.</summary>
/// <remarks>
/// The site root and <c>latest/</c> are plain copies of the newest stable version, so unversioned URLs
/// resolve without redirects. Their HTML pages declare the exact-version page as canonical.
/// </remarks>
[CliCommand("publish", Description = "Publish a built version into a GitHub Pages tree.")]
internal sealed partial class PublishCommand
{
    private const string VersionsFile = "versions.json";
    private static readonly string[] PreservedRootEntries = [".git", ".nojekyll", "CNAME", SiteVersion.Latest];

    /// <summary>The built DocFX site for this version.</summary>
    [CliOption]
    public required DirectoryInfo Site { get; init; }

    /// <summary>Site version folder: <c>main</c> or a SemVer version.</summary>
    [CliOption]
    public required string Version { get; init; }

    /// <summary>The GitHub Pages working tree to update.</summary>
    [CliOption]
    public required DirectoryInfo Pages { get; init; }

    /// <summary>Absolute site URL ending in a slash.</summary>
    [CliOption]
    public string SiteUrl { get; init; } = "https://mauve.github.io/Mauve.Storage/";

    [CliHandler]
    internal int Run()
    {
        if (!SiteVersion.IsValid(Version))
        {
            throw new CliExitCodeException(2, $"'{Version}' is not 'main' or a SemVer version without build metadata.");
        }

        if (!File.Exists(Path.Combine(Site.FullName, "index.html")))
        {
            throw new CliExitCodeException(2, $"'{Site.FullName}' does not contain a built site.");
        }

        _ = Directory.CreateDirectory(Pages.FullName);
        ReplaceDirectory(Site.FullName, Path.Combine(Pages.FullName, Version));

        List<string> versions = [.. Pages.EnumerateDirectories()
            .Select(static directory => directory.Name)
            .Where(SiteVersion.IsValid)];
        string? latest = SelectLatest(versions);
        if (latest is not null)
        {
            string latestSource = Path.Combine(Pages.FullName, latest);
            string latestTarget = Path.Combine(Pages.FullName, SiteVersion.Latest);
            ReplaceDirectory(latestSource, latestTarget);
            AddCanonicalLinks(latestTarget, latest, []);
            RefreshRootMirror(latestSource, versions);
            AddCanonicalLinks(Pages.FullName, latest, [.. versions, SiteVersion.Latest]);
        }

        WriteVersionFiles(versions, latest);
        File.WriteAllText(Path.Combine(Pages.FullName, ".nojekyll"), string.Empty);
        Console.WriteLine($"Published {Version}; latest is {latest ?? "(none)"}; versions: {string.Join(", ", Order(versions))}.");
        return 0;
    }

    /// <summary>Selects the newest stable version, then the newest prerelease, then <c>main</c>.</summary>
    internal static string? SelectLatest(IReadOnlyCollection<string> versions)
    {
        List<string> released = [.. versions.Where(static version => version != SiteVersion.Main)];
        List<string> stable = [.. released.Where(SiteVersion.IsStable)];
        List<string> candidates = stable.Count > 0 ? stable : released;
        return candidates.Count > 0
            ? candidates.Aggregate(static (best, next) => SiteVersion.Compare(next, best) > 0 ? next : best)
            : versions.Contains(SiteVersion.Main) ? SiteVersion.Main : null;
    }

    private static IEnumerable<string> Order(IEnumerable<string> versions) =>
        versions.Where(static version => version == SiteVersion.Main)
            .Concat(versions.Where(static version => version != SiteVersion.Main)
                .Order(Comparer<string>.Create(static (left, right) => SiteVersion.Compare(right, left))));

    private void RefreshRootMirror(string latestSource, IReadOnlyCollection<string> versions)
    {
        foreach (FileSystemInfo entry in Pages.EnumerateFileSystemInfos())
        {
            if (PreservedRootEntries.Contains(entry.Name) || versions.Contains(entry.Name))
            {
                continue;
            }

            if (entry is DirectoryInfo directory)
            {
                directory.Delete(recursive: true);
            }
            else
            {
                entry.Delete();
            }
        }

        CopyDirectory(latestSource, Pages.FullName);
    }

    private void AddCanonicalLinks(string root, string latest, IReadOnlyCollection<string> skipDirectories)
    {
        string canonicalBase = SiteUrl + latest + "/";
        foreach (string file in EnumerateHtml(root, skipDirectories))
        {
            string html = File.ReadAllText(file);
            int head = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
            if (head < 0 || html.Contains("rel=\"canonical\"", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            string link = $"<link rel=\"canonical\" href=\"{canonicalBase}{relative}\">\n";
            File.WriteAllText(file, html.Insert(head, link));
        }
    }

    private static IEnumerable<string> EnumerateHtml(string root, IReadOnlyCollection<string> skipDirectories)
    {
        IEnumerable<string> files = Directory.EnumerateFiles(root, "*.html", SearchOption.TopDirectoryOnly);
        foreach (string directory in Directory.EnumerateDirectories(root))
        {
            string name = Path.GetFileName(directory);
            if (name == ".git" || skipDirectories.Contains(name))
            {
                continue;
            }

            files = files.Concat(Directory.EnumerateFiles(directory, "*.html", SearchOption.AllDirectories));
        }

        return files;
    }

    private void WriteVersionFiles(IReadOnlyCollection<string> versions, string? latest)
    {
        List<string> ordered = [.. Order(versions)];
        WriteVersionFile(Pages.FullName, folder: string.Empty, version: latest, latest, ordered);
        if (latest is not null)
        {
            WriteVersionFile(Path.Combine(Pages.FullName, SiteVersion.Latest), SiteVersion.Latest, latest, latest, ordered);
        }

        foreach (string version in versions)
        {
            WriteVersionFile(Path.Combine(Pages.FullName, version), version, version, latest, ordered);
        }
    }

    private static void WriteVersionFile(string directory, string folder, string? version, string? latest, IReadOnlyList<string> versions)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter json = new(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("folder", folder);
            json.WriteString("version", version);
            json.WriteString("latest", latest);
            json.WriteStartArray("versions");
            foreach (string item in versions)
            {
                json.WriteStringValue(item);
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        File.WriteAllText(Path.Combine(directory, VersionsFile), Encoding.UTF8.GetString(buffer.ToArray()) + "\n");
    }

    private static void ReplaceDirectory(string source, string target)
    {
        if (Directory.Exists(target))
        {
            Directory.Delete(target, recursive: true);
        }

        CopyDirectory(source, target);
    }

    private static void CopyDirectory(string source, string target)
    {
        _ = Directory.CreateDirectory(target);
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            _ = Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        }

        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), overwrite: true);
        }
    }
}
