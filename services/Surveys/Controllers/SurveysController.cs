using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;
using Surveys.DataDb;
using Surveys.Models;
using Surveys.Models.Dtos;
using Surveys.Services;
using System.Security.Claims;
using System.Text.Json;

namespace Surveys.Controllers
{
    /// <summary>
    /// Эндпоинты сервиса анкетирования (C-04).
    /// Проверка ролей — здесь, в Surveys. Gateway ролей не проверяет.
    /// </summary>
    [ApiController]
    [Route("api/surveys")]
    public class SurveysController : ControllerBase
    {
        /// <summary>Контекст БД для чтения анкет и связанных сущностей.</summary>
        private readonly AppDbContext _db;
        private readonly IConnectionMultiplexer _redis;
        private readonly AnswerEncryptionService _encryption;

        private sealed record CachedSubmission(string Fingerprint, SubmitSurveyResponse Response);

        /// <summary>Конструктор: ASP.NET Core внедряет зависимость.</summary>
        public SurveysController(
                AppDbContext db,
                IConnectionMultiplexer redis,
                AnswerEncryptionService encryption)   // ← добавили
        {
            _db = db;
            _redis = redis;
            _encryption = encryption;
        }

        /// <summary>
        /// O-13: GET /api/surveys/{surveyId} — структура активной анкеты для заполнения.
        /// Доступно только роли student (1).
        /// </summary>
        /// <param name="surveyId">Идентификатор анкеты.</param>
        /// <param name="ct">Токен отмены запроса.</param>
        [HttpGet("{surveyId:guid}")]
        [Authorize(Roles = "1")]
        public async Task<IActionResult> GetSurvey(Guid surveyId, CancellationToken ct)
        {
            // 1) Идентификатор студента — из токена, а НЕ из query/body.
            //    Клиент не должен иметь возможности подставить чужой userId.
            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                           ?? User.FindFirst("sub")?.Value;
            if (!Guid.TryParse(userIdClaim, out var studentId))
                return Unauthorized();

            // 2) Загружаем анкету со всеми связанными сущностями.
            //    AsNoTracking — только чтение, EF Core не будет держать объекты в контексте.
            var survey = await _db.SurveyTemplates
                .AsNoTracking()
                .Include(s => s.Period)             // загрузи Period (JOIN periods)
                    .ThenInclude(p => p.Status)     // и его Status (JOIN period_statuses)
                .Include(s => s.Status)             // загрузи Status анкеты (JOIN survey_statuses)
                .Include(s => s.Discipline)         // загрузи Discipline (JOIN disciplines)
                .Include(s => s.Teacher)            // загрузи Teacher (JOIN teachers)
                    .ThenInclude(t => t.User)       // и его User (JOIN users)
                .Include(s => s.Questions)          // загрузи все Questions (JOIN questions)
                    .ThenInclude(q => q.Type)       // и их Type (JOIN question_types)
                .FirstOrDefaultAsync(s => s.Id == surveyId, ct);

            if (survey is null)
                return NotFound(new { message = "Анкета не найдена." });

            // 3) Проверка права на объект: анкета активна, период открыт.
            //    Если нет — 403 (а не 404), чтобы клиент понял: анкета есть, но недоступна.
            if (survey.Status.Code != "active" || survey.Period.Status.Code != "open")
                return StatusCode(StatusCodes.Status403Forbidden,
                    new { message = "Анкета не активна или недоступна." });

            // 4) Проверяем, отправлял ли уже этот студент данную анкету.
            //    voter_checkins знает «кто голосовал», но не «что ответил».
            var alreadySubmitted = await _db.VoterCheckins
                .AnyAsync(vc => vc.StudentId == studentId
                             && vc.SurveyTemplateId == surveyId
                             && vc.HasVoted, ct);

            // 5) Формируем DTO. Только поля из контракта O-13, без лишнего.
            var dto = new SurveyDetailsDto
            {
                SurveyId = survey.Id,
                Title = $"{survey.Discipline.Name} — {survey.Teacher.User.FullName}",
                PeriodId = survey.PeriodId,
                Status = survey.Status.Code,
                AlreadySubmitted = alreadySubmitted,
                Questions = survey.Questions
                    .OrderBy(q => q.Id)
                    .Select(q => new QuestionDto
                    {
                        QuestionId = q.Id,
                        Text = q.Text,
                        Type = q.Type.Code,
                        // Для шкалы 1–5 варианты фиксированные; для text — null.
                        Options = q.Type.Code == "scale"
                            ? new List<int> { 1, 2, 3, 4, 5 }
                            : null
                    })
                    .ToList()
            };

            return Ok(dto);
        }

