using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OneBiz.Contracts;
using OneBiz.Platform.Data.Entities;
using Wolverine.Tracking;

namespace OneBiz.Platform.Tests;

public sealed class ChangePlanTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UpgradePreservesHistoryAndReturnsTheNewModules()
    {
        var tenant = await CreateTenantAsync();
        using var client = AdminClient(tenant.Slug);

        var (tracked, result) = await TrackChangeAsync(client, "growth");
        using var response = result;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<TenantDto>(Ct);
        Assert.NotNull(body?.Plan);
        Assert.Equal(tenant.Slug, body.Slug);
        Assert.Equal("growth", body.Plan.Code);
        Assert.Equal(["crm", "commerce", "inventory", "website"], body.Plan.Modules);
        // The answer replaces the shell's tenant, so it carries the site links of the new plan as well.
        Assert.Equal($"https://{tenant.Slug}.dev.localhost:7010/admin", body.Website?.AdminUrl);
        var current = await client.GetFromJsonAsync<TenantDto>(new Uri("/api/tenant", UriKind.Relative), Ct);
        Assert.NotNull(current?.Plan);
        Assert.Equal("growth", current.Plan.Code);
        Assert.Equal(body.Plan.Modules, current.Plan.Modules);

        await using var db = factory.CreateOwnerContext();
        var subscriptions = await db.Subscriptions.IgnoreQueryFilters().Where(s => s.TenantId == tenant.Id).ToListAsync(Ct);
        Assert.Equal(2, subscriptions.Count);
        var old = Assert.Single(subscriptions, s => s.Status == SubscriptionStatus.Ended);
        Assert.Equal("free", old.PlanCode);
        Assert.Equal(PlatformApiFactory.Now, old.EndedAt);
        var active = Assert.Single(subscriptions, s => s.Status == SubscriptionStatus.Active);
        Assert.Equal("growth", active.PlanCode);
        Assert.Equal(PlatformApiFactory.Now, active.StartedAt);
        Assert.Null(active.EndedAt);

        var envelope = Assert.Single(tracked.Sent.Envelopes(), e => e.Message is SubscriptionChanged);
        var @event = Assert.IsType<SubscriptionChanged>(envelope.Message);
        Assert.Equal(7, @event.EventId.Version);
        Assert.Equal(tenant.Id, @event.TenantId);
        Assert.Equal(PlatformApiFactory.Now, @event.OccurredAt);
        Assert.Equal(EventTypes.SubscriptionChanged, envelope.MessageType);
        Assert.Equal(EventTypes.SubscriptionChanged, @event.Type);
        Assert.Equal(new SubscriptionChangedPayload(tenant.Slug, "growth", "free", active.Id), @event.Payload);
    }

    [Theory]
    [InlineData("missing", HttpStatusCode.BadRequest)]
    [InlineData("free", HttpStatusCode.Conflict)]
    public async Task InvalidChangeLeavesTheSubscriptionUntouched(string plan, HttpStatusCode expected)
    {
        var tenant = await CreateTenantAsync();
        using var client = AdminClient(tenant.Slug);

        var (tracked, result) = await TrackChangeAsync(client, plan);
        using var response = result;

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        if (expected == HttpStatusCode.BadRequest)
        {
            Assert.True(problem.GetProperty("errors").TryGetProperty("planCode", out _));
        }
        else
        {
            Assert.Equal("Already on this plan", problem.GetProperty("title").GetString());
        }

        await AssertSingleActiveAsync(tenant.Id, "free");
        Assert.Empty(tracked.Sent.MessagesOf<SubscriptionChanged>());
    }

    [Fact]
    public async Task MemberCannotChangeBilling()
    {
        var tenant = await CreateTenantAsync();
        using var client = factory.CreateClientFor([tenant.Slug]);

        using var response = await ChangeAsync(client, "growth");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        await AssertSingleActiveAsync(tenant.Id, "free");
    }

    [Fact]
    public async Task TenantWithoutASubscriptionCanChooseAPlan()
    {
        var tenant = await CreateTenantAsync(withSubscription: false);
        using var client = AdminClient(tenant.Slug);

        using var response = await ChangeAsync(client, "growth");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertSingleActiveAsync(tenant.Id, "growth");
    }

    [Fact]
    public async Task ChangingOneTenantLeavesTheOtherTenantUntouched()
    {
        var tenant = await CreateTenantAsync();
        var other = await CreateTenantAsync();
        using var client = factory.CreateClientFor([tenant.Slug, other.Slug], adminOf: [tenant.Slug, other.Slug]);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenant.Slug);

        using var response = await ChangeAsync(client, "growth");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertSingleActiveAsync(other.Id, "free");
    }

    [Fact]
    public async Task ConcurrentChangesHaveOneWinnerAndOneConflict()
    {
        var tenant = await CreateTenantAsync();
        using var first = AdminClient(tenant.Slug);
        using var second = AdminClient(tenant.Slug);
        factory.CommandInterceptor = new ConcurrentUpdateBarrier();
        try
        {
            // Both requests read the same active subscription before either UPDATE is sent.
            var responses = await Task.WhenAll(ChangeAsync(first, "growth"), ChangeAsync(second, "pro"));
            try
            {
                Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
                var conflict = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
                var problem = await conflict.Content.ReadFromJsonAsync<JsonElement>(Ct);
                Assert.Equal("Plan was changed concurrently, retry", problem.GetProperty("title").GetString());

                await using var db = factory.CreateOwnerContext();
                var subscriptions = await db.Subscriptions.IgnoreQueryFilters().Where(s => s.TenantId == tenant.Id).ToListAsync(Ct);
                Assert.Equal(2, subscriptions.Count);
                var active = Assert.Single(subscriptions, s => s.Status == SubscriptionStatus.Active);
                var winner = await responses.Single(r => r.IsSuccessStatusCode).Content.ReadFromJsonAsync<TenantDto>(Ct);
                Assert.Equal(winner!.Plan!.Code, active.PlanCode);
                Assert.Single(subscriptions, s => s.Status == SubscriptionStatus.Ended);
            }
            finally
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }
            }
        }
        finally
        {
            factory.CommandInterceptor = null;
        }
    }

    private HttpClient AdminClient(string tenant) => factory.CreateClientFor([tenant], adminOf: [tenant]);

    private static Task<HttpResponseMessage> ChangeAsync(HttpClient client, string plan) =>
        client.PostAsJsonAsync(new Uri("/api/subscription", UriKind.Relative), new { planCode = plan }, Ct);

    private async Task<(ITrackedSession Tracked, HttpResponseMessage Response)> TrackChangeAsync(HttpClient client, string plan)
    {
        HttpResponseMessage? response = null;
        try
        {
            var tracked = await factory.Services.TrackActivity()
                .ExecuteAndWaitAsync(async Task (_) => { response = await ChangeAsync(client, plan); });
            return (tracked, response!);
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }

    private async Task<Tenant> CreateTenantAsync(bool withSubscription = true)
    {
        await using var db = factory.CreateOwnerContext();
        var tenant = new Tenant { Slug = $"change-{Guid.NewGuid():N}", Name = "Change plan test", CreatedAt = PlatformApiFactory.Now };
        if (withSubscription)
        {
            tenant.Subscriptions.Add(new Subscription { PlanCode = "free", StartedAt = PlatformApiFactory.Now.AddDays(-1) });
        }

        db.Tenants.Add(tenant);
        await db.SaveChangesAsync(Ct);
        return tenant;
    }

    private async Task AssertSingleActiveAsync(Guid tenant, string plan)
    {
        await using var db = factory.CreateOwnerContext();
        var subscription = Assert.Single(await db.Subscriptions.IgnoreQueryFilters().Where(s => s.TenantId == tenant).ToListAsync(Ct));
        Assert.Equal(plan, subscription.PlanCode);
        Assert.Equal(SubscriptionStatus.Active, subscription.Status);
        Assert.Null(subscription.EndedAt);
    }

    private sealed record TenantDto(string Slug, PlanDto? Plan, WebsiteDto? Website = null);

    private sealed record WebsiteDto(string Url, string AdminUrl);

    private sealed record PlanDto(string Code, string[] Modules);

    /// <summary>Synchronizes before the writes, without sleeps or depending on request scheduling.</summary>
    private sealed class ConcurrentUpdateBarrier : DbCommandInterceptor
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE subscriptions", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _arrived) == 2)
                {
                    _ready.TrySetResult();
                }

                await _ready.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }

            return result;
        }
    }
}
