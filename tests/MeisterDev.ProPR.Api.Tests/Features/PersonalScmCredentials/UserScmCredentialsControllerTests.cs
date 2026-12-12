// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using MeisterDev.ProPR.Application.DTOs;
using MeisterDev.ProPR.Application.Features.PersonalScmCredentials;
using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Entities;
using MeisterDev.ProPR.Domain.Enums;
using MeisterDev.ProPR.Domain.ValueObjects;
using MeisterDev.ProPR.Infrastructure.Auth;
using MeisterDev.ProPR.Infrastructure.Data;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using MeisterDev.ProPR.Infrastructure.Features.IdentityAndAccess;
using MeisterDev.ProPR.Infrastructure.Features.PersonalScmCredentials;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace MeisterDev.ProPR.Api.Tests.Features.PersonalScmCredentials;

public sealed class UserScmCredentialsControllerTests(UserScmCredentialsControllerTests.Factory factory)
    : IClassFixture<UserScmCredentialsControllerTests.Factory>
{
    private const string Host = "https://git.example.com";
    private const string Scope = "https://git.example.com/acme";
    private const string OtherScope = "https://git.example.com/platform";

    [Fact]
    public async Task List_WithoutAuthentication_Returns401()
    {
        var response = await factory.CreateClient().GetAsync("/users/me/scm-credentials");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Options_UserWithAClientRole_ListsTheClientsHostAndOrganization()
    {
        using var client = factory.CreateAuthenticatedClient(factory.MemberId);

        var options = JsonDocument.Parse(await client.GetStringAsync("/users/me/scm-credentials/options")).RootElement;

        Assert.True(options.GetProperty("personalTokensPermitted").GetBoolean());
        var target = Assert.Single(options.GetProperty("targets").EnumerateArray());
        Assert.Equal("forgejo", target.GetProperty("provider").GetString());
        Assert.Equal(Scope, Assert.Single(target.GetProperty("scopes").EnumerateArray()).GetProperty("scopePath").GetString());
    }

    [Fact]
    public async Task Options_UserWithoutClients_IsNotPermitted()
    {
        using var client = factory.CreateAuthenticatedClient(factory.OutsiderId);

        var options = JsonDocument.Parse(await client.GetStringAsync("/users/me/scm-credentials/options")).RootElement;

        Assert.False(options.GetProperty("personalTokensPermitted").GetBoolean());
        Assert.Empty(options.GetProperty("targets").EnumerateArray());
    }

    [Fact]
    public async Task Create_ThenList_NeverReturnsTheToken()
    {
        using var client = factory.CreateAuthenticatedClient(factory.MemberId);

        var created = await client.PostAsJsonAsync("/users/me/scm-credentials", CreateBody(FakeProbe.ValidToken));
        var createdBody = await created.Content.ReadAsStringAsync();
        var listBody = await client.GetStringAsync("/users/me/scm-credentials");

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.DoesNotContain(FakeProbe.ValidToken, createdBody, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeProbe.ValidToken, listBody, StringComparison.Ordinal);
        var listed = Assert.Single(
            JsonDocument.Parse(listBody).RootElement.EnumerateArray(),
            item => item.GetProperty("id").GetString() == JsonDocument.Parse(createdBody).RootElement.GetProperty("id").GetString());
        Assert.Equal("alice", listed.GetProperty("accountLogin").GetString());
        Assert.Equal("all", listed.GetProperty("repositorySelection").GetString());
    }

    [Fact]
    public async Task CheckAndCreate_HostUnreachable_Return502AndStoreNothing()
    {
        using var client = factory.CreateAuthenticatedClient(factory.MemberId);
        var before = await client.GetStringAsync("/users/me/scm-credentials");

        var check = await client.PostAsJsonAsync(
            "/users/me/scm-credentials/check",
            new { provider = "forgejo", hostBaseUrl = Host, scopePath = Scope, token = FakeProbe.UnreachableHostToken });
        var create = await client.PostAsJsonAsync("/users/me/scm-credentials", CreateBody(FakeProbe.UnreachableHostToken));

        Assert.Equal(HttpStatusCode.BadGateway, check.StatusCode);
        Assert.Equal(HttpStatusCode.BadGateway, create.StatusCode);
        Assert.Contains(
            $"could not reach {Host}",
            JsonDocument.Parse(await check.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString(),
            StringComparison.Ordinal);
        Assert.Equal(before, await client.GetStringAsync("/users/me/scm-credentials"));
    }

    [Fact]
    public async Task Create_RefusedToken_Returns400()
    {
        using var client = factory.CreateAuthenticatedClient(factory.MemberId);

        var response = await client.PostAsJsonAsync("/users/me/scm-credentials", CreateBody("revoked"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // The other member has a role on a client that connects to the same host but covers another organization, so the
    // refusal comes from the clients of the user and not from a user without any client.
    [Fact]
    public async Task Create_OrganizationOfAnotherUsersClient_Returns403AndStoresNothing()
    {
        using var client = factory.CreateAuthenticatedClient(factory.OtherMemberId);
        var options = JsonDocument.Parse(await client.GetStringAsync("/users/me/scm-credentials/options")).RootElement;

        var response = await client.PostAsJsonAsync("/users/me/scm-credentials", CreateBody(FakeProbe.ValidToken));

        Assert.True(options.GetProperty("personalTokensPermitted").GetBoolean());
        var scope = Assert.Single(Assert.Single(options.GetProperty("targets").EnumerateArray()).GetProperty("scopes").EnumerateArray());
        Assert.Equal(OtherScope, scope.GetProperty("scopePath").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("[]", await client.GetStringAsync("/users/me/scm-credentials"));
    }

    [Fact]
    public async Task Create_WithoutRepositorySelection_Returns400AndStoresNothing()
    {
        using var client = factory.CreateAuthenticatedClient(factory.OtherMemberId);

        var response = await client.PostAsJsonAsync(
            "/users/me/scm-credentials",
            new
            {
                provider = "forgejo",
                hostBaseUrl = Host,
                scopePath = OtherScope,
                displayName = "Forgejo",
                token = FakeProbe.ValidToken,
                repositoryIds = new[] { "1" },
            });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("[]", await client.GetStringAsync("/users/me/scm-credentials"));
    }

    [Fact]
    public async Task Update_WithoutRepositorySelection_Returns400AndKeepsTheSelection()
    {
        using var client = factory.CreateAuthenticatedClient(factory.MemberId);
        var created = await client.PostAsJsonAsync(
            "/users/me/scm-credentials",
            new
            {
                provider = "forgejo",
                hostBaseUrl = Host,
                scopePath = Scope,
                displayName = "Forgejo",
                token = FakeProbe.ValidToken,
                repositorySelection = "selected",
                repositoryIds = new[] { "1" },
            });
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();

        var response = await client.PutAsJsonAsync($"/users/me/scm-credentials/{id}", new { displayName = "Renamed" });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var stored = Assert.Single(
            JsonDocument.Parse(await client.GetStringAsync("/users/me/scm-credentials")).RootElement.EnumerateArray(),
            item => item.GetProperty("id").GetString() == id);
        Assert.Equal("Forgejo", stored.GetProperty("displayName").GetString());
        Assert.Equal("selected", stored.GetProperty("repositorySelection").GetString());
        Assert.Equal("1", Assert.Single(stored.GetProperty("repositories").EnumerateArray()).GetProperty("externalRepositoryId").GetString());
    }

    [Fact]
    public async Task CreateAndUpdate_UndefinedRepositorySelection_Return400()
    {
        using var client = factory.CreateAuthenticatedClient(factory.MemberId);
        var created = await client.PostAsJsonAsync("/users/me/scm-credentials", CreateBody(FakeProbe.ValidToken));
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();

        var create = await client.PostAsJsonAsync(
            "/users/me/scm-credentials",
            new
            {
                provider = "forgejo",
                hostBaseUrl = Host,
                scopePath = Scope,
                displayName = "Forgejo",
                token = FakeProbe.ValidToken,
                repositorySelection = 2,
                repositoryIds = new[] { "1" },
            });
        var update = await client.PutAsJsonAsync(
            $"/users/me/scm-credentials/{id}",
            new { displayName = "Renamed", repositorySelection = 2, repositoryIds = new[] { "1" } });

        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
        var stored = Assert.Single(
            JsonDocument.Parse(await client.GetStringAsync("/users/me/scm-credentials")).RootElement.EnumerateArray(),
            item => item.GetProperty("id").GetString() == id);
        Assert.Equal("all", stored.GetProperty("repositorySelection").GetString());
    }

    [Fact]
    public async Task Update_TokenReplacedWhileTheCheckRan_Returns409AndKeepsTheReplacement()
    {
        using var client = factory.CreateAuthenticatedClient(factory.MemberId);
        var created = await client.PostAsJsonAsync("/users/me/scm-credentials", CreateBody(FakeProbe.ValidToken));
        var id = Guid.Parse(JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString()!);
        var probe = factory.Services.GetServices<IPersonalScmTokenProbe>().OfType<FakeProbe>().Single();
        probe.DuringCheck = () => factory.ReplaceStoredToken(id, "replaced-protected-token");

        HttpResponseMessage response;
        try
        {
            response = await client.PutAsJsonAsync(
                $"/users/me/scm-credentials/{id}",
                new { displayName = "Renamed", repositorySelection = "all", repositoryIds = Array.Empty<string>() });
        }
        finally
        {
            probe.DuringCheck = null;
        }

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("Check the token again", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var stored = Assert.Single(
            JsonDocument.Parse(await client.GetStringAsync("/users/me/scm-credentials")).RootElement.EnumerateArray(),
            item => item.GetProperty("id").GetString() == id.ToString());
        Assert.Equal("Forgejo", stored.GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task Delete_TokenOfAnotherUser_Returns404AndKeepsIt()
    {
        using var owner = factory.CreateAuthenticatedClient(factory.MemberId);
        var created = await owner.PostAsJsonAsync("/users/me/scm-credentials", CreateBody(FakeProbe.ValidToken));
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();
        using var outsider = factory.CreateAuthenticatedClient(factory.OutsiderId);

        var response = await outsider.DeleteAsync($"/users/me/scm-credentials/{id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(id!, await owner.GetStringAsync("/users/me/scm-credentials"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StoredToken_AfterTheTenantTurnedPersonalTokensOff_Returns403ForVerifyAndCanBeDeleted()
    {
        using var client = factory.CreateAuthenticatedClient(factory.MemberId);
        var created = await client.PostAsJsonAsync("/users/me/scm-credentials", CreateBody(FakeProbe.ValidToken));
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();

        factory.SetPersonalTokensEnabled(false);
        try
        {
            var verify = await client.PostAsync($"/users/me/scm-credentials/{id}/verify", null);
            var repositories = await client.GetAsync($"/users/me/scm-credentials/{id}/repositories");
            var delete = await client.DeleteAsync($"/users/me/scm-credentials/{id}");

            Assert.Equal(HttpStatusCode.Forbidden, verify.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, repositories.StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        }
        finally
        {
            factory.SetPersonalTokensEnabled(true);
        }
    }

    private static object CreateBody(string token) => new
    {
        provider = "forgejo",
        hostBaseUrl = Host,
        scopePath = Scope,
        displayName = "Forgejo",
        token,
        repositorySelection = "all",
        repositoryIds = Array.Empty<string>(),
    };

    public sealed class FakeProbe : IPersonalScmTokenProbe
    {
        public const string ValidToken = "valid-personal-token-value";

        // A token for which the fake behaves like a host that does not accept connections.
        public const string UnreachableHostToken = "token-for-an-unreachable-host";

        public ScmProvider Provider => ScmProvider.Forgejo;

        // Runs while the check of a token is in progress, standing in for another request that changes the token.
        public Action? DuringCheck { get; set; }

        public Task<PersonalScmTokenCheck> CheckAsync(ProviderHostRef host, string scopePath, string token, CancellationToken ct)
        {
            this.DuringCheck?.Invoke();
            return token switch
            {
                ValidToken => Task.FromResult(new PersonalScmTokenCheck("alice", [new PersonalScmRepository("1", "acme/shop", "shop")])),
                UnreachableHostToken => throw new HttpRequestException("Connection refused (git.example.com:443)"),
                _ => throw new InvalidOperationException("Forgejo connection authentication failed."),
            };
        }
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        private const string TestJwtSecret = "test-jwt-secret-min-32-chars-long!!";
        private readonly string _dbName = $"TestDb_ScmCredentials_{Guid.NewGuid()}";
        private readonly InMemoryDatabaseRoot _dbRoot = new();
        private readonly Guid _clientId = Guid.NewGuid();
        private readonly Guid _otherClientId = Guid.NewGuid();
        private bool _seeded;

        public Guid MemberId { get; } = Guid.NewGuid();

        public Guid OutsiderId { get; } = Guid.NewGuid();

        public Guid OtherMemberId { get; } = Guid.NewGuid();

        public HttpClient CreateAuthenticatedClient(Guid userId)
        {
            this.EnsureSeeded();
            var client = this.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", GenerateUserToken(userId));
            return client;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("MEISTER_DISABLE_HOSTED_SERVICES", "true");
            builder.UseSetting("AI_ENDPOINT", "https://fake.openai.azure.com/");
            builder.UseSetting("AI_DEPLOYMENT", "gpt-4o");
            builder.UseSetting("MEISTER_JWT_SECRET", TestJwtSecret);

            var dbName = this._dbName;
            var dbRoot = this._dbRoot;
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IJwtTokenService, JwtTokenService>();
                services.AddSingleton(Substitute.For<IPullRequestFetcher>());
                services.AddSingleton(Substitute.For<IAdoCommentPoster>());
                services.AddSingleton(Substitute.For<IAssignedReviewDiscoveryService>());
                services.AddDbContext<MeisterProPRDbContext>(options => options.UseInMemoryDatabase(dbName, dbRoot));

                services.AddScoped<IPersonalScmCredentialStore, PersonalScmCredentialStore>();
                services.AddScoped<PersonalScmCredentialService>();
                // The provider probes need the client connection services of a database installation; the fake
                // probe stands in for all of them.
                services.RemoveAll<IPersonalScmTokenProbe>();
                services.AddSingleton<IPersonalScmTokenProbe, FakeProbe>();

                var users = Substitute.For<IUserRepository>();
                users.GetByIdWithAssignmentsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                    .Returns(call => Task.FromResult<AppUser?>(this.CreateUser(call.Arg<Guid>())));
                services.AddSingleton(users);

                var crawl = Substitute.For<ICrawlConfigurationRepository>();
                crawl.GetAllActiveAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<CrawlConfigurationDto>>([]));
                services.AddSingleton(crawl);
                services.AddSingleton(Substitute.For<IJobRepository>());
            });
        }

        private AppUser? CreateUser(Guid userId)
        {
            var user = new AppUser { Id = userId, Username = userId.ToString("N"), IsActive = true };
            var clientId = userId == this.MemberId ? this._clientId : userId == this.OtherMemberId ? this._otherClientId : (Guid?)null;
            if (clientId is { } assigned)
            {
                user.ClientAssignments.Add(
                    new UserClientRole
                    {
                        Id = Guid.NewGuid(),
                        UserId = userId,
                        ClientId = assigned,
                        Role = ClientRole.ClientViewer,
                    });
            }

            return user;
        }

        public void SetPersonalTokensEnabled(bool enabled)
        {
            this.EnsureSeeded();
            using var scope = this.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.Tenants.Single(tenant => tenant.Id == TenantCatalog.SystemTenantId).PersonalScmTokensEnabled = enabled;
            db.SaveChanges();
        }

        public void ReplaceStoredToken(Guid credentialId, string protectedToken)
        {
            using var scope = this.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            db.UserScmCredentials.Single(credential => credential.Id == credentialId).ProtectedToken = protectedToken;
            db.SaveChanges();
        }

        private void EnsureSeeded()
        {
            if (this._seeded)
            {
                return;
            }

            using var scope = this.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeisterProPRDbContext>();
            if (!db.Tenants.Any(tenant => tenant.Id == TenantCatalog.SystemTenantId))
            {
                db.Tenants.Add(
                    new TenantRecord
                    {
                        Id = TenantCatalog.SystemTenantId,
                        Slug = "system",
                        DisplayName = "System",
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    });
            }

            SeedClient(db, this._clientId, "acme", Scope);
            SeedClient(db, this._otherClientId, "platform", OtherScope);
            db.SaveChanges();
            this._seeded = true;
        }

        // A client of the System tenant with a Forgejo connection to the shared host and one organization scope.
        private static void SeedClient(MeisterProPRDbContext db, Guid clientId, string organization, string scopePath)
        {
            var connectionId = Guid.NewGuid();
            db.Clients.Add(
                new ClientRecord
                {
                    Id = clientId,
                    TenantId = TenantCatalog.SystemTenantId,
                    DisplayName = $"Client {organization}",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                });
            db.ClientScmConnections.Add(
                new ClientScmConnectionRecord
                {
                    Id = connectionId,
                    ClientId = clientId,
                    Provider = ScmProvider.Forgejo,
                    HostBaseUrl = Host,
                    AuthenticationKind = ScmAuthenticationKind.PersonalAccessToken,
                    DisplayName = "Forgejo",
                    EncryptedSecretMaterial = "protected",
                    VerificationStatus = "verified",
                    IsActive = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
            db.ClientScmScopes.Add(
                new ClientScmScopeRecord
                {
                    Id = Guid.NewGuid(),
                    ClientId = clientId,
                    ConnectionId = connectionId,
                    ScopeType = "organization",
                    ExternalScopeId = organization,
                    ScopePath = scopePath,
                    DisplayName = organization,
                    VerificationStatus = "verified",
                    IsEnabled = true,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
        }

        private static string GenerateUserToken(Guid userId)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestJwtSecret));
            var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
            return handler.WriteToken(
                handler.CreateToken(
                    new SecurityTokenDescriptor
                    {
                        Subject = new ClaimsIdentity([new Claim("sub", userId.ToString()), new Claim("global_role", "User")]),
                        Expires = DateTime.UtcNow.AddHours(1),
                        SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
                        Issuer = "meisterpropr",
                        Audience = "meisterpropr",
                    }));
        }
    }
}
