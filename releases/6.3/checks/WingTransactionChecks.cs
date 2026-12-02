using System;
using System.IO;
using System.Text;

namespace HinoEnmaTool
{
    internal static class WingTransactionChecks
    {
        sealed class BrokenDisk : MemoryStream
        {
            internal bool Broken;
            internal BrokenDisk(byte[] data) : base(data) {}
            public override void Write(byte[] bytes,int offset,int length)
            {
                if (Broken) throw new IOException("test persistent interruption");
                base.Write(bytes,offset,length);
            }
        }

        static void Require(bool value,string text) { if(!value) throw new Exception(text); }
        static void MustFail(Action action)
        {
            try { action(); } catch (IOException) { return; } catch(InvalidDataException) { return; }
            throw new Exception("Expected a rejected or interrupted request");
        }
        static byte[] Text(string value) { return Encoding.ASCII.GetBytes(value); }
        static WingAssets.Target FileSpec(string name,string original,string patched)
        { return new WingAssets.Target(name,original.Length,WingAssets.Digest(Text(original)),WingAssets.Digest(Text(patched))); }
        static WingAssets.Region Entry(int file,int offset,string original,string patched)
        {
            return new WingAssets.Region{File=file,Offset=offset,Length=original.Length,
                Before=WingAssets.Digest(Text(original)),After=WingAssets.Digest(Text(patched)),
                Forward=new WingAssets.Step[]{new WingAssets.Step{Length=patched.Length,Literal=Text(patched)}},
                Reverse=new WingAssets.Step[]{new WingAssets.Step{Length=original.Length,Literal=Text(original)}}};
        }
        static int Main(string[] args)
        {
            string temp=Path.GetFullPath(args[0]);
            Directory.CreateDirectory(temp);
            string dir=Path.Combine(temp,"run-"+Guid.NewGuid().ToString("N"));
            var specs=new WingAssets.Target[]{FileSpec("archive","abcdefghijklmnop","aXXdeYYYijklmnop"),FileSpec("size","1234567","1239X67")};
            var entries=new WingAssets.Region[]{Entry(0,1,"bc","XX"),Entry(0,5,"fgh","YYY"),Entry(1,3,"45","9X")};
            var f=new BrokenDisk(Text("abcdefghijklmnop"));
            var g=new BrokenDisk(Text("1234567"));
            var streams=new Stream[]{f,g};
            Func<string,string> run=delegate(string op) {
                return WingAssets.Transact(op,specs,entries,streams,dir,"fixture",delegate {},null);
            };
            Require(WingAssets.LoadDelta().Length==4,"embedded");
            Require(run("verify").Contains("原版")&&!Directory.Exists(dir),"verify has no side effects");
            Require(run("apply").Contains("已安装")&&run("apply").Contains("已安装"),"install and repeat");
            string backup=Path.Combine(dir,"original-regions.bin");
            Require(File.Exists(backup),"backup durable");
            File.Delete(backup);
            Require(run("restore").Contains("已还原")&&File.Exists(backup),"legacy installation without new backup");
            Require(run("verify").Contains("原版"),"pristine");
            MustFail(delegate { WingAssets.Transact("apply",specs,entries,streams,dir,"fixture",delegate{},delegate(int i) {
                if (i==0) throw new IOException("test aborted write");
            }); });
            Require(run("verify").Contains("原版"),"automatic rollback");
            MustFail(delegate { WingAssets.Transact("apply",specs,entries,streams,dir,"fixture",delegate{},delegate(int i) {
                if (i==0) { f.Broken=true; throw new IOException("test lost device"); }
            }); });
            f.Broken=false;
            Require(run("verify").Contains("安装未完成"),"recognize interrupted installation");
            f.Position=15; f.WriteByte((byte)'?');
            MustFail(delegate {run("restore");});
            f.Position=15; f.WriteByte((byte)'p');
            f.Position=1; f.WriteByte((byte)'!');
            MustFail(delegate {run("restore");});
            f.Position=1; f.WriteByte((byte)'X');
            Require(run("restore").Contains("已还原")&&run("verify").Contains("原版"),"retry after interruption");
            f.Position=1; f.WriteByte((byte)'X');
            MustFail(delegate {run("restore");});
            f.Position=1; f.WriteByte((byte)'b');
            File.WriteAllText(backup,"damaged");
            Require(run("apply").Contains("已安装") && Directory.GetFiles(dir,"*.damaged-*").Length==1,
                "repair corrupt backup from pristine source without discarding it");
            Require(run("restore").Contains("已还原"),"second restore");
            Console.WriteLine("Passed embedded data, original/install/apply-again, previous test restore, backup, automatic and power-loss recovery, foreign-byte and stale-journal protection.");
            return 0;
        }
    }
}
