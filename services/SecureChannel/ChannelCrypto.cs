using System.Security.Cryptography;

namespace SecureChannel;

/// <summary>Криптографические операции канала.</summary>
public static class ChannelCrypto
{
    /// <summary>Размер ключа AES в байтах.</summary>
    public const int KeySize = 32;
    /// <summary>Размер вектора инициализации в байтах.</summary>
    public const int IvSize = 12;
    /// <summary>Размер тега аутентификации в байтах.</summary>
    public const int TagSize = 16;

    /// <summary>Создаёт ключ подписи ECDSA на кривой P-256.</summary>
    /// <returns>Ключ подписи.</returns>
    public static ECDsa CreateSigningKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>Создаёт ключ ECDH для одного соединения.</summary>
    /// <returns>Временный ключ P-256.</returns>
    public static ECDiffieHellman CreateEphemeralKey() =>
        ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>Вычисляет общий секрет ECDH.</summary>
    /// <param name="local">Локальная пара ключей.</param>
    /// <param name="peerSpki">Открытый ключ второй стороны в формате SPKI.</param>
    /// <returns>Общий секрет.</returns>
    public static byte[] Agree(ECDiffieHellman local, ReadOnlySpan<byte> peerSpki)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerSpki, out int consumed);
        if (consumed != peerSpki.Length ||
            peer.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            throw new CryptographicException("Expected one P-256 public key.");

        return local.DeriveRawSecretAgreement(peer.PublicKey);
    }

    /// <summary>Создаёт шифр AES-256-GCM.</summary>
    /// <param name="key">Ключ длиной 32 байта.</param>
    /// <returns>Экземпляр шифра.</returns>
    public static AesGcm CreateCipher(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeySize)
            throw new CryptographicException("AES-256 requires a 32-byte key.");
        return new AesGcm(key, TagSize);
    }
}
