using System.Security.Cryptography;
using System.Threading.Channels;
using SecureChannel;

/// <summary>Проверка доверия на двух изолированных каналах в памяти.</summary>
internal static class TrustModelChecks
{
    /// <summary>Сравнивает исходное доверие и доверие к тестовому посреднику.</summary>
    /// <returns>Задача проверки.</returns>
    public static async Task RunAsync()
    {
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timer.Token;
        using var serverKey = ChannelCrypto.CreateSigningKey();
        using var middleKey = ChannelCrypto.CreateSigningKey();
        using var serverPin = ECDsa.Create();
        using var middlePin = ECDsa.Create();
        serverPin.ImportSubjectPublicKeyInfo(serverKey.ExportSubjectPublicKeyInfo(), out _);
        middlePin.ImportSubjectPublicKeyInfo(middleKey.ExportSubjectPublicKeyInfo(), out _);

        var (a, b) = LocalStream.Pair();
        using (a)
        using (b)
        {
            var accept = SecureConnection.AcceptAsync(b, middleKey, token);
            var connect = SecureConnection.ConnectAsync(a, serverPin, token);
            try
            {
                await Task.WhenAll(connect, accept);
                throw new InvalidOperationException("Посредник принят с исходным ключом.");
            }
            catch when (connect.Exception?.InnerException is CryptographicException
                && accept.Exception?.InnerException is EndOfStreamException && !token.IsCancellationRequested)
            {
                Console.WriteLine("    Контроль: исходный ключ сервера, посредник отклонён.");
            }
        }

        var (c, m1) = LocalStream.Pair();
        var first = SecureConnection.AcceptAsync(m1, middleKey, token);
        using var client = await SecureConnection.ConnectAsync(c, middlePin, token);
        using var left = await first;
        var (m2, s) = LocalStream.Pair();
        var second = SecureConnection.AcceptAsync(s, serverKey, token);
        using var right = await SecureConnection.ConnectAsync(m2, serverPin, token);
        using var server = await second;

        await client.SendAsync("color=blue"u8.ToArray(), token);
        var original = await left.ReceiveAsync(token);
        if (!original.AsSpan().SequenceEqual("color=blue"u8))
            throw new InvalidDataException("Исходное сообщение не прочитано.");
        await right.SendAsync("color=green"u8.ToArray(), token);
        var received = await server.ReceiveAsync(token);
        if (!received.AsSpan().SequenceEqual("color=green"u8) || original.SequenceEqual(received))
            throw new InvalidDataException("Сервер не получил изменённое сообщение.");
        Console.WriteLine("    Замена доверия: посредник прочитал color=blue, сервер принял color=green.");

        await server.SendAsync("saved=green"u8.ToArray(), token);
        var reply = await right.ReceiveAsync(token);
        if (!reply.AsSpan().SequenceEqual("saved=green"u8))
            throw new InvalidDataException("Не получен ответ сервера.");
        await left.SendAsync("saved=blue"u8.ToArray(), token);
        var result = await client.ReceiveAsync(token);
        if (!result.AsSpan().SequenceEqual("saved=blue"u8))
            throw new InvalidDataException("Клиент не получил тестовый ответ.");
        Console.WriteLine("    Ответ: сервер отправил saved=green, клиент принял saved=blue.");
    }

    /// <summary>Локальный поток для обмена тестовыми байтами без сети.</summary>
    /// <param name="input">Входная очередь.</param>
    /// <param name="output">Выходная очередь.</param>
    private sealed class LocalStream(Channel<byte> input, Channel<byte> output) : MemoryStream
    {
        /// <summary>Создаёт два конца тестового соединения.</summary>
        /// <returns>Пара связанных потоков.</returns>
        public static (LocalStream, LocalStream) Pair()
        {
            var x = Channel.CreateUnbounded<byte>();
            var y = Channel.CreateUnbounded<byte>();
            return (new LocalStream(x, y), new LocalStream(y, x));
        }

        /// <summary>Передаёт байты второй стороне.</summary>
        /// <param name="buffer">Отправляемые данные.</param>
        /// <param name="cancellationToken">Токен отмены.</param>
        /// <returns>Задача записи.</returns>
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var value in buffer.Span)
                if (!output.Writer.TryWrite(value)) throw new IOException("Поток закрыт.");
            return ValueTask.CompletedTask;
        }

        /// <summary>Читает доступные байты из очереди.</summary>
        /// <param name="buffer">Буфер назначения.</param>
        /// <param name="cancellationToken">Токен отмены.</param>
        /// <returns>Число прочитанных байтов.</returns>
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty || !await input.Reader.WaitToReadAsync(cancellationToken)) return 0;
            int count = 0;
            while (count < buffer.Length && input.Reader.TryRead(out var value))
                buffer.Span[count++] = value;
            return count;
        }

        /// <summary>Уведомляет вторую сторону о закрытии.</summary>
        /// <param name="disposing">Признак явного освобождения.</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing) output.Writer.TryComplete();
            base.Dispose(disposing);
        }
    }
}
