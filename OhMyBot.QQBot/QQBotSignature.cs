using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace OhMyBot.QQBot;

/// <summary>QQ's Ed25519 signature over UTF-8 timestamp followed by the unchanged request body.</summary>
public sealed class QQBotSignature
{
    private readonly Ed25519PrivateKeyParameters _privateKey;
    private readonly Ed25519PublicKeyParameters _publicKey;

    public QQBotSignature(string appSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appSecret);
        var secret = Encoding.UTF8.GetBytes(appSecret);
        var seed = new byte[32];
        try
        {
            for (var i = 0; i < seed.Length; i++) seed[i] = secret[i % secret.Length];
            _privateKey = new Ed25519PrivateKeyParameters(seed);
            _publicKey = _privateKey.GeneratePublicKey();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    public byte[] GetPublicKey() => _publicKey.GetEncoded();

    public string Sign(string timestamp, ReadOnlySpan<byte> body)
    {
        var data = BuildMessage(timestamp, body);
        var signer = new Ed25519Signer();
        signer.Init(forSigning: true, _privateKey);
        signer.BlockUpdate(data, 0, data.Length);
        return Convert.ToHexStringLower(signer.GenerateSignature());
    }

    public bool Verify(string timestamp, ReadOnlySpan<byte> body, string? signature)
    {
        if (string.IsNullOrEmpty(timestamp) || signature?.Length != 128) return false;
        byte[] decoded;
        try { decoded = Convert.FromHexString(signature); }
        catch (FormatException) { return false; }
        if ((decoded[63] & 224) != 0) return false;
        var data = BuildMessage(timestamp, body);
        var verifier = new Ed25519Signer();
        verifier.Init(forSigning: false, _publicKey);
        verifier.BlockUpdate(data, 0, data.Length);
        return verifier.VerifySignature(decoded);
    }

    private static byte[] BuildMessage(string timestamp, ReadOnlySpan<byte> body)
    {
        ArgumentNullException.ThrowIfNull(timestamp);
        var length = Encoding.UTF8.GetByteCount(timestamp);
        var bytes = new byte[checked(length + body.Length)];
        Encoding.UTF8.GetBytes(timestamp, bytes);
        body.CopyTo(bytes.AsSpan(length));
        return bytes;
    }
}
