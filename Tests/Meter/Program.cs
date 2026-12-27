using System.Diagnostics;
using System.Runtime.InteropServices;
using LensData;
using UdpPortWatch;
using Trace = UdpPortWatch.Trace;

// No call to Trace.Maintain, ETW or sockets. The fallback checks only our own PID.
// The payloads
// below have the offsets from the Microsoft-Windows-Kernel-Network v0 manifest.
var epoch = new DateTime(2025,1,1,12,0,0,DateTimeKind.Utc);
long T(int seconds) => epoch.AddSeconds(seconds).ToFileTimeUtc();
DateTime Seal(int second) => epoch.AddSeconds(second + TrafficMeter.Lag + 1);
int checks = 0;
void Verify(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException(description);
    checks++;
}
using var wake = new AutoResetEvent(false);
using var trace = new Trace(wake);
var payload = Marshal.AllocHGlobal(64);
var record = Marshal.AllocHGlobal(112);
var filter = Marshal.AllocHGlobal(96);
var provider = new Guid("7dd42a49-5329-4832-8dfd-43d979153a88");
void Prepare(ushort eventId, int second, uint pid, int bytes, bool loop = false, int dport = 443, int sport = 12000, int version = 0)
{
    bool ipv6 = (eventId & 16) != 0;
    Marshal.Copy(new byte[64],0,payload,64);
    Marshal.Copy(new byte[112],0,record,112);
    Marshal.Copy(provider.ToByteArray(),0,IntPtr.Add(record,24),16);
    Marshal.WriteInt32(record,12,4);
    Marshal.WriteInt64(record,16,T(second));
    Marshal.WriteInt16(record,40,(short)eventId);
    Marshal.WriteByte(record,42,(byte)version);
    Marshal.WriteInt16(record,86,(short)(ipv6 ? 52 : 32));
    Marshal.WriteIntPtr(record,96,payload);
    Marshal.WriteInt32(payload,0,(int)pid);
    Marshal.WriteInt32(payload,4,bytes);
    int ports = ipv6 ? 40 : 16;
    if (loop)
    {
        Marshal.WriteByte(payload,ipv6 ? 23 : 8,ipv6 ? (byte)1 : (byte)127);
        Marshal.WriteByte(payload,ipv6 ? 39 : 12,ipv6 ? (byte)1 : (byte)127);
    }
    Marshal.WriteByte(payload,ports,(byte)(dport >> 8));
    Marshal.WriteByte(payload,ports+1,(byte)dport);
    Marshal.WriteByte(payload,ports+2,(byte)(sport >> 8));
    Marshal.WriteByte(payload,ports+3,(byte)sport);
}

