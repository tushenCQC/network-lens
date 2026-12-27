using System;

namespace LensData;

// UTC. Timings are milliseconds. Zero = no measurement, never draw it as a success.
// Positive = observed. Negative = classified failure.
public static class Code
{
    public const int Timeout = -1, NoReply = -2, Failed = -3, WrongExit = -4,
        Certificate = -5, Unsupported = -6, HttpError = -7;
}

public enum Condition : byte
{
    Unknown, Good, Partial, Down, Recovering, Waiting, Paused, Stopped, Sleep, Shutdown
}

public sealed record Sample
{
    public DateTime At { get; init; }
    public int Interval { get; init; } = 30;
    public Condition State { get; init; }
    public int Gateway { get; init; }
    public int Domestic { get; init; }
    public int Ping { get; init; }
    public int Quic { get; init; }
    public int Proxy { get; init; }
    public int Backup { get; init; }
    public int FirstByte { get; init; }
    public int BackupFirstByte { get; init; }
    // Listener: >0 identified, 0 absent, -1 unknown, -2 unexpected owner.
    public int Listener { get; init; } = -1;
    public bool Link { get; init; }
    public int Ports { get; init; } = -1;
    public bool UdpAlarm { get; init; }
    public long Up { get; init; } = -1; // bytes per second, -1 unavailable
    public long Down { get; init; } = -1;
    public bool Follows(Sample prior) => At > prior.At && (At - prior.At).TotalSeconds <= prior.Interval + 3;
    public bool LinkMissing => !Link && Listener >= 0 && Domestic == 0 && Quic == 0 && Proxy == 0;
    public int Business => Proxy > 0 || Backup <= 0 ? Proxy : Backup;
    public bool Observed => State is Condition.Good or Condition.Partial or Condition.Down or Condition.Recovering;
}
