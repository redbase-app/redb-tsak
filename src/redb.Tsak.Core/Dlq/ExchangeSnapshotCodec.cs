using System.Text;
using System.Text.Json;
using redb.Route.Abstractions;
using redb.Route.Core;
using redb.Route.Serialization;

namespace redb.Tsak.Core.Dlq;

/// <summary>Serialized form of an exchange snapshot for durable DLQ storage.</summary>
public sealed record SerializedSnapshot(
    string BodyKind,      // bytes | string | json | none
    string? BodyType,     // CLR type name when BodyKind=json
    string? BodyData,     // base64 (bytes) / literal (string) / json
    string HeadersJson,
    string PropertiesJson,
    string? AttachmentsJson, // message attachments: metadata and base64 content; null when there are none
    bool Replayable);     // false when the body could not round-trip

/// <summary>One stored message attachment of a <see cref="SerializedSnapshot"/>.</summary>
public sealed record SerializedAttachment(
    string Name,
    string? FileName,
    string ContentType,
    string? ContentId,
    IReadOnlyDictionary<string, string> Headers,
    string Data);         // base64

/// <summary>
/// Serializes an <see cref="IExchange"/> snapshot for durable storage and rehydrates it back into a
/// fresh exchange for replay. The rehydrated exchange carries no DI scope — the route tail resolves
/// redb/SQL lazily from the context provider on replay (fresh connections, cleaned up by
/// <c>ReleaseScopes</c>), so no scope needs to be reattached here.
/// <para>
/// <b>Body fidelity:</b> <c>byte[]</c> and <c>string</c> round-trip exactly; other bodies go through
/// System.Text.Json (best-effort — the exact CLR type is restored when its assembly is loadable,
/// otherwise the body comes back as a <see cref="JsonElement"/>). A body that cannot be serialized at
/// all is stored with <c>BodyKind=none</c> and <c>Replayable=false</c> — the entry stays visible but
/// is not durably replayable (§fork-2 limitation).
/// </para>
/// <para>
/// <b>Attachments:</b> the message attachments are stored with their metadata and content (base64, like a
/// <c>byte[]</c> body) and come back as byte content in their order. Their size is bounded before they get
/// here: the checkpoint the entry comes from is not taken when the attachments exceed
/// <c>RedbRoute:Attachments:MaxReplayableBytes</c>, so such an exchange leaves no entry to store.
/// </para>
/// </summary>
public static class ExchangeSnapshotCodec
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public static SerializedSnapshot Serialize(IExchange snapshot)
    {
        var msg = snapshot.In;
        var (kind, type, data, replayable) = SerializeBody(msg.Body);
        var headers = ScalarMap(msg.Headers);
        var props = ScalarMap(snapshot.Properties, skipKey: RouteCheckpoint.PropertyKey);
        return new SerializedSnapshot(kind, type, data,
            JsonSerializer.Serialize(headers, JsonOptions),
            JsonSerializer.Serialize(props, JsonOptions),
            SerializeAttachments(msg.Attachments),
            replayable);
    }

    /// <summary>Rebuilds a fresh exchange from stored data, ready for <c>IRouteContext.ReplayAsync</c>.</summary>
    public static IExchange Rehydrate(SerializedSnapshot s)
    {
        var body = DeserializeBody(s.BodyKind, s.BodyType, s.BodyData);
        var message = new Message(body);
        foreach (var (k, v) in Deserialize(s.HeadersJson))
            message.Headers[k] = v;
        foreach (var attachment in DeserializeAttachments(s.AttachmentsJson))
            message.Attachments.Add(attachment);

        var exchange = new Exchange(message);
        foreach (var (k, v) in Deserialize(s.PropertiesJson))
            exchange.Properties[k] = v;

        return exchange;
    }

    // ── body ─────────────────────────────────────────────────────────

    private static (string kind, string? type, string? data, bool replayable) SerializeBody(object? body)
    {
        switch (body)
        {
            case null:
                return ("none", null, null, true);
            case byte[] bytes:
                return ("bytes", null, Convert.ToBase64String(bytes), true);
            case string str:
                return ("string", null, str, true);
            default:
                try
                {
                    var json = JsonSerializer.Serialize(body, body.GetType(), JsonOptions);
                    return ("json", body.GetType().AssemblyQualifiedName, json, true);
                }
                catch
                {
                    // Streams, delegates, non-serializable graphs — keep the entry visible, mark not replayable.
                    return ("none", null, null, false);
                }
        }
    }

    private static object? DeserializeBody(string kind, string? type, string? data)
    {
        if (data is null) return null;
        return kind switch
        {
            "bytes" => Base64Text.Decode(data),
            "string" => data,
            "json" => DeserializeJsonBody(type, data),
            _ => null
        };
    }

    private static object? DeserializeJsonBody(string? type, string json)
    {
        // Restore the exact CLR type when its assembly is loadable; otherwise hand back a JsonElement
        // (still usable if the tail treats the body as JSON).
        if (!string.IsNullOrEmpty(type) && Type.GetType(type, throwOnError: false) is { } clr)
        {
            try { return JsonSerializer.Deserialize(json, clr, JsonOptions); }
            catch { /* fall through */ }
        }
        return JsonSerializer.Deserialize<JsonElement>(json, JsonOptions);
    }

    // ── attachments ──────────────────────────────────────────────────

    private static string? SerializeAttachments(IReadOnlyList<Attachment> attachments)
    {
        if (attachments.Count == 0) return null;
        var stored = attachments.Select(a => new SerializedAttachment(
            a.Name, a.FileName, a.ContentType, a.ContentId, a.Headers,
            Convert.ToBase64String(a.Content.ReadAllBytes()))).ToList();
        return JsonSerializer.Serialize(stored, JsonOptions);
    }

    private static IEnumerable<Attachment> DeserializeAttachments(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        var stored = JsonSerializer.Deserialize<List<SerializedAttachment>>(json, JsonOptions) ?? [];
        return stored.Select(a => new Attachment
        {
            Name = a.Name,
            FileName = a.FileName,
            ContentType = a.ContentType,
            ContentId = a.ContentId,
            Headers = a.Headers,
            Content = AttachmentContent.FromBytes(Base64Text.Decode(a.Data)),
        });
    }

    // ── headers / properties as scalar maps ──────────────────────────

    /// <summary>Keeps only JSON-friendly scalar values; complex objects are stringified.</summary>
    private static Dictionary<string, object?> ScalarMap(IDictionary<string, object?> source, string? skipKey = null)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in source)
        {
            if (k == skipKey) continue;
            result[k] = v switch
            {
                null or string or bool or int or long or double or decimal => v,
                byte[] b => Convert.ToBase64String(b),
                _ => v.ToString()
            };
        }
        return result;
    }

    private static Dictionary<string, object?> Deserialize(string json)
    {
        if (string.IsNullOrEmpty(json)) return new();
        var raw = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json, JsonOptions) ?? new();
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, e) in raw)
            result[k] = e.ValueKind switch
            {
                JsonValueKind.String => e.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),
                JsonValueKind.Null => null,
                _ => e.GetRawText()
            };
        return result;
    }
}
