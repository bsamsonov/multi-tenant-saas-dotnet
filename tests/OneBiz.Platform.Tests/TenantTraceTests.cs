using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using OneBiz.Contracts;
using OneBiz.Platform.Commerce;
using OneBiz.Platform.Data;
using OneBiz.Platform.Notifications;
using OneBiz.Platform.Websites;
using OneBiz.ServiceDefaults;
using OpenTelemetry;
using OpenTelemetry.Trace;
using RabbitMQ.Client;
using Wolverine;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;

namespace OneBiz.Platform.Tests;

/// <summary>The platform tags its spans with the tenant from trusted sources and joins the trace that Medusa started.</summary>
public sealed class TenantTraceTests(PlatformApiFactory factory) : IClassFixture<PlatformApiFactory>
{
    private const string TraceId = "0af7651916cd43dd8448eb211c80319c";
    private const string ParentSpanId = "b7ad6b7169203331";
    private const string Traceparent = $"00-{TraceId}-{ParentSpanId}-01";

    private static readonly ActivitySource TestSource = new("OneBiz.Platform.Tests");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RequestSpanCarriesTheTenantResolvedFromTheTokenNotFromBaggage()
    {
        var tenantId = await TenantIdAsync("bakery-b");
        // Other tests of the shared process call /api/me too, so the span is picked by the trace id of the request.
        var probe = Guid.NewGuid().ToString("N");
        using var spans = new SpanCollector("Microsoft.AspNetCore");
        var client = factory.CreateClientFor(["bakery-a", "bakery-b"]);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/me", UriKind.Relative));
        request.Headers.Add("traceparent", $"00-{probe}-b7ad6b7169203331-01");
        request.Headers.Add("X-Tenant-Id", "bakery-b");
        request.Headers.Add("baggage", $"{TenantTelemetry.TenantSlugAttribute}=bakery-a,{TenantTelemetry.TenantIdAttribute}={Guid.NewGuid()}");

        var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The client gets the response before the host stops the request span, so the span may still be open here.
        await spans.WaitForAsync(s => s.TraceId.ToHexString() == probe, Ct);
        var span = Assert.Single(spans.Stopped, s => s.TraceId.ToHexString() == probe);
        Assert.Equal(tenantId.ToString("D"), span.GetTagItem(TenantTelemetry.TenantIdAttribute));
        Assert.Equal("bakery-b", span.GetTagItem(TenantTelemetry.TenantSlugAttribute));
    }

    [Fact]
    public async Task ConsumedCommerceEventsTagTheSpanWithTheTenantFoundByTheSlug()
    {
        var tenantId = await TenantIdAsync("bakery-a");
        var occurredAt = new DateTimeOffset(2026, 11, 28, 15, 0, 0, TimeSpan.Zero);
        var orderId = $"order_{Guid.NewGuid():N}";
        var customerId = $"cus_{Guid.NewGuid():N}";
        using var spans = new SpanCollector(TestSource.Name);

        await InSpanAsync("order", p => p.HandleAsync(new CommerceOrderPlaced(Guid.CreateVersion7(), "bakery-a", occurredAt,
            new CommerceOrderPlacedPayload(orderId, 1, "a@example.test", "eur", 5m, customerId)), Ct));
        await InSpanAsync("customer", p => p.HandleAsync(new CommerceCustomerCreated(Guid.CreateVersion7(), "bakery-a", occurredAt,
            new CommerceCustomerCreatedPayload(customerId, "a@example.test", false)), Ct));
        await InSpanAsync("capture", p => p.HandleAsync(new CommercePaymentCaptured(Guid.CreateVersion7(), "bakery-a", occurredAt,
            new CommercePaymentCapturedPayload($"pay_{Guid.NewGuid():N}", orderId, 5m, "eur", occurredAt)), Ct));

        foreach (var name in new[] { "order", "customer", "capture" })
        {
            var span = spans.Stopped.Single(s => s.OperationName == name);
            Assert.Equal(tenantId.ToString("D"), span.GetTagItem(TenantTelemetry.TenantIdAttribute));
            Assert.Equal("bakery-a", span.GetTagItem(TenantTelemetry.TenantSlugAttribute));
        }
    }

    [Fact]
    public async Task CommerceEventForAnUnknownTenantLeavesTheSpanUntagged()
    {
        using var spans = new SpanCollector(TestSource.Name);

        await Assert.ThrowsAsync<UnknownTenantException>(() => InSpanAsync("unknown", p => p.HandleAsync(
            new CommerceCustomerCreated(Guid.CreateVersion7(), "no-such-bakery", DateTimeOffset.UtcNow,
                new CommerceCustomerCreatedPayload($"cus_{Guid.NewGuid():N}", "x@example.test", false)), Ct)));

        var span = Assert.Single(spans.Stopped, s => s.OperationName == "unknown");
        Assert.Null(span.GetTagItem(TenantTelemetry.TenantIdAttribute));
        Assert.Null(span.GetTagItem(TenantTelemetry.TenantSlugAttribute));
    }

