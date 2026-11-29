using System.Diagnostics;
using OpenTelemetry;

namespace OneBiz.ServiceDefaults;

/// <summary>
/// Drops Npgsql spans that have no parent. They come from background polling (Wolverine durability agents,
/// health checks) and bury the request and message traces in the trace list. Database spans below a request or
/// a message handler have a parent and are kept. The span is marked not recorded, so exporters that follow
/// this processor skip it.
/// </summary>
public sealed class RootDatabaseSpanFilter : BaseProcessor<Activity>
{
    public const string NpgsqlSourceName = "Npgsql";

    public override void OnEnd(Activity data)
    {
        if (data.Source.Name == NpgsqlSourceName && data.Parent is null && data.ParentId is null)
        {
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }
    }
}
