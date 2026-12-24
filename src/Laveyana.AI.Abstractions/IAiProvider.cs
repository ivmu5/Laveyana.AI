namespace Laveyana.AI.Abstractions;

/// <summary>An authorized, independently registered AI provider.</summary>
/// <remarks>
/// A provider instance is scoped to one account or local execution environment.
/// Id must be stable and unique within a runtime; comparisons are ordinal.
/// Implementations must not expose credentials or confidential response bodies through
/// the common contracts, including exception messages. Expected provider failures must
/// use AiException and an appropriate error code. Unexpected exceptions represent an
/// implementation defect and may propagate to an in-process caller; callers and service
/// hosts must not expose their unfiltered details to clients.
/// Provider instances may receive concurrent catalog and streaming calls.
/// </remarks>
public interface IAiProvider
{
    string Id { get; }

    /// <summary>Lists models accessible to this provider instance's account.</summary>
    /// <remarks>There is no account argument: account selection belongs to provider
    /// configuration. This operation must observe caller cancellation.</remarks>
    /// <exception cref="AiException">An expected provider failure.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled the operation.</exception>
    ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Streams zero or more text deltas, followed by one Completed event, then ends.</summary>
    /// <remarks>
    /// Implementations must observe cancellation, release resources when the enumerator
    /// is disposed, and never retry a dispatched request implicitly. A supplied account
    /// identifier must match the configured provider account. A supplied session identifier
    /// must be handled according to its provider-specific semantics or rejected.
    /// Do not emit Completed after cancellation or a failed operation. Provider-side
    /// timeouts are provider failures unless the caller requested cancellation.
    /// RequestId does not guarantee cross-invocation idempotency.
    /// </remarks>
    /// <exception cref="AiException">An expected provider failure.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled the operation.</exception>
    IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiRequest request,
        CancellationToken cancellationToken = default);
}
