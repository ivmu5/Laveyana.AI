using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Android.App;

/// <summary>Local deterministic provider. Enabling it is an explicit host configuration choice.</summary>
internal sealed class DiagnosticFixtureProvider : IAiProvider
{
    public const string ProviderId = "diagnostic.fixture";
    public const string ModelId = "diagnostic";
    public string Id => ProviderId;

    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<AiModel>>([new(ModelId, "Local diagnostic fixture", AiCapabilities.Text | AiCapabilities.Streaming)]);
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
}
