using Mauve.Sandbox;

namespace Mauve.Storage;

/// <summary>How a <see cref="MountPlan"/> mounts a snapshot root.</summary>
public enum MountPlanKind
{
    /// <summary>Not specified; rejected wherever a value is required.</summary>
    None = 0,

    /// <summary>A bind mount of <see cref="MountPlan.Source"/>.</summary>
    Bind = 1,

    /// <summary>A new-mount-API filesystem (<c>fsopen</c>/<c>fsconfig</c>/<c>fsmount</c>), for example overlay.</summary>
    FileSystem = 2,
}

/// <summary>Options for <see cref="ActiveSnapshot.GetMountPlan"/> and <see cref="ViewSnapshot.GetMountPlan"/>.</summary>
public sealed record MountPlanOptions
{
    /// <summary>Default options: <c>nosuid</c> and <c>nodev</c>.</summary>
    public static MountPlanOptions Default { get; } = new();

    /// <summary>Ignore set-user-ID and set-group-ID bits. Defaults to <see langword="true"/>.</summary>
    public bool NoSetUid { get; init; } = true;

    /// <summary>Disallow device-node access. Defaults to <see langword="true"/>.</summary>
    public bool NoDevices { get; init; } = true;

    /// <summary>Disallow execution.</summary>
    public bool NoExecute { get; init; }

    /// <summary>Mount read-only even when the snapshot is writable.</summary>
    public bool ReadOnly { get; init; }
}

/// <summary>
/// A description of how to mount a snapshot as a root filesystem. Plans contain absolute host paths
/// beneath the store root and are applied by <c>Mauve.Sandbox</c> inside the sandbox mount namespace
/// (<see cref="ApplyTo"/>) or mounted directly by root callers (<see cref="ActiveSnapshot.MountAsync"/>).
/// A plan is valid only while the snapshot is alive (protected by its lease or reference).
/// </summary>
public sealed record MountPlan
{
    internal MountPlan(MountPlanKind kind, string fileSystemType, string source, IReadOnlyList<KeyValuePair<string, string?>> parameters, bool readOnly, bool noSetUid, bool noDevices, bool noExecute)
    {
        Kind = kind;
        FileSystemType = fileSystemType;
        Source = source;
        Parameters = parameters;
        ReadOnly = readOnly;
        NoSetUid = noSetUid;
        NoDevices = noDevices;
        NoExecute = noExecute;
    }

    /// <summary>The mount kind.</summary>
    public MountPlanKind Kind { get; }

    /// <summary>The filesystem type (<c>overlay</c>), or empty for <see cref="MountPlanKind.Bind"/>.</summary>
    public string FileSystemType { get; }

    /// <summary>The bind source directory, or the filesystem source string.</summary>
    public string Source { get; }

    /// <summary>Ordered <c>fsconfig</c> parameters; a <see langword="null"/> value is a flag.</summary>
    public IReadOnlyList<KeyValuePair<string, string?>> Parameters { get; }

    /// <summary>Mount read-only.</summary>
    public bool ReadOnly { get; }

    /// <summary>Mount <c>nosuid</c>.</summary>
    public bool NoSetUid { get; }

    /// <summary>Mount <c>nodev</c>.</summary>
    public bool NoDevices { get; }

    /// <summary>Mount <c>noexec</c>.</summary>
    public bool NoExecute { get; }

    /// <summary>The equivalent <c>Mauve.Sandbox</c> mount options.</summary>
    public SandboxMountOptions SandboxOptions =>
        (ReadOnly ? SandboxMountOptions.ReadOnly : SandboxMountOptions.None) |
        (NoSetUid ? SandboxMountOptions.NoSetUid : SandboxMountOptions.None) |
        (NoDevices ? SandboxMountOptions.NoDevices : SandboxMountOptions.None) |
        (NoExecute ? SandboxMountOptions.NoExecute : SandboxMountOptions.None);

    /// <summary>The <c>fsconfig</c> parameters as <c>Mauve.Sandbox</c> values.</summary>
    public IReadOnlyList<SandboxFileSystemParameter> SandboxParameters =>
        [.. Parameters.Select(static parameter => parameter.Value is null
            ? SandboxFileSystemParameter.Flag(parameter.Key)
            : SandboxFileSystemParameter.String(parameter.Key, parameter.Value))];

    /// <summary>Configures <paramref name="builder"/> to use this plan as the sandbox root filesystem.</summary>
    public SandboxBuilder ApplyTo(SandboxBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return Kind == MountPlanKind.Bind
            ? builder.WithRootFileSystem(Source, SandboxOptions)
            : builder.WithRootFileSystemMount(FileSystemType, Source, SandboxParameters, SandboxOptions);
    }

    /// <summary>Returns a <c>Mauve.Sandbox</c> mount of this plan at <paramref name="target"/> inside the sandbox.</summary>
    public SandboxMount ToSandboxMount(string target) =>
        Kind == MountPlanKind.Bind
            ? SandboxMount.Bind(Source, target, SandboxOptions)
            : SandboxMount.FileSystem(FileSystemType, Source, SandboxParameters, target, SandboxOptions);

    internal static MountPlan Bind(string source, bool readOnly, MountPlanOptions options) =>
        new(MountPlanKind.Bind, string.Empty, source, [], readOnly || options.ReadOnly, options.NoSetUid, options.NoDevices, options.NoExecute);

    internal static MountPlan FileSystem(string type, string source, IReadOnlyList<KeyValuePair<string, string?>> parameters, MountPlanOptions options) =>
        new(MountPlanKind.FileSystem, type, source, parameters, options.ReadOnly, options.NoSetUid, options.NoDevices, options.NoExecute);
}
