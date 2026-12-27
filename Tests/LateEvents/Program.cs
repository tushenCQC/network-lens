using System.Runtime.InteropServices;
using LensData;
using UdpPortWatch;
[assembly:System.Runtime.Versioning.SupportedOSPlatform("windows10.0.20348")]

var first = new DateTime(2025,1,1,12,0,0,DateTimeKind.Utc);
var pointer = Marshal.AllocHGlobal(32);
var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory,"isolated",Guid.NewGuid().ToString("N"))).FullName;
void Require(bool ok, string label) { if (!ok) throw new Exception(label); }
try
{
    Marshal.Copy(new byte[32],0,pointer,32);
    Marshal.WriteInt32(pointer,0,211);
    var now = first.AddSeconds(28).AddMilliseconds(423);
    var meter = new TrafficMeter(pid => new Owner {Pid=pid, Image="Sim.exe",Birth=first.AddSeconds(-60).ToFileTimeUtc(),Checked=now});
    meter.Started(now,0);
    var journal = new TrafficJournal(dir, now);
    var trigger = first.AddSeconds(120).AddMilliseconds(540);
    int delivered = 0;
    void Send(int t, int bytes)
    {
        Marshal.WriteInt32(pointer,4,bytes);
        meter.Ingest(10,first.AddSeconds(t).AddMilliseconds(75).ToFileTimeUtc(),pointer,32);
        delivered+=bytes;
    }
    // Eight synthetic events arrive four seconds after their original timestamps.
    for (int t=28; t<386; t++)
    {
        now=first.AddSeconds(t).AddMilliseconds(535);
        if(t>=29 && t<373) Send(t,100);
        if(t>=64 && t<304 && (t-64)%30==0) Send(t-4,1000);
        journal.Push(meter.Drain(now));
        if(t==120) {journal.Begin(1,trigger,true);journal.Checkpoint(trigger,false);}
        if(t>120 && t<372 && t%30==0) journal.Checkpoint(now,false);
        if(t==372)journal.Checkpoint(now,true);
    }
    var report=TrafficStore.Read(dir,1,trigger,true);
    Console.WriteLine($"Version={typeof(TrafficMeter).Assembly.GetName().Version} Valid={report.Seconds} Missing={report.Missing} Bytes={report.AppUp}/{delivered} Note={report.Note}");
    Require(report.From==first.AddSeconds(29) && report.Seconds==344 && report.Missing==0, "cold-start and valid samples");
    Require(report.Until==first.AddSeconds(373) && report.AppUp==delivered, "late bytes or tail lost");
    Require(report.Software.Single().UpPeak==1100, "arrival time was used instead of original second");
}
finally {Marshal.FreeHGlobal(pointer);}
