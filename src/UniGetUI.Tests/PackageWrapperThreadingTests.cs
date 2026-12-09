#if WINDOWS
using System.ComponentModel;
using Avalonia.Headless;
using Avalonia.Threading;
using UniGetUI.Avalonia.ViewModels.Pages;
using UniGetUI.Interface.Enums;
using UniGetUI.PackageEngine;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.PackageLoader;

namespace UniGetUI.Tests;

public sealed class PackageWrapperThreadingTests : IDisposable
{
    private readonly HeadlessUnitTestSession _session =
        HeadlessUnitTestSession.GetOrStartForAssembly(typeof(PackageWrapperThreadingTests).Assembly);
    private readonly PackageBundlesLoader _previousBundles = PackageBundlesLoader.Instance;

    public void Dispose()
    {
        PackageBundlesLoader.Instance = _previousBundles;
    }

    [Fact]
    public Task ATagChangedOnALoaderThreadIsAnnouncedOnTheUIThread() => _session.Dispatch<bool>(async () =>
    {
        var winget = PEInterface.WinGet!;
        var vm = new PackagesPageViewModel(new PackagesPageData
        {
            PageName = "Tests.PackageWrapperThreading",
            PageTitle = "Test",
            IconName = "PackagesBundle",
            Loader = new PackageBundlesLoader_I(PEInterface.Managers),
            DisableAutomaticPackageLoadOnStart = true,
            DisableReload = true,
        });
        var package = new Package("p", "p", "1.0", winget.DefaultSource, winget);
        using var wrapper = new PackageWrapper(package, vm);
        var announced = new List<(string? Property, bool OnUIThread)>();
        wrapper.PropertyChanged += (_, e) => announced.Add((e.PropertyName, Dispatcher.UIThread.CheckAccess()));

        await Task.Run(() => package.SetTag(PackageTag.OnQueue));
        Dispatcher.UIThread.RunJobs();

        Assert.Contains(announced, a => a.Property == nameof(PackageWrapper.ListedOpacity));
        Assert.All(announced, a => Assert.True(a.OnUIThread, $"{a.Property} was raised off the UI thread"));
        Assert.Equal(0.5f, wrapper.ListedOpacity);
        return true;
    }, CancellationToken.None);
}
#endif
