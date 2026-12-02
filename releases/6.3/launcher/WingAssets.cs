using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HinoEnmaTool
{
    internal static class WingAssets
    {
        const string DeltaName = "HinoEnma.Wing63.delta.gz";
        const string OrderDigest = "9043402fde93426a4063c3b9c96272264ac923b57e399478ac4cd7c4104322f2";
        const string Original = "原版";
        const string Installed = "已安装";
        const string Partial = "安装未完成";
        const int Transfer = 4 * 1024 * 1024;

        internal sealed class Target
        {
            internal readonly string Name, Before, After;
            internal readonly long Length;
            internal Target(string name, long length, string before, string after)
            { Name = name; Length = length; Before = before; After = after; }
        }

        static readonly Target[] Targets = {
            new Target("archive_01.lnk", 18307411968L,
                "57fbecf48ccc12d05593d38185c3770fa7a22d50b0704b766c0a2ced86bad954",
                "f34edd0f0b57852c427ebe3d5250bf222938698122323d061030a8a502c48f8d"),
            new Target("load_inf_01.bin", 52204,
                "6a570de6f032bd3184c194be47e753785988c3858c1770d6750d539a179756e2",
                "566c702621f8602d228080b5f868f43ec4e438cae118e51491d985b07884782b")
        };
        static readonly long[] Offsets = { 123752, 2951712768L, 18088325120L, 46400 };
        static readonly int[] Lengths = { 16, 4129264, 6035856, 4 };
        [StructLayout(LayoutKind.Sequential)]
        struct FileInfo
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, LastAccess, LastWrite;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);

        static FileInfo IdentityOf(FileStream f)
        {
            FileInfo identity;
            if (!GetFileInformationByHandle(f.SafeFileHandle,out identity))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法核对游戏文件的实际位置。");
            return identity;
        }

        internal sealed class Step
        {
            internal int Offset, Length;
            internal byte[] Literal;
        }
        internal sealed class Region
        {
            internal int File, Length;
            internal long Offset;
            internal string Before, After;
            internal Step[] Forward, Reverse;
        }

        static void Check(bool ok, string message)
        { if (!ok) throw new InvalidDataException(message); }

        static string Hex(byte[] data) { return BitConverter.ToString(data).Replace("-", "").ToLowerInvariant(); }
        internal static string Digest(byte[] data) { using (SHA256 h = new SHA256Cng()) return Hex(h.ComputeHash(data)); }
        static byte[] ReadAll(BinaryReader reader, int size)
        {
            byte[] b = reader.ReadBytes(size);
            if (b.Length != size) throw new EndOfStreamException("资源差分或备份不完整。");
            return b;
        }

        static Step[] ReadSteps(BinaryReader reader, int size)
        {
            int count = reader.ReadInt32(), used = 0;
            Check(count > 0 && count <= Math.Min(size, 300000), "资源差分操作数量无效。");
            Step[] steps = new Step[count];
            for (int i = 0; i < count; i++)
            {
                int kind = reader.ReadByte();
                Check(kind == 0 || kind == 1, "资源差分操作类型无效。");
                Step s = new Step();
                s.Offset = kind == 0 ? reader.ReadInt32() : 0;
                s.Length = reader.ReadInt32();
                Check(s.Length > 0 && s.Length <= size - used && s.Offset >= 0 && s.Offset <= size - s.Length,
                    "资源差分偏移超出范围。");
                if (kind == 1) s.Literal = ReadAll(reader, s.Length);
                steps[i] = s;
                used += s.Length;
            }
            Check(used == size, "资源差分没有覆盖整个区域。");
            return steps;
        }

        internal static Region[] LoadDelta()
        {
            using (Stream packed = Assembly.GetExecutingAssembly().GetManifestResourceStream(DeltaName))
            {
                Check(packed != null, "启动器缺少内置的双翼资源差分。");
                using (GZipStream gzip = new GZipStream(packed, CompressionMode.Decompress))
                using (BinaryReader b = new BinaryReader(gzip))
                {
                    Check(Encoding.ASCII.GetString(ReadAll(b, 8)) == "HNWING63" && b.ReadInt32()==1 &&
                        b.ReadInt32()==4, "双翼资源差分版本不一致。");
                    Region[] regions = new Region[4];
                    for (int i = 0; i < regions.Length; i++)
                    {
                        Region r = new Region();
                        r.File = b.ReadByte(); r.Offset = b.ReadInt64(); r.Length = b.ReadInt32();
                        Check(r.File == (i == 3 ? 1 : 0) && r.Offset == Offsets[i] && r.Length == Lengths[i],
                            "双翼资源差分与本版本归档位置不一致。");
                        r.Before = Hex(ReadAll(b, 32)); r.After = Hex(ReadAll(b, 32));
                        r.Forward = ReadSteps(b, r.Length); r.Reverse = ReadSteps(b, r.Length);
                        regions[i] = r;
                    }
                    Check(gzip.ReadByte() == -1, "双翼资源差分有多余内容。");
                    return regions;
                }
            }
        }

        internal static byte[] ConvertRegion(Region r, byte[] input, bool forward)
        {
            Check(input.Length == r.Length && Digest(input) == (forward ? r.Before : r.After),
                "该区域与支持的游戏资源不一致。");
            byte[] result = new byte[input.Length];
            int pos = 0;
            foreach (Step s in forward ? r.Forward : r.Reverse)
            {
                Buffer.BlockCopy(s.Literal ?? input, s.Literal == null ? s.Offset : 0, result, pos, s.Length);
                pos += s.Length;
            }
            Check(pos == result.Length && Digest(result) == (forward ? r.After : r.Before), "双翼资源差分结果校验失败。");
            return result;
        }

        static byte[] ReadRegion(Stream stream, Region r)
        {
            stream.Position = r.Offset;
            byte[] bytes = new byte[r.Length];
            int filled = 0;
            while (filled < bytes.Length)
            {
                int n = stream.Read(bytes, filled, bytes.Length - filled);
                if (n <= 0) throw new EndOfStreamException("游戏资源文件不完整。");
                filled += n;
            }
            return bytes;
        }

        static string FileHash(Stream stream, Action<string> progress, string name)
        {
            stream.Position = 0;
            Stopwatch timer = Stopwatch.StartNew();
            using (SHA256 hash = new SHA256Cng())
            {
                byte[] buffer = new byte[Transfer];
                int n;
                while ((n = stream.Read(buffer, 0, buffer.Length)) != 0)
                {
                    hash.TransformBlock(buffer, 0, n, buffer, 0);
                    if (timer.ElapsedMilliseconds >= 1500)
                    {
                        progress("正在核对 " + name + "，" + (stream.Position * 100 / stream.Length) + "%");
                        timer.Restart();
                    }
                }
                hash.TransformFinalBlock(new byte[0], 0, 0);
                return Hex(hash.Hash);
            }
        }

        static string State(Target[] targets, Stream[] files, Action<string> progress)
        {
            bool before = true, after = true;
            for (int i=0; i<targets.Length; i++)
            {
                Check(files[i].Length == targets[i].Length, "游戏资源长度不符：" + targets[i].Name);
                string fingerprint = FileHash(files[i], progress, targets[i].Name);
                before &= fingerprint == targets[i].Before;
                after &= fingerprint == targets[i].After;
            }
            return before ? Original : after ? Installed : Partial;
        }

        static void Durable(Stream stream)
        {
            FileStream f = stream as FileStream;
            if (f != null) f.Flush(true); else stream.Flush();
        }

        static void AtomicFile(string path, Action<Stream> write)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (FileStream output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { write(output); output.Flush(true); }
                if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        static byte[][] ReadBackup(string path, Region[] regions)
        {
            using (FileStream input = File.OpenRead(path))
            using (BinaryReader reader = new BinaryReader(input))
            {
                Check(Encoding.ASCII.GetString(ReadAll(reader,8))=="HNBACK63", "双翼资源备份头部无效。");
                byte[][] result = new byte[regions.Length][];
                for (int i=0; i<regions.Length; i++)
                {
                    result[i] = ReadAll(reader, regions[i].Length);
                    Check(Digest(result[i]) == regions[i].Before, "双翼资源备份校验失败。");
                }
                Check(input.Position==input.Length, "双翼资源备份长度错误。");
                return result;
            }
        }

        static void SaveBackup(string path, byte[][] original, Region[] regions)
        {
            if (File.Exists(path))
            {
                // A verified clean source can re-create the backup; keep a damaged prior copy for inspection.
                try { ReadBackup(path, regions); return; }
                catch (InvalidDataException) { File.Move(path, path + ".damaged-" + Guid.NewGuid().ToString("N")); }
                catch (EndOfStreamException) { File.Move(path, path + ".damaged-" + Guid.NewGuid().ToString("N")); }
            }
            AtomicFile(path, delegate(Stream output) {
                byte[] magic = Encoding.ASCII.GetBytes("HNBACK63");
                output.Write(magic,0,magic.Length);
                foreach(byte[] b in original) output.Write(b,0,b.Length);
            });
            ReadBackup(path, regions);
        }

        // A partial write is recoverable only if every unrelated byte is still original.
        static void VerifyPartial(Target[] targets, Stream[] files, Region[] regions, byte[][] old, byte[][] next)
        {
            byte[] buffer = new byte[Transfer];
            for (int fi=0; fi<files.Length; fi++)
            {
                Stream f=files[fi]; f.Position=0;
                using (SHA256 hash = new SHA256Cng())
                {
                    for (int i=0; i<=regions.Length; i++)
                    {
                        if (i<regions.Length && regions[i].File!=fi) continue;
                        long stop=i==regions.Length ? f.Length : regions[i].Offset;
                        while (f.Position<stop)
                        {
                            int n=f.Read(buffer,0,(int)Math.Min(buffer.Length,stop-f.Position));
                            if (n==0) throw new EndOfStreamException();
                            hash.TransformBlock(buffer,0,n,buffer,0);
                        }
                        if (i==regions.Length) break;
                        byte[] current = ReadRegion(f,regions[i]);
                        for (int j=0; j<current.Length; j++)
                            Check(current[j]==old[i][j] || current[j]==next[i][j], "检测到其他资源改动，已停止恢复。");
                        hash.TransformBlock(old[i],0,old[i].Length,old[i],0);
                    }
                    hash.TransformFinalBlock(new byte[0],0,0);
                    Check(Hex(hash.Hash)==targets[fi].Before, "检测到双翼资源以外的改动，已停止恢复。");
                }
            }
        }

        static void WriteRegions(Stream[] files, Region[] regions, byte[][] data, Action<int> afterWrite)
        {
            for (int i=0; i<regions.Length; i++)
            {
                Region r=regions[i]; Stream f=files[r.File];
                f.Position=r.Offset; f.Write(data[i],0,data[i].Length);
                if (afterWrite!=null) afterWrite(i);
            }
            foreach (Stream f in files) Durable(f);
        }

        static void VerifyRegions(Stream[] files, Region[] regions, bool installed)
        {
            foreach (Region r in regions)
                Check(Digest(ReadRegion(files[r.File],r))==(installed?r.After:r.Before),"写入后的游戏资源校验失败。");
        }

        internal static string Transact(string operation, Target[] targets, Region[] regions, Stream[] files,
            string backupDir, string identity, Action<string> progress, Action<int> afterWrite)
        {
            Check(operation=="apply" || operation=="restore" || operation=="verify","未知的双翼资源操作。");
            string state=State(targets,files,progress);
            string marker=Path.Combine(backupDir,"pending.txt"), backup=Path.Combine(backupDir,"original-regions.bin");
            string token="HNWING63/1\n"+identity+"\n"+targets[0].Before+"\n"+targets[0].After;
            bool pending=File.Exists(marker) && File.ReadAllText(marker,Encoding.UTF8)==token;
            if (state==Partial && !pending)
                throw new InvalidDataException("游戏资源与原版及本版双翼资源均不匹配。请检查游戏版本或已安装的其他模组。");
            if (operation=="verify")
            {
                if (state==Partial)
                {
                    byte[][] saved=ReadBackup(backup,regions);
                    VerifyPartial(targets,files,regions,saved,Forward(regions,saved));
                    return "双翼资源安装未完成，可以使用还原功能恢复。备份目录：" + backupDir;
                }
                return "双翼资源状态：" + state + "。";
            }
            bool install=operation=="apply";
            if ((install && state==Installed) || (!install && state==Original))
            {
                if (pending) File.Delete(marker);
                return "双翼资源" + (install ? "已安装。" : "已还原到原版。");
            }
            byte[][] original=new byte[regions.Length][];
            if (state==Partial)
            {
                original=ReadBackup(backup,regions);
            }
            else
            {
                for (int i=0; i<regions.Length; i++)
                {
                    Region r=regions[i];
                    byte[] present=ReadRegion(files[r.File],r);
                    original[i]=state==Installed ? ConvertRegion(r,present,false) : present;
                    Check(Digest(original[i])==r.Before,"原始资源区域校验失败。");
                }
            }
            byte[][] patched=Forward(regions,original);
            if (state==Partial) VerifyPartial(targets,files,regions,original,patched);
            Directory.CreateDirectory(backupDir);
            SaveBackup(backup,original,regions);
            AtomicFile(marker,delegate(Stream f){ byte[] b=Encoding.UTF8.GetBytes(token); f.Write(b,0,b.Length); });
            try
            {
                progress(install ? "正在安装双翼资源。" : "正在还原双翼资源。");
                WriteRegions(files,regions,install ? patched : original,afterWrite);
                VerifyRegions(files,regions,install);
                Check(State(targets,files,progress)==(install?Installed:Original),"操作完成后的文件校验失败。");
            }
            catch (Exception error)
            {
                // Files remain exclusively held. Recover to a known original, even if restoration was interrupted.
                try
                {
                    WriteRegions(files,regions,original,null);
                    VerifyRegions(files,regions,false);
                    Check(State(targets,files,progress)==Original,"原版文件校验失败。");
                    File.Delete(marker);
                }
                catch (Exception rollback)
                {
                    throw new IOException("自动恢复未完成。请关闭游戏后再次使用还原功能。备份目录："+backupDir,rollback);
                }
                throw new IOException("双翼资源操作未完成，已自动还原到原版。"+error.Message,error);
            }
            File.Delete(marker);
            return "双翼资源"+(install?"已安装。":"已还原到原版。")+"备份目录："+backupDir;
        }

        static byte[][] Forward(Region[] regions, byte[][] original)
        {
            byte[][] next = new byte[regions.Length][];
            for (int i=0; i<regions.Length; i++) next[i]=ConvertRegion(regions[i],original[i],true);
            return next;
        }

        static void CheckGameClosed(string root)
        {
            foreach (string name in new string[] {"nioh","nioh_launcher"})
            {
                foreach (Process p in Process.GetProcessesByName(name))
                using (p)
                {
                    string path;
                    try { path=p.MainModule.FileName; }
                    catch (InvalidOperationException) { if (p.HasExited) continue; throw; }
                    catch (Win32Exception) { if (p.HasExited) continue; throw new IOException("无法核对运行中的游戏位置，请关闭《仁王》和它的游戏启动器。"); }
                    Check(!String.IsNullOrEmpty(path),"无法核对游戏位置，请先退出游戏。");
                    if (String.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),root,StringComparison.OrdinalIgnoreCase))
                        throw new IOException("请先退出《仁王》和它的游戏启动器，再修改双翼资源。");
                    // Windows may name the same Steam library via a junction or an alternate drive.
                    string selectedExe=Path.Combine(root,name+".exe");
                    if (File.Exists(selectedExe))
                    using (FileStream selected=File.Open(selectedExe,FileMode.Open,FileAccess.Read,FileShare.ReadWrite | FileShare.Delete))
                    using (FileStream running=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite | FileShare.Delete))
                    {
                        FileInfo a=IdentityOf(selected), b=IdentityOf(running);
                        if (a.Volume==b.Volume && a.IndexHigh==b.IndexHigh && a.IndexLow==b.IndexLow)
                            throw new IOException("请先退出这处安装的《仁王》和它的游戏启动器。");
                    }
                }
            }
        }

        internal static string Run(string operation, string gameDirectory, Action<string> progress)
        {
            Check(operation=="verify" || operation=="apply" || operation=="restore","未知的双翼资源操作。");
            if (progress==null) progress=delegate {};
            string root=Path.GetFullPath(gameDirectory).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
            Check(File.Exists(Path.Combine(root,"nioh.exe")),"请选择包含 nioh.exe 的《仁王》安装目录。");
            string archive=Path.Combine(root,"archive");
            string identity=Digest(Encoding.UTF8.GetBytes(root.ToUpperInvariant()));
            string backup=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Nioh-HinoEnma","WingAssets63",identity);
            bool writing=operation!="verify";
            Region[] regions=LoadDelta();
            if (writing) CheckGameClosed(root);
            using (FileStream order = new FileStream(Path.Combine(archive,"lfm_order_01.bin"),FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                Check(FileHash(order,progress,"lfm_order_01.bin")==OrderDigest,"游戏资源索引版本与本工具不一致。");
                FileAccess access=writing?FileAccess.ReadWrite:FileAccess.Read;
                FileShare share=writing?FileShare.None:FileShare.Read;
                using (FileStream a=new FileStream(Path.Combine(archive,Targets[0].Name),FileMode.Open,access,share))
                using (FileStream b=new FileStream(Path.Combine(archive,Targets[1].Name),FileMode.Open,access,share))
                {
                    if (writing)
                    {
                        CheckGameClosed(root);
                        Check(IdentityOf(a).Links==1 && IdentityOf(b).Links==1,
                            "游戏归档与其他文件名共用同一份数据。请先将所选游戏目录中的归档复制为独立文件。");
                    }
                    return Transact(operation,Targets,regions,new Stream[]{a,b},backup,identity,progress,null);
                }
            }
        }
    }
}
