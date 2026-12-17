using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using SecureChannel;

/// <summary>Проверки защищённого обмена через TCP.</summary>
internal static class ConnectionChecks
{
    /// <summary>Проверяет штатный обмен и искажение записей.</summary>
    /// <param name="scenario">Название сценария обмена.</param>
    /// <returns>Задача выполнения проверок.</returns>
    public static async Task RunAsync(string scenario)
    {
        using var signer = ChannelCrypto.CreateSigningKey();
        using var trusted = ECDsa.Create();
        trusted.ImportSubjectPublicKeyInfo(signer.ExportSubjectPublicKeyInfo(), out _);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var server = await listener.AcceptTcpClientAsync(token);
        var output = client.GetStream();
        var input = server.GetStream();
        var accept = SecureConnection.AcceptAsync(input, signer, token);
        using var sender = await SecureConnection.ConnectAsync(output, trusted, token);
        using var receiver = await accept;
        if (scenario == "Обмен")
        {
            foreach (var length in new[] { 0, 1, 256, SecureConnection.MaxMessageSize })
            {
                var original = RandomNumberGenerator.GetBytes(length);
                await sender.SendAsync(original, token);
                var received = await receiver.ReceiveAsync(token);
                await receiver.SendAsync(received, token);
                if (!(await sender.ReceiveAsync(token)).SequenceEqual(original))
                    throw new Exception($"Данные изменились при передаче {length} байт.");
                Console.WriteLine($"    {length,5} байт — ответ совпал с исходным сообщением.");
            }
            return;
        }

        // Читаем две готовые записи до передачи их обработчику канала.
        var message = "Проверка защищённого обмена"u8.ToArray();
        await sender.SendAsync(message, token);
        var first = await ChannelRecord.ReadAsync(input, token);
        await sender.SendAsync(message, token);
        var second = await ChannelRecord.ReadAsync(input, token);
        if (first.Sequence != 0 || second.Sequence != 1 ||
            first.Payload.AsSpan().IndexOf(message) >= 0 || second.Payload.AsSpan().IndexOf(message) >= 0 ||
            first.Payload.AsSpan(0, message.Length).SequenceEqual(second.Payload.AsSpan(0, message.Length)))
            throw new Exception("Ошибка шифрования записей.");

        switch (scenario)
        {
            case "Конфиденциальность":
                Console.WriteLine($"    Первые 12 байт шифротекста № 0: {Convert.ToHexString(first.Payload, 0, 12)}");
                Console.WriteLine($"    Первые 12 байт шифротекста № 1: {Convert.ToHexString(second.Payload, 0, 12)}");
                return;
            case "Шифротекст":
                first.Payload[0] ^= 1;
                await first.WriteAsync(output, token);
                break;
            case "Тег":
                first.Payload[^1] ^= 1;
                await first.WriteAsync(output, token);
                break;
            case "Повтор":
                await first.WriteAsync(output, token);
                if (!(await receiver.ReceiveAsync(token)).SequenceEqual(message))
                    throw new Exception("Ошибка приёма исходной записи.");
                await first.WriteAsync(output, token);
                break;
            case "Перестановка":
                await second.WriteAsync(output, token);
                await first.WriteAsync(output, token);
                break;
            case "Перенумерация":
                await (second with { Sequence = 0 }).WriteAsync(output, token);
                break;
        }
        await CheckFailureAsync(receiver, scenario, token);
    }

    /// <summary>Проверяет причину отказа и закрытие соединения.</summary>
    /// <param name="receiver">Принимающая сторона.</param>
    /// <param name="scenario">Название проверки.</param>
    /// <param name="token">Токен отмены.</param>
    /// <returns>Задача проверки.</returns>
    private static async Task CheckFailureAsync(SecureConnection receiver, string scenario, CancellationToken token)
    {
        bool order = scenario is "Повтор" or "Перестановка";
        try
        {
            await receiver.ReceiveAsync(token);
            throw new Exception("Принята недопустимая запись.");
        }
        catch (AuthenticationTagMismatchException) when (!order) { }
        catch (CryptographicException ex) when (order && ex.Message == "Нарушен порядок записей.") { }

        try
        {
            await receiver.ReceiveAsync(token);
            throw new Exception("Канал остался открытым.");
        }
        catch (ObjectDisposedException) { }
    }
}
