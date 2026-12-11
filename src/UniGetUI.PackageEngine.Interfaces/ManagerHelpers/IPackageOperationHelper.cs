using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Serializable;

namespace UniGetUI.PackageEngine.Interfaces.ManagerProviders
{
    /// <summary>
    /// Handled the process of installing and uninstalling packages
    /// </summary>
    public interface IPackageOperationHelper
    {
        /// <summary>
        /// Returns the list of arguments that need to be passed to the Package Manager executable so
        /// that the requested operation is performed over the given package, with its corresponding
        /// installation options.
        /// </summary>
        public IReadOnlyList<string> GetParameters(
            IPackage package,
            InstallOptions options,
            OperationType operation
        );

        /// <summary>
        /// Like <see cref="GetParameters"/>, but for a command line that has to stand on its own
        /// rather than be launched by UniGetUI: the install-options preview, the manual-install
        /// action and the exported install script. Managers whose normal launch path relies on a
        /// wrapper for part of the operation put that part back into the parameters here.
        /// </summary>
        public IReadOnlyList<string> GetStandaloneParameters(
            IPackage package,
            InstallOptions options,
            OperationType operation
        );

        /// <summary>
        /// Returns the veredict of the given package operation, given the package, the operation type,
        /// the corresponding output and the return code.
        /// </summary>
        public OperationVeredict GetResult(
            IPackage package,
            OperationType operation,
            IReadOnlyList<string> processOutput,
            int returnCode,
            InstallOptions? options = null
        );

        /// <summary>
        /// Applies manager-specific elevation requirements for the given operation, e.g. by
        /// setting <c>package.OverridenOptions.RunAsAdministrator</c> when the package's
        /// installer is known to require elevation. Called before the operation runs, on
        /// both the local execution path and the agent-broker path, so that elevation is
        /// requested consistently regardless of how the operation is executed.
        /// </summary>
        public void ApplyElevationRequirements(
            IPackage package,
            InstallOptions options,
            OperationType operation
        );

        public bool AppliesElevationRequirementsWhenQueued => false;

        public void ApplyOperationOverrides(
            IPackage package,
            InstallOptions options,
            OperationType operation
        );

        public string? GetFailureExplanation(
            IPackage package,
            OperationType operation,
            IReadOnlyList<string> processOutput,
            int returnCode,
            InstallOptions? options = null
        );

        public bool FailedOperationChangedPackage(
            IPackage package,
            OperationType operation,
            IReadOnlyList<string> processOutput,
            int returnCode,
            InstallOptions? options = null
        );

        public OperationStallPolicy? GetStallPolicy(IPackage package, OperationType operation) => null;

        public string? GetReinstallRefusal(IPackage package, InstallOptions options);

        public bool UpdateWasRefusedByPublisher(IReadOnlyList<string> processOutput, int returnCode);

        /// <summary>
        /// Lets the dialog ask the manager's helper for the installed and downloadable Python
        /// interpreters when the manager capability SupportsCustomPythonInterpreters is set.
        /// Managers that do not offer the choice return an empty list.
        /// </summary>
        public IReadOnlyList<PythonInterpreterChoice> ListPythonInterpreters();

        /// <summary>
        /// Returns the Python interpreter options this manager used the last time it installed
        /// or upgraded the package, or null when it keeps no record. The install-options dialog
        /// starts from these when the saved options do not choose an interpreter, so saving
        /// without touching the Python section keeps the interpreter the tool runs on.
        /// </summary>
        public PythonInterpreterOptions? GetLastUsedPythonOptions(IPackage package) => null;
    }
}
