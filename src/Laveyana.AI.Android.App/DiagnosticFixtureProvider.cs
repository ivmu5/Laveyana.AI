using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Android.App;

/// <summary>Local deterministic provider. Enabling it is an explicit host configuration choice.</summary>
internal sealed class DiagnosticFixtureProvider : IAiRichProvider
{
    public const string ProviderId = "diagnostic.fixture";
    public const string ModelId = "diagnostic";
    public const string ToolName = "diagnostic_echo";
    public string Id => ProviderId;
    public AiCapabilities RichCapabilities => AiCapabilities.Text | AiCapabilities.Streaming | AiCapabilities.Files | AiCapabilities.Images | AiCapabilities.Tools;

    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<AiModel>>([new(ModelId, "Local diagnostic fixture", RichCapabilities)]);
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Messages.LastOrDefault()?.Text == "wait")
        {
            yield return new(AiStreamEventKind.TextDelta, "waiting");
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
        }
        yield return new(AiStreamEventKind.TextDelta, "diagnostic");
        await Task.Delay(20, cancellationToken);
        yield return new(AiStreamEventKind.TextDelta, ":ok");
        yield return new(AiStreamEventKind.Completed);
    }

    public async IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request,
        IAiProviderAttachments attachments, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        yield return new(AiRichEventKind.TextDelta, "diagnostic:rich");
        // Publish a copy only through invocation-scoped handles. Host paths and other owners' files
        // are never available to a provider. The fixture does not attempt to analyze media.
        foreach (var id in request.Messages.SelectMany(message => message.Parts)
                     .Where(part => part.Kind is AiContentKind.File or AiContentKind.Image)
                     .Select(part => part.AttachmentId!.Value).Distinct())
        {
            var input = attachments.GetInput(id);
            await using var stream = attachments.OpenInput(id);
            var output = await attachments.PublishAsync(new(input.Name, input.MediaType, input.Length, input.Sha256),
                stream, cancellationToken).ConfigureAwait(false);
            yield return new(AiRichEventKind.Attachment, Attachment: output);
        }
        if (request.Tools?.Any(tool => tool.Name == ToolName) == true &&
            !request.Messages.SelectMany(message => message.Parts).Any(part => part.Kind == AiContentKind.ToolResult))
        {
            // Return synthetic tool-call data only; no code or external action is executed.
            yield return new(AiRichEventKind.ToolCall, ToolCall: new($"fixture_{request.RequestId:N}", ToolName, "{\"value\":\"fixture\"}"));
        }
        cancellationToken.ThrowIfCancellationRequested();
        yield return new(AiRichEventKind.Completed);
    }
}
