using Mauve.Cli.Declarations;
using Mauve.Cli.Invocation;

namespace DocsTool;

[CliCommand("docs-tool", IsRoot = true, Description = "Stage and publish the versioned Mauve.Storage documentation site.")]
[CliChild<StageCommand>]
[CliChild<PublishCommand>]
internal sealed partial class DocsToolCommand
{
}

internal static class Program
{
    private static int Main(string[] args) => CliInvoker.Run<DocsToolCommand>(args);
}
