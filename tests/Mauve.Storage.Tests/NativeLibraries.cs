using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Mauve.Storage.Oci;

namespace Mauve.Storage.Tests;

/// <summary>
/// Mauve.Storage.Oci restricts DllImport probing to system paths, so the test host
/// would not find the libzstd.so that eng/libzstd.targets copies beside the tests.
/// </summary>
internal static class NativeLibraries
{
    [ModuleInitializer]
    internal static void ResolveBundledLibzstd() =>
        NativeLibrary.SetDllImportResolver(typeof(OciLayerStore).Assembly, ResolveLibzstd);

    private static nint ResolveLibzstd(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "libzstd.so");
        return name == "libzstd" && File.Exists(path) ? NativeLibrary.Load(path) : 0;
    }
}
