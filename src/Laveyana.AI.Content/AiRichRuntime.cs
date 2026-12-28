using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Core;
using Laveyana.AI.Security;

namespace Laveyana.AI.Content;

/// <summary>Opt-in rich-content runtime using the same provider registry and authenticated admission.
/// This extension can be composed by an embedded host or a local service adapter. Existing
/// text-only clients cannot accidentally downgrade or dispatch rich content.</summary>
public sealed class AiRichRuntime : IAiRichClient
{
    private const AiCapabilities KnownCapabilities = AiCapabilities.Text | AiCapabilities.Streaming |
        AiCapabilities.Files | AiCapabilities.Images | AiCapabilities.Tools;
    private const int MaximumJsonBytes = 16 * 1024;
    private const int MaximumTextCharacters = 128 * 1024;
    private readonly AiProviderRegistry _registry;
    private readonly AiRuntime _runtime;
    private readonly AiServiceAccessControl _access;
    private readonly AiServiceClientRegistration _owner;
    private readonly AiAttachmentStore? _store;
    private readonly AiToolPolicy _tools;

    public AiRichRuntime(AiProviderRegistry registry, AiServiceAccessControl access,
        AiServiceClientRegistration owner, AiAttachmentStore? store = null, AiToolPolicy? tools = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _runtime = new AiRuntime(registry);
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _store = store;
        _tools = tools ?? AiToolPolicy.DenyAll;
    }

    public async IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var validated = Validate(request);
        var snapshot = validated.Request;
        // The text-shaped request is used only for the existing provider/account admission
        // policy. It is never dispatched to a provider and has no provider session ID.
        var admissionRequest = new AiRequest(snapshot.RequestId, snapshot.ProviderId, snapshot.ModelId,
            [], snapshot.AccountId);
        _access.AuthorizeStream(_owner, admissionRequest, cancellationToken);
        var registered = _registry.GetProvider(snapshot.ProviderId);
        if (registered is IAiAccountBoundProvider bound &&
            !StringComparer.Ordinal.Equals(bound.AccountId, snapshot.AccountId))
            throw new AiException(AiErrorCode.AuthorizationDenied, "The request account binding does not match.");
        if (registered is not IAiRichProvider provider ||
            (provider.RichCapabilities & validated.Required) != validated.Required)
            throw Unsupported();

        var fileFeatures = validated.Required & (AiCapabilities.Files | AiCapabilities.Images);
        if (fileFeatures != AiCapabilities.None && _store is null) throw Unsupported();
        using var admission = await _access.AcquireStreamAsync(_owner, admissionRequest, cancellationToken).ConfigureAwait(false);
        // Pin after bounded admission but before provider dispatch, so another operation cannot delete input files.
        await using var attachments = fileFeatures != AiCapabilities.None
            ? new ProviderAttachments(_store!, _owner, validated.Attachments.Keys, fileFeatures, cancellationToken)
            : null;
        if (attachments is not null)
        {
            foreach (var (id, kind) in validated.Attachments)
                if (kind == AiContentKind.Image &&
                    !attachments.GetInput(id).MediaType.StartsWith("image/", StringComparison.Ordinal))
                    throw Invalid("An image part needs image media type metadata.");
        }

