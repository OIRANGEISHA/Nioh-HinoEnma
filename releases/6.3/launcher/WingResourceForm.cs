using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace HinoEnmaTool
{
    internal static class WingGameLocation
    {
        private static readonly Regex LibraryPath = new Regex(
            "^\\s*\"(?:path|[0-9]+)\"\\s+\"(?<value>(?:\\\\.|[^\"\\\\])*)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex InstallName = new Regex(
            "^\\s*\"installdir\"\\s+\"(?<value>(?:\\\\.|[^\"\\\\])*)\"",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static string remembered;

        internal static bool IsGame(string root)
        {
            return !String.IsNullOrWhiteSpace(root) && File.Exists(Path.Combine(root,"nioh.exe")) &&
                File.Exists(Path.Combine(root,"archive","archive_01.lnk"));
        }

        internal static void Remember(string root) { remembered = root; }

        private static string[] Lines(string path)
        {
            try
            {
                FileInfo info = new FileInfo(path);
                if (info.Exists && info.Length < 4 * 1024 * 1024) return File.ReadAllLines(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return new string[0];
        }

        private static string Value(Match match)
        {
            return match.Groups["value"].Value.Replace("\\\\", "\\").Replace("\\\"", "\"");
        }

        private static void Add(List<string> paths, string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return;
            string full;
            try { full = Path.GetFullPath(value); }
            catch (ArgumentException) { return; }
            catch (NotSupportedException) { return; }
            catch (PathTooLongException) { return; }
            if (!paths.Exists(delegate(string known) { return String.Equals(known, full, StringComparison.OrdinalIgnoreCase); }))
                paths.Add(full);
        }

        internal static string InSteamLibrary(string root)
        {
            string apps = Path.Combine(root, "steamapps");
            foreach (string line in Lines(Path.Combine(apps, "appmanifest_485510.acf")))
            {
                Match match = InstallName.Match(line);
                if (!match.Success) continue;
                string name = Value(match);
                if (String.IsNullOrWhiteSpace(name) || name=="." || name==".." || Path.GetFileName(name)!=name) continue;
                string path = Path.Combine(apps,"common",name);
                if (IsGame(path)) return path;
            }
            string usual = Path.Combine(apps,"common","Nioh");
            return IsGame(usual) ? usual : null;
        }

        internal static string Find()
        {
            if (IsGame(remembered)) return remembered;
            foreach (Process process in Process.GetProcessesByName("nioh"))
                using (process)
                {
                    try
                    {
                        string path = Path.GetDirectoryName(process.MainModule.FileName);
                        if (IsGame(path)) return path;
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                }
            if (IsGame(AppDomain.CurrentDomain.BaseDirectory)) return AppDomain.CurrentDomain.BaseDirectory;
            List<string> locations = new List<string>();
            foreach (string key in new string[]{@"HKEY_CURRENT_USER\Software\Valve\Steam",
                         @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam",
                         @"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam"})
            {
                try
                {
                    Add(locations, Registry.GetValue(key,"SteamPath",null) as string);
                    Add(locations, Registry.GetValue(key,"InstallPath",null) as string);
                }
                catch (System.Security.SecurityException) { }
                catch (UnauthorizedAccessException) { }
            }
            string standard = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            if (!String.IsNullOrEmpty(standard)) Add(locations, Path.Combine(standard,"Steam"));
            foreach (string steam in locations.ToArray())
                foreach (string line in Lines(Path.Combine(steam,"steamapps","libraryfolders.vdf")))
                {
                    Match match = LibraryPath.Match(line);
                    if (match.Success) Add(locations,Value(match));
                }
            foreach (string location in locations)
            {
                string path = InSteamLibrary(location);
                if (path!=null) return path;
            }
            return null;
        }
    }

    internal sealed class WingResourceForm : Form
    {
        private const string Choose = "未找到《仁王》。请选择游戏目录里的 nioh.exe。";
        private readonly TextBox directory = new TextBox();
        private readonly Button browse = new Button();
        private readonly Button verify = new Button();
        private readonly Button install = new Button();
        private readonly Button restore = new Button();
        private readonly Button close = new Button();
        private readonly TextBox status = new TextBox();
        private readonly ProgressBar progress = new ProgressBar();
        private bool working;

        internal WingResourceForm()
        {
            Text = "飞缘魔 · 双翼资源";
            ClientSize = new Size(516, 371);
            Font = new Font("Microsoft YaHei UI",10);
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Color.FromArgb(248,249,252);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = MaximizeBox = false;
            Label title = new Label { Text = "交互时的双翼姿势", Location = new Point(22,18),
                Size = new Size(466,33), Font = new Font(Font.FontFamily,16,FontStyle.Bold) };
            Label help = new Label { Text = "退出游戏后可安装或还原。安装时会备份需要更改的原版数据。",
                Location = new Point(24,62), Size = new Size(466,26), ForeColor = Color.DimGray };
            Label location = new Label { Text = "游戏目录", Location = new Point(24,103), AutoSize = true };
            directory.Location = new Point(24,128); directory.Size = new Size(361,27);
            directory.ReadOnly = true; directory.AccessibleName = "游戏目录";
            browse.Text = "选择游戏…"; browse.Location = new Point(394,125); browse.Size = new Size(98,32);
            browse.Click += delegate { ChooseGame(); };
            verify.Text = "检查状态"; install.Text = "安装双翼资源"; restore.Text = "还原原版资源";
            Button[] buttons = {verify,install,restore};
            int[] widths = {108,156,156};
            int x = 24;
            for (int i=0;i<buttons.Length;i++)
            {
                buttons[i].Location = new Point(x,177); buttons[i].Size = new Size(widths[i],36);
                x += widths[i]+12;
            }
            verify.Click += delegate { BeginOperation("verify"); };
            install.Click += delegate { BeginOperation("apply"); };
            restore.Click += delegate { BeginOperation("restore"); };
            status.Location = new Point(24,231); status.Size = new Size(468,79);
            status.ReadOnly = true; status.Multiline = true; status.ScrollBars = ScrollBars.Vertical;
            status.AccessibleName = "双翼资源状态";
            progress.Location = new Point(24,317); progress.Size = new Size(468,5);
            progress.Style = ProgressBarStyle.Marquee; progress.Visible = false;
            close.Text = "关闭"; close.Location = new Point(394,330); close.Size = new Size(98,30);
            close.Click += delegate { Close(); };
            Controls.AddRange(new Control[]{title,help,location,directory,browse,verify,install,restore,status,progress,close});
            SetControls();
            status.Text = "正在查找 Steam 游戏目录…";
            Shown += delegate { Discover(); };
            FormClosing += delegate(object sender, FormClosingEventArgs args) { args.Cancel = working; };
        }

        private void SetControls()
        {
            browse.Enabled = close.Enabled = !working;
            verify.Enabled = install.Enabled = restore.Enabled = !working && directory.Text.Length>0;
            progress.Visible = working;
        }

        private void Report(string message)
        {
            status.Text = message;
            status.SelectionStart = 0;
        }

        private void Ui(Action action)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(action); } catch (InvalidOperationException) { }
        }

        private void SelectDirectory(string root)
        {
            directory.Text = root;
            WingGameLocation.Remember(root);
            SetControls();
            Report("可检查资源状态，或退出游戏后安装双翼资源。");
        }

        private void Discover()
        {
            Task.Factory.StartNew(delegate
            {
                string found = null;
                try { found = WingGameLocation.Find(); } catch (Exception) { }
                Ui(delegate
                {
                    if (directory.Text.Length!=0 || working) return;
                    if (found!=null) SelectDirectory(found); else Report(Choose);
                });
            });
        }

        private void ChooseGame()
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "选择《仁王》游戏目录里的 nioh.exe";
                dialog.Filter = "仁王游戏程序 (nioh.exe)|nioh.exe"; dialog.FileName = "nioh.exe";
                if (Directory.Exists(directory.Text)) dialog.InitialDirectory = directory.Text;
                if (dialog.ShowDialog(this)!=DialogResult.OK) return;
                string root = Path.GetDirectoryName(dialog.FileName);
                if (!String.Equals(Path.GetFileName(dialog.FileName),"nioh.exe",StringComparison.OrdinalIgnoreCase) ||
                    !WingGameLocation.IsGame(root)) { Report(Choose); return; }
                SelectDirectory(root);
            }
        }

        private void BeginOperation(string operation)
        {
            if (working || !WingGameLocation.IsGame(directory.Text)) return;
            string root = directory.Text;
            working = true; SetControls(); Report("正在核对游戏资源…");
            Task.Factory.StartNew(delegate
            {
                string result;
                try { result = WingAssets.Run(operation,root,delegate(string message) { Ui(delegate { Report(message); }); }); }
                catch (Exception error) { result = error.Message; }
                Ui(delegate { working = false; SetControls(); Report(result); });
            });
        }
    }

    internal static class WingAssetCommand
    {
        internal static int Run(string[] args)
        {
            if (args.Length!=4 || (args[1]!="verify" && args[1]!="apply" && args[1]!="restore")) return 2;
            try
            {
                string root = Path.GetFullPath(args[2]);
                string report = Path.GetFullPath(args[3]);
                string prefix = root.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar;
                if (!String.Equals(Path.GetExtension(report),".json",StringComparison.OrdinalIgnoreCase) ||
                    report.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)) return 2;
                // Verify we can deliver a result before starting a change to the archive.
                using (FileStream output = new FileStream(report,FileMode.Create,FileAccess.Write,FileShare.Read))
                using (StreamWriter writer = new StreamWriter(output,new UTF8Encoding(false)))
                {
                    bool success = true;
                    string message;
                    try { message = WingAssets.Run(args[1],root,delegate(string text) { }); }
                    catch (Exception error) { success = false; message = error.Message; }
                    writer.Write(new JavaScriptSerializer().Serialize(new {
                        success=success,operation=args[1],gameDirectory=root,message=message
                    }));
                    return success ? 0 : 1;
                }
            }
            catch (IOException) { return 2; }
            catch (UnauthorizedAccessException) { return 2; }
            catch (ArgumentException) { return 2; }
            catch (NotSupportedException) { return 2; }
        }
    }
}
