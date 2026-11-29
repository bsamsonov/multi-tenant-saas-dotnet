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

    public TenantTelemetryTests()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.ConfigureOpenTelemetry();
        // Registered after ConfigureOpenTelemetry, the way its OTLP exporter is: it must see what the processors did.
        builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing
            .AddSource(RootDatabaseSpanFilter.NpgsqlSourceName)
            .AddProcessor(new SimpleActivityExportProcessor(_exporter)));
        _host = builder.Build();
        _ = _host.Services.GetRequiredService<TracerProvider>();
    }

    public void Dispose() => _host.Dispose();

    [Fact]
    public void WolverineSpansAreExported()
    {
        using (Wolverine.StartActivity("commerce.order.placed")) { }

        Assert.Contains(_exporter.Exported, a => a.Source.Name == "Wolverine" && a.OperationName == "commerce.order.placed");
    }

    [Fact]
    public void ChildSpanWithoutTenantInheritsBothAttributesBeforeExport()
    {
        var tenantId = Guid.NewGuid();
        using (var parent = Wolverine.StartActivity("handler"))
        {
            TenantTelemetry.Tag(parent, tenantId, "bakery-a");
            using var child = Database.StartActivity("insert", ActivityKind.Client);
            Assert.Null(child?.GetTagItem(TenantTelemetry.TenantIdAttribute));
        }

        var exported = _exporter.Exported.Single(a => a.OperationName == "insert");
        Assert.Equal(tenantId.ToString("D"), exported.GetTagItem(TenantTelemetry.TenantIdAttribute));
        Assert.Equal("bakery-a", exported.GetTagItem(TenantTelemetry.TenantSlugAttribute));
    }

    [Fact]
    public void GrandchildInheritsFromNearestTaggedAncestor()
    {
        var outer = Guid.NewGuid();
        var inner = Guid.NewGuid();
        using (var a = Wolverine.StartActivity("outer"))
        {
            TenantTelemetry.Tag(a, outer, "outer-slug");
            using var b = Wolverine.StartActivity("middle");
            TenantTelemetry.Tag(b, inner, "inner-slug");
            using var c = Wolverine.StartActivity("leaf");
        }

        var leaf = _exporter.Exported.Single(x => x.OperationName == "leaf");
        Assert.Equal(inner.ToString("D"), leaf.GetTagItem(TenantTelemetry.TenantIdAttribute));
        Assert.Equal("inner-slug", leaf.GetTagItem(TenantTelemetry.TenantSlugAttribute));
    }

    [Fact]
    public void OwnTenantTagWinsOverTheAncestor()
    {
        var parentTenant = Guid.NewGuid();
        var ownTenant = Guid.NewGuid();
        using (var parent = Wolverine.StartActivity("parent"))
        {
            TenantTelemetry.Tag(parent, parentTenant, "bakery-a");
            using var child = Wolverine.StartActivity("child");
            TenantTelemetry.Tag(child, ownTenant, "bakery-b");
        }

        var exported = _exporter.Exported.Single(a => a.OperationName == "child");
        Assert.Equal(ownTenant.ToString("D"), exported.GetTagItem(TenantTelemetry.TenantIdAttribute));
        Assert.Equal("bakery-b", exported.GetTagItem(TenantTelemetry.TenantSlugAttribute));
    }

    [Fact]
    public void SpanThatEndsBeforeTheTenantIsKnownIsTaggedWhenItsParentGetsTheTenant()
    {
        var tenantId = Guid.NewGuid();
        using (var handler = Wolverine.StartActivity("handler"))
        {
            // The slug lookup runs before the tenant id exists, so its spans end untagged.
            using (var lookup = Database.StartActivity("lookup", ActivityKind.Client))
            {
                using var nested = Database.StartActivity("nested", ActivityKind.Client);
            }

            Assert.Null(_exporter.Exported.Single(a => a.OperationName == "lookup").GetTagItem(TenantTelemetry.TenantIdAttribute));

            TenantTelemetry.Tag(handler, tenantId, "bakery-a");
        }

        Assert.All(_exporter.Exported.Where(a => a.OperationName is "lookup" or "nested"), a =>
        {
            Assert.Equal(tenantId.ToString("D"), a.GetTagItem(TenantTelemetry.TenantIdAttribute));
            Assert.Equal("bakery-a", a.GetTagItem(TenantTelemetry.TenantSlugAttribute));
        });
    }

    [Fact]
    public void ChildStartedFromAParentContextInsteadOfTheAmbientSpanStillInheritsTheTenant()
    {
        var tenantId = Guid.NewGuid();
        using (var parent = Wolverine.StartActivity("receive"))
        {
            TenantTelemetry.Tag(parent, tenantId, "bakery-a");
            // Wolverine starts its send span this way: Activity.Parent stays null.
            using var send = Wolverine.StartActivity("send", ActivityKind.Producer, parent!.Context);
            Assert.Null(send?.Parent);
        }

        var exported = _exporter.Exported.Single(a => a.OperationName == "send");
        Assert.Equal(tenantId.ToString("D"), exported.GetTagItem(TenantTelemetry.TenantIdAttribute));
        Assert.Equal("bakery-a", exported.GetTagItem(TenantTelemetry.TenantSlugAttribute));
    }

    [Fact]
    public void SlugOnlyParentPassesTheSlugToItsChildren()
    {
        using (var parent = Wolverine.StartActivity("request"))
        {
            TenantTelemetry.Tag(parent, null, "bakery-a");
            using var child = Wolverine.StartActivity("upstream call");
        }

        var exported = _exporter.Exported.Single(a => a.OperationName == "upstream call");
        Assert.Null(exported.GetTagItem(TenantTelemetry.TenantIdAttribute));
        Assert.Equal("bakery-a", exported.GetTagItem(TenantTelemetry.TenantSlugAttribute));
    }

    [Fact]
    public void SpansWithoutAnyTaggedAncestorStayUntagged()
    {
        using (Wolverine.StartActivity("parent"))
        {
            using var child = Wolverine.StartActivity("child");
        }

        Assert.All(_exporter.Exported, a =>
        {
            Assert.Null(a.GetTagItem(TenantTelemetry.TenantIdAttribute));
            Assert.Null(a.GetTagItem(TenantTelemetry.TenantSlugAttribute));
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
        using (Database.StartActivity("poll", ActivityKind.Client)) { }
        using (var parent = Wolverine.StartActivity("handler"))
        {
            using var db = Database.StartActivity("insert", ActivityKind.Client);
        }

        Assert.DoesNotContain(_exporter.Exported, a => a.OperationName == "poll");
        Assert.Contains(_exporter.Exported, a => a.OperationName == "insert");
    }

    private sealed class CapturingExporter : BaseExporter<Activity>
    {
        private readonly List<Activity> _exported = [];

        public IReadOnlyList<Activity> Exported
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
                    _exported.Add(activity);
                }
            }

            return ExportResult.Success;
        }
    }
}
