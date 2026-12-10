using UniGetUI.Avalonia.Infrastructure;

namespace UniGetUI.Tests;

public sealed class OperationHistoryRevertVersionTests
{
    [Theory]
    // An unpinned install installed a newer release than the one recorded.
    [InlineData("1.0.0", new[] { "1.1.0" }, "1.1.0")]
    [InlineData("1.0.0", new[] { "1.0.0", "1.1.0" }, "1.0.0")]
    // Several copies, none of them recorded: none is known to be the one installed.
    [InlineData("1.0.0", new[] { "1.1.0", "1.2.0" }, "1.0.0")]
    [InlineData("1.0.0", new string[0], "1.0.0")]
    public void ARevertUninstallsTheVersionInstalledNow(string recorded, string[] installed, string expected)
    {
        Assert.Equal(expected, OperationHistoryActionService.ResolveInstalledVersion(recorded, installed));
    }
}
