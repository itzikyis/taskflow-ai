using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using TaskFlow.Application.AI;
using TaskFlow.Application.AI.Queries.AssessSprintRisk;
using TaskFlow.Application.AI.Queries.AskCopilot;
using TaskFlow.Application.AI.Queries.GetDashboardInsights;
using TaskFlow.Application.AI.Queries.GetStatusDigest;
using TaskFlow.Application.AI.Queries.TriageTask;
using TaskFlow.Application.Interfaces;
using TaskFlow.Domain.ValueObjects;

namespace TaskFlow.Infrastructure.Services;

/// <summary>AI assistant powered by the Anthropic Claude API.</summary>
public sealed class ClaudeAiAssistantService : IAiAssistantService
{
    private readonly HttpClient _http;
    private readonly string _model;
    private readonly bool _isConfigured;

    public ClaudeAiAssistantService(HttpClient http, IConfiguration configuration)
    {
        _http = http;
        var apiKey = configuration["Anthropic:ApiKey"];
        // Do not throw here: this runs while DI builds the query handlers, outside their
        // try/catch, so a missing key would surface as a 500. CallClaudeAsync reports it instead.
        _isConfigured = !string.IsNullOrWhiteSpace(apiKey);
        _model = configuration["Anthropic:Model"] ?? "claude-haiku-4-5-20251001";
        _http.BaseAddress = new Uri("https://api.anthropic.com");
        if (_isConfigured)
            _http.DefaultRequestHeaders.Add("x-api-key", apiKey);
        _http.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public Task<string> SuggestTaskDescriptionAsync(string taskTitle, CancellationToken ct) =>
        CallClaudeAsync(
            $"You are a helpful project management assistant. " +
            $"Given the task title \"{taskTitle}\", write a clear, concise task description (2-3 sentences) " +
            "that explains what needs to be done. Reply with only the description text, no preamble.",
            ct);

    public Task<string> SuggestDueDateAsync(string taskTitle, string? taskDescription, CancellationToken ct)
    {
        var context = string.IsNullOrWhiteSpace(taskDescription)
            ? $"Task: \"{taskTitle}\""
            : $"Task: \"{taskTitle}\"\nDescription: {taskDescription}";
        return CallClaudeAsync(
            $"You are a project management assistant. Today is {DateTime.UtcNow:yyyy-MM-dd}. " +
            $"Based on the following task, suggest a realistic due date and explain briefly why:\n\n{context}\n\n" +
            "Reply in the format: DATE: YYYY-MM-DD\nREASONING: one sentence.",
            ct);
    }

    public Task<string> DraftTaskApproachAsync(string title, string? description, CancellationToken ct)
    {
        var context = string.IsNullOrWhiteSpace(description)
            ? $"Task: \"{title}\""
            : $"Task: \"{title}\"\nDescription: {description}";
        return CallClaudeAsync(
            "You are an AI agent that has just been assigned this task. Write a short first-pass " +
            "\"proposed approach\" comment (3-5 concise bullet points) outlining how you'd tackle it and " +
            "what you'd need from the team. Be practical. Reply with only the comment text.\n\n" + context,
            ct);
    }

    public Task<string> SummarizeCommentsAsync(IEnumerable<string> comments, CancellationToken ct)
    {
        var joined = string.Join("\n---\n", comments.Select((c, i) => $"Comment {i + 1}: {c}"));
        return CallClaudeAsync(
            "You are a project management assistant. Summarize the following task comments into one concise paragraph " +
            "highlighting the key decisions, blockers, and action items:\n\n" + joined +
            "\n\nReply with only the summary paragraph.",
            ct);
    }

    /// <inheritdoc/>
    public async Task<StoryPointEstimate> EstimateStoryPointsAsync(string title, string? description, CancellationToken ct)
    {
        var context = string.IsNullOrWhiteSpace(description)
            ? $"Title: {title}"
            : $"Title: {title}\nDescription: {description}";

        var raw = await CallClaudeAsync(
            "You are an agile story point estimator using the Fibonacci scale (1, 2, 3, 5, 8, 13). " +
            "Estimate story points for the following task.\n\n" + context + "\n\n" +
            "Reply in EXACTLY this format:\nPOINTS: <number>\nREASONING: <one sentence>\n" +
            "Valid values for POINTS are only: 1, 2, 3, 5, 8, 13.", ct);

        var lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var pointsLine = lines.FirstOrDefault(l => l.StartsWith("POINTS:"));
        var reasoningLine = lines.FirstOrDefault(l => l.StartsWith("REASONING:"));

        var validPoints = new[] { 1, 2, 3, 5, 8, 13 };
        var points = 3; // default
        if (pointsLine is not null
            && int.TryParse(pointsLine.Replace("POINTS:", "").Trim(), out var parsed)
            && validPoints.Contains(parsed))
        {
            points = parsed;
        }

        var reasoning = reasoningLine?.Replace("REASONING:", "").Trim() ?? "Unable to parse reasoning.";
        return new StoryPointEstimate(points, reasoning);
    }

    /// <inheritdoc/>
    public async Task<SprintPlan> SuggestSprintPlanAsync(
        IEnumerable<(Guid Id, string Title, string? Description, string Priority, string Status)> backlog,
        int sprintCapacity,
        CancellationToken ct)
    {
        var backlogList = backlog.ToList();
        var backlogSummary = string.Join("\n", backlogList.Select(t =>
            $"- [{t.Priority}] (id:{t.Id}) {t.Title}: {t.Description ?? "No description"}"));

        var prompt =
            $"You are an agile sprint planning assistant. Given a backlog of tasks and a team capacity of {sprintCapacity} story points, suggest an optimal sprint plan.\n\n" +
            $"Backlog:\n{backlogSummary}\n\n" +
            "Reply in EXACTLY this JSON format (no markdown, no extra text):\n" +
            "{\n" +
            "  \"sprintGoal\": \"...\",\n" +
            "  \"suggestedTasks\": [\n" +
            "    { \"taskId\": \"...\", \"title\": \"...\", \"estimatedPoints\": 3, \"justification\": \"...\" }\n" +
            "  ],\n" +
            "  \"reasoning\": \"...\"\n" +
            "}\n\n" +
            $"Choose tasks that: (1) have high priority, (2) fit within {sprintCapacity} total story points, (3) form a coherent sprint goal. Valid point values: 1,2,3,5,8,13.";

        var raw = await CallClaudeAsync(prompt, ct, maxTokens: 1024);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var response = JsonSerializer.Deserialize<SprintPlanResponse>(raw, options);
            if (response is null) return FallbackPlan();

            var tasks = (response.SuggestedTasks ?? []).Select(t => new SprintTaskSuggestion(
                Guid.TryParse(t.TaskId, out var guid) ? guid : Guid.Empty,
                t.Title ?? string.Empty,
                t.EstimatedPoints,
                t.Justification ?? string.Empty)).ToList();

            return new SprintPlan(
                response.SprintGoal ?? "No goal specified",
                tasks,
                response.Reasoning ?? string.Empty);
        }
        catch
        {
            return FallbackPlan();
        }
    }

