using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace UniGetUI.PackageEngine.Managers.Generic.NuGet.Internal
{
    internal static class NuGetPluginMessageTypes
    {
        public const string Request = "Request";
        public const string Response = "Response";
        public const string Progress = "Progress";
        public const string Fault = "Fault";
        public const string Cancel = "Cancel";
    }

    internal static class NuGetPluginMethods
    {
        public const string Handshake = "Handshake";
        public const string MonitorNuGetProcessExit = "MonitorNuGetProcessExit";
        public const string Initialize = "Initialize";
        public const string GetOperationClaims = "GetOperationClaims";
        public const string SetLogLevel = "SetLogLevel";
        public const string GetAuthenticationCredentials = "GetAuthenticationCredentials";
        public const string Log = "Log";
        public const string Close = "Close";
    }

    internal static class NuGetPluginResponseCodes
    {
        public const string Success = "Success";
        public const string Error = "Error";
        public const string NotFound = "NotFound";
    }

    internal static class NuGetPluginOperationClaims
    {
        public const string Authentication = "Authentication";
    }

    internal sealed class NuGetPluginInboundMessage
    {
        [JsonPropertyName("RequestId")]
        public string? RequestId { get; set; }

        [JsonPropertyName("Type")]
        public string? Type { get; set; }

        [JsonPropertyName("Method")]
        public string? Method { get; set; }

        [JsonPropertyName("Payload")]
        public JsonElement? Payload { get; set; }
    }

    internal sealed class NuGetPluginHandshakeRequest
    {
        [JsonPropertyName("ProtocolVersion")]
        public string? ProtocolVersion { get; set; }

        [JsonPropertyName("MinimumProtocolVersion")]
        public string? MinimumProtocolVersion { get; set; }
    }

    internal sealed class NuGetPluginHandshakeResponse
    {
        [JsonPropertyName("ResponseCode")]
        public string? ResponseCode { get; set; }

        [JsonPropertyName("ProtocolVersion")]
        public string? ProtocolVersion { get; set; }
    }

    internal sealed class NuGetPluginMonitorProcessExitRequest
    {
        [JsonPropertyName("ProcessId")]
        public int ProcessId { get; set; }
    }

    internal sealed class NuGetPluginResponseCodePayload
    {
        [JsonPropertyName("ResponseCode")]
        public string? ResponseCode { get; set; }
    }

    internal sealed class NuGetPluginInitializeRequest
    {
        [JsonPropertyName("ClientVersion")]
        public string? ClientVersion { get; set; }

        [JsonPropertyName("Culture")]
        public string? Culture { get; set; }

        [JsonPropertyName("RequestTimeout")]
        public string? RequestTimeout { get; set; }
    }

    internal sealed class NuGetPluginOperationClaimsRequest
    {
        [JsonPropertyName("PackageSourceRepository")]
        public string? PackageSourceRepository { get; set; }

        [JsonPropertyName("ServiceIndex")]
        public string? ServiceIndex { get; set; }
    }

    internal sealed class NuGetPluginOperationClaimsResponse
    {
        [JsonPropertyName("Claims")]
        public List<string>? Claims { get; set; }
    }

    internal sealed class NuGetPluginSetLogLevelRequest
    {
        [JsonPropertyName("LogLevel")]
        public string? LogLevel { get; set; }
    }

    internal sealed class NuGetPluginAuthCredentialsRequest
    {
        [JsonPropertyName("Uri")]
        public string? Uri { get; set; }

        [JsonPropertyName("IsRetry")]
        public bool IsRetry { get; set; }

        [JsonPropertyName("IsNonInteractive")]
        public bool IsNonInteractive { get; set; }

        [JsonPropertyName("CanShowDialog")]
        public bool CanShowDialog { get; set; }
    }

    internal sealed class NuGetPluginAuthCredentialsResponse
    {
        [JsonPropertyName("Username")]
        public string? Username { get; set; }

        [JsonPropertyName("Password")]
        public string? Password { get; set; }

        [JsonPropertyName("Message")]
        public string? Message { get; set; }

        [JsonPropertyName("AuthenticationTypes")]
        public List<string>? AuthenticationTypes { get; set; }

        [JsonPropertyName("ResponseCode")]
        public string? ResponseCode { get; set; }
    }

    internal sealed class NuGetPluginLogRequest
    {
        [JsonPropertyName("LogLevel")]
        public string? LogLevel { get; set; }

        [JsonPropertyName("Message")]
        public string? Message { get; set; }
    }

    internal sealed class NuGetPluginFaultPayload
    {
        [JsonPropertyName("Message")]
        public string? Message { get; set; }
    }

    [JsonSourceGenerationOptions(
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    )]
    [JsonSerializable(typeof(NuGetPluginInboundMessage))]
    [JsonSerializable(typeof(NuGetPluginHandshakeRequest))]
    [JsonSerializable(typeof(NuGetPluginHandshakeResponse))]
    [JsonSerializable(typeof(NuGetPluginMonitorProcessExitRequest))]
    [JsonSerializable(typeof(NuGetPluginResponseCodePayload))]
    [JsonSerializable(typeof(NuGetPluginInitializeRequest))]
    [JsonSerializable(typeof(NuGetPluginOperationClaimsRequest))]
    [JsonSerializable(typeof(NuGetPluginOperationClaimsResponse))]
    [JsonSerializable(typeof(NuGetPluginSetLogLevelRequest))]
    [JsonSerializable(typeof(NuGetPluginAuthCredentialsRequest))]
    [JsonSerializable(typeof(NuGetPluginAuthCredentialsResponse))]
    [JsonSerializable(typeof(NuGetPluginLogRequest))]
    [JsonSerializable(typeof(NuGetPluginFaultPayload))]
    internal sealed partial class NuGetPluginJsonContext : JsonSerializerContext;

    internal static class NuGetPluginJson
    {
        public static string SerializeMessage<TPayload>(
            string requestId,
            string type,
            string method,
            TPayload payload,
            JsonTypeInfo<TPayload> payloadTypeInfo
        )
        {
            var buffer = new ArrayBufferWriter<byte>(256);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("RequestId", requestId);
                writer.WriteString("Type", type);
                writer.WriteString("Method", method);
                writer.WritePropertyName("Payload");
                JsonSerializer.Serialize(writer, payload, payloadTypeInfo);
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        public static string SerializeMessageWithoutPayload(
            string requestId,
            string type,
            string method
        )
        {
            var buffer = new ArrayBufferWriter<byte>(128);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("RequestId", requestId);
                writer.WriteString("Type", type);
                writer.WriteString("Method", method);
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }

        public static NuGetPluginInboundMessage? DeserializeMessage(string line) =>
            JsonSerializer.Deserialize(line, NuGetPluginJsonContext.Default.NuGetPluginInboundMessage);

        public static TPayload? DeserializePayload<TPayload>(
            JsonElement? payload,
            JsonTypeInfo<TPayload> typeInfo
        ) =>
            payload is { ValueKind: JsonValueKind.Object } element
                ? element.Deserialize(typeInfo)
                : default;
    }
}
