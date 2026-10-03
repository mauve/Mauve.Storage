using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Mauve.Storage;

/// <summary>
/// A validated snapshot key. Keys are 1-200 characters of <c>[A-Za-z0-9._:@+=-]</c> separated by
/// <c>/</c>; empty, <c>.</c>, and <c>..</c> segments are rejected. Keys are unique across active,
/// committed, and view snapshots. The <c>oci/</c> prefix is reserved for <c>Mauve.Storage.Oci</c>.
/// </summary>
public readonly record struct SnapshotKey
{
    private readonly string? _value;

    private SnapshotKey(string value)
    {
        _value = value;
    }

    /// <summary>The key text.</summary>
    public string Value => _value ?? throw new InvalidOperationException("Snapshot key is uninitialized.");

    /// <summary>Creates a validated key.</summary>
    /// <exception cref="ArgumentException">The key violates the key grammar.</exception>
    public static SnapshotKey Create(string value) =>
        TryCreate(value, out var key) ? key : throw new ArgumentException("Snapshot key must be 1-200 characters of [A-Za-z0-9._:@+=-] segments separated by '/'.", nameof(value));

    /// <summary>Tries to create a validated key.</summary>
    public static bool TryCreate([NotNullWhen(true)] string? value, out SnapshotKey key)
    {
        key = default;
        if (!StoreNames.IsValid(value))
        {
            return false;
        }

        key = new SnapshotKey(value);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => _value ?? string.Empty;

    internal string Encode() => StoreNames.Encode(Value);

    internal static bool TryDecode(string encoded, out SnapshotKey key)
    {
        key = default;
        return StoreNames.TryDecode(encoded, out var decoded) && TryCreate(decoded, out key);
    }
}

/// <summary>
/// A validated reference (GC root) name, using the same grammar as <see cref="SnapshotKey"/>,
/// for example <c>fleet/generation/42</c>.
/// </summary>
public readonly record struct ReferenceName
{
    private readonly string? _value;

    private ReferenceName(string value)
    {
        _value = value;
    }

    /// <summary>The name text.</summary>
    public string Value => _value ?? throw new InvalidOperationException("Reference name is uninitialized.");

    /// <summary>Creates a validated name.</summary>
    /// <exception cref="ArgumentException">The name violates the name grammar.</exception>
    public static ReferenceName Create(string value) =>
        TryCreate(value, out var name) ? name : throw new ArgumentException("Reference name must be 1-200 characters of [A-Za-z0-9._:@+=-] segments separated by '/'.", nameof(value));

    /// <summary>Tries to create a validated name.</summary>
    public static bool TryCreate([NotNullWhen(true)] string? value, out ReferenceName name)
    {
        name = default;
        if (!StoreNames.IsValid(value))
        {
            return false;
        }

        name = new ReferenceName(value);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => _value ?? string.Empty;

    internal string Encode() => StoreNames.Encode(Value);

    internal static bool TryDecode(string encoded, out ReferenceName name)
    {
        name = default;
        return StoreNames.TryDecode(encoded, out var decoded) && TryCreate(decoded, out name);
    }
}

/// <summary>Key grammar and reversible single-file-name encoding.</summary>
internal static class StoreNames
{
    public const int MaxLength = 200;

    private const int MaxEncodedLength = 250;

    public static bool IsValid([NotNullWhen(true)] string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return false;
        }

        var escaped = value[0] == '.' ? 1 : 0;
        foreach (var c in value)
        {
            if (c is '/' or ':')
            {
                escaped++;
            }
        }

        if (value.Length + (escaped * 2) > MaxEncodedLength)
        {
            return false;
        }

        foreach (var segment in value.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }

            foreach (var c in segment)
            {
                if (!IsAllowed(c))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static string Encode(string value)
    {
        var builder = new StringBuilder(value.Length + 16);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (IsPlain(c) && !(i == 0 && c == '.'))
            {
                _ = builder.Append(c);
            }
            else
            {
                _ = builder.Append('%').Append(((int)c).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    public static bool TryDecode(string encoded, [NotNullWhen(true)] out string? value)
    {
        value = null;
        var builder = new StringBuilder(encoded.Length);
        for (var i = 0; i < encoded.Length; i++)
        {
            var c = encoded[i];
            if (c == '%')
            {
                if (i + 2 >= encoded.Length ||
                    !int.TryParse(encoded.AsSpan(i + 1, 2), System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var code))
                {
                    return false;
                }

                _ = builder.Append((char)code);
                i += 2;
            }
            else
            {
                _ = builder.Append(c);
            }
        }

        value = builder.ToString();
        return true;
    }

    private static bool IsPlain(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '_' or '-' or '+' or '=' or '@';

    private static bool IsAllowed(char c) => IsPlain(c) || c == ':';
}
