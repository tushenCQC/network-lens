using System;
using System.Collections.Generic;
using System.Threading;
using System.Runtime.InteropServices;
using System.Text;

namespace UdpPortWatch {
  // Win64 EVENT_TRACE_PROPERTIES, EVENT_TRACE_LOGFILEW and EVENT_RECORD. Works in memory only.
  internal sealed class Trace:IDisposable {
    const string Session="UdpPortWatch.Local.52fe772a";
    static readonly Guid Source=new Guid("2f07e2ee-15db-40f1-90ef-9d7ba282188a");
    static readonly Guid NetworkSource=new Guid("7dd42a49-5329-4832-8dfd-43d979153a88");
    static readonly short[] NetworkIds={10,11,26,27,42,43,58,59};
    internal TrafficMeter Traffic {get;} = new TrafficMeter();
    static readonly Guid Ours=new Guid("5b1b8ade-67ff-4ca0-9803-52fe772a4877");
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode)]static extern uint StartTraceW(out ulong handle,string name,IntPtr prop);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode)]static extern uint ControlTraceW(ulong handle,string name,IntPtr prop,uint code);
    [DllImport("advapi32.dll")]static extern uint EnableTraceEx2(ulong trace,ref Guid provider,uint op,byte level,ulong any,ulong all,uint timeout,IntPtr settings);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern ulong OpenTraceW(IntPtr log);
    [DllImport("advapi32.dll")]static extern uint ProcessTrace([In]ulong[] inputs,uint count,IntPtr start,IntPtr end);
    [DllImport("advapi32.dll")]static extern uint CloseTrace(ulong trace);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]delegate void NativeCallback(IntPtr record);
    readonly NativeCallback callback;
    readonly AutoResetEvent wake;
    readonly object gate=new object();
    readonly Dictionary<uint,int> hits=new Dictionary<uint,int>();
    readonly Dictionary<uint,long> earliest=new Dictionary<uint,long>();
    readonly Dictionary<uint,Owner> names=new Dictionary<uint,Owner>();
    readonly Queue<Notice> pending=new Queue<Notice>();
    readonly HashSet<ulong> reported=new HashSet<ulong>();
    long udp,failures,invalid,bind,merged,overflow;
    int batch;
    uint lost,bufferLost;
    DateTime checkLoss,retry,networkRetry;
    bool trackingNetwork;
    volatile bool ended;
    ulong producer,reader=ulong.MaxValue;
    IntPtr props,log,sessionName;
    Thread thread;
    public string Health="未启用";
    public Trace(AutoResetEvent signal){callback=Callback;wake=signal;}
    public string Stats {get{lock(gate)return "UDP 自动申请事件 "+udp+"，申请失败 "+failures+"，绑定失败事件 "+bind+
      "，解析异常 "+invalid+"，重复合并 "+merged+"，队列超限 "+overflow+"，ETW 丢失事件/缓冲区 "+lost+"/"+bufferLost;}}
    static IntPtr Zero(int size){var p=Marshal.AllocHGlobal(size);Marshal.Copy(new byte[size],0,p,size);return p;}
    static void Put(IntPtr p,int offset,int v){Marshal.WriteInt32(p,offset,v);}
    static void Free(ref IntPtr p){if(p!=IntPtr.Zero)Marshal.FreeHGlobal(p);p=IntPtr.Zero;}
    void ResetProps(){
      Marshal.Copy(new byte[2048],0,props,2048);
      Put(props,0,2048);Marshal.Copy(Ours.ToByteArray(),0,IntPtr.Add(props,24),16);
      Put(props,40,1);Put(props,44,0x00020000); // QPC and WNODE_FLAG_TRACED_GUID
      Put(props,48,16);Put(props,52,4);Put(props,56,40);
      Put(props,64,0x00000100);Put(props,68,1);Put(props,116,120);
    }
    static void Check(uint code,string stage){
      if(code!=0)throw new InvalidOperationException(stage+"="+code);
    }
    internal static void SetFilter(IntPtr args,short[] ids){
      // Win64 ENABLE_TRACE_PARAMETERS v2 + EVENT_FILTER_DESCRIPTOR + EVENT_FILTER_EVENT_ID.
      Put(args,0,2);Marshal.WriteIntPtr(args,32,IntPtr.Add(args,48));Put(args,40,1);
      Marshal.WriteIntPtr(args,48,IntPtr.Add(args,64));Put(args,56,4+ids.Length*2);Put(args,60,unchecked((int)0x80000200));
      Marshal.WriteByte(args,64,1);Marshal.WriteInt16(args,66,checked((short)ids.Length));
      Marshal.Copy(ids,0,IntPtr.Add(args,68),ids.Length);
    }
    uint Enable(Guid provider,ulong keywords,short[] ids){
      IntPtr args=Zero(68+ids.Length*2);
      try {
        SetFilter(args,ids);
        return EnableTraceEx2(producer,ref provider,1,4,keywords,0,3000,args);
      } finally {Marshal.FreeHGlobal(args);}
    }
    void EnableNetwork(DateTime now){
      // The optional provider must never prevent the existing UDP session from running.
      uint code;
      try {code=Enable(NetworkSource,0x30UL,NetworkIds);}
      catch(Exception){code=1;}
      trackingNetwork=code==0;
      networkRetry=now.AddMinutes(5);
      Traffic.Started(now,code);
    }
    void Start(){
      props=Zero(2048);ResetProps();
      ulong handle;
      uint start=StartTraceW(out handle,Session,props);
      if(start==183){
        // An interrupted instance may have left its own real-time session running.
        // Require both the private GUID and exact logger name before reclaiming it.
        ResetProps();
        if(ControlTraceW(0,Session,props,0)==0 &&
           (Guid)Marshal.PtrToStructure(IntPtr.Add(props,24),typeof(Guid))==Ours){
          ResetProps();Check(ControlTraceW(0,Session,props,1),"old session");
          ResetProps();start=StartTraceW(out handle,Session,props);
        }
      }
      Check(start,"StartTrace");producer=handle;
      log=Zero(448);sessionName=Marshal.StringToHGlobalUni(Session);
      Marshal.WriteIntPtr(log,8,sessionName);Put(log,28,0x10000100); // real-time, EVENT_RECORD
      Marshal.WriteIntPtr(log,424,Marshal.GetFunctionPointerForDelegate(callback));
      reader=OpenTraceW(log);
      if(reader==ulong.MaxValue)throw new InvalidOperationException("OpenTrace="+Marshal.GetLastWin32Error());
      Check(Enable(Source,0x8000000008UL,new short[]{1394,1519}),"EnableTrace");
      lost=bufferLost=0;
      EnableNetwork(DateTime.UtcNow);
      ended=false;
      thread=new Thread(delegate(){
        try{ProcessTrace(new ulong[]{reader},1,IntPtr.Zero,IntPtr.Zero);}
        finally{ended=true;wake.Set();}
      }){IsBackground=true,Name="UDP ETW"};
      thread.Start();Health="已启用 TCPIP 1394 / 1519 实时跟踪";
    }
    public void Maintain(DateTime now){
      if(thread!=null && !ended){
        if(!trackingNetwork && now>=networkRetry)EnableNetwork(now);
        if(now>=checkLoss){
          checkLoss=now.AddSeconds(2);ResetProps();
          if(ControlTraceW(producer,null,props,0)==0) {
            uint events=(uint)Marshal.ReadInt32(props,88),buffers=(uint)Marshal.ReadInt32(props,100);
            if(trackingNetwork && (events!=lost || buffers!=bufferLost)){
              Traffic.Lost();
              // If the session is saturated, prioritize existing UDP alarms.
              var source=NetworkSource;
              if(EnableTraceEx2(producer,ref source,0,0,0,0,1000,IntPtr.Zero)==0){
                trackingNetwork=false;
                networkRetry=now.AddMinutes(1);
                Traffic.SuspendAfterLoss();
              }
            }
            lost=events;bufferLost=buffers;
          }
        }
        return;
      }
      if(now<retry)return;
      retry=now.AddSeconds(60);
      try{Close();Start();}catch(Exception ex){
        Health="跟踪未就绪 "+(ex is InvalidOperationException?ex.Message:ex.GetType().Name)+"，60 秒后复查";
        Close();
      }
    }
    internal void Callback(IntPtr r){
      try{
        ushort id=unchecked((ushort)Marshal.ReadInt16(r,40));
        if(id is 10 or 11 or 26 or 27 or 42 or 43 or 58 or 59){
          if(!SameProvider(r,NetworkSource))return;
          if(Marshal.ReadByte(r,42)!=0){Traffic.Invalid(Marshal.ReadInt64(r,16));return;}
          Traffic.Ingest(id,Marshal.ReadInt64(r,16),Marshal.ReadIntPtr(r,96),unchecked((ushort)Marshal.ReadInt16(r,86)));
          return;
        }
        if((id!=1394 && id!=1519) || !SameProvider(r,Source))return;
        if(Marshal.ReadByte(r,42)!=0){Interlocked.Increment(ref invalid);return;}
        int size=unchecked((ushort)Marshal.ReadInt16(r,86));
        IntPtr data=Marshal.ReadIntPtr(r,96);
        if(data==IntPtr.Zero)return;
        Ingest(id,unchecked((uint)Marshal.ReadInt32(r,12)),Marshal.ReadInt64(r,16),data,size);
      }catch{Interlocked.Increment(ref invalid);}
    }
    static bool SameProvider(IntPtr record,Guid expected){
      // Read the two GUID halves directly to avoid boxing once per packet.
      var halves=MemoryMarshal.Cast<Guid,long>(MemoryMarshal.CreateReadOnlySpan(ref expected,1));
      return Marshal.ReadInt64(record,24)==halves[0] && Marshal.ReadInt64(record,32)==halves[1];
    }
    internal void Ingest(ushort id,uint pid,long time,IntPtr data,int size){
      uint status;
      if(id==1519){
        if(size<20){Interlocked.Increment(ref invalid);return;}
        if(Marshal.ReadInt32(data,12)!=17 || Marshal.ReadInt16(data,16)!=0 || Marshal.ReadInt16(data,18)!=1)return;
        pid=unchecked((uint)Marshal.ReadInt32(data,0));status=unchecked((uint)Marshal.ReadInt32(data,4));
        lock(gate){
          udp++;batch++;
          if(hits.Count<2048 || hits.ContainsKey(pid)){
            int n;hits.TryGetValue(pid,out n);hits[pid]=n+1;
            if(n==0 || time<earliest[pid])earliest[pid]=time;
          }else overflow++;
          if(status==0)return;
          failures++;
        }
      }else if(id==1394){
        if(size<8){Interlocked.Increment(ref invalid);return;}
        int len=Marshal.ReadInt32(data,0);
        if(len<0 || len>size-8){Interlocked.Increment(ref invalid);return;}
        status=unchecked((uint)Marshal.ReadInt32(data,4+len)); // skip entire address
        lock(gate)bind++;
        if(status!=0xc0000209)return; // not ordinary port-in-use collisions
      }else return;
      lock(gate){
        if(reported.Count>=32){overflow++;return;}
        if(!reported.Add(((ulong)id<<32)|pid)){merged++;return;}
        Owner owner=Owner.Resolve(pid);
        string tag=owner.Birth>time?"PID 已复用 ["+pid+"]":owner.Tag+(owner.Birth==0?"（启动时间未核实）":"");
        string sequence=(id==1519 && size>=28)?"  进程序列号 "+unchecked((ulong)Marshal.ReadInt64(data,20)):"";
        var n=new Notice {Utc=DateTime.FromFileTimeUtc(time),Critical=true,
          Text="ETW "+id+(id==1519?" UDP 自动分配失败，申请进程 ":" UDP 绑定失败，事件上下文 ")+tag+
          "  NTSTATUS 0x"+status.ToString("X8")+sequence};
        pending.Enqueue(n);
      }
      wake.Set();
    }
    public void Drain(Frame f,Journal j,DateTime now) {
      lock(gate){
        if(f!=null){
          reported.Clear();
          f.Requests=batch;batch=0;
          if(hits.Count>0){
            var ranks=new List<uint>(hits.Keys);
            ranks.Sort(delegate(uint a,uint b){return hits[b].CompareTo(hits[a]);});
            var bld=new StringBuilder();
            if(names.Count>256)names.Clear();
            for(int i=0;i<Math.Min(5,ranks.Count);i++){
              uint p=ranks[i];Owner o;
              if(!names.TryGetValue(p,out o) || o.Checked.ToFileTimeUtc()<earliest[p] || (now-o.Checked).TotalSeconds>=1)names[p]=o=Owner.Resolve(p);
              string name=o.Birth>earliest[p]?"PID 已复用":o.Image+(o.Birth==0?"(未核实)":"");
              bld.Append(" ").Append(name).Append("[").Append(p).Append("]=").Append(hits[p]);
            }
            f.RequestLeaders=bld.ToString();hits.Clear();earliest.Clear();
          }
        }
        while(pending.Count>0)j.Add(pending.Dequeue(),now);
      }
    }
    void Close(){
      trackingNetwork=false;
      Traffic.Started(DateTime.UtcNow,1);
      if(producer!=0){ResetProps();ControlTraceW(producer,null,props,1);producer=0;}
      if(reader!=ulong.MaxValue){CloseTrace(reader);reader=ulong.MaxValue;}
      if(thread!=null && !thread.Join(4000))throw new InvalidOperationException("ETW consumer still running");
      thread=null;Free(ref log);Free(ref sessionName);Free(ref props);
      GC.KeepAlive(callback);
    }
    public void Dispose(){Close();}
  }
}
