namespace Laveyana.AI.Abstractions;

/// <summary>Common request contract for in-process and service-based clients.</summary>
/// <remarks>
/// Expected AI failures use AiException; transport implementations may expose
/// additional transport failures. Unexpected in-process exceptions may represent
/// provider or runtime implementation defects; do not expose their raw details.
/// Caller-requested cancellation is represented by OperationCanceledException.
/// </remarks>
public interface IAiClient
{
    /// <summary>Lists models for the account configured in the selected provider instance.</summary>
    /// <remarks>Provider identity selects the registered instance and its account.
    /// The catalog may change between calls.</remarks>
    ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(
        string providerId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns a lazy stream. Enumerate once to dispatch one invocation.</summary>
    /// <remarks>
    /// Validation and model discovery may occur when enumeration starts.
    /// Cancelling the invocation or disposing the enumerator stops consumption;
    /// remote cancellation depends on provider capabilities. There is no automatic
    /// retry, request deduplication, or cross-invocation idempotency guarantee.
    /// Re-enumerating or reusing a RequestId may dispatch a new request.
    /// </remarks>
    IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiRequest request,
        CancellationToken cancellationToken = default);
}
