using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Beutl.FFmpegIpc.Protocol.Messages;

namespace Beutl.FFmpegIpc.Protocol;

public sealed class IpcMessage
{
    private JsonElement? _payload;
    private object? _typedPayload;
    private Action<Utf8JsonWriter, object>? _payloadWriter;

    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("type")]
    public MessageType Type { get; set; }

    [JsonPropertyName("payload")]
    public JsonElement? Payload
    {
        get
        {
            if (_payload.HasValue)
                return _payload;
            if (_typedPayload is not null && _payloadWriter is not null)
            {
                _payload = SerializeTypedPayloadToElement(_typedPayload, _payloadWriter);
                return _payload;
            }
            return null;
        }
        set
        {
            _payload = value;
            _typedPayload = null;
            _payloadWriter = null;
        }
    }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("errorStack")]
    public string? ErrorStackTrace { get; set; }

    // FFmpeg AVERROR code, if available.
    [JsonPropertyName("errorCode")]
    public int? ErrorCode { get; set; }

    public T? GetPayload<T>()
    {
        if (_typedPayload is T typed)
            return typed;
        if (Payload is not { } element)
            return default;
        return PayloadTypeCache<T>.Deserialize(element);
    }

    internal T RequirePayload<T>(MessageType expected)
        where T : class
        => GetPayload<T>() ?? throw new InvalidOperationException($"Missing payload for {expected}");

    internal void WriteTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("id"u8, Id);
        writer.WriteNumber("type"u8, (int)Type);
        if (_typedPayload is not null && _payloadWriter is not null)
        {
            writer.WritePropertyName("payload"u8);
            _payloadWriter(writer, _typedPayload);
        }
        else if (_payload is { } payload)
        {
            writer.WritePropertyName("payload"u8);
            payload.WriteTo(writer);
        }

        if (Error is not null)
            writer.WriteString("error"u8, Error);
        if (ErrorStackTrace is not null)
            writer.WriteString("errorStack"u8, ErrorStackTrace);
        if (ErrorCode is { } errorCode)
            writer.WriteNumber("errorCode"u8, errorCode);
        writer.WriteEndObject();
    }

    public static IpcMessage Create<T>(int id, MessageType type, T payload)
    {
        if (payload is null)
        {
            return new IpcMessage
            {
                Id = id,
                Type = type,
                _payload = JsonSerializer.SerializeToElement(payload, IpcJsonContext.Default.Options),
            };
        }

        if (payload is JsonElement element)
        {
            return new IpcMessage
            {
                Id = id,
                Type = type,
                _payload = element,
            };
        }

        return new IpcMessage
        {
            Id = id,
            Type = type,
            _typedPayload = payload,
            _payloadWriter = PayloadTypeCache<T>.Write,
        };
    }

    private static JsonElement SerializeTypedPayloadToElement(object payload, Action<Utf8JsonWriter, object> payloadWriter)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            payloadWriter(writer, payload);
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static class PayloadTypeCache<T>
    {
        private static readonly JsonTypeInfo<T>? s_typeInfo =
            IpcJsonContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>;

        public static readonly Action<Utf8JsonWriter, object> Write = static (writer, value) =>
        {
            if (s_typeInfo is not null)
                JsonSerializer.Serialize(writer, (T)value, s_typeInfo);
            else
                JsonSerializer.Serialize(writer, (T)value, IpcJsonContext.Default.Options);
        };

        public static T? Deserialize(JsonElement element)
        {
            return s_typeInfo is not null
                ? JsonSerializer.Deserialize(element, s_typeInfo)
                : JsonSerializer.Deserialize<T>(element, IpcJsonContext.Default.Options);
        }
    }

    public static IpcMessage CreateError(
        int id, string error, string? stackTrace = null, int? errorCode = null)
    {
        return new IpcMessage
        {
            Id = id,
            Type = MessageType.Error,
            Error = error,
            ErrorStackTrace = stackTrace,
            ErrorCode = errorCode,
        };
    }

    public static IpcMessage CreateSimple(int id, MessageType type)
    {
        return new IpcMessage { Id = id, Type = type };
    }
}

// Envelope
[JsonSerializable(typeof(IpcMessage))]
// Lifecycle
[JsonSerializable(typeof(HandshakeMessage))]
// Decoding
[JsonSerializable(typeof(OpenFileRequest))]
[JsonSerializable(typeof(OpenFileResponse))]
[JsonSerializable(typeof(ReadVideoRequest))]
[JsonSerializable(typeof(ReadVideoResponse))]
[JsonSerializable(typeof(ReadAudioRequest))]
[JsonSerializable(typeof(ReadAudioResponse))]
[JsonSerializable(typeof(CloseReaderRequest))]
// Encoding
[JsonSerializable(typeof(EncodeStartRequest))]
[JsonSerializable(typeof(EncodeStartAckMessage))]
[JsonSerializable(typeof(RequestFrameMessage))]
[JsonSerializable(typeof(ProvideFrameMessage))]
[JsonSerializable(typeof(RequestSampleMessage))]
[JsonSerializable(typeof(ProvideSampleMessage))]
[JsonSerializable(typeof(EncodeCompleteMessage))]
[JsonSerializable(typeof(PreviewEncoderStart))]
[JsonSerializable(typeof(PreviewEncoderFrame))]
[JsonSerializable(typeof(PreviewEncodedPacket))]
[JsonSerializable(typeof(PreviewDecoderStart))]
[JsonSerializable(typeof(PreviewDecoderPacket))]
[JsonSerializable(typeof(PreviewDecodedPacket))]
// Codec queries
[JsonSerializable(typeof(QueryCodecsRequest))]
[JsonSerializable(typeof(QueryCodecsResponse))]
[JsonSerializable(typeof(QueryPixelFormatsRequest))]
[JsonSerializable(typeof(QueryPixelFormatsResponse))]
[JsonSerializable(typeof(QuerySampleRatesRequest))]
[JsonSerializable(typeof(QuerySampleRatesResponse))]
[JsonSerializable(typeof(QueryAudioFormatsRequest))]
[JsonSerializable(typeof(QueryAudioFormatsResponse))]
[JsonSerializable(typeof(QueryEncoderOptionsRequest))]
[JsonSerializable(typeof(QueryEncoderOptionsResponse))]
// HTML pages
[JsonSerializable(typeof(HtmlOpenPageRequest))]
[JsonSerializable(typeof(HtmlOpenPageResponse))]
[JsonSerializable(typeof(HtmlRenderFrameRequest))]
[JsonSerializable(typeof(HtmlRenderFrameResponse))]
[JsonSerializable(typeof(HtmlClosePageRequest))]
[JsonSerializable(typeof(HtmlMeasureClipsRequest))]
[JsonSerializable(typeof(HtmlMeasureClipsResponse))]
[JsonSerializable(typeof(HtmlQueryPageRequest))]
[JsonSerializable(typeof(HtmlQueryPageResponse))]
[JsonSerializable(typeof(HtmlWorkerInfoResponse))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal partial class IpcJsonContext : JsonSerializerContext;
