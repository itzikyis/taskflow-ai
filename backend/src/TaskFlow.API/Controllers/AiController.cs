using System.Security.Claims;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TaskFlow.Application.AI;
using TaskFlow.Application.AI.Common;
using TaskFlow.Application.AI.Dtos;
using TaskFlow.Application.AI.Queries.AnalyzeMeetingNotes;
using TaskFlow.Application.AI.Queries.AssessSprintRisk;
using TaskFlow.Application.AI.Queries.AskCopilot;
using TaskFlow.Application.AI.Queries.EstimateStoryPoints;
using TaskFlow.Application.AI.Queries.SuggestDueDate;
using TaskFlow.Application.AI.Queries.GenerateReleaseNotes;
using TaskFlow.Application.AI.Queries.GenerateRetrospective;
using TaskFlow.Application.AI.Queries.SuggestSprintPlan;
using TaskFlow.Application.AI.Queries.SuggestTaskBreakdown;
using TaskFlow.Application.AI.Queries.SuggestTaskDescription;
using TaskFlow.Application.AI.Queries.GetDashboardInsights;
using TaskFlow.Application.AI.Queries.GetStatusDigest;
using TaskFlow.Application.AI.Queries.NaturalLanguageSearch;
using TaskFlow.Application.AI.Queries.SummarizeComments;
using TaskFlow.Application.AI.Queries.TriageTask;
using TaskFlow.Domain.Common;

namespace TaskFlow.API.Controllers;

/// <summary>AI-assisted features for the TaskFlow application.</summary>
[ApiController]
[Authorize]
[Route("api/ai")]
public sealed class AiController(IMediator mediator) : ControllerBase
{
    /// <summary>
    /// Maps an AI query failure to the correct HTTP status: genuine AI
    /// outages/misconfiguration become 503, a missing project becomes 404, and
    /// everything else (client-side validation) becomes 400.
    /// </summary>
    private IActionResult MapFailure(Error error) =>
        error == AiErrors.Unavailable || error == AiErrors.NotConfigured
            ? StatusCode(StatusCodes.Status503ServiceUnavailable, error)
            : error == ProjectErrors.NotFound
                ? NotFound(error)
                : BadRequest(error);

    /// <summary>
    /// Detects null list elements, which model validation lets through even when the
    /// element type is non-nullable.
    /// </summary>
    private static bool ContainsNull<T>(IEnumerable<T?>? items) where T : class =>
        items?.Any(item => item is null) ?? false;

    private BadRequestObjectResult NullElement(string listName) =>
        BadRequest(new Error("Validation.Failed", $"{listName} must not contain null items."));

