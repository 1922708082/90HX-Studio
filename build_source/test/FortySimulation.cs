// 独立编译纯逻辑和内存替身。此测试进程不链接 Windows 平台写入实现。
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;

namespace CMP90HXToolbox
{
    internal sealed class ModelStub { public string ModelName; }
    internal sealed class Device {
        public ModelStub Model;
        public bool Supported=true,Virtual=false;
        public string Bus="0000:02:00.0",Uuid="GPU-sim";
    }
    class FortySimulation
    {
        sealed class Fake : FortyBoot.Target
        {
            internal byte[] option,expected;
            internal ushort? next;
            internal bool image,bad,orderChanged;
            internal int writes;
            internal string fault;
            internal Fake(byte[] data) { expected=data; }
            void Fault(string when) {
                if(fault==when) { fault=null; throw new IOException(when); }
            }
            public void CheckOrder() { if(orderChanged) throw new IOException("order"); }
            public byte[] Entry() { return option; }
            public ushort? Next() { return next; }
            public bool HasImage() { if(bad) throw new IOException("bad"); return image; }
            public void AddEntry() { Fault("before-add"); writes++;option=expected;Fault("after-add"); }
            public void Schedule() {
                Fault("before-next"); writes++;next=FortyBoot.Slot;
                if(fault=="external-next") next=27;
                if(fault=="external-order") orderChanged=true;
                if(fault=="external-entry") option=new byte[]{9};
                Fault("after-next");
            }
            public void Cancel() { Fault("cancel"); writes++;next=null; }
            public void DropEntry() { Fault("drop");writes++;option=null; }
            public void CreateImage() { Fault("create");writes++;image=true; }
            public void DeleteImage() { Fault("delete");writes++;image=false; }
        }
        static int passed;
        static void Assert(bool ok,string why) {
            if(!ok) throw new Exception("失败 "+why);
            passed++;
        }
        static void Fails(Action action) {
            try { action(); }
            catch(InvalidDataException) { passed++;return; }
            catch(IOException) { passed++;return; }
            catch(InvalidOperationException) { passed++;return; }
            throw new Exception("本应拒绝操作");
        }
        static byte[] Manager(byte[] disk,string name)
        {
            var file=Encoding.Unicode.GetBytes(name+"\0");
            using(var s=new MemoryStream())
            using(var w=new BinaryWriter(s)) {
                w.Write(1u);w.Write((ushort)(50+file.Length));
                w.Write(Encoding.Unicode.GetBytes("Windows Boot Manager\0"));
                w.Write(disk);w.Write((ushort)0x0404);w.Write((ushort)(4+file.Length));w.Write(file);
                w.Write(0x0004ff7fu);w.Write(0x7a7a7a7au);
                return s.ToArray();
            }
        }
        static void Main() {
            try { Run(); }
            catch(Exception e) { Console.WriteLine("断言 "+passed+" / "+e.GetType().Name+" / "+e.Message); Environment.ExitCode=1; }
        }
        static void Run()
        {
            var disk=new byte[42];disk[0]=4;disk[1]=1;disk[2]=42;disk[4]=1;disk[9]=8;disk[18]=4;
            disk[40]=disk[41]=2;Guid.NewGuid().ToByteArray().CopyTo(disk,24);
            var origin=Manager(disk,FortyBoot.WindowsPath);
            Assert(FortyBoot.WindowsDisk(origin).SequenceEqual(disk),"Windows ESP");
            for(int n=0;n<origin.Length-4;n++) {
                byte[] cut=origin.Take(n).ToArray();
                Fails(delegate { FortyBoot.WindowsDisk(cut); });
            }
            Fails(delegate { FortyBoot.WindowsDisk(Manager(disk,@"\EFI\Other\bootx64.efi")); });
            var mbr=(byte[])disk.Clone();mbr[41]=1;
            Fails(delegate { FortyBoot.WindowsDisk(Manager(mbr,FortyBoot.WindowsPath)); });
            var expected=FortyBoot.Option(disk);
            Assert(Encoding.Unicode.GetString(expected).Contains(FortyBoot.ImagePath),"fixed path");
            Assert(BitConverter.ToUInt32(expected,expected.Length-4)==0x0004ff7f,"no inherited options");
            var t=new Fake(expected);
            FortyBoot.Install(t,expected);
            Assert(t.option==expected && t.image && t.next==FortyBoot.Slot,"one boot");
            int before=t.writes;
            Fails(delegate { FortyBoot.Install(t,expected); });
            Assert(t.writes==before,"duplicate stopped");
            t.next=null;
            FortyBoot.Install(t,expected);
            Assert(t.writes==before+1,"reuse verified entry");
            FortyBoot.Remove(t,expected);
            Assert(t.next==null && t.option==null && !t.image,"undo");
            foreach(string f in new[]{"create","before-add","after-add","before-next","after-next"}) {
                t=new Fake(expected){fault=f};
                Fails(delegate { FortyBoot.Install(t,expected); });
                Assert(!t.image && t.option==null && t.next==null,"rollback "+f);
            }
            t=new Fake(expected){option=expected,image=true,fault="after-next"};
            Fails(delegate { FortyBoot.Install(t,expected); });
            Assert(t.image && t.option==expected && t.next==null,"pre-existing kept");
            t=new Fake(expected){next=17};
            Fails(delegate { FortyBoot.Install(t,expected); });
            Assert(t.writes==0 && t.next==17,"respect foreign pending");
            t=new Fake(expected){option=new byte[]{1}};
            Fails(delegate { FortyBoot.Install(t,expected); });
            Fails(delegate { FortyBoot.Remove(t,expected); });
            Assert(t.writes==0,"foreign entry");
            t=new Fake(expected){bad=true};
            Fails(delegate { FortyBoot.Install(t,expected); });
            Fails(delegate { FortyBoot.Remove(t,expected); });
            Assert(t.writes==0,"foreign file");
            t=new Fake(expected){fault="external-next"};
            Fails(delegate { FortyBoot.Install(t,expected); });
            Assert(t.next==27 && t.option==null,"changed BootNext");
            foreach(string f in new[]{"external-order","external-entry"}) {
                t=new Fake(expected){fault=f};
                Fails(delegate { FortyBoot.Install(t,expected); });
                Assert(t.image && t.option!=null,"concurrent change preserved");
                if(f=="external-order") Assert(t.next==null,"cancel owned request despite order change");
            }
            foreach(string f in new[]{"cancel","drop","delete"}) {
                t=new Fake(expected){next=FortyBoot.Slot,option=expected,image=true,fault=f};
                Fails(delegate { FortyBoot.Remove(t,expected); });
                Assert(t.image,"file retained "+f);
                FortyBoot.Remove(t,expected);
                Assert(t.next==null && t.option==null && !t.image,"retry "+f);
            }
            var gpu=new Device{Model=new ModelStub{ModelName="CMP 40HX"}};
            var other=new Device{Model=new ModelStub{ModelName="CMP 90HX"}};
            Device chosen;
            Assert(FortyBoot.DeviceIssue(new[]{gpu},out chosen)=="" && chosen==gpu,"single");
            foreach(Device[] list in new[]{new Device[0],new[]{gpu,gpu},new[]{other},new[]{gpu,other}})
                Assert(FortyBoot.DeviceIssue(list,out chosen)!="","reject missing or ambiguous");
            gpu.Supported=false;
            Assert(FortyBoot.DeviceIssue(new[]{gpu},out chosen)!="","reject unhealthy");
            Assert(FortyBoot.CheckVbios(null)!="" && FortyBoot.CheckVbios("90.06.67.00.06")!="" &&
                FortyBoot.CheckVbios("90.06.67.00.04")=="","VBIOS");
            Console.WriteLine("仅内存测试通过，共 "+passed+" 项断言。");
        }
    }
}
