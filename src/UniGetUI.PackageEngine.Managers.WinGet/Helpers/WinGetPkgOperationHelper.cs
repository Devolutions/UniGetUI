using System.Runtime.CompilerServices;
using Devolutions.Pinget.Core;
using Microsoft.Management.Deployment;
using Microsoft.Win32;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.PackageClasses;
using UniGetUI.PackageEngine.Structs;
using Architecture = UniGetUI.PackageEngine.Enums.Architecture;
using InstallOptions = UniGetUI.PackageEngine.Serializable.InstallOptions;

namespace UniGetUI.PackageEngine.Managers.WingetManager;

internal sealed class WinGetPkgOperationHelper : BasePkgOperationHelper
{
    public static string GetIdNamePiece(IPackage package)
    {
        if (!package.Id.EndsWith("…"))
            return $"--id {Selector(package.Id.TrimEnd('…'), "identifier")} --exact";

        if (!package.Name.EndsWith("…"))
            return $"--name {Selector(package.Name, "name")} --exact";

        return $"--id {Selector(package.Id.TrimEnd('…'), "identifier")}";
    }

    private static string GetSelectorPiece(IPackage package, OperationType operation)
    {
        if (operation is not OperationType.Install && GetSelectedLocalIdentifier(package) is { } localIdentifier)
            return $"--id {Selector(localIdentifier, "local identifier")} --exact";

        return GetIdNamePiece(package);
    }

    // The local identifier retry selects the installed entry, without scope or architecture.
    // Without --scope or --architecture, WinGet picks the installer itself, at either scope and
    // for any architecture the machine runs.
    public override LocalCommandShape? DescribeLocalCommand(
        IPackage package,
        InstallOptions options,
        OperationType operation)
    {
        string? localIdentifier = operation is not OperationType.Install ? GetSelectedLocalIdentifier(package) : null;
        bool drops = DropsArchAndScope(package, operation);
        bool noScope = GetEffectiveScope(package, options, operation) is null;
        // Only installs and updates pass an architecture.
        bool noArchitecture = operation is not OperationType.Uninstall
            && GetEffectiveArchitecture(package, options, operation: operation) is null;
        return localIdentifier is null && !drops && !noScope && !noArchitecture
            ? null
            : new LocalCommandShape
            {
                PackageId = localIdentifier,
                DropsArchitectureAndScope = drops,
                PassesNoScope = noScope,
                PassesNoArchitecture = noArchitecture,
                // Without --architecture, WinGet may also pick a neutral installer.
                ArchitecturesItMayPick = noArchitecture || drops ? WinGetPicks : null,
            };
    }

    private static readonly string[] WinGetPicks = [Architecture.x86, Architecture.x64, Architecture.arm64, "neutral"];

    private static string? GetSelectedLocalIdentifier(IPackage package) =>
        package.OverridenOptions.WinGet_UseLocalIdentifier ? GetFallbackIdentifier(package) : null;

    private static bool DropsArchAndScope(IPackage package, OperationType? operation = null) =>
        package.OverridenOptions.WinGet_DropArchAndScope
        || (package.RequiresReinstallToUpdate && operation is not OperationType.Uninstall)
        || (operation is not OperationType.Install && GetSelectedLocalIdentifier(package) is not null);

    // The route the running operation took, which differs from the setting when an operation
    // the Devolutions Agent will not take runs here instead.
    private static bool OperationIsBrokered(IPackage package) =>
        OperationRoute.ThroughAgent
        ?? (Settings.Get(Settings.K.UseAgentBroker) && !package.Source.IsVirtualManager);

    private static string? GetFallbackIdentifier(IPackage package)
    {
        string? localIdentifier = NativePackageHandler.GetLocalIdentifier(package);
        if (localIdentifier is null || localIdentifier == package.Id)
            return null;

        return CoreTools.IsOptionSafeIdentifier(localIdentifier, quotedByTheSink: true)
            ? localIdentifier
            : null;
    }

    private static string Selector(string value, string description)
    {
        if (!CoreTools.IsOptionSafeIdentifier(value, quotedByTheSink: true))
            throw new InvalidOperationException(
                $"Refusing to build a WinGet command line for the package {description} \"{value}\": it would be read as a command-line option."
            );

        return CoreTools.EscapeCommandLineArgument(value);
    }

    public WinGetPkgOperationHelper(WinGet manager)
        : base(manager) { }

    internal static string? GetEffectiveScope(
        IPackage package,
        InstallOptions options,
        OperationType? operation = null
    )
    {
        if (DropsArchAndScope(package, operation))
            return null;

        return (package.OverridenOptions.Scope ?? options.InstallationScope) switch
        {
            PackageScope.User => PackageScope.User,
            PackageScope.Machine => PackageScope.Machine,
            _ => null,
        };
    }

    internal static string? GetUpdateArchitectureOverride(IPackage package)
    {
        if (package.Name.Contains("64-bit") || package.Id.ToLower().Contains("x64"))
            return Architecture.x64;

        if (package.Name.Contains("32-bit") || package.Id.ToLower().Contains("x86"))
            return Architecture.x86;

        return null;
    }

