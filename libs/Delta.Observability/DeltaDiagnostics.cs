using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Delta.Observability;

public static class DeltaDiagnostics
{
    public const string ActivitySourceName = "Delta";
    public const string MeterName = "Delta";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName);
    public static readonly Meter Meter = new(MeterName);
}