        /// <summary>
        /// O-04: GET /api/surveys/active — список активных анкет для текущего студента.
        /// Доступно только роли student (1).
        /// </summary>
        [HttpGet("active")]
        [Authorize(Roles = "1")]
        public async Task<IActionResult> GetActiveSurveys(CancellationToken ct)
        {
            // 1) Идентификатор студента — из токена.
            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                           ?? User.FindFirst("sub")?.Value;
            if (!Guid.TryParse(userIdClaim, out var studentId))
                return Unauthorized();

            // 2) Загружаем только активные анкеты, у которых период открыт.
            //    Сразу включаем связи для формирования заголовка.
            var surveys = await _db.SurveyTemplates
                .AsNoTracking()
                .Include(s => s.Period).ThenInclude(p => p.Status)
                .Include(s => s.Status)
                .Include(s => s.Discipline)
                .Include(s => s.Teacher).ThenInclude(t => t.User)
                .Where(s => s.Status.Code == "active" && s.Period.Status.Code == "open")
                .OrderBy(s => s.Period.EndDate) // сначала те, что скоро закроются
                .ToListAsync(ct);

            if (!surveys.Any())
                return Ok(new List<SurveyListItemDto>());

            // 3) Одним запросом узнаем, на какие из этих анкет студент уже ответил.
            var surveyIds = surveys.Select(s => s.Id).ToList();
            var votedSurveyIds = await _db.VoterCheckins
                .AsNoTracking()
                .Where(vc => vc.StudentId == studentId
                          && surveyIds.Contains(vc.SurveyTemplateId)
                          && vc.HasVoted)
                .Select(vc => vc.SurveyTemplateId)
                .ToListAsync(ct);

            // 4) Формируем DTO.
            var result = surveys.Select(s => new SurveyListItemDto
            {
                SurveyId = s.Id,
                Title = $"{s.Discipline.Name} — {s.Teacher.User.FullName}",
                PeriodId = s.PeriodId,
                PeriodName = s.Period.Name,
                AlreadySubmitted = votedSurveyIds.Contains(s.Id)
            }).ToList();

            return Ok(result);
        }


