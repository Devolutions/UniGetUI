using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.Core.Tools;
using UniGetUI.Core.Tools.Tests;
using UniGetUI.PackageEngine.Classes.Manager.ManagerHelpers;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Managers.Generic.PyPI;
using UniGetUI.PackageEngine.Managers.PipManager;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;
using UniGetUI.PackageEngine.Tests.Infrastructure.Assertions;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;
using UniGetUI.PackageEngine.Tests.Infrastructure.Helpers;

namespace UniGetUI.PackageEngine.Tests;

[CollectionDefinition("Pip manager tests", DisableParallelization = true)]
public sealed class PipManagerTestCollection
{
    public const string Name = "Pip manager tests";
}

[Collection(PipManagerTestCollection.Name)]
public sealed class PipManagerTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        AppContext.BaseDirectory,
        nameof(PipManagerTests),
        Guid.NewGuid().ToString("N")
    );

    public PipManagerTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        string secureSettingsRoot = Path.Combine(_testRoot, "SecureSettings");
        Directory.CreateDirectory(secureSettingsRoot);
        SecureSettings.TEST_SecureSettingsRootOverride = secureSettingsRoot;
        AllowCustomManagerPaths(false);
        Settings.ResetSettings();
        Settings.Set(Settings.K.EnableProxy, false);
        Settings.Set(Settings.K.EnableProxyAuth, false);
        Settings.SetValue(Settings.K.ProxyURL, "");
        PyPINetrc.TEST_NetrcPathOverride = "";
        PyPIKeyringClient.TEST_KeyringQueryOverride = static (_, _, _) => null;
        PyPIIndexClient.TEST_ResetState();
    }

    public void Dispose()
    {
        AllowCustomManagerPaths(false);
        SecureSettings.TEST_SecureSettingsRootOverride = null;
        Settings.ResetSettings();
        PyPIIndexClient.TEST_PendingRefresh.Wait(TimeSpan.FromSeconds(30));
        PyPIIndexClient.TEST_CacheFilePathOverride = null;
        PyPIIndexClient.TEST_IndexDownloadOverride = null;
        PyPIIndexClient.TEST_HttpHandlerOverride = null;
        PyPINetrc.TEST_NetrcPathOverride = null;
        PyPIKeyringClient.TEST_KeyringQueryOverride = null;
        PyPIIndexClient.TEST_ResetState();
        CoreData.TEST_DataDirectoryOverride = null;
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [Fact]
    public void InterpretersAreClassifiedByTheEnvironmentTheyBelongTo()
    {
        string venvPython = CreateFile("app", "venv", "Scripts", "python.exe");
        CreateFile("app", "venv", "pyvenv.cfg");
        string flatVenvPython = CreateFile("flat", "python.exe");
        CreateFile("flat", "pyvenv.cfg");
        string condaEnvPython = CreateFile("miniconda3", "envs", "tools", "python.exe");
        Directory.CreateDirectory(Path.Combine(_testRoot, "miniconda3", "envs", "tools", "conda-meta"));
        string condaUnixEnvPython = CreateFile("miniforge", "envs", "ml", "bin", "python");
        Directory.CreateDirectory(Path.Combine(_testRoot, "miniforge", "envs", "ml", "conda-meta"));
        string condaBasePython = CreateFile("miniconda3", "python.exe");
        Directory.CreateDirectory(Path.Combine(_testRoot, "miniconda3", "conda-meta"));
        string embeddedPython = CreateFile("someapp", "python", "python.exe");
        CreateFile("someapp", "python", "python313._pth");
        string systemPython = CreateFile("Python314", "python.exe");

        Assert.Equal(PythonEnvironmentKind.VirtualEnvironment, Pip.ClassifyEnvironment(venvPython));
        Assert.Equal(PythonEnvironmentKind.VirtualEnvironment, Pip.ClassifyEnvironment(flatVenvPython));
        Assert.Equal(PythonEnvironmentKind.CondaEnvironment, Pip.ClassifyEnvironment(condaEnvPython));
        Assert.Equal(PythonEnvironmentKind.CondaEnvironment, Pip.ClassifyEnvironment(condaUnixEnvPython));
        Assert.Equal(PythonEnvironmentKind.System, Pip.ClassifyEnvironment(condaBasePython));
        Assert.Equal(PythonEnvironmentKind.Embedded, Pip.ClassifyEnvironment(embeddedPython));
        Assert.Equal(PythonEnvironmentKind.System, Pip.ClassifyEnvironment(systemPython));
        Assert.True(Pip.IsEnvironmentManaged(systemPython));
        Assert.False(Pip.IsEnvironmentManaged(venvPython));
        Assert.False(Pip.IsEnvironmentManaged(condaEnvPython));
        Assert.False(Pip.IsEnvironmentManaged(embeddedPython));
    }

    [Fact]
    public void EnvironmentChoicesOverrideTheDefaultAndReorderTheCandidates()
    {
        string venvPython = CreateFile("app", "venv", "Scripts", "python.exe");
        CreateFile("app", "venv", "pyvenv.cfg");
        string systemPython = CreateFile("Python314", "python.exe");

        Pip.SetEnvironmentManaged(venvPython, true);
        Assert.Null(Pip.GetEnvironmentChoice(venvPython));

        AllowCustomManagerPaths(true);
        Pip.SetEnvironmentManaged(venvPython, true);
        Pip.SetEnvironmentManaged(systemPython, false);

        Assert.True(Pip.GetEnvironmentChoice(venvPython));
        Assert.False(Pip.GetEnvironmentChoice(systemPython));
        Assert.Equal([venvPython, systemPython], Pip.OrderCandidates([systemPython, venvPython], []));

        Pip.SetEnvironmentManaged(venvPython, false);
        Pip.SetEnvironmentManaged(systemPython, true);

        Assert.False(Pip.GetEnvironmentChoice(venvPython));
        Assert.Null(Pip.GetEnvironmentChoice(systemPython));
        Assert.Equal([systemPython, venvPython], Pip.OrderCandidates([venvPython, systemPython], []));
    }

    [Fact]
    public void AnOptInStopsCountingOnceCustomPathsAreDisallowedAgain()
    {
        string venvPython = CreateFile("app", "venv", "Scripts", "python.exe");
        CreateFile("app", "venv", "pyvenv.cfg");

        AllowCustomManagerPaths(true);
        Pip.SetEnvironmentManaged(venvPython, true);
        Assert.True(Pip.IsEnvironmentManaged(venvPython));

        AllowCustomManagerPaths(false);
        Assert.False(Pip.IsEnvironmentManaged(venvPython));
    }

    [Fact]
    public void AnInterpreterThatCannotBeInspectedIsNotManaged()
    {
        Assert.Equal(PythonEnvironmentKind.Unknown, Pip.ClassifyEnvironment("bad\0path"));
        Assert.False(Pip.IsEnvironmentManaged("bad\0path"));
    }

    [Fact]
    public void AutomaticSelectionSkipsUnmanagedEnvironments()
    {
        string venvPython = CreateFile("app", "venv", "Scripts", "python.exe");
        CreateFile("app", "venv", "pyvenv.cfg");
        string systemPython = CreateFile("Python314", "python.exe");

        Assert.Equal(new(false, ""), new ScriptedPip([venvPython]).GetExecutableFile());
        Assert.Equal(new(true, systemPython), new ScriptedPip([venvPython, systemPython]).GetExecutableFile());
    }

    [Fact]
    public void ASelectedExecutableIsHonouredUnlessItsEnvironmentIsIgnored()
    {
        string venvPython = CreateFile("app", "venv", "Scripts", "python.exe");
        CreateFile("app", "venv", "pyvenv.cfg");
        string firstSystem = CreateFile("Python314", "python.exe");
        string secondSystem = CreateFile("Python313", "python.exe");
        AllowCustomManagerPaths(true);
        var pip = new ScriptedPip([firstSystem, secondSystem, venvPython]);

        Settings.SetDictionaryItem(Settings.K.ManagerPaths, pip.Name, venvPython);
        Assert.Equal(new(true, venvPython), pip.GetExecutableFile());

        Settings.SetDictionaryItem(Settings.K.ManagerPaths, pip.Name, secondSystem);
        Pip.SetEnvironmentManaged(secondSystem, false);
        Assert.Equal(new(true, firstSystem), pip.GetExecutableFile());
    }

    [Fact]
    public void APickedExecutableIsRecognisedThroughAnyInterpreterInItsEnvironment()
    {
        string venvPython = CreateFile("app", "venv", "bin", "python");
        string venvPython3 = CreateFile("app", "venv", "bin", "python3");
        CreateFile("app", "venv", "pyvenv.cfg");
        string systemPython3 = CreateFile("usr", "bin", "python3");
        AllowCustomManagerPaths(true);
        var pip = new ScriptedPip([systemPython3, venvPython3]);
        Settings.SetDictionaryItem(Settings.K.ManagerPaths, pip.Name, venvPython);

        Assert.True(pip.IsChosenExecutable(venvPython3));
        Assert.False(pip.IsChosenExecutable(systemPython3));

        Pip.SetEnvironmentManaged(venvPython3, false);

        Assert.False(pip.IsChosenExecutable(venvPython3));
        Assert.Equal(new(true, systemPython3), pip.GetExecutableFile());
    }

    [Fact]
    public void AnEnvironmentIsRepresentedByTheFirstInterpreterFoundInIt()
    {
        string python3 = CreateFile("usr", "bin", "python3");
        string python = CreateFile("usr", "bin", "python");

        Assert.Equal([python3], Pip.OrderCandidates([python3, python], []));
    }

    [Fact]
    public void AVenvOnPathDoesNotHideTheSystemPythonAndEachEnvironmentIsListedOnce()
    {
        string venvPython = CreateFile("app", "venv", "bin", "python");
        string venvPython3 = CreateFile("app", "venv", "bin", "python3");
        CreateFile("app", "venv", "pyvenv.cfg");
        string systemPython3 = CreateFile("usr", "bin", "python3");

        Assert.Equal(
            [systemPython3, venvPython],
            Pip.OrderCandidates([venvPython, venvPython3, systemPython3], [])
        );
    }

    [Fact]
    public void UncheckingThePickedExecutableExcludesIt()
    {
        string venvPython = CreateFile("app", "venv", "Scripts", "python.exe");
        CreateFile("app", "venv", "pyvenv.cfg");
        string systemPython = CreateFile("Python314", "python.exe");
        AllowCustomManagerPaths(true);
        var pip = new ScriptedPip([systemPython, venvPython]);
        Settings.SetDictionaryItem(Settings.K.ManagerPaths, pip.Name, venvPython);

        Assert.True(pip.IsChosenExecutable(venvPython));
        Assert.Equal(new(true, venvPython), pip.GetExecutableFile());

        Pip.SetEnvironmentManaged(venvPython, false);

        Assert.False(pip.IsChosenExecutable(venvPython));
        Assert.Equal(new(true, systemPython), pip.GetExecutableFile());
    }

    [Fact]
    public void InstallLocationComesFromTheSitePackagesPipReports()
    {
        string sitePackages = Path.Combine("app", "venv", "Lib", "site-packages");
        string banner = $"pip 26.0 from {Path.Combine(sitePackages, "pip")} (python 3.13)";
        string python = Path.Combine("app", "venv", "Scripts", "python.exe");

        Assert.Equal(
            Path.Combine(sitePackages, "requests"),
            Pip.ResolveInstallLocation(banner, python, "requests", d => d == Path.Combine(sitePackages, "requests"))
        );
        Assert.Equal(
            Path.Combine(sitePackages, "typing_extensions"),
            Pip.ResolveInstallLocation(banner, python, "typing-extensions", d => d == Path.Combine(sitePackages, "typing_extensions"))
        );
        Assert.Equal(sitePackages, Pip.ResolveInstallLocation(banner, python, "PyYAML", _ => false));
        Assert.Equal(
            Path.Join(Path.Combine("app", "venv", "Scripts"), "Lib", "site-packages"),
            Pip.ResolveInstallLocation("", python, "PyYAML", _ => false)
        );
    }

    [Fact]
    public void InterpretersInTheSameDirectoryShareAnEnvironment()
    {
        string python = CreateFile("env", "bin", "python3");
        string pip = CreateFile("env", "bin", "pip3");
        string other = CreateFile("other", "bin", "python3");

        Assert.True(Pip.IsSameEnvironment(pip, python));
        Assert.False(Pip.IsSameEnvironment(other, python));
        Assert.False(Pip.IsSameEnvironment("", python));
    }

    [Fact]
    public void OnlyTheStoreInstallerAliasIsTreatedAsAStub()
    {
        string stub = CreateFile("stub", "WindowsApps", "python.exe");
        string realStore = CreateFile("store", "WindowsApps", "python.exe");
        Directory.CreateDirectory(
            Path.Combine(_testRoot, "store", "WindowsApps", "PythonSoftwareFoundation.Python.3.12_qbz5n2kfra8p0")
        );

        Assert.True(Pip.IsStoreInstallerStub(stub));
        Assert.False(Pip.IsStoreInstallerStub(realStore));
    }

    private void AllowCustomManagerPaths(bool allowed) =>
        SecureSettings.ApplyForUser(
            Environment.UserName,
            SecureSettings.ResolveKey(SecureSettings.K.AllowCustomManagerPaths),
            allowed
        );

    private sealed class ScriptedPip(IReadOnlyList<string> candidates) : Pip
    {
        public override IReadOnlyList<string> FindCandidateExecutableFiles() => candidates;
    }

    private sealed class ListingPip : Pip
    {
        public IReadOnlyList<Package> ListInstalled() => GetInstalledPackages_UnSafe();

        public IReadOnlyList<Package> ListUpdates() => GetAvailableUpdates_UnSafe();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PipListingsOverrideConfiguredFormatOnlyForListingOnly(bool updates, bool listingOnly)
    {
        string argumentsFile = Path.Combine(_testRoot, "arguments.txt");
        string executable = FailingCommandScript.Create(
            _testRoot, 0, "", "Package Version Latest Type", "------- ------- ------ -----", "pip 24.0 25.0 wheel");
        string script = File.ReadAllText(executable);
        script = OperatingSystem.IsWindows()
            ? script.Replace("@echo off", $"@echo off\r\necho %* > \"{argumentsFile}\"")
            : script.Replace("#!/bin/sh", $"#!/bin/sh\nprintf '%s\\n' \"$@\" > '{argumentsFile}'");
        File.WriteAllText(executable, script);
        var manager = new ListingPip
        {
            Status = new ManagerStatus { Found = true, ExecutablePath = executable, ExecutableCallArgs = "" },
        };

        using var scope = listingOnly ? PackageListingScope.EnterListingOnly() : null;
        Assert.Single(updates ? manager.ListUpdates() : manager.ListInstalled());
        string expected = updates ? "list --outdated" : "list -v";
        if (listingOnly)
            expected += " --format=columns";
        string actual = string.Join(" ", File.ReadAllText(argumentsFile).Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("requests==2.31.0")]
    [InlineData("""[{"name":"requests","version":"2.31.0"}]""")]
    [InlineData("Package Version")]
    [InlineData("Package Version\nrequests 2.31.0")]
    public void UnsupportedPipListingOutputIsIncomplete(string output)
    {
        var manager = new Pip();
        List<Exception> failures = [];
        using (PackageListingScope.TrackFailures(failures.Add))
            Assert.Empty(Pip.ParseInstalledPackages(output.Split('\n'), manager.DefaultSource, manager));
        Assert.IsType<InvalidDataException>(Assert.Single(failures));

        using var scope = PackageListingScope.EnterListingOnly();
        Assert.Throws<InvalidDataException>(() =>
            Pip.ParseInstalledPackages(output.Split('\n'), manager.DefaultSource, manager));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MalformedPipRowsKeepOtherRowsNormallyButFailListingOnly(bool updates)
    {
        var manager = new Pip();
        string[] output =
        [
            "Package Version Latest Type", "------- ------- ------ -----",
            "first 1.0 2.0 wheel", updates ? "broken 1.0" : "broken", "last 1.0 2.0 wheel",
        ];
        IReadOnlyList<Package> Parse() => updates
            ? Pip.ParseAvailableUpdates(output, manager.DefaultSource, manager)
            : Pip.ParseInstalledPackages(output, manager.DefaultSource, manager);
        List<Exception> failures = [];
        using (PackageListingScope.TrackFailures(failures.Add))
            Assert.Equal(["first", "last"], Parse().Select(package => package.Id));
        Assert.IsType<InvalidDataException>(Assert.Single(failures));

        using var scope = PackageListingScope.EnterListingOnly();
        Assert.Throws<InvalidDataException>(Parse);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[notice] A new release of pip is available\n")]
    [InlineData("Package Version\n------- -------\n\n[notice] A new release of pip is available")]
    public void EmptyPipListingsAndKnownNoiseRemainComplete(string output)
    {
        var manager = new Pip();
        using var scope = PackageListingScope.EnterListingOnly();
        Assert.Empty(Pip.ParseInstalledPackages(output.Split('\n'), manager.DefaultSource, manager));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SupportedPipTablesWithKnownNoiseRemainComplete(bool updates)
    {
        var manager = new Pip();
        using var scope = PackageListingScope.EnterListingOnly();
        var packages = updates
            ? Pip.ParseAvailableUpdates(
                File.ReadLines(PackageEngineFixtureFiles.GetPath(Path.Combine("Pip", "outdated-list.txt"))),
                manager.DefaultSource, manager)
            : Pip.ParseInstalledPackages(
                File.ReadLines(PackageEngineFixtureFiles.GetPath(Path.Combine("Pip", "installed-list.txt"))),
                manager.DefaultSource, manager);
        Assert.Equal(["requests", "django-reqtools"], packages.Select(package => package.Id));
    }

    [Fact]
    public void AFailingPipListIsAFailedListingRatherThanAnEmptyOne()
    {
        var pip = new ListingPip
        {
            Status = new ManagerStatus
            {
                Found = true,
                ExecutablePath = FailingCommandScript.Create(
                    _testRoot, 17, "broken environment",
                    "Package Version Latest Type", "------- ------- ------ -----", "pip 24.0 25.0 wheel"),
                ExecutableCallArgs = "",
            },
        };

        Assert.Equal("pip", Assert.Single(pip.ListInstalled()).Id);
        Assert.Equal("pip", Assert.Single(pip.ListUpdates()).Id);
        using var scope = UniGetUI.PackageEngine.Interfaces.PackageListingScope.EnterListingOnly();
        var installed = Assert.Throws<InvalidOperationException>(pip.ListInstalled);
        Assert.Contains("17", installed.Message);
        Assert.Contains("broken environment", installed.Message);
        Assert.Throws<InvalidOperationException>(pip.ListUpdates);
    }

    [Theory]
    [InlineData(
        @"pip 26.2.1 from C:\Python313\Lib\site-packages\pip (python 3.13)",
        @"C:\Python313\Lib\site-packages"
    )]
    [InlineData(
        "pip 24.0 from /home/me/app/venv/lib/python3.12/site-packages/pip (python 3.12)",
        "/home/me/app/venv/lib/python3.12/site-packages"
    )]
    [InlineData(
        @"pip 25.1 from C:\Program Files\My Python\Lib\site-packages\pip (python 3.14)",
        @"C:\Program Files\My Python\Lib\site-packages"
    )]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseSitePackagesDirectoryReadsThePipVersionBanner(string? banner, string? expected)
    {
        Assert.Equal(expected, Pip.ParseSitePackagesDirectory(banner));
    }

    [Fact]
    public void CandidateInterpretersKeepVirtualEnvironmentsBehindSystemPythons()
    {
        string venvPython = CreateFile("app", "venv", "Scripts", "python.exe");
        CreateFile("app", "venv", "pyvenv.cfg");
        string firstSystem = CreateFile("Python314", "python.exe");
        string secondSystem = CreateFile("Python313", "python.exe");

        Assert.Equal(
            [firstSystem, secondSystem, venvPython],
            Pip.OrderCandidates([venvPython, firstSystem], [secondSystem])
        );
    }

    [Fact]
    public void InstalledPythonsOffPathAreFoundNewestFirst()
    {
        string programFiles = Path.Combine(_testRoot, "Program Files");
        string userInstalls = Path.Combine(_testRoot, "Local", "Programs", "Python");
        string installManager = Path.Combine(_testRoot, "Local", "Python");
        string python39 = CreateFile("Program Files", "Python39", "python.exe");
        string python313 = CreateFile("Local", "Programs", "Python", "Python313-arm64", "python.exe");
        string python314 = CreateFile("Local", "Python", "pythoncore-3.14-64", "python.exe");
        CreateFile("Program Files", "PythonManager", "python.exe");
        CreateFile("Program Files", "Python312", "pythonw.exe");
        CreateFile("Program Files", "Other", "python.exe");

        Assert.Equal(
            [python314, python313, python39],
            Pip.FindInstalledPythons(
                [programFiles, userInstalls, installManager, "", Path.Combine(_testRoot, "missing")]
            )
        );
    }

    [WindowsFact]
    public void CandidateInterpretersRankTheStoreStubBehindInstalledPythons()
    {
        string alias = CreateFile("Microsoft", "WindowsApps", "python.exe");
        string venvPython = CreateFile("app", "venv", "Scripts", "python.exe");
        CreateFile("app", "venv", "pyvenv.cfg");
        string installed = CreateFile("Python314", "python.exe");

        Assert.Equal(
            [installed, alias, venvPython],
            Pip.OrderCandidates([venvPython, alias, installed], [installed.ToUpperInvariant()])
        );
    }

    [WindowsFact]
    public void AnInstalledStorePythonKeepsItsPlaceOnPath()
    {
        string alias = CreateFile("Microsoft", "WindowsApps", "python.exe");
        Directory.CreateDirectory(
            Path.Combine(_testRoot, "Microsoft", "WindowsApps", "PythonSoftwareFoundation.Python.3.12_qbz5n2kfra8p0")
        );
        string installed = CreateFile("Python313", "python.exe");

        Assert.Equal([alias, installed], Pip.OrderCandidates([alias], [installed]));
    }

    private string CreateFile(params string[] segments)
    {
        string path = Path.Combine([_testRoot, .. segments]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }

    [Fact]
    public void SimpleIndexParserReadsOnlyProjectNamesWhateverSurroundsThem()
    {
        byte[] json = System.Text.Encoding.UTF8.GetBytes("""
            {
              "meta": { "_last-serial": 123, "api-version": "1.4", "name": "not-a-project" },
              "name": "not-a-project-either",
              "projects": [
                { "_last-serial": 1, "name": "requests" },
                { "name": "caf\u00e9", "extra": { "name": "nested" }, "tags": ["name"] },
                { "name": 7 },
                { "name": "" },
                { "other": "x" },
                { "name": "pytest" }
              ],
              "trailing": [{ "name": "after-the-list" }]
            }
            """);

        Assert.Equal(["requests", "café", "pytest"], PyPIIndexClient.ParseSimpleIndexProjectNames(json));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"projects\": []}")]
    [InlineData("{\"projects\": {\"name\": \"x\"}}")]
    public void SimpleIndexParserRejectsAnIndexWithoutProjects(string json)
    {
        Assert.Throws<InvalidDataException>(() => PyPIIndexClient.ParseSimpleIndexProjectNames(json));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"meta\": {\"api-version\": \"1.0\"}}")]
    [InlineData("{\"projects\": {\"name\": \"x\"}}")]
    [InlineData("{\"projects\": [{\"title\": \"x\"}]}")]
    [InlineData("{\"projects\": [\"x\"]}")]
    public void AnIndexAllowedToBeEmptyStillNeedsAProjectList(string json)
    {
        Assert.Throws<InvalidDataException>(
            () => PyPIIndexClient.ParseSimpleIndexProjectNames(json, allowEmpty: true)
        );
    }

    [Theory]
    [InlineData("{\"projects\": []}")]
    [InlineData("{\"meta\": {\"api-version\": \"1.1\", \"_last-serial\": 0}, \"projects\": []}")]
    public void AnEmptyProjectListIsAnEmptyIndexWhenAllowed(string json)
    {
        Assert.Empty(PyPIIndexClient.ParseSimpleIndexProjectNames(json, allowEmpty: true));
    }

    [Fact]
    public void AnEmptyConfiguredIndexIsSearchedCachedAndPickedUpOncePackagesArePublished()
    {
        const string index = "https://private.example/simple/";
        string cacheDirectory = Path.Combine(_testRoot, "Cache");
        string defaultCacheFile = Path.Combine(cacheDirectory, "pypi_simple_index.cache");
        PyPIIndexClient.TEST_CacheFilePathOverride = defaultCacheFile;

        bool published = false;
        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.RequestUri!.Host != "private.example")
                throw new HttpRequestException("pypi.org must not be downloaded");

            return Volatile.Read(ref published)
                ? SimpleIndexHandler.Json("internal-tool")
                : SimpleIndexHandler.Json();
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Empty(PyPIIndexClient.GetProjectNames(null, index, out string served));
        Assert.Equal(index, served);

        string indexCacheFile = PyPIIndexClient.GetCacheFilePath(index);
        Assert.True(File.Exists(indexCacheFile));
        Assert.Empty(File.ReadAllLines(indexCacheFile));

        PyPIIndexClient.TEST_ResetState();
        Assert.Empty(PyPIIndexClient.GetProjectNames(null, index, out served));
        Assert.Equal(index, served);
        Assert.Equal(1, handler.Requests);

        Volatile.Write(ref published, true);
        File.SetLastWriteTime(indexCacheFile, DateTime.Now.AddDays(-2));
        PyPIIndexClient.TEST_ResetState();

        Assert.Empty(PyPIIndexClient.GetProjectNames(null, index));
        Assert.True(PyPIIndexClient.TEST_PendingRefresh.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(["internal-tool"], PyPIIndexClient.GetProjectNames(null, index, out served));
        Assert.Equal(index, served);
        Assert.False(File.Exists(defaultCacheFile));
    }

    [Fact]
    public void AnIndexJudgedNotToServeJsonIsTriedAgainAfterTheRetryDelay()
    {
        const string index = "https://private.example/simple/";
        PyPIIndexClient.TEST_CacheFilePathOverride = Path.Combine(
            _testRoot,
            "Cache",
            "pypi_simple_index.cache"
        );

        bool servesJson = false;
        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.RequestUri!.Host != "private.example")
                return SimpleIndexHandler.Json("requests");

            return Volatile.Read(ref servesJson)
                ? SimpleIndexHandler.Json("internal-tool")
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("<html></html>", System.Text.Encoding.UTF8, "text/html"),
                };
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        TimeSpan previousDelay = PyPIIndexClient.UnsupportedIndexRetryDelay;
        try
        {
            PyPIIndexClient.UnsupportedIndexRetryDelay = TimeSpan.Zero;

            Assert.Equal(["requests"], PyPIIndexClient.GetProjectNames(null, index, out string served));
            Assert.Equal(PyPIIndexClient.DefaultIndexUrl, served);

            Volatile.Write(ref servesJson, true);
            Assert.Equal(["internal-tool"], PyPIIndexClient.GetProjectNames(null, index, out served));
            Assert.Equal(index, served);
        }
        finally
        {
            PyPIIndexClient.UnsupportedIndexRetryDelay = previousDelay;
        }
    }

    [Fact]
    public void SearchHelpersParseSimpleIndexAndRankPrefixMatchesFirst()
    {
        var names = PyPIIndexClient.ParseSimpleIndexProjectNames(

            PackageEngineFixtureFiles.ReadAllText(Path.Combine("Pip", "simple-index.json"))
        );

        var matches = PyPIIndexClient.SelectSearchMatches("req", names);

        Assert.Equal(
            ["req", "requests", "requestium", "requests-cache", "django-reqtools"],
            matches
        );
    }

    [Fact]
    public void TheLegacyPipIndexCacheIsMovedToTheSharedNameInsteadOfDownloadedAgain()
    {
        string cacheDirectory = Path.Combine(_testRoot, "Cache");
        string cacheFile = Path.Combine(cacheDirectory, "pypi_simple_index.cache");
        string legacyFile = Path.Combine(cacheDirectory, "pip_simple_index.cache");
        Directory.CreateDirectory(cacheDirectory);
        File.WriteAllLines(legacyFile, ["requests", "pytest"]);

        PyPIIndexClient.TEST_CacheFilePathOverride = cacheFile;
        PyPIIndexClient.TEST_IndexDownloadOverride = () =>
            throw new InvalidOperationException("The fresh legacy cache should have been used");

        Assert.Equal(["requests", "pytest"], PyPIIndexClient.GetProjectNames());

        Assert.False(File.Exists(legacyFile));
        Assert.True(File.Exists(cacheFile));
    }

    [Fact]
    public void AStaleLegacyIndexCacheIsDiscardedAndReplacedByAFreshDownload()
    {
        string cacheDirectory = Path.Combine(_testRoot, "Cache");
        string cacheFile = Path.Combine(cacheDirectory, "pypi_simple_index.cache");
        string legacyFile = Path.Combine(cacheDirectory, "pip_simple_index.cache");
        Directory.CreateDirectory(cacheDirectory);
        File.WriteAllLines(legacyFile, ["old"]);
        File.SetLastWriteTime(legacyFile, DateTime.Now.AddDays(-2));

        PyPIIndexClient.TEST_CacheFilePathOverride = cacheFile;
        PyPIIndexClient.TEST_IndexDownloadOverride = () => ["requests"];

        Assert.Equal(["requests"], PyPIIndexClient.GetProjectNames());

        Assert.False(File.Exists(legacyFile));
        Assert.Equal(["requests"], File.ReadAllLines(cacheFile));
        Assert.Empty(Directory.GetFiles(cacheDirectory, "*.tmp"));
    }

    [Fact]
    public void AStaleIndexCacheAnswersTheSearchAtOnceAndIsRefreshedInTheBackground()
    {
        string cacheDirectory = Path.Combine(_testRoot, "Cache");
        string cacheFile = Path.Combine(cacheDirectory, "pypi_simple_index.cache");
        Directory.CreateDirectory(cacheDirectory);
        File.WriteAllLines(cacheFile, ["requests"]);
        File.SetLastWriteTime(cacheFile, DateTime.Now.AddDays(-3));

        using ManualResetEventSlim release = new();
        PyPIIndexClient.TEST_CacheFilePathOverride = cacheFile;
        PyPIIndexClient.TEST_IndexDownloadOverride = () =>
        {
            release.Wait(TimeSpan.FromSeconds(30));
            return ["requests", "pytest"];
        };

        Task<string[]> search = Task.Run(() => PyPIIndexClient.GetProjectNames());
        Assert.True(search.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(["requests"], search.Result);

        Task refresh = PyPIIndexClient.TEST_PendingRefresh;
        Assert.False(refresh.IsCompleted);
        release.Set();
        Assert.True(refresh.Wait(TimeSpan.FromSeconds(10)));

        Assert.Equal(["requests", "pytest"], File.ReadAllLines(cacheFile));
        Assert.Equal(["requests", "pytest"], PyPIIndexClient.GetProjectNames());
    }

    [Fact]
    public void AFailedRefreshKeepsServingTheStaleIndexCache()
    {
        string cacheDirectory = Path.Combine(_testRoot, "Cache");
        string cacheFile = Path.Combine(cacheDirectory, "pypi_simple_index.cache");
        Directory.CreateDirectory(cacheDirectory);
        File.WriteAllLines(cacheFile, ["requests"]);
        DateTime written = DateTime.Now.AddDays(-3);
        File.SetLastWriteTime(cacheFile, written);

        int downloads = 0;
        PyPIIndexClient.TEST_CacheFilePathOverride = cacheFile;
        PyPIIndexClient.TEST_IndexDownloadOverride = () =>
        {
            Interlocked.Increment(ref downloads);
            throw new HttpRequestException("The download timed out");
        };

        Assert.Equal(["requests"], PyPIIndexClient.GetProjectNames());
        Assert.True(PyPIIndexClient.TEST_PendingRefresh.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, Volatile.Read(ref downloads));

        Assert.Equal(["requests"], PyPIIndexClient.GetProjectNames());
        Assert.True(PyPIIndexClient.TEST_PendingRefresh.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(["requests"], File.ReadAllLines(cacheFile));
        Assert.Equal(written, File.GetLastWriteTime(cacheFile));
    }

    [Fact]
    public void AStaleMirrorIndexCacheIsRefreshedFromTheMirrorNotFromPyPI()
    {
        const string mirror = "https://mirror.example/simple/";
        string cacheDirectory = Path.Combine(_testRoot, "Cache");
        string defaultCacheFile = Path.Combine(cacheDirectory, "pypi_simple_index.cache");
        PyPIIndexClient.TEST_CacheFilePathOverride = defaultCacheFile;
        string mirrorCacheFile = PyPIIndexClient.GetCacheFilePath(mirror);
        Directory.CreateDirectory(cacheDirectory);
        File.WriteAllLines(mirrorCacheFile, ["internal-tool"]);
        File.SetLastWriteTime(mirrorCacheFile, DateTime.Now.AddDays(-3));

        using var handler = new SimpleIndexHandler(request =>
            request.RequestUri!.Host == "mirror.example"
                ? SimpleIndexHandler.Json("internal-tool", "internal-lib")
                : throw new HttpRequestException("pypi.org must not be downloaded")
        );
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Equal(["internal-tool"], PyPIIndexClient.GetProjectNames(null, mirror));
        Assert.True(PyPIIndexClient.TEST_PendingRefresh.Wait(TimeSpan.FromSeconds(10)));

        Assert.Equal(["internal-tool", "internal-lib"], File.ReadAllLines(mirrorCacheFile));
        Assert.Equal(["internal-tool", "internal-lib"], PyPIIndexClient.GetProjectNames(null, mirror));
        Assert.False(File.Exists(defaultCacheFile));
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData(null, "", null)]
    [InlineData("https://env.example/simple", "global.index-url='https://config.example/simple'", "https://env.example/simple")]
    [InlineData(null, "global.index-url='https://config.example/simple'", "https://config.example/simple")]
    [InlineData(null, "global.index-url=\"https://config.example/simple\"", "https://config.example/simple")]
    [InlineData(null, "install.index-url='https://install.example/simple'\nglobal.index-url='https://global.example/simple'", "https://install.example/simple")]
    [InlineData(null, "global.index-url='https://global.example/simple'\ninstall.index-url='https://install.example/simple'", "https://install.example/simple")]
    [InlineData(null, "global.extra-index-url='https://extra.example/simple'", null)]
    [InlineData(null, "download.index-url='https://download.example/simple'", null)]
    [InlineData("  ", "global.index-url='https://config.example/simple'", "https://config.example/simple")]
    public void TheConfiguredIndexUrlFollowsPipsPrecedence(
        string? environmentValue,
        string configuration,
        string? expected
    )
    {
        Assert.Equal(
            expected,
            Pip.ResolveConfiguredIndexUrl(
                environmentValue,
                configuration.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            )
        );
    }

    [Theory]
    [InlineData(null, PyPIIndexClient.DefaultIndexUrl)]
    [InlineData("", PyPIIndexClient.DefaultIndexUrl)]
    [InlineData("https://pypi.org/simple", PyPIIndexClient.DefaultIndexUrl)]
    [InlineData("https://PyPI.org/simple/", PyPIIndexClient.DefaultIndexUrl)]
    [InlineData("C:\\wheels", PyPIIndexClient.DefaultIndexUrl)]
    [InlineData("file:///C:/wheels", PyPIIndexClient.DefaultIndexUrl)]
    [InlineData("not a url", PyPIIndexClient.DefaultIndexUrl)]
    [InlineData("https://mirror.example/simple", "https://mirror.example/simple/")]
    [InlineData("'https://mirror.example/pypi/simple/'", "https://mirror.example/pypi/simple/")]
    [InlineData("http://10.0.0.5:8080/simple", "http://10.0.0.5:8080/simple/")]
    public void IndexUrlsAreNormalizedAndPyPIItselfIsTheDefaultIndex(string? configured, string expected)
    {
        Assert.Equal(expected, PyPIIndexClient.NormalizeIndexUrl(configured));
    }

    [Fact]
    public void AConfiguredMirrorIsSearchedAndCachedApartFromPyPI()
    {
        string cacheDirectory = Path.Combine(_testRoot, "Cache");
        string defaultCacheFile = Path.Combine(cacheDirectory, "pypi_simple_index.cache");
        PyPIIndexClient.TEST_CacheFilePathOverride = defaultCacheFile;

        using var handler = new SimpleIndexHandler(request =>
        {
            Assert.Equal("mirror.example", request.RequestUri!.Host);
            Assert.Contains(
                request.Headers.Accept,
                accept => accept.MediaType == "application/vnd.pypi.simple.v1+json"
            );
            return SimpleIndexHandler.Json("internal-tool", "requests");
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Equal(
            ["internal-tool", "requests"],
            PyPIIndexClient.GetProjectNames(null, "https://mirror.example/simple")
        );

        string mirrorCacheFile = PyPIIndexClient.GetCacheFilePath("https://mirror.example/simple/");
        Assert.NotEqual(defaultCacheFile, mirrorCacheFile);
        Assert.Equal(cacheDirectory, Path.GetDirectoryName(mirrorCacheFile));
        Assert.Equal(["internal-tool", "requests"], File.ReadAllLines(mirrorCacheFile));
        Assert.False(File.Exists(defaultCacheFile));
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData("application/octet-stream")]
    [InlineData("application/json")]
    [InlineData(null)]
    public void AMirrorServingTheJsonIndexUnderAnotherContentTypeIsStillUsed(string? contentType)
    {
        PyPIIndexClient.TEST_CacheFilePathOverride = Path.Combine(
            _testRoot,
            "Cache",
            "pypi_simple_index.cache"
        );

        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.RequestUri!.Host != "pypi.tuna.tsinghua.edu.cn")
                throw new HttpRequestException("pypi.org must not be downloaded");

            var content = new ByteArrayContent(
                System.Text.Encoding.UTF8.GetBytes(
                    "{\"meta\": {\"api-version\": \"1.1\", \"_last-serial\": 1}, \"projects\": [{\"name\": \"0\"}, {\"name\": \"requests\"}]}"
                )
            );
            if (contentType is not null)
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Equal(
            ["0", "requests"],
            PyPIIndexClient.GetProjectNames(null, "https://pypi.tuna.tsinghua.edu.cn/simple")
        );
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public void TheIndexThatServedTheNamesIsReportedSoMirrorNamesAreNotLookedUpOnPyPI()
    {
        PyPIIndexClient.TEST_CacheFilePathOverride = Path.Combine(
            _testRoot,
            "Cache",
            "pypi_simple_index.cache"
        );

        using var handler = new SimpleIndexHandler(request =>
            request.RequestUri!.Host switch
            {
                "private.example" => SimpleIndexHandler.Json("internal-tool"),
                "html.example" => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("<html></html>", System.Text.Encoding.UTF8, "text/html"),
                },
                _ => SimpleIndexHandler.Json("requests"),
            }
        );
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Equal(
            ["internal-tool"],
            PyPIIndexClient.GetProjectNames(null, "https://private.example/simple", out string served)
        );
        Assert.Equal("https://private.example/simple/", served);

        Assert.Equal(
            ["internal-tool"],
            PyPIIndexClient.GetProjectNames(null, "https://private.example/simple", out served)
        );
        Assert.Equal("https://private.example/simple/", served);

        Assert.Equal(
            ["requests"],
            PyPIIndexClient.GetProjectNames(null, "https://html.example/simple", out served)
        );
        Assert.Equal(PyPIIndexClient.DefaultIndexUrl, served);

        Assert.Equal(
            ["requests"],
            PyPIIndexClient.GetProjectNames(null, "https://html.example/simple", out served)
        );
        Assert.Equal(PyPIIndexClient.DefaultIndexUrl, served);

        Assert.Equal(["requests"], PyPIIndexClient.GetProjectNames(null, null, out served));
        Assert.Equal(PyPIIndexClient.DefaultIndexUrl, served);
    }

    [Theory]
    [InlineData(
        "global.index-url='https://build:s3cr%40t@nexus.example/simple'",
        "global.index-url='https://****@nexus.example/simple'"
    )]
    [InlineData(
        ":env:.index-url='https://token@nexus.example/simple'",
        ":env:.index-url='https://****@nexus.example/simple'"
    )]
    [InlineData(
        "install.extra-index-url='https://a:b@one.example/simple https://c:d@two.example/simple'",
        "install.extra-index-url='https://****@one.example/simple https://****@two.example/simple'"
    )]
    [InlineData(
        "global.index-url='https://mirror.example/simple'",
        "global.index-url='https://mirror.example/simple'"
    )]
    [InlineData(
        "global.find-links='https://mirror.example/wheels/@latest'",
        "global.find-links='https://mirror.example/wheels/@latest'"
    )]
    [InlineData("global.timeout='60'", "global.timeout='60'")]
    [InlineData(
        "global.index-url='https://build:two words@nexus.example/simple/'",
        "global.index-url='https://****@nexus.example/simple/'"
    )]
    [InlineData(
        "global.index-url=\"https://build:s3'cret@nexus.example/simple/\"",
        "global.index-url=\"https://****@nexus.example/simple/\""
    )]
    [InlineData(
        "global.index-url='https://build:p@ss@nexus.example/simple/'",
        "global.index-url='https://****@nexus.example/simple/'"
    )]
    [InlineData(
        "global.index-url='https://build:s3cret@nexus.example'",
        "global.index-url='https://****@nexus.example'"
    )]
    [InlineData(
        "global.index-url='https://nexus.example/simple?token=a@b'",
        "global.index-url='https://nexus.example/simple?token=a@b'"
    )]
    public void PipConfigurationIsLoggedWithoutUrlCredentials(string line, string expected)
    {
        Assert.Equal(expected, Pip.RedactUrlCredentials(line));
    }

    [Fact]
    public void SearchResultsFromACustomIndexAreRememberedSoTheirDetailsSkipPyPI()
    {
        var manager = new Pip();

        manager.RecordSearchResultIndex(["internal-tool", "requests"], "https://private.example/simple/");
        Assert.True(manager.CameFromCustomIndex("internal-tool"));
        Assert.True(manager.CameFromCustomIndex("Internal-Tool"));
        Assert.True(manager.CameFromCustomIndex("requests"));

        manager.RecordSearchResultIndex(["requests"], PyPIIndexClient.DefaultIndexUrl);
        Assert.False(manager.CameFromCustomIndex("requests"));
        Assert.True(manager.CameFromCustomIndex("internal-tool"));
        Assert.False(manager.CameFromCustomIndex("numpy"));
    }

    [Fact]
    public void ThePyPIAndMirrorIndexCachesNeverMix()
    {
        string cacheDirectory = Path.Combine(_testRoot, "Cache");
        string defaultCacheFile = Path.Combine(cacheDirectory, "pypi_simple_index.cache");
        Directory.CreateDirectory(cacheDirectory);
        File.WriteAllLines(defaultCacheFile, ["requests", "pytest"]);
        PyPIIndexClient.TEST_CacheFilePathOverride = defaultCacheFile;

        using var handler = new SimpleIndexHandler(request =>
            request.RequestUri!.Host == "mirror.example"
                ? SimpleIndexHandler.Json("internal-tool")
                : throw new HttpRequestException("pypi.org must be read from its cache")
        );
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Equal(["requests", "pytest"], PyPIIndexClient.GetProjectNames());
        Assert.Equal(["internal-tool"], PyPIIndexClient.GetProjectNames(null, "https://mirror.example/simple/"));
        Assert.Equal(["requests", "pytest"], PyPIIndexClient.GetProjectNames(null, null));
        Assert.Equal(["internal-tool"], PyPIIndexClient.GetProjectNames(null, "https://mirror.example/simple/"));

        Assert.Equal(["requests", "pytest"], File.ReadAllLines(defaultCacheFile));
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("406")]
    [InlineData("malformed-json")]
    public void AMirrorThatDoesNotServeJsonFallsBackToPyPIAndIsNotAskedAgainBeforeTheRetryDelay(string mirrorAnswer)
    {
        PyPIIndexClient.TEST_CacheFilePathOverride = Path.Combine(
            _testRoot,
            "Cache",
            "pypi_simple_index.cache"
        );

        int mirrorRequests = 0;
        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.RequestUri!.Host != "mirror.example")
                return SimpleIndexHandler.Json("requests");

            Interlocked.Increment(ref mirrorRequests);
            return mirrorAnswer switch
            {
                "406" => new HttpResponseMessage(System.Net.HttpStatusCode.NotAcceptable),
                "malformed-json" => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "<html>",
                        System.Text.Encoding.UTF8,
                        "application/vnd.pypi.simple.v1+json"
                    ),
                },
                _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "<html><body><a href=\"/simple/requests/\">requests</a></body></html>",
                        System.Text.Encoding.UTF8,
                        "text/html"
                    ),
                },
            };
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Equal(["requests"], PyPIIndexClient.GetProjectNames(null, "https://mirror.example/simple/"));
        Assert.Equal(["requests"], PyPIIndexClient.GetProjectNames(null, "https://mirror.example/simple/"));

        Assert.Equal(1, mirrorRequests);
        Assert.False(File.Exists(PyPIIndexClient.GetCacheFilePath("https://mirror.example/simple/")));
    }

    [Theory]
    [InlineData("503")]
    [InlineData("401")]
    [InlineData("connection")]
    public void AnUnreachableMirrorFailsTheSearchInsteadOfFallingBackAndIsTriedAgainNextTime(string failure)
    {
        string defaultCacheFile = Path.Combine(_testRoot, "Cache", "pypi_simple_index.cache");
        PyPIIndexClient.TEST_CacheFilePathOverride = defaultCacheFile;

        const string mirror = "https://mirror.example/simple/";
        int mirrorRequests = 0;
        bool mirrorDown = true;
        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.RequestUri!.Host != "mirror.example")
                throw new InvalidOperationException("pypi.org must not be downloaded");

            if (request.RequestUri.AbsolutePath == "/simple/")
                Interlocked.Increment(ref mirrorRequests);
            if (!Volatile.Read(ref mirrorDown))
                return SimpleIndexHandler.Json("internal-tool");

            return failure switch
            {
                "503" => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable),
                "401" => new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized),
                _ => throw new HttpRequestException("No connection could be made"),
            };
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Throws<HttpRequestException>(() => PyPIIndexClient.GetProjectNames(null, mirror));
        Assert.Throws<HttpRequestException>(() => PyPIIndexClient.GetProjectNames(null, mirror));
        Assert.Equal(2, Volatile.Read(ref mirrorRequests));

        Volatile.Write(ref mirrorDown, false);
        Assert.Equal(["internal-tool"], PyPIIndexClient.GetProjectNames(null, mirror, out string served));
        Assert.Equal(mirror, served);
        Assert.Equal(3, Volatile.Read(ref mirrorRequests));
        Assert.False(File.Exists(defaultCacheFile));
    }

    [Fact]
    public void AnUnreachableMirrorWithACacheKeepsServingIt()
    {
        const string mirror = "https://mirror.example/simple/";
        string cacheDirectory = Path.Combine(_testRoot, "Cache");
        PyPIIndexClient.TEST_CacheFilePathOverride = Path.Combine(cacheDirectory, "pypi_simple_index.cache");
        string mirrorCacheFile = PyPIIndexClient.GetCacheFilePath(mirror);
        Directory.CreateDirectory(cacheDirectory);
        File.WriteAllLines(mirrorCacheFile, ["internal-tool"]);
        File.SetLastWriteTime(mirrorCacheFile, DateTime.Now.AddDays(-3));

        using var handler = new SimpleIndexHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
        );
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Equal(["internal-tool"], PyPIIndexClient.GetProjectNames(null, mirror, out string served));
        Assert.Equal(mirror, served);
        Assert.True(PyPIIndexClient.TEST_PendingRefresh.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(["internal-tool"], PyPIIndexClient.GetProjectNames(null, mirror, out served));
        Assert.Equal(mirror, served);
        Assert.Equal(["internal-tool"], File.ReadAllLines(mirrorCacheFile));
    }

    [Fact]
    public void MirrorCredentialsAreSentAsBasicAuthAndKeptOutOfTheRequestUrl()
    {
        PyPIIndexClient.TEST_CacheFilePathOverride = Path.Combine(
            _testRoot,
            "Cache",
            "pypi_simple_index.cache"
        );

        using var handler = new SimpleIndexHandler(request =>
        {
            Assert.Equal("https://mirror.example/simple/", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            Assert.Equal(
                "build user:p@ss:word",
                System.Text.Encoding.UTF8.GetString(
                    Convert.FromBase64String(request.Headers.Authorization!.Parameter!)
                )
            );
            return SimpleIndexHandler.Json("internal-tool");
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        const string indexUrl = "https://build%20user:p%40ss%3Aword@mirror.example/simple/";
        Assert.Equal(["internal-tool"], PyPIIndexClient.GetProjectNames(null, indexUrl));

        string cacheFile = Path.GetFileName(
            PyPIIndexClient.GetCacheFilePath(PyPIIndexClient.NormalizeIndexUrl(indexUrl))
        );
        Assert.DoesNotContain("build", cacheFile, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mirror", cacheFile, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public void TwoSearchesStartedTogetherShareOneIndexDownload()
    {
        string cacheFile = Path.Combine(_testRoot, "Cache", "pypi_simple_index.cache");
        PyPIIndexClient.TEST_CacheFilePathOverride = cacheFile;

        int downloads = 0;
        using ManualResetEventSlim release = new();
        PyPIIndexClient.TEST_IndexDownloadOverride = () =>
        {
            Interlocked.Increment(ref downloads);
            release.Wait(TimeSpan.FromSeconds(30));
            return ["requests"];
        };

        Task<string[]> first = Task.Run(() => PyPIIndexClient.GetProjectNames());
        Assert.True(
            SpinWait.SpinUntil(() => Volatile.Read(ref downloads) == 1, TimeSpan.FromSeconds(10))
        );

        Task<string[]> second = Task.Run(() => PyPIIndexClient.GetProjectNames());

        // A second download would be visible while the first is still held; single-flight
        // leaves the second search waiting on the same task.
        Assert.False(second.Wait(TimeSpan.FromMilliseconds(200)));
        Assert.Equal(1, Volatile.Read(ref downloads));

        release.Set();

        Assert.Equal(["requests"], first.GetAwaiter().GetResult());
        Assert.Equal(["requests"], second.GetAwaiter().GetResult());
        Assert.Equal(1, downloads);
    }

    [Fact]
    public void NetrcParserHandlesMachinesDefaultsCommentsQuotesMacdefAndUsernameHints()
    {
        const string content = """
            # Global comment
            machine Private.Example
                login "build user"
                account ignored-account
                password "p@ss \"word\" \\1"

            macdef init
                machine fake.example login wrong password wrong

            default login fallback-user password fallback-pass
            """;

        Assert.Equal(
            new PyPIBasicCredential("build user", "p@ss \"word\" \\1"),
            PyPINetrc.Parse(content, "private.example")
        );
        Assert.Equal(
            new PyPIBasicCredential("build user", "p@ss \"word\" \\1"),
            PyPINetrc.Parse(content, "private.example", "build user")
        );
        Assert.Null(PyPINetrc.Parse(content, "private.example", "other-user"));
        Assert.Equal(
            new PyPIBasicCredential("fallback-user", "fallback-pass"),
            PyPINetrc.Parse(content, "unlisted.example")
        );
        Assert.Equal(
            new PyPIBasicCredential("fallback-user", "fallback-pass"),
            PyPINetrc.Parse(content, "fake.example")
        );
    }

    [Fact]
    public void NetrcParserPreservesHashesAndBackslashEscapesInUnquotedValues()
    {
        const string content = """
            machine embedded.example login user#1 password abc#def # trailing comment
            machine leading.example login alice password #leading-hash
            machine escaped.example login my\ user password pass\ word\\\#1
            """;

        Assert.Equal(
            new PyPIBasicCredential("user#1", "abc#def"),
            PyPINetrc.Parse(content, "embedded.example")
        );
        Assert.Equal(
            new PyPIBasicCredential("alice", "#leading-hash"),
            PyPINetrc.Parse(content, "leading.example")
        );
        Assert.Equal(
            new PyPIBasicCredential("my user", @"pass word\#1"),
            PyPINetrc.Parse(content, "escaped.example")
        );
    }

    [Fact]
    public void CustomIndexUsesNetrcCredentialsProactivelyWithoutSpawningKeyring()
    {
        string netrcFile = Path.Combine(_testRoot, ".netrc");
        File.WriteAllText(
            netrcFile,
            "machine private.example login netrc-user password netrc-secret\n"
        );
        PyPINetrc.TEST_NetrcPathOverride = netrcFile;
        PyPIKeyringClient.TEST_KeyringQueryOverride = static (_, _, _) =>
            throw new InvalidOperationException("keyring must not be queried when .netrc succeeds");
        PyPIIndexClient.TEST_CacheFilePathOverride = Path.Combine(
            _testRoot,
            "Cache",
            "pypi_simple_index.cache"
        );

        using var handler = new SimpleIndexHandler(request =>
        {
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            Assert.Equal(
                "netrc-user:netrc-secret",
                System.Text.Encoding.UTF8.GetString(
                    Convert.FromBase64String(request.Headers.Authorization!.Parameter!)
                )
            );
            return SimpleIndexHandler.Json("internal-tool");
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Equal(
            ["internal-tool"],
            PyPIIndexClient.GetProjectNames(null, "https://private.example/simple/")
        );
        Assert.Equal(1, handler.Requests);
    }

    [Fact]
    public void CustomIndex401TriggersKeyringLookupCachesTokenAndRefreshesWhenRejected()
    {
        const string mirror = "https://private.example/simple/";
        string cacheFile = Path.Combine(_testRoot, "Cache", "pypi_simple_index.cache");
        PyPIIndexClient.TEST_CacheFilePathOverride = cacheFile;

        int keyringCalls = 0;
        string acceptedToken = "token-1";
        PyPIKeyringClient.TEST_KeyringQueryOverride = (uri, username, pythonPath) =>
        {
            int call = Interlocked.Increment(ref keyringCalls);
            Assert.Equal("private.example", uri.Host);
            Assert.Null(username);
            Assert.Equal("C:\\fake\\python.exe", pythonPath);
            return new PyPIBasicCredential("vss", $"token-{call}");
        };

        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.Headers.Authorization?.Scheme == "Basic")
            {
                string decoded = System.Text.Encoding.UTF8.GetString(
                    Convert.FromBase64String(request.Headers.Authorization.Parameter!)
                );
                if (decoded == $"vss:{Volatile.Read(ref acceptedToken)}")
                    return SimpleIndexHandler.Json("internal-tool");
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        // First search: anonymous 401 -> keyring acquires token-1 -> retry 200.
        Assert.Equal(
            ["internal-tool"],
            PyPIIndexClient.GetProjectNames(null, mirror, out string served, "C:\\fake\\python.exe")
        );
        Assert.Equal(mirror, served);
        Assert.Equal(1, Volatile.Read(ref keyringCalls));
        Assert.Equal(2, handler.Requests);

        // Second request directly via PyPIIndexCredentials reuses cached token-1 without keyring.
        using (var client = new HttpClient(handler, disposeHandler: false))
        {
            var (cachedResponse, applied) = PyPIIndexCredentials.Send(
                client,
                new Uri(mirror),
                mirror,
                "application/vnd.pypi.simple.v1+json",
                TimeSpan.FromSeconds(10),
                "C:\\fake\\python.exe",
                null
            );
            using (cachedResponse)
            {
                Assert.Equal(System.Net.HttpStatusCode.OK, cachedResponse.StatusCode);
                Assert.Equal(new PyPIBasicCredential("vss", "token-1"), applied);
            }
        }
        Assert.Equal(1, Volatile.Read(ref keyringCalls));
        Assert.Equal(3, handler.Requests);

        // Rotate token on the server: stale cached token-1 gets 401 -> refreshed to token-2.
        Volatile.Write(ref acceptedToken, "token-2");
        using (var client = new HttpClient(handler, disposeHandler: false))
        {
            var (refreshedResponse, applied) = PyPIIndexCredentials.Send(
                client,
                new Uri(mirror),
                mirror,
                "application/vnd.pypi.simple.v1+json",
                TimeSpan.FromSeconds(10),
                "C:\\fake\\python.exe",
                null
            );
            using (refreshedResponse)
            {
                Assert.Equal(System.Net.HttpStatusCode.OK, refreshedResponse.StatusCode);
                Assert.Equal(new PyPIBasicCredential("vss", "token-2"), applied);
            }
        }
        Assert.Equal(2, Volatile.Read(ref keyringCalls));
        Assert.Equal(5, handler.Requests);
    }

    [Fact]
    public void CustomIndex401KeyringFailureEntersCooldownAndDoesNotFallbackWhenProbeFails()
    {
        const string mirror = "https://private.example/simple/";
        string defaultCacheFile = Path.Combine(_testRoot, "Cache", "pypi_simple_index.cache");
        PyPIIndexClient.TEST_CacheFilePathOverride = defaultCacheFile;

        int keyringCalls = 0;
        PyPIKeyringClient.TEST_KeyringQueryOverride = (_, _, _) =>
        {
            Interlocked.Increment(ref keyringCalls);
            return new PyPIBasicCredential("vss", "rejected-token");
        };

        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.RequestUri!.Host != "private.example")
                throw new InvalidOperationException("pypi.org must not be contacted");

            return new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Throws<HttpRequestException>(() => PyPIIndexClient.GetProjectNames(null, mirror));
        Assert.Equal(1, Volatile.Read(ref keyringCalls));

        // Second search within the failure cooldown does not re-spawn keyring.
        Assert.Throws<HttpRequestException>(() => PyPIIndexClient.GetProjectNames(null, mirror));
        Assert.Equal(1, Volatile.Read(ref keyringCalls));
        Assert.False(File.Exists(defaultCacheFile));
    }

    [Fact]
    public void CustomIndexWithUsernameHintInUrlPassesHintToKeyringAndOverridesEmptyPassword()
    {
        const string indexUrl = "https://alice@private.example/simple/";
        PyPIIndexClient.TEST_CacheFilePathOverride = Path.Combine(
            _testRoot,
            "Cache",
            "pypi_simple_index.cache"
        );

        string? observedHint = null;
        PyPIKeyringClient.TEST_KeyringQueryOverride = (_, username, _) =>
        {
            observedHint = username;
            return new PyPIBasicCredential("alice", "keyring-secret");
        };

        List<string?> authHeaders = [];
        using var handler = new SimpleIndexHandler(request =>
        {
            string? decoded =
                request.Headers.Authorization?.Scheme == "Basic"
                    ? System.Text.Encoding.UTF8.GetString(
                        Convert.FromBase64String(request.Headers.Authorization.Parameter!)
                    )
                    : null;
            authHeaders.Add(decoded);
            return decoded == "alice:keyring-secret"
                ? SimpleIndexHandler.Json("internal-tool")
                : new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Equal(["internal-tool"], PyPIIndexClient.GetProjectNames(null, indexUrl));
        Assert.Equal("alice", observedHint);
        Assert.Equal(["alice:", "alice:keyring-secret"], authHeaders);
    }

    [Fact]
    public void Concurrent401RequestsShareOneKeyringLookup()
    {
        const string mirror = "https://private.example/simple/";
        int keyringCalls = 0;
        using ManualResetEventSlim entered = new();
        using ManualResetEventSlim release = new();

        PyPIKeyringClient.TEST_KeyringQueryOverride = (_, _, _) =>
        {
            Interlocked.Increment(ref keyringCalls);
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            return new PyPIBasicCredential("vss", "shared-token");
        };

        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.Headers.Authorization?.Scheme == "Basic")
            {
                string decoded = System.Text.Encoding.UTF8.GetString(
                    Convert.FromBase64String(request.Headers.Authorization.Parameter!)
                );
                if (decoded == "vss:shared-token")
                    return SimpleIndexHandler.Json("internal-tool");
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);
        });
        using var client = new HttpClient(handler, disposeHandler: false);

        Task<System.Net.HttpStatusCode> first = Task.Run(() =>
        {
            var (resp, _) = PyPIIndexCredentials.Send(
                client,
                new Uri(mirror),
                mirror,
                "application/vnd.pypi.simple.v1+json",
                TimeSpan.FromSeconds(10),
                null,
                null
            );
            using (resp)
                return resp.StatusCode;
        });

        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        Task<System.Net.HttpStatusCode> second = Task.Run(() =>
        {
            var (resp, _) = PyPIIndexCredentials.Send(
                client,
                new Uri(mirror),
                mirror,
                "application/vnd.pypi.simple.v1+json",
                TimeSpan.FromSeconds(10),
                null,
                null
            );
            using (resp)
                return resp.StatusCode;
        });

        // Give the second caller time to reach the single-flight lock while the first holds it.
        Assert.False(second.Wait(TimeSpan.FromMilliseconds(150)));
        release.Set();

        Assert.Equal(System.Net.HttpStatusCode.OK, first.GetAwaiter().GetResult());
        Assert.Equal(System.Net.HttpStatusCode.OK, second.GetAwaiter().GetResult());
        Assert.Equal(1, Volatile.Read(ref keyringCalls));
    }

    [Fact]
    public async Task ConcurrentStaleKeyringRefreshFailureRespectsCooldown()
    {
        const string mirror = "https://private.example/simple/";
        bool acceptToken = true;
        int keyringCalls = 0;
        using ManualResetEventSlim enteredRefresh = new();
        using ManualResetEventSlim releaseRefresh = new();

        PyPIKeyringClient.TEST_KeyringQueryOverride = (_, _, _) =>
        {
            int call = Interlocked.Increment(ref keyringCalls);
            if (call == 1)
                return new PyPIBasicCredential("vss", "stale-token");

            enteredRefresh.Set();
            releaseRefresh.Wait(TimeSpan.FromSeconds(10));
            return new PyPIBasicCredential("vss", "stale-token");
        };

        using var handler = new SimpleIndexHandler(request =>
        {
            if (
                Volatile.Read(ref acceptToken)
                && request.Headers.Authorization?.Scheme == "Basic"
                && System.Text.Encoding.UTF8.GetString(
                    Convert.FromBase64String(request.Headers.Authorization.Parameter!)
                ) == "vss:stale-token"
            )
                return SimpleIndexHandler.Json("internal-tool");

            return new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);
        });
        using var client = new HttpClient(handler, disposeHandler: false);

        // Seed cached keyring credential.
        var (seedResp, _) = PyPIIndexCredentials.Send(
            client,
            new Uri(mirror),
            mirror,
            "application/vnd.pypi.simple.v1+json",
            TimeSpan.FromSeconds(10),
            null,
            null
        );
        using (seedResp)
            Assert.Equal(System.Net.HttpStatusCode.OK, seedResp.StatusCode);

        Volatile.Write(ref acceptToken, false);

        Task<System.Net.HttpStatusCode> first = Task.Run(() =>
        {
            var (resp, _) = PyPIIndexCredentials.Send(
                client,
                new Uri(mirror),
                mirror,
                "application/vnd.pypi.simple.v1+json",
                TimeSpan.FromSeconds(10),
                null,
                null
            );
            using (resp)
                return resp.StatusCode;
        });

        Assert.True(enteredRefresh.Wait(TimeSpan.FromSeconds(10)));

        Task<System.Net.HttpStatusCode> second = Task.Run(() =>
        {
            var (resp, _) = PyPIIndexCredentials.Send(
                client,
                new Uri(mirror),
                mirror,
                "application/vnd.pypi.simple.v1+json",
                TimeSpan.FromSeconds(10),
                null,
                null
            );
            using (resp)
                return resp.StatusCode;
        });

        Assert.NotSame(second, await Task.WhenAny(second, Task.Delay(150)));
        releaseRefresh.Set();

        System.Net.HttpStatusCode[] statuses = await Task.WhenAll(first, second);
        Assert.All(statuses, s => Assert.Equal(System.Net.HttpStatusCode.Unauthorized, s));
        Assert.Equal(2, Volatile.Read(ref keyringCalls)); // 1 initial seed + 1 single refresh attempt
    }

    [Fact]
    public void ProbeTimeoutCoversStalledResponseBody()
    {
        const string mirror = "https://stalled.example/pypi/simple/";
        PyPIIndexClient.TEST_CacheFilePathOverride = Path.Combine(
            _testRoot,
            "Cache",
            "pypi_simple_index.cache"
        );
        PyPIIndexClient.PackageProbeTimeout = TimeSpan.FromMilliseconds(200);

        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/pypi/simple/")
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);

            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream()),
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(
                "application/vnd.pypi.simple.v1+json"
            );
            return response;
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<HttpRequestException>(() => PyPIIndexClient.GetProjectNames(null, mirror));
        sw.Stop();

        Assert.True(
            sw.Elapsed < TimeSpan.FromSeconds(5),
            $"Probe took {sw.Elapsed}, expected cancellation near PackageProbeTimeout"
        );
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new InvalidOperationException(
                "Synchronous Read must not be used for the probe response body"
            );

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void KeyringJsonPayloadParsingAndServiceCandidatesFollowPipConventions()
    {
        Assert.Equal(
            new PyPIBasicCredential("vss", "tok"),
            PyPIKeyringClient.ParseCredentialJson("""{"username":"vss","password":"tok"}""")
        );
        Assert.Equal(
            new PyPIBasicCredential("vss", ""),
            PyPIKeyringClient.ParseCredentialJson("""{"Username":"vss","Password":""}""")
        );
        Assert.Null(PyPIKeyringClient.ParseCredentialJson("""{"username":"","password":"tok"}"""));
        Assert.Null(PyPIKeyringClient.ParseCredentialJson("not json"));

        Assert.Equal(
            [
                "https://private.example:8443/pypi/simple/",
                "https://private.example:8443/pypi/simple",
                "private.example:8443",
            ],
            PyPIKeyringClient.BuildServiceCandidates(
                new Uri("https://user:pass@private.example:8443/pypi/simple/")
            )
        );
    }

    [Theory]
    [InlineData("https://other.example/pypi/simple/")]
    [InlineData("http://private.example/pypi/simple/")]
    [InlineData("https://private.example:8443/pypi/simple/")]
    public void BasicAuthIsNeverAppliedToADifferentOrigin(string targetUrl)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, targetUrl);
        PyPIIndexCredentials.ApplyBasicAuth(
            request,
            new Uri("https://private.example/pypi/simple/"),
            new PyPIBasicCredential("user", "secret")
        );

        Assert.Null(request.Headers.Authorization);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.Unauthorized, true)]
    [InlineData(System.Net.HttpStatusCode.Forbidden, true)]
    [InlineData(System.Net.HttpStatusCode.NotFound, true)]
    [InlineData(System.Net.HttpStatusCode.MethodNotAllowed, false)]
    public void RootBlockedProxyMirrorFallsBackToPyPIWhenPerPackageLookupSucceeds(
        System.Net.HttpStatusCode rootStatus,
        bool jsonProbe
    )
    {
        const string proxy = "https://packagefeedproxy.example/pypi/simple/";
        PyPIIndexClient.TEST_CacheFilePathOverride = Path.Combine(
            _testRoot,
            "Cache",
            "pypi_simple_index.cache"
        );

        int proxyRequests = 0;
        int pypiRequests = 0;
        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.RequestUri!.Host == "packagefeedproxy.example")
            {
                Interlocked.Increment(ref proxyRequests);
                if (request.RequestUri.AbsolutePath == "/pypi/simple/")
                    return new HttpResponseMessage(rootStatus);

                if (request.RequestUri.AbsolutePath == "/pypi/simple/pip/")
                {
                    return jsonProbe
                        ? new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                        {
                            Content = new StringContent(
                                """{"meta":{"api-version":"1.1"},"name":"pip","versions":["26.3"]}""",
                                System.Text.Encoding.UTF8,
                                "application/vnd.pypi.simple.v1+json"
                            ),
                        }
                        : new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                        {
                            Content = new StringContent(
                                "<html><body><a href=\"pip-26.3-py3-none-any.whl\">pip-26.3-py3-none-any.whl</a></body></html>",
                                System.Text.Encoding.UTF8,
                                "text/html"
                            ),
                        };
                }
            }

            if (request.RequestUri.Host == "pypi.org")
            {
                Interlocked.Increment(ref pypiRequests);
                return SimpleIndexHandler.Json("requests", "pip");
            }

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Equal(
            ["requests", "pip"],
            PyPIIndexClient.GetProjectNames(null, proxy, out string served)
        );
        Assert.Equal(PyPIIndexClient.DefaultIndexUrl, served);
        Assert.Equal(2, Volatile.Read(ref proxyRequests));
        Assert.Equal(1, Volatile.Read(ref pypiRequests));

        // Cached in _unusableIndexes: subsequent search skips the proxy entirely.
        Assert.Equal(
            ["requests", "pip"],
            PyPIIndexClient.GetProjectNames(null, proxy, out served)
        );
        Assert.Equal(PyPIIndexClient.DefaultIndexUrl, served);
        Assert.Equal(2, Volatile.Read(ref proxyRequests));
        Assert.Equal(1, Volatile.Read(ref pypiRequests));
    }

    [Fact]
    public void AuthenticatedMirrorWithoutRootListingForwardsCredentialToPackageProbe()
    {
        // Models Azure Artifacts PyPI with PyPI upstream enabled: anonymous GET /simple/ -> 401,
        // authenticated GET /simple/ -> 404 (not implemented), authenticated GET /simple/pip/ -> 200.
        const string feed = "https://artifacts.example/One/_packaging/Feed/pypi/simple/";
        PyPIIndexClient.TEST_CacheFilePathOverride = Path.Combine(
            _testRoot,
            "Cache",
            "pypi_simple_index.cache"
        );

        PyPIKeyringClient.TEST_KeyringQueryOverride = static (_, _, _) =>
            new PyPIBasicCredential("VssSessionToken", "ado-token");

        bool probeCarriedAuth = false;
        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.RequestUri!.Host == "artifacts.example")
            {
                bool authed =
                    request.Headers.Authorization?.Scheme == "Basic"
                    && System.Text.Encoding.UTF8.GetString(
                        Convert.FromBase64String(request.Headers.Authorization.Parameter!)
                    ) == "VssSessionToken:ado-token";

                if (!authed)
                    return new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);

                if (request.RequestUri.AbsolutePath.EndsWith("/simple/", StringComparison.Ordinal))
                    return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);

                if (request.RequestUri.AbsolutePath.EndsWith("/simple/pip/", StringComparison.Ordinal))
                {
                    probeCarriedAuth = true;
                    return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"meta":{"api-version":"1.1"},"name":"pip","versions":["26.3"]}""",
                            System.Text.Encoding.UTF8,
                            "application/vnd.pypi.simple.v1+json"
                        ),
                    };
                }
            }

            if (request.RequestUri.Host == "pypi.org")
                return SimpleIndexHandler.Json("requests");

            throw new InvalidOperationException($"Unexpected request: {request.RequestUri}");
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Equal(
            ["requests"],
            PyPIIndexClient.GetProjectNames(null, feed, out string served)
        );
        Assert.True(probeCarriedAuth);
        Assert.Equal(PyPIIndexClient.DefaultIndexUrl, served);
    }

    [Theory]
    [InlineData("203-signin")]
    [InlineData("cross-origin-login")]
    [InlineData("non-pypi-html")]
    [InlineData("404-no-upstream")]
    public void RootBlockedMirrorDoesNotFallBackWhenProbeIsNotAValidSameOriginPackageResponse(
        string probeOutcome
    )
    {
        const string mirror = "https://private.example/pypi/simple/";
        string defaultCacheFile = Path.Combine(_testRoot, "Cache", "pypi_simple_index.cache");
        PyPIIndexClient.TEST_CacheFilePathOverride = defaultCacheFile;

        using var handler = new SimpleIndexHandler(request =>
        {
            if (request.RequestUri!.Host != "private.example")
                throw new InvalidOperationException("pypi.org must not be contacted");

            if (request.RequestUri.AbsolutePath == "/pypi/simple/")
                return new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);

            return probeOutcome switch
            {
                "203-signin" => new HttpResponseMessage(
                    System.Net.HttpStatusCode.NonAuthoritativeInformation
                )
                {
                    Content = new StringContent(
                        "<html><body><a href=\"/signin\">pip</a></body></html>",
                        System.Text.Encoding.UTF8,
                        "text/html"
                    ),
                },
                "cross-origin-login" => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(
                        HttpMethod.Get,
                        "https://login.microsoftonline.com/common/oauth2/authorize"
                    ),
                    Content = new StringContent(
                        "<html><body><a href=\"https://login.microsoftonline.com\">pip</a></body></html>",
                        System.Text.Encoding.UTF8,
                        "text/html"
                    ),
                },
                "non-pypi-html" => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "<html><body>Sign in to continue</body></html>",
                        System.Text.Encoding.UTF8,
                        "text/html"
                    ),
                },
                _ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound),
            };
        });
        PyPIIndexClient.TEST_HttpHandlerOverride = handler;

        Assert.Throws<HttpRequestException>(() => PyPIIndexClient.GetProjectNames(null, mirror));
        Assert.False(File.Exists(defaultCacheFile));
    }

    [Theory]
    [InlineData("3.13.15", "2.2.0")]
    [InlineData("3.10.2", "2.1.0")]
    [InlineData("3.7.9", "2.0.0")]
    [InlineData("3.6.0", "1.0.0")]
    public void ResolveLatestCompatibleVersionHonoursTheRunningInterpreter(
        string interpreterVersion,
        string expected
    )
    {
        Assert.True(PythonVersion.TryParse(interpreterVersion, out var interpreter));

        var resolved = Pip.ResolveLatestCompatibleVersion(
            "sample-project",
            PackageEngineFixtureFiles.ReadAllText(
                Path.Combine("Pip", "simple-sample-project.json")
            ),
            interpreter
        );

        Assert.Equal(expected, resolved);
    }

    [Theory]
    [InlineData("zope.interface")]
    [InlineData("zope-interface")]
    [InlineData("Zope_Interface")]
    public void ResolveLatestCompatibleVersionMatchesEscapedDistributionFilenames(
        string projectName
    )
    {
        Assert.True(PythonVersion.TryParse("3.11.4", out var interpreter));

        var resolved = Pip.ResolveLatestCompatibleVersion(
            projectName,
            PackageEngineFixtureFiles.ReadAllText(
                Path.Combine("Pip", "simple-zope-interface.json")
            ),
            interpreter
        );

        Assert.Equal("6.0", resolved);
    }

    [Fact]
    public void ResolveLatestCompatibleVersionDoesNotMatchAVersionThatIsOnlyAPrefix()
    {
        Assert.True(PythonVersion.TryParse("3.11.4", out var interpreter));
        const string payload = """
            {
              "versions": ["2.1.0"],
              "files": [{ "filename": "demo-2.1.01-py3-none-any.whl", "yanked": false }]
            }
            """;

        Assert.Null(Pip.ResolveLatestCompatibleVersion("demo", payload, interpreter));
    }

    [Fact]
    public void ResolveLatestCompatibleVersionRejectsAResponseWithoutAVersionList()
    {
        Assert.True(PythonVersion.TryParse("3.11.4", out var interpreter));

        Assert.Throws<InvalidDataException>(
            () => Pip.ResolveLatestCompatibleVersion("demo", """{ "files": [] }""", interpreter)
        );
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData(">=3.8", true)]
    [InlineData(">=3.12", false)]
    [InlineData("not a specifier", false)]
    public void IsInterpreterAllowedTreatsAnAbsentConstraintAsSatisfied(
        string? requiresPython,
        bool expected
    )
    {
        Assert.True(PythonVersion.TryParse("3.11.4", out var interpreter));

        Assert.Equal(expected, Pip.IsInterpreterAllowed(requiresPython, interpreter));
    }

    [Theory]
    [InlineData(
        "pip 26.2.1 from C:\\Python313\\Lib\\site-packages\\pip (python 3.13)",
        "3.13"
    )]
    [InlineData("pip 24.0 from /usr/lib/python3/dist-packages/pip (python 3.11)", "3.11")]
    [InlineData("pip 24.0 from /usr/lib/pip", null)]
    [InlineData(null, null)]
    public void ParseInterpreterVersionReadsThePipVersionBanner(string? banner, string? expected)
    {
        Assert.Equal(expected, Pip.ParseInterpreterVersion(banner));
    }

    [Theory]
    [InlineData("global.index-url='https://mirror.example.test/simple'", true)]
    [InlineData("global.extra-index-url='https://mirror.example.test/simple'", true)]
    [InlineData("global.no-index='true'", true)]
    [InlineData("global.find-links='C:\\\\wheels'", true)]
    [InlineData("install.no-index='true'", true)]
    [InlineData(":env:.config-file='./pip.conf'", false)]
    [InlineData("global.trusted-host='mirror.example.test'", false)]
    [InlineData("global.timeout='60'", false)]
    [InlineData("", false)]
    public void IsIndexConfigurationLineDetectsEverySourceChangingSetting(
        string line,
        bool expected
    )
    {
        Assert.Equal(expected, Pip.IsIndexConfigurationLine(line));
    }

    [Theory]
    [InlineData("zope.interface", "zope-interface")]
    [InlineData("Flask_SQLAlchemy", "flask-sqlalchemy")]
    [InlineData("requests", "requests")]
    public void NormalizeProjectNameForUrlFollowsTheSimpleApiRules(string name, string expected)
    {
        Assert.Equal(expected, Pip.NormalizeProjectNameForUrl(name));
    }

    [Fact]
    public void ParseAvailableUpdatesBuildsPackagesFromFixture()
    {
        var manager = new Pip();

        var packages = Pip.ParseAvailableUpdates(
            File.ReadLines(PackageEngineFixtureFiles.GetPath(Path.Combine("Pip", "outdated-list.txt"))),
            manager.DefaultSource,
            manager
        );

        Assert.Collection(
            packages,
            package =>
            {
                PackageAssert.Matches(package, "Requests", "requests", "2.31.0", "2.32.3");
                PackageAssert.BelongsTo(package, manager, manager.DefaultSource);
            },
            package =>
            {
                PackageAssert.Matches(
                    package,
                    "Django Reqtools",
                    "django-reqtools",
                    "1.0.0",
                    "1.1.0"
                );
                PackageAssert.BelongsTo(package, manager, manager.DefaultSource);
            }
        );
    }

    [Fact]
    public void ParseInstalledPackagesBuildsPackagesFromFixture()
    {
        var manager = new Pip();

        var packages = Pip.ParseInstalledPackages(
            File.ReadLines(PackageEngineFixtureFiles.GetPath(Path.Combine("Pip", "installed-list.txt"))),
            manager.DefaultSource,
            manager
        );

        Assert.Collection(
            packages,
            package =>
            {
                PackageAssert.Matches(package, "Requests", "requests", "2.31.0");
                PackageAssert.BelongsTo(package, manager, manager.DefaultSource);
            },
            package =>
            {
                PackageAssert.Matches(package, "Django Reqtools", "django-reqtools", "1.0.0");
                PackageAssert.BelongsTo(package, manager, manager.DefaultSource);
            }
        );
    }

    [Fact]
    public void VerboseInstalledListingGivesEachPackageItsSitePackagesFolder()
    {
        var manager = new Pip();
        string[][] rows =
        [
            ["Package", "Version", "Editable project location", "Location", "Installer"],
            ["mytool", "0.1.0", @"C:\src\my tool", @"C:\Program Files\Python312\Lib\site-packages", "pip"],
            ["requests", "2.31.0", "", "C:\\Users\\José😀\\AppData\\Roaming\\Python\\Python312\\site-packages", "pip"],
        ];
        // pip pads by Python string length, which counts code points.
        static int Width(string text) => text.EnumerateRunes().Count();
        int[] widths = [.. Enumerable.Range(0, 5).Select(column => rows.Max(row => Width(row[column])))];
        string Line(string[] cells) =>
            string.Join(' ', cells.Select((cell, column) => cell + new string(' ', widths[column] - Width(cell)))).TrimEnd();
        string[] lines =
        [
            Line(rows[0]),
            string.Join(' ', widths.Select(width => new string('-', width))),
            .. rows.Skip(1).Select(Line),
        ];

        var packages = Pip.ParseInstalledPackages(lines, manager.DefaultSource, manager);

        Assert.Collection(
            packages,
            package => Assert.Equal(@"C:\Program Files\Python312\Lib\site-packages", package.InstallLocation),
            package => Assert.Equal(rows[2][3], package.InstallLocation)
        );
    }

    [Fact]
    public void OperationHelperBuildsInstallAndUninstallParameters()
    {
        Settings.Set(Settings.K.EnableProxy, true);
        Settings.Set(Settings.K.EnableProxyAuth, false);
        Settings.SetValue(Settings.K.ProxyURL, "http://proxy.example.test:3128/");
        var manager = new Pip();
        var overridenOptions = new OverridenInstallationOptions();
        overridenOptions.Pip_BreakSystemPackages = true;
        var package = new PackageBuilder()
            .WithManager(manager)
            .WithId("requests")
            .WithOptions(overridenOptions)
            .Build();
        var installOptions = new InstallOptions
        {
            Version = "2.31.0",
            InstallationScope = PackageScope.User,
            PreRelease = true,
            CustomParameters_Install = ["--quiet"],
        };
        var uninstallOptions = new InstallOptions
        {
            CustomParameters_Uninstall = ["--verbose"],
        };

        var installParameters = manager.OperationHelper.GetParameters(
            package,
            installOptions,
            OperationType.Install
        );
        var uninstallParameters = manager.OperationHelper.GetParameters(
            package,
            uninstallOptions,
            OperationType.Uninstall
        );

        Assert.Equal(
            [
                "install",
                "\"requests==2.31.0\"",
                "--no-input",
                "--no-color",
                "--no-cache",
                "--pre",
                "--user",
                "--break-system-packages",
                "--proxy http://proxy.example.test:3128/",
                "--quiet",
            ],
            installParameters
        );
        Assert.Equal(
            [
                "uninstall",
                "requests",
                "--no-input",
                "--no-color",
                "--no-cache",
                "--yes",
                "--break-system-packages",
                "--proxy http://proxy.example.test:3128/",
                "--verbose",
            ],
            uninstallParameters
        );
    }

    [Fact]
    public void OperationHelperUsesAutoRetryMutationsForKnownPipFailures()
    {
        var manager = new Pip();
        var breakSystemPackage = new PackageBuilder().WithManager(manager).WithId("requests").Build();
        var userScopedPackage = new PackageBuilder().WithManager(manager).WithId("requests").Build();

        var externallyManagedResult = manager.OperationHelper.GetResult(
            breakSystemPackage,
            OperationType.Install,
            ["error: externally-managed-environment"],
            1
        );
        var userScopeResult = manager.OperationHelper.GetResult(
            userScopedPackage,
            OperationType.Install,
            ["hint: try again with --user"],
            1
        );
        var failureResult = manager.OperationHelper.GetResult(
            new PackageBuilder().WithManager(manager).WithId("requests").Build(),
            OperationType.Install,
            ["boom"],
            1
        );

        Assert.Equal(OperationVeredict.AutoRetry, externallyManagedResult);
        Assert.True(breakSystemPackage.OverridenOptions.Pip_BreakSystemPackages);
        Assert.Equal(OperationVeredict.AutoRetry, userScopeResult);
        Assert.Equal(PackageScope.User, userScopedPackage.OverridenOptions.Scope);
        Assert.Equal(OperationVeredict.Failure, failureResult);
    }

    [Theory]
    [InlineData(OperationType.Install, OperationVeredict.AutoRetry, PackageScope.User)]
    [InlineData(OperationType.Update, OperationVeredict.Failure, null)]
    public void OperationHelperMovesOnlyNonUpdatesToTheUserSchemeOnARepeatedExternallyManagedFailure(
        OperationType operation,
        OperationVeredict expectedResult,
        string? expectedScope
    )
    {
        var manager = new Pip();
        var package = new PackageBuilder().WithManager(manager).WithId("requests").Build();
        string[] output = ["error: externally-managed-environment"];

        var firstResult = manager.OperationHelper.GetResult(package, operation, output, 1);
        var secondResult = manager.OperationHelper.GetResult(package, operation, output, 1);

        Assert.Equal(OperationVeredict.AutoRetry, firstResult);
        Assert.True(package.OverridenOptions.Pip_BreakSystemPackages);
        Assert.Equal(expectedResult, secondResult);
        Assert.Equal(expectedScope, package.OverridenOptions.Scope);
    }

    private static readonly string[] SharingViolationOutput =
    [
        "Attempting uninstall: botocore",
        "ERROR: Could not install packages due to an OSError: [WinError 32] The process cannot access the file because it is being used by another process: 'C:\\Python314\\Lib\\site-packages\\botocore\\signers.py'",
        "Consider using the `--user` option or check the permissions.",
    ];

    private static readonly string[] PermissionDeniedOutput =
    [
        "ERROR: Could not install packages due to an OSError: [WinError 5] Access is denied: 'C:\\Python314\\Lib\\site-packages\\requests'",
        "Consider using the `--user` option or check the permissions.",
    ];

    [Theory]
    [InlineData(OperationType.Install)]
    [InlineData(OperationType.Update)]
    public void OperationHelperDoesNotMoveToTheUserSchemeOnASharingViolation(
        OperationType operation
    )
    {
        var manager = new Pip();
        var package = new PackageBuilder().WithManager(manager).WithId("boto3").Build();

        var result = manager.OperationHelper.GetResult(
            package,
            operation,
            SharingViolationOutput,
            1
        );

        Assert.Equal(OperationVeredict.Failure, result);
        Assert.Null(package.OverridenOptions.Scope);
    }

    [Fact]
    public void OperationHelperDoesNotMoveAnUpdateToTheUserScheme()
    {
        var manager = new Pip();
        var package = new PackageBuilder().WithManager(manager).WithId("requests").Build();

        var result = manager.OperationHelper.GetResult(
            package,
            OperationType.Update,
            PermissionDeniedOutput,
            1
        );

        Assert.Equal(OperationVeredict.Failure, result);
        Assert.Null(package.OverridenOptions.Scope);
    }

    [Fact]
    public void OperationHelperStillRetriesAnInstallInTheUserSchemeWhenAccessIsDenied()
    {
        var manager = new Pip();
        var package = new PackageBuilder().WithManager(manager).WithId("requests").Build();

        var result = manager.OperationHelper.GetResult(
            package,
            OperationType.Install,
            PermissionDeniedOutput,
            1
        );

        Assert.Equal(OperationVeredict.AutoRetry, result);
        Assert.Equal(PackageScope.User, package.OverridenOptions.Scope);
    }

    [Fact]
    public void PipSerializesItsOperations()
    {
        Assert.True(new Pip().Capabilities.SerializesOperations);
    }

    [Fact]
    public async Task ResolveLatestVersionReportsAFailureWhenTheResolutionBudgetIsAlreadySpent()
    {
        Assert.True(PythonVersion.TryParse("3.12.0", out PythonVersion interpreter));

        using HttpClient client = new(CoreTools.GenericHttpClientParameters);
        using CancellationTokenSource budget = new();
        await budget.CancelAsync();

        Pip.VersionResolution resolution = await Pip.ResolveLatestVersionAsync(
            client,
            "requests",
            interpreter,
            budget.Token
        );

        Assert.True(resolution.Failed);
        Assert.Null(resolution.Version);
        Assert.Contains("ran out of time", resolution.Error);
    }

    [Fact]
    public async Task ResolveLatestVersionKeepsServingLaterLookupsAfterASpentBudget()
    {
        Assert.True(PythonVersion.TryParse("3.12.0", out PythonVersion interpreter));

        using HttpClient client = new(CoreTools.GenericHttpClientParameters);

        for (int i = 0; i < 12; i++)
        {
            using CancellationTokenSource budget = new();
            await budget.CancelAsync();

            Pip.VersionResolution resolution = await Pip
                .ResolveLatestVersionAsync(client, $"package-{i}", interpreter, budget.Token)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(resolution.Failed);
        }
    }

    [Fact]
    public async Task ResolveLatestVersionReportsWhyALookupFailed()
    {
        Assert.True(PythonVersion.TryParse("3.12.0", out PythonVersion interpreter));

        using HttpClient client = new(new StalledHandler())
        {
            Timeout = TimeSpan.FromMilliseconds(200),
        };

        Pip.VersionResolution resolution = await Pip
            .ResolveLatestVersionAsync(client, "pip-5787-timeout", interpreter, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(resolution.Failed);
        Assert.Contains("HttpClient.Timeout", resolution.Error);
        Assert.Contains("TimeoutException", resolution.Error);
    }

    [Fact]
    public void DescribeFailureIncludesEveryInnerException()
    {
        var failure = new HttpRequestException(
            "The SSL connection could not be established, see inner exception.",
            new InvalidOperationException("RemoteCertificateNameMismatch")
        );

        Assert.Equal(
            "HttpRequestException: The SSL connection could not be established, see inner exception."
                + " ---> InvalidOperationException: RemoteCertificateNameMismatch",
            Pip.DescribeFailure(failure)
        );
    }

    [Fact]
    public async Task ResolveLatestVersionKeepsTheReasonWhenItFallsBackToACachedVersion()
    {
        Assert.True(PythonVersion.TryParse("3.12.0", out PythonVersion interpreter));
        const string packageId = "pip-5791-cached";

        using HttpClient client = new(new CachedThenFailingHandler("pip_5791_cached"));

        Pip.VersionResolution first = await Pip.ResolveLatestVersionAsync(
            client,
            packageId,
            interpreter,
            CancellationToken.None
        );
        Pip.VersionResolution second = await Pip.ResolveLatestVersionAsync(
            client,
            packageId,
            interpreter,
            CancellationToken.None
        );

        Assert.Equal("1.0.0", first.Version);
        Assert.Null(first.Error);
        Assert.False(second.Failed);
        Assert.Equal("1.0.0", second.Version);
        Assert.Contains("connection reset", second.Error);
    }

    [Fact]
    public async Task AlookupRecoveredFromTheCacheDoesNotReportAnIncompleteListing()
    {
        Assert.True(PythonVersion.TryParse("3.12.0", out PythonVersion interpreter));
        const string packageId = "pip-6029-cached-recovery";

        using HttpClient client = new(new CachedThenFailingHandler("pip_6029_cached_recovery"));
        List<Exception> failures = [];

        using (PackageListingScope.TrackFailures(failures.Add))
        {
            Pip.VersionResolution first = await Pip.ResolveLatestVersionAsync(
                client,
                packageId,
                interpreter,
                CancellationToken.None
            );
            Assert.Equal("1.0.0", first.Version);

            Pip.VersionResolution second = await Pip.ResolveLatestVersionAsync(
                client,
                packageId,
                interpreter,
                CancellationToken.None
            );
            Assert.False(second.Failed);
            Assert.Equal("1.0.0", second.Version);
        }

        // The second lookup came back from the cache with a usable version,
        // so the listing it belongs to is complete — nothing to report.
        Assert.Empty(failures);
    }

    [Fact]
    public void APerRequestLookupTimeoutNeverSitsBelowTheListingBudget()
    {
        Assert.Equal(Pip.UpdateResolutionBudget, Pip.UpdateRequestTimeout);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"files":[]}""")]
    public async Task MalformedIndexJsonReportsIncompleteNormallyAndFailsListingOnly(string json)
    {
        Assert.True(PythonVersion.TryParse("3.12.0", out PythonVersion interpreter));
        using HttpClient client = new(new IndexJsonHandler(json));
        List<Exception> failures = [];

        using (PackageListingScope.TrackFailures(failures.Add))
        {
            var resolution = await Pip.ResolveLatestVersionAsync(
                client, "pip-5764-malformed-index", interpreter, CancellationToken.None);
            Assert.True(resolution.Failed);
            Assert.Null(resolution.Version);
        }
        Exception failure = Assert.Single(failures);
        Assert.True(failure is System.Text.Json.JsonException or InvalidDataException);

        using var scope = PackageListingScope.EnterListingOnly();
        var strictFailure = await Assert.ThrowsAnyAsync<Exception>(() =>
            Pip.ResolveLatestVersionAsync(client, "pip-5764-malformed-index", interpreter, CancellationToken.None));
        Assert.Equal(failure.GetType(), strictFailure.GetType());
    }

    private sealed class IndexJsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(json),
        });
    }

    private sealed class CachedThenFailingHandler(string wheelStem) : HttpMessageHandler
    {
        private int _calls;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (Interlocked.Increment(ref _calls) > 1)
                throw new HttpRequestException("connection reset");

            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$"""{"versions":["1.0.0"],"files":[{"filename":"{{wheelStem}}-1.0.0-py3-none-any.whl"}]}"""
                ),
            };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
            return Task.FromResult(response);
        }
    }

    private sealed class SimpleIndexHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        public static HttpResponseMessage Json(params string[] names) =>
            new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"meta\":{\"api-version\":\"1.0\"},\"projects\":["
                        + string.Join(",", names.Select(name => $"{{\"name\":\"{name}\"}}"))
                        + "]}",
                    System.Text.Encoding.UTF8,
                    "application/vnd.pypi.simple.v1+json"
                ),
            };

        protected override HttpResponseMessage Send(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _requests);
            return respond(request);
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(Send(request, cancellationToken));
    }

    private sealed class StalledHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }
}
