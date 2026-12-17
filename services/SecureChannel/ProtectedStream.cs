namespace SecureChannel;

/// <summary>Поток байтов поверх защищённых записей.</summary>
/// <param name="connection">Соединение, принадлежащее потоку.</param>
public sealed class ProtectedStream(SecureConnection connection) : Stream
{
    /// <summary>Непрочитанная часть принятой записи.</summary>
    private ReadOnlyMemory<byte> _pending;

    /// <summary>Признак закрытия потока.</summary>
    private bool _closed;

    /// <summary>Доступность чтения.</summary>
    public override bool CanRead => !_closed;

    /// <summary>Доступность записи.</summary>
    public override bool CanWrite => !_closed;

    /// <summary>Перемещение по сетевому потоку недоступно.</summary>
    public override bool CanSeek => false;

    /// <summary>Длина сетевого потока неизвестна.</summary>
    public override long Length => throw new NotSupportedException();

    /// <summary>Позиция в сетевом потоке недоступна.</summary>
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Читает проверенные данные с сохранением остатка записи.</summary>
    /// <param name="buffer">Буфер назначения.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Количество прочитанных байтов.</returns>
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        while (_pending.IsEmpty)
            _pending = await connection.ReceiveAsync(cancellationToken);
        var count = Math.Min(buffer.Length, _pending.Length);
        _pending[..count].CopyTo(buffer);
        _pending = _pending[count..];
        return count;
    }

    /// <summary>Разбивает данные на записи допустимой длины.</summary>
    /// <param name="buffer">Исходные данные.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Задача отправки.</returns>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        while (!buffer.IsEmpty)
        {
            var count = Math.Min(buffer.Length, SecureConnection.MaxMessageSize);
            await connection.SendAsync(buffer[..count], cancellationToken);
            buffer = buffer[count..];
        }
    }

    /// <summary>Читает данные в массив.</summary>
    /// <param name="buffer">Буфер назначения.</param>
    /// <param name="offset">Смещение.</param>
    /// <param name="count">Размер участка.</param>
    /// <returns>Количество прочитанных байтов.</returns>
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    /// <summary>Отправляет участок массива.</summary>
    /// <param name="buffer">Исходный массив.</param>
    /// <param name="offset">Смещение.</param>
    /// <param name="count">Размер участка.</param>
    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    /// <summary>Каждая запись уже отправлена при записи в поток.</summary>
    public override void Flush() { }

    /// <summary>Перемещение не поддерживается.</summary>
    /// <param name="offset">Смещение.</param>
    /// <param name="origin">Точка отсчёта.</param>
    /// <returns>Позиция недоступна.</returns>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <summary>Изменение длины не поддерживается.</summary>
    /// <param name="value">Новая длина.</param>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>Закрывает канал и освобождает остаток записи.</summary>
    /// <param name="disposing">Признак явного освобождения.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            _closed = true;
            _pending = default;
            connection.Dispose();
        }
        base.Dispose(disposing);
    }
}
