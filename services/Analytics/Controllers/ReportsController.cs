using Analytics.DataDb;
using Analytics.Models;
using Analytics.Models.Dtos;
using Analytics.Services;
using ClosedXML.Excel; // <-- Обязательно для работы с Excel
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace Analytics.Controllers
{
    /// <summary>
    /// Контроллер для работы с аналитическими отчетами (C-05).
    /// Предоставляет доступ к агрегированным данным (O-07) и выгрузке файлов (O-10).
    /// </summary>
    [ApiController]
    public class ReportsController : ControllerBase
    {
        /// <summary>Контекст базы данных для выполнения запросов к PostgreSQL.</summary>
        private readonly AnalyticsDbContext _db;


        /// <summary>Сервис для работы с файловым хранилищем MinIO.</summary>
        private readonly MinioService _minio;

        /// <summary>
        /// Конструктор контроллера. Зависимости внедряются через DI-контейнер.
        /// </summary>
        public ReportsController(AnalyticsDbContext db, MinioService minio)
        {
            _db = db;
            _minio = minio;
        }

        /// <summary>
        /// O-07: GET /api/reports/aggregated — получение агрегированного обезличенного отчета.
        /// Вычисляет средние оценки по дисциплинам и преподавателям с поддержкой фильтрации и пагинации.
        /// Доступно только ролям teacher (2) и admin (3).
        /// </summary>
        /// <param name="disciplineId">Фильтр по идентификатору дисциплины (опционально).</param>
        /// <param name="periodId">Фильтр по идентификатору периода (опционально).</param>
        /// <param name="teacherId">Фильтр по идентификатору преподавателя (опционально).</param>
        /// <param name="limit">Количество записей для пагинации (по умолчанию 20).</param>
        /// <param name="offset">Смещение для пагинации (по умолчанию 0).</param>
        /// <param name="ct">Токен отмены операции.</param>
        /// <returns>Объект с массивом агрегированных записей и метаданными пагинации.</returns>
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        [HttpGet("/api/reports/aggregated")]
        [Authorize(Roles = "2,3")]
        public async Task<IActionResult> GetAggregatedReport(
            [FromQuery] Guid? disciplineId,
            [FromQuery] Guid? periodId,
            [FromQuery] Guid? teacherId,
            [FromQuery] int limit = 20,
            [FromQuery] int offset = 0,
            CancellationToken ct = default)
        {
            // 1. Извлекаем идентификатор текущего пользователя из JWT-токена.
            var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!Guid.TryParse(userIdClaim, out var userId))
                return Unauthorized();

            // 2. Проверяем роль. Если это преподаватель, он должен видеть ТОЛЬКО свои отчеты.
            var isTeacher = User.IsInRole("2");
            Guid? forcedTeacherId = null;

            if (isTeacher)
            {
                var teacher = await _db.Teachers.AsNoTracking().FirstOrDefaultAsync(t => t.UserId == userId, ct);
                if (teacher == null)
                    return Forbid();

                forcedTeacherId = teacher.Id;
            }

            // 4. Формируем базовый запрос к БД.
            var query = _db.SurveyTemplates.AsNoTracking()
                .Include(s => s.Period)
                .Include(s => s.Discipline)
                .Include(s => s.Teacher).ThenInclude(t => t.User)
                .Where(s => s.Period.StatusId == 3 || s.Period.StatusId == 4)  // ← ТОЛЬКО closed (3) и archived (4)
                .AsQueryable();

            // 5. Применяем фильтры.
            if (forcedTeacherId.HasValue)
                query = query.Where(s => s.TeacherId == forcedTeacherId.Value);
            else if (teacherId.HasValue)
                query = query.Where(s => s.TeacherId == teacherId.Value);

            if (disciplineId.HasValue)
                query = query.Where(s => s.DisciplineId == disciplineId.Value);

            if (periodId.HasValue)
                query = query.Where(s => s.PeriodId == periodId.Value);

            // 6. Пагинация.
            var total = await query.CountAsync(ct);
            var templates = await query.OrderBy(s => s.Discipline.Name).ThenBy(s => s.Id).Skip(offset).Take(limit).ToListAsync(ct);

            // Для O-07 достаточно оценки и признака наличия текста. Сам отзыв не загружаем.
            var templateIds = templates.Select(t => t.Id).ToList();
            var summaries = await ReviewStatistics.LoadAsync(_db, templateIds.ToArray(), ct);

            var allAnswers = await _db.Answers.AsNoTracking()
                .Where(a => _db.Questions.Where(q => templateIds.Contains(q.SurveyTemplateId)).Select(q => q.Id).Contains(a.QuestionId))
                .Select(a => new { a.QuestionId, a.ValueInt, HasText = !string.IsNullOrWhiteSpace(a.ValueText) })
                .ToListAsync(ct);

            var questionToTemplate = await _db.Questions.AsNoTracking()
                .Where(q => templateIds.Contains(q.SurveyTemplateId))
                .ToDictionaryAsync(q => q.Id, q => q.SurveyTemplateId, ct);

            // 8. Вычисляем средние значения и формируем DTO.
            var items = templates.Select(t =>
            {
                var tAnswers = allAnswers.Where(a => questionToTemplate[a.QuestionId] == t.Id).ToList();

                var numericAnswers = tAnswers.Where(a => a.ValueInt != null).ToList();
                var textAnswers = tAnswers.Where(a => a.HasText).ToList();

                var avg = numericAnswers.Any() ? numericAnswers.Average(a => a.ValueInt!.Value) : 0;

                return new AggregatedReportItemDto
                {
                    DisciplineId = t.DisciplineId,
                    DisciplineName = t.Discipline.Name,
                    TeacherId = t.TeacherId,
                    TeacherName = t.Teacher.User.FullName,
                    PeriodId = t.PeriodId,
                    PeriodName = t.Period.Name,
                    AverageScore = Math.Round(avg, 2),
                    ResponseCount = numericAnswers.Count,
                    TextResponsesCount = textAnswers.Count, // Считаем текстовые ответы
                    Sentiment = summaries.GetValueOrDefault(t.Id)
                };
            }).ToList();

            var result = new AggregatedReportResponseDto
            {
                Items = items,
                Total = total,
                Limit = limit,
                Offset = offset
            };

            return Ok(result);
        }

        /// <summary>
        /// O-10: POST /api/admin/export — формирование и выгрузка сводного отчета в формате Excel (XLSX).
        /// 
        /// Специальный случай (анкета "Лучший преподаватель"):
        ///   если в периоде есть шаблон с Discipline.Code == "BEST", для него создаётся
        ///   ОТДЕЛЬНЫЙ ЛИСТ с агрегацией по преподавателям (по вопросам анкеты),
        ///   отсортированный по убыванию среднего балла.
        /// 
        /// Остальные анкеты выгружаются как раньше: "Сводка" + лист на каждый шаблон.
        /// Если в периоде только BEST-анкета — файл состоит из одного листа.
        /// 
        /// Доступно только роли admin (3).
        /// </summary>
        [HttpPost("/api/admin/export")]
        [Authorize(Roles = "3")]
        public async Task<IActionResult> ExportReport([FromBody] ExportRequestDto request,
            [FromHeader(Name = "Idempotency-Key")] string? key, CancellationToken ct)
        {
            if (!Guid.TryParse(key, out var idempotencyKey))
                return BadRequest(new { message = "Заголовок Idempotency-Key обязателен (UUID)." });

            if (!Guid.TryParse(User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var userId))
                return Unauthorized();

            var existingExport = await _db.Exports.AsNoTracking()
                .FirstOrDefaultAsync(e => e.IdempotencyKey == idempotencyKey, ct);

            if (existingExport != null)
            {
                if (existingExport.CreatedBy != userId || existingExport.PeriodId != request.PeriodId)
                    return Conflict(new { message = "Ключ уже использован для другой выгрузки." });

                var remaining = existingExport.ExpiresAt - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    return Conflict(new { message = "Срок ссылки истёк. Создайте выгрузку с новым ключом." });

                var url = _minio.GetPreSignedUrl(existingExport.ObjectKey, remaining);
                return Ok(new ExportResponseDto { ExportId = existingExport.Id, DownloadUrl = url, ExpiresAt = existingExport.ExpiresAt, Status = "ready" });
            }

            var periodName = await _db.Periods.AsNoTracking()
        .Where(p => p.Id == request.PeriodId).Select(p => p.Name).FirstOrDefaultAsync(ct) ?? "Отчет";

            // Загружаем ВСЕ шаблоны периода (включая потенциальный BEST).
            var templates = await _db.SurveyTemplates.AsNoTracking()
        .Include(s => s.Discipline).Include(s => s.Teacher).ThenInclude(t => t.User)
        .Where(s => s.PeriodId == request.PeriodId)
        .ToListAsync(ct);

            if (!templates.Any())
                return NotFound(new { message = "За выбранный период нет анкет." });

            var templateIds = templates.Select(t => t.Id).ToList();
            // Only the administrator's detailed export contains individual classifications.
            var classifications = await _db.Database.SqlQuery<ExportClassification>($"""
                SELECT a.id AS answer_id, j.state, st.code AS sentiment,
                       c.topics::text AS topics, c.confidence
                FROM answers a
                JOIN ballots b ON b.id = a.ballot_id
                JOIN survey_templates t ON t.id = b.survey_template_id
                JOIN periods p ON p.id = t.period_id AND p.status_id IN (3, 4)
                LEFT JOIN llm_jobs j ON j.answer_id = a.id
                LEFT JOIN llm_classifications c ON c.answer_id = a.id
                LEFT JOIN sentiment_types st ON st.id = c.sentiment_id
                WHERE t.period_id = {request.PeriodId} AND a.value_text IS NOT NULL
                """).ToDictionaryAsync(x => x.AnswerId, ct);

            // Общие загрузки — понадобятся и для BEST, и для обычных.
            var allQuestions = await _db.Questions.AsNoTracking()
        .Where(q => templateIds.Contains(q.SurveyTemplateId))
        .OrderBy(q => q.Id)
        .ToListAsync(ct);

            var allBallots = await _db.Ballots.AsNoTracking()
        .Where(b => templateIds.Contains(b.SurveyTemplateId))
        .ToListAsync(ct);

            var questionIds = allQuestions.Select(q => q.Id).ToList();
            var allAnswers = await _db.Answers.AsNoTracking()
        .Where(a => questionIds.Contains(a.QuestionId))
        .ToListAsync(ct);

            // Разделяем шаблоны: BEST — на отдельный лист, остальные — как обычно.
            var bestTemplate = templates.FirstOrDefault(t => t.Discipline.Code == "BEST");
            var regularTemplates = templates.Where(t => t.Discipline.Code != "BEST").ToList();

            using var workbook = new XLWorkbook();

            // =========================================================
            // ЛИСТ "ЛУЧШИЙ ПРЕПОДАВАТЕЛЬ" (если есть BEST-шаблон)
            // =========================================================
            if (bestTemplate != null)
            {
                var bestSheet = workbook.Worksheets.Add("Лучший преподаватель");

                bestSheet.Cell(1, 1).Value = "Преподаватель";
                bestSheet.Cell(1, 2).Value = "Средний балл";
                bestSheet.Cell(1, 3).Value = "Количество оценок";
                bestSheet.Row(1).Style.Font.Bold = true;
                bestSheet.Row(1).Style.Fill.BackgroundColor = XLColor.LightGray;

                // Берём только данные BEST-шаблона.
                var bestQuestionIds = allQuestions
            .Where(q => q.SurveyTemplateId == bestTemplate.Id)
            .Select(q => q.Id).ToHashSet();

                var bestBallotIds = allBallots
            .Where(b => b.SurveyTemplateId == bestTemplate.Id)
            .Select(b => b.Id).ToHashSet();

                var bestAnswers = allAnswers
            .Where(a => bestBallotIds.Contains(a.BallotId) && bestQuestionIds.Contains(a.QuestionId))
            .ToList();

                // Агрегируем по каждому вопросу (то есть по каждому преподавателю).
                var bestRows = allQuestions
            .Where(q => q.SurveyTemplateId == bestTemplate.Id)
            .OrderBy(q => q.Id)
            .Select(q =>
            {
                var qAnswers = bestAnswers
                    .Where(a => a.QuestionId == q.Id && a.ValueInt.HasValue)
                    .ToList();
                var avg = qAnswers.Any() ? Math.Round(qAnswers.Average(a => a.ValueInt!.Value), 2) : 0;
                return new { Name = q.Text, Avg = avg, Count = qAnswers.Count };
            })
            .OrderByDescending(x => x.Avg)
            .ThenByDescending(x => x.Count)
            .ToList();

                int bestRow = 2;
                foreach (var r in bestRows)
                {
                    bestSheet.Cell(bestRow, 1).Value = r.Name;
                    bestSheet.Cell(bestRow, 2).Value = r.Avg;
                    bestSheet.Cell(bestRow, 3).Value = r.Count;
                    bestRow++;
                }

                // Подсветка победителя (если есть хоть одна оценка).
                if (bestRows.Any() && bestRows[0].Avg > 0)
                {
                    bestSheet.Row(2).Style.Fill.BackgroundColor = XLColor.LightGreen;
                    bestSheet.Row(2).Style.Font.Bold = true;
                }

                bestSheet.Columns().AdjustToContents();
            }

            // =========================================================
            // ОБЫЧНЫЕ АНКЕТЫ (Сводка + лист на каждый шаблон)
            // =========================================================
            if (regularTemplates.Any())
            {
                var regularTemplateIds = regularTemplates.Select(t => t.Id).ToHashSet();
                var regularQuestions = allQuestions.Where(q => regularTemplateIds.Contains(q.SurveyTemplateId)).ToList();
                var regularQuestionIds = regularQuestions.Select(q => q.Id).ToHashSet();
                var regularBallotIds = allBallots.Where(b => regularTemplateIds.Contains(b.SurveyTemplateId)).Select(b => b.Id).ToHashSet();
                var regularAnswers = allAnswers
            .Where(a => regularBallotIds.Contains(a.BallotId) && regularQuestionIds.Contains(a.QuestionId))
            .ToList();

                // 1. ЛИСТ "СВОДКА"
                var summarySheet = workbook.Worksheets.Add("Сводка");
                summarySheet.Cell(1, 1).Value = "Код дисциплины";
                summarySheet.Cell(1, 2).Value = "Название дисциплины";
                summarySheet.Cell(1, 3).Value = "Преподаватель";
                summarySheet.Cell(1, 4).Value = "Средний балл";
                summarySheet.Cell(1, 5).Value = "Кол-во оценок";
                summarySheet.Cell(1, 6).Value = "Кол-во текстовых ответов";
                summarySheet.Row(1).Style.Font.Bold = true;

                int summaryRow = 2;
                foreach (var t in regularTemplates)
                {
                    var tQuestionIds = regularQuestions.Where(q => q.SurveyTemplateId == t.Id).Select(q => q.Id).ToHashSet();
                    var tAnswers = regularAnswers.Where(a => tQuestionIds.Contains(a.QuestionId)).ToList();
                    var numericAnswers = tAnswers.Where(a => a.ValueInt != null).ToList();
                    var textAnswers = tAnswers.Where(a => !string.IsNullOrWhiteSpace(a.ValueText)).ToList();
                    var avg = numericAnswers.Any() ? Math.Round(numericAnswers.Average(a => a.ValueInt!.Value), 2) : 0;

                    summarySheet.Cell(summaryRow, 1).Value = t.Discipline.Code;
                    summarySheet.Cell(summaryRow, 2).Value = t.Discipline.Name;
                    summarySheet.Cell(summaryRow, 3).Value = t.Teacher.User.FullName;
                    summarySheet.Cell(summaryRow, 4).Value = avg;
                    summarySheet.Cell(summaryRow, 5).Value = numericAnswers.Count;
                    summarySheet.Cell(summaryRow, 6).Value = textAnswers.Count;
                    summaryRow++;
                }
                summarySheet.Columns().AdjustToContents();

                // 2. ЛИСТЫ ДЛЯ КАЖДОЙ ОБЫЧНОЙ АНКЕТЫ
                foreach (var template in regularTemplates)
                {
                    var rawSheetName = $"{template.Discipline.Code}_{template.Teacher.User.FullName}";
                    var invalidChars = new[] { ':', '\\', '/', '?', '*', '[', ']' };
                    var cleanSheetName = string.Join("_", rawSheetName.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries));
                    if (cleanSheetName.Length > 31)
                        cleanSheetName = cleanSheetName.Substring(0, 31).TrimEnd('_', ' ');

                    var worksheet = workbook.Worksheets.Add(cleanSheetName);

                    var templateQuestions = regularQuestions.Where(q => q.SurveyTemplateId == template.Id).ToList();

                    var columnMap = new List<(long QuestionId, bool IsAi)>();
                    int col = 1;
                    foreach (var q in templateQuestions)
                    {
                        worksheet.Cell(1, col).Value = q.Text;
                        worksheet.Cell(1, col).Style.Font.Bold = true;
                        worksheet.Cell(1, col).Style.Alignment.WrapText = true;
                        columnMap.Add((q.Id, false));
                        col++;

                        if (q.TypeId == 2)
                        {
                            worksheet.Cell(1, col).Value = $"Оценка ИИ (для: {q.Text})";
                            worksheet.Cell(1, col).Style.Font.Bold = true;
                            worksheet.Cell(1, col).Style.Font.FontColor = XLColor.DarkBlue;
                            worksheet.Cell(1, col).Style.Alignment.WrapText = true;
                            columnMap.Add((q.Id, true));
                            col++;
                        }
                    }

                    var templateBallots = allBallots.Where(b => b.SurveyTemplateId == template.Id).ToList();
                    int row = 2;
                    foreach (var ballot in templateBallots)
                    {
                        var ballotAnswers = regularAnswers.Where(a => a.BallotId == ballot.Id).ToList();
                        for (int i = 0; i < columnMap.Count; i++)
                        {
                            var map = columnMap[i];
                            int currentCol = i + 1;
                            if (!map.IsAi)
                            {
                                var ans = ballotAnswers.FirstOrDefault(a => a.QuestionId == map.QuestionId);
                                if (ans != null)
                                {
                                    if (ans.ValueInt.HasValue)
                                        worksheet.Cell(row, currentCol).Value = ans.ValueInt.Value;
                                    else if (!string.IsNullOrWhiteSpace(ans.ValueText))
                                        worksheet.Cell(row, currentCol).Value = ans.ValueText;
                                }
                            }
                            else
                            {
                                var answer = ballotAnswers.FirstOrDefault(a => a.QuestionId == map.QuestionId);
                                var cell = worksheet.Cell(row, currentCol);
                                cell.Value = answer == null || string.IsNullOrWhiteSpace(answer.ValueText)
                                    ? "—"
                                    : classifications.GetValueOrDefault(answer.Id)?.Display() ?? "Нет результата";
                                cell.Style.Alignment.WrapText = true;
                            }
                        }
                        row++;
                    }
                    worksheet.Columns().AdjustToContents();
                    for (int i = 0; i < columnMap.Count; i++)
                        if (columnMap[i].IsAi) worksheet.Column(i + 1).Width = 48;
                    worksheet.RowsUsed().AdjustToContents();
                }
            }

            // =========================================================
            // СОХРАНЕНИЕ
            // =========================================================
            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            stream.Position = 0;

            var safePeriodName = string.Join("_", periodName.Split(Path.GetInvalidFileNameChars()));
            var fileName = $"Отчет {safePeriodName} {DateTime.UtcNow:ddMMyyyy_HHmmss}.xlsx";

            var objectKey = await _minio.UploadFileAsync(
        stream.ToArray(),
        fileName,
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ct);

            var expiresAt = DateTime.UtcNow.AddHours(1);
            var export = new Export
            {
                Id = Guid.NewGuid(),
                CreatedBy = userId,
                PeriodId = request.PeriodId,
                FormatId = 2,
                StatusId = 2,
                IdempotencyKey = idempotencyKey,
                ObjectKey = objectKey,
                ExpiresAt = expiresAt
            };

            _db.Exports.Add(export);
            await _db.SaveChangesAsync(ct);

            var downloadUrl = _minio.GetPreSignedUrl(objectKey, TimeSpan.FromHours(1));

            return Ok(new ExportResponseDto
            {
                ExportId = export.Id,
                DownloadUrl = downloadUrl,
                ExpiresAt = expiresAt,
                Status = "ready"
            });
        }

        private sealed record ExportClassification(long AnswerId, string? State, string? Sentiment,
            string? Topics, decimal? Confidence)
        {
            public string Display()
            {
                if (Sentiment is null || Confidence is null || Topics is null)
                    return State switch
                    {
                        "pending" or "sent" => "В обработке",
                        "skipped" => "Анализ пропущен",
                        "failed" => "Ошибка анализа",
                        _ => "Нет результата"
                    };

                var sentiment = Sentiment switch
                {
                    "positive" => "Положительная",
                    "negative" => "Отрицательная",
                    "neutral" => "Нейтральная",
                    _ => "Не определена"
                };
                var topics = System.Text.Json.JsonSerializer.Deserialize<string[]>(Topics) ?? [];
                var labels = topics.Select(topic => topic switch
                {
                    "explanation" => "объяснение материала",
                    "practice" => "практика",
                    "workload" => "нагрузка",
                    "feedback" => "обратная связь",
                    "organization" => "организация занятий",
                    _ => "другая тема"
                });
                var list = topics.Length == 0 ? "не определены" : string.Join(", ", labels);
                return $"Тональность: {sentiment}\nТемы: {list}\nУверенность модели: {Confidence.Value:0.##%}";
            }
        }
    }
}