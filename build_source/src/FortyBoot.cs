using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;

namespace CMP90HXToolbox
{
    // 仅在本机 Windows 引导所在 GPT 分区上使用一份固定镜像。
    // 不替换 bootmgfw.efi / bootx64.efi，不改 BootOrder，也不接收外部路径。
    internal static class FortyBoot
    {
        internal const string Digest="D38EFFEE0A36E674778C3251F19492B3DFCB5D08E06911FE421BB06A6620E8F0";
        // 旧固件只可识别及撤销，不再允许作为新安排执行。
        internal const string PreviousDigest="AE14253106C704A6F467ED147AAFD52DA20021B42DEFDAB4F10704C90362F055";
        internal const string LegacyDigest="6971F41079FCB76D48E0C48261BB4240D07F789F9165B116505215916CDFA16B";
        internal const string ImagePath=@"\EFI\HXStudio40\40HXUNLK.EFI";
        internal const string WindowsPath=@"\EFI\Microsoft\Boot\bootmgfw.efi";
        internal const ushort FirstSlot=0x4A40,LastSlot=0x4A4F;
        internal static bool Candidate(ushort? slot) {
            return slot>=FirstSlot && slot<=LastSlot;
        }
        internal static bool Listed(byte[] order,ushort slot) {
            for(int i=0;i<order.Length;i+=2)
                if(BitConverter.ToUInt16(order,i)==slot) return true;
            return false;
        }
        // 固件可能把曾用过的 Boot#### 收入 BootOrder。先找完全匹配的旧项，
        // 再选没有任何引用的空编号。任何外部引用或不完整匹配都不能冒充本工具。
        internal static ushort SelectSlot(byte[] order,ushort? next,ushort? current,byte[] expected,Func<ushort,byte[]> read) {
            Require(order!=null && order.Length>=2 && order.Length%2==0 && order.Length<=512,"无法核对默认启动顺序。");
            ushort? owned=null,free=null;
            for(ushort slot=FirstSlot;slot<=LastSlot;slot++) {
                byte[] actual=read(slot);
                if(Ours(actual,expected)) {
                    Require(!owned.HasValue,"发现多个相同的 40HX 启动项，无法确认唯一归属。");
                    Require(slot!=BitConverter.ToUInt16(order,0),"40HX 已是默认启动项，无法按单次模式安排。请先核对 Windows Boot Manager。");
                    owned=slot;
                } else if(actual==null) {
                    if(!free.HasValue && !Listed(order,slot) && next!=slot && current!=slot) free=slot;
                } else {
                    Require(!ReferencesImage(actual),"已有不同的启动项指向工具箱固件，无法确认归属。");
                }
            }
            Require(owned.HasValue || free.HasValue,"40HX 备用启动编号均被占用，已保留现有启动项。");
            return owned ?? free.Value;
        }
        internal static bool ReferencesImage(byte[] option) {
            if(option==null) return false;
            return Encoding.Unicode.GetString(option).IndexOf(ImagePath,StringComparison.OrdinalIgnoreCase)>=0 ||
                (option.Length>1 && Encoding.Unicode.GetString(option,1,option.Length-1).IndexOf(ImagePath,StringComparison.OrdinalIgnoreCase)>=0);
        }
        internal const string Label="HX Studio - CMP 40HX (once)";

