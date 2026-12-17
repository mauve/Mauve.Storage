using System.Diagnostics;
using System.Reflection;

namespace Mauve.Storage.TestSupport;

/// <summary>
/// Environment lanes a storage test can require. A test whose lane is unavailable is reported as
/// skipped with the reason, so a passing default run is visibly not evidence for that lane.
/// </summary>
[Flags]
internal enum StorageTestLane
{
    /// <summary>Runs everywhere.</summary>
    None = 0,

    /// <summary>
    /// uid 0 with <c>MAUVE_STORAGE_PRIVILEGED_TESTS=1</c>: loopback btrfs, ext4 (project quota), and XFS (reflink) images,
    /// ownership, device nodes, and real mounts.
    /// </summary>
    Privileged = 1,

    /// <summary>A non-root caller with <c>MAUVE_STORAGE_ROOTLESS_TESTS=1</c> and unprivileged user namespaces.</summary>
    Rootless = 2,

    /// <summary>A non-root caller (scenarios that only apply to rootless stores).</summary>
    NonRoot = 4,

    /// <summary>An optimized (Release) build; performance baselines are pinned for optimized code only.</summary>
    OptimizedBuild = 8,

    /// <summary>
    /// uid 0 inside a non-initial user namespace with subordinate id ranges and <c>MAUVE_STORAGE_MAPPED_TESTS=1</c>:
    /// the whole suite then runs with <see cref="StorageIdentity.MappedRootless"/> (ownership preserved through the mapping).
    /// </summary>
    Mapped = 16,
}

internal static class StorageTestEnvironment
{
    public const string PrivilegedVariable = "MAUVE_STORAGE_PRIVILEGED_TESTS";

    public const string RootlessVariable = "MAUVE_STORAGE_ROOTLESS_TESTS";

    public const string MappedVariable = "MAUVE_STORAGE_MAPPED_TESTS";

    public const string RootVariable = "MAUVE_STORAGE_TEST_ROOT";

    private static readonly Lazy<bool> RunningAsRoot = new(ReadEffectiveUserIdIsRoot);

    // This assembly is built with the same configuration as the measured storage assemblies.
    private static readonly Lazy<bool> OptimizedBuild = new(
        () => typeof(StorageTestEnvironment).Assembly.GetCustomAttribute<DebuggableAttribute>() is not { IsJITOptimizerDisabled: true });
    private static readonly Lazy<bool> OverlaySupported = new(ReadOverlaySupported);
    private static readonly Lazy<bool> InitialRootIdentity = new(
        () => IsRoot && HasInitialUserNamespaceMapping(File.ReadAllText("/proc/self/uid_map")));

    public static bool IsRoot => RunningAsRoot.Value;

    /// <summary>True when the suite was asked to run as a mapped-rootless caller and really is uid 0 in a non-initial namespace.</summary>
    public static bool MappedLane => LaneRequested(MappedVariable) && RunningAsRoot.Value && !InitialRootIdentity.Value;

    /// <summary>True when image ownership can be preserved: a real root store or a mapped-rootless store.</summary>
    public static bool PreservesOwnership => UseRootStorageIdentity || MappedLane;

    public static bool UseRootStorageIdentity => InitialRootIdentity.Value;

    internal static bool HasInitialUserNamespaceMapping(string uidMap) =>
        uidMap.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) is ["0", "0", "4294967295"];

    /// <summary>The directory under which portable tests create stores (<c>MAUVE_STORAGE_TEST_ROOT</c> or the temp directory).</summary>
    public static string TestRoot =>
        Environment.GetEnvironmentVariable(RootVariable) is { Length: > 0 } root ? root : Path.GetTempPath();

    /// <summary>True when the host kernel lists the overlay filesystem, the same probe the Overlay backend uses.</summary>
    public static bool OverlayAvailable => OverlaySupported.Value;

    public static bool IsAvailable(StorageTestLane lanes) => SkipReason(lanes) is null;

    public static string? SkipReason(StorageTestLane lanes)
    {
        if (lanes.HasFlag(StorageTestLane.Privileged) && !(LaneRequested(PrivilegedVariable) && RunningAsRoot.Value))
        {
            return $"Privileged storage lane not enabled: set {PrivilegedVariable}=1 and run as uid 0.";
        }

        if (lanes.HasFlag(StorageTestLane.Mapped) && !MappedLane)
        {
            return $"Mapped storage lane not enabled: set {MappedVariable}=1 and run as uid 0 inside a user namespace with subordinate id ranges.";
        }

        if (lanes.HasFlag(StorageTestLane.Rootless) && !(LaneRequested(RootlessVariable) && !RunningAsRoot.Value))
        {
            return $"Rootless storage lane not enabled: set {RootlessVariable}=1 and run as a non-root user.";
        }

        if (lanes.HasFlag(StorageTestLane.NonRoot) && RunningAsRoot.Value)
        {
            return "Requires a non-root caller; this scenario only applies to rootless stores.";
        }

        if (lanes.HasFlag(StorageTestLane.OptimizedBuild) && !OptimizedBuild.Value)
        {
            return "Run in Release: performance baselines are pinned for optimized builds (dotnet test -c Release).";
        }

        return null;
    }

    private static bool ReadOverlaySupported()
    {
        try
        {
            return File.ReadLines("/proc/filesystems").Any(line => line.Split('\t', StringSplitOptions.RemoveEmptyEntries) is [.., "overlay"]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool LaneRequested(string variable) =>
        string.Equals(Environment.GetEnvironmentVariable(variable), "1", StringComparison.Ordinal);

    private static bool ReadEffectiveUserIdIsRoot()
    {
        foreach (var line in File.ReadLines("/proc/self/status"))
        {
            if (line.StartsWith("Uid:", StringComparison.Ordinal))
            {
                var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                return fields.Length > 2 && fields[2] == "0";
            }
        }

        return false;
    }
}