        /// <summary>
        /// O-05: POST /api/surveys/{surveyId}/submit — отправка ответов студентом.
        /// </summary>
        [HttpPost("{surveyId:guid}/submit")]
        [Authorize(Roles = "1")]
        public async Task<IActionResult> SubmitSurvey(Guid surveyId, [FromBody] SubmitSurveyRequest request,
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken ct)
        {
            // 1) Идентификатор студента берем из токена.
            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
            if (!Guid.TryParse(userIdClaim, out var studentId)) return Unauthorized();

            // 2) Проверка Idempotency-Key (защита от повторной отправки при сбоях сети).
            if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
                return BadRequest(new { message = "Нужен непустой Idempotency-Key длиной до 128 символов." });

            var cacheKey = $"idemp:submit:{studentId}:{idempotencyKey}";
            var fingerprint = _encryption.SubmissionFingerprint(
                JsonSerializer.SerializeToUtf8Bytes(new { studentId, surveyId, request.Answers }));
            var redisDb = _redis.GetDatabase();
            var cachedResult = await redisDb.StringGetAsync(cacheKey);
            if (cachedResult.HasValue)
            {
                // У старых квитанций нет отпечатка. Подтвердить совпадение невозможно.
                var cached = JsonSerializer.Deserialize<CachedSubmission>(cachedResult.ToString());
                if (cached?.Response == null || cached.Fingerprint != fingerprint)
                    return Conflict(new { message = "Ключ уже использован для другой отправки или старой квитанции." });

                return Accepted(cached.Response);
            }

            // 3) Загружаем анкету и проверяем её статус.
            var survey = await _db.SurveyTemplates
                .Include(s => s.Period).ThenInclude(p => p.Status)
                .Include(s => s.Status)
                .Include(s => s.Questions).ThenInclude(q => q.Type)
                .FirstOrDefaultAsync(s => s.Id == surveyId, ct);

            if (survey is null) return NotFound(new { message = "Анкета не найдена." });
            if (survey.Status.Code != "active" || survey.Period.Status.Code != "open")
                return StatusCode(StatusCodes.Status403Forbidden, new { message = "Анкета не активна." });

            // 4) Защита от накрутки (проверяем voter_checkins).
            var alreadyVoted = await _db.VoterCheckins
                .AnyAsync(vc => vc.StudentId == studentId && vc.SurveyTemplateId == surveyId && vc.HasVoted, ct);

            if (alreadyVoted) return StatusCode(StatusCodes.Status409Conflict, new { message = "Вы уже отправляли эту анкету." });

            // 5) Валидация ответов.
            var answerEntities = new List<Answer>();
            foreach (var ans in request.Answers)
            {
                var question = survey.Questions.FirstOrDefault(q => q.Id == ans.QuestionId);
                if (question is null) return BadRequest(new { message = $"Вопрос {ans.QuestionId} не принадлежит этой анкете." });

                short? valueInt = null;
                string? valueText = null;

                if (question.TypeId == 1) // Тип "scale" (1-5)
                {
                    if (!short.TryParse(ans.Value, out var val) || val < 1 || val > 5)
                        return BadRequest(new { message = $"Некорректная оценка для вопроса {question.Id} (ожидается 1-5)." });
                    valueInt = val;
                }
                else // Тип "text"
                {
                    if (ans.Value.Length > 2000) return BadRequest(new { message = "Текст ответа слишком длинный (макс. 2000)." });
                    valueText = ans.Value;
                }
                // Шифруем ответ. В БД попадает только encrypted_payload, а value_int/value_text — NULL.
                var encryptedPayload = _encryption.Encrypt(valueInt, valueText, survey.PeriodId);

                answerEntities.Add(new Answer
                {
                    QuestionId = question.Id,
                    ValueInt = null,          // намеренно: расшифруется при закрытии периода
                    ValueText = null,         // намеренно
                    EncryptedPayload = encryptedPayload
                });
            }

            // 6) Сохранение в транзакции (чтобы не было рассинхрона).
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            // Serialize the last submission against period closure, then recheck its status.
            await _db.Database.ExecuteSqlAsync($"SELECT id FROM periods WHERE id={survey.PeriodId} FOR SHARE", ct);
            if (!await _db.Periods.AnyAsync(p => p.Id == survey.PeriodId && p.Status.Code == "open", ct))
                return Conflict(new { message = "Период уже закрыт." });

            // 6.1 Факт голосования (знает КТО, но не знает ЧТО).
            _db.VoterCheckins.Add(new VoterCheckin { StudentId = studentId, SurveyTemplateId = surveyId, HasVoted = true });

            // Бюллетень связан со студентом. Не передавать эту связь модели.
            var ballot = new Ballot
            {
                Id = Guid.NewGuid(),
                SurveyTemplateId = surveyId,
                SubmittedDate = DateOnly.FromDateTime(DateTime.UtcNow),
                StudentId = studentId
            };
            _db.Ballots.Add(ballot);

            // 6.3 Сами ответы.
            foreach (var a in answerEntities)
            {
                a.BallotId = ballot.Id;
                _db.Answers.Add(a);
            }

            await _db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            // 7) Кэшируем результат идемпотентности.
            var response = new SubmitSurveyResponse
            {
                SubmissionId = ballot.Id,
                SubmittedAt = DateTime.UtcNow,
                Status = "accepted"
            };
            await redisDb.StringSetAsync(cacheKey,
                JsonSerializer.Serialize(new CachedSubmission(fingerprint, response)), TimeSpan.FromHours(24));

            return Accepted(response);
        }
        /// <summary>
        /// O-06: GET /api/my-surveys — история отправленных анкет текущего студента.
        /// Доступно только роли student (1).
        /// </summary>
        [HttpGet("/api/my-surveys")]
        [Authorize(Roles = "1")]
        public async Task<IActionResult> GetMySurveys(CancellationToken ct)
        {
            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
            if (!Guid.TryParse(userIdClaim, out var studentId)) return Unauthorized();

            // Получаем ID анкет, на которые студент уже ответил
            var votedSurveyIds = await _db.VoterCheckins
                .AsNoTracking()
                .Where(vc => vc.StudentId == studentId && vc.HasVoted)
                .Select(vc => vc.SurveyTemplateId)
                .ToListAsync(ct);

            if (!votedSurveyIds.Any())
                return Ok(new List<SurveyListItemDto>());

            // Загружаем сами анкеты по этим ID
            var surveys = await _db.SurveyTemplates
                .AsNoTracking()
                .Include(s => s.Discipline)
                .Include(s => s.Teacher).ThenInclude(t => t.User)
                .Include(s => s.Period)
                .Where(s => votedSurveyIds.Contains(s.Id))
                .OrderByDescending(s => s.Period.EndDate)
                .ToListAsync(ct);

            var result = surveys.Select(s => new SurveyListItemDto
            {
                SurveyId = s.Id,
                Title = $"{s.Discipline.Name} — {s.Teacher.User.FullName}",
                PeriodId = s.PeriodId,
                PeriodName = s.Period.Name,
                AlreadySubmitted = votedSurveyIds.Contains(s.Id)
            }).ToList();

            return Ok(result);
        }