    /// <inheritdoc/>
    public async Task<ReleaseNotes> GenerateReleaseNotesAsync(
        string version,
        IEnumerable<(string Title, string? Description, string Priority)> completedTasks,
        CancellationToken ct)
    {
        var taskList = completedTasks.ToList();
        var tasksSummary = string.Join("\n", taskList.Select(t =>
            $"- [{t.Priority}] {t.Title}: {t.Description ?? "No description"}"));

        var prompt =
            $"You are a technical writer generating release notes for version {version}.\n" +
            "Based on the following completed tasks, generate professional release notes.\n\n" +
            $"Completed Tasks:\n{tasksSummary}\n\n" +
            "Reply in EXACTLY this JSON format (no markdown code blocks, raw JSON only):\n" +
            "{\n" +
            $"  \"version\": \"{version}\",\n" +
            "  \"summary\": \"A 1-2 sentence overview of this release\",\n" +
            "  \"features\": [\"Feature 1 description\", \"Feature 2 description\"],\n" +
            "  \"bugFixes\": [\"Bug fix 1\", \"Bug fix 2\"],\n" +
            "  \"improvements\": [\"Improvement 1\"],\n" +
            $"  \"markdownContent\": \"# Release Notes v{version}\\n\\n## Summary\\n...\\n\\n## New Features\\n- ...\\n\\n## Bug Fixes\\n- ...\"\n" +
            "}\n\n" +
            "Categorize each task as a feature, bug fix, or improvement based on context.\n" +
            "If there are no items in a category, use an empty array.";

        var raw = await CallClaudeAsync(prompt, ct, maxTokens: 1024);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var response = JsonSerializer.Deserialize<ReleaseNotesResponse>(raw, options);
            if (response is null) return FallbackReleaseNotes(version);

            return new ReleaseNotes(
                response.Version ?? version,
                response.Summary ?? string.Empty,
                response.Features ?? [],
                response.BugFixes ?? [],
                response.Improvements ?? [],
                response.MarkdownContent ?? string.Empty);
        }
        catch
        {
            return FallbackReleaseNotes(version);
        }
    }

    private static ReleaseNotes FallbackReleaseNotes(string version) =>
        new(version, "Unable to generate release notes.", [], [], [], "AI service returned an unparseable response.");

    private sealed record ReleaseNotesResponse(
        string? Version,
        string? Summary,
        List<string>? Features,
        List<string>? BugFixes,
        List<string>? Improvements,
        string? MarkdownContent);

    private static SprintPlan FallbackPlan() =>
        new("Unable to generate plan", [], "AI service returned an unparseable response.");

    private sealed record SprintPlanResponse(
        string? SprintGoal,
        List<SprintTaskSuggestionResponse>? SuggestedTasks,
        string? Reasoning);

    private sealed record SprintTaskSuggestionResponse(
        string? TaskId,
        string? Title,
        int EstimatedPoints,
        string? Justification);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<SubtaskSuggestion>> GenerateSubtasksAsync(
        string title, string? description, CancellationToken ct)
    {
        var context = string.IsNullOrWhiteSpace(description)
            ? $"Title: {title}"
            : $"Title: {title}\nDescription: {description}";

        var prompt =
            "You are an agile delivery assistant. Break the following task down into a set of " +
            "3-8 concrete, actionable subtasks.\n\n" + context + "\n\n" +
            "Reply in EXACTLY this JSON format (no markdown, raw JSON array only):\n" +
            "[\n" +
            "  { \"title\": \"Short imperative subtask title\", \"description\": \"One sentence of detail\" }\n" +
            "]\n\n" +
            "Return between 3 and 8 items. Keep titles under 100 characters.";

        var raw = await CallClaudeAsync(prompt, ct, maxTokens: 1024);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var response = JsonSerializer.Deserialize<List<SubtaskResponse>>(raw, options);
            if (response is null || response.Count == 0)
                return [];

            return response
                .Where(s => !string.IsNullOrWhiteSpace(s.Title))
                .Select(s => new SubtaskSuggestion(s.Title!.Trim(), s.Description?.Trim()))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private sealed record SubtaskResponse(string? Title, string? Description);

    /// <inheritdoc/>
    public async Task<SprintRetrospective> GenerateRetrospectiveAsync(
        IEnumerable<(string Title, string? Description, string Priority)> completed,
        IEnumerable<(string Title, string? Description, string Priority)> incomplete,
        CancellationToken ct)
    {
        var doneList = completed.ToList();
        var openList = incomplete.ToList();

        string Format(IEnumerable<(string Title, string? Description, string Priority)> items) =>
            string.Join("\n", items.Select(t => $"- [{t.Priority}] {t.Title}: {t.Description ?? "No description"}"));

        var prompt =
            "You are an agile coach writing a sprint retrospective. Based on the completed and " +
            "incomplete work below, produce a concise, data-backed retrospective draft.\n\n" +
            $"Completed ({doneList.Count}):\n{Format(doneList)}\n\n" +
            $"Incomplete ({openList.Count}):\n{Format(openList)}\n\n" +
            "Reply in EXACTLY this JSON format (no markdown, raw JSON only):\n" +
            "{\n" +
            "  \"summary\": \"1-2 sentence overview of the sprint\",\n" +
            "  \"wentWell\": [\"...\"],\n" +
            "  \"issues\": [\"...\"],\n" +
            "  \"estimateAccuracyNotes\": [\"observations on scope/velocity/estimate accuracy\"],\n" +
            "  \"actionItems\": [\"concrete improvements for next sprint\"]\n" +
            "}\n\n" +
            "Use empty arrays where there is nothing to report.";

        var raw = await CallClaudeAsync(prompt, ct, maxTokens: 1024);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var response = JsonSerializer.Deserialize<RetrospectiveResponse>(raw, options);
            if (response is null) return FallbackRetrospective();

            return new SprintRetrospective(
                response.Summary ?? string.Empty,
                response.WentWell ?? [],
                response.Issues ?? [],
                response.EstimateAccuracyNotes ?? [],
                response.ActionItems ?? []);
        }
        catch
        {
            return FallbackRetrospective();
        }
    }

    private static SprintRetrospective FallbackRetrospective() =>
        new("Unable to generate retrospective.", [], [], [], []);

    private sealed record RetrospectiveResponse(
        string? Summary,
        List<string>? WentWell,
        List<string>? Issues,
        List<string>? EstimateAccuracyNotes,
        List<string>? ActionItems);

    /// <inheritdoc/>
    public async Task<SprintRiskAssessment> AssessSprintRiskAsync(
        IReadOnlyList<RiskTaskInput> tasks,
        CancellationToken ct)
    {
        var today = DateTime.UtcNow.Date;

        var taskSummary = string.Join("\n", tasks.Select(t =>
        {
            var daysSinceUpdate = t.UpdatedAt.HasValue
                ? (int)(today - t.UpdatedAt.Value.Date).TotalDays
                : (int)(today - t.CreatedAt.Date).TotalDays;
            var dueInfo = t.DueDate.HasValue
                ? $"due {t.DueDate.Value:yyyy-MM-dd} ({(int)(t.DueDate.Value.Date - today).TotalDays}d left)"
                : "no due date";
            return $"- id:{t.Id} | [{t.Priority}] [{t.Status}] {t.Title} | {dueInfo} | last activity {daysSinceUpdate}d ago | blockers:{t.OpenBlockerCount}";
        }));

        var prompt =
            $"You are a senior project manager assessing risk for tasks in an active sprint. Today is {today:yyyy-MM-dd}.\n\n" +
            $"Tasks:\n{taskSummary}\n\n" +
            "Score each task as OnTrack, AtRisk, or Blocked based on:\n" +
            "- Overdue or <3 days to deadline with non-Done status → AtRisk or Blocked\n" +
            "- Stalled (no activity >5 days, not Done) → AtRisk\n" +
            "- Has open blockers → Blocked\n" +
            "- Everything else → OnTrack\n\n" +
            "Reply in EXACTLY this JSON format (no markdown, raw JSON only):\n" +
            "{\n" +
            "  \"tasks\": [\n" +
            "    { \"taskId\": \"<guid>\", \"title\": \"...\", \"level\": \"OnTrack|AtRisk|Blocked\", \"reason\": \"one concise sentence\" }\n" +
            "  ],\n" +
            "  \"summary\": \"2-3 sentence sprint health summary\",\n" +
            "  \"recommendations\": [\"actionable recommendation 1\", \"actionable recommendation 2\"]\n" +
            "}";

        var raw = await CallClaudeAsync(prompt, ct, maxTokens: 1500);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var response = JsonSerializer.Deserialize<RiskAssessmentResponse>(raw, options);
            if (response is null) return FallbackRisk(tasks);

            var scored = (response.Tasks ?? []).Select(t =>
            {
                var level = Enum.TryParse<RiskLevel>(t.Level, true, out var l) ? l : RiskLevel.OnTrack;
                return new TaskRiskScore(
                    Guid.TryParse(t.TaskId, out var g) ? g : Guid.Empty,
                    t.Title ?? string.Empty,
                    level,
                    t.Reason ?? string.Empty);
            }).ToList();

            return new SprintRiskAssessment(
                scored,
                scored.Count(s => s.Level == RiskLevel.OnTrack),
                scored.Count(s => s.Level == RiskLevel.AtRisk),
                scored.Count(s => s.Level == RiskLevel.Blocked),
                response.Summary ?? string.Empty,
                response.Recommendations ?? []);
        }
        catch
        {
            return FallbackRisk(tasks);
        }
    }

    private static SprintRiskAssessment FallbackRisk(IReadOnlyList<RiskTaskInput> tasks) =>
        new([], 0, 0, 0, "Unable to generate risk assessment.", []);

    /// <inheritdoc/>
    public async Task<MeetingNotesResult> AnalyzeMeetingNotesAsync(
        string transcript,
        IReadOnlyList<string> participantNames,
        CancellationToken ct)
    {
        var participantList = participantNames.Count > 0
            ? string.Join(", ", participantNames)
            : "unknown";

        var prompt =
            $"You are a project management assistant analyzing meeting notes.\n" +
            $"Participants: {participantList}\n\n" +
            $"Meeting transcript/notes:\n{transcript}\n\n" +
            "Extract the following and reply in EXACTLY this JSON format (no markdown, raw JSON only):\n" +
            "{\n" +
            "  \"summary\": \"2-3 sentence overview of what was discussed and decided\",\n" +
            "  \"keyDecisions\": [\"Decision 1\", \"Decision 2\"],\n" +
            "  \"actionItems\": [\n" +
            "    {\n" +
            "      \"title\": \"Short imperative task title\",\n" +
            "      \"description\": \"One sentence detail of what needs to be done\",\n" +
            "      \"priority\": \"Low|Medium|High|Critical\",\n" +
            "      \"suggestedAssignee\": \"Name from participants or null\",\n" +
            "      \"suggestedDueDate\": \"YYYY-MM-DD or null\"\n" +
            "    }\n" +
            "  ]\n" +
            "}\n\n" +
            "Rules:\n" +
            "- Extract only concrete action items with a clear owner or next step\n" +
            "- Priority: Critical for blockers, High for sprint commitments, Medium for near-term, Low for backlog\n" +
            "- suggestedAssignee must be one of the participant names or null\n" +
            "- Use empty arrays if nothing was found";

        var raw = await CallClaudeAsync(prompt, ct, maxTokens: 1500);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var response = JsonSerializer.Deserialize<MeetingNotesResponse>(raw, options);
            if (response is null) return FallbackMeetingNotes();

            var items = (response.ActionItems ?? []).Select(a => new MeetingActionItem(
                a.Title ?? string.Empty,
                a.Description ?? string.Empty,
                a.Priority ?? "Medium",
                a.SuggestedAssignee,
                a.SuggestedDueDate)).ToList();

            return new MeetingNotesResult(
                response.Summary ?? string.Empty,
                response.KeyDecisions ?? [],
                items);
        }
        catch
        {
            return FallbackMeetingNotes();
        }
    }

    private static MeetingNotesResult FallbackMeetingNotes() =>
        new("Unable to analyze meeting notes.", [], []);

    /// <inheritdoc/>
    public async Task<CopilotAnswer> AskCopilotAsync(
        string question,
        IReadOnlyList<CopilotTaskContext> tasks,
        IReadOnlyList<string> conversationHistory,
        CancellationToken ct)
    {
        var taskDump = string.Join("\n", tasks.Select(t =>
        {
            var comments = t.RecentComments.Count > 0
                ? $"\n    Comments: {string.Join(" | ", t.RecentComments.Take(3))}"
                : string.Empty;
            var blocker = t.OpenBlockerCount > 0 ? $" [BLOCKED by {t.OpenBlockerCount} task(s)]" : string.Empty;
            var due = t.DueDate != null ? $" due:{t.DueDate}" : string.Empty;
            return $"- [{t.Status}][{t.Priority}]{blocker} \"{t.Title}\" (id:{t.Id}){due}: {t.Description ?? "no description"}{comments}";
        }));

        var history = conversationHistory.Count > 0
            ? "\n\nPrevious Q&A in this session:\n" + string.Join("\n", conversationHistory)
            : string.Empty;

        var prompt =
            $"You are a project management copilot for TaskFlow AI. Answer questions about the current project state using the task data below.\n\n" +
            $"PROJECT TASKS ({tasks.Count} total):\n{taskDump}{history}\n\n" +
            $"USER QUESTION: {question}\n\n" +
            "Instructions:\n" +
            "- Answer concisely and factually based only on the task data provided\n" +
            "- Reference specific task titles when relevant\n" +
            "- If asked about blockers, list the specific blocking tasks\n" +
            "- If the data doesn't contain enough information to answer, say so clearly\n" +
            "- Reply in EXACTLY this JSON format (no markdown, raw JSON):\n" +
            "{\n" +
            "  \"answer\": \"Your answer here\",\n" +
            "  \"referencedTaskIds\": [\"id1\", \"id2\"]\n" +
            "}\n" +
            "referencedTaskIds should list the IDs of any tasks you mentioned in your answer.";

        var raw = await CallClaudeAsync(prompt, ct, maxTokens: 1024);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var response = JsonSerializer.Deserialize<CopilotAnswerResponse>(raw, options);
            if (response is null) return new CopilotAnswer(raw, []);

            return new CopilotAnswer(
                response.Answer ?? raw,
                response.ReferencedTaskIds ?? []);
        }
        catch
        {
            return new CopilotAnswer(raw, []);
        }
    }

    private sealed record CopilotAnswerResponse(string? Answer, List<string>? ReferencedTaskIds);

    /// <inheritdoc/>
    /// <inheritdoc/>
    public async Task<(string SuggestedPriority, string Reasoning)> SuggestPriorityAsync(
        string title,
        string? description,
        CancellationToken ct)
    {
        var context = string.IsNullOrWhiteSpace(description)
            ? $"Title: {title}"
            : $"Title: {title}\nDescription: {description}";

        var prompt =
            "You are a project management assistant. Given the following task, suggest a priority level.\n\n" +
            $"TASK:\n{context}\n\n" +
            "Reply in EXACTLY this JSON format (no markdown, raw JSON only):\n" +
            "{\n" +
            "  \"suggestedPriority\": \"Low|Medium|High|Critical\",\n" +
            "  \"reasoning\": \"1-2 sentence explanation\"\n" +
            "}";

        var raw = await CallClaudeAsync(prompt, ct, maxTokens: 256);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var response = JsonSerializer.Deserialize<PriorityResponse>(raw, options);
            if (NormalizePriority(response?.SuggestedPriority) is { } priority)
                return (priority, response?.Reasoning ?? string.Empty);
        }
        catch { /* fall through to default */ }

        return ("Medium", "AI priority suggestion is temporarily unavailable.");
    }

    /// <summary>Returns the matching <see cref="TaskPriority"/> name, or null when the model's value is not one.</summary>
    private static string? NormalizePriority(string? value) =>
        Enum.GetNames<TaskPriority>().FirstOrDefault(
            name => name.Equals(value?.Trim(), StringComparison.OrdinalIgnoreCase));

    private sealed record PriorityResponse(string? SuggestedPriority, string? Reasoning);

    public async Task<TriageTaskDto> TriageTaskAsync(
        string taskTitle,
        string? taskDescription,
        IReadOnlyList<(Guid Id, string Name)> teamMembers,
        IReadOnlyList<(string Title, string? Description)> recentTasks,
        CancellationToken ct)
    {
        var taskContext = string.IsNullOrWhiteSpace(taskDescription)
            ? $"Title: {taskTitle}"
            : $"Title: {taskTitle}\nDescription: {taskDescription}";

        var memberList = teamMembers.Count > 0
            ? string.Join("\n", teamMembers.Select(m => $"- id:{m.Id} name:{m.Name}"))
            : "No team members available.";

        var recentList = recentTasks.Count > 0
            ? string.Join("\n", recentTasks.Select((t, i) =>
                $"- {t.Title}: {t.Description ?? "No description"}"))
            : "No recent tasks.";

        var prompt =
            "You are a project management assistant performing automated triage for a newly created task.\n\n" +
            $"NEW TASK:\n{taskContext}\n\n" +
            $"TEAM MEMBERS:\n{memberList}\n\n" +
            $"RECENT TASKS IN PROJECT (last 20):\n{recentList}\n\n" +
            "Your job:\n" +
            "1. Suggest the best assignee from the team members list based on the task content.\n" +
            "2. Suggest a priority level: Low, Medium, High, or Critical.\n" +
            "3. Flag if this task looks like a duplicate of any recent task.\n\n" +
            "Reply in EXACTLY this JSON format (no markdown, raw JSON only):\n" +
            "{\n" +
            "  \"suggestedAssigneeName\": \"Name or null\",\n" +
            "  \"suggestedAssigneeId\": \"uuid-string or null\",\n" +
            "  \"suggestedPriority\": \"Low|Medium|High|Critical\",\n" +
            "  \"isPossibleDuplicate\": true|false,\n" +
            "  \"duplicateReason\": \"Explanation or null\",\n" +
            "  \"reasoning\": \"2-3 sentence explanation of all suggestions\"\n" +
            "}\n\n" +
            "Rules:\n" +
            "- suggestedAssigneeName and suggestedAssigneeId must come from the team members list, or be null if no match.\n" +
            "- isPossibleDuplicate is true only when the new task clearly overlaps with a recent task in title or intent.\n" +
            "- duplicateReason must name the similar task when isPossibleDuplicate is true, otherwise null.";

        var raw = await CallClaudeAsync(prompt, ct, maxTokens: 512);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var response = JsonSerializer.Deserialize<TriageResponse>(raw, options);
            if (response is null) return FallbackTriage();

            Guid? assigneeId = Guid.TryParse(response.SuggestedAssigneeId, out var parsed) ? parsed : null;

            return new TriageTaskDto(
                response.SuggestedAssigneeName,
                assigneeId,
                NormalizePriority(response.SuggestedPriority),
                response.IsPossibleDuplicate,
                response.DuplicateReason,
                response.Reasoning ?? string.Empty);
        }
        catch
        {
            return FallbackTriage();
        }
    }

    private static TriageTaskDto FallbackTriage() =>
        new(null, null, null, false, null, "AI triage is temporarily unavailable.");

    private sealed record TriageResponse(
        string? SuggestedAssigneeName,
        string? SuggestedAssigneeId,
        string? SuggestedPriority,
        bool IsPossibleDuplicate,
        string? DuplicateReason,
        string? Reasoning);

    private sealed record MeetingNotesResponse(
        string? Summary,
        List<string>? KeyDecisions,
        List<MeetingActionItemResponse>? ActionItems);

    private sealed record MeetingActionItemResponse(
        string? Title,
        string? Description,
        string? Priority,
        string? SuggestedAssignee,
        string? SuggestedDueDate);

    /// <inheritdoc/>
    public async Task<DashboardInsightsDto> GenerateDashboardInsightsAsync(
        int totalTasks,
        int completedTasks,
        int inProgressTasks,
        int overdueTasks,
        CancellationToken ct)
    {
        var completionPct = totalTasks == 0 ? 0 : (int)Math.Round(completedTasks * 100.0 / totalTasks);

        var prompt =
            "You are a project health analyst for TaskFlow AI. Based on the project metrics below, " +
            "generate a concise dashboard insight summary.\n\n" +
            "PROJECT METRICS:\n" +
            $"- Total tasks: {totalTasks}\n" +
            $"- Completed tasks: {completedTasks} ({completionPct}%)\n" +
            $"- Tasks in progress: {inProgressTasks}\n" +
            $"- Overdue tasks: {overdueTasks}\n\n" +
            "Instructions:\n" +
            "- Write a 2-4 sentence narrative describing the overall project health\n" +
            "- Include specific numbers and percentages\n" +
            "- Highlight risks or areas needing attention\n" +
            "- health_status must be exactly one of: \"Healthy\", \"At Risk\", or \"Critical\"\n" +
            "  - Healthy: completion >= 50% and overdue <= 0\n" +
            "  - At Risk: completion < 50% or overdue > 0\n" +
            "  - Critical: completion < 20% or overdue > 5\n\n" +
            "Reply in EXACTLY this JSON format (no markdown, raw JSON only):\n" +
            "{\n" +
            "  \"narrative\": \"2-4 sentence summary\",\n" +
            "  \"highlights\": [\"bullet 1\", \"bullet 2\", \"bullet 3\"],\n" +
            "  \"health_status\": \"Healthy|At Risk|Critical\"\n" +
            "}";

        var raw = await CallClaudeAsync(prompt, ct, maxTokens: 512);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var response = JsonSerializer.Deserialize<DashboardInsightsResponse>(raw, options);
            if (response is null) return FallbackDashboardInsights(totalTasks, completedTasks, inProgressTasks, overdueTasks);

            var healthStatus = response.HealthStatus is "Healthy" or "At Risk" or "Critical"
                ? response.HealthStatus
                : DetermineHealthStatus(completionPct, overdueTasks);

            return new DashboardInsightsDto(
                response.Narrative ?? string.Empty,
                response.Highlights ?? [],
                healthStatus);
        }
        catch
        {
            return FallbackDashboardInsights(totalTasks, completedTasks, inProgressTasks, overdueTasks);
        }
    }

    private static string DetermineHealthStatus(int completionPct, int overdueTasks) =>
        overdueTasks > 5 || completionPct < 20 ? "Critical"
        : overdueTasks > 0 || completionPct < 50 ? "At Risk"
        : "Healthy";

    private static DashboardInsightsDto FallbackDashboardInsights(
        int total, int completed, int inProgress, int overdue)
    {
        var completionPct = total == 0 ? 0 : (int)Math.Round(completed * 100.0 / total);
        var health = DetermineHealthStatus(completionPct, overdue);
        var narrative =
            $"The project has {total} tasks in total, {completed} of which are completed ({completionPct}%). " +
            $"There are currently {inProgress} tasks in progress" +
            (overdue > 0 ? $" and {overdue} overdue task(s) that need attention." : ".");
        var highlights = new List<string>
        {
            $"{completed}/{total} tasks completed ({completionPct}%)",
            $"{inProgress} task(s) in progress",
        };
        if (overdue > 0)
            highlights.Add($"{overdue} overdue task(s) require immediate attention");
        return new DashboardInsightsDto(narrative, highlights, health);
    }

    /// <inheritdoc/>
    public async Task<StatusDigestDto> GenerateStatusDigestAsync(
        string periodLabel,
        IReadOnlyList<string> completed,
        IReadOnlyList<string> inProgress,
        IReadOnlyList<string> blockers,
        CancellationToken ct)
    {
        var completedList = completed.Count > 0
            ? string.Join(", ", completed.Select(t => $"\"{t}\""))
            : "none";
        var inProgressList = inProgress.Count > 0
            ? string.Join(", ", inProgress.Select(t => $"\"{t}\""))
            : "none";
        var blockerList = blockers.Count > 0
            ? string.Join(", ", blockers.Select(t => $"\"{t}\""))
            : "none";

        var prompt =
            "You are a project status analyst for TaskFlow AI. Based on the task data below, " +
            "write a concise project status digest.\n\n" +
            $"PERIOD: {periodLabel}\n" +
            $"COMPLETED TASKS: {completedList}\n" +
            $"IN-PROGRESS TASKS: {inProgressList}\n" +
            $"BLOCKERS / OVERDUE: {blockerList}\n\n" +
            "Instructions:\n" +
            "- Write a 3-5 sentence narrative describing overall project health and progress\n" +
            "- Be specific — mention task names where relevant\n" +
            "- health_status must be exactly one of: \"Healthy\", \"At Risk\", or \"Critical\"\n" +
            "  - Healthy: no blockers and at least some tasks completed or in progress\n" +
            "  - At Risk: 1-5 blockers or no completed tasks\n" +
            "  - Critical: more than 5 blockers or no activity at all\n\n" +
            "Reply in EXACTLY this JSON format (no markdown, raw JSON only):\n" +
            "{\n" +
            "  \"narrative\": \"3-5 sentence summary\",\n" +
            "  \"health_status\": \"Healthy|At Risk|Critical\"\n" +
            "}";

        var raw = await CallClaudeAsync(prompt, ct, maxTokens: 512);

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var response = JsonSerializer.Deserialize<StatusDigestResponse>(raw, options);
            if (response is null)
                return FallbackStatusDigest(periodLabel, completed, inProgress, blockers);

            var healthStatus = response.HealthStatus is "Healthy" or "At Risk" or "Critical"
                ? response.HealthStatus
                : DetermineStatusDigestHealth(blockers.Count, completed.Count);

            return new StatusDigestDto(
                periodLabel,
                [.. completed],
                [.. inProgress],
                [.. blockers],
                response.Narrative ?? string.Empty,
                healthStatus);
        }
        catch
        {
            return FallbackStatusDigest(periodLabel, completed, inProgress, blockers);
        }
    }

    private static string DetermineStatusDigestHealth(int blockerCount, int completedCount) =>
        blockerCount > 5 ? "Critical"
        : blockerCount > 0 || completedCount == 0 ? "At Risk"
        : "Healthy";

    private static StatusDigestDto FallbackStatusDigest(
        string periodLabel,
        IReadOnlyList<string> completed,
        IReadOnlyList<string> inProgress,
        IReadOnlyList<string> blockers)
    {
        var health = DetermineStatusDigestHealth(blockers.Count, completed.Count);
        var narrative =
            $"During the {periodLabel.ToLowerInvariant()}, {completed.Count} task(s) were completed. " +
            $"There are currently {inProgress.Count} task(s) in progress" +
            (blockers.Count > 0
                ? $" and {blockers.Count} overdue task(s) that require immediate attention."
                : ".");
        return new StatusDigestDto(periodLabel, [.. completed], [.. inProgress], [.. blockers], narrative, health);
    }

    private sealed record StatusDigestResponse(
        string? Narrative,
        [property: JsonPropertyName("health_status")] string? HealthStatus);

    private sealed record DashboardInsightsResponse(
        string? Narrative,
        List<string>? Highlights,
        [property: JsonPropertyName("health_status")] string? HealthStatus);

    private sealed record RiskAssessmentResponse(
        List<RiskTaskScoreResponse>? Tasks,
        string? Summary,
        List<string>? Recommendations);

    private sealed record RiskTaskScoreResponse(
        string? TaskId,
        string? Title,
        string? Level,
        string? Reason);

    private async Task<string> CallClaudeAsync(string prompt, CancellationToken ct, int maxTokens = 512)
    {
        if (!_isConfigured)
            throw new InvalidOperationException("Anthropic API key is not configured. Set the Anthropic:ApiKey configuration value.");

        var body = JsonSerializer.Serialize(new
        {
            model = _model,
            max_tokens = maxTokens,
            messages = new[] { new { role = "user", content = prompt } }
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return doc.RootElement
                  .GetProperty("content")[0]
                  .GetProperty("text")
                  .GetString() ?? string.Empty;
    }
}
