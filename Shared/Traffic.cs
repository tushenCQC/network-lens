using System;

namespace LensData;

public enum TrafficRole : byte { App, Relay, System, Unknown }

public sealed record Flow(uint Pid, long Birth, string Image, TrafficRole Role, long Up, long Down);
public sealed record TrafficSlice(DateTime At, Flow[] Flows, bool Complete, string Note = "")
{
    public long Reordered { get; init; }
}

public sealed record ProcessUsage(uint Pid, long Birth, long Up, long Down);
public sealed record SoftwareUsage(string Image, TrafficRole Role, long Up, long Down,
    long UpPeak, DateTime UpAt, long DownPeak, DateTime DownAt, ProcessUsage[] Processes);
public sealed record TrafficReport(DateTime Start, DateTime From, DateTime Until, int Seconds,
    int Missing, long AppUp, long AppDown, SoftwareUsage[] Software, string Note, bool Simulation = false);
