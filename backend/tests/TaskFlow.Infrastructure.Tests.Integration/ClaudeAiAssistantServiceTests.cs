using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using TaskFlow.Infrastructure.Services;
using Xunit;

namespace TaskFlow.Infrastructure.Tests.Integration;

/// <summary>Tests how <see cref="ClaudeAiAssistantService"/> interprets model responses, using a stubbed HTTP handler.</summary>
public sealed class ClaudeAiAssistantServiceTests
{
    [Fact]
    public async Task GenerateDashboardInsights_UsesHealthStatusFromModel()
    {
        var sut = CreateService("""{"narrative":"n","highlights":[],"health_status":"Critical"}""");

        // These metrics are "Healthy" under the fallback rules, so only the model's value yields "Critical".
        var result = await sut.GenerateDashboardInsightsAsync(10, 9, 1, 0, CancellationToken.None);

        result.HealthStatus.Should().Be("Critical");
    }

    [Fact]
    public async Task GenerateStatusDigest_UsesHealthStatusFromModel()
    {
        var sut = CreateService("""{"narrative":"n","health_status":"Critical"}""");

        var result = await sut.GenerateStatusDigestAsync("Last 7 days", ["Done"], [], [], CancellationToken.None);

        result.HealthStatus.Should().Be("Critical");
    }

    [Theory]
    [InlineData("Critical", "Critical")]
    [InlineData("high", "High")]
    [InlineData("Urgent", "Medium")]
    public async Task SuggestPriority_ReturnsOnlyValidTaskPriorities(string modelValue, string expected)
    {
        var sut = CreateService($$"""{"suggestedPriority":"{{modelValue}}","reasoning":"r"}""");

        var (priority, _) = await sut.SuggestPriorityAsync("Production down", null, CancellationToken.None);

        priority.Should().Be(expected);
    }

    [Theory]
    [InlineData("Critical", "Critical")]
    [InlineData("Urgent", null)]
    public async Task TriageTask_ReturnsOnlyValidTaskPriorities(string modelValue, string? expected)
    {
        var sut = CreateService($$"""{"suggestedPriority":"{{modelValue}}","isPossibleDuplicate":false,"reasoning":"r"}""");

        var result = await sut.TriageTaskAsync("Production down", null, [], [], CancellationToken.None);

        result.SuggestedPriority.Should().Be(expected);
    }

    private static ClaudeAiAssistantService CreateService(string modelText)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Anthropic:ApiKey"] = "test-key" })
            .Build();
        return new ClaudeAiAssistantService(new HttpClient(new StubHandler(modelText)), configuration);
    }

    private sealed class StubHandler(string modelText) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonSerializer.Serialize(new { content = new[] { new { type = "text", text = modelText } } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
