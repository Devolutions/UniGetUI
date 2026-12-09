using System.Text.Json.Serialization;

namespace UniGetUI.PackageEngine.Operations.Reboot;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<RetryAfterRestartEntry>))]
[JsonSerializable(typeof(RetryAfterRestartEntry))]
internal sealed partial class RetryAfterRestartJsonContext : JsonSerializerContext;
