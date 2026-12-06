using Auth.DataDb;
using Auth.Models;
using Auth.Services;
using Auth.Contracts;
using MassTransit;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace Auth.Controllers
{
    /// <summary>
    /// Контроллер для управления аутентификацией пользователей (вход, выход, сброс пароля).
    /// </summary>
    [ApiController]
    [Route("api/auth")]
    public class AuthController : ControllerBase
    {
        /// <summary>
        /// Контекст базы данных для доступа к таблицам.
        /// </summary>
        private readonly AppDbContext _db;

        /// <summary>
        /// Сервис для проверки и генерации паролей (Argon2id).
        /// </summary>
        private readonly PasswordHasher _passwordHasher;

        /// <summary>
        /// Сервис для генерации JWT-токенов.
        /// </summary>
        private readonly TokenService _tokenService;

        /// <summary>
        /// Публикатор событий в RabbitMQ. Используется для оповещения
        /// сервиса Notifications о запросе восстановления пароля.
        /// </summary>
        private readonly IPublishEndpoint _publishEndpoint;

        /// <summary>
        /// Конструктор. Зависимости внедряются через DI.
        /// </summary>
        public AuthController(
            AppDbContext db,
            PasswordHasher passwordHasher,
            TokenService tokenService,
            IPublishEndpoint publishEndpoint)
        {
            _db = db;
            _passwordHasher = passwordHasher;
            _tokenService = tokenService;
            _publishEndpoint = publishEndpoint;
        }

        /// <summary>
        /// O-01: Вход в систему. Проверяет логин и пароль, возвращает Access и Refresh токены.
        /// </summary>
        [HttpPost("login")]
        public async Task<IActionResult> Login([FromBody] LoginRequest request)
        {
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Login == request.Login);

            if (user == null)
            {
                await LogAuditEvent(null, "login_failed", $"Попытка входа с несуществующим логином: {request.Login}");
                return Unauthorized(new { message = "Неверный логин или пароль" });
            }

            var isValid = _passwordHasher.VerifyPassword(request.Password, user.PasswordSalt, user.PasswordHash);
            if (!isValid)
            {
                await LogAuditEvent(user.Id, "login_failed", "Неверный пароль");
                return Unauthorized(new { message = "Неверный логин или пароль" });
            }

            var accessToken = _tokenService.GenerateAccessToken(user.Id, user.RoleId, user.Login, user.FullName);
            var refreshToken = await _tokenService.GenerateRefreshTokenAsync(user.Id, user.PasswordSalt);

            await LogAuditEvent(user.Id, "login_success");

            return Ok(new { accessToken, refreshToken });
        }/// <summary>
         /// Обновление пары токенов (access + refresh) по действующему refresh-токену.
         /// 
         /// Отдельной операцией в ЛР2 не описано (см. discrepancies.md, D-13),
         /// но необходимо: O-01 выдаёт пару, а без этого метода refresh-токен
         /// невозможно применить при истечении access-токена.
         /// 
         /// Механика (refresh token rotation):
         ///  1) Атомарно извлекаем и удаляем одноразовую запись из Redis.
         ///  2) Проверяем существование пользователя и версию пароля.
         ///  3) Генерируем новую пару access + refresh.
         ///  4) Пишем событие в audit_events.
         /// 
         /// Коды ответа:
         ///  200 — новая пара выдана;
         ///  401 — токен пуст, отсутствует в Redis, истёк или пользователь удалён.
         /// </summary>
        [HttpPost("refresh")]
        public async Task<IActionResult> Refresh([FromBody] RefreshRequest request)
        {
            // 1) Минимальная валидация тела запроса.
            if (string.IsNullOrWhiteSpace(request.RefreshToken))
            {
                await LogAuditEvent(null, "refresh_failed", "Пустой refresh-токен");
                return Unauthorized(new { message = "Refresh-токен отсутствует." });
            }

            var session = await _tokenService.ConsumeRefreshTokenAsync(request.RefreshToken);
            var user = session.HasValue ? await _db.Users.FindAsync(session.Value.UserId) : null;
            if (session is null || user is null ||
                session.Value.Version != TokenService.PasswordVersion(user.PasswordSalt))
            {
                await LogAuditEvent(user?.Id, "refresh_failed", "Недействительный refresh-токен");
                return Unauthorized(new { message = "Недействительный refresh-токен." });
            }

            // 3) Генерируем новую пару (те же фабрики, что и в Login).
            var newAccessToken = _tokenService.GenerateAccessToken(user.Id, user.RoleId, user.Login, user.FullName);
            var newRefreshToken = await _tokenService.GenerateRefreshTokenAsync(user.Id, user.PasswordSalt);

            // 4) Фиксируем успех в журнале аудита.
            await LogAuditEvent(user.Id, "refresh_success");

            // 5) Формат ответа совпадает с O-01 — клиенту удобно работать единообразно.
            return Ok(new { accessToken = newAccessToken, refreshToken = newRefreshToken });
        }

        /// <summary>
        /// O-14: Выход из системы. Удаляет Refresh-токен из Redis.
        /// </summary>
        [HttpPost("logout")]
        public async Task<IActionResult> Logout([FromBody] LogoutRequest request)
        {
            if (!string.IsNullOrEmpty(request.RefreshToken))
            {
                await _tokenService.RevokeRefreshTokenAsync(request.RefreshToken);
                await LogAuditEvent(null, "logout_success", "Пользователь вышел из системы");
            }

            return NoContent();
        }

        /// <summary>
        /// O-02: Запрос на сброс пароля. Генерирует одноразовый токен и "отправляет" письмо.
        /// </summary>
        [HttpPost("password-reset")]
        public async Task<IActionResult> RequestPasswordReset([FromBody] PasswordResetRequest request)
        {
            // Ищем по email или логину
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == request.LoginOrEmail || u.Login == request.LoginOrEmail);

            // Всегда возвращаем 200 OK, даже если юзера нет (чтобы хакеры не могли перебирать базу)
            if (user == null)
            {
                return Ok(new { message = "Если пользователь существует, письмо отправлено." });
            }

            // Генерируем случайный токен
            var resetToken = Guid.NewGuid().ToString("N");

            // Хешируем токен (в базе храним только хеш, как и с паролями)
            using var sha256 = SHA256.Create();
            var tokenHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(resetToken)));

            // Сохраняем в БД на 15 минут
            _db.OneTimeTokens.Add(new OneTimeToken
            {
                UserId = user.Id,
                Purpose = "password_reset",
                TokenHash = tokenHash,
                ExpiresAt = DateTime.UtcNow.AddMinutes(15)
            });

            await _db.SaveChangesAsync();
            await LogAuditEvent(user.Id, "password_reset_requested");

            // Публикуем событие в RabbitMQ. Сервис Notifications (C-07) получит его
            // и отправит письмо через Mailpit. Возвращаем клиенту тот же нейтральный
            // ответ, что и для несуществующего пользователя — защита от перебора базы.
            await _publishEndpoint.Publish(new PasswordResetRequested(
                UserId: user.Id,
                Email: user.Email,
                FullName: user.FullName,
                ResetToken: resetToken,
                ExpiresAt: DateTime.UtcNow.AddMinutes(15)
            ));

            return Ok(new { message = "Если пользователь существует, письмо отправлено." });
        }

        /// <summary>
        /// O-02 (подтверждение): Смена пароля по одноразовому токену.
        /// </summary>
        [HttpPost("password-reset/confirm")]
        public async Task<IActionResult> ConfirmPasswordReset([FromBody] ResetPasswordRequest request)
        {
            // Хешируем присланный токен, чтобы найти его в базе
            using var sha256 = SHA256.Create();
            var tokenHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(request.Token)));

            // Ищем действующий и неиспользованный токен
            var dbToken = await _db.OneTimeTokens.FirstOrDefaultAsync(t =>
                t.TokenHash == tokenHash &&
                t.Purpose == "password_reset" &&
                t.UsedAt == null &&
                t.ExpiresAt > DateTime.UtcNow);

            if (dbToken == null)
            {
                return BadRequest(new { message = "Токен недействителен или истек срок его действия." });
            }

            var user = await _db.Users.FindAsync(dbToken.UserId);
            if (user == null) return BadRequest();

            // Генерируем новую соль и хеш для нового пароля
            user.PasswordSalt = _passwordHasher.GenerateSalt();
            user.PasswordHash = _passwordHasher.HashPassword(request.NewPassword, user.PasswordSalt);

            // Помечаем токен как использованный (сжечь мосты!)
            dbToken.UsedAt = DateTime.UtcNow;

            await _db.SaveChangesAsync();
            await LogAuditEvent(user.Id, "password_reset_success");

            return Ok(new { message = "Пароль успешно изменен." });
        }

        /// <summary>
        /// Вспомогательный метод для записи события в журнал аудита (таблица audit_events).
        /// </summary>
        private async Task LogAuditEvent(Guid? userId, string eventType, string details = "")
        {
            // Получаем IP-адрес клиента (если не удалось — пишем unknown)
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            // Экранируем кавычки в строке, чтобы не сломать JSON
            var safeDetails = details.Replace("\"", "\\\"");

            _db.AuditEvents.Add(new AuditEvent
            {
                UserId = userId,
                EventType = eventType,
                EntityType = "user",
                EntityId = userId?.ToString(),
                Details = string.IsNullOrEmpty(details) ? null : $"{{\"message\": \"{safeDetails}\"}}",
                IpAddress = ip,
                CreatedAt = DateTime.UtcNow
            });

            await _db.SaveChangesAsync();
        }
    }
}