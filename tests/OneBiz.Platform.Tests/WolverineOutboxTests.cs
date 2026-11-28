using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OneBiz.Contracts;
using OneBiz.Platform.Data;
using Wolverine.EntityFrameworkCore;
using Wolverine.Tracking;

namespace OneBiz.Platform.Tests;

public sealed class WolverineOutboxTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RollbackDiscardsTheStoredEnvelopeWithoutSending()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IDbContextOutbox<PlatformDbContext>>();
        var db = outbox.DbContext;
        var tracked = await factory.Services.TrackActivity()
            .ExecuteAndWaitAsync(_ => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(Ct);
                await outbox.PublishAsync(new SubscriptionChanged(Guid.CreateVersion7(), Guid.CreateVersion7(),
                    PlatformApiFactory.Now, new SubscriptionChangedPayload("bakery-a", "growth", "free", Guid.CreateVersion7())));
                await db.SaveChangesAsync(Ct);
                Assert.Equal(1, await CountOutgoingAsync(db));
                await transaction.RollbackAsync(Ct);
            }));

        await using var owner = factory.CreateOwnerContext();
        Assert.Equal(0, await CountOutgoingAsync(owner));
        Assert.Empty(tracked.Sent.MessagesOf<SubscriptionChanged>());
    }

    [Fact]
    public async Task ApplicationRoleCanUseTheOutboxButCannotCreateTables()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        await CountOutgoingAsync(db);
        await db.Database.ExecuteSqlRawAsync("UPDATE wolverine.wolverine_outgoing_envelopes SET attempts = 0 WHERE false", Ct);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM wolverine.wolverine_outgoing_envelopes WHERE false", Ct);

        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(
            "CREATE TABLE wolverine.app_role_probe (id integer)", Ct));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    private static Task<int> CountOutgoingAsync(PlatformDbContext db) => db.Database.SqlQuery<int>($"""
        SELECT count(*)::integer AS "Value" FROM wolverine.wolverine_outgoing_envelopes
        WHERE message_type = {EventTypes.SubscriptionChanged}
        """).SingleAsync(Ct);
}
