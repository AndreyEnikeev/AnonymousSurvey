using MassTransit;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;
using Surveys.DataDb;
using Surveys.Services;
using System.Security.Claims;
using System.Text;

namespace Surveys
{
    /// <summary>
    /// Главный класс сервиса анкетирования (C-04).
    /// </summary>
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            // 1. Настройка встроенных сервисов ASP.NET Core
            builder.Services.AddControllers();
            builder.Services.AddEndpointsApiExplorer();

            // 2. Настройка JWT-аутентификации
            // Ключ подписи должен совпадать с Auth и Gateway, иначе токены не пройдут.
            var jwtKey = builder.Configuration["Jwt:SigningKey"]
                ?? throw new InvalidOperationException("Jwt:SigningKey не настроен (User Secrets или Environment)");

            builder.Services
                .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = builder.Configuration["Jwt:Issuer"] ?? "anon-survey",
                        ValidateAudience = true,
                        ValidAudience = builder.Configuration["Jwt:Audience"] ?? "anon-survey-client",
                        ValidateLifetime = true,
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
                        ClockSkew = TimeSpan.Zero, // Отключаем стандартный 5-минутный запас
                        RoleClaimType = ClaimTypes.Role,
                        NameClaimType = ClaimTypes.NameIdentifier
                    };
                });

            builder.Services.AddAuthorization();

            // 3. Подключение к PostgreSQL
            // Используем роль surveys_service (принцип наименьших привилегий).
            var connectionString = builder.Configuration.GetConnectionString("SurveysDb");
            builder.Services.AddDbContext<AppDbContext>(options =>
                options
                    .UseNpgsql(connectionString)
                    .UseSnakeCaseNamingConvention()); // Маппинг PascalCase -> snake_case

            // 4. Подключение к Redis (нужен для Idempotency-Key в O-05)
            var redisConnectionString = builder.Configuration.GetConnectionString("Redis")
                ?? throw new InvalidOperationException("ConnectionStrings:Redis не настроен (User Secrets или Environment)");

            builder.Services.AddSingleton<AnswerEncryptionService>();

            // Настраиваем параметры подключения к Redis.
            // abortConnect=false (AbortOnConnectFail) критически важен для Docker:
            // он позволяет сервису запуститься, даже если Redis еще не готов, и переподключиться позже.
            var redisOptions = StackExchange.Redis.ConfigurationOptions.Parse(redisConnectionString);
            redisOptions.AbortOnConnectFail = false;

            builder.Services.AddSingleton<IConnectionMultiplexer>(
                ConnectionMultiplexer.Connect(redisOptions));

            // 5. Подключение к RabbitMQ через MassTransit (для отправки событий в O-09)
            // Все настройки (хост, логин, пароль) читаются из конфигурации.
            var rabbitHost = builder.Configuration["RabbitMq:Host"] ?? "localhost";
            var rabbitVHost = builder.Configuration["RabbitMq:VirtualHost"] ?? "/";
            var rabbitUser = builder.Configuration["RabbitMq:Username"]
                ?? throw new InvalidOperationException("RabbitMq:Username не настроен (User Secrets или Environment)");
            var rabbitPass = builder.Configuration["RabbitMq:Password"]
                ?? throw new InvalidOperationException("RabbitMq:Password не настроен (User Secrets или Environment)");

            builder.Services.AddMassTransit(x =>
            {
                x.UsingRabbitMq((context, cfg) =>
                {
                    // Указываем, куда подключаться
                    cfg.Host(rabbitHost, builder.Configuration.GetValue<ushort>("RabbitMq:Port", 5672), rabbitVHost, h =>
                    {
                        h.Username(rabbitUser);
                        h.Password(rabbitPass);
                        // Отправляем Heartbeat каждые 30 секунд, чтобы брокер не рвал соединение при простое.
                        h.Heartbeat(TimeSpan.FromSeconds(30));
                    });
                });
            });

            builder.Services.AddHostedService<ReviewOutbox>();
            var app = builder.Build();

            // 6. HTTP-конвейер (порядок middleware критичен)
            // В Docker контейнер общается по HTTP (внутри изолированной сети),
            // поэтому UseHttpsRedirection применяем ТОЛЬКО в локальной разработке.
            if (app.Environment.IsDevelopment())
            {
                app.UseHttpsRedirection();
            }

            // Кто ты? (проверка JWT)
            app.UseAuthentication();

            // Можно ли тебе? (проверка ролей)
            app.UseAuthorization();

            // Маршрутизация на контроллеры
            app.MapControllers();

            app.Run();
        }
    }
}