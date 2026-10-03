using Microsoft.Extensions.Logging;

namespace Mauve.Storage.Oci;

/// <summary>Applies the entries of one OCI layer tar stream to a <see cref="SnapshotWriter"/> under an <see cref="OciUnpackPolicy"/>.</summary>
internal sealed class OciLayerApplier(SnapshotWriter writer, OciUnpackPolicy policy, ILogger logger)
{
    private const string WhiteoutPrefix = ".wh.";
    private const string OpaqueMarker = ".wh..wh..opq";

    public long Entries { get; private set; }

    public long ContentBytes { get; private set; }

    public async ValueTask ApplyAsync(TarStreamReader reader, CancellationToken cancellationToken)
    {
        while (await reader.NextAsync(cancellationToken).ConfigureAwait(false) is { } header)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++Entries > policy.Limits.MaximumEntries)
            {
                throw new StorageException(StorageErrorCodes.LimitExceeded, $"the layer has more than {policy.Limits.MaximumEntries} entries");
            }

            await ApplyEntryAsync(reader, header, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static string ContainTarget(string path, string target, int maximumLength)
    {
        var parent = path.Split('/').SkipLast(1).Where(static part => part.Length > 0).ToList();
        var resolved = target.StartsWith('/') ? [] : new List<string>(parent);
        foreach (var part in target.Split('/'))
        {
            if (part.Length == 0 || part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (resolved.Count == 0)
                {
                    throw Rejected(path, $"symbolic link target '{Bounded(target)}' escapes the layer root");
                }

                resolved.RemoveAt(resolved.Count - 1);
                continue;
            }

            resolved.Add(part);
        }

        var common = 0;
        while (common < parent.Count && common < resolved.Count && parent[common] == resolved[common])
        {
            common++;
        }

        var relative = Enumerable.Repeat("..", parent.Count - common).Concat(resolved.Skip(common)).ToList();
        var result = relative.Count == 0 ? "." : string.Join('/', relative);
        return result.Length > maximumLength
            ? throw Rejected(path, "the contained symbolic link target exceeds the path limit")
            : result;
    }

    private static StorageException Rejected(string path, string reason) =>
        new(StorageErrorCodes.LayerRejected, $"'{Bounded(path)}': {reason}");

    private static string Bounded(string value) => value.Length <= 256 ? value : string.Concat(value.AsSpan(0, 256), "...");

    private async ValueTask ApplyEntryAsync(TarStreamReader reader, TarHeader header, CancellationToken cancellationToken)
    {
        var path = Normalize(header.Name);
        var separator = path.LastIndexOf('/');
        var leaf = separator < 0 ? path : path[(separator + 1)..];
        if (leaf.StartsWith(WhiteoutPrefix, StringComparison.Ordinal))
        {
            ApplyWhiteout(path, separator < 0 ? string.Empty : path[..separator], leaf);
            return;
        }

        switch (header.Kind)
        {
            case TarEntryKind.Directory:
                writer.CreateDirectory(path, Metadata(header, path, directory: true));
                break;
            case TarEntryKind.RegularFile:
                await WriteFileAsync(reader, header, path, cancellationToken).ConfigureAwait(false);
                break;
            case TarEntryKind.Symlink:
                writer.CreateSymlink(path, SymlinkTarget(path, header.LinkName), Metadata(header, path, directory: false));
                break;
            case TarEntryKind.HardLink:
                ApplyHardLink(path, header.LinkName);
                break;
            case TarEntryKind.CharacterDevice:
            case TarEntryKind.BlockDevice:
                if (!policy.AllowDeviceNodes)
                {
                    throw Rejected(path, "device nodes are not allowed by the unpack policy");
                }

                writer.CreateNode(
                    path,
                    header.Kind == TarEntryKind.CharacterDevice ? SnapshotNodeType.CharacterDevice : SnapshotNodeType.BlockDevice,
                    header.DeviceMajor,
                    header.DeviceMinor,
                    Metadata(header, path, directory: false));
                break;
            case TarEntryKind.Fifo:
                if (!policy.AllowFifos)
                {
                    throw Rejected(path, "named pipes are not allowed by the unpack policy");
                }

                writer.CreateNode(path, SnapshotNodeType.Fifo, 0, 0, Metadata(header, path, directory: false));
                break;
            case TarEntryKind.None:
            default:
                throw Rejected(path, "unsupported entry type");
        }
    }

    private void ApplyWhiteout(string path, string directory, string leaf)
    {
        if (leaf == OpaqueMarker)
        {
            writer.MarkOpaque(directory);
            return;
        }

        var hidden = leaf[WhiteoutPrefix.Length..];
        if (hidden.Length == 0 || hidden is "." or ".." || hidden.StartsWith(WhiteoutPrefix, StringComparison.Ordinal))
        {
            throw Rejected(path, "malformed whiteout");
        }

        writer.Whiteout(directory.Length == 0 ? hidden : directory + "/" + hidden);
    }

    private async ValueTask WriteFileAsync(TarStreamReader reader, TarHeader header, string path, CancellationToken cancellationToken)
    {
        if (header.Size > policy.Limits.MaximumFileBytes)
        {
            throw new StorageException(StorageErrorCodes.LimitExceeded, $"'{Bounded(path)}' is larger than {policy.Limits.MaximumFileBytes} bytes");
        }

        var content = new TarEntryStream(reader);
        await using var contentScope = content.ConfigureAwait(false);
        await writer.WriteFileAsync(path, Metadata(header, path, directory: false), content, header.Size, cancellationToken).ConfigureAwait(false);
        ContentBytes += header.Size;
    }

    private void ApplyHardLink(string path, string linkName)
    {
        var target = Normalize(linkName);
        if (target.Length == 0)
        {
            throw Rejected(path, "hard link target is the root");
        }

        if (policy.HardLinksToRegularFilesOnly && !(writer.TryLookup(target, followFinal: false, out _, out var stat) && stat.IsRegular))
        {
            throw Rejected(path, $"hard link target '{Bounded(target)}' is not an existing regular file");
        }

        writer.CreateHardLink(path, target);
    }

    private string SymlinkTarget(string path, string target)
    {
        if (target.Length == 0 || target.Length > policy.Limits.MaximumPathCharacters || target.Contains('\0', StringComparison.Ordinal))
        {
            throw Rejected(path, "invalid symbolic link target");
        }

        if (policy.RejectUnsafeNames && (target.Contains(':', StringComparison.Ordinal) || target.Contains('\\', StringComparison.Ordinal)))
        {
            throw Rejected(path, $"symbolic link target '{Bounded(target)}' contains ':' or '\\'");
        }

        return policy.Symlinks == OciSymlinkPolicy.Contain ? ContainTarget(path, target, policy.Limits.MaximumPathCharacters) : target;
    }

    private string Normalize(string name)
    {
        if (name.Length > policy.Limits.MaximumPathCharacters)
        {
            throw Rejected(name, $"the path exceeds {policy.Limits.MaximumPathCharacters} characters");
        }

        if (name.Contains('\0', StringComparison.Ordinal))
        {
            throw Rejected(name, "the path contains NUL");
        }

        if (policy.RejectUnsafeNames && (name.StartsWith('/') || name.Contains(':', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal)))
        {
            throw Rejected(name, "the path is absolute or contains ':' or '\\'");
        }

        var components = new List<string>();
        foreach (var component in name.Split('/'))
        {
            if (component.Length == 0 || component == ".")
            {
                continue;
            }

            if (component == "..")
            {
                throw Rejected(name, "the path contains '..'");
            }

            components.Add(component);
        }

        return string.Join('/', components);
    }

    private FileMetadata Metadata(TarHeader header, string path, bool directory)
    {
        var mode = header.Mode & policy.ModeMask;
        if (policy.ForceOwnerAccess)
        {
            mode |= directory ? 0x1C0u : 0x180u;
        }

        var userId = header.UserId;
        var groupId = header.GroupId;
        if (policy.Ownership == OwnershipMode.Preserve && policy.IdShift is { } shift)
        {
            userId = shift.Map(userId, path);
            groupId = shift.Map(groupId, path);
        }

        List<KeyValuePair<string, byte[]>>? attributes = null;
        foreach (var attribute in header.ExtendedAttributes)
        {
            if (policy.IsAllowedAttribute(attribute.Key))
            {
                (attributes ??= []).Add(attribute);
            }
            else if (policy.DropDisallowedExtendedAttributes)
            {
                StorageLog.EntryDiscarded(logger, Bounded(path), "extended attribute '" + Bounded(attribute.Key) + "' is not allowed by the unpack policy");
            }
            else
            {
                throw Rejected(path, $"extended attribute '{Bounded(attribute.Key)}' is not allowed by the unpack policy");
            }
        }

        return new FileMetadata
        {
            Mode = mode,
            UserId = userId,
            GroupId = groupId,
            ModifiedTime = header.ModifiedTime,
            ExtendedAttributes = attributes is null ? [] : attributes,
        };
    }
}
