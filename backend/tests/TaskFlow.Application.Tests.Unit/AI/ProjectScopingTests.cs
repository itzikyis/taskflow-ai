using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TaskFlow.Application.AI.Queries.NaturalLanguageSearch;
using TaskFlow.Application.AI.Queries.TriageTask;
using TaskFlow.Application.Interfaces;
using TaskFlow.Application.Search;
using TaskFlow.Domain.Entities;
using TaskFlow.Domain.ValueObjects;
using Xunit;

namespace TaskFlow.Application.Tests.Unit.AI;

/// <summary>AI queries that accept a project id must only consider that project's tasks.</summary>
public sealed class ProjectScopingTests
{
    private static readonly Guid ProjectId = Guid.NewGuid();

    private readonly ITaskRepository _tasks = Substitute.For<ITaskRepository>();
    private readonly IAiAssistantService _ai = Substitute.For<IAiAssistantService>();
    private readonly TaskItem _inProject = CreateTask("In project");
    private readonly TaskItem _elsewhere = CreateTask("Elsewhere");

    public ProjectScopingTests()
    {
        _tasks.GetByProjectIdAsync(ProjectId, Arg.Any<CancellationToken>()).Returns([_inProject]);
        _tasks.GetAllAsync(Arg.Any<Guid?>(), Arg.Any<CancellationToken>()).Returns([_inProject, _elsewhere]);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task Search_RespectsOptionalProject(bool scoped, int expectedCount)
    {
        var interpreter = Substitute.For<ITaskSearchInterpreter>();
        interpreter.Interpret(Arg.Any<string>()).Returns(TaskSearchFilter.Empty);
        interpreter.Describe(Arg.Any<TaskSearchFilter>()).Returns("all tasks");
        var sut = new NaturalLanguageSearchQueryHandler(interpreter, _tasks);

        var result = await sut.Handle(
            new NaturalLanguageSearchQuery("anything", Guid.NewGuid(), scoped ? ProjectId : null), CancellationToken.None);

        result.Value!.Tasks.Should().HaveCount(expectedCount);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task TriageByContent_RespectsOptionalProject(bool scoped, int expectedCandidates)
    {
        var detector = Substitute.For<IDuplicateTaskDetectionService>();
        detector.FindDuplicates(default!, default, default!, default).ReturnsForAnyArgs([]);
        _ai.SuggestPriorityAsync(default!, default, default).ReturnsForAnyArgs(("High", "reason"));
        var sut = new TriageByContentQueryHandler(_ai, detector, _tasks, NullLogger<TriageByContentQueryHandler>.Instance);

        var result = await sut.Handle(
            new TriageByContentQuery("Title", null, scoped ? ProjectId : null), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        detector.ReceivedWithAnyArgs(1).FindDuplicates(default!, default, default!, default);
        var candidates = (IEnumerable<(Guid, string, string?)>)detector.ReceivedCalls().Single().GetArguments()[2]!;
        candidates.Should().HaveCount(expectedCandidates);
    }

    [Fact]
    public async Task TriageTask_ComparesOnlyWithTasksInProject()
    {
        var task = CreateTask("New task");
        _tasks.GetByIdAsync(task.Id, Arg.Any<CancellationToken>()).Returns(task);
        var teams = Substitute.For<ITeamRepository>();
        teams.GetAllAsync(Arg.Any<CancellationToken>()).Returns([]);
        var sut = new TriageTaskQueryHandler(
            _ai, _tasks, teams, Substitute.For<IUserRepository>(), NullLogger<TriageTaskQueryHandler>.Instance);

        await sut.Handle(new TriageTaskQuery(task.Id, ProjectId), CancellationToken.None);

        await _ai.Received(1).TriageTaskAsync(
            task.Title,
            task.Description,
            Arg.Any<IReadOnlyList<(Guid Id, string Name)>>(),
            Arg.Is<IReadOnlyList<(string Title, string? Description)>>(t => t.Count == 1 && t[0].Title == _inProject.Title),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void TriageByContent_ProjectIsOptionalButNotEmptyGuid()
    {
        var validator = new TriageByContentQueryValidator();

        validator.Validate(new TriageByContentQuery("Title", null, null)).IsValid.Should().BeTrue();
        validator.Validate(new TriageByContentQuery("Title", null, ProjectId)).IsValid.Should().BeTrue();
        validator.Validate(new TriageByContentQuery("Title", null, Guid.Empty)).IsValid.Should().BeFalse();
    }

    private static TaskItem CreateTask(string title) =>
        TaskItem.Create(title, null, TaskPriority.Medium, Guid.NewGuid()).Value!;
}
