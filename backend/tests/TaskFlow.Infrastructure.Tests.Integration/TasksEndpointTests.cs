using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using TaskFlow.Infrastructure.Persistence;
using Xunit;

namespace TaskFlow.Infrastructure.Tests.Integration;

/// <summary>
/// Integration tests for the Tasks API endpoints. They need a PostgreSQL instance: CI supplies one through
/// ConnectionStrings__DefaultConnection; locally, start infrastructure/docker-compose.test.yml.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TasksEndpointTests : IAsyncLifetime
{
    private const string Issuer = "taskflow-api";
    private const string Audience = "taskflow-client";

    // Deliberately the test database, never the development one from appsettings.json.
    private const string LocalTestDatabase =
        "Host=localhost;Port=5433;Database=taskflow_test;Username=postgres;Password=postgres";

    private readonly string _secretKey = Guid.NewGuid().ToString("N");
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public TasksEndpointTests()
    {
        var connectionString =
            Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection") ?? LocalTestDatabase;

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", connectionString);
            builder.UseSetting("Jwt:SecretKey", _secretKey);
            builder.UseSetting("Jwt:Issuer", Issuer);
            builder.UseSetting("Jwt:Audience", Audience);
        });
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken());
    }

    public async Task InitializeAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await context.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task GetAll_ReturnsOk()
    {
        var response = await _client.GetAsync("/api/tasks");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetAll_WithoutToken_ReturnsUnauthorized()
    {
        using var anonymousClient = _factory.CreateClient();

        var response = await anonymousClient.GetAsync("/api/tasks");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task CreateTask_ValidPayload_ReturnsCreated()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/tasks", new { title = "Integration test task", priority = "Low" });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task CreateTask_EmptyTitle_ReturnsBadRequest()
    {
        var response = await _client.PostAsJsonAsync("/api/tasks", new { title = "", priority = "Low" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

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
