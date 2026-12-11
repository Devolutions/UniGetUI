using Microsoft.Win32;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.SettingsEngine.SecureSettings;
using UniGetUI.Core.Tools;
using UniGetUI.Interface;

namespace UniGetUI.Shared;

internal readonly record struct SharedPreUiCommandExitCodes(
    int Success,
    int Failed,
    int InvalidParameter,
    int NoSuchFile,
    int UnknownSettingsKey
);

internal static class SharedPreUiCommandDispatcher
{
    internal static readonly SharedPreUiCommandExitCodes WindowsCliExitCodes = new(
        Success: 0,
        Failed: -1,
        InvalidParameter: -1073741811,
        NoSuchFile: -1073741809,
        UnknownSettingsKey: -2
    );

    internal static readonly SharedPreUiCommandExitCodes PortableCliExitCodes = new(
        Success: 0,
        Failed: 1,
        InvalidParameter: 2,
        NoSuchFile: 3,
        UnknownSettingsKey: 4
    );

    internal const string ImportSettingsArgument = "--import-settings";
    internal const string ExportSettingsArgument = "--export-settings";
    internal const string EnableSettingArgument = "--enable-setting";
    internal const string DisableSettingArgument = "--disable-setting";
    internal const string SetSettingValueArgument = "--set-setting-value";
    internal const string EnableSecureSettingArgument = "--enable-secure-setting";
    internal const string DisableSecureSettingArgument = "--disable-secure-setting";
    internal const string DeleteShortcutsArgument = ShortcutFileRemover.CliArgument;
    internal const string MigrateWingetUIToUniGetUIArgument = "--migrate-wingetui-to-unigetui";
    internal const string UninstallWingetUIArgument = "--uninstall-wingetui";
    internal const string UninstallUniGetUIArgument = "--uninstall-unigetui";
    internal const string RegisterAutostartArgument = "--register-autostart";
    internal const string AutostartRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string AutostartValueName = "WingetUI";
    internal const string AutostartStateSubKey = @"Software\Devolutions\UniGetUI";
    internal const string AutostartStateValueName = "AutostartState";
    internal const string AutostartRegisteredState = "registered";
    internal const string AutostartRemovedState = "removed";
    internal const string AutostartFailedState = "failed";

    private const string EnableSecureSettingForUserArgument = SecureSettings.Args.ENABLE_FOR_USER;
    private const string DisableSecureSettingForUserArgument = SecureSettings.Args.DISABLE_FOR_USER;

    internal const string ProtocolLaunchScheme = "unigetui:";

    public static string[] IgnoreArgumentsInjectedIntoProtocolLaunch(string[] args)
    {
        if (args.Length < 2)
        {
            return args;
        }

        if (!args[0].StartsWith(ProtocolLaunchScheme, StringComparison.OrdinalIgnoreCase))
        {
            return args;
        }

        Logger.Warn(
            $"A {ProtocolLaunchScheme} launch carried {args.Length - 1} extra argument(s). "
                + "They can only come from an injected quote in the URI, so they are ignored."
        );

        return [args[0]];
    }

    public static int? TryHandle(IReadOnlyList<string> args, SharedPreUiCommandExitCodes exitCodes)
    {
        if (IpcCliSyntax.IsHelpRequest(args))
        {
            return null;
        }

        if (args.Contains(ImportSettingsArgument))
        {
            return ImportSettings(args, exitCodes);
        }

        if (args.Contains(ExportSettingsArgument))
        {
            return ExportSettings(args, exitCodes);
        }

        if (args.Contains(EnableSettingArgument))
        {
            return EnableSetting(args, exitCodes);
        }

        if (args.Contains(DisableSettingArgument))
        {
            return DisableSetting(args, exitCodes);
        }

        if (args.Contains(SetSettingValueArgument))
        {
            return SetSettingValue(args, exitCodes);
        }

        if (args.Contains(EnableSecureSettingArgument))
        {
            return EnableSecureSetting(args, exitCodes);
        }

        if (args.Contains(DisableSecureSettingArgument))
        {
            return DisableSecureSetting(args, exitCodes);
        }

        if (args.Contains(EnableSecureSettingForUserArgument))
        {
            return EnableSecureSettingForUser(args, exitCodes);
        }

        if (args.Contains(DisableSecureSettingForUserArgument))
        {
            return DisableSecureSettingForUser(args, exitCodes);
        }

        if (args.Contains(DeleteShortcutsArgument))
        {
            return DeleteShortcuts(args, exitCodes);
        }

        if (args.Contains(MigrateWingetUIToUniGetUIArgument))
        {
            return MigrateWingetUIToUniGetUI();
        }

        if (args.Contains(RegisterAutostartArgument))
        {
            return RegisterAutostart(exitCodes);
        }

        if (args.Contains(UninstallWingetUIArgument) || args.Contains(UninstallUniGetUIArgument))
        {
            return exitCodes.Success;
        }

        return null;
    }