    internal static string? GetEffectiveArchitecture(
        IPackage package,
        InstallOptions options,
        bool forUpdate = false,
        OperationType? operation = null
    )
    {
        if (DropsArchAndScope(package, operation))
            return null;

        string architecture =
            (forUpdate ? GetUpdateArchitectureOverride(package) : null) ?? options.Architecture;
        return architecture switch
        {
            Architecture.x86 => Architecture.x86,
            Architecture.x64 => Architecture.x64,
            Architecture.arm64 => Architecture.arm64,
            _ => null,
        };
    }

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation
    ) => _getOperationParameters(package, options, operation, standalone: false);

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        bool standalone
    )
    {
        // Pinget 0.4.x does not accept --accept-source-agreements, --disable-interactivity,
        // or --proxy on any verb; --accept-package-agreements, --force, --location, and
        // --interactive are accepted on install/uninstall but rejected on upgrade.
        bool usePinget =
            ((WinGet)Manager).SelectedCliToolKind == WinGetCliToolKind.BundledPinget;

        List<string> parameters =
        [
            operation switch
            {
                OperationType.Install => Manager.Properties.InstallVerb,
                OperationType.Update => Manager.Properties.UpdateVerb,
                OperationType.Uninstall => Manager.Properties.UninstallVerb,
                _ => throw new InvalidDataException("Invalid package operation"),
            },
        ];

        parameters.AddRange(GetSelectorPiece(package, operation).Split(" "));
        if (!package.Source.IsVirtualManager)
        {
            parameters.AddRange(["--source", package.Source.Name]);
        }
        if (!usePinget)
        {
            parameters.AddRange(["--accept-source-agreements", "--disable-interactivity"]);
        }

        // package.OverridenInstallationOptions.Scope is meaningless in WinGet packages. Default is unspecified, hence the _ => [].
        // WinGet_DropArchAndScope is set after an "update not applicable" failure to retry without the scope/architecture constraints.
        if (GetEffectiveScope(package, options, operation) is { } scope)
        {
            parameters.AddRange(["--scope", scope]);
        }

        if (
            operation is OperationType.Uninstall
            && package.VersionString != "Unknown"
            && package.OverridenOptions.WinGet_SpecifyVersion is not false
        )
        {
            parameters.AddRange(
                ["--version", CoreTools.EscapeCommandLineArgument(package.VersionString)]
            );
        }
        else if (operation is OperationType.Install && options.Version != "")
        {
            parameters.AddRange(
                ["--version", CoreTools.EscapeCommandLineArgument(options.Version)]
            );
        }
        else if (
            operation is OperationType.Update
            && options.SkipMajorUpdates
            && UpdateVersionPin.HasExplicitVersion(options)
        )
        {
            if (usePinget)
                throw new InvalidOperationException(
                    $"Refusing to update {package.Id} to {options.Version} with Pinget: its upgrade command cannot target a version, so it would install the latest one instead."
                );
            parameters.AddRange(
                ["--version", CoreTools.EscapeCommandLineArgument(options.Version)]
            );
        }

        if (usePinget && operation is OperationType.Update)
        {
            // pinget upgrade only supports --silent (no --interactive).
            parameters.Add("--silent");
        }
        else
        {
            parameters.Add(options.InteractiveInstallation ? "--interactive" : "--silent");
        }

        PortableArpEntry? portableEntry = operation is OperationType.Uninstall
            ? null
            : ReadPortableArpEntry(package);

        if (operation is OperationType.Update)
        {
            ApplyOperationOverrides(package, options, operation);
            parameters.Add("--include-unknown");

            if (!usePinget)
            {
                var effectiveLocation = GetEffectiveUpdateLocation(package, options, portableEntry);
                if (effectiveLocation is not null)
                {
                    parameters.AddRange(["--location", CoreTools.EscapeCommandLineArgument(effectiveLocation)]);
                }
            }
        }
        else if (operation is OperationType.Install)
        {
            if (options.CustomInstallLocation != "")
                parameters.AddRange(["--location", CoreTools.EscapeCommandLineArgument(options.CustomInstallLocation)]);
        }

        if (operation is not OperationType.Uninstall)
        {
            // pinget upgrade does not accept --accept-package-agreements or --force.
            if (!(usePinget && operation is OperationType.Update))
            {
                parameters.AddRange(["--accept-package-agreements", "--force"]);
            }

            if (options.SkipHashCheck)
                parameters.Add("--ignore-security-hash");

            if (GetEffectiveArchitecture(package, options, operation: operation) is { } architecture)
            {
                parameters.AddRange(["--architecture", architecture]);
            }

            // A probe's command never runs: what an attempt that does run trusts is its own.
            if (!standalone && !OperationRoute.Probing)
                NotePendingInstallerTrust(package, options, operation);
        }

        ApplyInstallerElevationRequirements(package, options, operation);
        if (!standalone)
            ApplyPortableLinkElevation(package, operation, portableEntry);

        if (!usePinget)
        {
            parameters.Add(WinGet.GetProxyArgument());
        }

        parameters.AddRange(
            operation switch
            {
                OperationType.Update => options.CustomParameters_Update,
                OperationType.Uninstall => options.CustomParameters_Uninstall,
                _ => options.CustomParameters_Install,
            }
        );
        return parameters;
    }

    /// <summary>
    /// Consults the WinGet native installer metadata to detect packages that require (or
    /// prohibit) elevation, and updates <c>package.OverridenOptions.RunAsAdministrator</c>
    /// accordingly. Used by both the local execution path (via
    /// <see cref="_getOperationParameters"/>) and the agent-broker path, so that the
    /// requested elevation matches regardless of where the operation runs.
    /// </summary>
    public override void ApplyOperationOverrides(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        if (
            operation is OperationType.Update
            && GetUpdateArchitectureOverride(package) is { } updateArchitecture
        )
        {
            options.Architecture = updateArchitecture;
        }
    }

    internal readonly record struct CustomInstallSelectors(
        IReadOnlyList<string> Unsupported,
        string? Version,
        string? Scope,
        string? Architecture
    );

    internal static IReadOnlyList<string> SplitWindowsArguments(string commandLine)
    {
        List<string> arguments = [];
        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        bool hasArgument = false;
        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (c == '\\')
            {
                int backslashes = 0;
                while (i < commandLine.Length && commandLine[i] == '\\')
                {
                    backslashes++;
                    i++;
                }

                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', backslashes / 2);
                    if (backslashes % 2 == 1)
                        current.Append('"');
                    else
                        inQuotes = !inQuotes;
                }
                else
                {
                    current.Append('\\', backslashes);
                    i--;
                }

                hasArgument = true;
            }
            else if (c == '"')
            {
                if (inQuotes && i + 1 < commandLine.Length && commandLine[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }

                hasArgument = true;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasArgument)
                    arguments.Add(current.ToString());
                current.Clear();
                hasArgument = false;
            }
            else
            {
                current.Append(c);
                hasArgument = true;
            }
        }

        if (hasArgument)
            arguments.Add(current.ToString());
        return arguments;
    }

    internal static CustomInstallSelectors ReadCustomInstallSelectors(IReadOnlyList<string> customArguments)
    {
        IReadOnlyList<string> arguments = SplitWindowsArguments(string.Join(' ', customArguments));
        List<string> unsupported = [];
        string? version = null;
        string? scope = null;
        string? architecture = null;
        for (int i = 0; i < arguments.Count; i++)
        {
            string argument = arguments[i].Trim();
            if (!argument.StartsWith('-'))
                continue;

            int separator = argument.IndexOf('=');
            string name = (separator > 0 ? argument[..separator] : argument).ToLowerInvariant();
            string? value = separator > 0 ? argument[(separator + 1)..] : null;
            switch (name)
            {
                case "--version" or "-v":
                    version = value ?? (i + 1 < arguments.Count ? arguments[++i] : "");
                    break;
                case "--scope":
                    scope = value ?? (i + 1 < arguments.Count ? arguments[++i] : "");
                    break;
                case "--architecture" or "-a":
                    architecture = value ?? (i + 1 < arguments.Count ? arguments[++i] : "");
                    break;
                case "--id" or "--name" or "--moniker" or "--query" or "-q" or "--source" or "-s" or "--manifest" or "-m"
                    or "--installer-type" or "--locale":
                    unsupported.Add(name);
                    break;
            }
        }

        return new CustomInstallSelectors(unsupported, version, scope, architecture);
    }

    internal readonly record struct ReinstallTarget(
        IReadOnlyList<string> Conflicts,
        string Version,
        string? Scope,
        string? Architecture
    );

    internal static ReinstallTarget ResolveReinstallTarget(
        InstallOptions options,
        string? scope,
        string? architecture
    )
    {
        var custom = ReadCustomInstallSelectors(options.CustomParameters_Install);
        List<string> conflicts = [.. custom.Unsupported];
        if (custom.Version is not null && (options.Version.Length > 0 || string.IsNullOrWhiteSpace(custom.Version)))
            conflicts.Add("--version");
        string? customScope = custom.Scope?.ToLowerInvariant();
        string? customArchitecture = custom.Architecture?.ToLowerInvariant();
        if (customScope is not null && (scope is not null || customScope is not (PackageScope.Machine or PackageScope.User)))
            conflicts.Add("--scope");
        if (customArchitecture is not null && (architecture is not null || NativePackageHandler.ToProcessorArchitecture(customArchitecture) is null))
            conflicts.Add("--architecture");

        return new ReinstallTarget(
            conflicts,
            custom.Version ?? options.Version,
            customScope ?? scope,
            customArchitecture ?? architecture
        );
    }

    public override string? GetReinstallRefusal(IPackage package, InstallOptions options)
    {
        if (!NativePackageHandler.CanCheckInstallTargets)
            return null;

        var target = ResolveReinstallTarget(
            options,
            GetEffectiveScope(package, options, OperationType.Install),
            GetEffectiveArchitecture(package, options, operation: OperationType.Install)
        );
        if (target.Conflicts.Count > 0)
            return CoreTools.Translate(
                "{0} was not uninstalled: its custom install parameters ({1}) change which package or installer would be installed again, which UniGetUI cannot check beforehand. Remove them, or uninstall and install it separately.",
                package.Name,
                string.Join(", ", target.Conflicts)
            );

        string version = target.Version;
        bool? installable = NativePackageHandler.CanInstallExactVersion(
            package,
            version,
            target.Scope,
            target.Architecture
        );
        if (installable is not false)
            return null;

        return version.Length > 0
            ? CoreTools.Translate(
                "{0} was not uninstalled: version {1} of {2} could not be found on {3}, so it could not have been installed again afterwards. Reload the package list.",
                package.Name,
                version,
                package.Id,
                package.Source.Name
            )
            : CoreTools.Translate(
                "{0} was not uninstalled: {1} could not be found on {2}, so it could not have been installed again afterwards. Reload the package list.",
                package.Name,
                package.Id,
                package.Source.Name
            );
    }

    public override void ApplyElevationRequirements(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        ApplyInstallerElevationRequirements(package, options, operation);
        ApplyPortableLinkElevation(
            package,
            operation,
            operation is OperationType.Uninstall || OperationIsBrokered(package)
                ? null
                : ReadPortableArpEntry(package)
        );
    }

    internal static void ApplyPortableLinkElevation(
        IPackage package,
        OperationType operation,
        PortableArpEntry? portableEntry
    )
    {
        if (
            operation is OperationType.Uninstall
            || package.OverridenOptions.RunAsAdministrator is not null
            || OperationIsBrokered(package)
        )
            return;

        try
        {
            // With delegation on, a run here instead of through the Agent needs elevation for the
            // links whether or not this account can approve it: one that cannot then keeps the
            // Agent's verdict, rather than running unelevated and losing the command aliases.
            Func<bool> canElevate =
                OperationRoute.ThroughAgent is false
                && Settings.Get(Settings.K.UseAgentBroker)
                && !package.Source.IsVirtualManager
                    ? () => true
                    : CanElevateAsCurrentAccount;
            if (
                !PortableUpdateNeedsElevation(
                    portableEntry,
                    FindPortableLinksDirectory,
                    CanCreateSymlinksIn,
                    canElevate
                )
            )
                return;

            if (ElevatedPerUserPortablesRefused && !portableEntry!.MachineScope)
            {
                Logger.Info(
                    $"WinGet portable package {package.Id} has command aliases in the WinGet Links folder, but "
                        + "WinGet refuses to change per-user portable packages with administrator rights; "
                        + "not forcing them"
                );
                return;
            }

            Logger.Info(
                $"WinGet portable package {package.Id} has command aliases in the WinGet Links folder, which "
                    + "this process cannot recreate without elevation; forcing administrator rights so the "
                    + "aliases are kept"
            );
            package.OverridenOptions.RunAsAdministrator = true;
            if (!OperationRoute.Probing)
                _portableLinkElevations.AddOrUpdate(package, portableEntry!);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not check the command aliases of portable package {package.Id}: {ex.Message}");
        }
    }

    private static void ApplyInstallerElevationRequirements(
        IPackage package,
        InstallOptions options,
        OperationType operation
    )
    {
        try
        {
            var installOptions = NativePackageHandler.GetInstallationOptions(
                package,
                options,
                operation
            );
            ElevationRequirement? requirement = installOptions?.ElevationRequirement;
            if (requirement is ElevationRequirement.ElevationProhibited)
            {
                if (CoreTools.IsAdministrator())
                    throw new OperationPreconditionException(
                        CoreTools.Translate(
                            "This package cannot be installed from an elevated context."
                        )
                            + " "
                            + CoreTools.Translate(
                                "Please run UniGetUI as a regular user and try again."
                            )
                    );

                if (options.RunAsAdministrator)
                    throw new OperationPreconditionException(
                        CoreTools.Translate(
                            "This package cannot be installed from an elevated context."
                        )
                            + " "
                            + CoreTools.Translate(
                                "Please check the installation options for this package and try again"
                            )
                    );

                package.OverridenOptions.RunAsAdministrator = false;
            }
            else if (
                PreElevatesInstaller(
                    requirement,
                    installOptions?.Scope,
                    GetPreElevationTargetScope(
                        GetEffectiveScope(package, options, operation),
                        operation,
                        () => NativePackageHandler.GetInstalledScope(package)
                    )
                )
            )
            {
                Logger.Info(
                    requirement is ElevationRequirement.ElevationRequired or ElevationRequirement.ElevatesSelf
                        ? $"WinGet package {package.Id} requires elevation, forcing administrator rights..."
                        : $"WinGet package {package.Id} is installed on a system-wide scope, forcing administrator rights..."
                );
                package.OverridenOptions.RunAsAdministrator = true;
            }
        }
        catch (Exception ex)
        {
            if (ex is OperationPreconditionException)
                throw;

            Logger.Error("Recovered from fatal WinGet exception:");
            Logger.Error(ex);
        }
    }

    internal static bool PreElevatesInstaller(
        ElevationRequirement? requirement,
        PackageInstallerScope? installerScope,
        string? targetScope
    ) =>
        requirement is ElevationRequirement.ElevationRequired
        || (
            requirement is not ElevationRequirement.ElevationProhibited
            && targetScope is not PackageScope.User
            && (
                requirement is ElevationRequirement.ElevatesSelf
                || installerScope is PackageInstallerScope.System /* or PackageInstallerScope.Unknown*/
            )
        );

    internal static string? GetPreElevationTargetScope(
        string? effectiveScope,
        OperationType operation,
        Func<string?> installedScope
    )
    {
        if (effectiveScope is not null || operation is OperationType.Install)
            return effectiveScope;

        return installedScope()?.Trim().ToLowerInvariant() switch
        {
            "user" => PackageScope.User,
            "system" or "machine" => PackageScope.Machine,
            _ => null,
        };
    }

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode
    ) => GetWinGetOperationResult(package, operation, processOutput, returnCode, null);

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options
    ) => GetWinGetOperationResult(package, operation, processOutput, returnCode, options);

    private OperationVeredict GetWinGetOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? operationOptions
    )
    {
        OperationVeredict veredict = GetWinGetOperationVeredict(
            package,
            operation,
            processOutput,
            returnCode,
            operationOptions
        );
        if (veredict is not OperationVeredict.AutoRetry || package.OverridenOptions.RunAsAdministrator is not true)
            _portableLinkElevations.Remove(package);
        return veredict;
    }

    private OperationVeredict GetWinGetOperationVeredict(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? operationOptions
    )
    {
        // See https://github.com/microsoft/winget-cli/blob/master/doc/windows/package-manager/winget/returnCodes.md for reference
        uint uintCode = (uint)returnCode;
        _pendingInstallerTrust.TryGetValue(package, out PendingInstallerTrust? pendingTrust);
        _pendingInstallerTrust.Remove(package);
        _unconfirmedUpgradeLookups.Remove(package);
        _portableLinkElevations.TryGetValue(package, out PortableArpEntry? linkElevatedEntry);

        if (
            ReportedElevatedPerUserOperation(returnCode)
            && linkElevatedEntry is { MachineScope: false }
            && package.OverridenOptions.RunAsAdministrator is true
        )
        {
            ElevatedPerUserPortablesRefused = true;
            if (
                !ProcessIsElevated()
                && !(operationOptions ?? InstallOptionsFactory.LoadApplicable(package)).RunAsAdministrator
            )
            {
                Logger.Warn(
                    $"WinGet refuses to change the per-user portable package {package.Id} with administrator rights; "
                        + "retrying without them, so its command aliases may be replaced by a PATH entry"
                );
                package.OverridenOptions.RunAsAdministrator = false;
                return OperationVeredict.AutoRetry;
            }
        }

        if (uintCode is 0x8A150109 or 0x8A15010B)
        {
            if (operation is OperationType.Update or OperationType.Install)
            {
                // Pending-restart sticks after reboot; don't count it as a phantom no-op (#5042).
                MarkUpgradeAsDone(package, countTowardStuckLoop: false, pendingTrust?.Version);
                if (uintCode is 0x8A150109 && pendingTrust is not null)
                    QueueTrustedInstallerHostsRecord(package, pendingTrust);
            }
            return OperationVeredict.RestartRequired;
        }

        if (uintCode is 0x8A150077 or 0x8A15010C or 0x8A150005)
        { // At some point, the user clicked cancel or Ctrl+C
            return OperationVeredict.Canceled;
        }

        if (ReportedWindowsInstallerBusy(processOutput, returnCode))
        {
            return OperationVeredict.AutoRetry;
        }

        if (
            operation is OperationType.Uninstall
            && uintCode is 0x8A150017
            && package.OverridenOptions.WinGet_SpecifyVersion is not false
        )
        { // No manifest found matching criteria
            package.OverridenOptions.WinGet_SpecifyVersion = false;
            return OperationVeredict.AutoRetry;
        }

        if (ReportedInstallerHashMismatch(returnCode))
        {
            return OperationVeredict.Failure;
        }

        if (ReportedUpdateNotSupported(returnCode))
        {
            if (operation is OperationType.Update)
            {
                Logger.Warn(
                    $"WinGet refuses to update {package.Id}: its manifest says it must be updated another way; "
                    + $"hiding the update to {package.NewVersionString} until a newer version is available"
                );
                SuppressPhantomUpgrade(package);
            }
            return OperationVeredict.Failure;
        }

        if (ReportedUpdateNotApplicable(processOutput, returnCode))
        { // The update is not applicable to the platform
            // The scope/architecture we forced may exclude the only installer the package ships
            // (e.g. forcing --architecture x64 on a package that only has an x86 installer). Retry
            // once letting the package manager pick freely, matching what the CLI does by default.
            if (operation is OperationType.Update && !package.OverridenOptions.WinGet_DropArchAndScope)
            {
                var options = InstallOptionsFactory.LoadApplicable(package);
                if (
                    GetEffectiveScope(package, options) is not null
                    || GetEffectiveArchitecture(package, options, forUpdate: true) is not null
                )
                {
                    Logger.Warn(
                        $"Update for {package.Id} reported as not applicable; retrying without the scope/architecture constraints"
                    );
                    package.OverridenOptions.WinGet_DropArchAndScope = true;
                    return OperationVeredict.AutoRetry;
                }
            }

            if (operation is OperationType.Update && !ReportedDifferentInstallTechnology(processOutput))
            {
                if (!ReportedNoUpgradeCandidate(processOutput, returnCode))
                    SuppressPhantomUpgrade(package);
                else if (RecheckUpgrade(package) is UpgradeRecheck.NotOffered)
                    SuppressPhantomUpgrade(package);
                else
                    _unconfirmedUpgradeLookups.AddOrUpdate(package, new object());
            }

            Logger.Warn(
                $"Update for {package.Id} is not applicable to this system, even without scope/architecture constraints"
            );
            return OperationVeredict.Failure;
        }

        if (uintCode is 0x8A15010D or 0x8A15004F or 0x8A15010E)
        { // Application is already installed
            if (operation is OperationType.Update or OperationType.Install)
                // Only updates feed the stuck-update counter; installs must not (#5158).
                MarkUpgradeAsDone(package, countTowardStuckLoop: operation is OperationType.Update, pendingTrust?.Version);
            return OperationVeredict.Success;
        }

        if (returnCode is 0)
        { // Operation succeeded
            if (operation is OperationType.Update or OperationType.Install)
            {
                // Only updates feed the stuck-update counter; installs must not (#5158).
                MarkUpgradeAsDone(package, countTowardStuckLoop: operation is OperationType.Update, pendingTrust?.Version);
                if (pendingTrust is not null)
                    QueueTrustedInstallerHostsRecord(package, pendingTrust);
            }
            return OperationVeredict.Success;
        }

        if (
            uintCode is 0x8A150056
            && package.OverridenOptions.RunAsAdministrator is not false
            && !CoreTools.IsAdministrator()
        )
        { // Installer can't run elevated, but this condition hasn't been forced on UniGetUI
            package.OverridenOptions.RunAsAdministrator = false;
            return OperationVeredict.AutoRetry;
        }

        if (
            (uintCode is 0x8A150019 or 0x80073D28)
            && package.OverridenOptions.RunAsAdministrator is not true
        )
        { // Installer needs to run elevated, handle autoelevation
            // Code 0x80073D28 was added after https://github.com/Devolutions/UniGetUI/issues/3093
            package.OverridenOptions.RunAsAdministrator = true;
            return OperationVeredict.AutoRetry;
        }

        if (
            operation is OperationType.Uninstall
            && (uintCode is 0x8A150030)
            && package.OverridenOptions.RunAsAdministrator is not true
        )
        { // Sometimes, when uninstalling, error code 0x8A150030 can be caused by missing permissions.
            package.OverridenOptions.RunAsAdministrator = true;
            return OperationVeredict.AutoRetry;
        }

        if (
            uintCode is 0x8A150014
            && operation is OperationType.Update or OperationType.Uninstall
            && package.OverridenOptions.WinGet_UseLocalIdentifier
        )
        {
            Logger.Warn(
                $"WinGet found no installed package matching the local identifier of {package.Id} either; "
                + "the next attempt will select the package by its catalog identifier again"
            );
            package.OverridenOptions.WinGet_UseLocalIdentifier = false;
            return OperationVeredict.Failure;
        }

        if (
            uintCode is 0x8A150014
            && operation is OperationType.Update or OperationType.Uninstall
            && !package.OverridenOptions.WinGet_UseLocalIdentifier
            && !OperationIsBrokered(package)
            && GetFallbackIdentifier(package) is { } localIdentifier
        )
        {
            Logger.Warn(
                $"WinGet found no installed package matching {package.Id}; retrying the {operation} "
                + $"against the local identifier {localIdentifier} (issue #5413)"
            );
            package.OverridenOptions.WinGet_UseLocalIdentifier = true;
            return OperationVeredict.AutoRetry;
        }

        return OperationVeredict.Failure;
    }

    // Default number of "successful" upgrades to the same version (without the installed version
    // advancing) after which the update is suppressed; overridable via WinGetStuckUpgradeThreshold (#5158).
    private const int DefaultStuckUpgradeThreshold = 3;
    private const char AttemptSeparator = '\n';

    private static int StuckUpgradeThreshold =>
        int.TryParse(Settings.GetValue(Settings.K.WinGetStuckUpgradeThreshold), out int v) && v > 0
            ? v
            : DefaultStuckUpgradeThreshold;

    private static void MarkUpgradeAsDone(
        IPackage package,
        bool countTowardStuckLoop = true,
        string? installedVersion = null
    )
    {
        var options = InstallOptionsFactory.LoadApplicable(package);
        string version;
        if (installedVersion is { Length: > 0 })
            version = installedVersion;
        else if (package.IsUpgradable)
            version = package.NewVersionString;
        else if (options.Version != "")
            version = options.Version;
        else
            version = package.VersionString;
        Settings.SetDictionaryItem<string, string>(
            Settings.K.WinGetAlreadyUpgradedPackages,
            package.Id,
            version
        );
        if (countTowardStuckLoop)
            RecordUpgradeAttempt(package.Id, version);
    }

    internal sealed record PendingInstallerTrust(string Version, string? Scope, string? Architecture);

    private void NotePendingInstallerTrust(IPackage package, InstallOptions options, OperationType operation) =>
        _pendingInstallerTrust.AddOrUpdate(
            package,
            new PendingInstallerTrust(
                GetRequestedVersion(package, options, operation),
                GetEffectiveScope(package, options, operation),
                GetEffectiveArchitecture(package, options, operation: operation)
            )
        );

    // An attempt the Agent runs builds no command here: its installer trust is kept as one run
    // here would keep it, for the result to record.
    public override void PrepareAgentAttempt(IPackage package, InstallOptions options, OperationType operation)
    {
        if (operation is not OperationType.Uninstall)
            NotePendingInstallerTrust(package, options, operation);
    }

    private static readonly ConditionalWeakTable<IPackage, PendingInstallerTrust> _pendingInstallerTrust = new();

    private static readonly Lock _trustedInstallerHostsLock = new();

    internal static Action<IPackage, PendingInstallerTrust> QueueTrustedInstallerHostsRecord { get; set; } =
        QueueTrustedInstallerHostsRecordInBackground;

    private static string GetRequestedVersion(IPackage package, InstallOptions options, OperationType operation)
    {
        if (operation is OperationType.Install && options.Version != "")
            return options.Version;
        if (operation is OperationType.Update && options.SkipMajorUpdates && UpdateVersionPin.HasExplicitVersion(options))
            return options.Version;
        return package.IsUpgradable ? package.NewVersionString : package.VersionString;
    }

    private static void QueueTrustedInstallerHostsRecordInBackground(IPackage package, PendingInstallerTrust trust)
    {
        if (!package.Manager.IsReady())
            return;

        _ = Task.Run(() => RecordTrustedInstallerHosts(package, trust, showPackage: null));
    }

    private static string TrustedInstallerHostsKey(IPackage package) =>
        package.Id.ToLowerInvariant();

    internal static void RecordTrustedInstallerHosts(
        IPackage package,
        PendingInstallerTrust trust,
        Func<PackageQuery, ShowResult>? showPackage
    )
    {
        if (IsUnknownVersion(trust.Version) || Settings.Get(Settings.K.DisableInstallerHostChangeWarning))
            return;

        try
        {
            var hosts = PingetPackageDetailsProvider.TryGetInstallerHostsForVersion(
                package,
                trust.Version,
                showPackage,
                selectedInstallerOnly: true,
                trust.Scope,
                trust.Architecture
            );
            if (hosts is null)
                return;
            lock (_trustedInstallerHostsLock)
            {
                Settings.SetDictionaryItem<string, string>(
                    Settings.K.WinGetTrustedInstallerHosts,
                    TrustedInstallerHostsKey(package),
                    string.Join(' ', hosts)
                );
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not record the installer hosts of {package.Id} {trust.Version}: {ex.Message}");
        }
    }

    public static bool InstallerHostsAreTrusted(IPackage package, IReadOnlySet<string> hosts)
    {
        string? trusted;
        lock (_trustedInstallerHostsLock)
        {
            trusted = Settings.GetDictionaryItem<string, string>(
                Settings.K.WinGetTrustedInstallerHosts,
                TrustedInstallerHostsKey(package)
            );
        }
        return !string.IsNullOrEmpty(trusted)
            && trusted.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(hosts.Contains);
    }

    // Stored as "count\nversion"; count resets when the target version changes.
    private static void RecordUpgradeAttempt(string id, string version)
    {
        int count = 1;
        var existing = Settings.GetDictionaryItem<string, string>(Settings.K.WinGetUpgradeAttempts, id);
        if (existing is not null)
        {
            int sep = existing.IndexOf(AttemptSeparator);
            if (sep > 0
                && existing[(sep + 1)..] == version
                && int.TryParse(existing[..sep], out int previous))
            {
                count = previous + 1;
            }
        }
        Settings.SetDictionaryItem<string, string>(
            Settings.K.WinGetUpgradeAttempts,
            id,
            $"{count}{AttemptSeparator}{version}"
        );
    }

    internal static bool ReportedInstallerHashMismatch(int returnCode) =>
        (uint)returnCode is 0x8A150011;

    private static readonly string[] DifferentInstallTechnologyMessages =
    [
        "install technology is different",
        "Die Installationstechnologie der angegebenen neueren Version unterscheidet sich von der aktuell installierten Version",
        "La tecnología de instalación de la versión más reciente especificada es diferente de la versión actual instalada",
        "La technologie d’installation de la version la plus récente spécifiée est différente de la version actuelle installée",
        "La tecnologia di installazione della versione più recente specificata è diversa dalla versione corrente installata",
        "指定された新しいバージョンのインストール テクノロジが、現在インストールされているバージョンと異なります",
        "지정된 최신 버전의 설치 기술이 현재 설치된 버전과 다릅니다",
        "A tecnologia de instalação da versão mais recente especificada é diferente da versão atual instalada",
        "Указанная технология установки более новой версии отличается от текущей установленной версии",
        "指定的较新版本的安装技术与当前安装的版本不同",
        "指定之較新版本的安裝技術與目前安裝的版本不同",
    ];

    internal static bool ReportedDifferentInstallTechnology(IEnumerable<string> processOutput) =>
        processOutput.Any(line =>
            DifferentInstallTechnologyMessages.Any(message =>
                line.Contains(message, StringComparison.OrdinalIgnoreCase)
            )
        );

    internal static bool ReportedUpdateNotSupported(int returnCode) =>
        (uint)returnCode is 0x8A150114;

    public override bool UpdateWasRefusedByPublisher(IReadOnlyList<string> processOutput, int returnCode) =>
        ReportedUpdateNotSupported(returnCode);

    public override string? GetFailureExplanation(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode,
        InstallOptions? options = null
    )
    {
        if (ReportedElevatedPerUserOperation(returnCode))
        {
            var placeholders = new Dictionary<string, object?> { { "package", package.Name } };
            if (ProcessIsElevated())
                return CoreTools.Translate(
                    "WinGet refuses to change {package} from an elevated process because it is a per-user package. Run UniGetUI as a regular user, then try again",
                    placeholders
                );

            return options?.RunAsAdministrator is true
                ? CoreTools.Translate(
                    "WinGet refuses to change {package} with administrator rights because it is a per-user package. Turn off \"Run as admin\" in its installation options, then try again",
                    placeholders
                )
                : CoreTools.Translate(
                    "WinGet refuses to change {package} with administrator rights because it is a per-user package",
                    placeholders
                );
        }

        if (ReportedWindowsInstallerBusy(processOutput, returnCode))
            return CoreTools.Translate(
                "Another installation was still in progress, so {package} could not be changed. Wait for it to finish, then try again",
                new Dictionary<string, object?> { { "package", package.Name } }
            );

        if (ReportedUninstallerNotFound(returnCode))
        {
            if (operation is OperationType.Update)
                return CoreTools.Translate(
                    "{package} could not be updated because WinGet had to uninstall the installed version first, and its uninstaller could not be found. That version may already have been removed, leaving an outdated entry in Apps & Features",
                    new Dictionary<string, object?> { { "package", package.Name } }
                );
            if (operation is OperationType.Uninstall)
                return CoreTools.Translate(
                    "{package} could not be uninstalled because its uninstaller could not be found. It may already have been removed, leaving an outdated entry in Apps & Features",
                    new Dictionary<string, object?> { { "package", package.Name } }
                );
        }

        return operation is OperationType.Update && ReportedUpdateNotSupported(returnCode)
            ? CoreTools.Translate(
                "WinGet cannot update {package}. Its publisher requires updating it another way, for example from within the app itself",
                new Dictionary<string, object?> { { "package", package.Name } }
            )
            : null;
    }

    internal static bool ReportedUninstallerNotFound(int returnCode) =>
        (uint)returnCode is 0x800401F5;

    internal static bool ReportedApplicationCurrentlyRunning(int returnCode) =>
        (uint)returnCode is 0x8A150101 or 0x8A150103 or 0x8A150111;

    private const int ErrorInstallAlreadyRunning = 1618;

    internal static bool ReportedWindowsInstallerBusy(IReadOnlyList<string> processOutput, int returnCode) =>
        (uint)returnCode is 0x8A150102
        || returnCode is ErrorInstallAlreadyRunning
        || ((uint)returnCode is 0x8A150030 && processOutput.Any(EndsWithInstallerExitCode1618));

    private static bool EndsWithInstallerExitCode1618(string line)
    {
        ReadOnlySpan<char> trimmed = line.AsSpan().TrimEnd();
        if (!trimmed.EndsWith("1618", StringComparison.Ordinal))
            return false;
        ReadOnlySpan<char> before = trimmed[..^4].TrimEnd();
        return before.Length > 0 && before[^1] is ':' or '：';
    }

    internal static bool ReportedElevatedPerUserOperation(int returnCode) =>
        (uint)returnCode is 0x8A15007D;

    internal static Func<bool> ProcessIsElevated { get; set; } = CoreTools.IsAdministrator;

    internal bool ReportedUpdateNotApplicable(
        IReadOnlyList<string> processOutput,
        int returnCode
    )
    {
        if ((uint)returnCode is 0x8A15002B)
            return true;

        return ((WinGet)Manager).SelectedCliToolKind is WinGetCliToolKind.BundledPinget
            && processOutput.Any(line =>
                line.Contains("No applicable installer found", StringComparison.OrdinalIgnoreCase)
                || line.Contains("No applicable upgrade found", StringComparison.OrdinalIgnoreCase)
            );
    }

    internal static bool ReportedNoUpgradeCandidate(IReadOnlyList<string> processOutput, int returnCode) =>
        (uint)returnCode is not 0x8A15002B
        && processOutput.Any(line =>
            line.Contains("No applicable upgrade found", StringComparison.OrdinalIgnoreCase)
        );

    internal enum UpgradeRecheck
    {
        StillOffered,
        SourceUnreadable,
        NotOffered,
    }

    internal static Func<ListQuery, ListResponse> ListUpgrades { get; set; } = ListUpgradesWithRepository;

    private static readonly ConditionalWeakTable<IPackage, object> _unconfirmedUpgradeLookups = new();

    internal static bool ReportedUnconfirmedUpgradeLookup(IPackage package) =>
        _unconfirmedUpgradeLookups.TryGetValue(package, out _);

    private static ListResponse ListUpgradesWithRepository(ListQuery query)
    {
        using Repository repository = Repository.Open(PingetPackageDetailsProvider.CreateRepositoryOptions());
        return repository.List(query);
    }

    internal static ListQuery CreateUpgradeRecheckQuery(IPackage package)
    {
        PackageQuery selector = PingetPackageDetailsProvider.CreateQuery(package);
        string? localIdentifier = GetSelectedLocalIdentifier(package);
        return new ListQuery
        {
            Id = localIdentifier ?? selector.Id,
            Name = localIdentifier is null ? selector.Name : null,
            Exact = localIdentifier is not null || selector.Exact,
            Source = selector.Source,
            InstallScope = GetEffectiveScope(
                package,
                InstallOptionsFactory.LoadApplicable(package),
                OperationType.Update
            ),
            UpgradeOnly = true,
            IncludeUnknown = true,
            IncludePinned = true,
        };
    }

    internal static UpgradeRecheck RecheckUpgrade(IPackage package)
    {
        try
        {
            ListResponse response = ListUpgrades(CreateUpgradeRecheckQuery(package));
            if (response.Matches.Any(match => !string.IsNullOrEmpty(match.AvailableVersion)))
            {
                Logger.Warn(
                    $"Pinget found no upgrade for {package.Id}, but a second lookup still offers one; "
                    + "treating the failure as transient and keeping the update listed (issue #5744)"
                );
                return UpgradeRecheck.StillOffered;
            }

            if (response.Warnings.Count > 0)
            {
                Logger.Warn(
                    $"Pinget found no upgrade for {package.Id} and its sources could not be fully read "
                    + $"({string.Join("; ", response.Warnings)}); keeping the update listed (issue #5744)"
                );
                return UpgradeRecheck.SourceUnreadable;
            }

            return UpgradeRecheck.NotOffered;
        }
        catch (Exception ex)
        {
            Logger.Warn(
                $"Could not check again whether {package.Id} has an upgrade: {ex.Message}; keeping the update listed (issue #5744)"
            );
            return UpgradeRecheck.SourceUnreadable;
        }
    }

    public static void SuppressPhantomUpgrade(IPackage package)
    {
        if (IsUnknownVersion(package.NewVersionString))
            return;
        Settings.SetDictionaryItem<string, string>(
            Settings.K.WinGetUpgradeAttempts,
            package.Id,
            $"{StuckUpgradeThreshold}{AttemptSeparator}{package.NewVersionString}"
        );
    }

    // An update WinGet keeps offering even after enough "successful" upgrades to it (#5158).
    public static bool IsStuckUpgradeLoop(IPackage package)
    {
        var existing = Settings.GetDictionaryItem<string, string>(
            Settings.K.WinGetUpgradeAttempts,
            package.Id
        );
        if (existing is null)
            return false;

        int sep = existing.IndexOf(AttemptSeparator);
        return sep > 0
            && existing[(sep + 1)..] == package.NewVersionString
            && int.TryParse(existing[..sep], out int count)
            && count >= StuckUpgradeThreshold;
    }

    public static bool UpdateAlreadyInstalled(IPackage package)
    {
        return Settings.GetDictionaryItem<string, string>(
                Settings.K.WinGetAlreadyUpgradedPackages,
                package.Id
            ) == package.NewVersionString;
    }

    public static void ClearUpgradeMark(IPackage package)
    {
        Settings.RemoveDictionaryKey<string, string>(
            Settings.K.WinGetAlreadyUpgradedPackages,
            package.Id
        );
    }

    // Persistently hide an update that never sticks (#5158); otherwise hide a just-upgraded package
    // once to bridge CLI index lag, then let it reappear next scan (#5042).
    public static bool ConsumeAlreadyUpgradedSuppression(IPackage package)
    {
        if (IsStuckUpgradeLoop(package))
        {
            Logger.Warn(
                $"WinGet package {package.Id} keeps being offered as an update to {package.NewVersionString} "
                + $"but the upgrade never sticks after {StuckUpgradeThreshold} attempts; suppressing it until a "
                + "newer version is available (issue #5158)"
            );
            return true;
        }

        if (!UpdateAlreadyInstalled(package))
            return false;

        ClearUpgradeMark(package);
        return true;
    }

    public static string GetLastInstalledVersion(string id)
    {
        var val = Settings.GetDictionaryItem<string, string>(
            Settings.K.WinGetAlreadyUpgradedPackages,
            id
        );
        if (val is null || val == "")
            val = "Unknown";
        return val;
    }

    // Fall back to the version we last upgraded to when WinGet can't read the installed one (#5158).
    public static string ResolveReportedInstalledVersion(string id, string? reportedVersion)
        => reportedVersion is null or "" or "Unknown"
            ? GetLastInstalledVersion(id)
            : reportedVersion;

    public static bool IsUnknownVersion(string? version)
        => version is null or "" or "Unknown";

    /// <summary>
    /// Resolves the install location that should be used for a WinGet update.
    /// For portable packages, always preserves the actual current install location read
    /// from the registry. A stale CustomInstallLocation in the saved InstallOptions would
    /// otherwise leave the location off and cause WinGet to uninstall the portable from
    /// its custom path and reinstall to the default portable root, silently deleting the
    /// original directory.
    /// A location set explicitly for this package is honored on update (issue #5164); a
    /// location inherited from the manager-wide default stays opt-in behind
    /// WinGetForceLocationOnUpdate so updates don't relocate existing installs (issue #4210).
    /// </summary>
    internal static string? GetEffectiveUpdateLocation(IPackage package, InstallOptions options) =>
        GetEffectiveUpdateLocation(package, options, ReadPortableArpEntry(package));

    private static string? GetEffectiveUpdateLocation(
        IPackage package,
        InstallOptions options,
        PortableArpEntry? portableEntry
    )
    {
        if (portableEntry is not null)
        {
            Logger.Info(
                $"Auto-detected portable install location for {package.Id}: {portableEntry.InstallLocation}"
            );
            return portableEntry.InstallLocation;
        }

        if (
            options.CustomInstallLocation != ""
            && (
                options.CustomInstallLocationIsExplicit
                || Settings.Get(Settings.K.WinGetForceLocationOnUpdate)
            )
        )
        {
            return options.CustomInstallLocation;
        }

        return null;
    }

    internal sealed record PortableArpEntry(string InstallLocation, bool MachineScope);

    internal static bool PortableUpdateNeedsElevation(
        PortableArpEntry? entry,
        Func<PortableArpEntry, string?> findLinksDirectory,
        Func<string, bool> canCreateSymlinksIn,
        Func<bool> canElevateAsCurrentAccount
    ) =>
        entry is not null
        && canElevateAsCurrentAccount()
        && findLinksDirectory(entry) is { } linksDirectory
        && !canCreateSymlinksIn(linksDirectory);

    internal static Func<IPackage, PortableArpEntry?> ReadPortableArpEntry { get; set; } = FindPortableArpEntry;

    internal static Func<PortableArpEntry, string?> FindPortableLinksDirectory { get; set; } =
        entry => FindLinksDirectoryPointingInto(entry, PortableLinksDirectories(entry.MachineScope));

    internal static Func<string, bool> CanCreateSymlinksIn { get; set; } = ProbeSymlinkCreation;

    internal static Func<bool> CanElevateAsCurrentAccount { get; set; } = TokenElevation.CanElevateAsCurrentAccount;

    internal static bool ElevatedPerUserPortablesRefused { get; set; }

    private static readonly ConditionalWeakTable<IPackage, PortableArpEntry> _portableLinkElevations = new();

    private static IEnumerable<string> PortableLinksDirectories(bool machineScope)
    {
        if (!machineScope)
        {
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "WinGet",
                "Links"
            );
            yield break;
        }

        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "WinGet",
            "Links"
        );
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "WinGet",
            "Links"
        );
    }

    internal static string? FindLinksDirectoryPointingInto(
        PortableArpEntry entry,
        IEnumerable<string> linksDirectories
    )
    {
        string installLocation = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.InstallLocation))
            + Path.DirectorySeparatorChar;

        foreach (string linksDirectory in linksDirectories)
        {
            if (!Directory.Exists(linksDirectory))
                continue;

            foreach (string link in Directory.EnumerateFiles(linksDirectory))
            {
                if (new FileInfo(link).LinkTarget is not { Length: > 0 } target)
                    continue;

                string resolved = Path.GetFullPath(Path.Combine(linksDirectory, target));
                if (resolved.StartsWith(installLocation, StringComparison.OrdinalIgnoreCase))
                    return linksDirectory;
            }
        }

        return null;
    }

    internal static bool ProbeSymlinkCreation(string linksDirectory)
    {
        string probeRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(linksDirectory)) ?? linksDirectory;
        string directory = Path.Combine(probeRoot, $"UniGetUI-symlink-probe-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(directory);
            string target = Path.Combine(directory, "target");
            File.WriteAllText(target, "");
            File.CreateSymbolicLink(Path.Combine(directory, "link"), target);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Info($"This process cannot create symbolic links next to {linksDirectory}: {ex.Message}");
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not delete the symbolic link probe folder {directory}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// For portable WinGet packages, reads the current install location from the Windows registry
    /// ARP entry (written by WinGet at install time). Returns null if the package is not portable
    /// or the location cannot be determined.
    /// </summary>
    private static PortableArpEntry? FindPortableArpEntry(IPackage package)
    {
        try
        {
            foreach (
                var hive in new RegistryKey[] { Registry.CurrentUser, Registry.LocalMachine }
            )
            {
                using var uninstallKey = hive.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Uninstall"
                );
                if (uninstallKey is null)
                    continue;

                foreach (var name in uninstallKey.GetSubKeyNames())
                {
                    using var entry = uninstallKey.OpenSubKey(name);
                    if (entry is null)
                        continue;

                    if (
                        entry.GetValue("WinGetPackageIdentifier") is not string pkgId
                        || !string.Equals(pkgId, package.Id, StringComparison.OrdinalIgnoreCase)
                    )
                        continue;

                    if (
                        entry.GetValue("WinGetInstallerType") is not string installerType
                        || !string.Equals(
                            installerType,
                            "portable",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                        return null;

                    if (entry.GetValue("InstallLocation") is not string { Length: > 0 } location)
                        continue;

                    return new PortableArpEntry(location, hive == Registry.LocalMachine);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(
                $"Failed to read the portable install entry for {package.Id}: {ex.Message}"
            );
        }

        return null;
    }
}
