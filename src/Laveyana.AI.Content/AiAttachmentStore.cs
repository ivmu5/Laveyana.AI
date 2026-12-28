using System.Security.Cryptography;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Client;
using Laveyana.AI.Security;

namespace Laveyana.AI.Content;

public sealed record AiAttachmentLimits(
    long MaximumAttachmentBytes = 32 * 1024 * 1024,
    long MaximumOwnerBytes = 64 * 1024 * 1024,
    long MaximumTotalBytes = 256 * 1024 * 1024,
    int MaximumOwnerEntries = 16,
    int MaximumEntries = 128);

/// <summary>Authenticated, bounded, disk-backed temporary attachment spool.
/// The store directory must be dedicated and inside a trusted app-private parent.
/// Uploads and files are deliberately ephemeral: startup removes this store's stale files.
/// No provider, client, or user-supplied filename is interpreted as a filesystem path.</summary>
public sealed class AiAttachmentStore : IDisposable
{
    public const int MaximumChunkBytes = AiAttachmentWireProtocol.MaximumChunkBytes;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly AiServiceAccessControl _access;
    private readonly HashSet<string> _allowedClients;
    private readonly AiAttachmentLimits _limits;
    private readonly string _directory;
    private readonly FileStream _writerLock;
    private bool _disposed;
    private int _activeScopes;