        var models = await _runtime.GetModelsAsync(snapshot.ProviderId, cancellationToken).ConfigureAwait(false);
        var model = models.FirstOrDefault(m => StringComparer.Ordinal.Equals(m.Id, snapshot.ModelId)) ??
            throw new AiException(AiErrorCode.ModelNotFound, "The requested model is not available.");
        if ((model.Capabilities & validated.Required) != validated.Required) throw Unsupported();
        var events = provider.StreamRichAsync(snapshot, attachments is null ? DeniedAttachments.Instance : attachments, cancellationToken)
            ?? throw Protocol();
        var completed = false;
        long outputCharacters = 0;
        var toolCount = 0;
        await foreach (var item in events.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (completed || item is null) throw Protocol();
            switch (item.Kind)
            {
                case AiRichEventKind.TextDelta when item.Text is not null &&
                    item == new AiRichStreamEvent(AiRichEventKind.TextDelta, Text: item.Text):
                    outputCharacters += item.Text.Length;
                    if (item.Text.Length > MaximumTextCharacters || outputCharacters > 1024 * 1024) throw Protocol();
                    yield return item;
                    break;
                case AiRichEventKind.Attachment when item.Attachment is not null &&
                    item == new AiRichStreamEvent(AiRichEventKind.Attachment, Attachment: item.Attachment):
                    if (attachments is null || !attachments.MarkExposed(item.Attachment)) throw Protocol();
                    yield return item;
                    break;
                case AiRichEventKind.ToolCall when item.ToolCall is { } call &&
                    item == new AiRichStreamEvent(AiRichEventKind.ToolCall, ToolCall: call):
                    if (++toolCount > 128 || !ValidCall(call, validated.ToolNames) || !validated.CallIds.Add(call.Id))
                        throw Protocol();
                    yield return item;
                    break;
                case AiRichEventKind.Completed when item == new AiRichStreamEvent(AiRichEventKind.Completed):
                    completed = true;
                    break;
                default:
                    throw Protocol();
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!completed) throw Protocol();
        yield return new(AiRichEventKind.Completed);
    }

    private ValidatedRequest Validate(AiRichRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty || !Identifier(request.ProviderId) ||
            !Identifier(request.ModelId) || (request.AccountId is not null && !Identifier(request.AccountId)) ||
            request.Messages is not { Count: > 0 and <= 128 })
            throw Invalid("Invalid rich request.");
        if ((request.RequiredCapabilities & ~KnownCapabilities) != 0) throw Unsupported();

        var required = request.RequiredCapabilities | AiCapabilities.Text | AiCapabilities.Streaming;
        if (request.Tools is { Count: > 16 }) throw Invalid("Too many tool declarations.");
        var definitions = request.Tools?.ToArray() ?? [];
        var toolNames = new HashSet<string>(StringComparer.Ordinal);
        var schemaBytes = 0;
        foreach (var tool in definitions)
        {
            if (tool is null || !AiToolPolicy.ValidName(tool.Name) || tool.Description is null ||
                tool.Description.Length > 1024 || !ValidJson(tool.InputSchemaJson, requireObject: true) ||
                !toolNames.Add(tool.Name))
                throw Invalid("Invalid or duplicate tool declaration.");
            schemaBytes += Encoding.UTF8.GetByteCount(tool.InputSchemaJson);
            if (schemaBytes > 64 * 1024) throw Invalid("Tool declaration size limit exceeded.");
            if (!_tools.Allows(request.ProviderId, tool.Name))
                throw new AiException(AiErrorCode.AuthorizationDenied, "The tool is not allowed.");
        }
        if (toolNames.Count > 0) required |= AiCapabilities.Tools;
        if ((required & AiCapabilities.Tools) != 0 && toolNames.Count == 0)
            throw Invalid("Tool capability requires explicitly allowed tool declarations.");

