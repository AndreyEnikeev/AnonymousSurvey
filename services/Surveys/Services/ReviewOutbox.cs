using MassTransit;
using Microsoft.EntityFrameworkCore;
using Surveys.Contracts;
using Surveys.DataDb;

namespace Surveys.Services;

// Durable dispatch. A crash before acknowledgement can deliver an ID twice.
// The worker commits its result at most once. No review text travels through RabbitMQ.
public sealed class ReviewOutbox(IServiceScopeFactory scopes, ILogger<ReviewOutbox> log) : BackgroundService
{
    private sealed record Notice(long Id, Guid PeriodId, string PeriodName, string OldStatus,
        string NewStatus, DateTime ChangedAt);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = 2;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var bus = scope.ServiceProvider.GetRequiredService<IBus>();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var ct = deadline.Token;
                var notices = await db.Database.SqlQueryRaw<Notice>("""
                    SELECT id, period_id, period_name,
                           old_status, new_status, changed_at
                    FROM period_events ORDER BY id LIMIT 10
                    """).ToListAsync(ct);
                foreach (var n in notices)
                {
                    await bus.Publish(new PeriodStatusChanged(n.PeriodId,n.PeriodName,n.OldStatus,n.NewStatus,n.ChangedAt), ct);
                    await db.Database.ExecuteSqlAsync($"DELETE FROM period_events WHERE id={n.Id}", ct);
                }

                // Reserve one job before sending. Expired leases recover lost sends/worker crashes.
                var jobs = await db.Database.SqlQueryRaw<long>("""
                    WITH candidate AS (
                        SELECT j.answer_id FROM llm_jobs j
                        JOIN answers a ON a.id=j.answer_id
                        JOIN ballots b ON b.id=a.ballot_id
                        JOIN survey_templates t ON t.id=b.survey_template_id
                        JOIN periods p ON p.id=t.period_id AND p.status_id IN (3,4)
                        WHERE j.state IN ('pending','sent') AND j.next_attempt <= now()
                          AND NOT EXISTS (SELECT 1 FROM llm_jobs busy
                                          WHERE busy.state='sent' AND busy.next_attempt>now())
                        ORDER BY j.next_attempt,j.answer_id LIMIT 1 FOR UPDATE OF j SKIP LOCKED
                    )
                    UPDATE llm_jobs j SET state='sent',next_attempt=now()+interval '5 minutes',updated_at=now()
                    FROM candidate c WHERE j.answer_id=c.answer_id RETURNING j.answer_id
                    """).ToListAsync(ct);
                foreach (long id in jobs)
                {
                    try
                    {
                        var queue = await bus.GetSendEndpoint(new Uri("queue:llm-review-v2"));
                        await queue.Send(new LlmClassificationRequested(id), ct);
                    }
                    catch when (!stoppingToken.IsCancellationRequested)
                    {
                        await db.Database.ExecuteSqlAsync($"""
                            UPDATE llm_jobs SET state='pending',reason='broker',next_attempt=now()+interval '10 seconds'
                            WHERE answer_id={id} AND state='sent'
                            """, stoppingToken);
                        throw;
                    }
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Outbox dispatch deferred ({Kind})", ex.GetType().Name);
                delay = 10;
            }
            await Task.Delay(TimeSpan.FromSeconds(delay), stoppingToken);
        }
    }
}
