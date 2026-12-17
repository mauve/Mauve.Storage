using System.Runtime.CompilerServices;

namespace Mauve.Storage.TestSupport;

/// <summary>
/// A test that is reported as skipped, with the reason, when an environment lane it needs is unavailable.
/// The simple name matches MSTest so Mauve.Governance source traceability indexes it.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class TestMethodAttribute([CallerFilePath] string callerFilePath = "", [CallerLineNumber] int callerLineNumber = -1)
    : Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute(callerFilePath, callerLineNumber)
{
    /// <summary>The source file that declares the attribute.</summary>
    public string CallerFilePath { get; } = callerFilePath;

    /// <summary>The line that declares the attribute.</summary>
    public int CallerLineNumber { get; } = callerLineNumber;

    /// <summary>Environment lanes the test needs.</summary>
    public StorageTestLane Requires { get; set; }

    public override async Task<TestResult[]> ExecuteAsync(ITestMethod testMethod)
    {
        var reason = StorageTestEnvironment.SkipReason(Requires);
        if (reason is not null)
        {
            return [new TestResult { Outcome = UnitTestOutcome.Ignored, LogOutput = reason }];
        }

        return await base.ExecuteAsync(testMethod).ConfigureAwait(false);
    }
}