        var attachmentIds = new Dictionary<Guid, AiContentKind>();
        var callIds = new HashSet<string>(StringComparer.Ordinal);
        var unanswered = new HashSet<string>(StringComparer.Ordinal);
        var messages = new List<AiRichMessage>();
        long characters = 0;
        var partCount = 0;
        foreach (var message in request.Messages)
        {
            if (message is null || !Enum.IsDefined(message.Role) || message.Parts is not { Count: > 0 and <= 32 })
                throw Invalid("Invalid rich message.");
            var parts = message.Parts.ToArray();
            foreach (var part in parts)
            {
                if (++partCount > 256 || part is null) throw Invalid("Invalid content part count.");
                switch (part.Kind)
                {
                    case AiContentKind.Text when message.Role != AiRole.Tool && part.Text is not null &&
                        part == new AiContentPart(AiContentKind.Text, Text: part.Text):
                        characters += part.Text.Length;
                        break;
                    case AiContentKind.File or AiContentKind.Image when message.Role == AiRole.User &&
                        part.AttachmentId is { } id && id != Guid.Empty &&
                        part == new AiContentPart(part.Kind, AttachmentId: id):
                        if (attachmentIds.TryGetValue(id, out var previous) && previous != part.Kind)
                            throw Invalid("An attachment must have one content kind per invocation.");
                        attachmentIds[id] = part.Kind;
                        if (attachmentIds.Count > 8) throw Invalid("Too many input attachments.");
                        required |= part.Kind == AiContentKind.Image ? AiCapabilities.Images : AiCapabilities.Files;
                        break;
                    case AiContentKind.ToolCall when message.Role == AiRole.Assistant && part.ToolCall is { } call &&
                        part == new AiContentPart(part.Kind, ToolCall: call) && ValidCall(call, toolNames) &&
                        callIds.Add(call.Id):
                        unanswered.Add(call.Id);
                        characters += call.ArgumentsJson.Length;
                        required |= AiCapabilities.Tools;
                        break;
                    case AiContentKind.ToolResult when message.Role == AiRole.Tool && part.ToolResult is { } result &&
                        part == new AiContentPart(part.Kind, ToolResult: result) &&
                        Identifier(result.CallId) && unanswered.Remove(result.CallId) &&
                        ValidJson(result.ResultJson, requireObject: false):
                        characters += result.ResultJson.Length;
                        required |= AiCapabilities.Tools;
                        break;
                    default:
                        throw Invalid("Invalid rich content or tool history.");
                }
                if (characters > MaximumTextCharacters) throw Invalid("Rich message text limit exceeded.");
            }
            messages.Add(message with { Parts = Array.AsReadOnly(parts) });
        }
        if (unanswered.Count != 0) throw Invalid("Historical tool calls must have explicit results before inference.");
        return new(request with { Messages = messages.AsReadOnly(), Tools = Array.AsReadOnly(definitions),
            RequiredCapabilities = required }, required, attachmentIds, toolNames, callIds);
    }

    private static bool Identifier(string? id) => id is { Length: > 0 and <= 256 } &&
        !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl);
    private static bool ValidCall(AiToolCall call, HashSet<string> allowed) =>
        Identifier(call.Id) && AiToolPolicy.ValidName(call.Name) && allowed.Contains(call.Name) &&
        ValidJson(call.ArgumentsJson, requireObject: true);

    private static bool ValidJson(string? value, bool requireObject)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumJsonBytes ||
            Encoding.UTF8.GetByteCount(value) > MaximumJsonBytes) return false;
        try
        {
            using var json = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 32 });
            return (!requireObject || json.RootElement.ValueKind == JsonValueKind.Object) && NoDuplicateKeys(json.RootElement);
        }
        catch (JsonException) { return false; }
    }

    private static bool NoDuplicateKeys(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            return element.EnumerateObject().All(property => names.Add(property.Name) && NoDuplicateKeys(property.Value));
        }
        return element.ValueKind != JsonValueKind.Array || element.EnumerateArray().All(NoDuplicateKeys);
    }

    private sealed record ValidatedRequest(AiRichRequest Request, AiCapabilities Required,
        Dictionary<Guid, AiContentKind> Attachments, HashSet<string> ToolNames, HashSet<string> CallIds);

    private static AiException Invalid(string message) => new(AiErrorCode.InvalidRequest, message);
    private static AiException Protocol() => new(AiErrorCode.ProviderProtocolViolation, "Invalid rich provider event.");
    private static AiException Unsupported() => new(AiErrorCode.CapabilityNotSupported, "The requested rich capability is unavailable.");

    private sealed class DeniedAttachments : IAiProviderAttachments
    {
        public static DeniedAttachments Instance { get; } = new();
        public AiAttachment GetInput(Guid id) => throw Unsupported();
        public Stream OpenInput(Guid id) => throw Unsupported();
        public ValueTask<AiAttachment> PublishAsync(AiAttachmentUploadRequest metadata, Stream contents, CancellationToken token = default)
            => throw Unsupported();
    }
}