        internal static bool ValidImage(byte[] data)
        {
            return Matches(data,431104,Digest);
        }
        internal static bool Matches(byte[] data,int length,string digest)
        {
            if(data==null || data.Length!=length) return false;
            using(var sha=SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-","")==digest;
        }

        // 按节点长度解析单一设备路径。只返回核验过的 HD 节点，忽略可选参数，
        // 不把主板总线前缀、外部文件路径或附加参数复制到单次启动项。
        internal static byte[] WindowsDisk(byte[] option)
        {
            if(option==null) throw new InvalidDataException("启动项不存在。");
            if(option.Length<8 || option.Length>65536) throw new InvalidDataException("启动项长度异常。");
            if((BitConverter.ToUInt32(option,0)&0x1f01)!=1) throw new InvalidDataException("启动项未启用或不是引导项。");
            int n=BitConverter.ToUInt16(option,4),p=6;
            while(p+2<=option.Length && BitConverter.ToUInt16(option,p)!=0) p+=2;
            p+=2;
            if(n<4 || p+n>option.Length) throw new InvalidDataException("启动项描述或设备路径不完整。");
            int end=p+n;
            byte[] hd=null;
            var path=new StringBuilder();
            while(p+4<=end) {
                int type=option[p],sub=option[p+1],size=BitConverter.ToUInt16(option,p+2);
                if(size<4 || size>end-p) throw new InvalidDataException("设备路径节点长度异常。");
                if(type==0x7f) {
                    if(sub!=0xff || size!=4 || p+size!=end) throw new InvalidDataException("存在多条设备路径或结束节点异常。");
                    if(hd==null) throw new InvalidDataException("启动项未提供 GPT 分区标识。");
                    if(!String.Equals(path.ToString(),WindowsPath,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("启动文件不是标准 Windows Boot Manager。");
                    return hd;
                }
                if(hd==null && type>=1 && type<=3) {
                    // PCI / ACPI / SATA / NVMe 等前缀不用于推断分区身份。
                    if(size==4 || (type==1 && sub==1 && size!=6) || (type==2 && sub==1 && size!=12) ||
                        (type==3 && sub==0x12 && size!=10) || (type==3 && sub==0x17 && size!=16))
                        throw new InvalidDataException("硬件设备路径长度异常。");
                } else if(type==4 && sub==1 && hd==null) {
                    if(size!=42 || option[p+40]!=2 || option[p+41]!=2)
                        throw new InvalidDataException("启动分区不是带 GUID 的 GPT 分区。");
                    hd=option.Skip(p).Take(42).ToArray();
                    if(BitConverter.ToUInt32(hd,4)==0 || BitConverter.ToUInt64(hd,8)==0 ||
                       BitConverter.ToUInt64(hd,16)==0 || DiskId(hd)==Guid.Empty)
                        throw new InvalidDataException("GPT 分区标识或位置缺失。");
                } else if(type==4 && sub==4 && hd!=null) {
                    if(size<8 || size%2!=0 || BitConverter.ToUInt16(option,p+size-2)!=0)
                        throw new InvalidDataException("启动文件路径格式异常。");
                    string part=Encoding.Unicode.GetString(option,p+4,size-6);
                    if(part.IndexOf('\0')>=0) throw new InvalidDataException("启动文件路径包含空字符。");
                    if(path.Length>0) {
                        bool left=path[path.Length-1]=='\\',right=part[0]=='\\';
                        if(left && right) part=part.Substring(1);
                        if(!left && !right) path.Append('\\');
                    }
                    path.Append(part);
                } else throw new InvalidDataException("设备路径缺少 GPT 分区或含有不支持的节点。");
                p+=size;
            }
            throw new InvalidDataException("设备路径缺少结束节点。");
        }

        internal sealed class Manager {
            internal ushort Id;
            internal byte[] Disk,Raw;
            internal string Name { get {return "Boot"+Id.ToString("X4");} }
        }
        internal static Manager ResolveManager(byte[] order,ushort? current,Guid esp,Func<ushort,byte[]> read)
        {
            Require(order!=null && order.Length>=2 && order.Length%2==0 && order.Length<=512,"无法核对主板启动列表。");
            Require(esp!=Guid.Empty,"Windows 未报告有效的 EFI 系统分区标识。");
            Manager match=null;
            string reason=null;
            bool otherDisk=false;
            // 遍历 BootOrder，补查未列在其中的 BootCurrent。名称不参与身份判断。
            int count=order.Length/2;
            bool extra=current.HasValue && !Listed(order,current.Value);
            for(int i=0;i<count+(extra?1:0);i++) {
                ushort id=i<count ? BitConverter.ToUInt16(order,i*2) : current.Value;
                byte[] raw=read(id),disk;
                try { disk=WindowsDisk(raw); }
                catch(InvalidDataException ex) {
                    if(id==current) reason="当前 Boot"+id.ToString("X4")+" "+ex.Message;
                    continue;
                }
                if(DiskId(disk)!=esp) {
                    otherDisk=true;
                    if(id==current) reason="当前 Windows 启动项与系统 EFI 分区标识不一致。";
                    continue;
                }
                if(match!=null) Require(match.Disk.SequenceEqual(disk),"同一 EFI 分区的启动项位置不一致，请核对磁盘配置。");
                if(match==null || id==current) match=new Manager{Id=id,Disk=disk,Raw=raw};
            }
            Require(match!=null,reason ?? (otherDisk ? "仅找到其他磁盘的 Windows 引导，未匹配当前系统 EFI 分区。" :
                "启动列表中没有可核对的 Windows Boot Manager，请检查 UEFI 启动项。"));
            return match;
        }
        internal static void CheckCurrent(Manager manager,ushort? current,ushort slot,byte[] actual,byte[] expected) {
            Require(current.HasValue,"主板未提供 BootCurrent，无法确认本次启动来源。");
            if(current==slot && Ours(actual,expected)) return;
            Require(current==manager.Id,"当前 Boot"+current.Value.ToString("X4")+" 与系统 EFI 分区匹配的 Windows 引导 "+
                manager.Name+" 不同，请确认是否通过第三方引导启动。");
        }
        internal static Guid DiskId(byte[] disk) { return new Guid(disk.Skip(24).Take(16).ToArray()); }

        internal static byte[] Option(byte[] disk)
        {
            if(disk==null || disk.Length!=42) throw new InvalidDataException("分区信息不完整");
            byte[] path=Encoding.Unicode.GetBytes(ImagePath+"\0");
            using(var buf=new MemoryStream())
            using(var w=new BinaryWriter(buf)) {
                w.Write(1u);
                w.Write((ushort)(disk.Length+4+path.Length+4));
                w.Write(Encoding.Unicode.GetBytes(Label+"\0"));
                w.Write(disk);
                w.Write((byte)4); w.Write((byte)4); w.Write((ushort)(4+path.Length));
                w.Write(path); w.Write(0x0004ff7fu);
                return buf.ToArray();
            }
        }

        // EFI 变量和磁盘操作分离，模拟测试不需要管理员权限。
        internal interface Target {
            ushort Slot {get;}
            bool Registered {get;}
            byte[] Entry();
            ushort? Next();
            void AddEntry();
            void Schedule();
            void Cancel();
            void DropEntry();
            bool HasImage();
            void CreateImage();
            void DeleteImage();
            void CheckOrder();
        }

        internal static void Require(bool ok,string message)
        {
            if(!ok) throw new InvalidOperationException(message);
        }
        internal static bool Ours(byte[] actual,byte[] expected) {
            return actual!=null && actual.SequenceEqual(expected);
        }
        internal static void Install(Target t,byte[] expected)
        {
            t.CheckOrder();
            Require(t.Next()==null,"已有下次启动安排，不能覆盖。");
            byte[] existing=t.Entry();
            Require(existing==null || Ours(existing,expected),"固件编号有冲突，不能覆盖。");
            Require(!t.Registered || Ours(existing,expected),"不能使用已登记的空编号。");
            bool hadFile=t.HasImage(),adding=false,scheduling=false,madeFile=false;
            try {
                if(!hadFile) { t.CreateImage(); madeFile=true; }
                Require(t.HasImage(),"写入后固件校验失败。");
                t.CheckOrder();
                if(existing==null) {
                    Require(t.Entry()==null,"引导项已变化。");
                    adding=true;
                    t.AddEntry();
                }
                Require(Ours(t.Entry(),expected) && t.HasImage(),"引导项或镜像回读不符。");
                t.CheckOrder();
                Require(t.Next()==null,"下次启动项已变化。");
                scheduling=true;
                t.Schedule();
                Require(t.Next()==t.Slot && Ours(t.Entry(),expected) && t.HasImage(),"下次启动未通过回读。");
                t.CheckOrder();
            } catch(Exception error) {
                try {
                    if(scheduling && t.Next()==t.Slot) {
                        Require(Ours(t.Entry(),expected),"引导项已变化。");
                        t.Cancel();
                    }
                    Require(t.Next()!=t.Slot,"下次启动仍有安排。");
                    t.CheckOrder();
                    if(adding && t.Entry()!=null) {
                        Require(Ours(t.Entry(),expected),"检测到其他启动项。");
                        t.DropEntry();
                        Require(t.Entry()==null,"仍有残留启动项。");
                    }
                    if(madeFile && existing==null && t.HasImage()) t.DeleteImage();
                } catch(Exception undo) {
                    throw new IOException(error.Message+" 自动撤销未完成，请在关机前检查 40HX 状态。"+undo.Message);
                }
                throw;
            }
        }
        internal static void Remove(Target t,byte[] expected)
        {
            t.CheckOrder();
            var entry=t.Entry();
            Require(entry==null || Ours(entry,expected),"编号已被其他启动项使用，未清理。");
            if(t.Next()==t.Slot) {
                Require(Ours(entry,expected),"无法确认下次启动项的归属，未修改。");
                t.Cancel();
                Require(t.Next()!=t.Slot,"撤销下次启动失败。");
            }
            if(t.Registered) Require(Ours(entry,expected),"登记的启动项已发生变化。");
            if(entry!=null && !t.Registered) {
                t.CheckOrder();
                Require(t.Next()!=t.Slot && Ours(t.Entry(),expected),"启动项已变化，停止清理。");
                t.DropEntry();
                Require(t.Entry()==null,"无法移除本工具的 40HX 启动项。");
            }
            t.CheckOrder();
            Require(t.Next()!=t.Slot && (t.Registered ? Ours(t.Entry(),expected) : t.Entry()==null),"引导状态已变化，保留固件。");
            if(t.HasImage()) t.DeleteImage();
            Require(!t.HasImage(),"40HX 文件没有完全移除。");
        }

        internal static string DeviceIssue(Device[] list,out Device card)
        {
            var candidates=list.Where(x=>x.Model!=null && x.Model.ModelName=="CMP 40HX").ToArray();
            card=candidates.Length==1 ? candidates[0] : null;
            if(candidates.Length==0) return "未发现 CMP 40HX";
            if(card==null) return "发现多张 CMP 40HX，无法唯一定位目标。";
            if(!card.Supported || card.Virtual) return "无法确认 CMP 40HX 驱动状态，请检查设备管理器中的显示适配器。";
            if(String.IsNullOrEmpty(card.Bus)) return "无法核对 CMP 40HX 的 PCI 总线地址，请检查设备连接。";
            if(String.IsNullOrEmpty(card.Uuid)) return "无法通过 NVML 读取 CMP 40HX 的 UUID，请检查 NVIDIA 驱动。";
            if(list.Any(x=>x.Model!=null && x.Model.ModelName=="CMP 90HX"))
                return "40HX 和 90HX 同时在场，固件无法保证只作用于 40HX。";
            return "";
        }

        internal static string CheckVbios(string version)
        {
            if(String.IsNullOrWhiteSpace(version)) return "无法读取 40HX 的 VBIOS 版本。";
            // 上游 v3.1.0 实测包括 90.06.67.00.06，版本字符串不能证明存在写保护。
            if(!System.Text.RegularExpressions.Regex.IsMatch(version,@"\A[0-9A-Fa-f]{2}(\.[0-9A-Fa-f]{2}){4}\z"))
                return "40HX 的 VBIOS 版本格式异常，请检查 NVIDIA 驱动。";
            return "";
        }
    }
}
