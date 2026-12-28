using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Laveyana.AI.Security;

/// <summary>A provisioned, per-application shared credential for the local service.</summary>
/// <remarks>The secret is copied and never exposed through properties or serialization.
/// The owner must securely provision and store it outside the IPC protocol.</remarks>
[JsonConverter(typeof(AiClientCredentialJsonConverter))]
public sealed class AiClientCredential
{
    public const int KeySize = 32;
    public const int NonceSize = 32;
    public const int ProofSize = 32;

    private static readonly byte[] ProtocolDomain = "Laveyana.AI.IPC/v2"u8.ToArray();
    private const byte ServerRole = 1;
    private const byte ClientRole = 2;

    private readonly byte[] _key;
    private readonly byte[] _identifierBytes;

    public AiClientCredential(string clientId, ReadOnlySpan<byte> key)
    {
        if (!IsValidClientId(clientId))
        {
            throw new ArgumentException("Client identifier must contain 1–128 ASCII letters, digits, dots, underscores or hyphens.", nameof(clientId));
        }

        if (key.Length != KeySize)
        {
            throw new ArgumentException("A 32-byte secret is required.", nameof(key));
        }

        ClientId = clientId;
        _identifierBytes = Encoding.ASCII.GetBytes(clientId);
        _key = key.ToArray();
    }

    public string ClientId { get; }

    /// <summary>A stable, domain-separated ownership binding for durable local records.</summary>
    /// <remarks>Never use this value for authentication. Rotating the client secret changes
    /// the binding and deliberately prevents automatic adoption of the previous owner's records.</remarks>
    public string GetOwnershipBinding()
    {
        ReadOnlySpan<byte> domain = "Laveyana.AI.Tasks/owner/v1\0"u8;
        Span<byte> transcript = stackalloc byte[domain.Length + _identifierBytes.Length];
        domain.CopyTo(transcript);
        _identifierBytes.AsSpan().CopyTo(transcript[domain.Length..]);
        return Convert.ToHexString(HMACSHA256.HashData(_key, transcript));
    }

    internal bool UsesSameSecret(AiClientCredential other) =>
        CryptographicOperations.FixedTimeEquals(_key, other._key);

    public static bool IsValidClientId(string? identifier) =>
        identifier is { Length: > 0 and <= 128 } &&
        identifier.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    public byte[] CreateServerProof(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce) =>
        CreateProof(ServerRole, clientNonce, serverNonce);

    public byte[] CreateClientProof(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce) =>
        CreateProof(ClientRole, clientNonce, serverNonce);

    public bool VerifyServerProof(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> proof) =>
        VerifyProof(ServerRole, clientNonce, serverNonce, proof);

    public bool VerifyClientProof(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> proof) =>
        VerifyProof(ClientRole, clientNonce, serverNonce, proof);

    private bool VerifyProof(byte role, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce, ReadOnlySpan<byte> proof)
    {
        if (proof.Length != ProofSize || clientNonce.Length != NonceSize || serverNonce.Length != NonceSize)
        {
            return false;
        }

        var expected = CreateProof(role, clientNonce, serverNonce);
        return CryptographicOperations.FixedTimeEquals(proof, expected);
    }

    private byte[] CreateProof(byte role, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce)
    {
        if (clientNonce.Length != NonceSize || serverNonce.Length != NonceSize)
        {
            throw new ArgumentException("Authentication nonces must be 32 bytes.");
        }

        // Canonical domain, role, length-prefixed identity and both fixed-size nonces.
        // A server proof cannot be substituted for a client proof.
        Span<byte> transcript = stackalloc byte[ProtocolDomain.Length + 1 + sizeof(ushort) +
            _identifierBytes.Length + 2 * NonceSize];
        ProtocolDomain.AsSpan().CopyTo(transcript);
        var offset = ProtocolDomain.Length;
        transcript[offset++] = role;
        BinaryPrimitives.WriteUInt16BigEndian(transcript[offset..], (ushort)_identifierBytes.Length);
        offset += sizeof(ushort);
        _identifierBytes.AsSpan().CopyTo(transcript[offset..]);
        offset += _identifierBytes.Length;
        clientNonce.CopyTo(transcript[offset..]);
        offset += NonceSize;
        serverNonce.CopyTo(transcript[offset..]);
        return HMACSHA256.HashData(_key, transcript);
    }
}

/// <summary>Forbids accidental serialization of an in-memory credential.</summary>
internal sealed class AiClientCredentialJsonConverter : JsonConverter<AiClientCredential>
{
    public AiClientCredentialJsonConverter() { }

    public override AiClientCredential Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("Client credentials must be loaded through their protected credential store.");

    public override void Write(Utf8JsonWriter writer, AiClientCredential value, JsonSerializerOptions options) =>
        throw new NotSupportedException("Client credentials cannot be serialized.");
}
