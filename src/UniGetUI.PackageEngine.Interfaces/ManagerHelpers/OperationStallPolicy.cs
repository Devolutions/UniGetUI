namespace UniGetUI.PackageEngine.Interfaces.ManagerProviders
{
    public sealed record OperationStallPolicy(
        TimeSpan Timeout,
        Func<string, bool> IsWaitingLine,
        string Explanation
    );
}