    /// <summary>Suggests a description for a task given its title.</summary>
    [HttpPost("suggest-description")]
    [ProducesResponseType(typeof(AiSuggestionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SuggestDescription([FromBody] SuggestDescriptionRequest request, CancellationToken ct)
    {
        var result = await mediator.Send(new SuggestTaskDescriptionQuery(request.TaskTitle), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Suggests a due date for a task.</summary>
    [HttpPost("suggest-due-date")]
    [ProducesResponseType(typeof(AiSuggestionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SuggestDueDate([FromBody] SuggestDueDateRequest request, CancellationToken ct)
    {
        var result = await mediator.Send(new SuggestDueDateQuery(request.TaskTitle, request.TaskDescription), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Summarizes a list of task comments.</summary>
    [HttpPost("summarize-comments")]
    [ProducesResponseType(typeof(AiSuggestionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SummarizeComments([FromBody] SummarizeCommentsRequest request, CancellationToken ct)
    {
        var result = await mediator.Send(new SummarizeCommentsQuery(request.Comments), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Suggests an AI-generated sprint plan from a list of backlog tasks.</summary>
    [HttpPost("sprint-plan")]
    [ProducesResponseType(typeof(SprintPlan), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SuggestSprintPlan(
        [FromBody] SprintPlanRequest request,
        CancellationToken ct)
    {
        if (ContainsNull(request.Backlog))
            return NullElement(nameof(request.Backlog));

        // Reject malformed ids explicitly rather than silently dropping the item,
        // which would otherwise surface as a misleading "empty backlog" error.
        var invalidId = request.Backlog.FirstOrDefault(t => !Guid.TryParse(t.Id, out _));
        if (invalidId is not null)
        {
            return BadRequest(new Error(
                "Validation.Failed",
                $"Backlog task id '{invalidId.Id}' is not a valid GUID."));
        }

        var backlog = request.Backlog
            .Select(t => new TaskSummary(Guid.Parse(t.Id), t.Title, t.Description, t.Priority, t.Status))
            .ToList();

        var result = await mediator.Send(new SuggestSprintPlanQuery(backlog, request.SprintCapacity), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Generates AI release notes from a list of completed tasks.</summary>
    [HttpPost("release-notes")]
    [ProducesResponseType(typeof(ReleaseNotes), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GenerateReleaseNotes(
        [FromBody] GenerateReleaseNotesRequest request,
        CancellationToken ct)
    {
        if (ContainsNull(request.CompletedTasks))
            return NullElement(nameof(request.CompletedTasks));

        var completedTasks = request.CompletedTasks
            .Select(t => new CompletedTaskSummary(t.Title, t.Description, t.Priority))
            .ToList();

        var result = await mediator.Send(new GenerateReleaseNotesQuery(request.Version, completedTasks), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Estimates story points for a task using the Fibonacci scale.</summary>
    [HttpPost("story-points")]
    [ProducesResponseType(typeof(StoryPointEstimate), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> EstimateStoryPoints(
        [FromBody] EstimateStoryPointsRequest request,
        CancellationToken cancellationToken)
    {
        var result = await mediator.Send(
            new EstimateStoryPointsQuery(request.Title, request.Description),
            cancellationToken);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Suggests a set of subtasks that break a larger task down into actionable work.</summary>
    [HttpPost("task-breakdown")]
    [ProducesResponseType(typeof(IReadOnlyList<SubtaskSuggestion>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> TaskBreakdown([FromBody] TaskBreakdownRequest request, CancellationToken ct)
    {
        var result = await mediator.Send(new SuggestTaskBreakdownQuery(request.Title, request.Description), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Generates a sprint retrospective draft from completed and incomplete tasks.</summary>
    [HttpPost("retrospective")]
    [ProducesResponseType(typeof(SprintRetrospective), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Retrospective([FromBody] RetrospectiveRequest request, CancellationToken ct)
    {
        if (ContainsNull(request.Completed))
            return NullElement(nameof(request.Completed));

        if (ContainsNull(request.Incomplete))
            return NullElement(nameof(request.Incomplete));

        var completed = request.Completed.Select(t => new RetroTaskSummary(t.Title, t.Description, t.Priority)).ToList();
        var incomplete = (request.Incomplete ?? [])
            .Select(t => new RetroTaskSummary(t.Title, t.Description, t.Priority)).ToList();

        var result = await mediator.Send(new GenerateSprintRetrospectiveQuery(completed, incomplete), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Performs an AI risk assessment on the supplied tasks.</summary>
    [HttpPost("risk-assessment")]
    [ProducesResponseType(typeof(SprintRiskAssessment), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> AssessRisk([FromBody] RiskAssessmentRequest request, CancellationToken ct)
    {
        if (ContainsNull(request.Tasks))
            return NullElement(nameof(request.Tasks));

        var invalidId = request.Tasks.FirstOrDefault(t => !Guid.TryParse(t.Id, out _));
        if (invalidId is not null)
        {
            return BadRequest(new Error(
                "Validation.Failed",
                $"Task id '{invalidId.Id}' is not a valid GUID."));
        }

        var inputs = request.Tasks.Select(t => new RiskTaskInput(
            Guid.Parse(t.Id),
            t.Title,
            t.Status,
            t.Priority,
            t.CreatedAt,
            t.DueDate,
            t.UpdatedAt,
            t.OpenBlockerCount)).ToList();

        var result = await mediator.Send(new AssessSprintRiskQuery(inputs), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Analyzes meeting notes and extracts decisions and draft action-item tasks.</summary>
    [HttpPost("meeting-notes")]
    [ProducesResponseType(typeof(MeetingNotesResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> AnalyzeMeetingNotes([FromBody] MeetingNotesRequest request, CancellationToken ct)
    {
        var result = await mediator.Send(
            new AnalyzeMeetingNotesQuery(request.Transcript, request.Participants ?? []), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>
    /// Triages a task by content (title + description) before it is saved.
    /// Returns a suggested priority and a list of potential duplicates found in the project.
    /// </summary>
    [HttpPost("triage")]
    [ProducesResponseType(typeof(TaskTriageResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> TriageByContent(
        [FromBody] TriageByContentRequest request,
        CancellationToken ct)
    {
        var result = await mediator.Send(
            new TriageByContentQuery(request.Title, request.Description, request.ProjectId), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Triages a newly created task: suggests assignee, priority, and flags potential duplicates.</summary>
    [HttpGet("triage/{taskId:guid}")]
    [ProducesResponseType(typeof(TriageTaskDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> TriageTask(
        Guid taskId,
        [FromQuery] Guid projectId,
        CancellationToken ct)
    {
        var result = await mediator.Send(new TriageTaskQuery(taskId, projectId), ct);
        if (result.IsFailure)
        {
            if (result.Error.Code == "Triage.TaskNotFound")
                return NotFound(result.Error);
            return MapFailure(result.Error);
        }
        return Ok(result.Value);
    }

    /// <summary>Asks the AI copilot a natural-language question about project status.</summary>
    [HttpPost("copilot")]
    [ProducesResponseType(typeof(CopilotAnswer), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> AskCopilot([FromBody] CopilotRequest request, CancellationToken ct)
    {
        if (ContainsNull(request.Tasks))
            return NullElement(nameof(request.Tasks));

        var tasks = (request.Tasks ?? []).Select(t => new CopilotTaskContext(
            t.Id, t.Title, t.Description, t.Status, t.Priority,
            t.DueDate, t.OpenBlockerCount, t.RecentComments ?? [])).ToList();

        var result = await mediator.Send(
            new AskCopilotQuery(request.Question, tasks, request.ConversationHistory ?? []), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Returns an AI-generated project status digest for the given project.</summary>
    [HttpGet("status-digest/{projectId:guid}")]
    [ProducesResponseType(typeof(StatusDigestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetStatusDigest(
        Guid projectId,
        [FromQuery] int periodDays = 7,
        CancellationToken ct = default)
    {
        var result = await mediator.Send(new GetStatusDigestQuery(projectId, periodDays), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }

    /// <summary>Performs a natural-language task search and returns matching tasks with an interpretation.</summary>
    [HttpPost("search")]
    [ProducesResponseType(typeof(NaturalLanguageSearchResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> NaturalLanguageSearch(
        [FromBody] NaturalLanguageSearchRequest request,
        CancellationToken ct)
    {
        var userIdClaim = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");
        if (!Guid.TryParse(userIdClaim, out var userId))
            return Unauthorized();
        var result = await mediator.Send(
            new NaturalLanguageSearchQuery(request.Query, userId, request.ProjectId), ct);
        return result.IsFailure ? BadRequest(result.Error) : Ok(result.Value);
    }

    /// <summary>Returns an AI-narrated insight summary for the given project's dashboard.</summary>
    [HttpGet("dashboard-insights/{projectId:guid}")]
    [ProducesResponseType(typeof(DashboardInsightsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> GetDashboardInsights(Guid projectId, CancellationToken ct)
    {
        var result = await mediator.Send(new GetDashboardInsightsQuery(projectId), ct);
        return result.IsFailure ? MapFailure(result.Error) : Ok(result.Value);
    }
}

/// <summary>Payload for the POST /api/ai/triage endpoint.</summary>
/// <param name="Title">Title of the candidate task.</param>
/// <param name="Description">Optional description of the candidate task.</param>
/// <param name="ProjectId">Optional project to scope duplicate detection to; omit to compare against all projects.</param>
public sealed record TriageByContentRequest(string Title, string? Description, Guid? ProjectId);

/// <summary>Payload for suggest-description endpoint.</summary>
public sealed record SuggestDescriptionRequest(string TaskTitle);

/// <summary>Payload for suggest-due-date endpoint.</summary>
public sealed record SuggestDueDateRequest(string TaskTitle, string? TaskDescription);

/// <summary>Payload for summarize-comments endpoint.</summary>
public sealed record SummarizeCommentsRequest(IReadOnlyList<string> Comments);

/// <summary>Payload for story-points estimation endpoint.</summary>
public sealed record EstimateStoryPointsRequest(string Title, string? Description);

/// <summary>Payload for the AI task-breakdown endpoint.</summary>
public sealed record TaskBreakdownRequest(string Title, string? Description);

/// <summary>Payload for the AI sprint-retrospective endpoint.</summary>
public sealed record RetrospectiveRequest(
    IReadOnlyList<RetroTaskInput> Completed,
    IReadOnlyList<RetroTaskInput>? Incomplete);

/// <summary>A single task entry in the retrospective request.</summary>
public sealed record RetroTaskInput(string Title, string? Description, string Priority);

/// <summary>Payload for sprint-plan endpoint.</summary>
public sealed record SprintPlanRequest(IReadOnlyList<TaskSummaryRequest> Backlog, int SprintCapacity = 40);

/// <summary>A single task in the sprint-plan request backlog.</summary>
public sealed record TaskSummaryRequest(string Id, string Title, string? Description, string Priority, string Status);

/// <summary>Payload for the release-notes generation endpoint.</summary>
public sealed record GenerateReleaseNotesRequest(string Version, IReadOnlyList<CompletedTaskSummaryRequest> CompletedTasks);

/// <summary>A single completed task entry in the release-notes request.</summary>
public sealed record CompletedTaskSummaryRequest(string Title, string? Description, string Priority);

/// <summary>Payload for the risk-assessment endpoint.</summary>
public sealed record RiskAssessmentRequest(IReadOnlyList<RiskTaskRequest> Tasks);

/// <summary>A single task snapshot for risk assessment.</summary>
public sealed record RiskTaskRequest(
    string Id,
    string Title,
    string Status,
    string Priority,
    DateTime CreatedAt,
    DateTime? DueDate,
    DateTime? UpdatedAt,
    int OpenBlockerCount);

/// <summary>Payload for the meeting-notes analysis endpoint.</summary>
public sealed record MeetingNotesRequest(string Transcript, IReadOnlyList<string>? Participants);

/// <summary>Payload for the natural-language search endpoint.</summary>
/// <param name="Query">The free-text search query.</param>
/// <param name="ProjectId">Optional project scope to restrict the search.</param>
public sealed record NaturalLanguageSearchRequest(string Query, Guid? ProjectId);

/// <summary>Payload for the copilot endpoint.</summary>
public sealed record CopilotRequest(
    string Question,
    IReadOnlyList<CopilotTaskRequest>? Tasks,
    IReadOnlyList<string>? ConversationHistory);

/// <summary>A single task snapshot for copilot context.</summary>
public sealed record CopilotTaskRequest(
    string Id,
    string Title,
    string? Description,
    string Status,
    string Priority,
    string? DueDate,
    int OpenBlockerCount,
    IReadOnlyList<string>? RecentComments);
