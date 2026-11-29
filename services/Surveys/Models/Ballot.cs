namespace Surveys.Models
{
    /// <summary>
    /// Обезличенный факт отправки анкеты (таблица ballots).
    /// ВАЖНО: добавлено поле StudentId по требованию преподавателя. 
    /// Это разрушает анонимность, но оставлено как nullable для совместимости с seed-данными.
    /// </summary>
    public class Ballot
    {
        /// <summary>Уникальный идентификатор бюллетеня (GUID).</summary>
        public Guid Id { get; set; }

        /// <summary>Ссылка на шаблон анкеты, по которому голосовали (survey_templates.id).</summary>
        public Guid SurveyTemplateId { get; set; }

        /// <summary>Дата отправки анкеты (без времени, чтобы нельзя было сопоставить по секундам).</summary>
        public DateOnly SubmittedDate { get; set; }

        /// <summary>
        /// Идентификатор студента, отправившего бюллетень.
        /// Может быть NULL для старых записей из seed.sql.
        /// </summary>
        public Guid? StudentId { get; set; }
    }
}