    public AiAttachmentStore(string directory, AiServiceAccessControl access,
        IEnumerable<string> allowedClientIds, AiAttachmentLimits? limits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _access = access ?? throw new ArgumentNullException(nameof(access));
        ArgumentNullException.ThrowIfNull(allowedClientIds);
        _allowedClients = new(allowedClientIds, StringComparer.Ordinal);
        if (_allowedClients.Any(id => _access.FindClient(id) is null))
            throw new ArgumentException("File grants must target explicitly registered clients.", nameof(allowedClientIds));
        _limits = limits ?? new();
        if (_limits.MaximumAttachmentBytes <= 0 ||
            _limits.MaximumAttachmentBytes > _limits.MaximumOwnerBytes ||
            _limits.MaximumOwnerBytes > _limits.MaximumTotalBytes ||
            _limits.MaximumTotalBytes > 1024L * 1024 * 1024 ||
            _limits.MaximumOwnerEntries <= 0 || _limits.MaximumOwnerEntries > AiAttachmentWireProtocol.MaximumEntriesPerOwner ||
            _limits.MaximumOwnerEntries > _limits.MaximumEntries ||
            _limits.MaximumEntries > 1024)
            throw new ArgumentOutOfRangeException(nameof(limits));

        _directory = Path.GetFullPath(directory);
        AiOwnerOnlyDirectory.Ensure(_directory);
        var lockPath = Path.Combine(_directory, ".writer");
        if (!File.Exists(lockPath))
        {
            try { AiOwnerOnlyFile.WriteNew(lockPath, [1]); }
            catch (IOException) when (File.Exists(lockPath)) { }
        }
        // Validate the marker without accepting a link, then acquire exclusive ownership.
        var marker = AiOwnerOnlyFile.ReadIfPresent(lockPath, 1);
        if (marker is not [1]) throw new InvalidDataException("Invalid attachment store lock.");
        _writerLock = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            foreach (var path in Directory.EnumerateFiles(_directory, "attachment-*.bin"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (name.Length != 43 || !Guid.TryParseExact(name[11..], "N", out _) ||
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Unexpected file in dedicated attachment spool.");
                File.Delete(path);
            }
            // AiOwnerOnlyFile may strand an empty staging file if the process was killed.
            foreach (var path in Directory.EnumerateFiles(_directory, ".credential-*.tmp"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (name.Length != 44 || !Guid.TryParseExact(name[12..], "N", out _) ||
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Unexpected staging file in dedicated attachment spool.");
                File.Delete(path);
            }
        }
        catch { _writerLock.Dispose(); throw; }
    }

    /// <summary>Bind only an actual authenticated registration from this access-control instance.</summary>
    public IAiAttachmentClient Bind(AiServiceClientRegistration owner)
    {
        lock (_gate)
        {
            Verify(owner);
            return new BoundClient(this, owner);
        }
    }

    internal BoundClient BindInternal(AiServiceClientRegistration owner) => (BoundClient)Bind(owner);

    private string Verify(AiServiceClientRegistration owner)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (owner is null || !ReferenceEquals(_access.FindClient(owner.Credential.ClientId), owner) ||
            !_allowedClients.Contains(owner.Credential.ClientId))
            throw Denied();
        return owner.Credential.GetOwnershipBinding();
    }

    private Entry Find(AiServiceClientRegistration owner, Guid id)
    {
        var binding = Verify(owner);
        if (!_entries.TryGetValue(id, out var entry) || entry.Owner != binding)
            throw Denied();
        return entry;
    }

    private AiAttachmentUpload Begin(AiServiceClientRegistration owner, AiAttachmentUploadRequest request)
    {
        lock (_gate)
        {
            var binding = Verify(owner);
            request = ValidateMetadata(request);
            if (request.Length > _limits.MaximumAttachmentBytes ||
                _entries.Count >= _limits.MaximumEntries ||
                _entries.Values.Sum(e => e.Request.Length) > _limits.MaximumTotalBytes - request.Length ||
                _entries.Values.Count(e => e.Owner == binding) >= _limits.MaximumOwnerEntries ||
                _entries.Values.Where(e => e.Owner == binding).Sum(e => e.Request.Length) > _limits.MaximumOwnerBytes - request.Length)
                throw Limit("Attachment storage quota exceeded.");
            var id = Guid.NewGuid();
            var path = Path.Combine(_directory, $"attachment-{id:N}.bin");
            AiOwnerOnlyFile.WriteNew(path, []);
            var entry = new Entry(id, binding, request, path);
            _entries.Add(id, entry);
            return entry.Upload;
        }
    }

    private static AiAttachmentUploadRequest ValidateMetadata(AiAttachmentUploadRequest request)
    {
        if (!AiAttachmentWireProtocol.IsValidMetadata(request))
            throw Invalid("Invalid attachment metadata.");
        return request with { Sha256 = request.Sha256.ToUpperInvariant(), MediaType = request.MediaType.ToLowerInvariant() };
    }

    private AiAttachmentUpload Upload(AiServiceClientRegistration owner, Guid id)
    {
        lock (_gate)
        {
            var e = Find(owner, id);
            if (e.Committed || e.Faulted) throw Invalid("Attachment upload is not resumable.");
            return e.Upload;
        }
    }

    private AiAttachmentUpload Write(AiServiceClientRegistration owner, Guid id, long offset, ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            var entry = Find(owner, id);
            if (entry.Committed || entry.Faulted || offset != entry.Offset || bytes.Length is < 1 or > MaximumChunkBytes ||
                bytes.Length > entry.Request.Length - entry.Offset)
                throw Invalid("Invalid attachment chunk or offset.");
            try
            {
                using var file = new FileStream(entry.Path, FileMode.Open, FileAccess.Write, FileShare.None);
                if (file.Length != offset) throw new InvalidDataException("Attachment spool length mismatch.");
                file.Position = offset;
                file.Write(bytes);
                file.Flush();
                entry.Hash.AppendData(bytes);
                entry.Offset += bytes.Length;
                return entry.Upload;
            }
            catch
            {
                // In an ambiguous local write failure this upload may not be resumed.
                entry.Faulted = true;
                Remove(entry);
                throw;
            }
        }
    }

    private AiAttachment Complete(AiServiceClientRegistration owner, Guid id)
    {
        lock (_gate)
        {
            var entry = Find(owner, id);
            // Completion is idempotent for a known already committed ID.
            if (entry.Committed) return entry.Attachment;
            if (entry.Faulted) throw Invalid("Attachment upload is not resumable.");
            if (entry.Offset != entry.Request.Length) throw Invalid("Attachment upload is incomplete.");
            var actual = Convert.ToHexString(entry.Hash.GetHashAndReset());
            if (!StringComparer.Ordinal.Equals(actual, entry.Request.Sha256))
            {
                entry.Faulted = true;
                Remove(entry);
                throw Invalid("Attachment SHA-256 verification failed.");
            }
            entry.Committed = true;
            entry.Hash.Dispose();
            return entry.Attachment;
        }
    }

    private AiAttachment Metadata(AiServiceClientRegistration owner, Guid id)
    {
        lock (_gate) return Committed(owner, id).Attachment;
    }

    private Entry Committed(AiServiceClientRegistration owner, Guid id)
    {
        var e = Find(owner, id);
        if (!e.Committed) throw Invalid("Attachment upload is incomplete.");
        return e;
    }

    private AiAttachmentChunk Read(AiServiceClientRegistration owner, Guid id, long offset, int maximumBytes)
    {
        lock (_gate)
        {
            var e = Committed(owner, id);
            if (offset < 0 || offset > e.Request.Length || maximumBytes is < 1 or > MaximumChunkBytes)
                throw Invalid("Invalid attachment read cursor or chunk size.");
            var count = (int)Math.Min(maximumBytes, e.Request.Length - offset);
            var buffer = new byte[count];
            using var stream = Open(e);
            stream.Position = offset;
            stream.ReadExactly(buffer);
            return new(offset, buffer, offset + count == e.Request.Length);
        }
    }

    private static FileStream Open(Entry e)
    {
        var stream = new FileStream(e.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length == e.Request.Length) return stream;
        stream.Dispose();
        throw new InvalidDataException("Attachment spool length mismatch.");
    }

    private T[] List<T>(AiServiceClientRegistration owner, bool committed, Func<Entry, T> selector)
    {
        lock (_gate)
        {
            var binding = Verify(owner);
            return _entries.Values.Where(e => e.Owner == binding && e.Committed == committed)
                .Select(selector).ToArray();
        }
    }

    private void Delete(AiServiceClientRegistration owner, Guid id)
    {
        lock (_gate)
        {
            var e = Find(owner, id);
            if (e.Pins != 0) throw Limit("Attachment is in use.");
            Remove(e);
        }
    }

    private void Remove(Entry e)
    {
        // Keep reservation if deletion fails; never make quota available for an orphaned file.
        File.Delete(e.Path);
        _entries.Remove(e.Id);
        e.Hash.Dispose();
    }

    internal PinnedInputs Pin(AiServiceClientRegistration owner, IEnumerable<Guid> ids)
    {
        lock (_gate)
        {
            Verify(owner);
            var entries = ids.Distinct().Select(id => Committed(owner, id)).ToDictionary(e => e.Id);
            foreach (var e in entries.Values) e.Pins++;
            _activeScopes++;
            return new PinnedInputs(this, owner, entries);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_activeScopes != 0)
                throw new InvalidOperationException("Dispose active rich invocations before closing the attachment store.");
            _disposed = true;
            try
            {
                foreach (var e in _entries.Values)
                {
                    e.Hash.Dispose();
                    File.Delete(e.Path);
                }
                _entries.Clear();
            }
            finally { _writerLock.Dispose(); }
        }
    }

