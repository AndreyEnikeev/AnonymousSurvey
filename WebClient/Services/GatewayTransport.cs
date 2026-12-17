using System.Net.Sockets;
using System.Security.Cryptography;
using SecureChannel;

namespace WebClient.Services;

/// <summary>Защищённый транспорт обоих клиентов шлюза.</summary>
internal static class GatewayTransport
{
    /// <summary>Создаёт обработчик с прямым подключением к шлюзу.</summary>
    /// <returns>Обработчик HTTP поверх защищённого канала.</returns>
    public static SocketsHttpHandler Create() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        ConnectCallback = OpenAsync
    };

    /// <summary>Проверяет подпись шлюза до отправки HTTP-запроса.</summary>
    /// <param name="context">Адрес назначения.</param>
    /// <param name="token">Токен отмены.</param>
    /// <returns>Поток защищённого соединения.</returns>
    private static async ValueTask<Stream> OpenAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        using var trusted = ECDsa.Create();
        trusted.ImportSubjectPublicKeyInfo(Convert.FromBase64String(GatewayIdentity.PublicKey), out _);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, token);
            var network = new NetworkStream(socket, ownsSocket: true);
            return new ProtectedStream(await SecureConnection.ConnectAsync(network, trusted, token));
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
