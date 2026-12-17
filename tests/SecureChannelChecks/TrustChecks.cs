using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using SecureChannel;

/// <summary>Проверки доверия к ключу и передачи больших сообщений.</summary>
internal static class TrustChecks
{
    /// <summary>Проверяет подключение к исходному серверу.</summary>
    /// <returns>Задача проверки.</returns>
    public static async Task OriginalAsync()
    {
        using var original = ChannelCrypto.CreateSigningKey();
        await CheckAsync(original, original, true);
    }

    /// <summary>Проверяет отказ при чужой подписи.</summary>
    /// <returns>Задача проверки.</returns>
    public static async Task ForeignAsync()
    {
        using var original = ChannelCrypto.CreateSigningKey();
        using var other = ChannelCrypto.CreateSigningKey();
        await CheckAsync(other, original, false);
    }

    /// <summary>Проверяет доверие к новому ключу.</summary>
    /// <returns>Задача проверки.</returns>
    public static async Task ReplacedAsync()
    {
        using var other = ChannelCrypto.CreateSigningKey();
        await CheckAsync(other, other, true);
    }

    /// <summary>Проверяет одно соединение между тестовыми участниками.</summary>
    /// <param name="serverKey">Ключ тестового сервера.</param>
    /// <param name="pin">Источник доверенного открытого ключа.</param>
    /// <param name="allowed">Ожидаемый результат соединения.</param>
    /// <returns>Задача обмена.</returns>
    private static async Task CheckAsync(ECDsa serverKey, ECDsa pin, bool allowed)
    {
        using var trusted = ECDsa.Create();
        trusted.ImportSubjectPublicKeyInfo(pin.ExportSubjectPublicKeyInfo(), out _);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var server = await listener.AcceptTcpClientAsync(token);
        var accept = SecureConnection.AcceptAsync(server.GetStream(), serverKey, token);
        var connect = SecureConnection.ConnectAsync(client.GetStream(), trusted, token);
        try { await Task.WhenAll(accept, connect); }
        catch when (!allowed && connect.Exception?.InnerException is CryptographicException
            && accept.Exception?.InnerException is IOException && !token.IsCancellationRequested)
        {
            return;
        }
        using var sender = new ProtectedStream(await connect);
        using var receiver = new ProtectedStream(await accept);
        if (!allowed) throw new Exception("Принят чужой ключ.");

        var data = new byte[150000];
        "POST /lab7 HTTP/1.1\r\n\r\npassword=LR7_TEST_ONLY_84ac76&message=LR7_TEXT_395abc"u8.CopyTo(data);
        var copy = new byte[data.Length];
        var write = sender.WriteAsync(data, token).AsTask();
        for (int i = 0; i < copy.Length; i += 1000)
            await receiver.ReadExactlyAsync(copy.AsMemory(i, 1000), token);
        await write;
        if (!copy.SequenceEqual(data)) throw new Exception("Ошибка сборки сообщения.");
    }
}
