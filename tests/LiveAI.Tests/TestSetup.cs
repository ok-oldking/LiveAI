using System.Runtime.CompilerServices;
using LiveAI.Core;

namespace LiveAI.Tests;

internal static class TestSetup
{
    /// <summary>Keep tests out of the user's real settings and log folder.</summary>
    [ModuleInitializer]
    internal static void UseTemporaryConfigFolder() =>
        AppPaths.ConfigDirectory = Path.Combine(Path.GetTempPath(), "liveai-tests");
}
