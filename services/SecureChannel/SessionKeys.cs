using System.Security.Cryptography;
using System.Text;

namespace SecureChannel;

/// <summary>Ключи и векторы инициализации одного соединения.</summary>
public sealed class SessionKeys : IDisposable
{
    /// <summary>Материал обоих направлений обмена.</summary>
    private readonly byte[] _material = new byte[2 * DirectionSize];

    /// <summary>Размер ключа и вектора одного направления.</summary>
    private const int DirectionSize = ChannelCrypto.KeySize + ChannelCrypto.IvSize;

    /// <summary>Ключ отправки.</summary>
    public ReadOnlySpan<byte> SendKey => _material.AsSpan(0, ChannelCrypto.KeySize);

    /// <summary>Базовый вектор отправки.</summary>
    public ReadOnlySpan<byte> SendIv => _material.AsSpan(ChannelCrypto.KeySize, ChannelCrypto.IvSize);

    /// <summary>Ключ приёма.</summary>
    public ReadOnlySpan<byte> ReceiveKey => _material.AsSpan(DirectionSize, ChannelCrypto.KeySize);

    /// <summary>Базовый вектор приёма.</summary>
    public ReadOnlySpan<byte> ReceiveIv => _material.AsSpan(DirectionSize + ChannelCrypto.KeySize);

    /// <summary>Выводит ключи из секрета и хеша полного рукопожатия.</summary>
    /// <param name="secret">Общий секрет ECDH.</param>
    /// <param name="digest">Хеш истории обмена.</param>
    /// <param name="server">Признак серверной стороны.</param>
    internal SessionKeys(byte[] secret, byte[] digest, bool server)
    {
        Derive(secret, digest, server ? "server" : "client", _material.AsSpan(0, DirectionSize));
        Derive(secret, digest, server ? "client" : "server", _material.AsSpan(DirectionSize));
    }

    /// <summary>Выводит ключ и вектор для одного направления.</summary>
    /// <param name="secret">Общий секрет.</param>
    /// <param name="digest">Хеш рукопожатия.</param>
    /// <param name="sender">Отправитель данных.</param>
    /// <param name="output">Буфер результата.</param>
    private static void Derive(byte[] secret, byte[] digest, string sender, Span<byte> output)
    {
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, output[..ChannelCrypto.KeySize],
            digest, Encoding.ASCII.GetBytes(sender + " key"));
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, output[ChannelCrypto.KeySize..],
            digest, Encoding.ASCII.GetBytes(sender + " iv"));
    }

    /// <summary>Обнуляет ключи и векторы соединения.</summary>
    public void Dispose() => CryptographicOperations.ZeroMemory(_material);
}
