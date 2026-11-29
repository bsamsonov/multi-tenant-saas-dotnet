using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace OneBiz.ServiceDefaults;

/// <summary>
/// Span attributes that name the tenant a unit of work belongs to. Values come only from trusted sources
/// (the resolved tenant context, the session tenant, a registry lookup), never from inbound headers such as baggage.
/// </summary>
public static class TenantTelemetry
{
    public const string TenantIdAttribute = "onebiz.tenant_id";
    public const string TenantSlugAttribute = "onebiz.tenant_slug";

    // A tenant is often known only after the first database calls of a unit of work (the slug lookup itself), so those
    // child spans end untagged. They are remembered per running parent and tagged when the parent gets its tenant.
    private const int MaxPendingPerParent = 256;
    private static readonly ConditionalWeakTable<Activity, List<Activity>> Pending = [];

    // Some libraries start a span with the parent given as a context instead of as the ambient activity (Wolverine does
    // for its send spans), so Activity.Parent is null although the parent runs in this process. Running tagged spans are
    // therefore also found by trace and span id. The tag processor removes a span when it ends.
    private const int MaxRunning = 4096;
    private static readonly ConcurrentDictionary<(ActivityTraceId, ActivitySpanId), Activity> Running = new();

    /// <summary>Tags the activity with the tenant. A null activity or a null/blank value is skipped.</summary>
    public static void Tag(Activity? activity, Guid? tenantId, string? slug)
    {
        if (activity is null)
        {
            return;
        }

        if (tenantId is { } id)
        {
            activity.SetTag(TenantIdAttribute, id.ToString("D"));
        }

        if (!string.IsNullOrWhiteSpace(slug))
        {
            activity.SetTag(TenantSlugAttribute, slug);
        }

        if (!activity.IsAllDataRequested)
        {
            return;
        }

        if (Running.Count >= MaxRunning)
        {
            Running.Clear();
        }

        Running[(activity.TraceId, activity.SpanId)] = activity;
        BackfillEndedChildren(activity);
    }

    /// <summary>The in-process parent of the activity: <see cref="Activity.Parent"/>, or a running tagged span with the parent span id.</summary>
    internal static Activity? ParentOf(Activity activity)
    {
        if (activity.Parent is { } parent)
        {
            return parent;
        }

        return activity.ParentSpanId != default && Running.TryGetValue((activity.TraceId, activity.ParentSpanId), out var found)
            ? found
            : null;
    }

    internal static void Ended(Activity activity) => Running.TryRemove((activity.TraceId, activity.SpanId), out _);

    internal static bool HasTenant(Activity activity) =>
        activity.GetTagItem(TenantIdAttribute) is not null || activity.GetTagItem(TenantSlugAttribute) is not null;

    /// <summary>Copies the tenant attributes of <paramref name="source"/> to <paramref name="target"/> where it has none.</summary>
    internal static void CopyTenant(Activity source, Activity target)
    {
        if (source.GetTagItem(TenantIdAttribute) is { } id)
        {
            target.SetTag(TenantIdAttribute, id);
        }

        if (source.GetTagItem(TenantSlugAttribute) is { } slug)
        {
            target.SetTag(TenantSlugAttribute, slug);
        }
    }

    /// <summary>Remembers a span that ended untagged while its parent still runs.</summary>
    internal static void RememberUntagged(Activity ended)
    {
        if (ParentOf(ended) is not { IsStopped: false } parent)
        {
            return;
        }

        var list = Pending.GetOrCreateValue(parent);
        lock (list)
        {
            if (list.Count < MaxPendingPerParent)
            {
                list.Add(ended);
            }
        }
    }

    private static void BackfillEndedChildren(Activity tagged)
    {
        if (!Pending.TryGetValue(tagged, out var children))
        {
            return;
        }

        Activity[] snapshot;
        lock (children)
        {
            snapshot = [.. children];
            children.Clear();
        }

        foreach (var child in snapshot)
        {
            if (!HasTenant(child))
            {
                CopyTenant(tagged, child);
                BackfillEndedChildren(child);
            }
        }
    }
}