    internal sealed class PinnedInputs : IDisposable
    {
        private readonly AiAttachmentStore _store;
        private readonly AiServiceClientRegistration _owner;
        private readonly Dictionary<Guid, Entry> _inputs;
        private readonly List<Stream> _opened = [];
        private bool _closed;
        internal PinnedInputs(AiAttachmentStore store, AiServiceClientRegistration owner, Dictionary<Guid, Entry> inputs)
        { _store = store; _owner = owner; _inputs = inputs; }

        public AiAttachment Get(Guid id)
        {
            lock (_store._gate) return FindInput(id).Attachment;
        }

        public Stream OpenInput(Guid id)
        {
            lock (_store._gate)
            {
                var e = FindInput(id);
                // Bound concurrent file handles even for an incorrectly implemented provider.
                if (_opened.Count >= 128) throw Limit("Provider attachment handle limit reached.");
                var stream = Open(e);
                _opened.Add(stream);
                return stream;
            }
        }

        private Entry FindInput(Guid id)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _store.Verify(_owner);
            return _inputs.TryGetValue(id, out var e) ? e : throw Denied();
        }

        public void Dispose()
        {
            lock (_store._gate)
            {
                if (_closed) return;
                _closed = true;
                try { foreach (var stream in _opened) stream.Dispose(); }
                finally { foreach (var e in _inputs.Values) e.Pins--; _store._activeScopes--; }
            }
        }
    }

    internal sealed class BoundClient(AiAttachmentStore store, AiServiceClientRegistration owner) : IAiAttachmentClient
    {
        public ValueTask<AiAttachmentUpload> BeginUploadAsync(AiAttachmentUploadRequest request, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(store.Begin(owner, request)); }
        public ValueTask<AiAttachmentUpload> GetUploadAsync(Guid id, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(store.Upload(owner, id)); }
        public ValueTask<AiAttachmentUpload> WriteChunkAsync(Guid id, long offset, ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(store.Write(owner, id, offset, bytes.Span)); }
        public ValueTask<AiAttachment> CompleteUploadAsync(Guid id, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(store.Complete(owner, id)); }
        public ValueTask<AiAttachment> GetAttachmentAsync(Guid id, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(store.Metadata(owner, id)); }
        public ValueTask<AiAttachmentChunk> ReadChunkAsync(Guid id, long offset, int maximumBytes, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(store.Read(owner, id, offset, maximumBytes)); }
        public ValueTask<IReadOnlyList<AiAttachmentUpload>> ListUploadsAsync(CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); return ValueTask.FromResult<IReadOnlyList<AiAttachmentUpload>>(store.List(owner, false, e => e.Upload)); }
        public ValueTask<IReadOnlyList<AiAttachment>> ListAttachmentsAsync(CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); return ValueTask.FromResult<IReadOnlyList<AiAttachment>>(store.List(owner, true, e => e.Attachment)); }
        public ValueTask DeleteAsync(Guid id, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); store.Delete(owner, id); return ValueTask.CompletedTask; }
    }

    internal sealed class Entry(Guid id, string owner, AiAttachmentUploadRequest request, string path)
    {
        public Guid Id { get; } = id;
        public string Owner { get; } = owner;
        public AiAttachmentUploadRequest Request { get; } = request;
        public string Path { get; } = path;
        public IncrementalHash Hash { get; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long Offset { get; set; }
        public bool Committed { get; set; }
        public bool Faulted { get; set; }
        public int Pins { get; set; }
        public AiAttachmentUpload Upload => new(Id, Request, Offset);
        public AiAttachment Attachment => new(Id, Request.Name, Request.MediaType, Request.Length, Request.Sha256);
    }

    private static AiException Invalid(string message) => new(AiErrorCode.InvalidRequest, message);
    private static AiException Limit(string message) => new(AiErrorCode.RateLimited, message);
    private static AiException Denied() => new(AiErrorCode.AuthorizationDenied, "The attachment is not accessible.");
}
