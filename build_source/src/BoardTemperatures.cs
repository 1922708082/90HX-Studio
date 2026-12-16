using System;
using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Threading;
using System.Threading.Tasks;

namespace CMP90HXToolbox
{
    // 独立采集，不阻塞 NVML、设备刷新和窗口消息。没有安装监控服务的系统允许部分或全部字段为空。
    internal static class BoardTemperatures
    {
        private static int busy;
        private static readonly Stopwatch throttle=new Stopwatch();
        public static void Poll(Action<string> post)
        {
            if(throttle.IsRunning && throttle.ElapsedMilliseconds<12000 || Interlocked.Exchange(ref busy,1)!=0) return;
            throttle.Restart();
            Task.Run(delegate {
                try { post(Read()); }
                catch(Exception e) { Trace.WriteLine(e.Message); }
                finally { Interlocked.Exchange(ref busy,0); }
            });
        }

        internal sealed class Temperature {
            public double? value;
            public string source;
            public void Add(double reading,string provider)
            {
                if(reading>=-40 && reading<=150 && (!value.HasValue || reading>value.Value)) {
                    value=Math.Round(reading,1);
                    source=provider;
                }
            }
        }

        private static void Query(string scope,string query,Action<ManagementObject> consume)
        {
            try {
                using(var searcher=new ManagementObjectSearcher(scope,query)) {
                    searcher.Options.Timeout=TimeSpan.FromSeconds(2);
                    searcher.Options.ReturnImmediately=true;
                    using(var items=searcher.Get()) foreach(ManagementObject item in items)
                        using(item) consume(item);
                }
            } catch(ManagementException e) { Trace.WriteLine(e.ErrorCode); }
              catch(Exception e) { Trace.WriteLine(e.GetType().Name); }
        }
        internal static string Read()
        {
            var cpu=new Temperature(); var board=new Temperature(); var disk=new Temperature();
            foreach(string monitor in new[]{"LibreHardwareMonitor","OpenHardwareMonitor"}) {
                Query(@"root\"+monitor,"SELECT Identifier,Name,Value FROM Sensor WHERE SensorType='Temperature'",item=>{
                    if(item["Value"]==null) return;
                    string id=Convert.ToString(item["Identifier"]).ToLowerInvariant();
                    string name=Convert.ToString(item["Name"]).ToLowerInvariant();
                    double value=Convert.ToDouble(item["Value"],CultureInfo.InvariantCulture);
                    if((id.StartsWith("/intelcpu/") || id.StartsWith("/amdcpu/") || id.StartsWith("/cpu/")) &&
                       (name=="cpu package" || name=="cpu (tctl/tdie)" || name=="cpu package (tsv)"))
                        cpu.Add(value,monitor);
                    else if(name=="motherboard" || name=="mainboard" || name=="system board")
                        board.Add(value,monitor);
                    else if(id.StartsWith("/hdd/") || id.StartsWith("/ssd/") || id.StartsWith("/nvme/"))
                        disk.Add(value,monitor);
                });
                if(cpu.value.HasValue || board.value.HasValue || disk.value.HasValue) break;
            }
            if(!disk.value.HasValue)
                Query(@"root\Microsoft\Windows\Storage","SELECT Temperature FROM MSFT_StorageReliabilityCounter",d=>{
                    if(d["Temperature"]==null) return;
                    double value=Convert.ToDouble(d["Temperature"],CultureInfo.InvariantCulture);
                    if(value>0) disk.Add(value,"Windows Storage");
                });
            return StudioInfo.Event("thermal.state",new {cpu=cpu,board=board,disk=disk,capturedAt=DateTime.UtcNow.ToString("o")});
        }
    }
}
