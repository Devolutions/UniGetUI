using UniGetUI.Core.Data;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.PackageClasses
{
    /// <summary>The command a user can type in a terminal to run a package operation by hand.</summary>
    public static class StandaloneCommand
    {
        public static string Build(IPackage package, InstallOptions options, OperationType operation) =>
            Build(package, options, operation, CoreData.ElevatorPath);

        internal static string Build(IPackage package, InstallOptions options, OperationType operation, string elevatorPath)
        {
            var arguments = package.Manager.OperationHelper.GetStandaloneParameters(package, options, operation);
            string command = package.Manager.Properties.ExecutableFriendlyName + " " + string.Join(' ', arguments);
            return RunsElevated(package, options) ? TerminalElevator(elevatorPath) + " " + command : command;
        }

        // The tool UniGetUI elevates with: pkexec where Linux has no usable sudo, else sudo.
        private static string TerminalElevator(string elevatorPath) =>
            Path.GetFileName(elevatorPath) == "pkexec" ? "pkexec" : "sudo";

        // Read after the arguments are built, which applies the manager's elevation requirements.
        // Outside Windows the operation then runs through the elevator, so the typed command must too.
        private static bool RunsElevated(IPackage package, InstallOptions options) =>
            !OperatingSystem.IsWindows()
            && !Settings.Get(Settings.K.ProhibitElevation)
            && !package.Manager.Capabilities.MustNotRunElevated
            && (package.OverridenOptions.RunAsAdministrator is true || options.RunAsAdministrator);
    }
}
