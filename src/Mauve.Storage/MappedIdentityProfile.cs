using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mauve.Storage.Interop;
using Mauve.Storage.Trees;

namespace Mauve.Storage;

/// <summary>
/// Validates and records the user-namespace mapping that <see cref="StorageIdentity.MappedRootless"/> stores
/// were written under, so ownership recorded through one mapping is never reinterpreted through another.
/// </summary>
internal static class MappedIdentityProfile
{
    internal const string RecordName = "ownership-profile";
    private const string Version = "mapped-v1";

    /// <summary>Requires uid 0 inside a non-initial user namespace and returns the profile record text.</summary>
    public static string RequireCurrent()
    {
        if (LibC.GetEffectiveUserId() != 0)
        {
            throw new StorageException(StorageErrorCodes.Unsupported, "StorageIdentity.MappedRootless requires uid 0 inside a user namespace");
        }

        var user = Normalize(File.ReadAllText("/proc/self/uid_map"));
        var group = Normalize(File.ReadAllText("/proc/self/gid_map"));
        if (IsInitial(user) || IsInitial(group))
        {
            throw new StorageException(StorageErrorCodes.Unsupported, "StorageIdentity.MappedRootless must not run in the initial user namespace; use StorageIdentity.Root");
        }

        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{user}|{group}")));
        return $"{Version} {digest}\n";
    }

    /// <summary>Creates the record for a new mapped store, and rejects any mismatch with an existing store.</summary>
    public static void Enforce(Fd root, StorageIdentity identity, bool newStore)
    {
        var present = Fs.TryReadSmallFile(root, RecordName, out var existing);
        if (identity != StorageIdentity.MappedRootless)
        {
            if (present)
            {
                throw new StorageException(StorageErrorCodes.StoreOpenFailed, "the store holds mapped ownership and can be opened only with StorageIdentity.MappedRootless");
            }

            return;
        }

        var expected = RequireCurrent();
        if (present)
        {
            if (!string.Equals(existing, expected, StringComparison.Ordinal))
            {
                throw new StorageException(StorageErrorCodes.StoreOpenFailed, "the store was written under a different user-namespace id mapping");
            }

            return;
        }

        if (!newStore)
        {
            throw new StorageException(StorageErrorCodes.StoreOpenFailed, "an existing store without a mapped ownership profile cannot be opened with StorageIdentity.MappedRootless");
        }

        var temp = Fs.TempName();
        using (var file = Fs.Open(root, temp, LibC.OWriteOnly | LibC.OCreate | LibC.OExclusive, 0x1A4))
        {
            Fs.WriteAll(file, Encoding.UTF8.GetBytes(expected));
            Fs.Fsync(file);
        }

        try
        {
            Fs.Rename(root, temp, root, RecordName, LibC.RenameNoReplace);
        }
        catch (StorageException exception) when (exception.Code == StorageErrorCodes.AlreadyExists)
        {
            _ = Fs.TryUnlink(root, temp);
            if (!Fs.TryReadSmallFile(root, RecordName, out var winner) || !string.Equals(winner, expected, StringComparison.Ordinal))
            {
                throw new StorageException(StorageErrorCodes.StoreOpenFailed, "a concurrent open recorded a different id mapping");
            }
        }

        Fs.Fsync(root);
    }

    private static string Normalize(string map)
    {
        var fields = map.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length == 0 || fields.Length % 3 != 0 || fields.Length > 24)
        {
            throw new StorageException(StorageErrorCodes.Unsupported, "the user-namespace id map is malformed");
        }

        var builder = new StringBuilder();
        for (var index = 0; index < fields.Length; index += 3)
        {
            if (!ulong.TryParse(fields[index], NumberStyles.None, CultureInfo.InvariantCulture, out var inside) ||
                !ulong.TryParse(fields[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var outside) ||
                !ulong.TryParse(fields[index + 2], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            {
                throw new StorageException(StorageErrorCodes.Unsupported, "the user-namespace id map is malformed");
            }

            _ = builder.Append(CultureInfo.InvariantCulture, $"{inside}:{outside}:{count};");
        }

        return builder.ToString();
    }

    private static bool IsInitial(string normalized) => normalized == "0:0:4294967295;";
}
