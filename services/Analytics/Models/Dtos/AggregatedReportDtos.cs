namespace Analytics.Models.Dtos
{
    public sealed record ReviewSummary(string State, int? Count = null,
        Dictionary<string,int>? Sentiments = null, Dictionary<string,int>? Topics = null);

    public class AggregatedReportItemDto
    {
        /// <summary>
        /// Уникальный идентификатор дисциплины.
        /// </summary>
        public Guid DisciplineId { get; init; }

        /// <summary>
        /// Уникальный идентификатор преподавателя.
        /// </summary>
        public Guid TeacherId { get; init; }

        /// <summary>
        /// Уникальный идентификатор периода анкетирования.
        /// </summary>
        public Guid PeriodId { get; init; }

        /// <summary>
        /// Средняя оценка по всем вопросам шкалы (1–5).
        /// Округляется до двух знаков после запятой.
        /// </summary>
        public double AverageScore { get; init; }

        /// <summary>
        /// Общее количество полученных ответов на вопросы с оценкой.
        /// </summary>
        public int ResponseCount { get; init; }

        /// <summary>Количество текстовых комментариев (добавлено).</summary>
        public int TextResponsesCount { get; init; }
        public ReviewSummary? Sentiment { get; init; }

        /// <summary>
        /// Название дисциплины
        /// </summary>
        public string DisciplineName { get; init; } = string.Empty;

        /// <summary>
        /// ФИО преподавателя
        /// </summary>
        public string TeacherName { get; init; } = string.Empty;

        /// <summary>
        /// Название периода
        /// </summary>
        public string PeriodName { get; init; } = string.Empty;
    }

    /// <summary>
    /// Ответ на запрос агрегированного отчета (DTO).
    /// Содержит список записей и метаданные пагинации.
    /// </summary>
    public class AggregatedReportResponseDto
    {
        /// <summary>
        /// Список агрегированных записей.
        /// </summary>
        public IEnumerable<AggregatedReportItemDto> Items { get; init; } = new List<AggregatedReportItemDto>();

        /// <summary>
        /// Общее количество записей в базе данных, удовлетворяющих фильтрам (для пагинации).
        /// </summary>
        public int Total { get; init; }

        /// <summary>
        /// Примененное ограничение на количество возвращаемых записей.
        /// </summary>
        public int Limit { get; init; }

        /// <summary>
        /// Примененное смещение для пагинации.
        /// </summary>
        public int Offset { get; init; }
    }
}