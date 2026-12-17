using System.Security.Cryptography;
using System.Text;

namespace SecureChannel;

/// <summary>Рукопожатие с проверкой подлинности сервера.</summary>
public static class Handshake
{
    /// <summary>Выполняет рукопожатие клиента.</summary>
    /// <param name="stream">Двусторонний поток соединения.</param>
    /// <param name="trustedKey">Доверенный открытый ключ сервера ECDSA P-256.</param>
    /// <param name="token">Токен отмены.</param>
    /// <returns>Ключи клиента после проверки сервера.</returns>
    public static Task<SessionKeys> ConnectAsync(Stream stream, ECDsa trustedKey,
        CancellationToken token = default) => RunAsync(stream, trustedKey, false, token);

    /// <summary>Выполняет рукопожатие сервера.</summary>
    /// <param name="stream">Двусторонний поток соединения.</param>
    /// <param name="signingKey">Долгосрочный ключ подписи ECDSA P-256.</param>
    /// <param name="token">Токен отмены.</param>
    /// <returns>Ключи сервера после проверки клиента по Finished.</returns>
    public static Task<SessionKeys> AcceptAsync(Stream stream, ECDsa signingKey,
        CancellationToken token = default) => RunAsync(stream, signingKey, true, token);

    /// <summary>Проводит обмен и закрывает поток при ошибке.</summary>
    /// <param name="stream">Поток соединения.</param>
    /// <param name="identity">Ключ подписи или проверки.</param>
    /// <param name="server">Признак серверной стороны.</param>
    /// <param name="token">Токен отмены.</param>
    /// <returns>Ключи текущего соединения.</returns>
    private static async Task<SessionKeys> RunAsync(Stream stream, ECDsa identity,
        bool server, CancellationToken token)
    {
        try
        {
            if (identity.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new CryptographicException("Ожидался ключ подписи P-256.");

            using var local = ChannelCrypto.CreateEphemeralKey();
            using var history = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            history.AppendData("AnonymousSurvey SecureChannel v1"u8);
            var exchange = new Exchange(stream, history, token);
            var pub = local.ExportSubjectPublicKeyInfo();
            var clientHello = await exchange.StepAsync(RecordType.ClientHello, server ? null : pub);
            var serverHello = await exchange.StepAsync(RecordType.ServerHello, server ? pub : null);

            var digest = history.GetCurrentHash();
            var signature = await exchange.StepAsync(RecordType.ServerSignature,
                server ? identity.SignHash(digest) : null);
            if (!server && !identity.VerifyHash(digest, signature))
                throw new CryptographicException("Подпись сервера не прошла проверку.");

            var secret = ChannelCrypto.Agree(local, server ? clientHello : serverHello);
            try
            {
                await exchange.FinishAsync(secret, "server finished", server);
                await exchange.FinishAsync(secret, "client finished", !server);
                return new SessionKeys(secret, history.GetCurrentHash(), server);
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>Учитывает порядок записей и историю одного рукопожатия.</summary>
    /// <param name="stream">Поток соединения.</param>
    /// <param name="history">Хеш истории обмена.</param>
    /// <param name="token">Токен отмены.</param>
    private sealed class Exchange(Stream stream, IncrementalHash history, CancellationToken token)
    {
        /// <summary>Номер следующего шага рукопожатия.</summary>
        private ulong _step;

        /// <summary>Передаёт или принимает очередную запись.</summary>
        /// <param name="type">Ожидаемый тип записи.</param>
        /// <param name="payload">Данные для отправки или null для приёма.</param>
        /// <returns>Данные записи.</returns>
        public async Task<byte[]> StepAsync(RecordType type, byte[]? payload)
        {
            ChannelRecord record;
            if (payload is null)
            {
                record = await ChannelRecord.ReadAsync(stream, token);
                if (record.Type != type || record.Sequence != _step)
                    throw new InvalidDataException("Нарушен порядок рукопожатия.");
            }
            else
            {
                record = new ChannelRecord(type, _step, payload);
                await record.WriteAsync(stream, token);
                await stream.FlushAsync(token);
            }
            history.AppendData(record.Header.Encode());
            history.AppendData(record.Payload);
            _step++;
            return record.Payload;
        }

        /// <summary>Отправляет или проверяет подтверждение истории обмена.</summary>
        /// <param name="secret">Общий секрет ECDH.</param>
        /// <param name="label">Метка отправителя Finished.</param>
        /// <param name="send">Признак отправки.</param>
        /// <returns>Задача подтверждения.</returns>
        public async Task FinishAsync(byte[] secret, string label, bool send)
        {
            var digest = history.GetCurrentHash();
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, digest,
                Encoding.ASCII.GetBytes(label));
            byte[] expected;
            try { expected = HMACSHA256.HashData(key, digest); }
            finally { CryptographicOperations.ZeroMemory(key); }

            var actual = await StepAsync(RecordType.Finished, send ? expected : null);
            if (!send && !CryptographicOperations.FixedTimeEquals(expected, actual))
                throw new CryptographicException("Ошибка проверки " + label + ".");
        }
    }
}
