using System.Runtime.CompilerServices;

namespace Gamestash.Tests;

/// <summary>Every test app gets the same preset setup code, so tests can create the first account.</summary>
internal static class TestSetup
{
    public const string Code = "TEST-CODE";

#pragma warning disable CA2255 // the test assembly is the only user: set before any app reads its environment
    [ModuleInitializer]
    internal static void Init() => Environment.SetEnvironmentVariable("GAMESTASH_SETUP_CODE", Code);
#pragma warning restore CA2255
}