    public static int ImportSettings(IReadOnlyList<string> args, SharedPreUiCommandExitCodes exitCodes)
    {
        if (!TryGetValueAfterArgument(args, ImportSettingsArgument, 1, out string file))
        {
            return exitCodes.InvalidParameter;
        }

        if (!File.Exists(file))
        {
            return exitCodes.NoSuchFile;
        }

        try
        {
            Settings.ImportFromFile_JSON(file);
            return exitCodes.Success;
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    public static int ExportSettings(IReadOnlyList<string> args, SharedPreUiCommandExitCodes exitCodes)
    {
        if (!TryGetValueAfterArgument(args, ExportSettingsArgument, 1, out string file))
        {
            return exitCodes.InvalidParameter;
        }

        try
        {
            Settings.ExportToFile_JSON(file);
            return exitCodes.Success;
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    public static int EnableSetting(IReadOnlyList<string> args, SharedPreUiCommandExitCodes exitCodes)
    {
        if (!TryGetEnumArgument(args, EnableSettingArgument, out Settings.K validKey))
        {
            return GetEnumArgumentErrorCode(args, EnableSettingArgument, exitCodes);
        }

        try
        {
            Settings.Set(validKey, true);
            return exitCodes.Success;
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    public static int DisableSetting(IReadOnlyList<string> args, SharedPreUiCommandExitCodes exitCodes)
    {
        if (!TryGetEnumArgument(args, DisableSettingArgument, out Settings.K validKey))
        {
            return GetEnumArgumentErrorCode(args, DisableSettingArgument, exitCodes);
        }

        try
        {
            Settings.Set(validKey, false);
            return exitCodes.Success;
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    public static int SetSettingValue(IReadOnlyList<string> args, SharedPreUiCommandExitCodes exitCodes)
    {
        if (!TryGetValueAfterArgument(args, SetSettingValueArgument, 1, out string setting))
        {
            return exitCodes.InvalidParameter;
        }

        if (!TryGetValueAfterArgument(args, SetSettingValueArgument, 2, out string value))
        {
            return exitCodes.InvalidParameter;
        }

        if (!Enum.TryParse(setting, out Settings.K validKey))
        {
            return exitCodes.UnknownSettingsKey;
        }

        try
        {
            Settings.SetValue(validKey, value);
            return exitCodes.Success;
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    public static int EnableSecureSetting(IReadOnlyList<string> args, SharedPreUiCommandExitCodes exitCodes)
    {
        if (!TryGetEnumArgument(args, EnableSecureSettingArgument, out SecureSettings.K validKey))
        {
            return GetEnumArgumentErrorCode(args, EnableSecureSettingArgument, exitCodes);
        }

        try
        {
            bool success = SecureSettings.TrySet(validKey, true).GetAwaiter().GetResult();
            return success ? exitCodes.Success : exitCodes.Failed;
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    public static int DisableSecureSetting(IReadOnlyList<string> args, SharedPreUiCommandExitCodes exitCodes)
    {
        if (!TryGetEnumArgument(args, DisableSecureSettingArgument, out SecureSettings.K validKey))
        {
            return GetEnumArgumentErrorCode(args, DisableSecureSettingArgument, exitCodes);
        }

        try
        {
            bool success = SecureSettings.TrySet(validKey, false).GetAwaiter().GetResult();
            return success ? exitCodes.Success : exitCodes.Failed;
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    public static int EnableSecureSettingForUser(IReadOnlyList<string> args, SharedPreUiCommandExitCodes exitCodes)
    {
        if (!TryGetValueAfterArgument(args, EnableSecureSettingForUserArgument, 1, out string user))
        {
            return exitCodes.InvalidParameter;
        }

        if (!TryGetValueAfterArgument(args, EnableSecureSettingForUserArgument, 2, out string setting))
        {
            return exitCodes.InvalidParameter;
        }

        try
        {
            return SecureSettings.ApplyForUser(user, setting, true);
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    public static int DisableSecureSettingForUser(IReadOnlyList<string> args, SharedPreUiCommandExitCodes exitCodes)
    {
        if (!TryGetValueAfterArgument(args, DisableSecureSettingForUserArgument, 1, out string user))
        {
            return exitCodes.InvalidParameter;
        }

        if (!TryGetValueAfterArgument(args, DisableSecureSettingForUserArgument, 2, out string setting))
        {
            return exitCodes.InvalidParameter;
        }

        try
        {
            return SecureSettings.ApplyForUser(user, setting, false);
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    public static int DeleteShortcuts(
        IReadOnlyList<string> args,
        SharedPreUiCommandExitCodes exitCodes
    )
    {
        int basePos = FindArgumentIndex(args, DeleteShortcutsArgument);
        if (basePos < 0 || basePos + 1 >= args.Count)
        {
            return exitCodes.InvalidParameter;
        }

        string[] shortcutPaths = [.. args.Skip(basePos + 1)];

        try
        {
            return ShortcutFileRemover.DeleteAsElevatedInstance(shortcutPaths) is 0
                ? exitCodes.Success
                : exitCodes.Failed;
        }
        catch (Exception ex)
        {
            return ex.HResult;
        }
    }

    public static int RegisterAutostart(SharedPreUiCommandExitCodes exitCodes)
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { Length: > 0 } executablePath)
        {
            return exitCodes.Failed;
        }

        return RegisterAutostart(
            Registry.CurrentUser,
            AutostartRunSubKey,
            AutostartStateSubKey,
            executablePath,
            exitCodes
        );
    }

    internal static int RegisterAutostart(
        RegistryKey root,
        string runSubKey,
        string stateSubKey,
        string executablePath,
        SharedPreUiCommandExitCodes exitCodes
    )
    {
        if (!OperatingSystem.IsWindows())
        {
            return exitCodes.Failed;
        }

        try
        {
            using RegistryKey runKey = root.CreateSubKey(runSubKey);
            using RegistryKey stateKey = root.CreateSubKey(stateSubKey);
            if (
                runKey.GetValue(AutostartValueName) is null
                && stateKey.GetValue(AutostartStateValueName) is AutostartRegisteredState or AutostartRemovedState
            )
            {
                stateKey.SetValue(AutostartStateValueName, AutostartRemovedState, RegistryValueKind.String);
                return exitCodes.Success;
            }

            runKey.SetValue(AutostartValueName, $"\"{executablePath}\" --daemon", RegistryValueKind.String);
            stateKey.SetValue(AutostartStateValueName, AutostartRegisteredState, RegistryValueKind.String);
            return exitCodes.Success;
        }
        catch (Exception ex)
        {
            RecordFailedAutostart(root, stateSubKey);
            return ex.HResult;
        }
    }

    private static void RecordFailedAutostart(RegistryKey root, string stateSubKey)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            using RegistryKey stateKey = root.CreateSubKey(stateSubKey);
            if (stateKey.GetValue(AutostartStateValueName) is not AutostartRemovedState)
            {
                stateKey.SetValue(AutostartStateValueName, AutostartFailedState, RegistryValueKind.String);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not record the failed autostart registration: {ex.Message}");
        }
    }

    public static int MigrateWingetUIToUniGetUI()
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string commonDesktop = Environment.GetFolderPath(
            Environment.SpecialFolder.CommonDesktopDirectory
        );

        return MigrateWingetUIShortcuts(
            [
                (desktop, desktop),
                (
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs)
                ),
                (commonDesktop, commonDesktop),
                (
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
                ),
            ]
        );
    }

    internal static int MigrateWingetUIShortcuts(
        IReadOnlyList<(string Source, string Destination)> folders
    )
    {
        try
        {
            foreach ((string path, string destination) in folders)
            {
                foreach (
                    string oldWingetUIIcon in new[]
                    {
                        "WingetUI.lnk",
                        "WingetUI .lnk",
                        "UniGetUI (formerly WingetUI) .lnk",
                        "UniGetUI (formerly WingetUI).lnk",
                    }
                )
                {
                    try
                    {
                        string oldFile = Path.Join(path, oldWingetUIIcon);
                        string newFile = Path.Join(destination, "UniGetUI.lnk");
                        if (!File.Exists(oldFile))
                        {
                            continue;
                        }

                        if (File.Exists(newFile))
                        {
                            Logger.Info(
                                "Deleting shortcut "
                                    + oldFile
                                    + " since new shortcut already exists"
                            );
                            File.Delete(oldFile);
                        }
                        else
                        {
                            Logger.Info("Moving shortcut to " + newFile);
                            File.Move(oldFile, newFile);
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(
                            $"An error occurred while migrating the shortcut {Path.Join(path, oldWingetUIIcon)}"
                        );
                        Logger.Warn(ex);
                    }
                }
            }

            return 0;
        }
        catch (Exception ex)
        {
            Logger.Error(ex);
            return ex.HResult;
        }
    }

    private static bool TryGetValueAfterArgument(
        IReadOnlyList<string> args,
        string argument,
        int offset,
        out string value
    )
    {
        int basePos = FindArgumentIndex(args, argument);
        if (basePos < 0 || basePos + offset >= args.Count)
        {
            value = string.Empty;
            return false;
        }

        value = args[basePos + offset].Trim('"').Trim('\'');
        return true;
    }

    private static bool TryGetEnumArgument<TEnum>(
        IReadOnlyList<string> args,
        string argument,
        out TEnum value
    ) where TEnum : struct
    {
        if (!TryGetValueAfterArgument(args, argument, 1, out string rawValue))
        {
            value = default;
            return false;
        }

        return Enum.TryParse(rawValue, out value);
    }

    private static int GetEnumArgumentErrorCode(
        IReadOnlyList<string> args,
        string argument,
        SharedPreUiCommandExitCodes exitCodes
    )
    {
        return TryGetValueAfterArgument(args, argument, 1, out _) ? exitCodes.UnknownSettingsKey : exitCodes.InvalidParameter;
    }

    private static int FindArgumentIndex(IReadOnlyList<string> args, string argument)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], argument, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}
