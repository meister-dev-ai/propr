// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MeisterDev.ProPR.Api.Tests.Features.Reviewing.Intake;

/// <summary>
///     The requests to start and to stop reviews by coordinates answer every invalid body with <c>400</c> and the plain
///     <c>{"error": "..."}</c>, also a body that model binding cannot read.
/// </summary>
public sealed class ReviewByCoordinatesRequestValidationTests(ReviewJobIntakeIntegrationTests.IntakeApiFactory factory)
    : IClassFixture<ReviewJobIntakeIntegrationTests.IntakeApiFactory>
{
    public static TheoryData<string> Paths => new() { "by-coordinates", "by-coordinates/stop" };

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task APullRequestIdThatIsAString_IsRefusedWithThePlainError(string path)
    {
        var response = await this.PostAsync(
            path,
            """{"providerScopePath":"https://git.example.com","providerProjectKey":"acme","repositoryId":"7","pullRequestId":"forty-two"}""");

        await AssertPlainErrorAsync(response);
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task AnEmptyBody_IsRefusedWithThePlainError(string path)
    {
        var response = await this.PostAsync(path, string.Empty);

        await AssertPlainErrorAsync(response);
    }

    // The pause of automatic reviews stores the coordinates in columns of 512 and 256 characters.
    [Theory]
    [MemberData(nameof(Paths))]
    public async Task CoordinatesLongerThanTheirColumns_AreRefusedWithThePlainError(string path)
    {
        var tooLong = new[]
        {
            Body(new string('s', 513), "acme", "7"),
            Body("https://git.example.com", new string('p', 513), "7"),
            Body("https://git.example.com", "acme", new string('r', 257)),
        };

        foreach (var body in tooLong)
        {
            await AssertPlainErrorAsync(await this.PostAsync(path, body));
        }
    }

    private static string Body(string scopePath, string projectKey, string repositoryId) =>
        JsonSerializer.Serialize(new { providerScopePath = scopePath, providerProjectKey = projectKey, repositoryId, pullRequestId = 42 });

    private async Task<HttpResponseMessage> PostAsync(string path, string body)
    {
        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/clients/{factory.ClientId}/reviewing/jobs/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", factory.GenerateUserToken(factory.ClientAdministratorUserId));
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private static async Task AssertPlainErrorAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
        Assert.False(body.TryGetProperty("errors", out _));
        Assert.False(body.TryGetProperty("title", out _));
    }
}
