using System.Security.Cryptography;

namespace Laveyana.AI.Android.Transport;

/// <summary>Pin an APK's single current signing certificate, not a package name or a past signer alone.</summary>
public sealed class AndroidSignerPin
{
    private readonly byte[] _digest;
    public AndroidSignerPin(string sha256Hex)
    {
        ArgumentNullException.ThrowIfNull(sha256Hex);
        _digest = Convert.FromHexString(sha256Hex);
        if (_digest.Length != 32) throw new ArgumentException("A SHA-256 certificate pin is required.", nameof(sha256Hex));
    }

    public bool Matches(IReadOnlyList<byte[]>? currentSigners) => currentSigners is { Count: 1 } &&
        currentSigners[0] is { Length: > 0 } &&
        CryptographicOperations.FixedTimeEquals(_digest, SHA256.HashData(currentSigners[0]));
}
