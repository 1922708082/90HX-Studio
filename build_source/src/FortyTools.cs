using System;
using System.IO;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;

namespace CMP90HXToolbox
{
    // v3.1.0 上游工具只开放固定的瞬时链路请求和 JSON 诊断。
    // 不接收任意路径或命令行，不运行默认安装流程。
    internal static class FortyTools
    {
        const string CheckHash="E8D287FA82891DF89AD0A07F5C0137A4B7B23FDD9B8DDF2733E416C794CDBAD9";
        const string GenHash="7C1D00E0A4A3AC7A549AEAC75EA3316FD245DE26C4E514A93B2BEE032453960C";
        static string FileName(bool train) { return train ? "40HXInstaller.exe" : "40HXCheck.exe"; }
        internal static bool Valid(bool train,byte[] bytes) {
            return FortyBoot.Matches(bytes,train?7595520:4106240,train?GenHash:CheckHash);
        }
        internal static byte[] Resource(bool train) {
            if(StudioInfo.Preview) throw new InvalidOperationException("预览版不包含 40HX Windows 工具。");
            using(var input=typeof(FortyTools).Assembly.GetManifestResourceStream("cmp40hx/"+FileName(train)))
            using(var output=new MemoryStream()) {
                if(input==null) throw new FileNotFoundException("缺少 v3.1.0 组件。");
                input.CopyTo(output);
                var bytes=output.ToArray();
                if(!Valid(train,bytes)) throw new InvalidDataException("40HX 组件摘要不匹配。");
                return bytes;
            }
        }

        internal sealed class Link {
            public uint? gen {get;set;}
            public uint? width {get;set;}
            public uint? maxGen {get;set;}
            public uint? maxWidth {get;set;}
            public long? barMiB {get;set;}
        }
        public sealed class Gpu {
            public bool cmp40hx_present {get;set;}
            public string bdf {get;set;}
            public string gsp {get;set;}
            public uint? rm_pcie_link_speed {get;set;}
        }
        public sealed class Test {
            public bool measured {get;set;}
            public bool unlocked {get;set;}
            public double? dp4a_tops {get;set;}
            public double? wmma_fp16_tflops {get;set;}
        }
        public sealed class Pcie {
            public bool measured {get;set;}
            public uint? link_speed_gen {get;set;}
            public uint? max_link_speed_gen {get;set;}
            public uint? link_width {get;set;}
        }
        public sealed class Bar {
            public bool measured {get;set;}
            public bool enabled {get;set;}
            public uint? bar1_mib {get;set;}
        }
        public sealed class Record {
            public string bdf {get;set;}
            public Test compute {get;set;}
            public Pcie pcie {get;set;}
            public Bar rebar {get;set;}
        }
        public sealed class Report {
            public string schema {get;set;}
            public Gpu gpu {get;set;}
            public Record[] gpus {get;set;}
        }
        internal static object Parse(string json,string bus) {
            var r=new JavaScriptSerializer{MaxJsonLength=131072,RecursionLimit=12}.Deserialize<Report>(json);
            if(r==null || r.schema!="40hxcheck/v2" || r.gpu==null || !r.gpu.cmp40hx_present ||
               r.gpus==null || r.gpus.Length!=1 || r.gpus[0]==null || bus==null || !bus.StartsWith("0000:") ||
               !String.Equals(bus.Substring(5),r.gpu.bdf,StringComparison.OrdinalIgnoreCase) ||
               !String.Equals(bus.Substring(5),r.gpus[0].bdf,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("上游检测未返回唯一匹配的 40HX 总线，请检查 NVIDIA 驱动。");
            var item=r.gpus[0];
            var c=item.compute;
            var p=item.pcie;
            var b=item.rebar;
            if(c==null || p==null || b==null) throw new InvalidDataException("40HX 诊断字段不完整。");
            return new {
                gen=p.measured?p.link_speed_gen:null, width=p.measured?p.link_width:null,
                maxGen=p.measured?p.max_link_speed_gen:null, barMiB=b.measured?b.bar1_mib:null,
                rebar=b.measured?(bool?)b.enabled:null, gsp=r.gpu.gsp, policy=r.gpu.rm_pcie_link_speed,
                compute=c.measured?(bool?)c.unlocked:null, int8=c.dp4a_tops, fp16=c.wmma_fp16_tflops
            };
        }

        static Device Card(string key,bool train) {
            Device card;
            var issue=FortyBoot.DeviceIssue(Devices.Scan(),out card);
            FortyBoot.Require(issue=="",issue);
            FortyBoot.Require(card.Key==key && !String.IsNullOrEmpty(key) &&
                card.Instance.StartsWith(@"PCI\VEN_10DE&DEV_1F0B&",StringComparison.OrdinalIgnoreCase),
                "40HX 设备身份已变化，请重新检测。");
            if(train) {
                issue=FortyBoot.CheckVbios(Telemetry.Vbios(card));
                FortyBoot.Require(issue=="",issue);
            }
            return card;
        }
        internal static object Run(bool train,string key) {
            using(var identity=WindowsIdentity.GetCurrent())
                FortyBoot.Require(!StudioInfo.Preview && new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
                    "仅正式版管理员会话支持 40HX 工具。");
            var card=Card(key,train);
            if(train) FortyWindows.RequireNoPending40();
            var bytes=Resource(train);
            string root=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            FortyBoot.Require(Path.IsPathRooted(root) && Directory.Exists(root),"未找到受保护的程序目录。");
            string dir=Path.Combine(root,"HXStudio40-"+Guid.NewGuid().ToString("N"));
            string file=Path.Combine(dir,FileName(train));
            Directory.CreateDirectory(dir);
            try {
                using(var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                    output.Write(bytes,0,bytes.Length);
                    output.Flush(true);
                }
                using(var held=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read)) {
                    if(held.Length!=bytes.Length || !Valid(train,File.ReadAllBytes(file)))
                        throw new InvalidDataException("40HX 工具回读校验失败。");
                    Card(key,train);
                    var start=new ProcessStartInfo(file,train?"-gen3 -silent":"-json") {
                        UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Environment.SystemDirectory,
                        RedirectStandardOutput=true,StandardOutputEncoding=Encoding.UTF8
                    };
                    using(var proc=Process.Start(start)) {
                        var text=proc.StandardOutput.ReadToEndAsync();
                        if(!proc.WaitForExit(150000)) {
                            try { proc.Kill(); proc.WaitForExit(3000); } catch(InvalidOperationException) {}
                            throw new TimeoutException("40HX 操作超时，结果未知，请重新查询。");
                        }
                        if(!text.Wait(3000)) throw new IOException("诊断输出未完整返回。");
                        var current=Card(key,false);
                        if(!train) {
                            // 检测器退出码 1、2 分别可表示未解锁或无法测量，仍应读取合法的报告。
                            if(proc.ExitCode<0 || proc.ExitCode>2) throw new IOException("40HX 检测器未正常完成。");
                            return new {deviceKey=key,diagnostic=Parse(text.Result,card.Bus)};
                        }
                        var link=Telemetry.FortyLink(current);
                        return new {deviceKey=key,link=link,accepted=proc.ExitCode==0};
                    }
                }
            } finally {
                try { if(File.Exists(file)) File.Delete(file); Directory.Delete(dir,false); }
                catch(Exception e) { Trace.WriteLine("40HX 临时组件清理失败 "+e.Message); }
            }
        }
    }
}
