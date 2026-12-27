using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace UdpPortWatch {
  internal sealed class Owner {
    public uint Pid; public string Image; public long Birth; public DateTime Checked;
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr p, uint flags, StringBuilder s, ref int size);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long created, out long end, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct PE {
      public uint Size,Usage,Id;public UIntPtr Heap;public uint Module,Threads,Parent;
      public int Priority; public uint Flags;
      [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)]public string Image;
    }
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags,uint id);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern bool Process32First(IntPtr h,ref PE p);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern bool Process32Next(IntPtr h,ref PE p);
    static readonly Dictionary<uint,string> names=new Dictionary<uint,string>();
    static DateTime refresh;
    static string Fallback(uint pid){
      lock(names){
        if(DateTime.UtcNow>=refresh){
          refresh=DateTime.UtcNow.AddSeconds(1);names.Clear();
          IntPtr h=CreateToolhelp32Snapshot(2,0);
          if(h!=new IntPtr(-1)){
            try{
              var p=new PE{Size=(uint)Marshal.SizeOf(typeof(PE))};
              if(Process32First(h,ref p))do{names[p.Id]=p.Image;}while(Process32Next(h,ref p));
            }finally{CloseHandle(h);}
          }
        }
        string v;
        return names.TryGetValue(pid,out v)?v:"受限或已退出";
      }
    }
    public static Owner Resolve(uint pid) {
      var o = new Owner {Pid=pid, Checked=DateTime.UtcNow, Image=pid==4?"System":pid==0?"未知":"受限或已退出"};
      if (pid<=4) return o;
      IntPtr h=OpenProcess(0x1000,false,pid);
      if(h==IntPtr.Zero){o.Image=Fallback(pid);return o;}
      try {
        int size=1024; var b=new StringBuilder(size); long end,k,u;
        if(QueryFullProcessImageName(h,0,b,ref size)) {
          string path=b.ToString();
          o.Image=path.Substring(path.LastIndexOf('\\')+1).Replace('\r','_').Replace('\n','_').Replace('\t','_');
        }
        GetProcessTimes(h,out o.Birth,out end,out k,out u);
      } finally {CloseHandle(h);}
      return o;
    }
    public string Tag { get {return Image+" ["+Pid+"]"+(Birth>0?" @"+DateTime.FromFileTimeUtc(Birth).ToLocalTime().ToString("MM-dd HH:mm:ss"):"");}}
  }
  internal sealed class Count {
    public Owner App;
    public int V4,V6;
    public int Total {get{return V4+V6;}}
  }
  internal sealed class Frame {
    public DateTime Utc=DateTime.UtcNow;
    public int V4,V6,Rows,Err4,Err6,Owners; public int Total {get{return V4+V6;}}
    public int Requests; public string RequestLeaders;
    public List<Count> Top=new List<Count>();
    public bool Complete {get{return Err4==0 && Err6==0;}}
    public string Summary {get{return "IPv4 "+V4+" / IPv6 "+V6+" / 进程 "+Owners+" / 全部 UDP 端点 "+Rows+
      (Complete?"":" / 读取错误 v4="+Err4+" v6="+Err6);}}
  }
  // Windows x64 UDP_TABLE_OWNER_PID. No remote endpoints, payloads or addresses are saved.
  internal sealed class Sampler: IDisposable {
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedUdpTable(IntPtr table,ref int bytes,bool order,uint family,int tableClass,uint reserved);
    IntPtr buffer=IntPtr.Zero;
    int capacity;
    readonly HashSet<ulong> distinct=new HashSet<ulong>();
    readonly HashSet<int> ports=new HashSet<int>();
    readonly Dictionary<uint,Count> tally=new Dictionary<uint,Count>();
    Dictionary<uint,Owner> previous=new Dictionary<uint,Owner>();
    // Both ranges measured with netsh on this host. IPv4 and IPv6 are independent.
    internal const int First=49152,Last=65535;
    internal void Clear(){distinct.Clear();ports.Clear();tally.Clear();}
    internal void Add(Frame f,bool v6,int port,uint pid) {
      f.Rows++;
      if(port<First || port>Last) return;
      int key=port+(v6?65536:0);
      if(ports.Add(key)){if(v6) f.V6++; else f.V4++;}
      if(!distinct.Add(((ulong)pid<<32)|(uint)key)) return;
      Count cnt; Owner owner;
      if(!tally.TryGetValue(pid,out cnt)){
        if(!previous.TryGetValue(pid,out owner) || (f.Utc-owner.Checked).TotalSeconds>=1 || owner.Checked>f.Utc)
          owner=Owner.Resolve(pid);
        cnt=new Count {App=owner}; tally.Add(pid,cnt);
      }
      if(v6) cnt.V6++; else cnt.V4++;
    }
    internal void Finish(Frame f) {
      previous.Clear();
      foreach(var c in tally.Values){previous[c.App.Pid]=c.App;f.Top.Add(c);}
      f.Owners=f.Top.Count;
      f.Top.Sort(delegate(Count a, Count b){int n=b.Total.CompareTo(a.Total);return n!=0?n:a.App.Pid.CompareTo(b.App.Pid);});
      if(f.Top.Count>32) f.Top.RemoveRange(32,f.Top.Count-32);
    }
    public Frame Take(){
      var f=new Frame();Clear();f.Err4=Read(f,false); f.Err6=Read(f,true);Finish(f);return f;
    }
    int Read(Frame f,bool v6) {
      int stride=v6?28:12, portAt=v6?20:4, pidAt=v6?24:8;
      for(int retry=0;retry<4;retry++){
        int n=capacity;
        uint result=GetExtendedUdpTable(buffer,ref n,false,v6?23U:2U,1,0);
        if(result==122){
          if(n<0 || n>32*1024*1024) return 8;
          int next=Math.Max(8192,n+4096);
          IntPtr b=Marshal.AllocHGlobal(next);
          if(buffer!=IntPtr.Zero) Marshal.FreeHGlobal(buffer);
          capacity=next;buffer=b;continue;
        }
        if(result==232) return 0;
        if(result!=0) return (int)result;
        if(buffer==IntPtr.Zero || capacity<4) return 13;
        int count=Marshal.ReadInt32(buffer);
        if(count<0 || count>(capacity-4)/stride) return 13;
        for(int i=0,p=4;i<count;i++,p+=stride){
          int port=(Marshal.ReadByte(buffer,p+portAt)<<8)+Marshal.ReadByte(buffer,p+portAt+1);
          Add(f,v6,port,unchecked((uint)Marshal.ReadInt32(buffer,p+pidAt)));
        }
        return 0;
      }
      return 122;
    }
    public void Dispose(){if(buffer!=IntPtr.Zero)Marshal.FreeHGlobal(buffer);buffer=IntPtr.Zero;capacity=0;}
  }
}
