using System.Text;
using System.Text.Json;

namespace Laveyana.AI.Abstractions;

/// <summary>Transport-independent event shape checks. Provider invocation policy and
/// sequence validation are separate from this structural validation.</summary>
public static class AiRichWireProtocol
{
    public const int MaximumTextCharacters = 128 * 1024;
    public const int MaximumJsonBytes = 16 * 1024;

    public static bool IsValidEvent(AiRichStreamEvent? item)
    {
        if (item is null) return false;
        return item.Kind switch
        {
            AiRichEventKind.TextDelta => item.Text is { Length: <= MaximumTextCharacters } text &&
                IsValidUnicode(text) && item == new AiRichStreamEvent(AiRichEventKind.TextDelta, Text: text),
            AiRichEventKind.Attachment => item.Attachment is { } attachment &&
                item == new AiRichStreamEvent(AiRichEventKind.Attachment, Attachment: attachment) &&
                AiAttachmentWireProtocol.IsValidResult(new(AiAttachmentOperation.GetAttachment, attachment.Id),
                    new(Attachment: attachment)),
            AiRichEventKind.ToolCall => item.ToolCall is { } call &&
                item == new AiRichStreamEvent(AiRichEventKind.ToolCall, ToolCall: call) &&
                IsValidIdentifier(call.Id) && call.Name is { Length: > 0 and <= 64 } &&
                call.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') &&
                IsValidJson(call.ArgumentsJson, requireObject: true),
            AiRichEventKind.Completed => item == new AiRichStreamEvent(AiRichEventKind.Completed),
            _ => false
        };
    }

    /// <summary>Split only text deltas into bounded UTF-16 strings, preserving Unicode
    /// scalar boundaries and empty deltas. A transport must additionally enforce its byte limit.</summary>
    public static IEnumerable<AiRichStreamEvent> SplitTextDelta(AiRichStreamEvent item, int maximumCharacters)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumCharacters, 2);
        if (!IsValidEvent(item))
            throw new AiException(AiErrorCode.ProviderProtocolViolation, "Invalid rich event.");
        if (item.Kind != AiRichEventKind.TextDelta || item.Text!.Length <= maximumCharacters)
        {
            yield return item;
            yield break;
        }
        var text = item.Text!;
        for (var offset = 0; offset < text.Length;)
        {
            var count = Math.Min(maximumCharacters, text.Length - offset);
            if (offset + count < text.Length && char.IsHighSurrogate(text[offset + count - 1])) count--;
            yield return item with { Text = text.Substring(offset, count) };
            offset += count;
        }
    }

    private static bool IsValidIdentifier(string? value) => value is { Length: > 0 and <= 256 } &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl) && IsValidUnicode(value);

    /// <summary>Checks that a .NET string can be represented losslessly in UTF-8.</summary>
    public static bool IsValidUnicode(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsSurrogate(value[i])) continue;
            if (i + 1 >= value.Length || !char.IsSurrogatePair(value[i], value[i + 1])) return false;
            i++;
        }
        return true;
    }

    /// <summary>Bounded JSON shape with unique object keys and valid Unicode.</summary>
    public static bool IsValidJson(string? value, bool requireObject)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumJsonBytes ||
            !IsValidUnicode(value) || Encoding.UTF8.GetByteCount(value) > MaximumJsonBytes) return false;
        try
        {
            using var json = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 32 });
            return (!requireObject || json.RootElement.ValueKind == JsonValueKind.Object) && NoDuplicateKeys(json.RootElement);
        }
        // Unpaired escaped UTF-16 can fail while reading a JSON property name.
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static bool NoDuplicateKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            return element.EnumerateObject().All(property => names.Add(property.Name) && NoDuplicateKeys(property.Value));
        }
        if (element.ValueKind == JsonValueKind.Array) return element.EnumerateArray().All(NoDuplicateKeys);
        return element.ValueKind != JsonValueKind.String || IsValidUnicode(element.GetString()!);
    }
}
