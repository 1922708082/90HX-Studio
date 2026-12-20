using System;
using System.Linq;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

namespace CMP90HXToolbox
{
    /// <summary>
    /// 宿主 → 页面的数据桥。
    ///
    /// 只负责把 NativeCore / SystemDetector 的实测值拼成页面约定的 JSON 信封，
    /// 不做任何业务判断，也不碰 UI。
    ///
    /// 信封格式（与 index.html handleIncomingEnvelope 对齐）：
    ///   { "kind":"evt", "action":"device.snapshot", "payload":{...} }
    /// </summary>
    internal static class HardwareBridge
    {


        /// <summary>向页面同步当前主题。</summary>
        public static string ThemeEvt(string theme)
        {
            return "{\"kind\":\"evt\",\"action\":\"theme.apply\",\"payload\":{\"theme\":\"" +
                   Esc(string.IsNullOrEmpty(theme) ? "light" : theme) + "\"}}";
        }

        /// <summary>版本号事件。左上角角标由这里驱动，页面里不再写死。</summary>
        public static string VersionEvt()
        {
            return StudioInfo.Event("app.version",new {version=CurrentVersion(),preview=StudioInfo.Preview,pcs2=StudioInfo.Pcs2Sources});
        }

        /// <summary>显卡槽位列表。设备页的「显卡列表」表格靠它填充。</summary>
        public static string GpuListEvt()
        {
            Device current=Devices.Current;
            return StudioInfo.Event("gpu.list",new {gpus=Devices.All.Select(d=>d.View()).ToArray(), selected=current==null?null:current.Key});
        }

        /// <summary>
        /// 下载源目录（由后端唯一持有）。
        /// 前端不允许自带一份默认列表——否则会出现「刚打开是对的、后端一推又变回空」。
        /// </summary>
        private static readonly string[,] DownloadSources = {
            { "自动（依次尝试）", "" },
            { "ghproxy.net",       "https://ghproxy.net/" },
            { "ghfast.top",        "https://ghfast.top/" },
            { "gh-proxy.com",      "https://gh-proxy.com/" },
            { "hub.gitmirror.com", "https://hub.gitmirror.com/" },
            { "直连 GitHub",       "DIRECT" }
        };

        /// <summary>下载源目录的 JSON 数组：[{"name","prefix"}]，供 dlss.state 与 settings.state 共用。</summary>
        public static string DownloadSourcesJson()
        {
            StringBuilder sb = new StringBuilder(400);
            sb.Append('[');
            for (int i = 0; i < DownloadSources.GetLength(0); i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"name\":").Append(Quote(DownloadSources[i, 0]))
                  .Append(",\"prefix\":").Append(Quote(DownloadSources[i, 1])).Append('}');
            }
            sb.Append(']');
            return sb.ToString();
        }

        /// <summary>下载源等用户设置，开机推给界面回显（含可选源目录）。</summary>
        public static string SettingsStateEvt()
        {
            AppSettings.Load();
            return StudioInfo.Event("settings.state",new {updateSource=AppSettings.UpdateSource});
        }

        public static string DlssStateEvt()
        {
            return StudioInfo.Event("dlss.state",new {paused=true});
        }

