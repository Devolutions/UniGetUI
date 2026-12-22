using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.Serializable;
using UniGetUI.PackageEngine.Structs;

namespace UniGetUI.PackageEngine.Managers.PowerShellManager;

internal sealed class PowerShellPkgOperationHelper : BasePkgOperationHelper
{
    internal const string ErrorVariableName = "UniGetUIOperationError";

    // A version selector in the uninstall's custom arguments is the user's choice, and
    // Uninstall-Module refuses -RequiredVersion beside it.
    private static readonly string[] VersionSelectors = ["AllVersions", "RequiredVersion", "MinimumVersion", "MaximumVersion"];

    /// <summary>The version an uninstall removes, or null when the listed one is not a module version.</summary>
    private static string? UninstalledVersion(IPackage package, InstallOptions options) =>
        IsModuleVersion(package)
        && !options.CustomParameters_Uninstall.Any(argument => VersionSelectors.Any(selector => Abbreviates(argument, selector)))
            ? package.VersionString
            : null;

    // A module version is a System.Version, with a pre-release label after a dash, made of
    // letters, digits and hyphens (3.0.0-beta-1); a listed placeholder such as "Unknown" passes
    // the character check but is not one.
    private static bool IsModuleVersion(IPackage package)
    {
        if (!package.HasConcreteVersion || !CoreTools.IsValidPackageVersion(package.VersionString))
            return false;
        string[] parts = package.VersionString.Split('-', 2);
        return Version.TryParse(parts[0], out _)
            && (parts.Length is 1 || (parts[1].Length > 0 && parts[1].All(c => char.IsAsciiLetterOrDigit(c) || c == '-')));
    }

    // PowerShell binds an argument to any parameter whose name it starts, so -AllV and
    // -RequiredV:1.0.0 select a version as the full names do.
    private static bool Abbreviates(string argument, string parameter, int shortest = 1)
    {
        string trimmed = argument.Trim();
        if (!trimmed.StartsWith('-'))
            return false;
        string name = trimmed[1..].Split(':')[0].Trim();
        return name.Length >= shortest && parameter.StartsWith(name, StringComparison.OrdinalIgnoreCase);
    }

    public PowerShellPkgOperationHelper(PowerShell manager)
        : base(manager) { }

