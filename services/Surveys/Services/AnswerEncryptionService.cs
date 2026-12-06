using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Surveys.Services
{
    /// <summary>
    /// Шифрование/дешифрование ответов (AES-256-GCM).
    /// 
    /// Схема:
    ///   - Мастер-ключ хранится в env (AnswersEncryption:MasterKey).
    ///   - Для каждого периода ключ ВЫВОДИТСЯ через HKDF(master, "period:<id>").
    ///   - Формат на диске: nonce(12) || tag(16) || ciphertext(N).
    ///   - Внутри шифруется JSON: {"i": <int?>, "t": "<string?>"}.
    /// </summary>
    public class AnswerEncryptionService
    {
        private const int NonceSize = 12;
        private const int TagSize = 16;
        private const int KeySize = 32;

        private readonly byte[] _masterKey;
        private readonly ILogger<AnswerEncryptionService> _logger;

        public AnswerEncryptionService(IConfiguration config, ILogger<AnswerEncryptionService> logger)
        {
            _logger = logger;
            var base64 = config["AnswersEncryption:MasterKey"]
                ?? throw new InvalidOperationException(
                    "AnswersEncryption:MasterKey не настроен. Добавь ключ в env или User Secrets.");

            _masterKey = Convert.FromBase64String(base64);
            if (_masterKey.Length != KeySize)
                throw new InvalidOperationException(
                    $"Ключ шифрования должен быть {KeySize} байт (256 бит). Получено: {_masterKey.Length}.");
        }

        // Отдельный ключ для сравнения повторов. По одному содержимому Redis
        // нельзя перебрать короткие ответы, как при обычном хешировании оценок.
        public string SubmissionFingerprint(byte[] submission)
        {
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, _masterKey, KeySize,
                salt: null, info: Encoding.UTF8.GetBytes("submission-idempotency:v1"));
            return Convert.ToHexString(HMACSHA256.HashData(key, submission));
        }

        /// <summary>
        /// Выводит ключ для конкретного периода через HKDF.
        /// Разные периоды → разные ключи (компрометация одного не даёт доступ к другому).
        /// </summary>
        private byte[] DerivePeriodKey(Guid periodId)
        {
            var info = Encoding.UTF8.GetBytes($"period:{periodId:N}");
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, _masterKey, KeySize, salt: null, info: info);
        }

        /// <summary>
        /// Шифрует пару (valueInt, valueText) для указанного периода.
        /// </summary>
        public byte[] Encrypt(short? valueInt, string? valueText, Guid periodId)
        {
            var payload = new AnswerPayload { I = valueInt, T = valueText };
            var plaintext = JsonSerializer.SerializeToUtf8Bytes(payload);
            var key = DerivePeriodKey(periodId);

            var nonce = new byte[NonceSize];
            RandomNumberGenerator.Fill(nonce);

            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagSize];

            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Encrypt(nonce, plaintext, ciphertext, tag);
            }

            var result = new byte[NonceSize + TagSize + ciphertext.Length];
            Buffer.BlockCopy(nonce, 0, result, 0, NonceSize);
            Buffer.BlockCopy(tag, 0, result, NonceSize, TagSize);
            Buffer.BlockCopy(ciphertext, 0, result, NonceSize + TagSize, ciphertext.Length);
            return result;
        }

        /// <summary>
        /// Расшифровывает payload и возвращает пару (valueInt, valueText).
        /// Бросает исключение, если данные повреждены или ключ неверный.
        /// </summary>
        public (short? ValueInt, string? ValueText) Decrypt(byte[] encrypted, Guid periodId)
        {
            if (encrypted.Length < NonceSize + TagSize)
                throw new CryptographicException("Encrypted payload слишком короткий.");

            var key = DerivePeriodKey(periodId);

            var nonce = encrypted.AsSpan(0, NonceSize).ToArray();
            var tag = encrypted.AsSpan(NonceSize, TagSize).ToArray();
            var ciphertext = encrypted.AsSpan(NonceSize + TagSize).ToArray();

            var plaintext = new byte[ciphertext.Length];
            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Decrypt(nonce, ciphertext, tag, plaintext);
            }

            var payload = JsonSerializer.Deserialize<AnswerPayload>(plaintext)
                ?? throw new CryptographicException("Пустой payload после дешифрования.");

            return (payload.I, payload.T);
        }

        private class AnswerPayload
        {
            public short? I { get; set; }
            public string? T { get; set; }
        }
    }
}