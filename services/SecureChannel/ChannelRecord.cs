namespace SecureChannel;

/// <summary>Запись протокола канала.</summary>
/// <param name="Type">Тип записи.</param>
/// <param name="Sequence">Порядковый номер.</param>
/// <param name="Payload">Данные записи.</param>
public sealed record ChannelRecord(RecordType Type, ulong Sequence, byte[] Payload)
{
    /// <summary>Заголовок записи.</summary>
    public RecordHeader Header => new(Type, Sequence, Payload.Length);

    /// <summary>Записывает заголовок и данные в поток.</summary>
    /// <param name="stream">Поток назначения.</param>
    /// <param name="token">Токен отмены.</param>
    /// <returns>Задача записи.</returns>
    public async ValueTask WriteAsync(Stream stream, CancellationToken token = default)
    {
        await stream.WriteAsync(Header.Encode(), token);
        await stream.WriteAsync(Payload, token);
    }

    /// <summary>Читает одну запись из потока.</summary>
    /// <param name="stream">Исходный поток.</param>
    /// <param name="token">Токен отмены.</param>
    /// <returns>Прочитанная запись.</returns>
    public static async ValueTask<ChannelRecord> ReadAsync(Stream stream, CancellationToken token = default)
    {
        var bytes = new byte[RecordHeader.Size];
        await stream.ReadExactlyAsync(bytes, token);
        var header = RecordHeader.Decode(bytes);
        var payload = new byte[header.PayloadLength];
        await stream.ReadExactlyAsync(payload, token);
        return new ChannelRecord(header.Type, header.Sequence, payload);
    }
}
