using MassTransit;

namespace LlmOrchestrator.Contracts;

// Version the message so legacy messages with raw text cannot be handled as new jobs.
[EntityName("LlmReviewReady")]
[MessageUrn("Surveys.Contracts:LlmReviewReady")]
public record LlmClassificationRequested(long AnswerId);
