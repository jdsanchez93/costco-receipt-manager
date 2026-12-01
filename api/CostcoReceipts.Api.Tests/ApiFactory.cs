using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using CostcoReceipts.Api.Authorization;
using CostcoReceipts.Api.Data;
using CostcoReceipts.Api.Data.Entities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Testcontainers.MariaDb;

namespace CostcoReceipts.Api.Tests;

/// <summary>
/// The API in-process over a throwaway MariaDB, migrated the way a deploy
/// migrates production. One database for the whole run: tests keep apart by
/// making their own users and receipts, never by cleaning up.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    // The series production runs. Moving off it means updating this along
    // with the places CLAUDE.md lists.
    private readonly MariaDbContainer _db = new MariaDbBuilder("mariadb:11.8").Build();

    public async Task InitializeAsync()
    {
        await _db.StartAsync();
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        await _db.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:MySql", _db.GetConnectionString());
        // Required at startup, never contacted: TestAuthHandler stands in for
        // JWT bearer, and no test token reaches /userinfo.
        builder.UseSetting("Auth0:Domain", "auth0.test.invalid");
        builder.UseSetting("Auth0:Audience", "https://api.test.invalid");
        builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Warning));

        builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            services.PostConfigure<AuthenticationOptions>(o =>
            {
                o.DefaultScheme = TestAuthHandler.SchemeName;
                o.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                o.DefaultChallengeScheme = TestAuthHandler.SchemeName;
            });
        });
    }

    /// <summary>A client signed in as <paramref name="userId"/>, or signed out for null.</summary>
    public HttpClient As(string? userId)
    {
        var client = CreateClient();
        if (userId is not null) client.DefaultRequestHeaders.Add(TestAuthHandler.Header, userId);
        return client;
    }

    public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        using var scope = Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public Task WithDbAsync(Func<AppDbContext, Task> work) =>
        WithDbAsync(async db => { await work(db); return true; });
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFactory>
{
    public const string Name = "api";
}

/// <summary>Signs a request in as whoever its <see cref="Header"/> names; anonymous without one.</summary>
public sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";
    public const string Header = "X-Test-User";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(Header, out var userId) || string.IsNullOrEmpty(userId))
            return Task.FromResult(AuthenticateResult.NoResult());

        var identity = new ClaimsIdentity(
            [new Claim("sub", userId!), new Claim(ClaimTypes.NameIdentifier, userId!)], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

/// <summary>
/// Builds the state a test starts from straight into the database: people,
/// a receipt with its uploader as owner, placeholders, items, links.
/// </summary>
public sealed class Seed(ApiFactory api)
{
    /// <summary>
    /// A user with a real name and an email, and their self-contact, as
    /// provisioning leaves them after a good /userinfo fetch — so the
    /// middleware has nothing to fetch.
    /// </summary>
    public async Task<string> UserAsync(string name)
    {
        var userId = $"auth0|{name.Replace(' ', '-').ToLowerInvariant()}-{Guid.NewGuid():N}";
        var now = DateTime.UtcNow;
        await api.WithDbAsync(async db =>
        {
            db.Users.Add(new User { UserId = userId, DisplayName = name, Email = $"{Guid.NewGuid():N}@test.invalid", CreatedAt = now, LastSeenAt = now });
            db.Contacts.Add(new Contact { OwnerUserId = userId, UserId = userId, DisplayName = name, Email = "self@test.invalid", CreatedAt = now });
            await db.SaveChangesAsync();
        });
        return userId;
    }

    /// <summary>A receipt uploaded by <paramref name="uploaderId"/>, who is on it as its owner.</summary>
    public async Task<string> ReceiptAsync(string uploaderId, DateTime? createdAt = null)
    {
        var receiptId = Guid.NewGuid().ToString();
        var at = createdAt ?? DateTime.UtcNow;
        await api.WithDbAsync(async db =>
        {
            var self = await db.Contacts.SingleAsync(c => c.OwnerUserId == uploaderId && c.UserId == uploaderId);
            db.Receipts.Add(new Receipt { ReceiptId = receiptId, OwnerUserId = uploaderId, CreatedAt = at, ProcessingStatus = "completed" });
            db.ReceiptMembers.Add(new ReceiptMember { ReceiptId = receiptId, ContactId = self.ContactId, Role = ReceiptRoles.Owner, AddedAt = at });
            await db.SaveChangesAsync();
        });
        return receiptId;
    }

    /// <summary>A placeholder in <paramref name="ownerUserId"/>'s book.</summary>
    public Task<long> PlaceholderAsync(string ownerUserId, string name) =>
        api.WithDbAsync(async db =>
        {
            var c = new Contact { OwnerUserId = ownerUserId, DisplayName = name, CreatedAt = DateTime.UtcNow };
            db.Contacts.Add(c);
            await db.SaveChangesAsync();
            return c.ContactId;
        });

    /// <summary>Puts a contact on a receipt; returns the membership's id.</summary>
    public Task<long> MemberAsync(string receiptId, long contactId, string role = ReceiptRoles.Editor) =>
        api.WithDbAsync(async db =>
        {
            var m = new ReceiptMember { ReceiptId = receiptId, ContactId = contactId, Role = role, AddedAt = DateTime.UtcNow };
            db.ReceiptMembers.Add(m);
            await db.SaveChangesAsync();
            return m.Id;
        });

    /// <summary>An item on the receipt, assigned to <paramref name="memberIds"/>.</summary>
    public Task<long> ItemAsync(string receiptId, params long[] memberIds) =>
        api.WithDbAsync(async db =>
        {
            var index = await db.ReceiptItems.CountAsync(i => i.ReceiptId == receiptId);
            var item = new ReceiptItem { ReceiptId = receiptId, ItemIndex = index, ItemName = $"Item {index}", Price = 10m, CreatedAt = DateTime.UtcNow };
            item.Assignments.AddRange(memberIds.Select(id => new ReceiptItemAssignment { ReceiptMemberId = id }));
            db.ReceiptItems.Add(item);
            await db.SaveChangesAsync();
            return item.Id;
        });

    /// <summary>A share link on the receipt; returns its token.</summary>
    public Task<string> LinkAsync(string receiptId, string createdBy, TimeSpan? expiresIn = null, bool active = true) =>
        api.WithDbAsync(async db =>
        {
            var token = Guid.NewGuid().ToString("N");
            var now = DateTime.UtcNow;
            db.ReceiptShares.Add(new ReceiptShare
            {
                ReceiptId = receiptId,
                ShareToken = token,
                OwnerUserId = createdBy,
                CreatedAt = now,
                ExpiresAt = now + (expiresIn ?? TimeSpan.FromDays(30)),
                IsActive = active,
            });
            await db.SaveChangesAsync();
            return token;
        });
}

public static class HttpExtensions
{
    public static Task<HttpResponseMessage> ClaimAsync(this HttpClient client, string token, long memberId) =>
        client.PostAsJsonAsync($"/api/receipts/shared/{token}/claim", new { memberId });

    public static async Task<string> ErrorAsync(this HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, object>>();
        return body?["error"]?.ToString() ?? string.Empty;
    }
}
