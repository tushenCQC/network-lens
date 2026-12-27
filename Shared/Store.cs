using System;
using System.Collections.Generic;
using System.IO;
using static System.Buffers.Binary.BinaryPrimitives;

namespace LensData;

// Fixed-size records use UTC and carry no addresses, process names or target settings.
// A torn tail is ignored by readers, then overwritten on the next append.
public static class HistoryStore
{
    internal const int Days = 32, Limit = 20_000, HeaderSize = 24, RecordSize = 72;
    private const int Magic = 0x32484C4E; // NLH2
    private static int Day(DateTime utc) => (int)(utc.Ticks / TimeSpan.TicksPerDay);
    private static string Slot(string directory, int day) => Path.Combine(directory, $"slot-{day % Days:00}.nlh");

    private static bool Exists(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("历史目录或文件为重解析点");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    // Lightweight per-record checksum for interrupted writes; no secrets in the format.
    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint hash = 2166136261;
        foreach (byte value in data) hash = unchecked((hash ^ value) * 16777619);
        return hash;
    }

    private static (int Day, long First) Header(FileStream stream)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        if (stream.Length < HeaderSize || stream.Length > HeaderSize + Limit * RecordSize)
            throw new InvalidDataException("监控历史文件长度无效");
        stream.ReadExactly(header);
        int date = ReadInt32LittleEndian(header[4..]);
        long first = ReadInt64LittleEndian(header[8..]);
        if (ReadInt32LittleEndian(header) != Magic || ReadInt32LittleEndian(header[16..]) != RecordSize ||
            date < 0 || date > Day(DateTime.MaxValue) || first < 0 || first > DateTime.MaxValue.Ticks ||
            ReadUInt32LittleEndian(header[20..]) != Checksum(header[..20]))
            throw new InvalidDataException("监控历史格式不兼容或文件头损坏");
        return (date, first);
    }

    private static FileStream OpenRead(string file) =>
        new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public static DateTime? FirstUtc(string root)
    {
        string directory = Path.Combine(root, "history-v2");
        if (!Exists(root) || !Exists(directory)) return null;
        var marker = Path.Combine(directory, "first.nlh");
        if (!Exists(marker)) return null;
        using var input = OpenRead(marker);
        var header = Header(input);
        return new DateTime(header.First, DateTimeKind.Utc);
    }

    public static List<Sample> Read(string root, DateTime fromUtc, DateTime untilUtc) =>
        Read(root, fromUtc, untilUtc, out _);

    public static List<Sample> Read(string root, DateTime fromUtc, DateTime untilUtc, out int dropped)
    {
        var result = new List<Sample>();
        dropped = 0;
        string directory = Path.Combine(root, "history-v2");
        if (fromUtc >= untilUtc || !Exists(root) || !Exists(directory)) return result;
        int firstDay = Day(fromUtc), lastDay = Day(untilUtc.AddTicks(-1));
        Span<byte> buffer = stackalloc byte[RecordSize];
        bool needsSort = false;
        for (int i = 0; i < Math.Min(lastDay - firstDay + 1, Days); i++)
        {
            string path = Slot(directory, firstDay + i);
            if (!Exists(path)) continue;
            using var file = OpenRead(path);
            int date = Header(file).Day;
            if (date < firstDay || date > lastDay) continue;
            long length = file.Length - HeaderSize;
            if (length % RecordSize != 0) dropped++;
            for (int n = 0; n < length / RecordSize; n++)
            {
                file.ReadExactly(buffer);
                long ticks = ReadInt64LittleEndian(buffer);
                if (ticks < 0 || ticks / TimeSpan.TicksPerDay != date || ticks > DateTime.MaxValue.Ticks ||
                    buffer[10] > (byte)Condition.Shutdown || ReadUInt16LittleEndian(buffer[8..]) is < 1 or > 600 ||
                    ReadUInt32LittleEndian(buffer[68..]) != Checksum(buffer[..68]))
                {
                    dropped++;
                    continue;
                }
                if (ticks < fromUtc.Ticks || ticks >= untilUtc.Ticks) continue;
                if (result.Count > 0 && ticks <= result[^1].At.Ticks) needsSort = true;
                result.Add(Decode(buffer));
            }
        }
        if (needsSort)
        {
            // A retry or a backwards clock correction can revisit an instant.
            var unique = new Dictionary<long, Sample>(result.Count);
            foreach (var sample in result) unique[sample.At.Ticks] = sample;
            result.Clear();
            result.AddRange(unique.Values);
            result.Sort((left, right) => left.At.CompareTo(right.At));
        }
        return result;
    }

    private static Sample Decode(ReadOnlySpan<byte> b) => new()
    {
        At = new DateTime(ReadInt64LittleEndian(b), DateTimeKind.Utc),
        Interval = ReadUInt16LittleEndian(b[8..]), State = (Condition)b[10],
        Link = (b[11] & 1) != 0, UdpAlarm = (b[11] & 2) != 0,
        Gateway = ReadInt32LittleEndian(b[12..]), Domestic = ReadInt32LittleEndian(b[16..]),
        Ping = ReadInt32LittleEndian(b[20..]), Quic = ReadInt32LittleEndian(b[24..]),
        Proxy = ReadInt32LittleEndian(b[28..]), Backup = ReadInt32LittleEndian(b[32..]),
        FirstByte = ReadInt32LittleEndian(b[36..]), BackupFirstByte = ReadInt32LittleEndian(b[40..]),
        Listener = ReadInt32LittleEndian(b[44..]), Ports = ReadInt32LittleEndian(b[48..]),
        Up = ReadInt64LittleEndian(b[52..]), Down = ReadInt64LittleEndian(b[60..])
    };

    private static void Encode(Span<byte> b, Sample sample)
    {
        WriteInt64LittleEndian(b, sample.At.Ticks);
        WriteUInt16LittleEndian(b[8..], checked((ushort)sample.Interval));
        b[10] = (byte)sample.State;
        b[11] = (byte)((sample.Link ? 1 : 0) | (sample.UdpAlarm ? 2 : 0));
        WriteInt32LittleEndian(b[12..], sample.Gateway);
        WriteInt32LittleEndian(b[16..], sample.Domestic);
        WriteInt32LittleEndian(b[20..], sample.Ping);
        WriteInt32LittleEndian(b[24..], sample.Quic);
        WriteInt32LittleEndian(b[28..], sample.Proxy);
        WriteInt32LittleEndian(b[32..], sample.Backup);
        WriteInt32LittleEndian(b[36..], sample.FirstByte);
        WriteInt32LittleEndian(b[40..], sample.BackupFirstByte);
        WriteInt32LittleEndian(b[44..], sample.Listener);
        WriteInt32LittleEndian(b[48..], sample.Ports);
        WriteInt64LittleEndian(b[52..], sample.Up);
        WriteInt64LittleEndian(b[60..], sample.Down);
        WriteUInt32LittleEndian(b[68..], Checksum(b[..68]));
    }

    private static void CreateHeader(string path, int day, DateTime at)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        WriteInt32LittleEndian(header, Magic);
        WriteInt32LittleEndian(header[4..], day);
        WriteInt64LittleEndian(header[8..], at.Ticks);
        WriteInt32LittleEndian(header[16..], RecordSize);
        WriteUInt32LittleEndian(header[20..], Checksum(header[..20]));
        var temp = path + ".new";
        Exists(temp);
        using (var next = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            next.Write(header);
            next.Flush(true);
        }
        File.Move(temp, path, true);
    }

    // Only the single collector and isolated tests write. Never truncate evidence
    // from a newer day if a machine clock jumps back by a full rotation.
    internal static void Append(string root, IReadOnlyList<Sample> samples)
    {
        if (samples.Count == 0) return;
        string directory = Path.Combine(root, "history-v2");
        if (!Exists(root)) throw new DirectoryNotFoundException();
        if (!Exists(directory)) Directory.CreateDirectory(directory);
        if (!Exists(directory)) throw new DirectoryNotFoundException();
        var marker = Path.Combine(directory, "first.nlh");
        Span<byte> block = stackalloc byte[RecordSize];
        int i = 0;
        while (i < samples.Count)
        {
            int day = Day(samples[i].At);
            string path = Slot(directory, day);
            int previous = -1;
            if (Exists(path))
            {
                using var old = OpenRead(path);
                previous = Header(old).Day;
                if (previous > day || previous % Days != day % Days)
                    throw new InvalidDataException("历史时钟回退或槽号异常");
            }
            if (previous != day) CreateHeader(path, day, samples[i].At);
            using var output = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            if (Header(output).Day != day) throw new InvalidDataException("历史槽已被替换");
            long count = (output.Length - HeaderSize) / RecordSize;
            output.Position = HeaderSize + count * RecordSize;
            DateTime? first = null;
            while (i < samples.Count && Day(samples[i].At) == day)
            {
                var sample = samples[i++];
                if (count++ >= Limit) throw new IOException("当日历史记录达到上限");
                if (sample.At.Kind != DateTimeKind.Utc || sample.Interval is < 1 or > 600)
                    throw new InvalidDataException("采样时钟或间隔无效");
                Encode(block, sample);
                output.Write(block);
                if (sample.State is not (Condition.Stopped or Condition.Paused or Condition.Sleep or Condition.Shutdown))
                    first ??= sample.At;
            }
            output.Flush();
            if (first.HasValue && !Exists(marker)) CreateHeader(marker, day, first.Value);
        }
    }
}
