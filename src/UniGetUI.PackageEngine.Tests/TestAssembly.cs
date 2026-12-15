using System.Runtime.CompilerServices;
using UniGetUI.PackageEngine.Managers.CargoManager;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace UniGetUI.PackageEngine.Tests;

internal static class TestAssemblySetup
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        CargoHttp.ApiInterval = TimeSpan.Zero;
    }
}
