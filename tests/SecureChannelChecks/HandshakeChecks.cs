using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using SecureChannel;

/// <summary>Проверки рукопожатия через локальные TCP-соединения.</summary>
internal static class HandshakeChecks
{
    /// <summary>Проверяет смену ключей и отказ при подменах.</summary>
    /// <returns>Задача выполнения проверок.</returns>
    public static async Task RunAsync()
    {
        using var signer = ChannelCrypto.CreateSigningKey();
        using var trusted = ECDsa.Create();
        trusted.ImportSubjectPublicKeyInfo(signer.ExportSubjectPublicKeyInfo(), out _);
        using var wrong = ChannelCrypto.CreateSigningKey();
        using var first = await RunPairAsync(signer, trusted) ?? throw new Exception("Не получены ключи сеанса.");
        using var second = await RunPairAsync(signer, trusted) ?? throw new Exception("Не получены ключи сеанса.");
        if (first.SendKey.SequenceEqual(second.SendKey) || first.ReceiveKey.SequenceEqual(second.ReceiveKey)
            || first.SendIv.SequenceEqual(second.SendIv) || first.ReceiveIv.SequenceEqual(second.ReceiveIv))
            throw new Exception("Повторное использование материала сеанса.");

        Console.WriteLine("    Оба сеанса — ключи и векторы инициализации согласованы и обновлены.");
        await RunPairAsync(signer, wrong, "Подпись");
        Console.WriteLine("    Чужой ключ — клиент отклонил подпись.");
        await RunPairAsync(signer, trusted, "Подпись", 2);
        Console.WriteLine("    Изменённая подпись — клиент отклонил её.");
        await RunPairAsync(signer, trusted, "server finished", 3);
        Console.WriteLine("    Изменённый Finished сервера — клиент отклонил подтверждение.");
        await RunPairAsync(signer, trusted, "client finished", 4);
        Console.WriteLine("    Изменённый Finished клиента — сервер отклонил подтверждение.");
    }

    /// <summary>Проверяет одно соединение с заданными условиями.</summary>
    /// <param name="signer">Ключ сервера.</param>
    /// <param name="trusted">Ключ проверки на клиенте.</param>
    /// <param name="error">Ожидаемый фрагмент ошибки.</param>
    /// <param name="step">Номер изменяемой записи.</param>
    /// <returns>Ключи клиента при успехе или null при ожидаемом отказе.</returns>
    private static async Task<SessionKeys?> RunPairAsync(ECDsa signer, ECDsa trusted,
        string? error = null, int step = -1)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var server = await listener.AcceptTcpClientAsync(token);
        using var incoming = new TestStream(server.Client, step);
        using var outgoing = new TestStream(client.Client, step);
        var accept = Handshake.AcceptAsync(incoming, signer, token);
        var connect = Handshake.ConnectAsync(outgoing, trusted, token);
        try { await Task.WhenAll(accept, connect); }
        catch when (error != null)
        {
            var receiver = step == 4 ? accept : connect;
            var peer = step == 4 ? connect : accept;
            if (peer.IsCompletedSuccessfully) peer.Result.Dispose();
            if (receiver.Exception?.InnerException is not CryptographicException failure
                || !failure.Message.Contains(error) || timeout.IsCancellationRequested
                || (step != 4 && peer.Exception?.InnerException is not IOException))
                throw;
            return null;
        }

        using var remote = await accept;
        var local = await connect;
        if (error != null || !local.SendKey.SequenceEqual(remote.ReceiveKey)
            || !local.ReceiveKey.SequenceEqual(remote.SendKey)
            || !local.SendIv.SequenceEqual(remote.ReceiveIv)
            || !local.ReceiveIv.SequenceEqual(remote.SendIv)
            || local.SendKey.SequenceEqual(local.ReceiveKey) || local.SendIv.SequenceEqual(local.ReceiveIv))
        {
            local.Dispose();
            throw new Exception("Неожиданный результат рукопожатия.");
        }
        return local;
    }

    /// <summary>Изменяет один байт выбранной записи в тестовом соединении.</summary>
    /// <param name="socket">Сокет участника.</param>
    /// <param name="step">Номер изменяемой записи.</param>
    private sealed class TestStream(Socket socket, int step) : NetworkStream(socket, ownsSocket: true)
    {
        /// <summary>Номер записи для следующего блока данных.</summary>
        private ulong? _sequence;

        /// <summary>Передаёт заголовок и при необходимости меняет данные.</summary>
        /// <param name="buffer">Заголовок или данные записи.</param>
        /// <param name="cancellationToken">Токен отмены.</param>
        /// <returns>Задача отправки.</returns>
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_sequence is null)
                _sequence = RecordHeader.Decode(buffer.Span).Sequence;
            else
            {
                if (step >= 0 && _sequence == (ulong)step)
                {
                    var copy = buffer.ToArray();
                    copy[0] ^= 1;
                    buffer = copy;
                }
                _sequence = null;
            }
            return base.WriteAsync(buffer, cancellationToken);
        }
    }
}