    /// <summary>Lists the registered repositories, as Get-PSRepository reports them; tests replace it.</summary>
    internal static Func<IPackageManager, CancellationToken, IReadOnlyList<LocalCommandSource>> ListSources { get; set; } =
        (manager, token) => ((PowerShellSourceHelper)manager.SourcesHelper).ListConfiguredSources(token);

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation
    ) => _getOperationParameters(package, options, operation, standalone: false);

    // Install-Module passes the scope chosen in the options before the detected one, and adds
    // -AllowClobber after a retry for clobbered commands.
    public override LocalCommandShape? DescribeLocalCommand(
        IPackage package,
        InstallOptions options,
        OperationType operation)
    {
        bool usesInstallVerb = operation is OperationType.Install
            || (operation is OperationType.Update && options.SkipHashCheck);
        // Update-Module and Uninstall-Module take no -Scope; Uninstall-Module names the version.
        // Update-Module takes no -Repository either: it updates each installed copy from the
        // repository that copy came from, which may not be the one listed, so it is asked about
        // with every registered repository.
        if (!usesInstallVerb)
            return new LocalCommandShape
            {
                PassesNoScope = true,
                Version = operation is OperationType.Uninstall ? UninstalledVersion(package, options) : null,
                AnySourceOf = operation is OperationType.Update ? token => ListSources(Manager, token) : null,
            };

        string? scope = null;
        if (!package.OverridenOptions.PowerShell_DoNotSetScopeParameter)
        {
            string chosen = options.InstallationScope.Length > 0
                ? options.InstallationScope
                : package.OverridenOptions.Scope ?? "";
            if (operation is OperationType.Install || chosen.Length > 0)
                scope = chosen == PackageScope.Global ? PackageScope.Machine : PackageScope.User;
        }

        return new LocalCommandShape
        {
            Scope = scope,
            // After the retry for a command without -Scope, or an update with no scope to pass.
            PassesNoScope = scope is null,
            AddedArguments = package.OverridenOptions.PowerShell_AllowClobber ? ["-AllowClobber"] : [],
        };
    }

    // Install-Module passes the scope the options choose before the detected one; Update-Module
    // and Uninstall-Module pass none and act on the copy where it is.
    public override string? OperatedScope(IPackage package, InstallOptions options, OperationType operation) =>
        DescribeLocalCommand(package, options, operation) is { PassesNoScope: false, Scope: { } scope }
            ? scope
            : package.OverridenOptions.Scope;

    protected override IReadOnlyList<string> _getOperationParameters(
        IPackage package,
        InstallOptions options,
        OperationType operation,
        bool standalone
    )
    {
        bool updatesThroughInstall =
            operation is OperationType.Update && options.SkipHashCheck;
        bool usesInstallVerb = operation is OperationType.Install || updatesThroughInstall;

        List<string> parameters =
        [
            usesInstallVerb
                ? Manager.Properties.InstallVerb
                : operation switch
                {
                    OperationType.Update => Manager.Properties.UpdateVerb,
                    OperationType.Uninstall => Manager.Properties.UninstallVerb,
                    _ => throw new InvalidDataException("Invalid package operation"),
                },
        ];
        parameters.AddRange(["-Name", package.Id, "-Confirm:$false", "-Force"]);

        if (!standalone)
            package.OverridenOptions.PowerShell_UpdateThroughInstall = updatesThroughInstall;

        bool shellInterpreted = standalone || Manager.Status.OperationCallArgs.Count is 0;

        // Install-Module takes the module from any registered repository unless told: a run held
        // to the Agent's policy installs from the one the policy was asked about.
        if ((updatesThroughInstall || (usesInstallVerb && OperationRoute.HeldToAgentPolicy))
            && package.Source.Name.Length > 0)
            parameters.AddRange(
                [
                    "-Repository",
                    shellInterpreted ? QuoteForPowerShell(package.Source.Name) : package.Source.Name,
                ]
            );

        if (operation is not OperationType.Uninstall)
        {
            if (options.PreRelease)
                parameters.Add("-AllowPrerelease");

            // Update-Module (PowerShellGet) has no -Scope parameter; only Install-Module accepts it
            if (usesInstallVerb && !package.OverridenOptions.PowerShell_DoNotSetScopeParameter)
            {
                // The scope chosen in the options dialog wins; fall back to the auto-detected install scope
                string scope = options.InstallationScope.Length > 0
                    ? options.InstallationScope
                    : package.OverridenOptions.Scope ?? "";

                if (operation is OperationType.Install || scope.Length > 0)
                    parameters.AddRange(
                        ["-Scope", scope == PackageScope.Global ? "AllUsers" : "CurrentUser"]
                    );
            }
        }

        // Without it Uninstall-Module removes the newest copy, which, after an update that keeps
        // the old one side by side, is the version just installed rather than the one listed.
        if (operation is OperationType.Uninstall && UninstalledVersion(package, options) is { } version)
        {
            parameters.AddRange(["-RequiredVersion", version]);
            // Uninstall-Module refuses a pre-release -RequiredVersion without it, and refuses it
            // twice: "-Allo" is the shortest name only it starts.
            if (version.Contains('-')
                && !options.CustomParameters_Uninstall.Any(argument => Abbreviates(argument, "AllowPrerelease", shortest: 4)))
                parameters.Add("-AllowPrerelease");
        }

        if (usesInstallVerb)
        {
            if (package.OverridenOptions.PowerShell_AllowClobber)
                parameters.Add("-AllowClobber");

            if (options.SkipHashCheck)
                parameters.Add("-SkipPublisherCheck");

            if (operation is OperationType.Install && options.Version != "")
                parameters.AddRange(["-RequiredVersion", options.Version]);
        }

        IReadOnlyList<string> customParameters = operation switch
        {
            OperationType.Update => options.CustomParameters_Update,
            OperationType.Uninstall => options.CustomParameters_Uninstall,
            _ => options.CustomParameters_Install,
        };

        bool bindsOwnErrorVariable = customParameters.Any(parameter =>
            parameter.StartsWith("-ev", StringComparison.OrdinalIgnoreCase)
            || parameter.StartsWith("-errorv", StringComparison.OrdinalIgnoreCase)
        );

        if (!bindsOwnErrorVariable)
            parameters.AddRange(["-ErrorVariable", ErrorVariableName]);

        parameters.AddRange(customParameters);

        // The launcher owns the TLS selection and the error check when it is in use. When the call
        // falls back to -Command, and when the caller needs a command line that stands on its own,
        // both have to be script fragments in the parameter list as they were before.
        if (standalone || Manager.Status.OperationCallArgs.Count is 0)
        {
            if (operation is not OperationType.Uninstall)
                parameters.Insert(
                    0,
                    "[Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12;"
                );

            if (!bindsOwnErrorVariable)
                parameters.Add($";if(${ErrorVariableName}){{exit(1)}}");
        }

        return parameters;
    }

    private static string QuoteForPowerShell(string value) =>
        $"'{value.Replace("'", "''")}'";

    protected override OperationVeredict _getOperationResult(
        IPackage package,
        OperationType operation,
        IReadOnlyList<string> processOutput,
        int returnCode
    )
    {
        string output_string = string.Join("\n", processOutput);

        bool routedThroughInstall = package.OverridenOptions.PowerShell_UpdateThroughInstall;
        package.OverridenOptions.PowerShell_UpdateThroughInstall = false;

        if (
            package.OverridenOptions.RunAsAdministrator is not true
            && (
                output_string.Contains("AdminPrivilegesAreRequired")
                || output_string.Contains("AdminPrivilegeRequired")
            )
        )
        {
            package.OverridenOptions.RunAsAdministrator = true;
            return OperationVeredict.AutoRetry;
        }

        if (
            output_string.Contains("Scope")
            && output_string.Contains("NamedParameterNotFound")
            && !package.OverridenOptions.PowerShell_DoNotSetScopeParameter
        )
        {
            package.OverridenOptions.PowerShell_DoNotSetScopeParameter = true;
            return OperationVeredict.AutoRetry;
        }

        if (
            (operation is OperationType.Install || routedThroughInstall)
            && output_string.Contains("CommandAlreadyAvailable")
            && !package.OverridenOptions.PowerShell_AllowClobber
        )
        {
            package.OverridenOptions.PowerShell_AllowClobber = true;
            return OperationVeredict.AutoRetry;
        }

        return returnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure;
    }
}
