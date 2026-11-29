namespace Analytics.Models
{
    /// <summary>
    /// Обезличенный бюллетень с ответами (таблица ballots).
    /// </summary>
    public class Ballot
    {
        /// <summary>Уникальный идентификатор бюллетеня.</summary>
        public Guid Id { get; set; }

        /// <summary>Идентификатор шаблона анкеты, к которому относится бюллетень.</summary>
        public Guid SurveyTemplateId { get; set; }

        /// <summary>Дата отправки анкеты.</summary>
        public DateOnly SubmittedDate { get; set; }

        /// <summary>
        /// Идентификатор студента, отправившего бюллетень.
        /// (Добавлено для совместимости с новой схемой БД).
        /// </summary>
        public Guid? StudentId { get; set; }
    }
}