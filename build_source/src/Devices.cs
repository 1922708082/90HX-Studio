using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace CMP90HXToolbox
{
    // 列表序号仅供显示。每次写操作都重新枚举在场设备并核对身份。
    internal sealed class Device
    {
        internal string Key, Uuid, Instance, Subkey, Name, Driver, Bus, HardwareId;
        internal NativeCore.CmpModelDef Model;
        internal bool Virtual, Healthy;
        internal int Slot;
        internal bool Supported { get { return Model != null && Healthy && !String.IsNullOrEmpty(Subkey); } }
        internal bool Renamed { get { return Model != null && Name.IndexOf(Model.ModelName, StringComparison.OrdinalIgnoreCase)<0; } }
        internal string Vram { get { return Telemetry.MemoryText(Bus); } }
        internal object View()
        {
            return new { key=Key,slot=Slot,currentDesc=Name,bus=Bus,deviceId=HardwareId,
                supported=Supported,detectedModel=Model!=null ? Model.ModelName : Virtual ? "虚拟显示" : "显示适配器",
                targetName=Model==null ? null : Model.TargetGeForce,chip=Model==null ? null : Model.ChipName,
                vram=Vram,isSpoofed=Renamed,healthy=Healthy };
        }
    }

    internal static class Devices
    {
        internal const string Root=@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        [StructLayout(LayoutKind.Sequential)]
        private struct Info { internal int Size; internal Guid Class; internal uint Node; internal IntPtr Reserved; }
        [DllImport("setupapi.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid cls,string enumerator,IntPtr parent,uint flags);
        [DllImport("setupapi.dll",SetLastError=true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr set,uint index,ref Info dev);
        [DllImport("setupapi.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        private static extern bool SetupDiGetDeviceInstanceId(IntPtr set,ref Info dev,StringBuilder text,int size,IntPtr needed);
        [DllImport("setupapi.dll",CharSet=CharSet.Unicode)]
        private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set,ref Info dev,int prop,IntPtr kind,byte[] buffer,int size,IntPtr needed);
        [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("cfgmgr32.dll")] private static extern int CM_Get_DevNode_Status(out uint status,out uint problem,uint node,uint flags);
        private static byte[] Property(IntPtr set,Info dev,int property)
        {
            byte[] b=new byte[4096];
            return SetupDiGetDeviceRegistryProperty(set,ref dev,property,IntPtr.Zero,b,b.Length,IntPtr.Zero) ? b : null;
        }
        private static string Text(IntPtr set,Info dev,int prop)
        {
            var buf=Property(set,dev,prop);
            return buf==null ? "" : Encoding.Unicode.GetString(buf).Split('\0')[0];
        }
        internal static NativeCore.CmpModelDef Match(string id)
        {
            var m=Regex.Match(id ?? "",@"^PCI\\VEN_10DE&DEV_([0-9A-F]{4})(?:&|\\|$)",RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            return NativeCore.SupportedCmpModels.Find(x=>Array.IndexOf(x.MatchDevIds,m.Groups[1].Value.ToUpperInvariant())>=0);
        }
        internal static string Fingerprint(string instance,string bus,string driver)
        {
            using(var sha=SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(instance+"|"+bus+"|"+driver))).Replace("-","");
        }
        internal static Device[] Scan()
        {
            Guid cls=new Guid("4d36e968-e325-11ce-bfc1-08002be10318");
            IntPtr set=SetupDiGetClassDevs(ref cls,null,IntPtr.Zero,2);
            if(set==new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var list=new List<Device>();
            try {
                Info d=new Info {Size=Marshal.SizeOf(typeof(Info))};
                for(uint i=0;;i++){
                    if(!SetupDiEnumDeviceInfo(set,i,ref d)) {
                        int error=Marshal.GetLastWin32Error();
                        if(error!=259) throw new Win32Exception(error);
                        break;
                    }
                    var s=new StringBuilder(1024);
                    if(!SetupDiGetDeviceInstanceId(set,ref d,s,s.Capacity,IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    string id=s.ToString().ToUpperInvariant();
                    string sub=Text(set,d,9);
                    string prefix=cls.ToString("B")+"\\";
                    sub=sub.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) ? sub.Substring(prefix.Length) : "";
                    if(!Regex.IsMatch(sub,@"^\d{4}$")) sub="";
                    string name=Text(set,d,0),driver="",bus=null;
                    if(sub.Length>0) using(var k=Registry.LocalMachine.OpenSubKey(Root+"\\"+sub)) if(k!=null) {
                        name=Convert.ToString(k.GetValue("DriverDesc",name));
                        driver=Convert.ToString(k.GetValue("DriverVersion",""));
                    }
                    byte[] busNo=Property(set,d,21),address=Property(set,d,28);
                    if(id.StartsWith("PCI\\") && busNo!=null && address!=null) {
                        uint b=BitConverter.ToUInt32(busNo,0),a=BitConverter.ToUInt32(address,0);
                        if(b<=255 && (a>>16)<=31 && (a&65535)<=7) bus=String.Format("0000:{0:X2}:{1:X2}.{2}",b,a>>16,a&65535);
                    }
                    uint status,problem;
                    bool healthy=CM_Get_DevNode_Status(out status,out problem,d.Node,0)==0 && problem==0 && (status&8)!=0;
                    string uuid=id.StartsWith(@"PCI\VEN_10DE") ? Telemetry.Identify(bus) : "";
                    var item=new Device { Instance=id,Name=name,Driver=driver,HardwareId=Text(set,d,1),Subkey=sub,
                        Uuid=uuid,Key=Fingerprint(id,bus,driver+"|"+uuid),Virtual=id.StartsWith("ROOT\\")||id.StartsWith("SWD\\"),Bus=bus,
                        Model=Match(id),Slot=list.Count,Healthy=healthy };
                    if(item.Model!=null && Match(item.HardwareId)!=item.Model) item.Model=null;
                    list.Add(item);
                }
                return list.ToArray();
            } finally { SetupDiDestroyDeviceInfoList(set); }
        }
        private static readonly object gate=new object();
        private static Device[] all;
        private static string selected;
        private static int generation;
        internal static int Generation { get { lock(gate) return generation; } }
        internal static Device[] All { get { lock(gate) { if(all==null) Refresh(null); return all; } } }
        internal static Device Current { get { lock(gate) return All.FirstOrDefault(x=>x.Key==selected); } }
        internal static void Refresh(string key)
        {
            var devices=Scan();
            lock(gate) {
                Device pick=devices.FirstOrDefault(x=>x.Key==(key??selected));
                if(key!=null && pick==null) throw new InvalidOperationException("设备已变更，请重新扫描");
                if(pick==null) pick=devices.OrderByDescending(x=>x.Supported?3:x.Instance.StartsWith("PCI\\VEN_10DE")?2:!x.Virtual?1:0).FirstOrDefault();
                selected=pick==null?null:pick.Key; all=devices;generation++;
            }
        }
        internal static bool OneModel(string name)
        {
            Device[] matches=Scan().Where(x=>x.Model!=null && x.Model.ModelName==name).ToArray();
            return matches.Length==1 && matches[0].Supported;
        }
        internal static List<NativeCore.InstalledMiningGpu> Mining()
        {
            return All.Where(x=>x.Supported).Select(x=>new NativeCore.InstalledMiningGpu {
                SlotIndex=x.Slot,ClassSubKey=x.Subkey,DevInstanceId=x.Instance,CurrentDesc=x.Name,DetectedModel=x.Model.ModelName,
                ChipArchitecture=x.Model.ChipName,VramCapacity=x.Vram,TargetGeForceName=x.Model.TargetGeForce,IsSpoofed=x.Renamed
            }).ToList();
        }
        internal static bool Rename(string key,string target,Action<string,bool> log)
        {
            Device expected=All.SingleOrDefault(x=>x.Key==key && x.Supported);
            Device current=Scan().SingleOrDefault(x=>x.Key==key && x.Supported);
            if(expected==null || current==null || current.Subkey!=expected.Subkey || expected.Model!=current.Model)
                throw new InvalidOperationException("显卡身份已变化，请重新检测");
            if(target!=null && !SpoofCatalog.All().Any(g=>g.Chip==current.Model.ChipName && g.Models.Contains(target)))
                throw new ArgumentException("目标与显卡架构不匹配");
            string name=target??("NVIDIA "+current.Model.ModelName);
            using(var k=Registry.LocalMachine.OpenSubKey(Root+"\\"+current.Subkey,true)) {
                if(k==null || Match(Convert.ToString(k.GetValue("MatchingDeviceId")))!=current.Model ||
                    (string)k.GetValue("DriverDesc")!=current.Name) throw new InvalidOperationException("驱动项无法验证，已停止");
                string[] names={"DriverDesc","HardwareInformation.AdapterString","HardwareInformation.ChipType"};
                var originals=names.Select(n=>k.GetValue(n)).ToArray();
                if(originals.Any(v=>v!=null && !(v is string))) throw new InvalidOperationException("原有描述格式未知");
                int changed=0;
                try {
                    foreach(string n in names) {
                        k.SetValue(n,name,RegistryValueKind.String); changed++;
                        if((string)k.GetValue(n)!=name) throw new InvalidOperationException("驱动拒绝更新");
                    }
                } catch {
                    for(int i=0;i<changed;i++) {
                        if(originals[i]==null) k.DeleteValue(names[i],false);
                        else k.SetValue(names[i],originals[i],RegistryValueKind.String);
                    }
                    throw;
                }
            }
            log("已核实驱动显示名 "+name+" · "+current.Bus,false);
            Refresh(null);
            return true;
        }
    }
}
