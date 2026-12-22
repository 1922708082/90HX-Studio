using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace CMP90HXToolbox
{
    internal static class StudioInfo
    {
#if STUDIO_PREVIEW
        internal static readonly bool Preview = true;
#else
        internal static readonly bool Preview = false;
#endif
        private sealed class FirmwareEntry {
            public string file {get;set;}
            public string card {get;set;}
            public string sha256 {get;set;}
            public string version {get;set;}
            public string usage {get;set;}
        }
        private static readonly Lazy<bool> verified90=new Lazy<bool>(delegate {
            if(Preview) return false;
            try {
                using(var reader=new StreamReader(typeof(StudioInfo).Assembly.GetManifestResourceStream("firmware.json"))) {
                    var entries=new JavaScriptSerializer().Deserialize<FirmwareEntry[]>(reader.ReadToEnd());
                    foreach(string file in new[]{"mode1/NVPermissiveCompat.efi","mode2/Shell.efi","mode2/NVPermissiveEFI.efi"}) {
                        var expected=Array.Find(entries,x=>x.card=="90HX" && x.file==file);
                        if(expected==null) return false;
                        using(var input=typeof(StudioInfo).Assembly.GetManifestResourceStream(file))
                        using(var sha=System.Security.Cryptography.SHA256.Create()) {
                            if(input==null || BitConverter.ToString(sha.ComputeHash(input)).Replace("-","")!=expected.sha256) return false;
                        }
                    }
                    return true;
                }
            } catch(Exception e) {Trace.WriteLine(e.Message);return false;}
        });
        public static bool FirmwareAvailable(string card)
        {
            return card=="40HX" ? export40.Value!=null : card=="90HX" && verified90.Value;
        }

        // 40HX 仅允许这一份固定的独立 EFI。安装与可选导出共用同一资源。
        private static readonly Lazy<FirmwareEntry> export40 = new Lazy<FirmwareEntry>(delegate {
            if (Preview) return null;
            try {
                var assembly=typeof(StudioInfo).Assembly;
                using(var reader=new StreamReader(assembly.GetManifestResourceStream("firmware.json"))) {
                    var entries=new JavaScriptSerializer().Deserialize<FirmwareEntry[]>(reader.ReadToEnd());
                    var item=Array.Find(entries,e=>e.card=="40HX" && e.usage=="boot-once" && e.file=="cmp40hx/40HXUNLK.EFI");
                    if (item==null || item.version!="3.1.0" || item.sha256!=FortyBoot.Digest) return null;
                    using (var source=assembly.GetManifestResourceStream(item.file))
                    using (var license=assembly.GetManifestResourceStream("cmp40hx/LICENSE.txt"))
                    using (var sha=System.Security.Cryptography.SHA256.Create()) {
                        if(source==null || license==null || license.Length==0 ||
                            BitConverter.ToString(sha.ComputeHash(source)).Replace("-","")!=item.sha256) return null;
                    }
                    return item;
                }
            } catch (Exception e) { Trace.WriteLine(e.Message); return null; }
        });
        internal static string Export40Version { get { return export40.Value==null ? null : export40.Value.version; } }
        internal static byte[] Firmware40()
        {
            if(!FirmwareAvailable("40HX")) throw new InvalidDataException("40HX 固件未通过校验。");
            using(var input=typeof(StudioInfo).Assembly.GetManifestResourceStream(export40.Value.file))
            using(var output=new MemoryStream()) {
                input.CopyTo(output);
                byte[] bytes=output.ToArray();
                if(!FortyBoot.ValidImage(bytes)) throw new InvalidDataException("40HX 固件校验失败。");
                return bytes;
            }
        }
        internal static byte[] Create40Archive()
        {
            var item=export40.Value;
            if(item==null) throw new InvalidDataException("40HX 独立固件未通过校验。");
            using(var output=new MemoryStream()) {
                using(var zip=new ZipArchive(output,ZipArchiveMode.Create,true)) {
                    foreach(string file in new[]{"40HXUNLK.EFI","LICENSE.txt"}) {
                        using(var input=typeof(StudioInfo).Assembly.GetManifestResourceStream("cmp40hx/"+file))
                        using(var entry=zip.CreateEntry(file).Open()) input.CopyTo(entry);
                    }
                    using(var text=new StreamWriter(zip.CreateEntry("SHA256SUMS.txt").Open()))
                        text.WriteLine(item.sha256.ToLowerInvariant()+"  40HXUNLK.EFI");
                    using(var text=new StreamWriter(zip.CreateEntry("README.txt").Open(),new System.Text.UTF8Encoding(true))) {
                        text.WriteLine("CMP 40HX · 独立固件 v"+item.version);
                        text.WriteLine(Upstream40);
                        text.WriteLine("EFI 默认尝试 PCIe Gen3，导出不含 Windows 侧链路请求和算力测试。导出不安装驱动、不改写引导，也不代表设备已经解锁。");
                    }
                }
                return output.ToArray();
            }
        }
        public const string Upstream40="https://github.com/Cyridd/cmpunlocker/releases/tag/v3.1.0";
        public const string Github = "https://github.com/1922708082/90HX-Studio";
        public const string Gitee = "https://gitee.com/muya0/90HX-Studio";
        public const string Gitcode = "https://gitcode.com/m0_60328862/90HX-Studio";
        private static readonly string[] avatars = {
            "https://q1.qlogo.cn/g?b=qq&nk=1922708082&s=100",
            "https://p.qlogo.cn/gh/1135438973/1135438973/100",
            "https://p.qlogo.cn/gh/901794924/901794924/100"
        };
        private static readonly string[] files = {"authorFace.png","groupFace4.jpg","groupFace5.jpg"};
        private static readonly string[] cache = new string[3];
        public static string Json(object value) { return new JavaScriptSerializer().Serialize(value); }
        public static string Event(string action, object payload)
        {
            return Json(new {kind="evt",action=action,payload=payload});
        }
        // 统一维护网盘与提取码。页面只回传固定键，不能指定任意 URL。
        private sealed class DownloadSource {
            public string key {get;private set;}
            public string name {get;private set;}
            public string code {get;private set;}
            internal readonly string Url;
            internal DownloadSource(string id,string label,string password,string url) {
                key="pcs2."+id; name=label; code=password; Url=url;
            }
        }
        private static readonly DownloadSource[] pcs2={
            new DownloadSource("123pan","123云盘","fTk5","https://1829975176.share.123pan.cn/123pan/8Qgtjv-3mlm?pwd=fTk5#"),
            new DownloadSource("quark","夸克网盘","cwBx","https://pan.quark.cn/s/6f512d5df669?pwd=cwBx"),
            new DownloadSource("baidu","百度网盘","5mzw","https://pan.baidu.com/s/1BPibQyKLdO_S4_NAYMoDjw?pwd=5mzw"),
            new DownloadSource("lanzou","蓝奏云","3bsc","https://wwapj.lanzouc.com/b00l3crvja")
        };
        internal static object Pcs2Sources {get {return pcs2;}}
        internal static string Link(string key)
        {
            var source=Array.Find(pcs2,item=>item.key==key);
            if(source!=null) return source.Url;
            string url;
            switch (key) {
                case "firmware40": url=Upstream40; break;
                case "github": url=Github; break;
                case "gitee": url=Gitee; break;
                case "gitcode": url=Gitcode; break;
                case "issues": url=Github+"/issues"; break;
                case "group4": url="https://qm.qq.com/q/BdToLrBBv4"; break;
                case "group5": url="https://qm.qq.com/q/tL02FJMGkg"; break;
                default: throw new ArgumentException("未知链接");
            }
            return url;
        }
        public static void Open(string key)
        {
            Process.Start(new ProcessStartInfo(Link(key)) { UseShellExecute=true });
        }
        private static string Image(Stream stream)
        {
            using (MemoryStream data=new MemoryStream()) {
                byte[] buf=new byte[8192]; int n;
                while ((n=stream.Read(buf,0,buf.Length))>0) {
                    if (data.Length+n>300000) throw new InvalidDataException();
                    data.Write(buf,0,n);
                }
                byte[] bytes=data.ToArray();
                if(bytes.Length<32) throw new InvalidDataException();
                string mime=bytes[0]==137 && bytes[1]==80 ? "png" : bytes[0]==255 && bytes[1]==216 ? "jpeg" : null;
                if(mime==null) throw new InvalidDataException();
                return "data:image/"+mime+";base64,"+Convert.ToBase64String(bytes);
            }
        }
        public static string About()
        {
            for(int i=0;i<3;i++) if(cache[i]==null)
                using (Stream s=Assembly.GetExecutingAssembly().GetManifestResourceStream(files[i]))
                    if(s!=null) cache[i]=Image(s);
            return Event("about.state",new {
                version=HardwareBridge.CurrentVersion(),
                authorFace=cache[0],groupFace4=cache[1],groupFace5=cache[2],
                repos=new [] {new {key="github",name="GitHub · 主仓库",url=Github},
                              new {key="gitee",name="Gitee",url=Gitee},new {key="gitcode",name="GitCode",url=Gitcode}}
            });
        }
        public static string Refresh()
        {
            Parallel.For(0,3,i=>{
                try {
                    HttpWebRequest req=(HttpWebRequest)WebRequest.Create(avatars[i]);
                    req.Timeout=req.ReadWriteTimeout=4500;
                    req.AllowAutoRedirect=false;
                    req.CachePolicy=new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
                    using(var res=req.GetResponse()) using(var s=res.GetResponseStream()) cache[i]=Image(s);
                } catch (Exception ex) { Trace.WriteLine(ex.GetType().Name); }
            });
            return About();
        }
    }
}