        /// <summary>
        /// O-08: GET /api/admin/periods — список периодов анкетирования для администратора.
        /// Доступно только роли admin (3).
        /// </summary>
        [HttpGet("/api/admin/periods")]
        [Authorize(Roles = "3")]
        public async Task<IActionResult> GetPeriods([FromQuery] string? status, CancellationToken ct)
        {
            var query = _db.Periods
                .AsNoTracking()
                .Include(p => p.Status)
                .AsQueryable();

            // Фильтрация по статусу (если передан, например, ?status=open)
            if (!string.IsNullOrWhiteSpace(status))
            {
                query = query.Where(p => p.Status.Code == status);
            }

            var periods = await query
                .OrderByDescending(p => p.StartDate)
                .Select(p => new PeriodDto
                {
                    PeriodId = p.Id,
                    Name = p.Name,
                    StartDate = p.StartDate,
                    EndDate = p.EndDate,
                    Status = p.Status.Code
                })
                .ToListAsync(ct);

            return Ok(periods);
        }

        /// <summary>
        /// O-09: PATCH /api/admin/periods/{periodId} — изменение статуса периода.
        /// Доступно только роли admin (3).
        /// </summary>
        [HttpPatch("/api/admin/periods/{periodId:guid}")]
        [Authorize(Roles = "3")]
        public async Task<IActionResult> UpdatePeriodStatus(Guid periodId, [FromBody] UpdatePeriodStatusRequest request, CancellationToken ct)
        {
            // 1) Получаем ID администратора из токена (нужен для аудита).
            var adminIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
            if (!Guid.TryParse(adminIdClaim, out var adminId)) return Unauthorized();

            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            await _db.Database.ExecuteSqlAsync($"SELECT id FROM periods WHERE id={periodId} FOR UPDATE", ct);
            var period = await _db.Periods
                .Include(p => p.Status)
                .FirstOrDefaultAsync(p => p.Id == periodId, ct);

            if (period is null) return NotFound(new { message = "Период не найден." });

            var oldStatus = period.Status.Code;
            var newStatus = request.Status.ToLowerInvariant(); // Приводим к нижнему регистру (Open -> open)

            // 3) Проверка на конфликт: если статус уже такой, возвращаем 409 (как в контракте).
            if (oldStatus == newStatus)
                return Conflict(new { message = $"Период уже находится в статусе '{newStatus}'." });

            // 4) Проверка допустимости перехода.
            // Бизнес-правило: из архива нельзя вернуть период в работу.
            if (oldStatus == "archived")
                return BadRequest(new { message = "Нельзя изменить статус архивированного периода." });

            // 5) Ищем новый статус в справочнике (чтобы убедиться, что он существует).
            var statusEntity = await _db.PeriodStatuses.FirstOrDefaultAsync(s => s.Code == newStatus, ct);
            if (statusEntity is null)
                return BadRequest(new { message = $"Недопустимый статус: {newStatus}." });

            // 6) Обновляем статус периода.
            period.StatusId = statusEntity.Id;

            // 7) Записываем событие в журнал аудита (защита от непривилегированных действий).
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            _db.AuditEvents.Add(new AuditEvent
            {
                UserId = adminId,
                EventType = "period_status_changed",
                EntityType = "period",
                EntityId = period.Id.ToString(),
                Details = $"{{\"old\":\"{oldStatus}\",\"new\":\"{newStatus}\"}}", // Сохраняем, что было и что стало
                IpAddress = ip,
                CreatedAt = DateTime.UtcNow
            });

            if (newStatus == "closed")
                await DecryptAllAnswersForPeriodAsync(period.Id, ct);

            await _db.SaveChangesAsync(ct);
            if (newStatus == "closed")
                await EnqueueReviews(periodId, ct);
            await _db.Database.ExecuteSqlAsync($"""
                INSERT INTO period_events(period_id,period_name,old_status,new_status)
                VALUES ({periodId},{period.Name},{oldStatus},{newStatus})
                """, ct);
            await transaction.CommitAsync(ct);

            return Ok(new UpdatePeriodStatusResponse
            {
                PeriodId = period.Id,
                Status = newStatus,
                UpdatedAt = DateTime.UtcNow
            });
        }