try
{
    short[] ids = [10,11,26,27,42,43,58,59];
    Trace.SetFilter(filter,ids);
    Verify(Marshal.ReadInt32(filter,56)==20 && Marshal.ReadInt16(filter,66)==8 &&
        Marshal.ReadInt16(filter,82)==59 && Marshal.ReadByte(filter,64)==1, "ETW ID filter");
    var testTime = Seal(0);
    long birth = T(-30);
    Owner Resolve(uint pid) => new()
    {
        Pid=pid, Checked=testTime, Birth=pid==900 ? 0 : birth,
        Image=pid switch { 8=>"verge-mihomo.exe", 9=>"bad\\name.exe", _=>"client.exe" }
    };
    var meter = new TrafficMeter(Resolve);
    meter.Configure(7890);
    meter.Started(epoch,0);
    void Push(ushort id, int sec, uint pid, int bytes, bool local=false, int dest=443, int src=15000)
    {
        Prepare(id,sec,pid,bytes,local,dest,src);
        meter.Ingest(id,T(sec),payload,64);
    }
    foreach(short id in ids) Push((ushort)id,1,100,100);
    Push(10,1,(uint)Environment.ProcessId,50000);
    Push(11,1,(uint)Environment.ProcessId,1500,true,15000,7890);
    Push(10,1,100,500,true,7890);
    Push(11,1,100,800,true,15000,7890);
    Push(11,1,8,500,true,7890,15000);
    Push(10,1,8,800,true,15000,7890);
    Push(10,1,8,535);
    Push(11,1,8,835);
    Push(26,1,101,200,true,7890);
    Push(27,1,101,400,true,15000,7890);
    Push(10,1,101,10000,true,9000);
    Push(10,1,4,50);
    Push(10,1,900,500);
    Push(10,1,9,200);
    var first = meter.Drain(testTime).Single();
    Verify(!first.Complete && first.At == epoch, "initial partial second");
    var all = meter.Drain(Seal(1)).Single();
    Verify(all.Complete && all.Flows.Length == 6,"6 owner groups");
    Verify(all.Flows.Single(x=>x.Pid==100) is { Up:900,Down:1200,Role:TrafficRole.App },"IPv4 and IPv6 TCP/UDP both directions");
    Verify(all.Flows.Single(x=>x.Pid==101) is { Up:200,Down:400,Role:TrafficRole.App },"IPv6 proxy client only");
    Verify(all.Flows.Single(x=>x.Pid==8) is { Up:535,Down:835,Role:TrafficRole.Relay },"relay excluded from apps");
    Verify(all.Flows.Single(x=>x.Pid==4).Role==TrafficRole.System, "system owner");
    Verify(all.Flows.Single(x=>x.Pid==900).Role==TrafficRole.Unknown, "birth not known");
    Verify(all.Flows.Single(x=>x.Pid==9).Image=="未归属", "no path included");
    Verify(meter.Drain(Seal(2)).Single() is { Complete:true, Flows.Length:0 }, "measured idle time");
    Push(10,4,200,151);
    testTime = Seal(4);
    birth = T(5);
    Verify(meter.Drain(testTime).Last().Flows.Single().Role==TrafficRole.Unknown, "recycled PID cannot inherit old bytes");
    Push(11,6,200,851);
    testTime = Seal(6);
    Verify(meter.Drain(testTime).Last().Flows.Single().Birth==T(5),"new PID instance");
    for(uint i=10;i<170;i++) Push(10,8,i,42);
    testTime=Seal(8);
    Verify(meter.Drain(testTime).Last() is { Complete:false,Flows.Length:128 },"bounded owner count");
    meter.Ingest(10,T(10),payload,8);
    var invalid = meter.Drain(Seal(11));
    Verify(invalid.Single(x=>x.At==epoch.AddSeconds(10)).Note=="事件格式异常" && invalid.Last().Complete,"only the malformed second is invalid");
    Push(10,1,101,450);
    var unaffected = meter.Drain(Seal(13));
    Verify(unaffected.All(x=>x.Complete) && meter.Diagnostics.Contains("秒窗口 1，"), "expired event does not poison newer seconds");
    meter.Lost();
    meter.SuspendAfterLoss();
    Verify(meter.Drain(Seal(14)).Single().Note == "系统报告事件丢失", "actual loss survives provider suspension");
    meter.Started(Seal(15),0);
    var cooldown = meter.Drain(Seal(23));
    Verify(cooldown.All(x=>!x.Complete) && cooldown.Last().Note.Contains("暂停流量跟踪"), "provider recovery retains disabled seconds");
    meter.Started(epoch,5);
    Verify(meter.Drain(Seal(1)).Last().Note.Contains("权限"),"access failure");
    meter.Started(epoch,0);
    Verify(!meter.Drain(Seal(1)).Last().Complete,"enabled but no evidence");
    Verify(meter.Drain(epoch.AddHours(2)).Count==0,"no replay of a disconnected span");

    var self=(uint)Environment.ProcessId;
    var verified=new Dictionary<uint,Owner>();
    new BirthSnapshot().Fill([self],verified);
    Verify(verified.TryGetValue(self,out var observed) && observed.Birth==Owner.Resolve(self).Birth &&
        observed.Image==Owner.Resolve(self).Image,"restricted fallback calibrated with self process");
    bool closed=false;
    var shortLived=new TrafficMeter(pid=>closed ? null : new Owner{Pid=pid,Checked=epoch.AddSeconds(2),Birth=T(-20),Image="old.exe"});
    shortLived.Started(epoch,0);
    Prepare(11,1,39,120);
    shortLived.Ingest(11,T(1),payload,32);
    shortLived.Drain(epoch.AddSeconds(2));
    closed=true;
    shortLived.Ingest(10,T(3),payload,32);
    Verify(shortLived.Drain(Seal(1)).Last().Flows.Single().Image=="old.exe","confirmed identity survives exit");
    Verify(shortLived.Drain(Seal(3)).Last().Flows.Single().Role==TrafficRole.Unknown,"unverified new activity not attached to previous identity");

    trace.Traffic.Started(epoch,0);
    Prepare(10,1,0,91);
    Marshal.WriteInt64(record,24,0);
    trace.Callback(record);
    Verify(!trace.Traffic.Drain(Seal(1)).Last().Complete,"other provider rejected");
    trace.Traffic.Started(epoch,0);
    Prepare(10,1,0,91);
    trace.Callback(record);
    Verify(trace.Traffic.Drain(Seal(1)).Last().Flows.Single().Pid==0,"payload PID wins over header");
    trace.Traffic.Started(epoch,0);
    Prepare(11,1,0,100);
    const int iterations=500000;
    for (int i=0;i<100;i++) trace.Callback(record);
    var cpu=Stopwatch.StartNew();
    long before = GC.GetAllocatedBytesForCurrentThread();
    for(int i=0;i<iterations;i++) trace.Callback(record);
    long allocated = GC.GetAllocatedBytesForCurrentThread()-before;
    cpu.Stop();
    var load=trace.Traffic.Drain(Seal(1)).Last();
    Verify(load.Complete && load.Flows.Single().Down==(iterations+100)*100L,"hot loop totals");
    Verify(allocated<512,"no allocations per callback");
    Console.WriteLine($"PASS {checks} checks, {iterations} callbacks in {cpu.Elapsed.TotalMilliseconds:0.0} ms, allocated {allocated} B");
}
finally
{
    Marshal.FreeHGlobal(record);
    Marshal.FreeHGlobal(payload);
    Marshal.FreeHGlobal(filter);
}

namespace UdpPortWatch
{
    static class Watch
    {
        public static bool ServiceMode => false;
        public static void CheckData(bool network=false) => throw new InvalidOperationException("No system access");
    }
}
