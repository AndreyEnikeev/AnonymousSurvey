using System.Buffers.Binary;
using System.Security.Cryptography;

namespace SecureChannel;

/// <summary>Защищённое соединение с независимыми направлениями обмена.</summary>
public sealed class SecureConnection : IDisposable
{
    /// <summary>Максимальный размер сообщения в байтах.</summary>
    public const int MaxMessageSize = RecordHeader.MaxPayloadLength - ChannelCrypto.TagSize;

    /// <summary>Поток соединения.</summary>
    private readonly Stream _stream;

    /// <summary>Ключи текущего рукопожатия.</summary>
    private readonly SessionKeys _keys;

    /// <summary>Синхронизация доступа к ключам при закрытии.</summary>
    private readonly object _sync = new();

    /// <summary>Номер следующей отправляемой записи.</summary>
    private ulong _send;

    /// <summary>Ожидаемый номер входящей записи.</summary>
    private ulong _receive;

    /// <summary>Признак активной отправки.</summary>
    private int _writing;

    /// <summary>Признак активного чтения.</summary>
    private int _reading;

    /// <summary>Признак закрытого соединения.</summary>
    private volatile bool _closed;

    /// <summary>Принимает поток и ключи завершённого рукопожатия.</summary>
    /// <param name="stream">Поток соединения.</param>
    /// <param name="keys">Ключи сеанса.</param>
    private SecureConnection(Stream stream, SessionKeys keys)
    {
        _stream = stream;
        _keys = keys;
    }

    /// <summary>Открывает клиентскую сторону канала.</summary>
    /// <param name="stream">Двусторонний поток.</param>
    /// <param name="trustedKey">Доверенный ключ сервера.</param>
    /// <param name="token">Токен отмены.</param>
    /// <returns>Соединение, владеющее потоком.</returns>
    public static async Task<SecureConnection> ConnectAsync(Stream stream, ECDsa trustedKey,
        CancellationToken token = default) =>
        new(stream, await Handshake.ConnectAsync(stream, trustedKey, token));

    /// <summary>Открывает серверную сторону канала.</summary>
    /// <param name="stream">Двусторонний поток.</param>
    /// <param name="signingKey">Ключ подписи сервера.</param>
    /// <param name="token">Токен отмены.</param>
    /// <returns>Соединение, владеющее потоком.</returns>
    public static async Task<SecureConnection> AcceptAsync(Stream stream, ECDsa signingKey,
        CancellationToken token = default) =>
        new(stream, await Handshake.AcceptAsync(stream, signingKey, token));

    /// <summary>Формирует nonce из базового IV и номера записи.</summary>
    /// <param name="iv">Базовый вектор направления.</param>
    /// <param name="sequence">Номер записи.</param>
    /// <returns>Уникальный для ключа вектор.</returns>
    private static byte[] Nonce(ReadOnlySpan<byte> iv, ulong sequence)
    {
        var nonce = iv.ToArray();
        var tail = nonce.AsSpan(nonce.Length - sizeof(ulong));
        BinaryPrimitives.WriteUInt64BigEndian(tail, BinaryPrimitives.ReadUInt64BigEndian(tail) ^ sequence);
        return nonce;
    }

    /// <summary>Шифрует и отправляет одно сообщение.</summary>
    /// <param name="message">Открытые данные.</param>
    /// <param name="token">Токен отмены.</param>
    /// <returns>Задача отправки.</returns>
    public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(message.Length, MaxMessageSize);
        if (Interlocked.Exchange(ref _writing, 1) != 0)
            throw new InvalidOperationException("Уже выполняется отправка.");
        try
        {
            var data = new byte[message.Length + ChannelCrypto.TagSize];
            var record = new ChannelRecord(RecordType.ApplicationData, _send, data);
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                if (_send == ulong.MaxValue)
                    throw new CryptographicException("Исчерпан счётчик отправки.");
                using var cipher = ChannelCrypto.CreateCipher(_keys.SendKey);
                cipher.Encrypt(Nonce(_keys.SendIv, _send), message.Span,
                    data.AsSpan(0, message.Length), data.AsSpan(message.Length), record.Header.Encode());
                _send++;
            }
            await record.WriteAsync(_stream, token);
            await _stream.FlushAsync(token);
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { Volatile.Write(ref _writing, 0); }
    }

    /// <summary>Возвращает сообщение после проверки номера и тега.</summary>
    /// <param name="token">Токен отмены.</param>
    /// <returns>Проверенные открытые данные.</returns>
    public async ValueTask<byte[]> ReceiveAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (Interlocked.Exchange(ref _reading, 1) != 0)
            throw new InvalidOperationException("Уже выполняется чтение.");
        try
        {
            var record = await ChannelRecord.ReadAsync(_stream, token);
            if (record.Type != RecordType.ApplicationData || record.Payload.Length < ChannelCrypto.TagSize)
                throw new InvalidDataException("Некорректная запись приложения.");
            if (_receive == ulong.MaxValue || record.Sequence != _receive)
                throw new CryptographicException("Нарушен порядок записей.");

            var size = record.Payload.Length - ChannelCrypto.TagSize;
            var message = new byte[size];
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                using var cipher = ChannelCrypto.CreateCipher(_keys.ReceiveKey);
                cipher.Decrypt(Nonce(_keys.ReceiveIv, _receive), record.Payload.AsSpan(0, size),
                    record.Payload.AsSpan(size), message, record.Header.Encode());
                _receive++;
            }
            return message;
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { Volatile.Write(ref _reading, 0); }
    }

    /// <summary>Очищает ключи и закрывает поток.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_closed) return;
            _closed = true;
            _keys.Dispose();
        }
        _stream.Dispose();
    }
}
