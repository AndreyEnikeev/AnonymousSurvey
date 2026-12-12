# AnonymousSurvey — Система анонимного анкетирования

Реализация лабораторной работы №3 (СПбПУ, вариант 7). Проект представляет собой микросервисную систему для анонимного анкетирования по качеству преподавания.

Система полностью контейнеризирована и запускается одной командой через Docker Compose.

## 📋 Требования

Для запуска системы вам понадобятся:
- **Docker Desktop** (версия 4.0 или выше). 
  - *Для Windows/Mac: обязательно включите WSL2 backend в настройках Docker.*
- **Git** (для клонирования репозитория).
- *Опционально для разработки:* .NET SDK 8.0 и Visual Studio 2022.

## 🚀 Быстрый старт (Запуск за 2 минуты)

1. **Клонируйте репозиторий:**
   ```bash
   git clone <URL_ВАШЕГО_РЕПОЗИТОРИЯ>
   cd AnonymousSurvey
   ```

2. **Создайте файл конфигурации `.env`:**
   В корне проекта лежит файл `.env.example`. Скопируйте его и переименуйте в `.env`.
   
   *Для Windows (PowerShell):*
   ```powershell
   Copy-Item .env.example .env
   ```
   *Для Linux/macOS:*
   ```bash
   cp .env.example .env
   ```

3. **Настройте секреты в `.env`:**
   Откройте созданный файл `.env` и замените все заглушки `change_me_*` на свои значения. 
   **Обязательно** задайте пароли для баз данных, Redis, RabbitMQ, а также секреты `JWT_SIGNING_KEY` и `ARGON2_PEPPER`.

4. **Запустите систему:**
   Выполните команду в терминале из корня проекта:
   ```bash
   pwsh -File ./infra/New-LocalCertificate.ps1
   docker compose up -d --build
   ```
   *Первый запуск может занять 2–5 минут, так как Docker скачает образы и соберёт C#-сервисы.*

5. **Дождитесь инициализации:**
   При первом запуске PostgreSQL автоматически создаст таблицы и тестовые данные, а сервис `Auth` сгенерирует реальные Argon2id-хэши для паролей. Это занимает около 30 секунд. Проверить статус можно командой `docker compose ps` (все контейнеры должны быть `Up`, кроме `minio-init`, который завершится со статусом `Exited (0)`).

## 🌐 Адреса и порты

После успешного запуска сервисы доступны по следующим адресам:

| Сервис | Адрес | Примечание |
|--------|-------|------------|
| **WebClient (UI)** | https://localhost:5001 | Главная точка входа для пользователей (BFF) |
| **API Gateway** | http://localhost:8080 | Для прямых запросов к API (например, Postman) |
| **Mailpit (UI)** | http://localhost:8025 | Веб-интерфейс для чтения писем |
| **RabbitMQ (UI)** | http://localhost:15672 | Логин/пароль из `.env` (по умолчанию `survey`) |
| **RustFS (Console)** | http://localhost:9001 | Хранилище файлов отчётов (логин/пароль из `.env`) |
| **PostgreSQL** | localhost:5432 | База данных (для pgAdmin или DBeaver) |
| **Redis** | localhost:6379 | Кэш и сессии |

## 🔑 Тестовые учётные записи

Система предварительно заполнена тестовыми пользователями (см. `db/seed.sql`). Пароли хэшируются при первом запуске.

| Логин | Пароль | Роль |
|-------|--------|------|
| `student1` | `Student1!Pass` | Студент |
| `student2` | `Student2!Pass` | Студент |
| `student3` | `Student3!Pass` | Студент |
| `teacher1` | `Teacher1!Pass` | Преподаватель |
| `teacher2` | `Teacher2!Pass` | Преподаватель |
| `admin1` | `Admin1!Pass` | Администратор |
| `tech1` | `Tech1!Pass` | Технический специалист |

## 🛠️ Полезные команды

**Остановить систему (данные сохраняются):**
```bash
docker compose down
```

**Полностью сбросить систему (удалить БД и все данные):**
```bash
docker compose down -v
docker compose up -d
```
*Флаг `-v` удаляет именованные тома (volumes), при следующем запуске БД создастся с нуля.*

**Посмотреть логи конкретного сервиса (например, Auth):**
```bash
docker compose logs -f auth
```

## 📧 Как проверить отправку писем

RustFS хранит новые экспорты в томе `rustfs_data`. При переходе со старого стенда объекты из `minio_data` переносятся отдельно через S3. Имя сервиса `minio` и настройки `MINIO_*` в Compose сохранены для совместимости.

