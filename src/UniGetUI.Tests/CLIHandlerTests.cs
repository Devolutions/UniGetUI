using System.Text.Json;
using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.Core.Tools;
using UniGetUI.Shared;

namespace UniGetUI.Tests;

public sealed class CLIHandlerTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        nameof(CLIHandlerTests),
        Guid.NewGuid().ToString("N")
    );
    private readonly string _secureSettingsRoot;

    public CLIHandlerTests()
    {
        Directory.CreateDirectory(_testRoot);
        CoreData.TEST_DataDirectoryOverride = Path.Combine(_testRoot, "Data");
        _secureSettingsRoot = Path.Combine(_testRoot, "SecureSettings");
        SecureSettings.TEST_SecureSettingsRootOverride = _secureSettingsRoot;
        Directory.CreateDirectory(CoreData.UniGetUIUserConfigurationDirectory);
        Settings.ResetSettings();
    }

    public void Dispose()
    {
        Settings.ResetSettings();
        CoreData.TEST_DataDirectoryOverride = null;
        SecureSettings.TEST_SecureSettingsRootOverride = null;
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [Fact]
    public void ImportSettings_DoesNotWriteOutsideConfigurationDirectoryForCraftedKeys()
    {
        string pocPath = Path.Combine(_testRoot, "poc.json");
        string escaped = Path.Combine(_testRoot, "evil.bat");
        File.WriteAllText(
            pocPath,
            JsonSerializer.Serialize(
                new Dictionary<string, string>
                {
                    [@"..\..\evil.bat"] = "@echo owned",
                    [@"..\..\..\evil.bat"] = "@echo owned",
                    ["../../evil.bat"] = "@echo owned",
                }
            )
        );

        int result = SharedPreUiCommandDispatcher.ImportSettings(
            ["unigetui", SharedPreUiCommandDispatcher.ImportSettingsArgument, pocPath],
            SharedPreUiCommandDispatcher.WindowsCliExitCodes
        );

        Assert.Equal(SharedPreUiCommandDispatcher.WindowsCliExitCodes.Success, result);
        Assert.False(File.Exists(escaped));
        Assert.Empty(Directory.EnumerateFiles(_testRoot, "evil.bat", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("unigetui://show")]
    [InlineData("unigetui:show")]
    [InlineData("UNIGETUI://Show")]
    [InlineData("unigetui:")]
    public void ProtocolLaunch_DropsArgumentsInjectedAlongsideTheUri(string uri)
    {
        string[] sanitized = SharedPreUiCommandDispatcher.IgnoreArgumentsInjectedIntoProtocolLaunch(
            [uri, SharedPreUiCommandDispatcher.ImportSettingsArgument, @"C:\poc.json"]
        );

        Assert.Equal([uri], sanitized);
        Assert.Null(
            SharedPreUiCommandDispatcher.TryHandle(
                sanitized,
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
    }

    [Fact]
    public void ProtocolLaunch_InjectedImportDoesNotRunAndDoesNotResetSettings()
    {
        Settings.SetValue(Settings.K.FreshValue, "must-survive");

        string pocPath = Path.Combine(_testRoot, "poc.json");
        File.WriteAllText(
            pocPath,
            JsonSerializer.Serialize(
                new Dictionary<string, string> { [@"..\..\evil.bat"] = "@echo owned" }
            )
        );

        string[] injected =
        [
            "unigetui://show",
            SharedPreUiCommandDispatcher.ImportSettingsArgument,
            pocPath,
        ];

        string[] sanitized = SharedPreUiCommandDispatcher.IgnoreArgumentsInjectedIntoProtocolLaunch(
            injected
        );

        Assert.Null(
            SharedPreUiCommandDispatcher.TryHandle(
                sanitized,
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
        Assert.Equal("must-survive", Settings.GetValue(Settings.K.FreshValue));
    }

    [Fact]
    public void ProtocolLaunch_LeavesOrdinaryArgumentsUntouched()
    {
        string[][] untouched =
        [
            ["--import-settings", "settings.json"],
            ["--daemon"],
            ["unigetui://show"],
            [],
        ];

        foreach (string[] args in untouched)
        {
            Assert.Equal(
                args,
                SharedPreUiCommandDispatcher.IgnoreArgumentsInjectedIntoProtocolLaunch(args)
            );
        }
    }

    [Fact]
    public void ProtocolLaunch_InjectedArgumentsDoNotReachProcessArgumentConsumers()
    {
        string[] sanitized = SharedPreUiCommandDispatcher.IgnoreArgumentsInjectedIntoProtocolLaunch(
            ["unigetui://show", "--updateapps", "--import-settings", "poc.json"]
        );

        CoreData.SetSanitizedProcessArguments(sanitized);
        string[] published = CoreData.GetProcessArguments();

        Assert.DoesNotContain("--updateapps", published);
        Assert.DoesNotContain("--import-settings", published);
        Assert.Contains("unigetui://show", published);
        Assert.Equal(Environment.GetCommandLineArgs()[0], published[0]);
    }

    [Fact]
    public void OrdinaryLaunch_PublishesTheSameShapeAsTheRawCommandLine()
    {
        string[] args = ["--daemon"];

        CoreData.SetSanitizedProcessArguments(
            SharedPreUiCommandDispatcher.IgnoreArgumentsInjectedIntoProtocolLaunch(args)
        );

        Assert.Equal(
            [Environment.GetCommandLineArgs()[0], "--daemon"],
            CoreData.GetProcessArguments()
        );
    }

    [Fact]
    public void ImportSettings_ReturnsNoSuchFileWhenInputIsMissing()
    {
        int result = SharedPreUiCommandDispatcher.ImportSettings(
            ["unigetui", SharedPreUiCommandDispatcher.ImportSettingsArgument, Path.Combine(_testRoot, "missing.json")],
            SharedPreUiCommandDispatcher.WindowsCliExitCodes
        );

        Assert.Equal(-1073741809, result);
    }

    [Fact]
    public void ExportAndImportSettings_RoundTripConfiguration()
    {
        string exportPath = Path.Combine(_testRoot, "settings.json");
        Settings.Set(Settings.K.FreshBoolSetting, true);
        Settings.SetValue(Settings.K.FreshValue, "before-export");

        Assert.Equal(
            0,
            SharedPreUiCommandDispatcher.ExportSettings(
                ["unigetui", SharedPreUiCommandDispatcher.ExportSettingsArgument, exportPath],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );

        Settings.Set(Settings.K.FreshBoolSetting, false);
        Settings.SetValue(Settings.K.FreshValue, "after-export");

        Assert.Equal(
            0,
            SharedPreUiCommandDispatcher.ImportSettings(
                ["unigetui", SharedPreUiCommandDispatcher.ImportSettingsArgument, exportPath],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
        Assert.True(Settings.Get(Settings.K.FreshBoolSetting));
        Assert.Equal("before-export", Settings.GetValue(Settings.K.FreshValue));

        var exported = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(exportPath));
        Assert.NotNull(exported);
        Assert.Equal("before-export", exported[Settings.ResolveKey(Settings.K.FreshValue)]);
    }

    [Fact]
    public void EnableDisableAndSetValue_MutateSettings()
    {
        Assert.Equal(
            0,
            SharedPreUiCommandDispatcher.EnableSetting(
                ["unigetui", SharedPreUiCommandDispatcher.EnableSettingArgument, nameof(Settings.K.Test1)],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
        Assert.True(Settings.Get(Settings.K.Test1));

        Assert.Equal(
            0,
            SharedPreUiCommandDispatcher.SetSettingValue(
                [
                    "unigetui",
                    SharedPreUiCommandDispatcher.SetSettingValueArgument,
                    nameof(Settings.K.FreshValue),
                    "cli-value",
                ],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
        Assert.Equal("cli-value", Settings.GetValue(Settings.K.FreshValue));

        Assert.Equal(
            0,
            SharedPreUiCommandDispatcher.DisableSetting(
                ["unigetui", SharedPreUiCommandDispatcher.DisableSettingArgument, nameof(Settings.K.Test1)],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
        Assert.False(Settings.Get(Settings.K.Test1));
    }

    [Fact]
    public void EnableAndDisableSecureSettingForUser_MutateSecureSettings()
    {
        string user = "cli-user";
        string setting = "AllowCLIArguments";

        Assert.Equal(
            0,
            SharedPreUiCommandDispatcher.EnableSecureSettingForUser(
                ["unigetui", SecureSettings.Args.ENABLE_FOR_USER, user, setting],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
        Assert.True(
            File.Exists(
                Path.Combine(
                    _secureSettingsRoot,
                    user,
                    setting
                )
            )
        );

        Assert.Equal(
            0,
            SharedPreUiCommandDispatcher.DisableSecureSettingForUser(
                ["unigetui", SecureSettings.Args.DISABLE_FOR_USER, user, setting],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
        Assert.False(
            File.Exists(
                Path.Combine(
                    _secureSettingsRoot,
                    user,
                    setting
                )
            )
        );
    }

    [Fact]
    public void DeleteShortcuts_RemovesShortcutsUnderAKnownRootWithoutManglingTheirNames()
    {
        string root = Path.Combine(_testRoot, "Desktop");
        Directory.CreateDirectory(root);
        ShortcutFileRemover.TEST_ShortcutRootsOverride = [root];

        try
        {
            string shortcut = Path.Combine(root, "'LibreOffice' 26.8.lnk");
            File.WriteAllText(shortcut, "shortcut");

            int? result = SharedPreUiCommandDispatcher.TryHandle(
                ["unigetui", ShortcutFileRemover.CliArgument, shortcut],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            );

            Assert.Equal(SharedPreUiCommandDispatcher.WindowsCliExitCodes.Success, result);
            Assert.False(File.Exists(shortcut));
        }
        finally
        {
            ShortcutFileRemover.TEST_ShortcutRootsOverride = null;
        }
    }

    [Fact]
    public void DeleteShortcuts_RefusesPathsOutsideEveryKnownRoot()
    {
        string root = Path.Combine(_testRoot, "Desktop");
        Directory.CreateDirectory(root);
        ShortcutFileRemover.TEST_ShortcutRootsOverride = [root];

        try
        {
            string outside = Path.Combine(_testRoot, "Payload.lnk");
            File.WriteAllText(outside, "payload");

            int? result = SharedPreUiCommandDispatcher.TryHandle(
                ["unigetui", ShortcutFileRemover.CliArgument, outside],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            );

            Assert.Equal(SharedPreUiCommandDispatcher.WindowsCliExitCodes.Failed, result);
            Assert.True(File.Exists(outside));
        }
        finally
        {
            ShortcutFileRemover.TEST_ShortcutRootsOverride = null;
        }
    }

    [Fact]
    public void DeleteShortcuts_ReportsAnInvalidParameterWhenNoPathIsGiven()
    {
        Assert.Equal(
            SharedPreUiCommandDispatcher.WindowsCliExitCodes.InvalidParameter,
            SharedPreUiCommandDispatcher.TryHandle(
                ["unigetui", ShortcutFileRemover.CliArgument],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
    }

    [Fact]
    public void RegisterAutostart_WritesTheQuotedDaemonCommandForTheGivenExecutable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string testRoot = $@"Software\UniGetUI.Tests\{Guid.NewGuid():N}";
        string runSubKey = $@"{testRoot}\Run";
        try
        {
            Assert.Equal(
                SharedPreUiCommandDispatcher.WindowsCliExitCodes.Success,
                SharedPreUiCommandDispatcher.RegisterAutostart(
                    Microsoft.Win32.Registry.CurrentUser,
                    runSubKey,
                    $@"{testRoot}\State",
                    @"C:\Program Files\UniGetUI\UniGetUI.exe",
                    SharedPreUiCommandDispatcher.WindowsCliExitCodes
                )
            );

            using Microsoft.Win32.RegistryKey? runKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(runSubKey);
            Assert.NotNull(runKey);
            Assert.Equal(
                Microsoft.Win32.RegistryValueKind.String,
                runKey.GetValueKind(SharedPreUiCommandDispatcher.AutostartValueName)
            );
            Assert.Equal(
                "\"C:\\Program Files\\UniGetUI\\UniGetUI.exe\" --daemon",
                runKey.GetValue(SharedPreUiCommandDispatcher.AutostartValueName)
            );
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRoot, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void RegisterAutostart_OverwritesAStaleEntry()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string testRoot = $@"Software\UniGetUI.Tests\{Guid.NewGuid():N}";
        string runSubKey = $@"{testRoot}\Run";
        try
        {
            using (Microsoft.Win32.RegistryKey stale = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(runSubKey))
            {
                stale.SetValue(SharedPreUiCommandDispatcher.AutostartValueName, @"C:\Old\WingetUI.exe");
            }

            SharedPreUiCommandDispatcher.RegisterAutostart(
                Microsoft.Win32.Registry.CurrentUser,
                runSubKey,
                $@"{testRoot}\State",
                @"D:\Apps\UniGetUI\UniGetUI.exe",
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            );

            using Microsoft.Win32.RegistryKey? runKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(runSubKey);
            Assert.Equal(
                "\"D:\\Apps\\UniGetUI\\UniGetUI.exe\" --daemon",
                runKey?.GetValue(SharedPreUiCommandDispatcher.AutostartValueName)
            );
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRoot, throwOnMissingSubKey: false);
        }
    }

    [Theory]
    [InlineData(null, "failed")]
    [InlineData("registered", "failed")]
    [InlineData("removed", "removed")]
    public void RegisterAutostart_RecordsAFailedRegistrationWithoutForgettingARemoval(
        string? recordedState,
        string expectedState
    )
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string testRoot = $@"Software\UniGetUI.Tests\{Guid.NewGuid():N}";
        string stateSubKey = $@"{testRoot}\State";
        try
        {
            if (recordedState is not null)
            {
                using Microsoft.Win32.RegistryKey state = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(stateSubKey);
                state.SetValue(SharedPreUiCommandDispatcher.AutostartStateValueName, recordedState);
            }

            Assert.NotEqual(
                SharedPreUiCommandDispatcher.WindowsCliExitCodes.Success,
                SharedPreUiCommandDispatcher.RegisterAutostart(
                    Microsoft.Win32.Registry.CurrentUser,
                    $@"{testRoot}\{new string('x', 300)}",
                    stateSubKey,
                    @"C:\Program Files\UniGetUI\UniGetUI.exe",
                    SharedPreUiCommandDispatcher.WindowsCliExitCodes
                )
            );

            using Microsoft.Win32.RegistryKey? stateKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(stateSubKey);
            Assert.Equal(expectedState, stateKey?.GetValue(SharedPreUiCommandDispatcher.AutostartStateValueName));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRoot, throwOnMissingSubKey: false);
        }
    }

    [Theory]
    [InlineData(null, true, "registered")]
    [InlineData("reset", true, "registered")]
    [InlineData("failed", true, "registered")]
    [InlineData("registered", false, "removed")]
    [InlineData("removed", false, "removed")]
    public void RegisterAutostart_KeepsAnEntryTheUserRemoved(
        string? recordedState,
        bool expectRegistered,
        string expectedState
    )
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string testRoot = $@"Software\UniGetUI.Tests\{Guid.NewGuid():N}";
        string runSubKey = $@"{testRoot}\Run";
        string stateSubKey = $@"{testRoot}\State";
        try
        {
            if (recordedState is not null)
            {
                using Microsoft.Win32.RegistryKey state = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(stateSubKey);
                state.SetValue(SharedPreUiCommandDispatcher.AutostartStateValueName, recordedState);
            }

            Assert.Equal(
                SharedPreUiCommandDispatcher.WindowsCliExitCodes.Success,
                SharedPreUiCommandDispatcher.RegisterAutostart(
                    Microsoft.Win32.Registry.CurrentUser,
                    runSubKey,
                    stateSubKey,
                    @"C:\Program Files\UniGetUI\UniGetUI.exe",
                    SharedPreUiCommandDispatcher.WindowsCliExitCodes
                )
            );

            using Microsoft.Win32.RegistryKey? runKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(runSubKey);
            using Microsoft.Win32.RegistryKey? stateKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(stateSubKey);
            Assert.Equal(expectRegistered, runKey?.GetValue(SharedPreUiCommandDispatcher.AutostartValueName) is not null);
            Assert.Equal(expectedState, stateKey?.GetValue(SharedPreUiCommandDispatcher.AutostartStateValueName));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testRoot, throwOnMissingSubKey: false);
        }
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public void Help_IsLeftToTheCommandLineInterface(string flag)
    {
        Assert.Null(
            SharedPreUiCommandDispatcher.TryHandle(
                [flag],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
    }

    [Fact]
    public void Help_AfterACommandPathIsLeftToTheCommandLineInterface()
    {
        Assert.Null(
            SharedPreUiCommandDispatcher.TryHandle(
                ["package", "install", "--help"],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
    }

    [Theory]
    [InlineData(SharedPreUiCommandDispatcher.ExportSettingsArgument, "--help")]
    [InlineData(SharedPreUiCommandDispatcher.ExportSettingsArgument, "-h")]
    [InlineData(SharedPreUiCommandDispatcher.ImportSettingsArgument, "--help")]
    [InlineData(SharedPreUiCommandDispatcher.ImportSettingsArgument, "-h")]
    [InlineData(SharedPreUiCommandDispatcher.SetSettingValueArgument, "--help")]
    [InlineData(SharedPreUiCommandDispatcher.EnableSettingArgument, "-h")]
    public void Help_WinsOverASettingsCommandThatWouldConsumeItAsAValue(
        string settingsArgument,
        string helpFlag
    )
    {
        Assert.Null(
            SharedPreUiCommandDispatcher.TryHandle(
                [settingsArgument, helpFlag],
                SharedPreUiCommandDispatcher.WindowsCliExitCodes
            )
        );
    }

    [Fact]
    public void Help_DoesNotExportSettingsToAFileNamedAfterTheFlag()
    {
        string previous = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(_testRoot);
        try
        {
            Assert.Null(
                SharedPreUiCommandDispatcher.TryHandle(
                    [SharedPreUiCommandDispatcher.ExportSettingsArgument, "--help"],
                    SharedPreUiCommandDispatcher.WindowsCliExitCodes
                )
            );

            Assert.Empty(Directory.GetFiles(_testRoot, "*help*"));
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }
}
