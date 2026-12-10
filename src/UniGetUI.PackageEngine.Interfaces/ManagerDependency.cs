namespace UniGetUI.PackageEngine.Classes.Manager.Classes
{
    public readonly struct ManagerDependency
    {
        public readonly string Name;
        public readonly string InstallFileName;
        public readonly string InstallArguments;
        public readonly Func<Task<bool>> IsInstalled;
        public readonly string FancyInstallCommand;

        /// <summary>
        /// Shown instead of <see cref="FancyInstallCommand"/> when the command is too long for
        /// the user to read: a short description of the manual installation.
        /// </summary>
        public readonly string? ManualInstallHint;

        private readonly Func<(string FileName, string Arguments)>? _resolveCommand;

        public ManagerDependency(
            string name,
            string installFileName,
            string installArguments,
            string fancyInstallCommand,
            Func<Task<bool>> isInstalled,
            Func<(string FileName, string Arguments)>? resolveCommand = null,
            string? manualInstallHint = null
        )
        {
            Name = name;
            InstallFileName = installFileName;
            InstallArguments = installArguments;
            IsInstalled = isInstalled;
            FancyInstallCommand = fancyInstallCommand;
            ManualInstallHint = manualInstallHint;
            _resolveCommand = resolveCommand;
        }

        public (string FileName, string Arguments) GetInstallCommand() =>
            _resolveCommand?.Invoke() ?? (InstallFileName, InstallArguments);
    }
}
