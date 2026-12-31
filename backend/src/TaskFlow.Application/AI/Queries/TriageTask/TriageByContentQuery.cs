using MediatR;
using TaskFlow.Domain.Common;

namespace TaskFlow.Application.AI.Queries.TriageTask;

/// <summary>
/// Requests AI-powered smart triage for a task that has not yet been persisted.
/// Accepts the task's content directly so it can be called from the "Create Task" flow before saving.
/// </summary>
/// <param name="Title">Title of the task to triage.</param>
/// <param name="Description">Optional description of the task.</param>
/// <param name="ProjectId">
/// Optional project to scope duplicate detection to. When null, tasks from all projects are compared.
/// </param>
public sealed record TriageByContentQuery(
    string Title,
    string? Description,
    Guid? ProjectId)
    : IRequest<Result<TaskTriageResultDto>>;
