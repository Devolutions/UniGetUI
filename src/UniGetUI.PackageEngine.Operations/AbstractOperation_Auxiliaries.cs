namespace UniGetUI.PackageOperations;

public abstract partial class AbstractOperation
{
    public static readonly List<AbstractOperation> OperationQueue = [];
    private static readonly object QueueLock = new();
    public static int MAX_OPERATIONS;

    /// <summary>
    /// Raised on the thread that completed the last operation in <see cref="OperationQueue"/>.
    /// Subscribers should not do heavy work here — fire-and-forget async is fine.
    /// </summary>
    public static event EventHandler<EventArgs>? QueueDrained;

    public static event EventHandler<EventArgs>? BecameIdle;

    public static class RetryMode
    {
        public const string NoRetry = "";
        public const string Retry = "Retry";
        public const string Retry_AsAdmin = "RetryAsAdmin";
        public const string Retry_Interactive = "RetryInteractive";
        public const string Retry_SkipIntegrity = "RetryNoHashCheck";
        public const string Retry_CloseRunningApp = "RetryCloseRunningApp";
        public const string Retry_CloseLockingApps = "RetryCloseLockingApps";
    }

    public class OperationMetadata
    {
        /// <summary>
        /// Installation of X
        /// </summary>
        public string Title = "";

        /// <summary>
        /// X is being installed/upated/removed
        /// </summary>
        public string Status = "";

        /// <summary>
        /// X was installed
        /// </summary>
        public string SuccessTitle = "";

        /// <summary>
        /// X has been installed successfully
        /// </summary>
        public string SuccessMessage = "";

        /// <summary>
        /// X could not be installed.
        /// </summary>
        public string FailureTitle = "";

        /// <summary>
        /// X Could not be installed
        /// </summary>
        public string FailureMessage = "";

        /// <summary>
        /// Starting operation X with options Y
        /// </summary>
        public string OperationInformation = "";

        public readonly string Identifier;

        public OperationMetadata()
        {
            Identifier = new Random().NextInt64(1000000, 9999999).ToString();
        }
    }

    public class BadgeCollection
    {
        public readonly bool AsAdministrator;
        public readonly bool Interactive;
        public readonly bool SkipHashCheck;
        public readonly string? Scope;

        /// <summary>The Devolutions Agent runs the operation, so no UAC prompt is shown.</summary>
        public readonly bool ThroughAgent;

        public BadgeCollection(
            bool admin,
            bool interactive,
            bool skiphash,
            string? scope,
            bool throughAgent = false
        )
        {
            AsAdministrator = admin;
            Interactive = interactive;
            SkipHashCheck = skiphash;
            Scope = scope;
            ThroughAgent = throughAgent;
        }
    }

    public enum LineType
    {
        VerboseDetails,
        ProgressIndicator,
        Information,
        Error,
        StandardError,
    }

    public static bool IsErrorLine(LineType type, bool operationFailed) =>
        type is LineType.Error || (type is LineType.StandardError && operationFailed);

    public static bool IsErrorLine(string storedType, bool operationFailed) =>
        storedType == nameof(LineType.Error)
        || (storedType == nameof(LineType.StandardError) && operationFailed);

    public struct InnerOperation
    {
        public readonly AbstractOperation Operation;
        public readonly bool MustSucceed;
        public readonly bool SkipOnceSucceeded;

        public InnerOperation(AbstractOperation op, bool mustSucceed, bool skipOnceSucceeded = false)
        {
            Operation = op;
            MustSucceed = mustSucceed;
            SkipOnceSucceeded = skipOnceSucceeded;
            op.IsInnerOperation = true;
        }
    }
}