        private Task<int> EnqueueReviews(Guid periodId, CancellationToken ct) =>
            _db.Database.ExecuteSqlAsync($"""
                INSERT INTO llm_jobs(answer_id)
                SELECT a.id FROM answers a
                JOIN ballots b ON b.id=a.ballot_id
                JOIN survey_templates t ON t.id=b.survey_template_id
                JOIN questions q ON q.id=a.question_id AND q.survey_template_id=t.id
                WHERE t.period_id={periodId} AND q.type_id=2
                  AND a.encrypted_payload IS NULL AND btrim(a.value_text)<>''
                ON CONFLICT (answer_id) DO NOTHING
                """, ct);

        // Explicit recovery for one period only. Never replay successful or screened reviews.
        [Authorize(Roles = "3")]
        [HttpPost("/api/admin/periods/{periodId:guid}/classification/retry")]
        public async Task<IActionResult> RetryClassification(Guid periodId, [FromQuery] bool includeMissing, CancellationToken ct)
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            await _db.Database.ExecuteSqlAsync($"SELECT id FROM periods WHERE id={periodId} FOR UPDATE", ct);
            if (!await _db.Periods.AnyAsync(p => p.Id == periodId &&
                    (p.Status.Code == "closed" || p.Status.Code == "archived"), ct))
                return Conflict(new { message = "Нужен закрытый или архивный период." });
            int added = includeMissing ? await EnqueueReviews(periodId, ct) : 0;
            int retried = await _db.Database.ExecuteSqlAsync($"""
                UPDATE llm_jobs j SET state='pending',attempts=0,reason=NULL,next_attempt=now(),updated_at=now()
                FROM answers a JOIN ballots b ON b.id=a.ballot_id
                JOIN survey_templates t ON t.id=b.survey_template_id
                WHERE j.answer_id=a.id AND t.period_id={periodId} AND j.state='failed'
                """, ct);
            _db.AuditEvents.Add(new AuditEvent {
                UserId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!),
                EventType = "classification_retry", EntityType = "period", EntityId = periodId.ToString(),
                Details = JsonSerializer.Serialize(new { added, retried, includeMissing }),
                IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown", CreatedAt = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Ok(new { added, retried });
        }

