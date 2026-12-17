using System.Buffers.Binary;

namespace SecureChannel;

/// <summary>Тип записи протокола.</summary>
public enum RecordType : byte
{
    /// <summary>Приветствие клиента.</summary>
    ClientHello = 1,
    /// <summary>Приветствие сервера.</summary>
    ServerHello = 2,
    /// <summary>Подпись сервера.</summary>
    ServerSignature = 3,
    /// <summary>Подтверждение рукопожатия.</summary>
    Finished = 4,
    /// <summary>Данные приложения.</summary>
    ApplicationData = 5
}

/// <summary>Заголовок записи протокола.</summary>
/// <param name="Type">Тип записи.</param>
/// <param name="Sequence">Порядковый номер.</param>
/// <param name="PayloadLength">Длина данных в байтах.</param>
public readonly record struct RecordHeader(RecordType Type, ulong Sequence, int PayloadLength)
{
    /// <summary>Версия протокола.</summary>
    public const byte Version = 1;
    /// <summary>Размер заголовка в байтах.</summary>
    public const int Size = 14;
    /// <summary>Максимальная длина данных в байтах.</summary>
    public const int MaxPayloadLength = 64 * 1024;

    /// <summary>Кодирует заголовок в сетевом порядке байтов.</summary>
    /// <returns>Байты заголовка.</returns>
    public byte[] Encode()
    {
        Validate();
        var bytes = new byte[Size];
        bytes[0] = Version;
        bytes[1] = (byte)Type;
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(2), Sequence);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(10), PayloadLength);
        return bytes;
    }

    /// <summary>Разбирает и проверяет заголовок.</summary>
    /// <param name="bytes">Байты заголовка.</param>
    /// <returns>Проверенный заголовок.</returns>
    public static RecordHeader Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size || bytes[0] != Version)
            throw new InvalidDataException("Invalid header size or protocol version.");

        var header = new RecordHeader((RecordType)bytes[1],
            BinaryPrimitives.ReadUInt64BigEndian(bytes[2..]),
            BinaryPrimitives.ReadInt32BigEndian(bytes[10..]));
        header.Validate();
        return header;
    }

    /// <summary>Проверяет тип записи и длину данных.</summary>
    private void Validate()
    {
        if (!Enum.IsDefined(Type) || PayloadLength is <= 0 or > MaxPayloadLength)
            throw new InvalidDataException("Invalid record type or payload length.");
    }
}