    [Fact]
    public async Task OrderNotificationHandlerTagsItsSpanWithTheTenant()
    {
        var tenantId = await TenantIdAsync("bakery-a");
        using var spans = new SpanCollector(TestSource.Name);
        await using var scope = factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IOrderPlacedNotificationService>();

        using (TestSource.StartActivity("notify"))
        {
            await service.HandleAsync(new OrderPlacedNotification(tenantId, "bakery-a", $"order_{Guid.NewGuid():N}"), Ct);
        }

        var span = Assert.Single(spans.Stopped, s => s.OperationName == "notify");
        Assert.Equal(tenantId.ToString("D"), span.GetTagItem(TenantTelemetry.TenantIdAttribute));
        Assert.Equal("bakery-a", span.GetTagItem(TenantTelemetry.TenantSlugAttribute));
    }

    [Fact]
    public async Task OrderNotificationHandlerTagsTheRegistrySlugNotTheOneInTheMessage()
    {
        var tenantId = await TenantIdAsync("bakery-a");
        using var spans = new SpanCollector(TestSource.Name);
        await using var scope = factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IOrderPlacedNotificationService>();

        using (TestSource.StartActivity("stale"))
        {
            await service.HandleAsync(new OrderPlacedNotification(tenantId, "stale-slug", $"order_{Guid.NewGuid():N}"), Ct);
        }

        var span = Assert.Single(spans.Stopped, s => s.OperationName == "stale");
        Assert.Equal(tenantId.ToString("D"), span.GetTagItem(TenantTelemetry.TenantIdAttribute));
        Assert.Equal("bakery-a", span.GetTagItem(TenantTelemetry.TenantSlugAttribute));
    }

    [Fact]
    public async Task OrderNotificationForAnUnknownTenantLeavesTheSpanUntagged()
    {
        using var spans = new SpanCollector(TestSource.Name);
        await using var scope = factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IOrderPlacedNotificationService>();

        using (TestSource.StartActivity("unknown notify"))
        {
            await service.HandleAsync(new OrderPlacedNotification(Guid.NewGuid(), "bakery-a", $"order_{Guid.NewGuid():N}"), Ct);
        }

        var span = Assert.Single(spans.Stopped, s => s.OperationName == "unknown notify");
        Assert.Null(span.GetTagItem(TenantTelemetry.TenantIdAttribute));
        Assert.Null(span.GetTagItem(TenantTelemetry.TenantSlugAttribute));
    }

    [Fact]
    public async Task ReconcilingATenantTagsTheHandlerAndItsDatabaseSpansWithTheRegistrySlug()
    {
        var tenantId = await TenantIdAsync("bakery-a");
        using var export = new ExportedTrace();

        var traceId = await InReconcileSpanAsync("reconcile", tenantId);

        var spans = export.Spans(traceId);
        Assert.True(spans.Count > 1, "The reconciliation is expected to produce database child spans.");
        Assert.All(spans, s =>
        {
            Assert.Equal(tenantId.ToString("D"), s.TenantId);
            Assert.Equal("bakery-a", s.TenantSlug);
        });
    }

    [Fact]
    public async Task ReconcilingAnUnknownTenantLeavesEveryUnitOfWorkSpanUntagged()
    {
        using var export = new ExportedTrace();

        var traceId = await InReconcileSpanAsync("reconcile unknown", Guid.NewGuid());

        var spans = export.Spans(traceId);
        Assert.True(spans.Count > 1, "The lookup of an unknown tenant is expected to produce database child spans.");
        Assert.All(spans, s =>
        {
            Assert.Null(s.TenantId);
            Assert.Null(s.TenantSlug);
        });
    }

    [Fact]
    public void WolverineJoinsTheTraceFromTheParentIdHeaderOfAnIncomingAmqpMessage()
    {
        var envelope = MapIncoming(new Dictionary<string, object?>
        {
            ["traceparent"] = Encoding.UTF8.GetBytes(Traceparent),
            ["parent-id"] = Encoding.UTF8.GetBytes(Traceparent),
        });
        using var spans = new SpanCollector(Extensions.WolverineActivitySourceName);

        using var span = WolverineTracing.StartExecuting(envelope);

        Assert.NotNull(span);
        Assert.Equal(EventTypes.CommerceOrderPlaced, span.OperationName);
        Assert.Equal(TraceId, span.TraceId.ToHexString());
        Assert.Equal(ParentSpanId, span.ParentSpanId.ToHexString());
    }

