using Laveyana.AI.Abstractions;
using Laveyana.AI.Security;

namespace Laveyana.AI.Content;

/// <summary>Scoped access to pinned inputs and newly published outputs; providers cannot
/// select another client's uploads, access host paths or fabricate output handles.</summary>
internal sealed class ProviderAttachments : IAiProviderAttachments, IAsyncDisposable
{
    private readonly AiAttachmentStore.PinnedInputs _inputs;
    private readonly IAiAttachmentClient _client;
    private readonly AiCapabilities _features;
    private readonly CancellationTokenSource _lifetime;
    private readonly SemaphoreSlim _publish = new(1, 1);
    private readonly object _gate = new();
    private readonly Dictionary<Guid, AiAttachment> _published = [];
    private readonly HashSet<Guid> _exposed = [];
    private bool _disposed;

    public ProviderAttachments(AiAttachmentStore store, AiServiceClientRegistration owner,
        IEnumerable<Guid> inputs, AiCapabilities features, CancellationToken cancellationToken)
    {
        _client = store.Bind(owner);
        _inputs = store.Pin(owner, inputs);
        _features = features;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    public AiAttachment GetInput(Guid id) => _inputs.Get(id);
    public Stream OpenInput(Guid id) => _inputs.OpenInput(id);

    public async ValueTask<AiAttachment> PublishAsync(AiAttachmentUploadRequest metadata, Stream contents,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(contents);
        var needed = metadata.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
            ? AiCapabilities.Images : AiCapabilities.Files;
        if ((_features & needed) == 0)
            throw new AiException(AiErrorCode.CapabilityNotSupported, "The output attachment capability was not requested.");
        CancellationTokenSource linked;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        }
        using (linked)
        {
            var token = linked.Token;
            await _publish.WaitAsync(token).ConfigureAwait(false);
            Guid id = Guid.Empty;
            try
            {
                token.ThrowIfCancellationRequested();
                var upload = await _client.BeginUploadAsync(metadata, token).ConfigureAwait(false);
                id = upload.Id;
                var buffer = new byte[AiAttachmentStore.MaximumChunkBytes];
                while (upload.NextOffset < metadata.Length)
                {
                    var count = await contents.ReadAsync(buffer.AsMemory(0,
                        (int)Math.Min(buffer.Length, metadata.Length - upload.NextOffset)), token).ConfigureAwait(false);
                    if (count == 0) throw new InvalidDataException("Generated attachment ended before declared length.");
                    upload = await _client.WriteChunkAsync(id, upload.NextOffset, buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                if (await contents.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
                    throw new InvalidDataException("Generated attachment exceeded declared length.");
                var result = await _client.CompleteUploadAsync(id, token).ConfigureAwait(false);
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _published.Add(id, result);
                }
                return result;
            }
            catch
            {
                if (id != Guid.Empty)
                {
                    try { await _client.DeleteAsync(id).ConfigureAwait(false); }
                    catch (AiException) { /* Already removed by verification failure. */ }
                }
                throw;
            }
            finally { _publish.Release(); }
        }
    }

    public bool MarkExposed(AiAttachment attachment)
    {
        lock (_gate)
            return !_disposed && _published.TryGetValue(attachment.Id, out var published) &&
                published == attachment && _exposed.Add(attachment.Id);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try
        {
            try { await _lifetime.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException) { }
            await _publish.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var id in _published.Keys.Where(id => !_exposed.Contains(id)))
                    await _client.DeleteAsync(id).ConfigureAwait(false);
            }
            finally { _publish.Release(); }
        }
        finally
        {
            _inputs.Dispose();
            _lifetime.Dispose();
            // The producer may still have a cancelled semaphore waiter; do not dispose
            // the semaphore until all externally initiated tasks have unwound.
        }
    }
}