Для локальной разработки порты PostgreSQL, Redis, RabbitMQ, RustFS и Mailpit привязаны к 127.0.0.1. Контейнеры обращаются друг к другу по именам сервисов. Файлы infra/*/Dockerfile фиксируют исходные образы и устанавливают обновления системных пакетов при сборке. Для получения новых исправлений пересоберите образы с --no-cache и повторите проверку Trivy. Обновления ОС не заменяют встроенные библиотеки Go. Перед пересозданием контейнеров с существующими данными сделайте резервную копию и проверьте восстановление. Для RabbitMQ сохраните имя узла и проверьте доступность очередей. Не удаляйте рабочие тома.

При переходе с MailHog сохраните нужные тестовые письма и остановите старый контейнер командой `docker stop anon-survey-mailhog`. Для запуска новой заглушки выполните `docker compose -f docker-compose.infra.yml up -d --build mailpit`. Порты доступны только на локальном компьютере. Переменные MAILPIT_SMTP_PORT и MAILPIT_HTTP_PORT имеют приоритет над прежними MAILHOG_SMTP_PORT и MAILHOG_HTTP_PORT.

В учебных целях реальная почта не используется. Все письма (например, при восстановлении пароля) перехватываются локальным сервером **Mailpit**.
1. Зайдите на https://localhost:5001/Account/ForgotPassword и введите логин (например, `student1`).
2. Откройте http://localhost:8025 (Mailpit). Для автоматической проверки писем используйте GET /api/v1/messages.
3. В списке писем появится сообщение со ссылкой для сброса пароля. Ссылка будет вести на `https://localhost:5001/...`.

## 📂 Структура проекта

- `services/` — микросервисы на .NET 8:
  - `Gateway/` — API Gateway (YARP, JWT, Rate Limiting).
  - `Auth/` — Аутентификация (Argon2id, JWT, аудит).
  - `Surveys/` — Управление анкетами и приём ответов.
  - `Analytics/` — Агрегация данных и экспорт в Excel (RustFS).
  - `Notifications/` — Фоновый worker для отправки писем (MassTransit).
  - `LlmOrchestrator/` — Заглушка для интеграции с LLM (отдаёт 503).
- `WebClient/` — Клиентское приложение (Razor Pages, BFF-паттерн).
- `db/` — Скрипты инициализации БД (`schema.sql`, `roles.sql`, `seed.sql`).
- `docs/` — Документация, включая `discrepancies.md` (журнал расхождений с ЛР2).
- `docker-compose.yml` — Файл сборки всей системы.
- `.env.example` — Шаблон переменных окружения.

## 📝 Для локальной разработки (Visual Studio)

Если вы хотите отлаживать C#-сервисы в Visual Studio, а инфраструктуру держать в Docker:

1. **Запустите инфраструктуру** через отдельный файл (только Postgres, Redis, RabbitMQ, RustFS, Mailpit):
   ```powershell
   docker compose -f docker-compose.infra.yml up -d --build
   ```

2. **Настройте User Secrets** (правой кнопкой по проекту → Manage User Secrets). Строки подключения берите из `docker-compose.yml`, но замените имена контейнеров на `localhost` (например, `Host=localhost;Port=5432...`). 
   *   `services/Auth`: `Jwt:SigningKey`, `Argon2:Pepper`, строки подключения (`AuthDb`, `Redis`, `RabbitMq`).
   *   `services/Gateway`: `Jwt:SigningKey`, `Redis`.
   *   `services/Surveys`: `Jwt:SigningKey`, `SurveysDb`, `Redis`, `RabbitMq` (Host, Username, Password).
   *   `services/Analytics`: `Jwt:SigningKey`, `Jwt:Issuer`, `Jwt:Audience`, `AnalyticsDb`, `Redis`, `MinIO` (Endpoint, PublicEndpoint, AccessKey, SecretKey, BucketName).
   *   `services/Notifications`: `NotificationsDb`, `RabbitMq` (Host, Username, Password), `Smtp` (Host, Port, FromAddress, FromName, UseSsl).
   *   `services/LlmOrchestrator`: `LlmDb`, `RabbitMq` (Host, Username, Password), `LlmProvider:ApiUrl`.
   *   `WebClient`: `Redis:ConnectionString`.

3. **Настройте мультизапуск** (правой кнопкой по решению → Configure Startup Projects → Multiple startup projects):
   *   Установите **Start** для всех проектов.
   *   **Порядок:** сначала `Auth` (он генерирует пароли), затем `Surveys`, `Analytics`, `LlmOrchestrator`, `Notifications`. `Gateway` — предпоследним, `WebClient` — последним.
   *   **Порты:** Auth (5135), Surveys (5136), Analytics (5137), LlmOrchestrator (5138), Gateway (8080), WebClient (5087).

> ⚠️ **Важно:** Нельзя одновременно запускать полный `docker compose up -d` (все контейнеры) и проекты в Visual Studio — возникнет конфликт портов (5432, 6379, 8080). Выбирайте что-то одно.
### HTTPS для WebClient

При запуске из Visual Studio открывайте https://localhost:7057. Оба профиля Kestrel слушают HTTPS. При запуске всего проекта через Compose используйте https://localhost:5001. Порт 5000 перенаправляет обычные переходы на HTTPS. Вход по HTTP отклоняется.

Перед первым запуском полного Compose выполните команду создания сертификата выше в PowerShell 7. Скрипт создаёт отдельный самоподписанный сертификат localhost в домашнем каталоге вне репозитория. Он не меняет системное доверие. Браузер может предупредить о неизвестном издателе. Для собственного сертификата укажите ANON_TLS_DIR с файлами localhost.crt и localhost.key в PEM, доступными для чтения пользователю контейнера. Не передавайте закрытый ключ другим людям. При внешнем развёртывании нужен доверенный сертификат и соответствующий адрес WebClient для ссылок в письмах.
