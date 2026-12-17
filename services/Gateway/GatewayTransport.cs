using System.IO.Pipelines;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using SecureChannel;

namespace Gateway;

/// <summary>Подключение защищённого транспорта перед обработкой HTTP.</summary>
internal static class GatewayTransport
{
    /// <summary>Настраивает единственную точку входа шлюза.</summary>
    /// <param name="builder">Построитель приложения.</param>
    public static void Configure(WebApplicationBuilder builder)
    {
        var path = builder.Configuration["SecureChannel:KeyPath"] ??
            Path.Combine(builder.Environment.ContentRootPath, "..", "..", "certs", "gateway.key");
        var pem = File.ReadAllText(path);
        using var check = ECDsa.Create();
        check.ImportFromPem(pem);
        var publicKey = Convert.ToBase64String(check.ExportSubjectPublicKeyInfo());
        if (publicKey != GatewayIdentity.PublicKey)
            throw new InvalidOperationException("Ключ шлюза не соответствует ключу WebClient.");

        builder.WebHost.ConfigureKestrel(options => options.ListenAnyIP(8080, endpoint =>
        {
            endpoint.Protocols = HttpProtocols.Http1;
            endpoint.Use(next => async context =>
            {
                var logger = options.ApplicationServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("Gateway.SecureChannel");
                var original = context.Transport;
                try
                {
                    using var stream = await OpenAsync(original, pem, context.ConnectionClosed);
                    logger.LogInformation("SecureChannel: рукопожатие завершено, соединение {Id}", context.ConnectionId);
                    var transport = new HttpPipe(stream);
                    context.Transport = transport;
                    try { await next(context); }
                    finally
                    {
                        context.Transport = original;
                        await transport.Output.CompleteAsync();
                        await transport.Input.CompleteAsync();
                    }
                }
                catch (Exception ex) when (ex is IOException or CryptographicException
                    or InvalidDataException or OperationCanceledException)
                {
                    logger.LogWarning("SecureChannel: соединение {Id} закрыто ({Reason})",
                        context.ConnectionId, ex.GetType().Name);
                    context.Abort();
                }
            });
        }));
    }

    /// <summary>Ограничивает время рукопожатия десятью секундами.</summary>
    /// <param name="pipe">Исходный транспорт Kestrel.</param>
    /// <param name="pem">Ключ подписи в формате PEM.</param>
    /// <param name="token">Токен закрытия соединения.</param>
    /// <returns>Поток для обработчика HTTP.</returns>
    private static async Task<ProtectedStream> OpenAsync(IDuplexPipe pipe, string pem, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var signer = ECDsa.Create();
        signer.ImportFromPem(pem);
        return new ProtectedStream(await SecureConnection.AcceptAsync(new WireStream(pipe), signer, timeout.Token));
    }

    /// <summary>Представляет защищённый поток в формате Kestrel.</summary>
    /// <param name="stream">Защищённый поток.</param>
    private sealed class HttpPipe(Stream stream) : IDuplexPipe
    {
        /// <summary>Проверенные входящие данные.</summary>
        public PipeReader Input { get; } = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));

        /// <summary>Исходящие данные для шифрования.</summary>
        public PipeWriter Output { get; } = PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
    }

    /// <summary>Объединяет вход и выход сетевого транспорта Kestrel.</summary>
    /// <param name="pipe">Сетевой транспорт.</param>
    private sealed class WireStream(IDuplexPipe pipe) : Stream
    {
        /// <summary>Входящий поток.</summary>
        private readonly Stream _input = pipe.Input.AsStream(leaveOpen: true);
        /// <summary>Исходящий поток.</summary>
        private readonly Stream _output = pipe.Output.AsStream(leaveOpen: true);
        /// <summary>Чтение разрешено.</summary>
        public override bool CanRead => true;
        /// <summary>Запись разрешена.</summary>
        public override bool CanWrite => true;
        /// <summary>Перемещение недоступно.</summary>
        public override bool CanSeek => false;
        /// <summary>Длина неизвестна.</summary>
        public override long Length => throw new NotSupportedException();
        /// <summary>Позиция недоступна.</summary>
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        /// <summary>Читает байты из транспорта.</summary>
        /// <param name="buffer">Буфер назначения.</param>
        /// <param name="cancellationToken">Токен отмены.</param>
        /// <returns>Количество байтов.</returns>
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _input.ReadAsync(buffer, cancellationToken);

        /// <summary>Записывает байты в транспорт.</summary>
        /// <param name="buffer">Исходные данные.</param>
        /// <param name="cancellationToken">Токен отмены.</param>
        /// <returns>Задача отправки.</returns>
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            _output.WriteAsync(buffer, cancellationToken);

        /// <summary>Отправляет остаток данных.</summary>
        /// <param name="cancellationToken">Токен отмены.</param>
        /// <returns>Задача отправки.</returns>
        public override Task FlushAsync(CancellationToken cancellationToken) => _output.FlushAsync(cancellationToken);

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
    }
}
