using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using TaskFlow.Application.Interfaces;
using TaskFlow.Domain.Entities;
using Xunit;

namespace TaskFlow.Infrastructure.Tests.Integration;

/// <summary>HTTP-level tests for the AI endpoints. Repositories are stubbed, so no database is needed.</summary>
public sealed class AiEndpointTests : IDisposable
{
    private const string Issuer = "taskflow-api";
    private const string Audience = "taskflow-client";

    private readonly string _secretKey = Guid.NewGuid().ToString("N");
    private readonly ITaskRepository _tasks = Substitute.For<ITaskRepository>();
    private readonly IProjectRepository _projects = Substitute.For<IProjectRepository>();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public AiEndpointTests()
    {
        _tasks.GetAllAsync(Arg.Any<Guid?>(), Arg.Any<CancellationToken>()).Returns([]);

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Jwt:SecretKey", _secretKey);
            builder.UseSetting("Jwt:Issuer", Issuer);
            builder.UseSetting("Jwt:Audience", Audience);
            builder.UseSetting("Anthropic:ApiKey", string.Empty);
            builder.ConfigureTestServices(services =>
            {
                services.AddScoped(_ => _tasks);
                services.AddScoped(_ => _projects);
            });
        });

        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken());
    }

    [Theory]
    [InlineData("sprint-plan", """{"backlog":[null],"sprintCapacity":40}""")]
    [InlineData("risk-assessment", """{"tasks":[null]}""")]
    [InlineData("release-notes", """{"version":"1.0","completedTasks":[null]}""")]
    [InlineData("retrospective", """{"completed":[null]}""")]
    [InlineData("retrospective", """{"completed":[],"incomplete":[null]}""")]
    [InlineData("copilot", """{"question":"q","tasks":[null]}""")]
    public async Task Post_NullListElement_ReturnsBadRequest(string endpoint, string body)
    {
        var response = await PostAsync(endpoint, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("must not contain null items");
    }

    [Theory]
    [InlineData("dashboard-insights")]
    [InlineData("status-digest")]
    public async Task Get_NonExistentProject_ReturnsNotFound(string endpoint)
    {
        _projects.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((Project?)null);

        var response = await _client.GetAsync($"/api/ai/{endpoint}/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Project.NotFound");
    }

    [Theory]
    [InlineData("story-points", """{"title":"Fix login"}""")]
    [InlineData("triage", """{"title":"Fix login"}""")]
    public async Task Post_MissingApiKey_ReturnsNotConfigured(string endpoint, string body)
    {
        var response = await PostAsync(endpoint, body);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().Contain("AI.NotConfigured");
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> PostAsync(string endpoint, string body) =>
        _client.PostAsync($"/api/ai/{endpoint}", new StringContent(body, Encoding.UTF8, "application/json"));

    private string CreateToken()
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_secretKey)), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            Issuer,
            Audience,
            [new Claim(JwtRegisteredClaimNames.Sub, Guid.NewGuid().ToString())],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
