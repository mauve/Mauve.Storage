using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Mauve.Storage;

/// <summary>Content digest algorithms accepted by the store.</summary>
public enum DigestAlgorithm
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>SHA-256 (<c>sha256:</c>, 64 lowercase hex characters).</summary>
    Sha256 = 1,

    /// <summary>SHA-512 (<c>sha512:</c>, 128 lowercase hex characters).</summary>
    Sha512 = 2,
}

/// <summary>
/// A validated content digest in OCI form (<c>algorithm:lowercase-hex</c>).
/// The default value is invalid; use <see cref="Parse(string)"/>, <see cref="TryParse"/>, or <see cref="Compute"/>.
/// </summary>
public readonly record struct Digest : ISpanFormattable
{
    private readonly string? _encoded;

    private Digest(DigestAlgorithm algorithm, string hex)
    {
        Algorithm = algorithm;
        Hex = hex;
        _encoded = string.Concat(AlgorithmName(algorithm), ":", hex);
    }

    /// <summary>The digest algorithm.</summary>
    public DigestAlgorithm Algorithm { get; }

    /// <summary>The lowercase hexadecimal digest value.</summary>
    public string Hex { get; } = string.Empty;

    /// <summary>True when this value was produced by parsing or hashing.</summary>
    public bool IsValid => _encoded is not null;

    /// <summary>Parses an OCI digest string.</summary>
    /// <exception cref="FormatException">The value is not a lowercase <c>sha256:</c> or <c>sha512:</c> digest.</exception>
    public static Digest Parse(string value) =>
        TryParse(value, out var digest) ? digest : throw new FormatException("Digest must be sha256:<64 lowercase hex> or sha512:<128 lowercase hex>.");

    /// <summary>Tries to parse an OCI digest string.</summary>
    public static bool TryParse([NotNullWhen(true)] string? value, out Digest digest)
    {
        digest = default;
        if (value is null)
        {
            return false;
        }

        DigestAlgorithm algorithm;
        int length;
        string hex;
        if (value.StartsWith("sha256:", StringComparison.Ordinal))
        {
            algorithm = DigestAlgorithm.Sha256;
            length = 64;
            hex = value[7..];
        }
        else if (value.StartsWith("sha512:", StringComparison.Ordinal))
        {
            algorithm = DigestAlgorithm.Sha512;
            length = 128;
            hex = value[7..];
        }
        else
        {
            return false;
        }

        if (hex.Length != length || !IsLowerHex(hex))
        {
            return false;
        }

        digest = new Digest(algorithm, hex);
        return true;
    }

    /// <summary>Creates a digest from raw hash bytes.</summary>
    public static Digest FromHash(DigestAlgorithm algorithm, ReadOnlySpan<byte> hash)
    {
        var expected = algorithm switch
        {
            DigestAlgorithm.Sha256 => 32,
            DigestAlgorithm.Sha512 => 64,
            DigestAlgorithm.None => throw new ArgumentOutOfRangeException(nameof(algorithm)),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
        };
        if (hash.Length != expected)
        {
            throw new ArgumentException("Hash length does not match the algorithm.", nameof(hash));
        }

        return new Digest(algorithm, Convert.ToHexStringLower(hash));
    }

    /// <summary>Computes the digest of a byte span.</summary>
    public static Digest Compute(ReadOnlySpan<byte> content, DigestAlgorithm algorithm = DigestAlgorithm.Sha256)
    {
        Span<byte> hash = stackalloc byte[64];
        var written = algorithm switch
        {
            DigestAlgorithm.Sha256 => SHA256.HashData(content, hash),
            DigestAlgorithm.Sha512 => SHA512.HashData(content, hash),
            DigestAlgorithm.None => throw new ArgumentOutOfRangeException(nameof(algorithm)),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
        };
        return FromHash(algorithm, hash[..written]);
    }

    /// <summary>Returns the canonical <c>algorithm:hex</c> form.</summary>
    public override string ToString() => _encoded ?? string.Empty;

    /// <inheritdoc />
    public string ToString(string? format, IFormatProvider? formatProvider) => ToString();

    /// <inheritdoc />
    public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
    {
        var value = ToString();
        if (value.AsSpan().TryCopyTo(destination))
        {
            charsWritten = value.Length;
            return true;
        }

        charsWritten = 0;
        return false;
    }

    internal static string AlgorithmName(DigestAlgorithm algorithm) => algorithm switch
    {
        DigestAlgorithm.Sha256 => "sha256",
        DigestAlgorithm.Sha512 => "sha512",
        DigestAlgorithm.None => throw new ArgumentOutOfRangeException(nameof(algorithm)),
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
    };

    internal void ThrowIfInvalid(string parameterName)
    {
        if (!IsValid)
        {
            throw new ArgumentException("Digest is uninitialized.", parameterName);
        }
    }

    private static bool IsLowerHex(string value)
    {
        foreach (var c in value)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Incremental digest computation over streamed content.</summary>
/// <remarks>Creates a hasher for <paramref name="algorithm"/>.</remarks>
public sealed class DigestHasher(DigestAlgorithm algorithm = DigestAlgorithm.Sha256) : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(algorithm switch
    {
        DigestAlgorithm.Sha256 => HashAlgorithmName.SHA256,
        DigestAlgorithm.Sha512 => HashAlgorithmName.SHA512,
        DigestAlgorithm.None => throw new ArgumentOutOfRangeException(nameof(algorithm)),
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
    });

    /// <summary>The digest algorithm.</summary>
    public DigestAlgorithm Algorithm { get; } = algorithm;

    /// <summary>The number of bytes appended.</summary>
    public long Length { get; private set; }

    /// <summary>Appends content.</summary>
    public void Append(ReadOnlySpan<byte> content)
    {
        _hash.AppendData(content);
        Length += content.Length;
    }

    /// <summary>Returns the digest of all appended content and resets the hasher.</summary>
    public Digest Complete()
    {
        Span<byte> buffer = stackalloc byte[64];
        var written = _hash.GetHashAndReset(buffer);
        Length = 0;
        return Digest.FromHash(Algorithm, buffer[..written]);
    }

    /// <inheritdoc />
    public void Dispose() => _hash.Dispose();
}
