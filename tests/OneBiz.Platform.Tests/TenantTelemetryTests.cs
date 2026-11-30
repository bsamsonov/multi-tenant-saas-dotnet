using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OneBiz.ServiceDefaults;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace OneBiz.Platform.Tests;

/// <summary>Tenant span attributes and the ServiceDefaults tracing pipeline that exports them.</summary>
public sealed class TenantTelemetryTests : IDisposable
{
    private static readonly ActivitySource Wolverine = new(Extensions.WolverineActivitySourceName);
    private static readonly ActivitySource Database = new(RootDatabaseSpanFilter.NpgsqlSourceName);

    private readonly CapturingExporter _exporter = new();
    private readonly IHost _host;
    private readonly List<IHost> _extraHosts = [];

    public TenantTelemetryTests()
    {
        _host = BuildHost(_exporter, simple: true);
    }

    private static IHost BuildHost(CapturingExporter exporter, bool simple)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.ConfigureOpenTelemetry();
        // Registered after ConfigureOpenTelemetry, the way its OTLP exporter is: it must see what the processors did.
        builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing
            .AddSource(RootDatabaseSpanFilter.NpgsqlSourceName)
            .AddProcessor(simple
                ? new SimpleActivityExportProcessor(exporter)
                // Spans stay queued until the test flushes, like a real exporter that batches for a while.
                : new BatchActivityExportProcessor(
                    exporter, maxQueueSize: 65_536, scheduledDelayMilliseconds: 3_600_000, maxExportBatchSize: 65_536)));
        var host = builder.Build();
        _ = host.Services.GetRequiredService<TracerProvider>();
        return host;
    }

    public void Dispose()
    {
        _host.Dispose();
        foreach (var host in _extraHosts)
        {
            host.Dispose();
        }
    }

    // Activity listeners are process-wide and other tests of the process run in parallel, so every assertion looks at
    // the spans of the trace the test started and nothing else.
    private static Activity StartRoot(string name) => Wolverine.StartActivity(name)!;

    private IReadOnlyList<ExportedSpan> InTrace(Activity root) => InTrace(_exporter, root.TraceId);

    private static IReadOnlyList<ExportedSpan> InTrace(CapturingExporter exporter, ActivityTraceId traceId) =>
        [.. exporter.Exported.Where(a => a.TraceId == traceId)];

    [Fact]
    public void WolverineSpansAreExported()
    {
        using var root = StartRoot("commerce.order.placed");
        root.Stop();

        Assert.Contains(InTrace(root), a => a.SourceName == "Wolverine" && a.OperationName == "commerce.order.placed");
    }

    [Fact]
    public void ChildSpanWithoutTenantInheritsBothAttributesBeforeExport()
    {
        var tenantId = Guid.NewGuid();
        Activity root;
        using (root = StartRoot("handler"))
        {
            TenantTelemetry.Tag(root, tenantId, "bakery-a");
            using var child = Database.StartActivity("insert", ActivityKind.Client);
            Assert.Null(child?.GetTagItem(TenantTelemetry.TenantIdAttribute));
        }

        // The exporter copied the tags when it was called, so this proves the tag processor ran before it.
        var exported = InTrace(root).Single(a => a.OperationName == "insert");
        Assert.Equal(tenantId.ToString("D"), exported.TenantId);
        Assert.Equal("bakery-a", exported.TenantSlug);
    }

    [Fact]
    public void GrandchildInheritsFromNearestTaggedAncestor()
    {
        var outer = Guid.NewGuid();
        var inner = Guid.NewGuid();
        Activity a;
        using (a = StartRoot("outer"))
        {
            TenantTelemetry.Tag(a, outer, "outer-slug");
            using var b = Wolverine.StartActivity("middle");
            TenantTelemetry.Tag(b, inner, "inner-slug");
            using var c = Wolverine.StartActivity("leaf");
        }

        var leaf = InTrace(a).Single(x => x.OperationName == "leaf");
        Assert.Equal(inner.ToString("D"), leaf.TenantId);
        Assert.Equal("inner-slug", leaf.TenantSlug);
    }

    [Fact]
    public void OwnTenantTagWinsOverTheAncestor()
    {
        var parentTenant = Guid.NewGuid();
        var ownTenant = Guid.NewGuid();
        Activity parent;
        using (parent = StartRoot("parent"))
        {
            TenantTelemetry.Tag(parent, parentTenant, "bakery-a");
            using var child = Wolverine.StartActivity("child");
            TenantTelemetry.Tag(child, ownTenant, "bakery-b");
        }

        var exported = InTrace(parent).Single(a => a.OperationName == "child");
        Assert.Equal(ownTenant.ToString("D"), exported.TenantId);
        Assert.Equal("bakery-b", exported.TenantSlug);
    }

    [Fact]
    public void BackfillReachesSpansThatAreStillQueuedForExportAndNotThoseAlreadyExported()
    {
        var exporter = new CapturingExporter();
        var host = BuildHost(exporter, simple: false);
        _extraHosts.Add(host);
        var provider = host.Services.GetRequiredService<TracerProvider>();
        var tenantId = Guid.NewGuid();

        Activity handler;
        using (handler = StartRoot("handler"))
        {
            using (Database.StartActivity("flushed before the tenant is known", ActivityKind.Client)) { }
            Assert.True(provider.ForceFlush(10_000));

            using (Database.StartActivity("queued when the tenant becomes known", ActivityKind.Client))
            {
                using (Database.StartActivity("nested in the queued span", ActivityKind.Client)) { }
            }

            TenantTelemetry.Tag(handler, tenantId, "bakery-a");
        }

        Assert.True(provider.ForceFlush(10_000));
        var spans = InTrace(exporter, handler.TraceId);
        var flushed = spans.Single(a => a.OperationName == "flushed before the tenant is known");
        var queued = spans.Single(a => a.OperationName == "queued when the tenant becomes known");
        var root = spans.Single(a => a.OperationName == "handler");

        // Documented limit of TenantTelemetry.Tag: a span that left the process before the tenant was known stays untagged.
        Assert.Null(flushed.TenantId);
        Assert.Null(flushed.TenantSlug);
        Assert.Equal(tenantId.ToString("D"), queued.TenantId);
        Assert.Equal("bakery-a", queued.TenantSlug);
        var nested = spans.Single(a => a.OperationName == "nested in the queued span");
        Assert.Equal(tenantId.ToString("D"), nested.TenantId);
        Assert.Equal("bakery-a", nested.TenantSlug);
        Assert.Equal(tenantId.ToString("D"), root.TenantId);
    }

    [Fact]
    public void TaggingAStoppedSpanStillReachesItsQueuedChildren()
    {
        var exporter = new CapturingExporter();
        var host = BuildHost(exporter, simple: false);
        _extraHosts.Add(host);
        var provider = host.Services.GetRequiredService<TracerProvider>();
        var tenantId = Guid.NewGuid();

        Activity handler;
        using (handler = StartRoot("handler"))
        {
            using (Database.StartActivity("queued", ActivityKind.Client)) { }
        }

        TenantTelemetry.Tag(handler, tenantId, "bakery-a");
        Assert.True(provider.ForceFlush(10_000));

        var queued = InTrace(exporter, handler.TraceId).Single(a => a.OperationName == "queued");
        Assert.Equal(tenantId.ToString("D"), queued.TenantId);
        Assert.Equal("bakery-a", queued.TenantSlug);
    }

    [Fact]
    public void ChildStartedFromAParentContextInsteadOfTheAmbientSpanStillInheritsTheTenant()
    {
        var tenantId = Guid.NewGuid();
        Activity parent;
        using (parent = StartRoot("receive"))
        {
            TenantTelemetry.Tag(parent, tenantId, "bakery-a");
            // Wolverine starts its send span this way: Activity.Parent stays null.
            using var send = Wolverine.StartActivity("send", ActivityKind.Producer, parent.Context);
            Assert.Null(send?.Parent);
        }

        var exported = InTrace(parent).Single(a => a.OperationName == "send");
        Assert.Equal(tenantId.ToString("D"), exported.TenantId);
        Assert.Equal("bakery-a", exported.TenantSlug);
    }

    [Fact]
    public void SlugOnlyParentPassesTheSlugToItsChildren()
    {
        Activity parent;
        using (parent = StartRoot("request"))
        {
            TenantTelemetry.Tag(parent, null, "bakery-a");
            using var child = Wolverine.StartActivity("upstream call");
        }

        var exported = InTrace(parent).Single(a => a.OperationName == "upstream call");
        Assert.Null(exported.TenantId);
        Assert.Equal("bakery-a", exported.TenantSlug);
    }

    [Fact]
    public void SpansWithoutAnyTaggedAncestorStayUntagged()
    {
        Activity parent;
        using (parent = StartRoot("parent"))
        {
            using var child = Wolverine.StartActivity("child");
        }

        var spans = InTrace(parent);
        Assert.Equal(2, spans.Count);
        Assert.All(spans, a =>
        {
            Assert.Null(a.TenantId);
            Assert.Null(a.TenantSlug);
        });
    }

    [Fact]
    public void TagWritesTheGuidInDFormatAndSkipsMissingValues()
    {
        var tenantId = Guid.NewGuid();
        using var activity = new Activity("probe").Start();

        TenantTelemetry.Tag(null, tenantId, "ignored");
        TenantTelemetry.Tag(activity, null, " ");

        Assert.Null(activity.GetTagItem(TenantTelemetry.TenantIdAttribute));
        Assert.Null(activity.GetTagItem(TenantTelemetry.TenantSlugAttribute));

        TenantTelemetry.Tag(activity, tenantId, "bakery-a");

        Assert.Equal(tenantId.ToString("D"), activity.GetTagItem("onebiz.tenant_id"));
        Assert.Equal("bakery-a", activity.GetTagItem("onebiz.tenant_slug"));
    }

    [Fact]
    public void RootDatabaseSpansAreDroppedButSpansUnderAParentAreKept()
    {
        ActivityTraceId pollTrace;
        using (var poll = Database.StartActivity("poll", ActivityKind.Client))
        {
            pollTrace = poll!.TraceId;
        }

        Activity parent;
        using (parent = StartRoot("handler"))
        {
            using var db = Database.StartActivity("insert", ActivityKind.Client);
        }

        Assert.DoesNotContain(InTrace(_exporter, pollTrace), a => a.OperationName == "poll");
        Assert.Contains(InTrace(parent), a => a.OperationName == "insert");
    }

    [Fact]
    public void AFullRegistryEvictsStoppedSpansAndKeepsLiveOnes()
    {
        // More stopped spans than the registry holds must neither grow it without bound nor evict the live span.
        var tenantId = Guid.NewGuid();
        Activity live;
        using (live = StartRoot("live"))
        {
            TenantTelemetry.Tag(live, tenantId, "bakery-a");
            for (var i = 0; i < 5000; i++)
            {
                var stopped = new Activity("stopped").Start();
                TenantTelemetry.Tag(stopped, null, "bakery-a");
                // Source-less: the tag processor never sees it end, so the entry stays until the registry evicts it.
                stopped.Stop();
            }

            // Found through the registry only (no ambient parent), so it works only if the live span is still in it.
            using (Wolverine.StartActivity("send", ActivityKind.Producer, live.Context)) { }

            // A span tagged after the overflow gets a place, which proves that stopped entries were evicted.
            using var late = Wolverine.StartActivity("late");
            TenantTelemetry.Tag(late, tenantId, "bakery-b");
            using (Wolverine.StartActivity("late send", ActivityKind.Producer, late!.Context)) { }
        }

        Assert.Equal("bakery-a", InTrace(live).Single(a => a.OperationName == "send").TenantSlug);
        Assert.Equal("bakery-b", InTrace(live).Single(a => a.OperationName == "late send").TenantSlug);
    }

    private sealed record ExportedSpan(
        string OperationName, string SourceName, ActivityTraceId TraceId, string? TenantId, string? TenantSlug);

    // Copies what an exporter would serialize while it is called: later changes to the Activity do not show here.
    private sealed class CapturingExporter : BaseExporter<Activity>
    {
        private readonly List<ExportedSpan> _exported = [];

        public IReadOnlyList<ExportedSpan> Exported
        {
            get
            {
                lock (_exported)
                {
                    return [.. _exported];
                }
            }
        }

        public override ExportResult Export(in Batch<Activity> batch)
        {
            lock (_exported)
            {
                foreach (var activity in batch)
                {
                    _exported.Add(new ExportedSpan(
                        activity.OperationName,
                        activity.Source.Name,
                        activity.TraceId,
                        activity.GetTagItem(TenantTelemetry.TenantIdAttribute) as string,
                        activity.GetTagItem(TenantTelemetry.TenantSlugAttribute) as string));
                }
            }

            return ExportResult.Success;
        }
    }
}
