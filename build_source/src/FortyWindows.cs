using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace CMP90HXToolbox
{
    // Windows 平台适配层。只读取标准 Windows 启动分区，不支持任意映像、命令或分区。
    internal sealed class FortyWindows : FortyBoot.Target
    {
        const string Uefi="{8BE4DF61-93CA-11D2-AA0D-00E098032B8C}";
        public ushort Slot { get; private set; }
        public bool Registered { get; private set; }
        string EntryName { get { return "Boot"+Slot.ToString("X4"); } }
        static byte[] ReadOption(ushort id) { return Read("Boot"+id.ToString("X4")); }
        readonly byte[] disk,entry,order;
        readonly FortyBoot.Manager manager;
        readonly ushort? bootCurrent;
        static readonly Guid EspType=new Guid("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
        string drive;
        bool removing;
        internal sealed class Report {
            public string result {get;set;}
            public string reason {get;set;}
            public string deviceKey {get;set;}
            public string version {get;set;}
            public bool pending {get;set;}
            public bool registered {get;set;}
            public string bootKey {get;set;}
            public string bootName {get;set;}
            public bool knownEntry {get;set;}
            public bool canRemove {get;set;}
            public bool canInstall {get;set;}
            public bool canTrain {get;set;}
            public FortyTools.Link link {get;set;}
        }

        // 在单独的线程令牌上申请 Windows 固件环境权限，退出后立即释放。
        [StructLayout(LayoutKind.Sequential)]
        struct Privileges { internal uint Count,Low,High,Attributes; }
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentThread();
        [DllImport("advapi32.dll",SetLastError=true)] static extern bool OpenThreadToken(IntPtr thread,uint access,bool self,out IntPtr h);
        [DllImport("advapi32.dll",SetLastError=true)] static extern bool ImpersonateSelf(int level);
        [DllImport("advapi32.dll",SetLastError=true)] static extern bool RevertToSelf();
        [DllImport("advapi32.dll",SetLastError=true,CharSet=CharSet.Unicode)] static extern bool LookupPrivilegeValue(string sys,string name,out long id);
        [DllImport("advapi32.dll",SetLastError=true)] static extern bool AdjustTokenPrivileges(IntPtr token,bool all,ref Privileges state,uint size,IntPtr previous,IntPtr required);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern uint GetFirmwareEnvironmentVariable(string name,string guid,byte[] data,uint len);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool SetFirmwareEnvironmentVariable(string name,string guid,byte[] data,uint len);
        [DllImport("kernel32.dll",SetLastError=true)] static extern bool GetFirmwareType(out uint kind);
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern SafeFileHandle CreateFile(string file,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
        [DllImport("kernel32.dll",SetLastError=true)] static extern bool DeviceIoControl(SafeFileHandle h,uint code,IntPtr input,uint size,byte[] output,uint capacity,out uint count,IntPtr overlapped);
        static void Check(bool ok,string why) { FortyBoot.Require(ok,why); }
        static T Firmware<T>(Func<T> action)
        {
            uint type;
            Check(!StudioInfo.Preview && GetFirmwareType(out type) && type==2,"仅正式版 Windows UEFI 环境支持此操作。");
            using(var identity=WindowsIdentity.GetCurrent())
                Check(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),"缺少管理员权限。");
            Check(ImpersonateSelf(2),"无法建立临时固件访问上下文。");
            IntPtr h=IntPtr.Zero;
            try {
                long luid;
                Check(OpenThreadToken(GetCurrentThread(),0x28,true,out h),"无法核对固件访问权限。");
                Check(LookupPrivilegeValue(null,"SeSystemEnvironmentPrivilege",out luid),"系统不支持固件环境查询。");
                var p=new Privileges {Count=1,Low=(uint)luid,High=(uint)(luid>>32),Attributes=2};
                Check(AdjustTokenPrivileges(h,false,ref p,0,IntPtr.Zero,IntPtr.Zero) && Marshal.GetLastWin32Error()==0,
                    "没有系统固件环境访问权限。");
                return action();
            } finally {
                if(h!=IntPtr.Zero) CloseHandle(h);
                if(!RevertToSelf()) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        static byte[] Read(string name)
        {
            var bytes=new byte[65536];
            uint n=GetFirmwareEnvironmentVariable(name,Uefi,bytes,(uint)bytes.Length);
            if(n>0) return bytes.Take((int)n).ToArray();
            int error=Marshal.GetLastWin32Error();
            if(error==203) return null; // ERROR_ENVVAR_NOT_FOUND
            throw new IOException("读取 "+name+" 失败，Windows 错误 "+error+"。");
        }
        static ushort? Number(string name)
        {
            byte[] b=Read(name);
            if(b==null) return null;
            Check(b.Length==2,name+" 格式异常。");
            return BitConverter.ToUInt16(b,0);
        }
        public byte[] Entry() { return Read(EntryName); }
        public ushort? Next() { return Number("BootNext"); }
        public void CheckOrder()
        {
            var now=Read("BootOrder");
            Check(now!=null && order.SequenceEqual(now),"默认启动顺序已发生变化。");
            Check(Number("BootCurrent")==bootCurrent && FortyBoot.Ours(ReadOption(manager.Id),manager.Raw),
                "本次启动来源或 "+manager.Name+" 内容已变化，请重新检测。");
        }
        public void AddEntry()
        {
            CheckOrder();
            Check(!Registered && Entry()==null && Next()==null && Number("BootCurrent")!=Slot,"启动项已变化。");
            if(!SetFirmwareEnvironmentVariable(EntryName,Uefi,entry,(uint)entry.Length))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"固件拒绝新增 40HX 单次启动项。");
        }
        public void Schedule()
        {
            CheckOrder();
            Check(Next()==null && FortyBoot.Ours(Entry(),entry),"下次启动项已变化。");
            if(!SetFirmwareEnvironmentVariable("BootNext",Uefi,BitConverter.GetBytes(Slot),2))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"主板未接受下次启动请求。");
        }
        public void Cancel()
        {
            Check(Next()==Slot && FortyBoot.Ours(Entry(),entry),"下次启动已不属于 40HX。");
            if(!SetFirmwareEnvironmentVariable("BootNext",Uefi,null,0))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"无法取消 40HX 下次启动。");
        }
        public void DropEntry()
        {
            CheckOrder();
            Check(!Registered && Next()!=Slot && FortyBoot.Ours(Entry(),entry),"40HX 启动项已变化。");
            if(!SetFirmwareEnvironmentVariable(EntryName,Uefi,null,0))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"无法移除 40HX 单次启动项。");
        }

        // 只读查询 Windows 所用的系统 ESP。不能从系统盘盘符、磁盘顺序或启动项名称推断。
        internal static Guid SystemEsp()
        {
            try {
                Guid found=Guid.Empty;
                var ids=new System.Collections.Generic.List<Guid>();
                using(var query=new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage",
                    "SELECT Guid, GptType, IsSystem FROM MSFT_Partition")) {
                    query.Options.Timeout=TimeSpan.FromSeconds(8);
                    using(var rows=query.Get()) foreach(ManagementObject row in rows) using(row) {
                        Guid type,id;
                        if(!Guid.TryParse(row["Guid"] as string,out id) || id==Guid.Empty) continue;
                        ids.Add(id);
                        if(!Object.Equals(row["IsSystem"],true) ||
                            !Guid.TryParse(row["GptType"] as string,out type) || type!=EspType) continue;
                        Check(found==Guid.Empty,"Windows 报告了多个 EFI 系统分区，无法唯一定位。");
                        found=id;
                    }
                }
                Check(found!=Guid.Empty,"Windows 存储服务未找到当前系统使用的 GPT EFI 分区。");
                Check(ids.Count(x=>x==found)==1,"检测到重复的 EFI 分区标识，请核对克隆磁盘。");
                return found;
            } catch(UnauthorizedAccessException) { throw new IOException("无权读取系统分区，请以管理员身份运行正式版。"); }
              catch(ManagementException e) { throw new IOException("系统分区查询失败，请检查 Windows 存储服务（"+e.ErrorCode+"）。"); }
        }
        FortyWindows()
        {
            order=Read("BootOrder");
            Check(order!=null && order.Length>=2 && order.Length%2==0 && order.Length<=512,"无法核对默认启动顺序。");
            bootCurrent=Number("BootCurrent");
            Check(!FortyBoot.ReferencesImage(ReadOption(BitConverter.ToUInt16(order,0))),"40HX 已是默认启动项，请先核对 Windows Boot Manager。");
            manager=FortyBoot.ResolveManager(order,bootCurrent,SystemEsp(),ReadOption);
            disk=manager.Disk;
            entry=FortyBoot.Option(disk);
            Slot=FortyBoot.SelectSlot(order,Next(),bootCurrent,entry,ReadOption);
            Registered=FortyBoot.Listed(order,Slot);
            for(int i=0;i<order.Length;i+=2) {
                ushort id=BitConverter.ToUInt16(order,i);
                if(id!=Slot) Check(!FortyBoot.ReferencesImage(ReadOption(id)),"发现其他启动项引用本工具固件，未更改。");
            }
            var current=Entry();
            Check(FortyBoot.Ours(current,entry) || (!Registered && current==null && Next()!=Slot),"40HX 启动项已变化，请重新查询。");
        }
        // 只比较预检时的快照，网页不能指定写入的编号或路径。
        string BootKey() {
            var actual=Entry();
            Check(actual==null || FortyBoot.Ours(actual,entry),"40HX 启动项已变化，请重新检测。");
            return Devices.Fingerprint(EntryName,Convert.ToBase64String(entry),
                Convert.ToBase64String(order)+"|"+(actual!=null)+"|"+Next()+"|"+bootCurrent+"|"+
                manager.Name+"|"+Convert.ToBase64String(manager.Raw));
        }
        static void CheckEncryption()
        {
            string system=Path.GetPathRoot(Environment.SystemDirectory).TrimEnd('\\');
            var scope=new ManagementScope(@"\\.\root\CIMV2\Security\MicrosoftVolumeEncryption",
                new ConnectionOptions { Authentication=AuthenticationLevel.PacketPrivacy,
                    Impersonation=ImpersonationLevel.Impersonate,Timeout=TimeSpan.FromSeconds(6) });
            using(var q=new ManagementObjectSearcher(scope,
                new ObjectQuery("SELECT * FROM Win32_EncryptableVolume WHERE DriveLetter='"+system+"'"))) {
                q.Options.Timeout=TimeSpan.FromSeconds(6);
                using(var rows=q.Get()) {
                    Check(rows.Count==1,"无法确认系统盘加密状态。");
                    foreach(ManagementObject v in rows) using(v) {
                        using(var args=v.GetMethodParameters("GetConversionStatus")) {
                            args["PrecisionFactor"]=0u;
                            using(var p=v.InvokeMethod("GetProtectionStatus",null,null))
                            using(var c=v.InvokeMethod("GetConversionStatus",args,null)) {
                                Check(p!=null && c!=null && Object.Equals(p["ReturnValue"],0u) && Object.Equals(c["ReturnValue"],0u)
                                      && Object.Equals(p["ProtectionStatus"],0u) && Object.Equals(c["ConversionStatus"],0u),
                                      "系统盘已加密或状态不明确，本工具不会更改 BitLocker。");
                            }
                        }
                    }
                }
            }
        }
        void CheckInstall()
        {
            Check(StudioInfo.FirmwareAvailable("40HX"),"40HX 固件校验失败。");
            Check(Next()==null,"已有其他下次启动安排，不能覆盖。");
            var secure=Read("SecureBoot");
            Check(secure!=null && secure.Length==1 && secure[0]==0,"安全启动已开启或状态未知，不支持该未签名固件。");
            CheckOrder();
            FortyBoot.CheckCurrent(manager,bootCurrent,Slot,Entry(),entry);
            for(int i=0;i<order.Length;i+=2) {
                ushort id=BitConverter.ToUInt16(order,i);
                byte[] raw=ReadOption(id);
                if(id==Slot) {
                    Check(Registered && FortyBoot.Ours(raw,entry),"登记的 40HX 启动项已变化，请重新查询。");
                    continue;
                }
                if(raw==null) continue;
                string other=System.Text.Encoding.Unicode.GetString(raw).ToUpperInvariant();
                Check(!other.Contains("40HX") && !other.Contains("90HX") && !other.Contains("NVPERMISSIVE") &&
                      !other.Contains("WILDCOMPUTE") && !other.Contains("BOOT MANAGER (BACKUP)"),
                      "检测到其他显卡引导项，请先用原工具恢复。");
            }
            try { CheckEncryption(); }
            catch(UnauthorizedAccessException) { throw new IOException("无法读取 BitLocker 状态，请用管理员身份打开正式版。"); }
            catch(ManagementException e) { throw new IOException("无法核对 BitLocker 状态，请检查系统 WMI 服务（"+e.ErrorCode+"）。"); }
        }
        static string InspectDevice(Report r)
        {
            Device card;
            string issue=FortyBoot.DeviceIssue(Devices.Scan(),out card);
            string version=Telemetry.Vbios(card);
            r.result=card==null ? issue : "CMP 40HX · "+(card.Bus??"总线未知")+" · "+(card.Healthy?"驱动正常":"驱动异常")+
                (String.IsNullOrEmpty(version)?"":" · VBIOS "+version);
            if(issue!="") return issue;
            r.deviceKey=card.Key;
            r.link=Telemetry.FortyLink(card);
            return FortyBoot.CheckVbios(version);
        }
        internal static Report Inspect()
        {
            var r=new Report {version=StudioInfo.Export40Version};
            string issue;
            try { issue=InspectDevice(r); }
            catch(Exception e) { issue="设备识别失败。"+e.Message; r.result=issue; }
            r.reason=issue;
            if(StudioInfo.Preview) { r.reason="预览版只查询设备。";return r; }
            try {
                Firmware(delegate {
                    var t=new FortyWindows();
                    r.registered=t.Registered;
                    r.bootName=t.EntryName;
                    r.bootKey=t.BootKey();
                    r.knownEntry=FortyBoot.Ours(t.Entry(),t.entry);
                    r.pending=t.Next()==t.Slot;
                    r.canTrain=t.Next()==null && issue=="";
                    r.canRemove=r.knownEntry || (r.deviceKey!=null && !r.pending);
                    if(r.pending) r.reason="已安排下次启动。请保存工作并完整关机再开机，实际效果需另行验证。";
                    else if(issue=="") {
                        t.CheckInstall();
                        r.canInstall=true;
                        r.reason="Windows 引导 "+t.manager.Name+" 已匹配系统 EFI 分区。"+(t.Registered ? "已核对并复用 "+t.EntryName+"，保留主板启动列表。" :
                            "单次启动将使用 "+t.EntryName+"。")+"请先备份并确认已启用 Above 4G Decoding。";
                    }
                    return true;
                });
            } catch(Exception e) {
                if(issue=="") r.reason=e.Message;
                if(r.knownEntry) r.canRemove=true;
            }
            return r;
        }
        internal static void RequireNoPending40()
        {
            Firmware(delegate {
                var t=new FortyWindows();
                Check(t.Next()==null,"请先完成或撤销已有的下次启动安排。");
                return true;
            });
        }
        internal static void Guard90()
        {
            Firmware(delegate {
                ushort? next=Number("BootNext");
                if(FortyBoot.Candidate(next)) {
                    var option=ReadOption(next.Value);
                    Check(option!=null && !FortyBoot.ReferencesImage(option),"请先核对或撤销 40HX 下次启动安排。");
                }
                return true;
            });
        }

        // 只在明确确认后临时挂载 Windows 系统 ESP，再用 GPT 类型及分区 GUID 二次匹配。
        // IOCTL_DISK_GET_PARTITION_INFO_EX 仅读取内核报告的分区信息。
        static Guid PartitionId(string letter)
        {
            using(var h=CreateFile(@"\\.\"+letter,0,7,IntPtr.Zero,3,0,IntPtr.Zero)) {
                uint n;
                var bytes=new byte[256];
                if(h.IsInvalid || !DeviceIoControl(h,0x70048,IntPtr.Zero,0,bytes,(uint)bytes.Length,out n,IntPtr.Zero)
                   || n<64 || BitConverter.ToUInt32(bytes,0)!=1 ||
                   new Guid(bytes.Skip(32).Take(16).ToArray())!=EspType)
                    throw new IOException("挂载的分区不是可核对的 GPT 系统分区。");
                return new Guid(bytes.Skip(48).Take(16).ToArray());
            }
        }
        static bool MountCommand(string letter,bool attach)
        {
            string exe=Path.Combine(Environment.SystemDirectory,"mountvol.exe");
            using(var p=Process.Start(new ProcessStartInfo(exe,letter+@"\ "+(attach?"/S":"/D")){
                WorkingDirectory=Environment.SystemDirectory,UseShellExecute=false,CreateNoWindow=true
            })) {
                if(!p.WaitForExit(15000)) {
                    try { p.Kill(); } catch(InvalidOperationException) {}
                    throw new IOException("系统分区挂载工具超时，请检查 "+letter+" 的挂载状态。");
                }
                return p.ExitCode==0;
            }
        }
        void VerifyDrive()
        {
            Check(drive!=null && PartitionId(drive)==FortyBoot.DiskId(disk) &&
                File.Exists(drive+FortyBoot.WindowsPath),"系统分区与 Windows 启动项不匹配。");
        }
        static bool Exists(string file)
        {
            try {
                var attr=File.GetAttributes(file);
                Check((attr&FileAttributes.ReparsePoint)==0,"拒绝使用转接路径。");
                return true;
            } catch(FileNotFoundException) {return false;}
              catch(DirectoryNotFoundException) {return false;}
        }
        public bool HasImage()
        {
            VerifyDrive();
            string file=drive+FortyBoot.ImagePath;
            if(!Exists(Path.GetDirectoryName(file))) return false;
            if(!Exists(file)) return false;
            long length=new FileInfo(file).Length;
            if((length==585184 && FortyBoot.Matches(File.ReadAllBytes(file),585184,FortyBoot.LegacyDigest)) ||
               (length==434176 && FortyBoot.Matches(File.ReadAllBytes(file),434176,FortyBoot.PreviousDigest))) {
                Check(removing,"检测到已部署的 "+(length==434176?"v3.0.0":"v2.5.1")+"，请先点「撤销与清理」，再安排 v3.1.0。");
                return true;
            }
            Check(length==431104 && FortyBoot.ValidImage(File.ReadAllBytes(file)),
                "专属目录内已有不同文件，保留原件并停止操作。");
            return true;
        }
        public void CreateImage()
        {
            VerifyDrive();
            var data=StudioInfo.Firmware40();
            string file=drive+FortyBoot.ImagePath;
            string dir=Path.GetDirectoryName(file);
            if(!Exists(dir)) Directory.CreateDirectory(dir);
            Check(Directory.GetFileSystemEntries(dir).Length==0,"专属目录已有其他内容，未覆盖。");
            string tmp=Path.Combine(dir,Guid.NewGuid().ToString("N")+".part");
            using(var output=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)) {
                try { output.Write(data,0,data.Length); output.Flush(true); }
                catch { output.Close(); File.Delete(tmp); throw; }
            }
            try {
                VerifyDrive();
                Check(FortyBoot.ValidImage(File.ReadAllBytes(tmp)),"临时文件校验失败。");
                File.Move(tmp,file);
            } finally { if(File.Exists(tmp)) File.Delete(tmp); }
        }
        public void DeleteImage()
        {
            if(!HasImage()) return;
            string path=drive+FortyBoot.ImagePath;
            File.Delete(path);
            string dir=Path.GetDirectoryName(path);
            if(Directory.GetFileSystemEntries(dir).Length==0) Directory.Delete(dir,false);
        }
        string ChangeMounted(bool remove,string deviceKey)
        {
            string[] used=Environment.GetLogicalDrives();
            string letter="ZYXWVUTSRQP".Select(x=>x+":").FirstOrDefault(x=>!used.Contains(x+@"\",StringComparer.OrdinalIgnoreCase));
            Check(letter!=null && MountCommand(letter,true),"系统分区无法临时挂载，未写入。");
            drive=letter;
            try {
                VerifyDrive();
                CheckOrder();
                if(remove) {
                    removing=true;
                    HasImage(); // 清理前核对文件，避免先撤销引导再发现未知固件。
                    FortyBoot.Remove(this,entry);
                    return Registered ? "已清理单次安排和固件。主板列表中的 "+EntryName+" 已保留，未更改启动顺序。" :
                        "40HX 下次启动安排和本工具的 EFI 文件已清理。";
                }
                Check(!Exists(drive+@"\EFI\40HX\40HXUNLK.EFI") && !Exists(drive+@"\EFI\Boot\bootx64.efi.40hx.bak")
                    && !Exists(drive+@"\EFI\Boot\bootx64.efi.90hx.bak"),"发现其他版本的显卡引导文件，未覆盖。");
                Check(!Exists(drive+@"\EFI\40HX\REBAR.CFG") && !Exists(drive+@"\EFI\40HX\GEN3.CFG"),
                    "检测到其他工具的 ReBAR 或 Gen3 策略，请先用原工具恢复默认设置。");
                var r=new Report();
                string issue=InspectDevice(r);
                Check(issue=="" && r.deviceKey==deviceKey,"显卡已变化或状态异常，请重新检测。");
                CheckInstall();
                FortyBoot.Install(this,entry);
                return "已安排 v3.1.0 单次启动。请完整关机再开机，再回到本页检查链路和算力。";
            } finally {
                if(!MountCommand(letter,false))
                    throw new IOException("临时挂载 "+letter+" 未解除，请先复查引导状态，勿重复写入。");
                drive=null;
            }
        }
        internal static string Change(bool remove,string deviceKey,string bootKey)
        {
            if(!remove) {
                var r=new Report();
                string issue=InspectDevice(r);
                Check(issue=="",issue);
                Check(!String.IsNullOrWhiteSpace(deviceKey) && r.deviceKey==deviceKey,"显卡已变化，请重新检测。");
            }
            return Firmware(delegate {
                var t=new FortyWindows();
                Check(t.BootKey()==bootKey,"启动项或启动顺序已变化，请重新检测并确认。");
                if(!remove) t.CheckInstall();
                return t.ChangeMounted(remove,deviceKey);
            });
        }
    }
}
