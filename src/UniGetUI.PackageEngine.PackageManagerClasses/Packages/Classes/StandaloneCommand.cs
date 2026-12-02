using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.PackageClasses
{
    /// <summary>The command a user can type in a terminal to run a package operation by hand.</summary>
    public static class StandaloneCommand
    {
        public static string Build(IPackage package, InstallOptions options, OperationType operation)
        {
            var arguments = package.Manager.OperationHelper.GetStandaloneParameters(package, options, operation);
            string command = package.Manager.Properties.ExecutableFriendlyName + " " + string.Join(' ', arguments);
            return RunsThroughSudo(package, options) ? "sudo " + command : command;
        }

        // Read after the arguments are built, which applies the manager's elevation requirements.
        // Outside Windows the operation then runs through sudo, so the typed command must too.
        private static bool RunsThroughSudo(IPackage package, InstallOptions options) =>
            !OperatingSystem.IsWindows()
            && !Settings.Get(Settings.K.ProhibitElevation)
            && !package.Manager.Capabilities.MustNotRunElevated
            && (package.OverridenOptions.RunAsAdministrator is true || options.RunAsAdministrator);
    }
}