    [Fact]
    public void WolverineIgnoresTraceparentWithoutParentIdSoMedusaMustSendBoth()
    {
        var envelope = MapIncoming(new Dictionary<string, object?> { ["traceparent"] = Encoding.UTF8.GetBytes(Traceparent) });
        using var spans = new SpanCollector(Extensions.WolverineActivitySourceName);

        using var span = WolverineTracing.StartExecuting(envelope);

        Assert.NotNull(span);
        Assert.NotEqual(TraceId, span.TraceId.ToHexString());
    }

    private Envelope MapIncoming(Dictionary<string, object?> headers)
    {
        _ = factory.Server;
        var runtime = factory.Services.GetRequiredService<IWolverineRuntime>();
        var endpoint = runtime.Endpoints.EndpointFor(new Uri($"rabbitmq://queue/{EventTypes.PlatformCommerceQueue}"));
        Assert.NotNull(endpoint);
        var envelope = new Envelope { Data = Encoding.UTF8.GetBytes("{}") };
        new RabbitMqEnvelopeMapper(endpoint, runtime).MapIncomingToEnvelope(envelope, new BasicProperties
        {
            Type = EventTypes.CommerceOrderPlaced,
            ContentType = "application/json",
            Headers = headers,
        });
        return envelope;
    }

    private async Task InSpanAsync(string name, Func<ICommerceProjection, Task> handle)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var projection = scope.ServiceProvider.GetRequiredService<ICommerceProjection>();
        using var span = TestSource.StartActivity(name);
        await handle(projection);
    }

    private async Task<ActivityTraceId> InReconcileSpanAsync(string name, Guid tenantId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<ISiteReconciler>();
        using var span = TestSource.StartActivity(name);
        Assert.NotNull(span);
        await reconciler.ReconcileAsync(tenantId, Ct);
        return span.TraceId;
    }

    private async Task<Guid> TenantIdAsync(string slug)
    {
        await using var owner = factory.CreateOwnerContext();
        return await owner.Tenants.Where(t => t.Slug == slug).Select(t => t.Id).SingleAsync(Ct);
    }

    private sealed class SpanCollector : IDisposable
    {
        private readonly ConcurrentQueue<Activity> _stopped = new();
        private readonly ActivityListener _listener;

        public SpanCollector(string sourceName)
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _stopped.Enqueue,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public IReadOnlyCollection<Activity> Stopped => _stopped;

        /// <summary>Returns when a matching span has stopped, or after five seconds; the caller asserts the outcome.</summary>
        public async Task WaitForAsync(Func<Activity, bool> match, CancellationToken cancellationToken)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (!_stopped.Any(match) && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(10, cancellationToken);
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    /// <summary>The tracing pipeline of the services (tag processor, then an exporter that copies the tags) over the test span source and Npgsql. Spans are queued until <see cref="Spans"/> flushes, as in a batching exporter.</summary>
    private sealed class ExportedTrace : IDisposable
    {
        private readonly SnapshotExporter _exporter = new();
        private readonly TracerProvider _provider;

        public ExportedTrace() => _provider = Sdk.CreateTracerProviderBuilder()
            .AddSource(TestSource.Name)
            .AddSource(RootDatabaseSpanFilter.NpgsqlSourceName)
            .AddProcessor(new TenantTagProcessor())
            .AddProcessor(new BatchActivityExportProcessor(
                _exporter, maxQueueSize: 65_536, scheduledDelayMilliseconds: 3_600_000, maxExportBatchSize: 65_536))
            .Build();

        public IReadOnlyList<(string? TenantId, string? TenantSlug)> Spans(ActivityTraceId traceId)
        {
            _provider.ForceFlush();
            return _exporter.Spans(traceId);
        }

        public void Dispose() => _provider.Dispose();
    }

    private sealed class SnapshotExporter : BaseExporter<Activity>
    {
        private readonly ConcurrentQueue<(ActivityTraceId Trace, string? Id, string? Slug)> _spans = new();

        public IReadOnlyList<(string? TenantId, string? TenantSlug)> Spans(ActivityTraceId traceId) =>
            [.. _spans.Where(s => s.Trace == traceId).Select(s => (s.Id, s.Slug))];

        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var a in batch)
            {
                _spans.Enqueue((a.TraceId,
                    a.GetTagItem(TenantTelemetry.TenantIdAttribute) as string,
                    a.GetTagItem(TenantTelemetry.TenantSlugAttribute) as string));
            }

            return ExportResult.Success;
        }
    }
}
