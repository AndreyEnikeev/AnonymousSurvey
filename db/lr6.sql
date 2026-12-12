-- Apply once to an existing survey_db as its owner. Also used for fresh installations.
BEGIN;
CREATE TABLE IF NOT EXISTS llm_jobs (
    answer_id bigint PRIMARY KEY REFERENCES answers(id) ON DELETE CASCADE,
    state text NOT NULL DEFAULT 'pending'
        CHECK (state IN ('pending','sent','done','skipped','failed')),
    attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
    next_attempt timestamptz NOT NULL DEFAULT now(),
    reason varchar(48),
    updated_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX IF NOT EXISTS ix_llm_jobs_due ON llm_jobs(next_attempt)
    WHERE state IN ('pending','sent');

-- Only the worker may read this projection. No student, ballot, numeric score or key.
CREATE OR REPLACE VIEW llm_pending_reviews WITH (security_barrier=true) AS
SELECT j.answer_id, a.value_text, j.attempts
FROM llm_jobs j
JOIN answers a ON a.id=j.answer_id
JOIN ballots b ON b.id=a.ballot_id
JOIN survey_templates t ON t.id=b.survey_template_id
JOIN periods p ON p.id=t.period_id
JOIN period_statuses ps ON ps.id=p.status_id
WHERE ps.code IN ('closed','archived') AND a.encrypted_payload IS NULL
  AND j.state='sent';
GRANT SELECT, INSERT, UPDATE ON llm_jobs TO surveys_service;
GRANT SELECT ON llm_jobs, llm_pending_reviews, sentiment_types TO llm_orchestrator;
GRANT UPDATE(state,attempts,next_attempt,reason,updated_at) ON llm_jobs TO llm_orchestrator;
GRANT SELECT(answer_id) ON llm_classifications TO llm_orchestrator;
GRANT SELECT ON llm_jobs TO analytics_service;
CREATE TABLE IF NOT EXISTS period_events (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    period_id uuid NOT NULL, period_name text NOT NULL,
    old_status text NOT NULL, new_status text NOT NULL,
    changed_at timestamptz NOT NULL DEFAULT now()
);
GRANT INSERT, SELECT, DELETE ON period_events TO surveys_service;
COMMIT;
