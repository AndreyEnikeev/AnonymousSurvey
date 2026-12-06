using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

namespace Auth.Services
{
    /// <summary>
    /// Сервис для генерации JWT (JSON Web Tokens) для аутентификации пользователей.
    /// </summary>
    public class TokenService
    {
        /// <summary>
        /// Секретный ключ для подписи токена (алгоритм HMAC-SHA256). 
        /// Читается из User Secrets.
        /// </summary>
        private readonly string _signingKey;

        /// <summary>
        /// Издатель токена (Issuer). Идентификатор нашей системы. 
        /// Используется на стороне Gateway для проверки, что токен выпущен именно нашим сервисом Auth.
        /// </summary>
        private readonly string _issuer;

        /// <summary>
        /// Аудитория токена (Audience). Для кого выпущен токен.
        /// Защищает от использования токена на сторонних ресурсах, если он был перехвачен.
        /// </summary>
        private readonly string _audience;

        /// <summary>
        /// Время жизни Access-токена (в минутах).
        /// </summary>
        private readonly int _accessTtlMinutes;

        /// <summary>
        /// База данных Redis для хранения Refresh-токенов.
        /// Redis используется для того, чтобы можно было отозвать токен при выходе из системы (Logout).
        /// </summary>
        private readonly IDatabase _redisDb;

        /// <summary>
        /// Инициализирует сервис токенов, загружая секретный ключ подписи из конфигурации 
        /// и подключаясь к Redis.
        /// </summary>
        /// <param name="configuration">Конфигурация приложения для получения ключей.</param>
        /// <param name="redis">Экземпляр подключения к Redis (внедряется через DI).</param>
        public TokenService(IConfiguration configuration, IConnectionMultiplexer redis)
        {
            // Читаем секрет из User Secrets
            _signingKey = configuration["Jwt:SigningKey"] ?? throw new ArgumentNullException("SigningKey");

            // Читаем конфигурацию из appsettings.json
            _issuer = configuration["Jwt:Issuer"] ?? "anon-survey";
            _audience = configuration["Jwt:Audience"] ?? "anon-survey-client";

            // Время жизни токена (в минутах)
            _accessTtlMinutes = configuration.GetValue<int>("Jwt:AccessTtlMinutes", 30);

            // Получаем базу данных Redis для дальнейшей работы
            _redisDb = redis.GetDatabase();
        }

        /// <summary>
        /// Генерирует новый JWT access-токен для аутентифицированного пользователя.
        ///
        /// Состав claims:
        ///   sub           — userId (используется Gateway и всеми сервисами);
        ///   unique_name   — логин (для аудита);
        ///   role          — roleId (используется для [Authorize(Roles="...")]);
        ///   full_name     — ФИО (только для отображения в UI, см. D-15).
        /// </summary>
        /// <param name="userId">Уникальный идентификатор пользователя (GUID).</param>
        /// <param name="roleId">Идентификатор роли пользователя.</param>
        /// <param name="login">Логин пользователя.</param>
        /// <param name="fullName">ФИО для отображения в интерфейсе.</param>
        /// <returns>Строка с подписанным JWT-токеном.</returns>
        public string GenerateAccessToken(Guid userId, short roleId, string login, string fullName)
        {
            // Утверждения (Claims) — это данные, которые мы кладем внутрь токена.
            var claims = new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
                new Claim(JwtRegisteredClaimNames.UniqueName, login),
                new Claim(ClaimTypes.Role, roleId.ToString()),
                // Короткое имя "full_name" выбрано намеренно: ClaimTypes.Name в JWT
                // сериализуется как длинный URI и усложняет чтение на клиенте.
                new Claim("full_name", fullName ?? string.Empty)
            };

            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_signingKey));
            var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

            var token = new JwtSecurityToken(
                issuer: _issuer,
                audience: _audience,
                claims: claims,
                expires: DateTime.UtcNow.AddMinutes(_accessTtlMinutes),
                signingCredentials: creds
            );

            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        /// <summary>
        /// Генерирует Refresh-токен и сохраняет его в Redis.
        /// Используется для того, чтобы пользователь мог обновить сессию без повторного ввода пароля,
        /// а также чтобы можно было сделать реальный Logout (удалив этот токен).
        /// </summary>
        public async Task<string> GenerateRefreshTokenAsync(Guid userId, string passwordSalt)
        {
            var refreshToken = Guid.NewGuid().ToString();
            // При сбросе пароля меняется соль. Сам пароль и его хеш в Redis не попадают.
            var version = PasswordVersion(passwordSalt);
            await _redisDb.StringSetAsync($"refresh:{refreshToken}", $"{userId}:{version}", TimeSpan.FromDays(7));
            return refreshToken;
        }

        public static string PasswordVersion(string passwordSalt) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(passwordSalt)));

        // Redis GETDEL исключает повторное использование при двух одновременных запросах.
        public async Task<(Guid UserId, string Version)?> ConsumeRefreshTokenAsync(string refreshToken)
        {
            var value = await _redisDb.StringGetDeleteAsync($"refresh:{refreshToken}");
            var parts = value.ToString().Split(':', 2);
            // Старые записи без версии требуют повторного входа.
            if (parts.Length != 2 || !Guid.TryParse(parts[0], out var userId))
                return null;

            return (userId, parts[1]);
        }

        /// <summary>
        /// Удаляет Refresh-токен из Redis. Вызывается при выходе из системы (Logout).
        /// После этого токен становится недействительным и не может быть использован.
        /// </summary>
        /// <param name="refreshToken">Строка Refresh-токена, который нужно отозвать.</param>
        public async Task RevokeRefreshTokenAsync(string refreshToken)
        {
            await _redisDb.KeyDeleteAsync($"refresh:{refreshToken}");
        }
    }
}