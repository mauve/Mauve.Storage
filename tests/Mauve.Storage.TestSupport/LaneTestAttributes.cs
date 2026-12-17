namespace Mauve.Storage.TestSupport;

/// <summary>
/// A fact that is reported as skipped, with the reason, when an environment lane it needs is unavailable.
/// The simple name matches xUnit so Mauve.Governance source traceability indexes it.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class FactAttribute : Xunit.FactAttribute
{
    /// <summary>Environment lanes the test needs.</summary>
    public StorageTestLane Requires { get; set; }

    public override string? Skip
    {
        get => base.Skip ?? StorageTestEnvironment.SkipReason(Requires);
        set => base.Skip = value;
    }
}

/// <summary>A theory that is reported as skipped, with the reason, when a needed environment lane is unavailable.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class TheoryAttribute : Xunit.TheoryAttribute
{
    /// <summary>Environment lanes the test needs.</summary>
    public StorageTestLane Requires { get; set; }

    public override string? Skip
    {
        get => base.Skip ?? StorageTestEnvironment.SkipReason(Requires);
        set => base.Skip = value;
    }
}
