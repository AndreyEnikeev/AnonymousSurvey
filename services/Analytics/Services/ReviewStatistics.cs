using Analytics.DataDb;
using Analytics.Models.Dtos;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Analytics.Services;

public static class ReviewStatistics
{
    private const int MinimumParticipants = 5;

    private sealed record Row(Guid Template, Guid? Participant, string? State, string? Label, string? Topics);

    public static async Task<Dictionary<Guid, ReviewSummary>> LoadAsync(
        AnalyticsDbContext db, Guid[] authorizedTemplates, CancellationToken ct)
    {
        if (authorizedTemplates.Length == 0) return new();
        // IDs stay inside Analytics and are used only to count distinct participants.
        var rows = await db.Database.SqlQuery<Row>($"""
            SELECT b.survey_template_id AS "Template", b.student_id AS "Participant",
                   j.state AS "State", s.code AS "Label", c.topics::text AS "Topics"
            FROM ballots b
            JOIN survey_templates t ON t.id=b.survey_template_id
            JOIN periods p ON p.id=t.period_id AND p.status_id IN (3,4)
            JOIN answers a ON a.ballot_id=b.id
            LEFT JOIN llm_jobs j ON j.answer_id=a.id
            LEFT JOIN llm_classifications c ON c.answer_id=a.id
            LEFT JOIN sentiment_types s ON s.id=c.sentiment_id
            WHERE b.survey_template_id=ANY({authorizedTemplates}) AND btrim(a.value_text)<>''
            """).ToListAsync(ct);
        return rows.GroupBy(r => r.Template).ToDictionary(g => g.Key, g => Summarize(g.ToArray()));
    }

    private static ReviewSummary Summarize(Row[] rows)
    {
        if (rows.Any(r => r.State is "pending" or "sent")) return new("processing");
        var done = rows.Where(r => r.State == "done" && r.Label != null && r.Participant != null).ToArray();
        if (done.Length == 0) return new(rows.All(r => r.State == null) ? "not_started" : "unavailable");
        var people = done.Select(r => r.Participant).Distinct().Count();
        if (people < MinimumParticipants) return new("hidden");

        bool Safe(IEnumerable<Row> group)
        {
            var n = group.Select(r => r.Participant).Distinct().Count();
            return n >= MinimumParticipants && people - n >= MinimumParticipants;
        }
        // Withhold the entire distribution if a small bucket could be inferred by subtraction.
        var groups = done.GroupBy(r => r.Label!).ToArray();
        var labels = groups.All(g => Safe(g))
            ? groups.ToDictionary(g => g.Key, g => g.Count()) : new Dictionary<string,int>();
        var topics = done.SelectMany(r => (JsonSerializer.Deserialize<string[]>(r.Topics!) ?? [])
                .Distinct().Select(topic => (topic, row:r)))
            .GroupBy(x => x.topic).Where(g => Safe(g.Select(x => x.row)))
            .ToDictionary(g => g.Key, g => g.Count());
        return new(done.Length == rows.Length ? "ready" : "partial", done.Length, labels, topics);
    }
}