        /// <summary>
        /// Расшифровывает все зашифрованные ответы указанного периода.
        /// Вызывается при смене статуса периода на "closed".
        /// Заполняет value_int и value_text, а encrypted_payload очищает.
        /// </summary>
        private async Task DecryptAllAnswersForPeriodAsync(Guid periodId, CancellationToken ct)
        {
            // 1. Находим все survey_templates периода.
            var surveyIds = await _db.SurveyTemplates
        .Where(s => s.PeriodId == periodId)
        .Select(s => s.Id)
        .ToListAsync(ct);
            if (surveyIds.Count == 0) return;

            // 2. Все ballots этих анкет.
            var ballotIds = await _db.Ballots
        .Where(b => surveyIds.Contains(b.SurveyTemplateId))
        .Select(b => b.Id)
        .ToListAsync(ct);
            if (ballotIds.Count == 0) return;

            // 3. Только те ответы, которые ещё зашифрованы.
            var encryptedAnswers = await _db.Answers
        .Where(a => ballotIds.Contains(a.BallotId) && a.EncryptedPayload != null)
        .ToListAsync(ct);



            foreach (var answer in encryptedAnswers)
            {
                try
                {
                    var (vi, vt) = _encryption.Decrypt(answer.EncryptedPayload!, periodId);
                    answer.ValueInt = vi;
                    answer.ValueText = vt;
                    answer.EncryptedPayload = null; // чистим, чтобы не хранить лишнее
                }
                catch (Exception ex)
                {
                    // Если один ответ не расшифровался — падаем. Транзакция откатит всё.
                    // Лучше явно узнать о проблеме, чем оставить период «полу-открытым».

                    throw new InvalidOperationException(
                        $"Не удалось расшифровать ответ {answer.Id} периода {periodId}. Закрытие периода отменено.", ex);
                }
            }


        }

        /// <summary>
        /// Создание нового периода в статусе draft (D-20).
        /// </summary>
        [HttpPost("/api/admin/periods")]
        [Authorize(Roles = "3")]
        public async Task<IActionResult> CreatePeriod([FromBody] CreatePeriodRequest request, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(request.Name))
                return BadRequest(new { message = "Название периода обязательно." });

            if (request.EndDate < request.StartDate)
                return BadRequest(new { message = "Дата окончания не может быть раньше даты начала." });

            var adminIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
            if (!Guid.TryParse(adminIdClaim, out var adminId)) return Unauthorized();

            var period = new Period
            {
                Id = Guid.NewGuid(),
                Name = request.Name,
                StartDate = request.StartDate,
                EndDate = request.EndDate,
                StatusId = 1, // draft по умолчанию
                CreatedBy = adminId
            };

            _db.Periods.Add(period);
            await _db.SaveChangesAsync(ct);

            return Ok(new { id = period.Id, message = "Период успешно создан." });
        }
    }
}