using System.Text.Json;
using LlmOrchestrator.Contracts;
using LlmOrchestrator.DataDb;
using LlmOrchestrator.Services;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace LlmOrchestrator.Consumers;

public sealed class LlmClassificationConsumer(LlmDbContext db, LlmClient client,
    ILogger<LlmClassificationConsumer> log) : IConsumer<LlmClassificationRequested>
{
    private sealed record Review(string ValueText, int Attempts);

    public async Task Consume(ConsumeContext<LlmClassificationRequested> context)
    {
        var id = context.Message.AnswerId;
        var ct = context.CancellationToken;
        var review = await db.Database.SqlQuery<Review>($"""
            SELECT value_text, attempts
            FROM llm_pending_reviews WHERE answer_id={id}
            """).SingleOrDefaultAsync(ct);
        if (review is null) return; // stale delivery, completed or not yet eligible

        try
        {
            var result = await client.ClassifyAsync(review.ValueText, ct);
            var topics = JsonSerializer.Serialize(result.Topics);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            int claimed = await db.Database.ExecuteSqlAsync($"""
                UPDATE llm_jobs SET state='done',attempts=attempts+1,reason=NULL,updated_at=now()
                WHERE answer_id={id} AND state='sent' AND attempts={review.Attempts}
                  AND EXISTS (SELECT 1 FROM llm_pending_reviews WHERE answer_id={id})
                """, ct);
            if (claimed == 0) return;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO llm_classifications(answer_id,sentiment_id,topics,confidence)
                VALUES ({id},(SELECT id FROM sentiment_types WHERE code={result.Sentiment}),
                        CAST({topics} AS jsonb),{result.Confidence})
                ON CONFLICT (answer_id) DO NOTHING
                """, ct);
            await tx.CommitAsync(ct);
        }
        catch (ClassificationException ex)
        {
            var retry = ex.Transient && review.Attempts < 2;
            var state = retry ? "pending" : ex.Status is 400 or 422 ? "skipped" : "failed";
            var delay = review.Attempts == 0 ? 5 : 10;
            await db.Database.ExecuteSqlAsync($"""
                UPDATE llm_jobs SET state={state},attempts=attempts+1,reason={ex.Code},
                    next_attempt=now()+make_interval(secs=>{delay}),updated_at=now()
                WHERE answer_id={id} AND state='sent' AND attempts={review.Attempts}
                """, ct);
            log.LogWarning("Classification {State} ({Code})", state, ex.Code);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO audit_events(event_type,entity_type,entity_id,details,ip_address,created_at)
                VALUES ('llm_classification_failed','answer',{id.ToString()},
                        CAST({JsonSerializer.Serialize(new { code = ex.Code, state })} AS jsonb),'background',now())
                """, ct);
        }
    }
}