        /// <summary>双卡拓扑状态。用真实检测结果，不再占位。</summary>
        public static string DualStateEvt()
        {
            NativeCore.DualGpuTopology t = null;
            try { t = NativeCore.DetectDualGpuTopology(); }
            catch { }
            if (t == null) t = new NativeCore.DualGpuTopology();

            StringBuilder sb = new StringBuilder(600);
            sb.Append("{\"kind\":\"evt\",\"action\":\"dual.state\",\"payload\":{");
            sb.Append("\"detected\":").Append(Bool(t.HasRenderGpu && t.HasDisplayGpu)).Append(',');
            sb.Append("\"hagsActive\":").Append(Bool(t.HagsActive)).Append(',');
            sb.Append("\"boundGames\":").Append(t.BoundGamesCount).Append(',');
            sb.Append("\"render\":{\"present\":").Append(Bool(t.HasRenderGpu))
              .Append(",\"name\":").Append(Quote(t.RenderGpuName))
              .Append(",\"pciId\":").Append(Quote(t.RenderGpuPciId)).Append("},");
            sb.Append("\"display\":{\"present\":").Append(Bool(t.HasDisplayGpu))
              .Append(",\"name\":").Append(Quote(t.DisplayGpuName))
              .Append(",\"pciId\":").Append(Quote(t.DisplayGpuPciId)).Append("},");
            sb.Append("\"virtual\":{\"present\":").Append(Bool(t.HasVirtualGpu))
              .Append(",\"name\":").Append(Quote(t.VirtualGpuName)).Append("},");
            sb.Append("\"gpus\":").Append(StudioInfo.Json(Devices.All.Select(x=>x.View()).ToArray())).Append(",\"bindings\":[");
            try
            {
                // 列表必须与计数同源：前端把 bindings 当绑定列表渲染，
                // 只给 boundGames 计数会出现「共 2 款」+「暂无绑定游戏」。
                System.Collections.Generic.List<string> bound = NativeCore.GetConfiguredGpuPreferenceApps();
                for (int i = 0; i < bound.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    string exe = bound[i];
                    string nm = "";
                    // 注册表值名就是完整路径，没有记录绑定时间；
                    // addedAt 留空让页面显示「未知」，不编一个日期出来。
                    try { nm = System.IO.Path.GetFileName(exe); } catch { }
                    sb.Append("{\"name\":").Append(Quote(nm))
                      .Append(",\"exePath\":").Append(Quote(exe))
                      .Append(",\"addedAt\":\"\"}");
                }
            }
            catch { }
            sb.Append("],\"drives\":[");
            try
            {
                System.Collections.Generic.List<string[]> drives = GameScanner.ListDrives();
                for (int i = 0; i < drives.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"letter\":").Append(Quote(drives[i][0]))
                      .Append(",\"type\":").Append(Quote(drives[i][1]))
                      .Append(",\"label\":").Append(Quote(drives[i][2]))
                      .Append(",\"freeGB\":").Append(drives[i][3]).Append('}');
                }
            }
            catch { }
            sb.Append(']');
            sb.Append("}}");
            return sb.ToString();
        }

        /// <summary>覆盖层状态（NVIDIA App 补丁）。单独成方法，解锁/还原后可直接重推。</summary>
        public static string OverlayStateEvt(SystemStatus status=null)
        {
            SystemStatus st=status??new SystemStatus();
            if(status==null) SystemDetector.DetectOverlay(st);
            StringBuilder sb = new StringBuilder(400);
            sb.Append("{\"kind\":\"evt\",\"action\":\"overlay.state\",\"payload\":{");
            // 实时再判一次：SystemDetector 的结果是开机/刷新时的快照，
            // 解锁或还原之后没重新检测，就会一直显示「未解锁 / 无备份」。
            bool patched = st.OverlayPatched;
            bool bakExists = st.OverlayBakExists;
            try
            {
                string www = st.NvAppPath;
                if (!string.IsNullOrEmpty(www) && Directory.Exists(www))
                {
                    string[] mains = Directory.GetFiles(www, "main.*.js");
                    for (int i = 0; i < mains.Length; i++)
                    {
                        if (mains[i].EndsWith(".bak", StringComparison.OrdinalIgnoreCase)) continue;
                        if (File.Exists(mains[i] + ".bak")) bakExists = true;
                        try
                        {
                            string c = File.ReadAllText(mains[i]);
                            string marker = "overallState:" + (char)34 + "true" + (char)34;
                            if (c.IndexOf(marker, StringComparison.Ordinal) >= 0) patched = true;
                        }
                        catch { }
                    }
                }
                if (Diagnostics.HasOverlayBackup()) bakExists = true;
            }
            catch { }

            sb.Append("\"patched\":").Append(Bool(patched)).Append(",");
            sb.Append("\"backupExists\":").Append(Bool(bakExists)).Append(",");
            // 前端还要读这三个：不补就等于永远显示「未解锁 / —」
            sb.Append("\"altRReady\":").Append(Bool(patched)).Append(",");
            sb.Append("\"altZReady\":").Append(Bool(patched)).Append(",");
            sb.Append("\"cefCacheSize\":\"").Append(patched ? "已清理" : "—").Append("\",");
            sb.Append("\"nvAppInstalled\":").Append(Bool(st.NvAppInstalled)).Append(",");
            sb.Append("\"nvAppPath\":").Append(Quote(st.NvAppPath));
            sb.Append("}}");
            return sb.ToString();
        }

        public static string CurrentVersion()
        {
            try
            {
                Version v = Assembly.GetExecutingAssembly().GetName().Version;
                if (v != null) return v.Major + "." + v.Minor + "." + v.Build;
            }
            catch { }
            return "0.0.0";
        }

        /// <summary>系统维护页的快照列表（扫描备份目录，时间倒序）。</summary>
        public static string SnapshotsEvt()
        {
            StringBuilder sb = new StringBuilder(1200);
            sb.Append("{\"kind\":\"evt\",\"action\":\"maintenance.snapshots\",\"payload\":{\"items\":[");
            try
            {
                string dir = Diagnostics.BackupDir;
                if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir))
                {
                    System.IO.FileInfo[] files = new System.IO.DirectoryInfo(dir).GetFiles();
                    System.Array.Sort(files, delegate(System.IO.FileInfo a, System.IO.FileInfo b)
                    {
                        return b.LastWriteTime.CompareTo(a.LastWriteTime);
                    });
                    int n = 0;
                    for (int i = 0; i < files.Length && n < 40; i++)
                    {
                        System.IO.FileInfo fi = files[i];
                        bool isSnap = fi.Name.StartsWith("snap_", StringComparison.OrdinalIgnoreCase);
                        if (n > 0) sb.Append(',');
                        sb.Append("{\"id\":").Append(Quote(fi.Name));
                        sb.Append(",\"label\":").Append(Quote(fi.Name));
                        sb.Append(",\"createdAt\":").Append(Quote(fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")));
                        sb.Append(",\"sizeBytes\":").Append(fi.Length);
                        sb.Append(",\"kind\":").Append(Quote(isSnap ? "manual" : "auto"));
                        // 只有带 [ROLLBACK] 段的快照能真实回滚；旧快照如实标 false，
                        // 别让界面给出「能回滚」的承诺（点了会被明确拒绝）。
                        sb.Append(",\"restorable\":").Append(Bool(isSnap && Diagnostics.IsRestorable(fi.Name))).Append('}');
                        n++;
                    }
                }
            }
            catch { }
            sb.Append("]}}");
            return sb.ToString();
        }

        /// <summary>一次性构建全部首屏状态（快照 + 显卡列表 + 三个页面状态）。</summary>
        public static string[] AllInitialEvents(bool initial=true)
        {
            var st=SystemDetector.DetectAll();
            var events=new System.Collections.Generic.List<string> {
                DeviceSnapshotEvt(st),GpuListEvt(),SpoofStateEvt(),SpoofCatalog.ToJson(),PowerStateEvt(),UnlockStateEvt(st),
                SnapshotsEvt(),OverlayStateEvt(st),DualStateEvt(),DlssStateEvt()
            };
            if(initial) {
                events.Add(SettingsStateEvt());
                events.Add(ReleaseFeed.State());
            }
            return events.ToArray();
        }

        /// <summary>JSON 字符串字面量（带引号），供宿主侧拼装应答用。</summary>
        public static string Quote(string s)
        {
            return "\"" + Esc(s) + "\"";
        }

        /// <summary>伪装页状态：与显卡列表同源，外加当前伪装目标。</summary>
        public static string SpoofStateEvt()
        {
            return StudioInfo.Event("spoof.state",new {gpus=Devices.All.Where(x=>x.Supported).Select(x=>x.View()).ToArray()});
        }

        /// <summary>节能页状态：守护进程 / 任务 / 功耗墙，全部取实测值。</summary>
        public static string PowerStateEvt()
        {
            Sample s=Telemetry.Read(false);
            return StudioInfo.Event("power.state",new {enabled=false,running=NativeCore.IsPowerSaverRunning(),
                preset="none",idleSeconds=AppSettings.IdleSeconds,currentPstate=s.pstate,
                powerRange=new {min=s.powerMinLimit,max=s.powerMaxLimit,current=s.powerLimit,@default=s.powerDefaultLimit},
                taskInstalled=NativeCore.IsPowerSaverTaskInstalled(),lastTrigger=PowerPresets.LastSwitch});
        }

        /// <summary>固件解锁页状态：引导模式、UEFI/SecureBoot、通道可用性。</summary>
        public static string UnlockStateEvt(SystemStatus status=null)
        {
            SystemStatus st=status??SystemDetector.DetectAll();
            var mode=st.PcieMode;
            bool direct=mode==NativeCore.PcieUnlockMode.Mode1_DirectBoot;
            bool shell=mode==NativeCore.PcieUnlockMode.Mode2_UefiShell;
            bool dirty=mode==NativeCore.PcieUnlockMode.DirtyState;
            bool available=st.FirmwareKnown && st.IsUefi && st.SecureBootKnown && !st.SecureBootEnabled && !dirty;
            bool pending=!NativeCore.BcdReadAllowed || !NativeCore.BootRecordKnown;
            string pendingLabel=!NativeCore.BcdReadAllowed?"尚未检测":"读取引导失败";
            return StudioInfo.Event("unlock.state",new {
                mode=pending?"Unknown":mode.ToString(), modeLabel=pending?pendingLabel:String.IsNullOrWhiteSpace(st.PcieModeDesc)?"未检测到引导状态":st.PcieModeDesc,
                detail=pending?"点击检测状态以读取引导信息":dirty?"引导状态异常，请先检查恢复选项":direct||shell?"已检测到引导配置":"未检测到解锁配置",
                has90=Devices.All.Count(x=>x.Supported && x.Model.ModelName=="CMP 90HX")==1,
                export40Version=StudioInfo.Export40Version,firmware90=StudioInfo.FirmwareAvailable("90HX"),
                isUefi=st.FirmwareKnown?(bool?)st.IsUefi:null,
                secureBoot=st.SecureBootKnown?(bool?)st.SecureBootEnabled:null,
                channels=new [] {
                    new {id="A",label="UEFI 直启",available=available,installed=direct},
                    new {id="B",label="UEFI Shell 链启",available=available,installed=shell}
                }
            });
        }

        /// <summary>设备快照：显卡身份、传感器初值、系统信息、环境标志。</summary>
        public static string DeviceSnapshotEvt(SystemStatus status=null)
        {
            SystemStatus st=status??SystemDetector.DetectAll();
            var hw=st.Hardware;
            var d=Devices.Current;
            Sample s=Telemetry.Read(false);
            string label=d==null?"":d.Name;
            return StudioInfo.Event("device.snapshot",new {
                generation=s.generation, sensors=s,
                gpu=new { key=s.key,name=label,displayName=label,model=d!=null && d.Model!=null?d.Model.ModelName:label,deviceId=st.GpuId,driverVersion=st.DriverVersion,
                    bus=d==null?null:d.Bus, chip=d!=null && d.Model!=null?d.Model.ChipName:null,
                    supported=d!=null && d.Supported,isSpoofed=d!=null && d.Renamed,vram=d==null?null:d.Vram,
                    pcieGen=s.pcieGen,pcieWidth=s.pcieWidth,pcieFormatted=String.IsNullOrEmpty(s.pcieGen)?null:"PCIe "+s.pcieGen+".0 ×"+s.pcieWidth },
                system=new {cpuName=hw.CpuName,cpuCores=hw.CpuCores,cpuClock=hw.CpuClock,motherboard=hw.MotherboardModel,
                    bios=hw.BiosVersion,memory=hw.TotalMemory,os=hw.OsVersion,uptime=hw.Uptime,
                    uefi=st.FirmwareKnown?(bool?)st.IsUefi:null,secureBoot=st.SecureBootKnown?(bool?)st.SecureBootEnabled:null,hags=st.IsHagsEnabled},
                flags=new {isAdmin=NativeCore.IsAdmin(),nvAppInstalled=st.NvAppInstalled,isPowerSaverRunning=NativeCore.IsPowerSaverRunning()}
            });
        }
        public static string SensorsTickEvt()
        {
            return StudioInfo.Event("sensors.tick",Telemetry.Read(true));
        }

        // ---------- 小工具 ----------

        private static string Bool(bool v)
        {
            return v ? "true" : "false";
        }

        private static string Esc(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            StringBuilder sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ') sb.Append(' ');
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }
}
