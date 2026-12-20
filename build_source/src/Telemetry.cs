using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CMP90HXToolbox
{
    // 空值与真实的零严格区分。单个传感器缺失不能使其它字段失效。
    internal sealed class Sample
    {
        public string key,source,pstate,pcieGen,pcieWidth;
        public int generation;
        public long sequence;
        public double? temp,memoryTemp,fanPercent,powerDraw,powerLimit,powerDefaultLimit,powerMinLimit,powerMaxLimit,
            memUsedMB,memTotalMB,utilPercent,coreClock,memClock,coreClockMax,memClockMax,tempSlowdownC,tempShutdownC;
        public double?[] fans;
        public string capturedAt;
        public bool valid { get { return temp!=null || memTotalMB!=null || powerDraw!=null || utilPercent!=null || fanPercent!=null; } }
    }
    internal static class Telemetry
    {
        private const string Dll="nvml.dll";
        [StructLayout(LayoutKind.Sequential)] private struct Memory { public ulong Total,Free,Used; }
        [StructLayout(LayoutKind.Sequential)] private struct Util { public uint Gpu,Memory; }
        [DllImport(Dll)] private static extern int nvmlInit_v2();
        [DllImport(Dll)] private static extern int nvmlDeviceGetHandleByPciBusId_v2(string bus,out IntPtr handle);
        [DllImport(Dll)] private static extern int nvmlDeviceGetUUID(IntPtr h,StringBuilder id,uint len);
        // nvml.h 中 nvmlFieldValue_t 的 8 字节联合体保留原始位，先检查字段的返回状态和类型。
        [StructLayout(LayoutKind.Sequential)] private struct FieldValue {
            internal uint field,scope;
            internal long timestamp,latency;
            internal int kind,status;
            internal ulong bits;
        }
        [DllImport(Dll)] private static extern int nvmlDeviceGetFieldValues(IntPtr h,int count,ref FieldValue field);
        private static double? MemoryTemperature(IntPtr h)
        {
            try {
                var f=new FieldValue {field=82,status=-1};
                if(nvmlDeviceGetFieldValues(h,1,ref f)!=0 || f.status!=0) return null;
                double value;
                if(f.kind==0) value=BitConverter.Int64BitsToDouble((long)f.bits);
                else if(f.kind==1 || f.kind==2) value=(uint)f.bits;
                else if(f.kind==3 || f.kind==4) value=(long)f.bits;
                else return null;
                return value>=0 && value<=150?(double?)value:null;
            } catch(EntryPointNotFoundException) {return null;}
        }
        [DllImport(Dll)] private static extern int nvmlDeviceGetTemperature(IntPtr h,uint kind,out uint v);
        [DllImport(Dll)] private static extern int nvmlDeviceGetTemperatureThreshold(IntPtr h,uint kind,out uint v);
        [DllImport(Dll)] private static extern int nvmlDeviceGetNumFans(IntPtr h,out uint count);
        [DllImport(Dll)] private static extern int nvmlDeviceGetFanSpeed_v2(IntPtr h,uint index,out uint percent);
        [DllImport(Dll)] private static extern int nvmlDeviceGetFanSpeed(IntPtr h,out uint percent);
        [DllImport(Dll)] private static extern int nvmlDeviceGetPowerUsage(IntPtr h,out uint v);
        [DllImport(Dll)] private static extern int nvmlDeviceGetPowerManagementLimit(IntPtr h,out uint v);
        [DllImport(Dll)] private static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr h,out uint v);
        [DllImport(Dll)] private static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr h,out uint min,out uint max);
        [DllImport(Dll)] private static extern int nvmlDeviceGetMemoryInfo(IntPtr h,out Memory memory);
        [DllImport(Dll)] private static extern int nvmlDeviceGetUtilizationRates(IntPtr h,out Util util);
        [DllImport(Dll)] private static extern int nvmlDeviceGetClockInfo(IntPtr h,uint kind,out uint v);
        [DllImport(Dll)] private static extern int nvmlDeviceGetMaxClockInfo(IntPtr h,uint kind,out uint v);
        [DllImport(Dll)] private static extern int nvmlDeviceGetPerformanceState(IntPtr h,out uint v);
        [DllImport(Dll)] private static extern int nvmlDeviceGetCurrPcieLinkGeneration(IntPtr h,out uint v);
        [DllImport(Dll)] private static extern int nvmlDeviceGetCurrPcieLinkWidth(IntPtr h,out uint v);
        private static readonly object gate=new object();
        private static bool initialized;
        private static long sequence;
        private static Sample last;
        private static readonly Dictionary<string,double> memory=new Dictionary<string,double>();
        private static IntPtr Handle(string bus)
        {
            if(!initialized) initialized=nvmlInit_v2()==0;
            IntPtr h;
            return initialized && nvmlDeviceGetHandleByPciBusId_v2(bus,out h)==0 ? h : IntPtr.Zero;
        }
        internal static string MemoryText(string bus)
        {
            lock(gate) {
                double value;
                return bus!=null && memory.TryGetValue(bus,out value) ? (value/1024).ToString("0.##",CultureInfo.InvariantCulture)+" GiB" : null;
            }
        }
        [DllImport(Dll)] private static extern int nvmlDeviceGetVbiosVersion(IntPtr h,StringBuilder text,uint length);
        [DllImport(Dll)] private static extern int nvmlDeviceGetMaxPcieLinkGeneration(IntPtr h,out uint v);
        [DllImport(Dll)] private static extern int nvmlDeviceGetMaxPcieLinkWidth(IntPtr h,out uint v);
        [DllImport(Dll)] private static extern int nvmlDeviceGetBAR1MemoryInfo(IntPtr h,out Memory info);
        internal static FortyTools.Link FortyLink(Device d)
        {
            var link=new FortyTools.Link();
            if(d==null || String.IsNullOrEmpty(d.Uuid) || String.IsNullOrEmpty(d.Bus)) return link;
            lock(gate) {
                try {
                    IntPtr h=Handle(d.Bus);
                    var id=new StringBuilder(96);
                    if(h==IntPtr.Zero || nvmlDeviceGetUUID(h,id,96)!=0 || id.ToString()!=d.Uuid) return link;
                    uint v;
                    Memory bar;
                    if(nvmlDeviceGetCurrPcieLinkGeneration(h,out v)==0 && v>0) link.gen=v;
                    if(nvmlDeviceGetCurrPcieLinkWidth(h,out v)==0 && v>0) link.width=v;
                    if(nvmlDeviceGetMaxPcieLinkGeneration(h,out v)==0 && v>0) link.maxGen=v;
                    if(nvmlDeviceGetMaxPcieLinkWidth(h,out v)==0 && v>0) link.maxWidth=v;
                    if(nvmlDeviceGetBAR1MemoryInfo(h,out bar)==0 && bar.Total>0) link.barMiB=(long)(bar.Total/1048576);
                } catch(Exception ex) { Trace.WriteLine(ex.GetType().Name); }
            }
            return link;
        }
        internal static string Vbios(Device device)
        {
            if(device==null || device.Bus==null || String.IsNullOrEmpty(device.Uuid)) return null;
            lock(gate) {
                try {
                    IntPtr h=Handle(device.Bus);
                    var uuid=new StringBuilder(96);
                    var text=new StringBuilder(96);
                    if(h==IntPtr.Zero || nvmlDeviceGetUUID(h,uuid,96)!=0 || uuid.ToString()!=device.Uuid) return null;
                    return nvmlDeviceGetVbiosVersion(h,text,96)==0 ? text.ToString().Trim().ToUpperInvariant() : null;
                } catch(Exception e) { Trace.WriteLine(e.GetType().Name);return null; }
            }
        }
        internal static string Identify(string bus)
        {
            if(bus==null) return "";
            lock(gate) {
                try {
                    var h=Handle(bus);
                    if(h==IntPtr.Zero) return "";
                    var id=new StringBuilder(96);
                    Memory mem;
                    if(nvmlDeviceGetMemoryInfo(h,out mem)==0) memory[bus]=mem.Total/1048576.0;
                    return nvmlDeviceGetUUID(h,id,96)==0 ? id.ToString() : "";
                } catch(Exception e) { Trace.WriteLine(e.GetType().Name);return ""; }
            }
        }
        private static void ReadNvml(Device d,Sample s)
        {
            IntPtr h=Handle(d.Bus);
            if(h==IntPtr.Zero) return;
            if(!String.IsNullOrEmpty(d.Uuid)) {
                var id=new StringBuilder(96);
                if(nvmlDeviceGetUUID(h,id,96)!=0 || id.ToString()!=d.Uuid) throw new InvalidOperationException("显卡身份已变化");
            }
            s.source="NVML";
            uint v,w;
            Memory mem;
            Util util;
            if(nvmlDeviceGetTemperature(h,0,out v)==0 && v<=150) s.temp=v;
            s.memoryTemp=MemoryTemperature(h);
            if(nvmlDeviceGetMemoryInfo(h,out mem)==0) {s.memUsedMB=Math.Round(mem.Used/1048576.0);s.memTotalMB=mem.Total/1048576.0;}
            if(nvmlDeviceGetPowerUsage(h,out v)==0) s.powerDraw=v/1000.0;
            if(nvmlDeviceGetPowerManagementLimit(h,out v)==0) s.powerLimit=v/1000.0;
            if(nvmlDeviceGetPowerManagementDefaultLimit(h,out v)==0) s.powerDefaultLimit=v/1000.0;
            if(nvmlDeviceGetPowerManagementLimitConstraints(h,out v,out w)==0) {s.powerMinLimit=v/1000.0;s.powerMaxLimit=w/1000.0;}
            if(nvmlDeviceGetUtilizationRates(h,out util)==0) s.utilPercent=util.Gpu;
            if(nvmlDeviceGetClockInfo(h,0,out v)==0) s.coreClock=v;
            if(nvmlDeviceGetClockInfo(h,2,out v)==0) s.memClock=v;
            if(nvmlDeviceGetMaxClockInfo(h,0,out v)==0) s.coreClockMax=v;
            if(nvmlDeviceGetMaxClockInfo(h,2,out v)==0) s.memClockMax=v;
            if(nvmlDeviceGetPerformanceState(h,out v)==0 && v<=15) s.pstate="P"+v;
            if(nvmlDeviceGetCurrPcieLinkGeneration(h,out v)==0) s.pcieGen=v.ToString();
            if(nvmlDeviceGetCurrPcieLinkWidth(h,out v)==0) s.pcieWidth=v.ToString();
            if(nvmlDeviceGetTemperatureThreshold(h,0,out v)==0 && v>0) s.tempShutdownC=v;
            if(nvmlDeviceGetTemperatureThreshold(h,1,out v)==0 && v>0) s.tempSlowdownC=v;
            try {
                uint count;
                if(nvmlDeviceGetNumFans(h,out count)==0 && count>0 && count<32) {
                    s.fans=new double?[count];
                    for(uint i=0;i<count;i++) if(nvmlDeviceGetFanSpeed_v2(h,i,out v)==0) s.fans[i]=v;
                    s.fanPercent=s.fans.Max();
                }
            } catch(EntryPointNotFoundException) { s.fans=null; }
            if(!s.fanPercent.HasValue && nvmlDeviceGetFanSpeed(h,out v)==0) s.fanPercent=v;
        }
        internal static double? Number(string raw)
        {
            double v;
            return Double.TryParse(raw.Trim(),NumberStyles.Float,CultureInfo.InvariantCulture,out v)
                && !Double.IsNaN(v) && !Double.IsInfinity(v) ? (double?)v : null;
        }
        internal static Sample Parse(string csv,string bus,string uuid)
        {
            foreach(string row in csv.Split('\n')) {
                string[] v=row.Trim().Split(',').Select(x=>x.Trim()).ToArray();
                if(v.Length!=19 || !String.Equals(v[0].TrimStart('0'),bus.TrimStart('0'),StringComparison.OrdinalIgnoreCase)) continue;
                if(!String.IsNullOrEmpty(uuid) && uuid!=v[1]) continue;
                return new Sample {source="nvidia-smi",temp=Number(v[2]),fanPercent=Number(v[3]),powerDraw=Number(v[4]),
                    powerLimit=Number(v[5]),powerMinLimit=Number(v[6]),powerDefaultLimit=Number(v[7]),powerMaxLimit=Number(v[8]),
                    memUsedMB=Number(v[9]),memTotalMB=Number(v[10]),utilPercent=Number(v[11]),coreClock=Number(v[12]),
                    coreClockMax=Number(v[13]),memClock=Number(v[14]),memClockMax=Number(v[15]),
                    pstate=v[16]=="N/A"?null:v[16],pcieGen=Number(v[17]).ToString(),pcieWidth=Number(v[18]).ToString()};
            }
            return new Sample();
        }
        private static Sample Fallback(Device d)
        {
            string path=Path.Combine(Environment.SystemDirectory,"nvidia-smi.exe");
            if(!File.Exists(path)) path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),@"NVIDIA Corporation\NVSMI\nvidia-smi.exe");
            if(!File.Exists(path)) return new Sample();
            const string args="--query-gpu=pci.bus_id,uuid,temperature.gpu,fan.speed,power.draw,power.limit,power.min_limit,power.default_limit,power.max_limit,memory.used,memory.total,utilization.gpu,clocks.current.graphics,clocks.max.graphics,clocks.current.memory,clocks.max.memory,pstate,pcie.link.gen.current,pcie.link.width.current --format=csv,noheader,nounits";
            using(var p=Process.Start(new ProcessStartInfo(path,args) { UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true })) {
                var result=p.StandardOutput.ReadToEndAsync();
                if(!p.WaitForExit(3500)) { p.Kill(); throw new TimeoutException("nvidia-smi 读取超时"); }
                return p.ExitCode==0 && result.Wait(500) ? Parse(result.Result,d.Bus,d.Uuid) : new Sample();
            }
        }
        private static DateTime fallbackAt;
        private static int fallbackGeneration;
        internal static Sample Read(bool force)
        {
            Device d=Devices.Current;
            int gen=Devices.Generation;
            lock(gate) {
                if(!force && last!=null && last.generation==gen && last.key==(d==null?null:d.Key)) return last;
                Sample s=new Sample();
                if(d!=null && d.Bus!=null && d.Healthy && d.Instance.StartsWith(@"PCI\VEN_10DE")) {
                    try { ReadNvml(d,s); }
                    catch(InvalidOperationException) { throw; }
                    catch(Exception e) { initialized=false;Trace.WriteLine(e.Message); }
                    if(!s.valid || ((!s.temp.HasValue || !s.powerDraw.HasValue || !s.fanPercent.HasValue)
                        && (fallbackGeneration!=gen || DateTime.UtcNow>=fallbackAt))) {
                        fallbackAt=DateTime.UtcNow.AddSeconds(10);
                        fallbackGeneration=gen;
                        try {
                            Sample f=Fallback(d);
                            if(!s.valid) s=f;
                            else if(f.valid) {
                                if(s.temp==null && f.temp!=null || s.powerDraw==null && f.powerDraw!=null ||
                                   s.fanPercent==null && f.fanPercent!=null) {
                                    s.temp=s.temp??f.temp; s.powerDraw=s.powerDraw??f.powerDraw;
                                    s.fanPercent=s.fanPercent??f.fanPercent; s.source="NVML + nvidia-smi";
                                    fallbackAt=DateTime.MinValue;
                                }
                            }
                        } catch(Exception e) { Trace.WriteLine(e.Message); }
                    }
                    if(s.memTotalMB.HasValue) memory[d.Bus]=s.memTotalMB.Value;
                }
                s.key=d==null?null:d.Key; s.generation=gen; s.sequence=++sequence; s.capturedAt=DateTime.UtcNow.ToString("o");
                return last=s;
            }
        }
        internal static NativeCore.GpuSensorSnapshot Legacy()
        {
            var s=Read(false);
            return new NativeCore.GpuSensorSnapshot { IsValid=s.valid,Temperature=s.temp??Double.NaN,FanPercent=(int)(s.fanPercent??-1),
                PowerDraw=s.powerDraw??Double.NaN,PowerLimit=s.powerLimit??Double.NaN,PowerDefaultLimit=s.powerDefaultLimit??Double.NaN,
                PowerMinLimit=s.powerMinLimit??Double.NaN,PowerMaxLimit=s.powerMaxLimit??Double.NaN,MemoryTotalMB=(long)(s.memTotalMB??0),
                MemoryUsedMB=(long)(s.memUsedMB??0),GpuUtilPercent=(int)(s.utilPercent??-1),GraphicsClockMHz=(int)(s.coreClock??0),
                MemoryClockMHz=(int)(s.memClock??0),PState=s.pstate,PcieGen=s.pcieGen,PcieWidth=s.pcieWidth };
        }
    }
}
