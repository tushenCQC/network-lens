#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace LensData;

// Each slot shares its number with one rotating NET journal. Both the slot and the
// exact millisecond of the recorded start must match before the UI can attach it.
public static class TrafficStore
{
    public const int Limit = 192 * 1024;
    private const int Version = 1;
    private sealed record Envelope(int Version, TrafficReport Report);

    private static bool Plain(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("异常记录路径不可用");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string PathFor(string root, int slot, bool create)
    {
        if (slot is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(slot));
        if (!Plain(root)) throw new DirectoryNotFoundException();
        var folder = Path.Combine(root, "traffic-v1");
        if (!Plain(folder) && create)
        {
            Directory.CreateDirectory(folder);
            if (!Plain(folder)) throw new DirectoryNotFoundException();
        }
        return Path.Combine(folder, $"NET-{slot:00}.json");
    }

    private static bool Valid(TrafficReport? r)
    {
        if (r == null || r.Start.Kind != DateTimeKind.Utc || r.From.Kind != DateTimeKind.Utc ||
            r.Until.Kind != DateTimeKind.Utc || r.From > r.Until || r.Seconds < 0 || r.Missing < 0 ||
            r.AppUp < 0 || r.AppDown < 0 || r.Software == null || r.Software.Length > 32 ||
            r.Note == null || r.Note.Length > 512 || r.Note.Any(char.IsControl)) return false;
        long upLeft = r.AppUp, downLeft = r.AppDown;
        foreach (var s in r.Software)
        {
            if (s == null || string.IsNullOrWhiteSpace(s.Image) || s.Image.Length > 260 ||
                s.Image.IndexOfAny(['/', '\\', ':']) >= 0 || s.Image.Any(char.IsControl) ||
                !Enum.IsDefined(s.Role) || s.Up < 0 || s.Down < 0 || s.UpPeak < 0 || s.UpPeak > s.Up ||
                s.DownPeak < 0 || s.DownPeak > s.Down || s.Processes == null || s.Processes.Length > 12 ||
                s.Processes.Any(p => p == null || p.Birth < 0 || p.Birth > 2650467743999999999L ||
                    p.Up < 0 || p.Down < 0 || p.Up > s.Up || p.Down > s.Down)) return false;
            if (s.Role != TrafficRole.App) continue;
            if (s.Up > upLeft || s.Down > downLeft) return false;
            upLeft -= s.Up;
            downLeft -= s.Down;
        }
        return true;
    }

    public static void Write(string root, int slot, TrafficReport report)
    {
        if (!Valid(report)) throw new InvalidDataException("流量记录无效");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(Version, report));
        if (bytes.Length > Limit) throw new InvalidDataException("流量记录超限");
        var path = PathFor(root, slot, true);
        var stage = path + ".new";
        Plain(stage);
        Plain(path);
        using (var output = new FileStream(stage, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            output.Write(bytes);
            output.Flush(true);
        }
        File.Move(stage, path, true);
    }

    public static TrafficReport? Read(string root, int slot, DateTime start, bool simulation = false)
    {
        var path = PathFor(root, slot, false);
        if (!Plain(path)) return null;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length is < 2 or > Limit) throw new InvalidDataException("流量记录大小异常");
        var entry = JsonSerializer.Deserialize<Envelope>(input);
        if (entry == null || entry.Version != Version || !Valid(entry.Report))
            throw new InvalidDataException("流量记录不兼容");
        var r = entry.Report;
        if (r.Simulation != simulation || start.Kind != DateTimeKind.Utc ||
            r.Start.Ticks / TimeSpan.TicksPerMillisecond != start.Ticks / TimeSpan.TicksPerMillisecond) return null;
        return r;
    }
}
