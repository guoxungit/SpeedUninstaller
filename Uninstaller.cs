// ============================================================================
//  极速卸载 (Speed Uninstaller)
//  只做一件事：卸载程序 + 清理残留。无联网、无后台驻留、单文件。
//
//  卸载规则大量参考 tw93/Mole（MIT 协议，windows 分支）：
//  静默卸载策略（MSI/Inno/NSIS 识别）、受保护程序名单、EstimatedSize 溢出修正、
//  合并去重与合并键清理、注册表条目消失判定、残留目录内容检查、删除进回收站、操作日志。
//  感谢 Mole 项目开源这些经过实战检验的规则。
//
//  重新编译命令（用 compile.ps1，或手工执行）：
//    C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe ^
//      /codepage:65001 /platform:anycpu /r:System.Management.dll /r:Microsoft.CSharp.dll ^
//      /r:Microsoft.VisualBasic.dll /win32icon:app.ico /win32manifest:app.manifest ^
//      /out:极速卸载.exe Uninstaller.cs
// ============================================================================
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Management;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SpeedUninstaller
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 命令行参数 "startup" 直接打开启动项页签
            bool st = args != null && args.Length > 0 && args[0].ToLower() == "startup";
            Application.Run(new MainForm(st));
        }
    }

    // ---------- 配色（参考稿：浅灰底 + 白卡片 + 蓝色强调） ----------
    public static class C
    {
        public static readonly Color Bg      = Color.FromArgb(244, 245, 246);   // 页面浅灰
        public static readonly Color BgTop   = Color.FromArgb(248, 249, 250);   // 顶部微亮
        public static readonly Color Pill    = Color.FromArgb(232, 234, 237);   // 胶囊底条
        public static readonly Color Card    = Color.White;                     // 列表白
        public static readonly Color Hover   = Color.FromArgb(234, 242, 254);   // 选中行/选中态（浅蓝）
        public static readonly Color Sep     = Color.FromArgb(226, 228, 233);   // 分隔线（参考稿边框灰）
        public static readonly Color Text1   = Color.FromArgb(31, 35, 41);      // 主文字（近黑）
        public static readonly Color Text2   = Color.FromArgb(138, 143, 152);   // 次文字（中灰）
        public static readonly Color Blue    = Color.FromArgb(27, 123, 245);    // 强调蓝
        public static readonly Color Green   = Color.FromArgb(34, 197, 94);     // 状态绿
        public static readonly Color Red     = Color.FromArgb(250, 81, 81);     // 卸载红
        public static readonly Color RedOff  = Color.FromArgb(229, 231, 235);   // 禁用态（浅灰）
        public static readonly Color SearchBg= Color.FromArgb(236, 238, 241);   // 搜索条
        public static readonly Color Ring    = Color.FromArgb(201, 205, 212);   // 勾选框描边
        public static readonly Color IconPh  = Color.FromArgb(229, 231, 235);   // 图标占位
        public static readonly Color Menu    = Color.White;                     // 右键菜单底
    }

    // ---------- 数据结构 ----------
    public class RegRef
    {
        public RegistryHive Hive;
        public RegistryView View;
        public string Path;
    }

    public class AppEntry
    {
        public string Name;
        public string Publisher;
        public string Version;
        public long SizeKB;                      // long：注册表 DWORD >2GB 会读成负数，要 +4GB 修正
        public bool SizeChecked;
        public string InstallDate;
        public string UninstallString;
        public string QuietUninstallString;      // 注册表自带的静默卸载命令
        public string InstallLocation;
        public string DisplayIcon;
        public string Url;
        public int IconIndex = -1;
        public RegistryHive Hive;
        public RegistryView View;
        public string RegPath;
        public bool WindowsInstaller;
        public bool Protected;                   // 受保护：运行库/驱动/系统组件，拒绝卸载
        public List<RegRef> MergedKeys = new List<RegRef>();   // 同一程序的多条注册表记录（卸载后一起清）
        public string Category = "app";          // app=应用  sys=系统组件/后台服务/运行库
        public bool IsGroup;                     // 合并组（多个同类组件合一行）
        public List<AppEntry> Members;           // 组成员
    }

    // ---------- 操作日志（学 Mole：留痕，出问题可追溯） ----------
    public static class Logger
    {
        private static readonly object gate = new object();
        public static string LogFile = "";

        public static void Write(string action, string target, string detail)
        {
            if (LogFile == "") return;
            try
            {
                lock (gate)
                {
                    File.AppendAllText(LogFile,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + action.PadRight(10) + "  " + target +
                        (detail != "" ? "  | " + detail : "") + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch { }
        }
    }

    public class CleanItem
    {
        public string Kind;
        public string Title;
        public string Note;
        public string SizeText;
        public bool DefaultChecked;
        public string Source;           // 来自哪个程序
        public string DirPath;
        public RegistryHive Hive;
        public RegistryView View;
        public string RegKeyPath;
        public string ValueName;
        public string SvcName;
        public string TaskPath;
        public string FilePath;
    }

    public class Kw
    {
        public string Text;
        public bool IsName;
    }

    // ---------- 分类与合并 ----------
    public static class Classifier
    {
        // 命中即归入"系统组件"的关键词（后台服务/运行库/驱动/反作弊/安全客户端等）
        private static string[] sysPatterns =
        {
            "redistributable", "runtime", "运行库", "运行时", "语言包", "language pack",
            ".net", "net framework", "windows sdk", " sdk", "directx",
            "驱动", "driver", "chipset", "firmware", "主板", "声卡", "网卡",
            "armoury", "aura ", "aura服务", "rog ", "gamefirst", "sonic studio", "myasus", "asus ", "华硕",
            "atk ", "armoury crate",
            "anticheat", "anti-cheat", "easyanticheat", "battleye", "xigncode", "wellbiao", "ace服务", "vanguard",
            "atrust", "secclient", "accessclient", "绿盾", "dlp", "桌面管理", "edr", "安全客户端", "深信服",
            "字体库", "codec", "解码器", "插件", "plugin",
            "service pack", "update for", "hotfix", "修补程序",
            "intel(r)", "nvidia", "geforce", "amd chipset", "amd software", "realtek",
            "webview2", "edge webview", "electron runtime"
        };

        public static bool IsSystem(AppEntry e)
        {
            if (e.UninstallString == "") return true;    // 没有卸载命令的注册表残留
            string t = (e.Name + " " + e.Publisher).ToLower();
            foreach (string p in sysPatterns)
            {
                if (t.Contains(p)) return true;
            }
            if (e.Publisher.ToLower().Contains("microsoft"))
            {
                string n = e.Name.ToLower();
                if (n.Contains("update") || n.Contains("hotfix") || n.Contains("sdk") ||
                    n.Contains(".net") || n.Contains("redistributable") || n.Contains("runtime")) return true;
            }
            return false;
        }

        // 名字标准化：去括号/版本号/x86x64/纯数字词，取核心词干
        public static string Stem(string name)
        {
            string t = name.ToLower();
            int p = t.IndexOf('(');
            if (p > 0) t = t.Substring(0, p);
            p = t.IndexOf('（');
            if (p > 0) t = t.Substring(0, p);
            var keep = new List<string>();
            var sb = new StringBuilder();
            foreach (char c in t)
            {
                if (char.IsLetterOrDigit(c) || (c >= 0x4E00 && c <= 0x9FFF)) sb.Append(c);
                else if (sb.Length > 0) { FlushWord(keep, sb); }
            }
            FlushWord(keep, sb);
            return string.Join(" ", keep.ToArray());
        }

        private static void FlushWord(List<string> keep, StringBuilder sb)
        {
            if (sb.Length == 0) return;
            string w = sb.ToString();
            sb.Length = 0;
            bool allDigits = true;
            bool hasDot = false;
            foreach (char c in w)
            {
                if (!char.IsDigit(c)) { allDigits = false; if (c == '.') hasDot = true; }
            }
            if (allDigits && (hasDot || w.Length == 4)) return;          // 2019 / 14.29.30133
            if (allDigits) return;                                       // 64 / 32
            switch (w)
            {
                case "x86": case "x64": case "x32": case "amd64":
                case "arm": case "arm64": case "win": case "win32": case "win64":
                case "bit": case "bits": case "kb": case "v": case "version":
                case "sp": case "rtm": case "r": case "tm": case "ii":
                    return;
            }
            keep.Add(w);
        }

        // 这一组适不适合合并成一行
        public static bool Mergeable(List<AppEntry> group)
        {
            string[] hints = { "redistributable", "runtime", "运行库", "语言包", "language pack",
                               "update for", "hotfix", "service pack", "codec", "字体库", " sdk" };
            foreach (AppEntry e in group)
            {
                string n = e.Name.ToLower();
                foreach (string h in hints)
                {
                    if (n.Contains(h)) return true;
                }
            }
            return false;
        }

        // 组显示名：取第一个成员名，去掉版本尾巴和位数括号
        public static string GroupName(List<AppEntry> group)
        {
            string n = group[0].Name;
            int d = n.LastIndexOf(" - ");
            if (d > 0 && d > n.Length - 22) n = n.Substring(0, d);
            int p1 = n.IndexOf('(');
            if (p1 > 0) n = n.Substring(0, p1).Trim();
            int p2 = n.IndexOf('（');
            if (p2 > 0) n = n.Substring(0, p2).Trim();
            return n + "（" + group.Count + " 个）";
        }
    }

    // ---------- 已安装程序读取 ----------
    public static class AppLoader
    {
        // 受保护程序（学 Mole）：运行库/驱动/系统关键件，拒绝卸载防手滑
        private static string[] protectedPatterns =
        {
            "Microsoft Windows", "Windows Feature Experience Pack",
            "Microsoft Edge", "Microsoft Edge WebView2", "Windows Security",
            "Microsoft Visual C++ *", "Microsoft .NET *", ".NET Desktop Runtime*",
            "Microsoft Update Health Tools",
            "NVIDIA Graphics Driver*", "AMD Software*", "Intel*Driver*",
            "Windows Driver *", "Intel(R) *"
        };

        public static bool MatchesPattern(string name, string pattern)
        {
            // 仅支持 * 通配：按 * 切段，各段按顺序出现即命中
            string n = name.ToLower();
            string[] parts = pattern.ToLower().Split('*');
            int pos = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == "") continue;
                int idx = n.IndexOf(parts[i], pos, StringComparison.Ordinal);
                if (idx < 0) return false;
                pos = idx + parts[i].Length;
            }
            return true;
        }

        public static bool IsProtected(string name)
        {
            foreach (string p in protectedPatterns)
            {
                if (MatchesPattern(name, p)) return true;
            }
            return false;
        }

        public static List<AppEntry> Load()
        {
            var list = new List<AppEntry>();
            var spots = new List<Tuple<RegistryHive, RegistryView>>();
            spots.Add(Tuple.Create(RegistryHive.LocalMachine, RegistryView.Registry64));
            spots.Add(Tuple.Create(RegistryHive.LocalMachine, RegistryView.Registry32));
            spots.Add(Tuple.Create(RegistryHive.CurrentUser, RegistryView.Default));
            spots.Add(Tuple.Create(RegistryHive.CurrentUser, RegistryView.Registry32));   // 32 位 HKCU（学 Mole 补扫）

            foreach (var spot in spots)
            {
                try
                {
                    using (RegistryKey baseKey = RegistryKey.OpenBaseKey(spot.Item1, spot.Item2))
                    using (RegistryKey un = baseKey.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall"))
                    {
                        if (un == null) continue;
                        foreach (string sub in un.GetSubKeyNames())
                        {
                            try
                            {
                                using (RegistryKey k = un.OpenSubKey(sub))
                                {
                                    if (k == null) continue;
                                    if (IsFlagSet(k, "SystemComponent")) continue;
                                    if (IsFlagSet(k, "NoRemove")) continue;                    // 发布商声明不可卸载（学 Mole）
                                    string name = k.GetValue("DisplayName") as string;
                                    if (string.IsNullOrWhiteSpace(name)) continue;
                                    string uns = (k.GetValue("UninstallString") as string ?? "").Trim();
                                    string quiet = (k.GetValue("QuietUninstallString") as string ?? "").Trim();
                                    if (uns == "" && quiet == "") continue;                     // 没有任何卸载命令的跳过
                                    // 补丁/更新条目跳过（学 Mole：ParentKeyName / ReleaseType / KB 号）
                                    if (!string.IsNullOrWhiteSpace(k.GetValue("ParentKeyName") as string)) continue;
                                    string releaseType = (k.GetValue("ReleaseType") as string ?? "");
                                    if (releaseType.IndexOf("Update", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        releaseType.IndexOf("Hotfix", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                                    string defVal = k.GetValue(null) as string ?? "";
                                    if (defVal.Length >= 6 && defVal.StartsWith("KB") && IsDigits(defVal.Substring(2, 6))) continue;

                                    AppEntry e = new AppEntry();
                                    e.Name = name.Trim();
                                    e.Publisher = (k.GetValue("Publisher") as string ?? "").Trim();
                                    e.Version = (k.GetValue("DisplayVersion") as string ?? "").Trim();
                                    long kb = ReadEstimatedSize(k);
                                    e.SizeKB = kb;
                                    e.SizeChecked = kb > 0;
                                    e.InstallDate = k.GetValue("InstallDate") as string ?? "";
                                    e.UninstallString = uns;
                                    e.QuietUninstallString = quiet;
                                    e.InstallLocation = TrimSlash(k.GetValue("InstallLocation") as string ?? "");
                                    e.DisplayIcon = (k.GetValue("DisplayIcon") as string ?? "").Trim();
                                    e.Url = (k.GetValue("URLInfoAbout") as string ?? "").Trim();
                                    if (e.Url == "") e.Url = (k.GetValue("HelpLink") as string ?? "").Trim();
                                    e.WindowsInstaller = IsFlagSet(k, "WindowsInstaller");
                                    e.Hive = spot.Item1;
                                    e.View = spot.Item2;
                                    e.RegPath = "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\" + sub;
                                    e.MergedKeys.Add(new RegRef { Hive = e.Hive, View = e.View, Path = e.RegPath });
                                    list.Add(e);
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }

            var result = MergeDuplicates(list);
            foreach (AppEntry e in result) e.Protected = IsProtected(e.Name);

            // 大小离谱校验（学 Mole #1717：厂商把字节写进 KB 字段会大 1000 倍）
            foreach (AppEntry e in result)
            {
                if (e.SizeKB > 10L * 1024 * 1024 && e.InstallLocation != "" && Directory.Exists(e.InstallLocation))
                {
                    long measured = Util.DirSize(e.InstallLocation) / 1024;
                    if (measured > 0 && measured * 10 <= e.SizeKB)
                    {
                        e.SizeKB = measured;            // 实测值可信，取实测
                        e.SizeChecked = true;
                    }
                }
            }

            // 分类 + 合并同名系统组件（如十几个 VC++ 运行库）
            foreach (AppEntry e in result) e.Category = Classifier.IsSystem(e) ? "sys" : "app";
            var families = new Dictionary<string, List<AppEntry>>();
            foreach (AppEntry e in result)
            {
                if (e.Category != "sys") continue;
                string key = Classifier.Stem(e.Name) + "|" + Classifier.Stem(e.Publisher);
                List<AppEntry> g;
                if (!families.TryGetValue(key, out g)) { g = new List<AppEntry>(); families[key] = g; }
                g.Add(e);
            }
            var inGroup = new HashSet<AppEntry>();
            var final = new List<AppEntry>();
            foreach (List<AppEntry> g in families.Values)
            {
                if (g.Count > 1 && Classifier.Mergeable(g))
                {
                    AppEntry grp = new AppEntry();
                    grp.IsGroup = true;
                    grp.Members = g;
                    grp.Name = Classifier.GroupName(g);
                    grp.Publisher = g[0].Publisher;
                    foreach (AppEntry m in g)
                    {
                        grp.SizeKB += m.SizeKB;
                        if (string.Compare(m.InstallDate, grp.InstallDate, StringComparison.Ordinal) > 0)
                            grp.InstallDate = m.InstallDate;
                    }
                    grp.Category = "sys";
                    final.Add(grp);
                    foreach (AppEntry m in g) inGroup.Add(m);
                }
            }
            foreach (AppEntry e in result)
            {
                if (!inGroup.Contains(e)) final.Add(e);
            }
            final.Sort(delegate(AppEntry a, AppEntry b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); });
            return final;
        }

        private static bool IsFlagSet(RegistryKey k, string name)
        {
            object v = k.GetValue(name);
            if (v is int) return (int)v != 0;
            long n;
            if (v is string && long.TryParse(((string)v).Trim(), out n)) return n != 0;
            return false;
        }

        private static bool IsDigits(string s)
        {
            foreach (char c in s) if (!char.IsDigit(c)) return false;
            return s.Length > 0;
        }

        // EstimatedSize：DWORD >2GB 会读成负数（无符号溢出），字符串也能写（学 Mole）
        private static long ReadEstimatedSize(RegistryKey k)
        {
            object v = k.GetValue("EstimatedSize");
            if (v == null) return 0;
            if (v is int)
            {
                long n = (int)v;
                if (n < 0) n += 4294967296L;
                return n;
            }
            long parsed;
            if (v is string && long.TryParse(((string)v).Trim(), out parsed)) return parsed < 0 ? 0 : parsed;
            return 0;
        }

        // 合并去重（学 Mole）：同卸载命令 / 同名同版本同厂商 / 同名同安装目录 → 一个程序；
        // 两个不同安装目录永不合并（各自有卸载器）。信息更全的胜出，全部注册表键都记进 MergedKeys。
        private static int Score(AppEntry e)
        {
            int s = 0;
            if (e.InstallLocation != "") s += 4;
            if (e.SizeChecked) s += 2;
            if (e.UninstallString != "") s += 1;
            return s;
        }

        private static List<AppEntry> MergeDuplicates(List<AppEntry> list)
        {
            var kept = new List<AppEntry>();
            foreach (AppEntry a in list)
            {
                AppEntry match = null;
                foreach (AppEntry k in kept)
                {
                    if (a.InstallLocation != "" && k.InstallLocation != "" &&
                        !string.Equals(a.InstallLocation, k.InstallLocation, StringComparison.OrdinalIgnoreCase)) continue;
                    bool same =
                        (a.InstallLocation != "" && k.InstallLocation != "" &&
                         string.Equals(a.InstallLocation, k.InstallLocation, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(a.Name, k.Name, StringComparison.OrdinalIgnoreCase)) ||
                        (a.UninstallString != "" && string.Equals(a.UninstallString, k.UninstallString, StringComparison.OrdinalIgnoreCase)) ||
                        (string.Equals(a.Name, k.Name, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(a.Version, k.Version, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(a.Publisher, k.Publisher, StringComparison.OrdinalIgnoreCase));
                    if (same) { match = k; break; }
                }
                if (match == null)
                {
                    kept.Add(a);
                }
                else
                {
                    match.MergedKeys.AddRange(a.MergedKeys);
                    if (Score(a) > Score(match))
                    {
                        // 用信息更全的条目覆盖显示字段，保留 match 的 MergedKeys
                        var refs = match.MergedKeys;
                        match.Name = a.Name; match.Publisher = a.Publisher; match.Version = a.Version;
                        match.SizeKB = a.SizeKB; match.SizeChecked = a.SizeChecked;
                        match.InstallDate = a.InstallDate; match.UninstallString = a.UninstallString;
                        match.QuietUninstallString = a.QuietUninstallString;
                        match.InstallLocation = a.InstallLocation; match.DisplayIcon = a.DisplayIcon;
                        match.Url = a.Url; match.WindowsInstaller = a.WindowsInstaller;
                        match.Hive = a.Hive; match.View = a.View; match.RegPath = a.RegPath;
                        match.MergedKeys = refs;
                    }
                }
            }
            return kept;
        }

        public static string TrimSlash(string p)
        {
            p = (p ?? "").Trim().Trim('"');
            while (p.EndsWith("\\")) p = p.Substring(0, p.Length - 1);
            return p;
        }
    }

    // ---------- 图标提取 ----------
    public static class IconManager
    {
        private static Dictionary<string, int> cache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public static int GetIndex(string key)
        {
            int v;
            return cache.TryGetValue(key, out v) ? v : -1;
        }

        public static void SetIndex(string key, int idx) { cache[key] = idx; }

        // 解析 DisplayIcon："C:\x\y.exe,0" -> 路径
        public static string ParseIconPath(string s)
        {
            s = (s ?? "").Trim().Trim('"');
            if (s == "") return "";
            int comma = s.LastIndexOf(',');
            if (comma > 3)
            {
                string tail = s.Substring(comma + 1).Trim();
                int n;
                if (int.TryParse(tail, out n)) s = s.Substring(0, comma).Trim().Trim('"');
            }
            string low = s.ToLower();
            if (!(low.EndsWith(".exe") || low.EndsWith(".dll") || low.EndsWith(".ico"))) return "";
            return s;
        }

        // 后台线程调用：返回圆角图标位图，失败返回 null
        public static Bitmap Extract(string displayIcon, int size)
        {
            string path = ParseIconPath(displayIcon);
            if (path == "" || !File.Exists(path)) return null;
            try
            {
                using (Icon ic = Icon.ExtractAssociatedIcon(path))
                {
                    if (ic == null) return null;
                    return Round(ic.ToBitmap(), size);
                }
            }
            catch { return null; }
        }

        // 首字母占位图标
        public static Bitmap LetterIcon(string appName, int size)
        {
            char c = ' ';
            foreach (char ch in appName)
            {
                if (char.IsLetterOrDigit(ch) || (ch >= 0x4E00 && ch <= 0x9FFF)) { c = ch; break; }
            }
            if (c == ' ') c = 'A';
            Bitmap bmp = new Bitmap(size, size);
            int rad = Math.Max(4, size * 9 / 40);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath p = RoundPath(new Rectangle(0, 0, size - 1, size - 1), rad))
                using (Brush b = new SolidBrush(C.IconPh))
                {
                    g.FillPath(b, p);
                }
                string s = ("" + c).ToUpper();
                using (Font f = new Font("Segoe UI", size * 0.38F, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    SizeF sz = g.MeasureString(s, f);
                    using (Brush tb = new SolidBrush(Color.White))
                        g.DrawString(s, f, tb, (size - sz.Width) / 2f, (size - sz.Height) / 2f - 1);
                }
            }
            return bmp;
        }

        public static Bitmap Round(Bitmap src, int size)
        {
            try
            {
                Bitmap dst = new Bitmap(size, size);
                int rad = Math.Max(4, size * 9 / 40);
                using (Graphics g = Graphics.FromImage(dst))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    using (GraphicsPath p = RoundPath(new Rectangle(0, 0, size, size), rad))
                    {
                        g.SetClip(p);
                        g.DrawImage(src, new Rectangle(0, 0, size, size));
                    }
                }
                return dst;
            }
            catch { return null; }
        }

        public static GraphicsPath RoundPath(Rectangle r, int rad)
        {
            int d = rad * 2;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ---------- 工具 ----------
    public static class Util
    {
        // WinAPI：读取窗口样式（用于检测列表竖滚动条是否出现）
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        private const int GWL_STYLE = -16;
        private const int WS_VSCROLL = 0x00200000;

        // 列表列宽精确适配：有竖滚动条时减去其宽度，杜绝多余的横向滚动条
        public static void SyncColumnWidth(ListView lv)
        {
            if (lv == null || lv.Columns.Count == 0 || lv.IsHandleCreated == false) return;
            try
            {
                int style = GetWindowLong(lv.Handle, GWL_STYLE);
                bool vScroll = (style & WS_VSCROLL) != 0;
                int w = lv.ClientSize.Width;
                if (vScroll) w -= SystemInformation.VerticalScrollBarWidth;
                if (w < 50) w = 50;
                if (lv.Columns[0].Width != w) lv.Columns[0].Width = w;
            }
            catch { }
        }

        private static float uiScale = 0f;

        // 全局界面缩放：按屏幕工作区高度算，4K 屏自动放大（不依赖系统 DPI 设置）
        public static float UiScale
        {
            get
            {
                if (uiScale <= 0f)
                {
                    try
                    {
                        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
                        uiScale = wa.Height / 1150f;
                    }
                    catch { uiScale = 1f; }
                    if (uiScale < 1f) uiScale = 1f;
                    if (uiScale > 2.6f) uiScale = 2.6f;
                }
                return uiScale;
            }
        }

        public static string FormatKB(long kb)
        {
            if (kb >= 1024 * 1024) return (kb / 1024.0 / 1024.0).ToString("0.0") + " GB";
            if (kb >= 1024) return Math.Round(kb / 1024.0) + " MB";
            if (kb > 0) return "＜1 MB";
            return "";
        }

        public static string FmtDate(string s)
        {
            if (s == null || s.Length != 8) return s == null ? "" : s;
            return s.Substring(0, 4) + "-" + s.Substring(4, 2) + "-" + s.Substring(6, 2);
        }

        public static long DirSize(string dir)
        {
            long total = 0;
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0)
            {
                string d = stack.Pop();
                try
                {
                    foreach (string f in Directory.GetFiles(d))
                    {
                        try
                        {
                            FileInfo fi = new FileInfo(f);
                            if ((fi.Attributes & FileAttributes.ReparsePoint) == 0) total += fi.Length;
                        }
                        catch { }
                    }
                    foreach (string sd in Directory.GetDirectories(d))
                    {
                        try
                        {
                            DirectoryInfo di = new DirectoryInfo(sd);
                            if ((di.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push(sd);
                        }
                        catch { }
                    }
                }
                catch { }
            }
            return total;
        }

        public static bool ParseUninstallString(string s, out string exe, out string args)
        {
            exe = ""; args = "";
            if (string.IsNullOrWhiteSpace(s)) return false;
            s = s.Trim();
            if (s.StartsWith("\""))
            {
                int q = s.IndexOf('"', 1);
                if (q < 0) return false;
                exe = s.Substring(1, q - 1);
                args = s.Substring(q + 1).Trim();
            }
            else
            {
                int i = s.IndexOf(".exe ", StringComparison.OrdinalIgnoreCase);
                if (i >= 0) { exe = s.Substring(0, i + 4); args = s.Substring(i + 5).Trim(); }
                else if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) { exe = s; args = ""; }
                else
                {
                    int sp = s.IndexOf(' ');
                    if (sp < 0) { exe = s; args = ""; }
                    else { exe = s.Substring(0, sp); args = s.Substring(sp + 1).Trim(); }
                }
            }
            string low = exe.ToLower();
            if (low == "msiexec.exe" || low.EndsWith("\\msiexec.exe"))
                exe = Path.Combine(Environment.SystemDirectory, "msiexec.exe");
            return exe.Length > 0;
        }

        public static int RunHidden(string fileName, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = fileName;
                psi.Arguments = args;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit();
                    return p.ExitCode;
                }
            }
            catch { return -1; }
        }

        public static bool DeleteDir(string path)
        {
            // 用系统 rmdir 递归删除：不会跟着 junction/符号链接钻进目标目录
            // （.NET Framework 的 Directory.Delete(recursive) 会跟随链接，有误删风险）
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    ClearAttributes(path);
                    int rc = RunHidden(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                        "/c rmdir /s /q \"" + path + "\"");
                    if (rc == 0 && !Directory.Exists(path)) return true;
                }
                catch { }
                Thread.Sleep(350);
            }
            return Directory.Exists(path);
        }

        // 只清普通文件的只读属性；跳过 junction/重解析点（不动链接目标）
        private static void ClearAttributes(string dir)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                }
            }
            catch { }
            try
            {
                foreach (string sd in Directory.GetDirectories(dir))
                {
                    try
                    {
                        DirectoryInfo di = new DirectoryInfo(sd);
                        if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;   // 链接不跟进
                        ClearAttributes(sd);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    // ---------- 卸载方式规划（学 Mole：优先静默，识别安装器类型） ----------
    public class LaunchPlan
    {
        public string Exe = "";
        public string Args = "";
        public string Kind = "";
        public string KindText = "";
    }

    public static class Planner
    {
        private static readonly System.Text.RegularExpressions.Regex guidRx =
            new System.Text.RegularExpressions.Regex(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}");
        private static readonly System.Text.RegularExpressions.Regex silentFlagRx =
            new System.Text.RegularExpressions.Regex(@"(^|\s)[/-](quiet|passive|silent|q|s)(\s|$)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // MSI 产品码：键名里的 GUID 优先，其次卸载命令里的
        public static string MsiProductCode(AppEntry e)
        {
            if (e.RegPath != "")
            {
                string leaf = e.RegPath.Substring(e.RegPath.LastIndexOf('\\') + 1);
                var m = guidRx.Match(leaf);
                if (m.Success) return m.Value.ToUpperInvariant();
            }
            bool isMsi = e.WindowsInstaller;
            var m2 = guidRx.Match(e.UninstallString);
            if (m2.Success && e.UninstallString.ToLower().Contains("msiexec")) isMsi = true;
            if (isMsi && m2.Success) return m2.Value.ToUpperInvariant();
            return "";
        }

        // Inno Setup 卸载器：unins000.exe 且旁边有 unins000.dat（学 Mole）
        public static bool IsInno(string file)
        {
            try
            {
                string fn = Path.GetFileName(file).ToLower();
                if (fn.Length != 12 || !fn.StartsWith("unins") || !fn.EndsWith(".exe")) return false;
                if (!IsDigits(fn.Substring(5, 3))) return false;
                return File.Exists(file.Substring(0, file.Length - 4) + ".dat");
            }
            catch { return false; }
        }

        private static bool IsDigits(string s)
        {
            foreach (char c in s) if (!char.IsDigit(c)) return false;
            return true;
        }

        // NSIS 卸载器：读文件头 1MB 找 "Nullsoft" 标记（不看文件名，学 Mole）
        public static bool IsNsis(string file)
        {
            try
            {
                if (!file.ToLower().EndsWith(".exe") || !File.Exists(file)) return false;
                using (FileStream fs = File.OpenRead(file))
                {
                    byte[] buf = new byte[1048576];
                    int read = fs.Read(buf, 0, buf.Length);
                    return System.Text.Encoding.ASCII.GetString(buf, 0, read).Contains("Nullsoft");
                }
            }
            catch { return false; }
        }

        // Steam 卸载器保持弹窗：它的警告（游戏会一起删）必须让用户看到（学 Mole）
        private static bool IsSteamClient(AppEntry e, string file)
        {
            if (e.Name != "Steam") return false;
            try
            {
                string folder = Path.GetDirectoryName(file);
                return folder != null && File.Exists(Path.Combine(folder, "steam.exe"));
            }
            catch { return false; }
        }

        public static LaunchPlan Plan(AppEntry e)
        {
            // 1) MSI：msiexec /passive 半静默（有进度条不用点击），禁止自动重启
            string code = MsiProductCode(e);
            if (code != "")
            {
                return new LaunchPlan
                {
                    Exe = Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                    Args = "/x " + code + " /passive REBOOT=ReallySuppress /norestart",
                    Kind = "msi",
                    KindText = "MSI 半静默卸载"
                };
            }

            // 2) 注册表自带的静默卸载命令（QuietUninstallString）
            string qexe, qargs;
            if (Util.ParseUninstallString(e.QuietUninstallString, out qexe, out qargs) && qexe != "" && File.Exists(qexe))
            {
                return new LaunchPlan { Exe = qexe, Args = qargs, Kind = "quiet", KindText = "静默卸载（注册表自带命令）" };
            }

            // 3) 常规卸载命令 + 安装器识别
            string exe, args;
            if (!Util.ParseUninstallString(e.UninstallString, out exe, out args) || exe == "" || !File.Exists(exe))
                return null;
            if (IsInno(exe))
            {
                if (args.IndexOf("SILENT", StringComparison.OrdinalIgnoreCase) < 0)
                    args = (args + " /SILENT /SUPPRESSMSGBOXES /NORESTART").Trim();
                return new LaunchPlan { Exe = exe, Args = args, Kind = "inno", KindText = "静默卸载（Inno Setup）" };
            }
            if (!silentFlagRx.IsMatch(args) && IsNsis(exe) && !IsSteamClient(e, exe))
            {
                args = (args + " /S").Trim();
                return new LaunchPlan { Exe = exe, Args = args, Kind = "nsis", KindText = "静默卸载（NSIS）" };
            }
            return new LaunchPlan { Exe = exe, Args = args, Kind = "gui", KindText = "交互卸载（请在弹出的窗口中确认）" };
        }
    }

    // ---------- 启动项管理（数据位置学 Mole：3个Run键 + 2个启动文件夹 + StartupApproved 状态） ----------
    public class StartupEntry
    {
        public string Name;
        public string Command;
        public string Source;              // HKCU / HKLM / HKLM(32位) / 启动文件夹(当前用户) / 启动文件夹(全部用户)
        public bool IsFolder;              // 启动文件夹项（删除走回收站）
        public RegistryHive Hive;
        public RegistryView View;
        public bool Enabled;
        public bool IsSystem;              // 命令位于 C:\Windows 下 → 禁止删除（可禁用）
        public string FilePath;            // 文件夹项的文件路径
        public int IconIndex = -1;
    }

    public static class StartupManager
    {
        private const string RunKey = "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run";
        private const string ApprovedRoot = "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer\\StartupApproved";
        // 禁用状态字节：首字节 3/7/0x0B（奇数）= 已禁用；2/6/0x0A（偶数）或值不存在 = 启用（任务管理器同款机制）
        private static readonly byte[] DisableBytes = new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

        public static List<StartupEntry> Load()
        {
            var list = new List<StartupEntry>();
            AddRuns(list, RegistryHive.CurrentUser, RegistryView.Default, "HKCU", "Run");
            AddRuns(list, RegistryHive.LocalMachine, RegistryView.Registry64, "HKLM", "Run");
            AddRuns(list, RegistryHive.LocalMachine, RegistryView.Registry32, "HKLM(32位)", "Run32");
            AddFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.Startup), "启动文件夹(当前用户)", RegistryHive.CurrentUser);
            AddFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "启动文件夹(全部用户)", RegistryHive.LocalMachine);
            return list;
        }

        private static void AddRuns(List<StartupEntry> list, RegistryHive hive, RegistryView view, string label, string approvedName)
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                using (RegistryKey k = baseKey.OpenSubKey(RunKey))
                {
                    if (k == null) return;
                    string approvedPath = ApprovedRoot + "\\" + approvedName;
                    foreach (string vn in k.GetValueNames())
                    {
                        string data = (k.GetValue(vn) ?? "").ToString();
                        if (data == "") continue;
                        StartupEntry e = new StartupEntry();
                        e.Name = vn;
                        e.Command = data;
                        e.Source = label;
                        e.IsFolder = false;
                        e.Hive = hive;
                        e.View = view;
                        e.Enabled = !IsApprovedDisabled(hive, view, approvedPath, vn);
                        e.IsSystem = CommandUnderWindows(data);
                        list.Add(e);
                    }
                }
            }
            catch { }
        }

        private static void AddFolder(List<StartupEntry> list, string folder, string label, RegistryHive approvedHive)
        {
            try
            {
                if (folder == "" || !Directory.Exists(folder)) return;
                string approvedPath = ApprovedRoot + "\\StartupFolder";
                foreach (string f in Directory.GetFiles(folder))
                {
                    string ext = Path.GetExtension(f).ToLower();
                    if (ext != ".lnk" && ext != ".exe" && ext != ".cmd" && ext != ".bat") continue;
                    StartupEntry e = new StartupEntry();
                    e.Name = Path.GetFileName(f);
                    e.Command = f;
                    e.Source = label;
                    e.IsFolder = true;
                    e.Hive = approvedHive;
                    e.View = RegistryView.Default;
                    e.FilePath = f;
                    e.Enabled = !IsApprovedDisabled(approvedHive, RegistryView.Default, approvedPath, e.Name);
                    e.IsSystem = CommandUnderWindows(f);
                    list.Add(e);
                }
            }
            catch { }
        }

        private static bool IsApprovedDisabled(RegistryHive hive, RegistryView view, string approvedPath, string valueName)
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                using (RegistryKey k = baseKey.OpenSubKey(approvedPath))
                {
                    if (k == null) return false;
                    byte[] b = k.GetValue(valueName) as byte[];
                    if (b == null || b.Length < 1) return false;
                    return (b[0] & 1) == 1;      // 首字节奇数 = 已禁用
                }
            }
            catch { return false; }
        }

        private static bool CommandUnderWindows(string command)
        {
            string exe, args;
            if (!Util.ParseUninstallString(command, out exe, out args)) return false;
            if (exe == "") return false;
            try
            {
                string full = Path.GetFullPath(exe);
                string win = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
                return full.StartsWith(win.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        // 切换启用/禁用（写/删 StartupApproved，与任务管理器等价，完全可逆）
        // 返回切换后的状态；失败返回原状态
        public static bool Toggle(StartupEntry e, out string err)
        {
            err = "";
            string approvedPath = e.IsFolder ? ApprovedRoot + "\\StartupFolder" : ApprovedRoot + "\\" + ApprovedNameFor(e);
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(e.Hive, e.View))
                {
                    if (e.Enabled)
                    {
                        // 禁用：写入禁用标记
                        using (RegistryKey k = baseKey.CreateSubKey(approvedPath))
                        {
                            if (k == null) { err = "无法写入禁用标记"; return e.Enabled; }
                            k.SetValue(e.Name, DisableBytes, RegistryValueKind.Binary);
                        }
                        Logger.Write("STARTUP-OFF", e.Name, e.Source);
                        return false;
                    }
                    else
                    {
                        // 启用：删除禁用标记（回到默认启用）
                        using (RegistryKey k = baseKey.OpenSubKey(approvedPath, true))
                        {
                            if (k != null) k.DeleteValue(e.Name, false);
                        }
                        Logger.Write("STARTUP-ON", e.Name, e.Source);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return e.Enabled;
            }
        }

        private static string ApprovedNameFor(StartupEntry e)
        {
            if (e.Hive == RegistryHive.LocalMachine && e.View == RegistryView.Registry32) return "Run32";
            return "Run";
        }

        // 删除启动项：文件夹项进回收站；注册表项先备份 .reg 再删值；同时清掉禁用标记
        // 返回 0=成功 1=系统项拒绝 2=失败
        public static int Delete(StartupEntry e, out string err)
        {
            err = "";
            if (e.IsSystem) { err = "系统启动项（命令位于 Windows 目录），只允许禁用，不允许删除"; return 1; }
            string approvedPath = e.IsFolder ? ApprovedRoot + "\\StartupFolder" : ApprovedRoot + "\\" + ApprovedNameFor(e);
            try
            {
                // 清禁用标记
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(e.Hive, e.View))
                using (RegistryKey ak = baseKey.OpenSubKey(approvedPath, true))
                {
                    if (ak != null) ak.DeleteValue(e.Name, false);
                }
                if (e.IsFolder)
                {
                    if (!File.Exists(e.FilePath)) return 0;
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(e.FilePath,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                        Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);
                    Logger.Write("STARTUP-DEL", e.FilePath, "回收站");
                }
                else
                {
                    // 备份整个 Run 键再删值
                    try
                    {
                        string backupDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reg备份");
                        if (!Directory.Exists(backupDir)) Directory.CreateDirectory(backupDir);
                        string hiveArg = e.Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
                        string fileName = "startup_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".reg";
                        Util.RunHidden("reg.exe", "export \"" + hiveArg + "\\" + RunKey + "\" \"" + Path.Combine(backupDir, fileName) + "\" /y");
                        Logger.Write("REG-BAK", RunKey, fileName);
                    }
                    catch { }
                    using (RegistryKey baseKey = RegistryKey.OpenBaseKey(e.Hive, e.View))
                    using (RegistryKey k = baseKey.OpenSubKey(RunKey, true))
                    {
                        if (k != null) k.DeleteValue(e.Name, false);
                    }
                    Logger.Write("STARTUP-DEL", e.Name, e.Source);
                }
                return 0;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return 2;
            }
        }
    }

    // ---------- 残留扫描 ----------
    public static class Scanner
    {
        public static List<Kw> Keywords(AppEntry e)
        {
            var kws = new List<Kw>();
            string name = e.Name.ToLower();
            kws.Add(new Kw { Text = name, IsName = true });
            string n2 = name;
            int lp = n2.IndexOf('(');
            if (lp > 1) n2 = n2.Substring(0, lp);
            n2 = n2.Trim();
            if (n2.Length >= 2 && n2 != name) kws.Add(new Kw { Text = n2, IsName = true });
            string[] suffixes = { "加速器", "助手", "管家", "浏览器", "输入法", "客户端", "下载器", "播放器", "模拟器" };
            foreach (string suf in suffixes)
            {
                if (n2.EndsWith(suf) && n2.Length > suf.Length + 1)
                {
                    kws.Add(new Kw { Text = n2.Substring(0, n2.Length - suf.Length), IsName = true });
                    break;
                }
            }
            var sb = new StringBuilder();
            foreach (char c in n2)
            {
                if (char.IsLetterOrDigit(c)) sb.Append(c);
                else if (sb.Length > 0) { FlushToken(kws, sb, true); }
            }
            FlushToken(kws, sb, true);
            string pub = e.Publisher.ToLower();
            string[] strip = { "corporation", "co.,", "co.", "ltd", "inc", "limited", "company", "group",
                               "technologies", "technology", "software", "computer", "networks", "games",
                               "公司", "有限", "责任", "网络", "科技", "技术", "集团" };
            foreach (string w in strip) pub = pub.Replace(w, " ");
            sb = new StringBuilder();
            foreach (char c in pub)
            {
                if (char.IsLetterOrDigit(c)) sb.Append(c);
                else if (sb.Length > 0) { FlushToken(kws, sb, false); }
            }
            FlushToken(kws, sb, false);
            if (e.InstallLocation != "")
            {
                string leaf = e.InstallLocation.ToLower();
                int sIdx = leaf.LastIndexOf('\\');
                if (sIdx >= 0) leaf = leaf.Substring(sIdx + 1);
                if (leaf.Length >= 2) kws.Add(new Kw { Text = leaf, IsName = true });
            }
            return kws;
        }

        private static void FlushToken(List<Kw> kws, StringBuilder sb, bool isName)
        {
            if (sb.Length == 0) return;
            string t = sb.ToString();
            sb.Length = 0;
            bool hasCjk = false;
            foreach (char c in t) if (c >= 0x4E00 && c <= 0x9FFF) { hasCjk = true; break; }
            int min = hasCjk ? 2 : 3;
            if (isName && t == "uu") min = 2;
            if (t.Length >= min)
            {
                foreach (Kw k in kws) if (k.Text == t && k.IsName == isName) return;
                kws.Add(new Kw { Text = t, IsName = isName });
            }
        }

        public static string MatchText(string text, List<Kw> kws)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string t = text.ToLower();
            foreach (Kw k in kws)
            {
                if (!k.IsName) continue;
                if (t.Contains(k.Text)) return "name";
            }
            foreach (Kw k in kws)
            {
                if (k.IsName) continue;
                if (t.Contains(k.Text)) return "vendor";
            }
            return null;
        }

        public static List<CleanItem> Scan(AppEntry e)
        {
            var items = new List<CleanItem>();
            List<Kw> kws = Keywords(e);
            string instLoc = e.InstallLocation;
            List<AppEntry> remaining = AppLoader.Load();

            try
            {
                if (instLoc != "" && Directory.Exists(instLoc))
                {
                    DirectoryInfo locInfo = new DirectoryInfo(instLoc);
                    bool isLink = (locInfo.Attributes & FileAttributes.ReparsePoint) != 0;
                    bool hasContent = !isLink &&
                        (Directory.GetFiles(instLoc).Length > 0 || Directory.GetDirectories(instLoc).Length > 0);
                    if (hasContent && !BelongsToRemaining(instLoc, remaining, e))
                        AddDir(items, instLoc, false, "安装目录");
                }
            }
            catch { }

            try { ScanRootDirs(items, kws, instLoc, remaining, e); } catch { }
            try { ScanStaleRegEntry(items, e); } catch { }
            try { ScanRunKeys(items, kws, instLoc); } catch { }
            try { ScanServices(items, kws, instLoc); } catch { }
            try { ScanTasks(items, kws, instLoc); } catch { }
            try { ScanShortcuts(items, kws); } catch { }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var uniq = new List<CleanItem>();
            foreach (CleanItem it in items)
            {
                string key = it.Kind + "|" + (it.DirPath ?? it.RegKeyPath ?? it.SvcName ?? it.TaskPath ?? it.FilePath ?? "") + "|" + (it.ValueName ?? "");
                if (seen.Add(key)) { it.Source = e.Name; uniq.Add(it); }
            }
            return uniq;
        }

        private static void AddDir(List<CleanItem> items, string path, bool vendorOnly, string note)
        {
            CleanItem it = new CleanItem();
            it.Kind = "目录";
            it.DirPath = path;
            long bytes = Util.DirSize(path);
            it.SizeText = Util.FormatKB(bytes / 1024);
            it.DefaultChecked = !vendorOnly;
            it.Title = path;
            it.Note = vendorOnly ? "同厂商目录，请确认" : note;
            // 学 Mole：目录里若有游戏存档/虚拟磁盘等不可再生内容，默认不勾选
            if (!vendorOnly && bytes > 0 && HasRiskMarkers(path))
            {
                it.DefaultChecked = false;
                it.Note = (note == "" ? "" : note + " · ") + "内含游戏存档/虚拟磁盘等数据，请确认";
            }
            items.Add(it);
        }

        // 快速检查目录浅层是否有"不可再生"标记：游戏目录、存档、虚拟磁盘（学 Mole content check，预算 2 层/1.5 秒）
        private static string[] riskDirNames = { "roms", "saves", "savegames", "states", "bios", "games", "gog games", "steamapps", ".egstore" };
        private static string[] riskFileExts = { ".vhdx", ".vhd", ".vmdk", ".vdi" };

        private static bool HasRiskMarkers(string dir)
        {
            try
            {
                var sw = StopwatchStart();
                var level0 = new DirectoryInfo(dir);
                foreach (FileSystemInfo fi in level0.EnumerateFileSystemInfos())
                {
                    if (sw.ElapsedMilliseconds > 1500) return false;    // 不确定就当没风险但不自动勾选由上层决定
                    if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (fi is DirectoryInfo)
                    {
                        string n = fi.Name.ToLower();
                        foreach (string r in riskDirNames) if (n == r) return true;
                    }
                    else
                    {
                        string ext = fi.Extension.ToLower();
                        foreach (string r in riskFileExts) if (ext == r) return true;
                    }
                }
                // 第二层
                foreach (DirectoryInfo d in level0.EnumerateDirectories())
                {
                    if (sw.ElapsedMilliseconds > 1500) return false;
                    if ((d.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (FileSystemInfo fi in d.EnumerateFileSystemInfos())
                    {
                        if (sw.ElapsedMilliseconds > 1500) return false;
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (fi is DirectoryInfo)
                        {
                            string n = fi.Name.ToLower();
                            foreach (string r in riskDirNames) if (n == r) return true;
                        }
                        else
                        {
                            string ext = fi.Extension.ToLower();
                            foreach (string r in riskFileExts) if (ext == r) return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static System.Diagnostics.Stopwatch StopwatchStart()
        {
            var sw = new System.Diagnostics.Stopwatch();
            sw.Start();
            return sw;
        }

        private static void ScanRootDirs(List<CleanItem> items, List<Kw> kws, string instLoc, List<AppEntry> remaining, AppEntry e)
        {
            var roots = new List<string>();
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    try { if (d.DriveType == DriveType.Fixed && d.IsReady) roots.Add(d.RootDirectory.FullName); } catch { }
                }
            }
            catch { }
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            skip.Add("windows"); skip.Add("users"); skip.Add("program files"); skip.Add("program files (x86)");
            skip.Add("programdata"); skip.Add("perflogs"); skip.Add("$recycle.bin"); skip.Add("system volume information");
            skip.Add("appdata"); skip.Add("local"); skip.Add("roaming"); skip.Add("microsoft"); skip.Add("common files");
            skip.Add("internet explorer"); skip.Add("windowsapps"); skip.Add("windows nt"); skip.Add("windows defender");
            skip.Add("temp"); skip.Add("driverstore"); skip.Add("drivers");
            // 学 Mole 补充的共享/安装器目录，永不作为残留
            skip.Add("package cache"); skip.Add("installer"); skip.Add("installshield installation information");
            skip.Add("downloaded installations"); skip.Add("uninstall information"); skip.Add("windowsapps");

            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                DirectoryInfo di = new DirectoryInfo(root);
                if (!di.Exists) continue;
                DirectoryInfo[] children;
                try { children = di.GetDirectories(); } catch { continue; }
                foreach (DirectoryInfo c in children)
                {
                    try
                    {
                        if (skip.Contains(c.Name)) continue;
                        if ((c.Attributes & FileAttributes.ReparsePoint) != 0) continue;   // junction/链接不扫不删
                        string hit = MatchText(c.Name, kws);
                        if (hit == null)
                        {
                            string cn = c.Name.ToLower();
                            if (cn.Length >= 2)
                            {
                                foreach (Kw k in kws)
                                {
                                    if (k.IsName && k.Text.Length >= 2 && k.Text != cn && k.Text.Contains(cn)) { hit = "name"; break; }
                                }
                            }
                        }
                        if (hit == null) continue;
                        if (instLoc != "" && c.FullName.StartsWith(instLoc + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                        if (BelongsToRemaining(c.FullName, remaining, e)) continue;
                        AddDir(items, c.FullName, hit != "name", hit != "name" ? "同厂商目录" : "残留目录");
                    }
                    catch { }
                }
            }
        }

        private static bool BelongsToRemaining(string dir, List<AppEntry> remaining, AppEntry self)
        {
            string d = dir.TrimEnd('\\').ToLower();
            foreach (AppEntry ra in remaining)
            {
                if (string.Equals(ra.Name, self.Name, StringComparison.OrdinalIgnoreCase)) continue;
                string loc = ra.InstallLocation;
                if (loc == "") continue;
                string l = loc.TrimEnd('\\').ToLower();
                if (l == d) return true;
                if (l.StartsWith(d + "\\")) return true;
                if (d.StartsWith(l + "\\")) return true;
            }
            return false;
        }

        private static void ScanStaleRegEntry(List<CleanItem> items, AppEntry e)
        {
            // 学 Mole：同一程序的所有注册表记录（MergedKeys）一起检查、一起清
            try
            {
                string exe, args;
                bool parsable = Util.ParseUninstallString(e.UninstallString, out exe, out args);
                if (parsable && File.Exists(exe)) return;      // 卸载器还在，不算僵尸
                foreach (RegRef r in e.MergedKeys)
                {
                    try
                    {
                        using (RegistryKey baseKey = RegistryKey.OpenBaseKey(r.Hive, r.View))
                        using (RegistryKey k = baseKey.OpenSubKey(r.Path))
                        {
                            if (k == null) continue;
                            CleanItem it = new CleanItem();
                            it.Kind = "卸载记录";
                            it.Title = e.Name;
                            it.Note = "程序已不在，注册表记录还留着";
                            it.DefaultChecked = true;
                            it.Hive = r.Hive; it.View = r.View; it.RegKeyPath = r.Path;
                            items.Add(it);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void ScanRunKeys(List<CleanItem> items, List<Kw> kws, string instLoc)
        {
            var runs = new List<Tuple<RegistryHive, RegistryView, string>>();
            runs.Add(Tuple.Create(RegistryHive.LocalMachine, RegistryView.Registry64, "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run"));
            runs.Add(Tuple.Create(RegistryHive.LocalMachine, RegistryView.Registry32, "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run"));
            runs.Add(Tuple.Create(RegistryHive.CurrentUser, RegistryView.Default, "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run"));
            foreach (var r in runs)
            {
                try
                {
                    using (RegistryKey baseKey = RegistryKey.OpenBaseKey(r.Item1, r.Item2))
                    using (RegistryKey k = baseKey.OpenSubKey(r.Item3))
                    {
                        if (k == null) continue;
                        foreach (string vn in k.GetValueNames())
                        {
                            string data = (k.GetValue(vn) ?? "").ToString();
                            string hit = MatchText(data, kws);
                            if (hit == null && instLoc != "" && data.ToLower().Contains(instLoc.ToLower())) hit = "name";
                            if (hit == "name" || (hit == "vendor" && data.ToLower().Contains(instLoc.ToLower())))
                            {
                                CleanItem it = new CleanItem();
                                it.Kind = "开机启动";
                                it.Title = vn + " = " + data;
                                it.Note = "指向已卸载程序";
                                it.DefaultChecked = hit == "name";
                                it.Hive = r.Item1; it.View = r.Item2; it.RegKeyPath = r.Item3; it.ValueName = vn;
                                items.Add(it);
                            }
                        }
                    }
                }
                catch { }
            }
        }

        private static void ScanServices(List<CleanItem> items, List<Kw> kws, string instLoc)
        {
            string[] queries = { "SELECT Name, DisplayName, PathName FROM Win32_SystemDriver",
                                 "SELECT Name, DisplayName, PathName FROM Win32_Service" };
            foreach (string q in queries)
            {
                try
                {
                    using (ManagementObjectSearcher s = new ManagementObjectSearcher(q))
                    using (ManagementObjectCollection res = s.Get())
                    {
                        foreach (ManagementObject mo in res)
                        {
                            try
                            {
                                string name = mo["Name"] as string ?? "";
                                string disp = mo["DisplayName"] as string ?? "";
                                string path = mo["PathName"] as string ?? "";
                                string hit = MatchText(name, kws);
                                if (hit == null) hit = MatchText(disp, kws);
                                if (hit == null) hit = MatchText(path, kws);
                                if (hit == null && instLoc != "" && path.ToLower().Contains(instLoc.ToLower())) hit = "name";
                                if (hit == null) continue;
                                CleanItem it = new CleanItem();
                                it.Kind = "服务/驱动";
                                it.Title = name + (disp != "" && disp.ToLower() != name.ToLower() ? "（" + disp + "）" : "");
                                it.Note = path != "" ? path : "";
                                it.DefaultChecked = hit == "name";
                                it.SvcName = name;
                                items.Add(it);
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            }
        }

        private static void ScanTasks(List<CleanItem> items, List<Kw> kws, string instLoc)
        {
            try
            {
                Type t = Type.GetTypeFromProgID("Schedule.Service");
                if (t == null) return;
                dynamic ts = Activator.CreateInstance(t);
                ts.Connect();
                dynamic root = ts.GetFolder("\\");
                WalkTaskFolder(root, kws, instLoc, items);
            }
            catch { }
        }

        private static void WalkTaskFolder(dynamic folder, List<Kw> kws, string instLoc, List<CleanItem> items)
        {
            string folderPath = folder.Path;
            IEnumerable tasks = GetComItems(folder.GetTasks(0));
            foreach (object o in tasks)
            {
                try
                {
                    dynamic task = o;
                    string tname = task.Name;
                    string full = (folderPath == "\\" ? "" : folderPath) + "\\" + tname;
                    bool hit = MatchText(tname, kws) != null;
                    if (!hit)
                    {
                        IEnumerable acts = GetComItems(task.Definition.Actions);
                        foreach (object a in acts)
                        {
                            try
                            {
                                dynamic act = a;
                                if (Convert.ToInt32(act.Type) == 0)
                                {
                                    string ap = (string)act.Path;
                                    if (MatchText(ap, kws) != null ||
                                        (instLoc != "" && ap.ToLower().Contains(instLoc.ToLower()))) { hit = true; break; }
                                }
                            }
                            catch { }
                        }
                    }
                    if (hit)
                    {
                        CleanItem it = new CleanItem();
                        it.Kind = "计划任务";
                        it.Title = full;
                        it.DefaultChecked = true;
                        it.TaskPath = full;
                        items.Add(it);
                    }
                }
                catch { }
            }
            IEnumerable subs = GetComItems(folder.GetFolders(0));
            foreach (object o in subs)
            {
                try { WalkTaskFolder((dynamic)o, kws, instLoc, items); } catch { }
            }
        }

        private static IEnumerable GetComItems(dynamic col)
        {
            var list = new List<object>();
            try
            {
                foreach (object x in col) list.Add(x);
                return list;
            }
            catch { }
            try
            {
                int n = Convert.ToInt32(col.Count);
                for (int i = 1; i <= n; i++) list.Add(col[i]);
            }
            catch { }
            return list;
        }

        private static void ScanShortcuts(List<CleanItem> items, List<Kw> kws)
        {
            var dirs = new List<string>();
            dirs.Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            dirs.Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
            dirs.Add(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
            dirs.Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms));
            foreach (string d in dirs)
            {
                if (d == "" || !Directory.Exists(d)) continue;
                try
                {
                    foreach (string f in Directory.GetFiles(d, "*.lnk", SearchOption.AllDirectories))
                    {
                        if (MatchText(Path.GetFileName(f), kws) == "name")
                        {
                            CleanItem it = new CleanItem();
                            it.Kind = "快捷方式";
                            it.Title = f;
                            it.DefaultChecked = true;
                            it.FilePath = f;
                            items.Add(it);
                        }
                    }
                }
                catch { }
            }
        }
    }

    // ---------- iOS 风格控件 ----------
    // 完全自绘的胶囊按钮（系统 Button 在视觉主题下文字渲染不可靠，全部自己画）
    public class FlatPill : Control
    {
        public int Radius = 15;
        private bool pressed = false;

        public FlatPill()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            TabStop = false;
            BackColor = C.Blue;
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 9F, FontStyle.Regular);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            using (GraphicsPath p = IconManager.RoundPath(new Rectangle(0, 0, Width, Height), Radius))
                Region = new Region(p);
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            pressed = true; Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            pressed = false; Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            pressed = false; Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Color bg = BackColor;
            if (pressed) bg = ControlPaint.Dark(bg, 0.03f);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = IconManager.RoundPath(new Rectangle(0, 0, Width - 1, Height - 1), Radius))
            using (Brush b = new SolidBrush(bg))
                e.Graphics.FillPath(b, p);
            if (Text.Length > 0)
                TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(0, 0, Width, Height), ForeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    // 圆角搜索条：灰底胶囊 + 放大镜 + 无边框输入框（占位文字用输入框自身文字模拟）
    public class SearchPanel : Panel
    {
        public TextBox Box;
        private bool placeholderOn = true;

        public SearchPanel()
        {
            Height = 36;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Box = new TextBox();
            Box.BorderStyle = BorderStyle.None;
            Box.BackColor = C.SearchBg;
            Box.ForeColor = C.Text2;
            Box.Font = new Font("Segoe UI", (float)Math.Round(13 * Util.UiScale), FontStyle.Regular, GraphicsUnit.Pixel);
            Box.Text = "搜索程序";
            Controls.Add(Box);
            Box.GotFocus += delegate
            {
                if (placeholderOn) { Box.Text = ""; Box.ForeColor = C.Text1; placeholderOn = false; }
            };
            Box.LostFocus += delegate
            {
                if (Box.Text == "") { placeholderOn = true; Box.Text = "搜索程序"; Box.ForeColor = C.Text2; }
            };
            OnResize(EventArgs.Empty);
        }

        // 真实筛选词（占位状态算空）
        public string Value
        {
            get { return placeholderOn ? "" : Box.Text; }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Box != null)
            {
                int boxLeft = Height / 2 + Height * 4 / 9 + 8;
                Box.Location = new Point(boxLeft, (Height - Box.PreferredHeight) / 2);
                Box.Width = Math.Max(20, Width - boxLeft - 12);
            }
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int rad = Math.Max(8, Height / 3);
            using (GraphicsPath p = IconManager.RoundPath(new Rectangle(0, 0, Width - 1, Height - 1), rad))
            using (Brush b = new SolidBrush(C.SearchBg))
                e.Graphics.FillPath(b, p);
            // 放大镜（按高度比例）
            int cx = Height / 2;
            int cy = Height / 2;
            int r = Math.Max(5, Height / 4);
            using (Pen pen = new Pen(C.Text2, 1.7f))
            {
                e.Graphics.DrawEllipse(pen, cx - r, cy - r, r * 2, r * 2);
                e.Graphics.DrawLine(pen, cx + r - 2, cy + r - 2, cx + r + r / 2, cy + r + r / 2);
            }
        }
    }

    // ---------- 主窗口（布局照抄 Mole 设计稿：深暖棕 + 顶部居中胶囊导航 + 页签） ----------
    public class MainForm : Form
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        private ExListView lv;
        private ImageList imgs;
        private SearchPanel search;
        private Label lblStats;
        private FlatPill pillUninstallTab;
        private FlatPill pillStartupTab;
        private FlatPill btnScope;
        private FlatPill btnSize;
        private FlatPill btnDate;
        private FlatPill btnRefresh;
        private FlatPill btnUninstall;
        private Panel navTrack;

        private bool startupTab = false;
        private int sortMode = 1;                       // 0名称 1大小(默认，照抄参考稿) 2日期
        private bool showSys = false;
        private List<AppEntry> all = new List<AppEntry>();
        private List<StartupEntry> startups = new List<StartupEntry>();
        private HashSet<string> checkedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private float dpi = 1f;
        private int rowH = 88, iconS = 48, checkW = 74, dateW = 132;

        private Font fName;
        private Font fSub;          // 等宽字体（版本 · 大小，照抄参考稿）
        private Font fStat;
        private int nameH = 22, subH = 16;

        public MainForm() : this(false) { }

        public MainForm(bool openStartup)
        {
            Text = "极速卸载";
            BackColor = C.Bg;
            StartPosition = FormStartPosition.CenterScreen;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Logger.LogFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "operations.log");

            dpi = Util.UiScale;
            rowH = (int)Math.Round(88 * dpi);
            iconS = (int)Math.Round(48 * dpi);
            checkW = (int)Math.Round(74 * dpi);
            dateW = (int)Math.Round(132 * dpi);
            fName = new Font("Segoe UI Semibold", (float)Math.Round(16 * dpi), FontStyle.Regular, GraphicsUnit.Pixel);
            fSub = new Font("Consolas", (float)Math.Round(12 * dpi), FontStyle.Regular, GraphicsUnit.Pixel);
            fStat = new Font("Segoe UI", (float)Math.Round(11.5 * dpi), FontStyle.Regular, GraphicsUnit.Pixel);
            nameH = TextRenderer.MeasureText("Ag中文gj", fName).Height;
            subH = TextRenderer.MeasureText("Ag中文gj", fSub).Height;

            int winW = (int)Math.Round(1200 * dpi);
            int winH = (int)Math.Round(850 * dpi);
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            if (winW > wa.Width * 0.95) winW = (int)(wa.Width * 0.95);
            if (winH > wa.Height * 0.95) winH = (int)(wa.Height * 0.95);
            Size = new Size(winW, winH);
            MinimumSize = new Size(700, 520);
            startupTab = openStartup;

            // ---------- 列表 ----------
            imgs = new ImageList();
            imgs.ImageSize = new Size(iconS, rowH);
            imgs.ColorDepth = ColorDepth.Depth32Bit;

            lv = new ExListView();
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.MultiSelect = false;
            lv.HeaderStyle = ColumnHeaderStyle.None;
            lv.BorderStyle = BorderStyle.None;
            lv.BackColor = C.Card;
            lv.Dock = DockStyle.Fill;
            lv.SmallImageList = imgs;
            lv.Columns.Add("item", 700);
            lv.OwnerDraw = true;
            lv.DrawItem += LvDraw;
            lv.DrawColumnHeader += delegate(object s, DrawListViewColumnHeaderEventArgs e) { e.DrawDefault = false; };
            lv.DrawSubItem += delegate(object s, DrawListViewSubItemEventArgs e) { e.DrawDefault = false; };
            lv.MouseClick += LvMouseClick;
            lv.MouseMove += delegate { lv.Cursor = Cursors.Hand; };
            lv.Resize += delegate { Util.SyncColumnWidth(lv); };

            // ---------- 顶部：居中胶囊导航（Logo + 卸载/启动项 页签） ----------
            var topBar = new Panel();
            topBar.Dock = DockStyle.Top;
            topBar.Height = (int)Math.Round(76 * dpi);
            topBar.BackColor = Color.Transparent;

            navTrack = new Panel();
            navTrack.Height = (int)Math.Round(46 * dpi);
            navTrack.BackColor = Color.Transparent;
            navTrack.Paint += delegate(object s, PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath p = IconManager.RoundPath(new Rectangle(0, 0, navTrack.Width - 1, navTrack.Height - 1), navTrack.Height / 2 - 1))
                using (Brush b = new SolidBrush(C.Pill))
                    e.Graphics.FillPath(b, p);
            };

            pillUninstallTab = new FlatPill();
            pillUninstallTab.Radius = (int)Math.Round(14 * dpi);
            pillUninstallTab.Size = new Size((int)Math.Round(82 * dpi), (int)Math.Round(34 * dpi));
            pillUninstallTab.Font = new Font("Segoe UI", (float)Math.Round(12.5 * dpi), FontStyle.Regular, GraphicsUnit.Pixel);
            pillUninstallTab.Text = "卸载";
            pillUninstallTab.Click += delegate { SwitchTab(false); };
            navTrack.Controls.Add(pillUninstallTab);

            pillStartupTab = new FlatPill();
            pillStartupTab.Radius = (int)Math.Round(14 * dpi);
            pillStartupTab.Size = new Size((int)Math.Round(94 * dpi), (int)Math.Round(34 * dpi));
            pillStartupTab.Font = new Font("Segoe UI", (float)Math.Round(12.5 * dpi), FontStyle.Regular, GraphicsUnit.Pixel);
            pillStartupTab.Text = "启动项";
            pillStartupTab.Click += delegate { SwitchTab(true); };
            navTrack.Controls.Add(pillStartupTab);

            topBar.Controls.Add(navTrack);

            btnRefresh = new FlatPill();
            btnRefresh.Radius = (int)Math.Round(19 * dpi);
            btnRefresh.Size = new Size((int)Math.Round(38 * dpi), (int)Math.Round(38 * dpi));
            btnRefresh.Font = new Font("Segoe UI", (float)Math.Round(15 * dpi), FontStyle.Regular, GraphicsUnit.Pixel);
            btnRefresh.BackColor = C.SearchBg;
            btnRefresh.ForeColor = C.Text2;
            btnRefresh.Text = "⟳";
            btnRefresh.Click += delegate { ReloadTab(); };
            topBar.Controls.Add(btnRefresh);

            btnUninstall = new FlatPill();
            btnUninstall.Radius = (int)Math.Round(16 * dpi);
            btnUninstall.Size = new Size((int)Math.Round(116 * dpi), (int)Math.Round(36 * dpi));
            btnUninstall.BackColor = C.RedOff;
            btnUninstall.ForeColor = Color.White;
            btnUninstall.Text = "卸载";
            btnUninstall.Enabled = false;
            btnUninstall.Click += delegate { BatchUninstall(); };
            topBar.Controls.Add(btnUninstall);

            topBar.Layout += delegate
            {
                int trackW = (int)Math.Round(206 * dpi);
                navTrack.Width = trackW;
                navTrack.Location = new Point((topBar.Width - trackW) / 2, (topBar.Height - navTrack.Height) / 2);
                int x = (int)Math.Round(12 * dpi);
                pillUninstallTab.Location = new Point(x, (navTrack.Height - pillUninstallTab.Height) / 2);
                x += pillUninstallTab.Width + (int)Math.Round(6 * dpi);
                pillStartupTab.Location = new Point(x, (navTrack.Height - pillStartupTab.Height) / 2);

                btnRefresh.Location = new Point(topBar.Width - btnRefresh.Width - (int)Math.Round(20 * dpi),
                    (topBar.Height - btnRefresh.Height) / 2);
                btnUninstall.Location = new Point(btnRefresh.Left - btnUninstall.Width - (int)Math.Round(10 * dpi),
                    (topBar.Height - btnUninstall.Height) / 2);
            };

            // ---------- 表头行：左统计 + 右（排序/筛选/搜索） ----------
            var headerRow = new Panel();
            headerRow.Dock = DockStyle.Top;
            headerRow.Height = (int)Math.Round(46 * dpi);
            headerRow.BackColor = Color.Transparent;

            lblStats = new Label();
            lblStats.AutoSize = true;
            lblStats.BackColor = Color.Transparent;
            lblStats.ForeColor = C.Text2;
            lblStats.Font = fStat;
            lblStats.Text = "正在读取…";
            lblStats.Location = new Point((int)Math.Round(26 * dpi), 0);
            lblStats.Height = headerRow.Height;
            lblStats.TextAlign = ContentAlignment.MiddleLeft;
            headerRow.Controls.Add(lblStats);

            btnSize = new FlatPill();
            btnSize.Radius = (int)Math.Round(9 * dpi);
            btnSize.Size = new Size((int)Math.Round(96 * dpi), (int)Math.Round(30 * dpi));
            btnSize.Font = new Font("Segoe UI", (float)Math.Round(11.5 * dpi), FontStyle.Regular, GraphicsUnit.Pixel);
            btnSize.Text = "App 大小 ↓";
            btnSize.Click += delegate { sortMode = (sortMode == 1) ? 0 : 1; RefreshAppRows(); };
            headerRow.Controls.Add(btnSize);

            btnDate = new FlatPill();
            btnDate.Radius = (int)Math.Round(9 * dpi);
            btnDate.Size = new Size((int)Math.Round(88 * dpi), (int)Math.Round(30 * dpi));
            btnDate.Font = new Font("Segoe UI", (float)Math.Round(11.5 * dpi), FontStyle.Regular, GraphicsUnit.Pixel);
            btnDate.Text = "安装日期";
            btnDate.Click += delegate { sortMode = (sortMode == 2) ? 0 : 2; RefreshAppRows(); };
            headerRow.Controls.Add(btnDate);

            btnScope = new FlatPill();
            btnScope.Radius = (int)Math.Round(9 * dpi);
            btnScope.Size = new Size((int)Math.Round(96 * dpi), (int)Math.Round(30 * dpi));
            btnScope.Font = new Font("Segoe UI", (float)Math.Round(11.5 * dpi), FontStyle.Regular, GraphicsUnit.Pixel);
            btnScope.Text = "仅应用";
            btnScope.Click += delegate { showSys = !showSys; RefreshAppRows(); };
            headerRow.Controls.Add(btnScope);

            search = new SearchPanel();
            search.Height = (int)Math.Round(34 * dpi);
            headerRow.Controls.Add(search);
            search.Box.TabStop = false;
            search.Box.TextChanged += delegate
            {
                if (startupTab) RefreshStartupRows(); else RefreshAppRows();
            };

            headerRow.Layout += delegate
            {
                int x = headerRow.Width - (int)Math.Round(20 * dpi);
                search.Location = new Point(x - search.Width, (headerRow.Height - search.Height) / 2);
                x = search.Left - (int)Math.Round(10 * dpi);
                btnScope.Location = new Point(x - btnScope.Width, (headerRow.Height - btnScope.Height) / 2);
                x = btnScope.Left - (int)Math.Round(8 * dpi);
                btnDate.Location = new Point(x - btnDate.Width, (headerRow.Height - btnDate.Height) / 2);
                x = btnDate.Left - (int)Math.Round(8 * dpi);
                btnSize.Location = new Point(x - btnSize.Width, (headerRow.Height - btnSize.Height) / 2);
            };
            headerRow.Resize += delegate { search.Width = (int)Math.Round(190 * dpi); };
            search.Width = (int)Math.Round(190 * dpi);

            Controls.Add(lv);
            Controls.Add(headerRow);
            Controls.Add(topBar);

            HandleCreated += delegate
            {
                try
                {
                    int dark = 0;
                    DwmSetWindowAttribute(Handle, 20, ref dark, 4);            // 浅色标题栏
                    int cap = Color.FromArgb(244, 245, 246).ToArgb();
                    DwmSetWindowAttribute(Handle, 35, ref cap, 4);             // 标题栏颜色
                    int txt = Color.FromArgb(31, 35, 41).ToArgb();
                    DwmSetWindowAttribute(Handle, 36, ref txt, 4);             // 标题文字颜色
                }
                catch { }
            };

            Load += delegate { SwitchTab(startupTab); };
        }

        // 深色渐变背景
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            try
            {
                using (LinearGradientBrush b = new LinearGradientBrush(ClientRectangle, C.BgTop, C.Bg, 90f))
                    e.Graphics.FillRectangle(b, ClientRectangle);
            }
            catch { base.OnPaintBackground(e); }
        }

        // ---------- 页签切换 ----------
        private void SwitchTab(bool st)
        {
            startupTab = st;
            pillUninstallTab.BackColor = !st ? C.Hover : C.Pill;
            pillUninstallTab.ForeColor = !st ? C.Blue : C.Text2;
            pillStartupTab.BackColor = st ? C.Hover : C.Pill;
            pillStartupTab.ForeColor = st ? C.Blue : C.Text2;
            btnUninstall.Visible = !st;
            btnSize.Visible = !st;
            btnDate.Visible = !st;
            btnScope.Visible = !st;
            ReloadTab();
            ActiveControl = lv;
        }

        private void ReloadTab()
        {
            if (startupTab) LoadStartupList();
            else RefreshList();
        }

        // ---------- 应用列表 ----------
        private void RefreshList()
        {
            try { all = AppLoader.Load(); }
            catch (Exception ex) { MessageBox.Show("读取程序列表失败：" + ex.Message, "极速卸载"); }
            LoadIconsAsync();
            RefreshAppRows();
        }

        private List<AppEntry> VisibleApps()
        {
            string[] words = search.Value.Trim().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new List<AppEntry>();
            foreach (AppEntry e in all)
            {
                if (!showSys && e.Category == "sys") continue;
                if (words.Length > 0)
                {
                    string hay = (e.Name + " " + e.Publisher + " " + e.Version).ToLower();
                    bool allHit = true;
                    foreach (string w in words)
                    {
                        if (hay.IndexOf(w, StringComparison.Ordinal) < 0) { allHit = false; break; }
                    }
                    if (!allHit) continue;
                }
                list.Add(e);
            }
            Comparison<AppEntry> cmp;
            if (sortMode == 1) cmp = delegate(AppEntry a, AppEntry b) { return b.SizeKB.CompareTo(a.SizeKB); };
            else if (sortMode == 2) cmp = delegate(AppEntry a, AppEntry b) { return string.Compare(b.InstallDate, a.InstallDate, StringComparison.Ordinal); };
            else cmp = delegate(AppEntry a, AppEntry b) { return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase); };
            list.Sort(cmp);
            return list;
        }

        private void RefreshAppRows()
        {
            List<AppEntry> visible = VisibleApps();
            lv.BeginUpdate();
            lv.Items.Clear();
            long totalKB = 0;
            foreach (AppEntry e in visible)
            {
                ListViewItem it = new ListViewItem(e.Name);
                it.Tag = e;
                lv.Items.Add(it);
                totalKB += e.SizeKB;
            }
            lv.EndUpdate();
            Util.SyncColumnWidth(lv);

            int sysCount = 0;
            foreach (AppEntry e in all) if (e.Category == "sys") sysCount++;
            lblStats.Text = "已安装 App " + visible.Count + " 个 · " + Util.FormatKB(totalKB)
                + (showSys ? "" : "（已隐藏 " + sysCount + " 个系统组件）");

            btnScope.Text = showSys ? "全部" : "仅应用";
            btnScope.BackColor = showSys ? C.Hover : C.Pill;
            btnScope.ForeColor = showSys ? C.Blue : C.Text2;
            btnSize.BackColor = sortMode == 1 ? C.Hover : C.Pill;
            btnSize.ForeColor = sortMode == 1 ? C.Blue : C.Text2;
            btnSize.Text = sortMode == 1 ? "App 大小 ↓" : "App 大小";
            btnDate.BackColor = sortMode == 2 ? C.Hover : C.Pill;
            btnDate.ForeColor = sortMode == 2 ? C.Blue : C.Text2;
            UpdateUninstallButton();
        }

        // ---------- 启动项列表 ----------
        private void LoadStartupList()
        {
            try { startups = StartupManager.Load(); }
            catch (Exception ex) { MessageBox.Show("读取启动项失败：" + ex.Message, "极速卸载"); }
            // 图标同步提取 + 本地缓存
            var cache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (StartupEntry e2 in startups)
            {
                string exe, args;
                Util.ParseUninstallString(e2.Command, out exe, out args);
                string key = exe != "" ? exe : "letter:" + e2.Name;
                int idx;
                if (!cache.TryGetValue(key, out idx))
                {
                    Bitmap use = exe != "" ? IconManager.Extract(exe, iconS) : null;
                    if (use == null) use = IconManager.LetterIcon(e2.Name, iconS);
                    imgs.Images.Add(use);
                    idx = imgs.Images.Count - 1;
                    cache[key] = idx;
                }
                e2.IconIndex = idx;
            }
            RefreshStartupRows();
        }

        private void RefreshStartupRows()
        {
            string[] words = search.Value.Trim().Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var visible = new List<StartupEntry>();
            foreach (StartupEntry e in startups)
            {
                if (words.Length > 0)
                {
                    string hay = (e.Name + " " + e.Command + " " + e.Source).ToLower();
                    bool allHit = true;
                    foreach (string w in words)
                    {
                        if (hay.IndexOf(w, StringComparison.Ordinal) < 0) { allHit = false; break; }
                    }
                    if (!allHit) continue;
                }
                visible.Add(e);
            }
            lv.BeginUpdate();
            lv.Items.Clear();
            foreach (StartupEntry e in visible)
            {
                ListViewItem it = new ListViewItem(e.Name);
                it.Tag = e;
                lv.Items.Add(it);
            }
            lv.EndUpdate();
            Util.SyncColumnWidth(lv);
            int disabled = 0;
            foreach (StartupEntry e in startups) if (!e.Enabled) disabled++;
            lblStats.Text = "启动项 " + startups.Count + " 项 · 已禁用 " + disabled + " 项";
        }

        // ---------- 图标后台加载（应用页） ----------
        private void LoadIconsAsync()
        {
            var todo = new List<AppEntry>();
            foreach (AppEntry e in all)
            {
                if (e.IconIndex >= 0) continue;
                string key = IconManager.ParseIconPath(e.DisplayIcon);
                int cached = key != "" ? IconManager.GetIndex(key) : -1;
                if (cached < 0) cached = IconManager.GetIndex("letter:" + e.Name);
                if (cached >= 0) { e.IconIndex = cached; continue; }
                todo.Add(e);
            }
            if (todo.Count == 0) { lv.Invalidate(); return; }
            Task.Run(delegate
            {
                foreach (AppEntry e in todo)
                {
                    AppEntry captured = e;
                    Bitmap bmp = IconManager.Extract(captured.DisplayIcon, iconS);
                    try
                    {
                        lv.BeginInvoke((MethodInvoker)delegate
                        {
                            string key = IconManager.ParseIconPath(captured.DisplayIcon);
                            int idx = key != "" ? IconManager.GetIndex(key) : -1;
                            if (idx < 0)
                            {
                                Bitmap use = bmp;
                                if (use == null)
                                {
                                    string lkey = "letter:" + captured.Name;
                                    idx = IconManager.GetIndex(lkey);
                                    if (idx < 0)
                                    {
                                        use = IconManager.LetterIcon(captured.Name, iconS);
                                        imgs.Images.Add(use);
                                        idx = imgs.Images.Count - 1;
                                        IconManager.SetIndex(lkey, idx);
                                    }
                                }
                                else
                                {
                                    imgs.Images.Add(use);
                                    idx = imgs.Images.Count - 1;
                                }
                                if (key != "") IconManager.SetIndex(key, idx);
                            }
                            captured.IconIndex = idx;
                            lv.Invalidate();
                        });
                    }
                    catch { break; }
                }
            });
        }

        // ---------- 自绘行 ----------
        private void LvDraw(object s, DrawListViewItemEventArgs e)
        {
            Rectangle b = e.Bounds;
            Graphics g = e.Graphics;
            bool selected = (e.State & ListViewItemStates.Selected) != 0;

            using (SolidBrush bg = new SolidBrush(selected ? C.Hover : C.Card))
                g.FillRectangle(bg, b);

            AppEntry app = e.Item != null ? e.Item.Tag as AppEntry : null;
            StartupEntry su = e.Item != null ? e.Item.Tag as StartupEntry : null;
            if (app == null && su == null) { e.DrawDefault = false; return; }

            // 图标
            int iconX = (int)Math.Round(26 * dpi);
            int iconY = b.Y + (b.Height - iconS) / 2;
            int iconIdx = app != null ? app.IconIndex : su.IconIndex;
            if (iconIdx >= 0)
            {
                try { g.DrawImage(imgs.Images[iconIdx], new Rectangle(iconX, iconY, iconS, iconS)); } catch { }
            }
            else
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int rad = Math.Max(4, iconS * 9 / 48);
                using (GraphicsPath p = IconManager.RoundPath(new Rectangle(iconX, iconY, iconS - 1, iconS - 1), rad))
                using (Brush pb = new SolidBrush(C.IconPh))
                    g.FillPath(pb, p);
            }

            // 文字区
            int textX = iconX + iconS + (int)Math.Round(16 * dpi);
            string name = app != null ? app.Name : su.Name;
            string sub;
            if (app != null)
            {
                string ver = app.Version != "" ? app.Version : "—";
                string sz = app.SizeKB > 0 ? Util.FormatKB(app.SizeKB) : "大小未知";
                sub = ver + "  ·  " + sz;
            }
            else
            {
                sub = su.Source + "  ·  " + su.Command;
            }
            int blockH = nameH + subH + (int)Math.Round(4 * dpi);
            int nameY = b.Y + (b.Height - blockH) / 2;
            int availW = b.Width - textX - checkW - dateW - (int)Math.Round(16 * dpi);

            TextRenderer.DrawText(g, name, fName,
                new Rectangle(new Point(textX, nameY), new Size(availW, nameH + 2)),
                C.Text1, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            TextRenderer.DrawText(g, sub, fSub,
                new Rectangle(new Point(textX, nameY + nameH + (int)Math.Round(2 * dpi)), new Size(availW, subH + 2)),
                C.Text2, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

            // 分隔线
            using (Pen pen = new Pen(C.Sep))
                g.DrawLine(pen, textX, b.Bottom - 1, b.Right - checkW - (int)Math.Round(20 * dpi), b.Bottom - 1);

            if (app != null)
            {
                // 日期列（右对齐，勾选框左侧）
                string dt = Util.FmtDate(app.InstallDate);
                if (dt != "")
                {
                    Rectangle dr = new Rectangle(b.Right - checkW - dateW - (int)Math.Round(8 * dpi),
                        b.Y + (b.Height - subH) / 2, dateW, subH + 2);
                    TextRenderer.DrawText(g, dt, fStat, dr, C.Text2,
                        TextFormatFlags.Right | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
                }
                // 方形勾选框（照抄参考稿：圆角方形描边）
                bool ck = checkedNames.Contains(app.Name);
                int cbS = (int)Math.Round(26 * dpi);
                int cbX = b.Right - cbS - (int)Math.Round(24 * dpi);
                int cbY = b.Y + (b.Height - cbS) / 2;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int cbR = (int)Math.Round(7 * dpi);
                if (ck)
                {
                    using (GraphicsPath p = IconManager.RoundPath(new Rectangle(cbX, cbY, cbS, cbS), cbR))
                    using (Brush fb = new SolidBrush(C.Blue))
                        g.FillPath(fb, p);
                    float w1 = 2.4f * dpi;
                    using (Pen cp = new Pen(Color.White, w1))
                    {
                        cp.StartCap = LineCap.Round;
                        cp.EndCap = LineCap.Round;
                        g.DrawLine(cp, cbX + cbS * 0.28f, cbY + cbS * 0.52f, cbX + cbS * 0.44f, cbY + cbS * 0.68f);
                        g.DrawLine(cp, cbX + cbS * 0.44f, cbY + cbS * 0.68f, cbX + cbS * 0.74f, cbY + cbS * 0.34f);
                    }
                }
                else
                {
                    using (Pen rp = new Pen(C.Ring, 1.8f * dpi))
                    {
                        GraphicsPath p = IconManager.RoundPath(new Rectangle(cbX, cbY, cbS, cbS), cbR);
                        g.DrawPath(rp, p);
                        p.Dispose();
                    }
                }
            }
            else
            {
                // iOS 开关（暗色）
                int swW = (int)Math.Round(48 * dpi);
                int swH = (int)Math.Round(30 * dpi);
                int swX = b.Right - swW - (int)Math.Round(22 * dpi);
                int swY = b.Y + (b.Height - swH) / 2;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int r = swH / 2;
                using (GraphicsPath track = IconManager.RoundPath(new Rectangle(swX, swY, swW, swH), r))
                using (Brush tb = new SolidBrush(su.Enabled ? C.Blue : Color.FromArgb(201, 205, 212)))
                    g.FillPath(tb, track);
                int knobR = swH / 2 - (int)Math.Round(2 * dpi);
                int knobX = su.Enabled ? swX + swW - knobR * 2 - (int)Math.Round(2.5 * dpi) : swX + (int)Math.Round(2.5 * dpi);
                using (Brush kb = new SolidBrush(Color.White))
                    g.FillEllipse(kb, knobX, swY + (int)Math.Round(2 * dpi), knobR * 2, knobR * 2);
            }
            e.DrawDefault = false;
        }

        // ---------- 点击交互 ----------
        private void LvMouseClick(object s, MouseEventArgs e)
        {
            ListViewItem it = lv.GetItemAt(e.X, e.Y);
            if (it == null) return;
            AppEntry app = it.Tag as AppEntry;
            StartupEntry su = it.Tag as StartupEntry;

            if (e.Button == MouseButtons.Left)
            {
                if (app != null)
                {
                    if (checkedNames.Contains(app.Name)) checkedNames.Remove(app.Name);
                    else checkedNames.Add(app.Name);
                    UpdateUninstallButton();
                    lv.Invalidate();
                }
                else if (su != null)
                {
                    string terr;
                    bool newState = StartupManager.Toggle(su, out terr);
                    if (terr != "")
                    {
                        MessageBox.Show("操作失败：" + terr, "极速卸载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                    su.Enabled = newState;
                    StatusFlash("已" + (su.Enabled ? "启用" : "禁用") + "：" + su.Name);
                    lv.Invalidate();
                }
            }
            else if (e.Button == MouseButtons.Right)
            {
                if (app != null) ShowAppMenu(app, e.Location);
                else if (su != null) ShowStartupMenu(su, e.Location);
            }
        }

        private void ShowAppMenu(AppEntry entry, Point pt)
        {
            ContextMenuStrip cms = NewMenu();
            ToolStripItem miFull = cms.Items.Add("复制应用信息（完整，用于查询）");
            miFull.Click += delegate { SetClipboard(BuildInfoText(entry), entry.Name + " 的信息已复制"); };
            ToolStripItem miName = cms.Items.Add("只复制名称");
            miName.Click += delegate { SetClipboard(entry.Name, "名称已复制"); };
            ToolStripItem miDir = cms.Items.Add("复制安装位置");
            miDir.Click += delegate { SetClipboard(entry.InstallLocation, "安装位置已复制"); };
            cms.Show(lv, pt);
        }

        private void ShowStartupMenu(StartupEntry entry, Point pt)
        {
            ContextMenuStrip cms = NewMenu();
            ToolStripItem miFull = cms.Items.Add("复制启动项信息（完整，用于查询）");
            miFull.Click += delegate { SetClipboard(BuildStartupInfoText(entry), entry.Name + " 的信息已复制"); };
            ToolStripItem miName = cms.Items.Add("只复制名称");
            miName.Click += delegate { SetClipboard(entry.Name, "名称已复制"); };
            ToolStripItem miCmd = cms.Items.Add("复制启动命令");
            miCmd.Click += delegate { SetClipboard(entry.Command, "启动命令已复制"); };
            cms.Items.Add(new ToolStripSeparator());
            ToolStripItem miDel = cms.Items.Add(entry.IsSystem ? "删除（系统项，将拒绝）" : "删除该启动项");
            miDel.Click += delegate
            {
                DialogResult dr = MessageBox.Show(
                    "确定删除启动项「" + entry.Name + "」吗？\n\n" +
                    (entry.IsFolder ? "文件将移入回收站，可还原。" : "删除前会自动备份注册表（reg备份 文件夹）。"),
                    "确认删除", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
                if (dr != DialogResult.OK) return;
                string err;
                int rc = StartupManager.Delete(entry, out err);
                if (rc == 0) LoadStartupList();
                else MessageBox.Show("删除失败：" + err, "极速卸载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            };
            cms.Show(lv, pt);
        }

        private ContextMenuStrip NewMenu()
        {
            ContextMenuStrip cms = new ContextMenuStrip();
            cms.Font = new Font("Segoe UI", (float)Math.Round(12.5 * dpi), FontStyle.Regular, GraphicsUnit.Pixel);
            cms.ShowImageMargin = false;
            cms.BackColor = C.Menu;
            cms.ForeColor = C.Text1;
            return cms;
        }

        // 状态栏临时提示（2.5 秒后恢复）
        private void StatusFlash(string msg)
        {
            lblStats.Text = msg;
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            t.Interval = 2500;
            t.Tick += delegate
            {
                t.Stop(); t.Dispose();
                if (startupTab) RefreshStartupRows(); else RefreshAppRows();
            };
            t.Start();
        }

        private void SetClipboard(string text, string doneMsg)
        {
            try { Clipboard.SetText(text); StatusFlash(doneMsg); }
            catch (Exception ex) { MessageBox.Show("复制失败：" + ex.Message, "极速卸载"); }
        }

        private string BuildInfoText(AppEntry e)
        {
            var sb = new StringBuilder();
            sb.AppendLine("【应用信息】");
            sb.AppendLine("名称：" + e.Name);
            if (e.Publisher != "") sb.AppendLine("发布者：" + e.Publisher);
            if (e.Version != "") sb.AppendLine("版本：" + e.Version);
            string sz = Util.FormatKB(e.SizeKB);
            if (sz != "") sb.AppendLine("大小：" + sz);
            string dt = Util.FmtDate(e.InstallDate);
            if (dt != "") sb.AppendLine("安装日期：" + dt);
            if (e.InstallLocation != "") sb.AppendLine("安装位置：" + e.InstallLocation);
            if (e.UninstallString != "") sb.AppendLine("卸载命令：" + e.UninstallString);
            string hive = e.Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
            string bitness = e.View == RegistryView.Registry32 ? "（32位视图）" : "";
            sb.AppendLine("注册表：" + hive + bitness + "\\" + e.RegPath);
            if (e.Url != "") sb.AppendLine("官网：" + e.Url);
            return sb.ToString().TrimEnd();
        }

        private string BuildStartupInfoText(StartupEntry e)
        {
            var sb = new StringBuilder();
            sb.AppendLine("【启动项信息】");
            sb.AppendLine("名称：" + e.Name);
            sb.AppendLine("来源：" + (e.IsFolder ? e.Source + "（文件夹）" : e.Source + "（注册表 Run）"));
            sb.AppendLine("状态：" + (e.Enabled ? "已启用" : "已禁用"));
            sb.AppendLine("命令：" + e.Command);
            if (e.IsSystem) sb.AppendLine("说明：系统项（命令位于 Windows 目录）");
            return sb.ToString().TrimEnd();
        }

        // ---------- 卸载 ----------
        private int CheckedInListCount()
        {
            int n = 0;
            foreach (AppEntry e in all) if (checkedNames.Contains(e.Name)) n++;
            return n;
        }

        private static bool AllKeysGone(AppEntry e)
        {
            try
            {
                foreach (RegRef r in e.MergedKeys)
                {
                    using (RegistryKey baseKey = RegistryKey.OpenBaseKey(r.Hive, r.View))
                    using (RegistryKey k = baseKey.OpenSubKey(r.Path))
                    {
                        if (k == null) continue;
                        string dn = k.GetValue("DisplayName") as string;
                        string us = (k.GetValue("UninstallString") as string ?? "").Trim();
                        string qs = (k.GetValue("QuietUninstallString") as string ?? "").Trim();
                        if (!string.IsNullOrWhiteSpace(dn) && (us != "" || qs != "")) return false;
                    }
                }
                return true;
            }
            catch { return false; }
        }

        private void UpdateUninstallButton()
        {
            int n = CheckedInListCount();
            if (n > 0)
            {
                btnUninstall.Text = "卸载 (" + n + ")";
                btnUninstall.Enabled = true;
                btnUninstall.BackColor = C.Red;
                btnUninstall.ForeColor = Color.White;
            }
            else
            {
                btnUninstall.Text = "卸载";
                btnUninstall.Enabled = false;
                btnUninstall.BackColor = C.RedOff;
                btnUninstall.ForeColor = C.Text2;
            }
        }

        private void BatchUninstall()
        {
            var list = new List<AppEntry>();
            foreach (AppEntry e in all) if (checkedNames.Contains(e.Name)) list.Add(e);
            if (list.Count == 0) return;
            RunUninstallBatch(list, true);
        }

        private async void RunUninstallBatch(List<AppEntry> selected, bool unused)
        {
            var apps = new List<AppEntry>();
            var blocked = new List<string>();
            Action<AppEntry> addOne = delegate(AppEntry x)
            {
                if (x.Protected) { blocked.Add(x.Name + "：受保护的系统组件（运行库/驱动），已拦截"); return; }
                apps.Add(x);
            };
            foreach (AppEntry e in selected)
            {
                if (e.IsGroup && e.Members != null)
                {
                    bool anyProtected = false;
                    foreach (AppEntry m in e.Members) if (m.Protected) { anyProtected = true; break; }
                    if (anyProtected) { blocked.Add(e.Name + "：含受保护的运行库组件，已整体拦截"); continue; }
                    foreach (AppEntry m in e.Members) apps.Add(m);
                }
                else addOne(e);
            }
            if (apps.Count == 0)
            {
                MessageBox.Show("选中的都是受保护的系统组件，已全部拦截：\n\n· " + string.Join("\n· ", blocked.ToArray()),
                    "极速卸载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                checkedNames.Clear();
                RefreshAppRows();
                return;
            }
            bool hasSys = false;
            foreach (AppEntry e in apps)
            {
                if (e.Category == "sys") { hasSys = true; break; }
            }

            string names = "";
            int shown = 0;
            foreach (AppEntry e in selected)
            {
                if (shown >= 8) break;
                names += "· " + e.Name + (e.Protected ? "（受保护，将跳过）" : "") + (e.IsGroup ? " → 将逐个卸载其中 " + e.Members.Count + " 个组件" : "") + "\n";
                shown++;
            }
            if (selected.Count > 8) names += "… 等共 " + selected.Count + " 项\n";
            string msg = "将依次卸载以下程序：\n\n" + names +
                "\n卸载方式：自动识别安装器类型，能静默的静默（MSI/Inno/NSIS），\n不能静默的会弹出官方窗口请你确认。\n全部完成后统一扫描残留，删除的文件先进回收站。";
            if (hasSys) msg += "\n⚠️ 其中包含系统组件，其他软件可能依赖它们，请确认后再继续。";
            if (MessageBox.Show(msg, "确认卸载", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return;

            SetBusy(true);
            var residue = new List<CleanItem>();
            var failed = new List<string>(blocked);
            bool batchStopped = false;
            try
            {
                for (int i = 0; i < apps.Count && !batchStopped; i++)
                {
                    AppEntry e = apps[i];
                    LaunchPlan plan = Planner.Plan(e);
                    if (plan == null)
                    {
                        failed.Add(e.Name + "：卸载程序已不存在，已转入手动清理");
                        Logger.Write("ZOMBIE", e.Name, e.UninstallString);
                    }
                    else
                    {
                        lblStats.Text = "正在卸载 " + (i + 1) + "/" + apps.Count + "：" + e.Name + "（" + plan.KindText + "）";
                        Logger.Write("UNINSTALL", e.Name, plan.KindText + "  " + plan.Exe + " " + plan.Args);
                        ProcessStartInfo psi = new ProcessStartInfo();
                        psi.FileName = plan.Exe;
                        psi.Arguments = plan.Args;
                        psi.UseShellExecute = true;
                        Process p = Process.Start(psi);
                        bool timedOut = false;
                        if (p != null)
                        {
                            await Task.Run(delegate
                            {
                                try { if (!p.WaitForExit(30 * 60 * 1000)) timedOut = true; }
                                catch { }
                                // Inno 卸载器会自我复制到临时目录重启执行：原进程退出 ≠ 卸载完成。
                                // 以注册表记录真正消失为准，最多再等 60 秒（同时避免两个卸载器撞单实例锁）
                                for (int w = 0; w < 30 && !timedOut; w++)
                                {
                                    if (AllKeysGone(e)) break;
                                    Thread.Sleep(2000);
                                }
                            });
                        }
                        if (timedOut)
                        {
                            failed.Add(e.Name + "：卸载超时（30 分钟），批次已停止");
                            Logger.Write("TIMEOUT", e.Name, "");
                            batchStopped = true;
                            break;
                        }
                        if (AllKeysGone(e)) Logger.Write("DONE", e.Name, plan.KindText);
                        else
                        {
                            failed.Add(e.Name + "：卸载记录仍在，可能取消了卸载");
                            Logger.Write("KEPT", e.Name, "记录仍在");
                        }
                    }
                    lblStats.Text = "正在扫描 " + e.Name + " 的残留…";
                    List<CleanItem> found = await Task.Run<List<CleanItem>>(delegate { return Scanner.Scan(e); });
                    residue.AddRange(found);
                }

                RefreshList();
                checkedNames.Clear();
                UpdateUninstallButton();

                string summary = "";
                if (failed.Count > 0)
                {
                    summary += "以下程序没有运行官方卸载器（程序本体已不在，残留见清理清单）：\n";
                    foreach (string f in failed) summary += "· " + f + "\n";
                    summary += "\n";
                }

                if (residue.Count == 0)
                {
                    MessageBox.Show(summary + "卸载完成！\n\n没有发现残留文件，很干净。", "极速卸载",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    if (summary != "") MessageBox.Show(summary, "极速卸载", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    using (ResidueForm form = new ResidueForm(residue))
                        form.ShowDialog(this);
                    RefreshList();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("卸载过程出错：" + ex.Message, "极速卸载", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            SetBusy(false);
            RefreshAppRows();
        }

        private void SetBusy(bool busy)
        {
            btnUninstall.Enabled = !busy && CheckedInListCount() > 0;
            search.Box.Enabled = !busy;
            btnScope.Enabled = !busy;
            btnSize.Enabled = !busy;
            btnDate.Enabled = !busy;
            btnRefresh.Enabled = !busy;
            pillUninstallTab.Enabled = !busy;
            pillStartupTab.Enabled = !busy;
            lv.Enabled = !busy;
            Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
        }
    }
    // 双缓冲 ListView
    public class ExListView : ListView
    {
        public ExListView() { DoubleBuffered = true; }

        // 隐藏原生滚动条的虚边？保持默认；双缓冲已够
    }

    // ---------- 残留清理窗口 ----------
    public class ResidueForm : Form
    {
        private CheckedListBox box;
        private FlatPill btnClean;
        private FlatPill btnAll;
        private FlatPill btnNone;
        private List<CleanItem> items;

        public ResidueForm(List<CleanItem> items)
        {
            this.items = items;
            float s = Util.UiScale;
            Text = "清理残留 - 极速卸载";
            Font = new Font("Segoe UI", (float)Math.Round(12 * s), FontStyle.Regular, GraphicsUnit.Pixel);
            BackColor = C.Bg;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size((int)Math.Round(820 * s), (int)Math.Round(560 * s));
            MinimumSize = new Size(640, 420);

            Label tip = new Label();
            tip.Text = "扫描到 " + items.Count + " 项疑似残留\n已默认勾选可信项目；标注「请确认」的请自行判断。";
            tip.Font = new Font("Segoe UI", (float)Math.Round(13 * s), FontStyle.Regular, GraphicsUnit.Pixel);
            tip.ForeColor = C.Text1;
            tip.Dock = DockStyle.Top;
            tip.Height = (int)Math.Round(58 * s);
            tip.Padding = new Padding((int)Math.Round(20 * s), (int)Math.Round(10 * s), 10, 0);

            box = new CheckedListBox();
            box.Dock = DockStyle.Fill;
            box.CheckOnClick = true;
            box.HorizontalScrollbar = true;
            box.BorderStyle = BorderStyle.None;
            box.BackColor = Color.White;
            box.Font = new Font("Segoe UI", (float)Math.Round(12.5 * s), FontStyle.Regular, GraphicsUnit.Pixel);
            box.ItemHeight = (int)Math.Round(26 * s);
            foreach (CleanItem it in items)
            {
                string text = "[" + it.Kind + "]  " + it.Title;
                if (it.SizeText != "") text += "  （" + it.SizeText + "）";
                if (it.Note != "") text += "  — " + it.Note;
                if (it.Source != "") text += "　（来自 " + it.Source + "）";
                int idx = box.Items.Add(text);
                box.SetItemCheckState(idx, it.DefaultChecked ? CheckState.Checked : CheckState.Unchecked);
            }

            btnClean = new FlatPill();
            btnClean.Radius = (int)Math.Round(16 * s);
            btnClean.Size = new Size((int)Math.Round(160 * s), (int)Math.Round(38 * s));
            btnClean.Font = new Font("Segoe UI", (float)Math.Round(13 * s), FontStyle.Regular, GraphicsUnit.Pixel);
            btnClean.BackColor = C.Red;
            btnClean.Text = "清理选中";
            btnClean.Click += delegate { DoClean(); };

            btnAll = new FlatPill();
            btnAll.Radius = (int)Math.Round(8 * s);
            btnAll.Size = new Size((int)Math.Round(64 * s), (int)Math.Round(30 * s));
            btnAll.Font = new Font("Segoe UI", (float)Math.Round(12 * s), FontStyle.Regular, GraphicsUnit.Pixel);
            btnAll.BackColor = C.SearchBg;
            btnAll.ForeColor = C.Text2;
            btnAll.Text = "全选";
            btnAll.Click += delegate { SetAll(true); };

            btnNone = new FlatPill();
            btnNone.Radius = (int)Math.Round(8 * s);
            btnNone.Size = new Size((int)Math.Round(76 * s), (int)Math.Round(30 * s));
            btnNone.Font = new Font("Segoe UI", (float)Math.Round(12 * s), FontStyle.Regular, GraphicsUnit.Pixel);
            btnNone.BackColor = C.SearchBg;
            btnNone.ForeColor = C.Text2;
            btnNone.Text = "全不选";
            btnNone.Click += delegate { SetAll(false); };

            var bottom = new Panel();
            bottom.Dock = DockStyle.Bottom;
            bottom.Height = (int)Math.Round(58 * s);
            bottom.BackColor = C.Bg;
            bottom.Controls.Add(btnAll);
            bottom.Controls.Add(btnNone);
            bottom.Controls.Add(btnClean);
            btnAll.Location = new Point((int)Math.Round(16 * s), (bottom.Height - btnAll.Height) / 2);
            btnNone.Location = new Point((int)Math.Round(88 * s), (bottom.Height - btnNone.Height) / 2);
            bottom.Layout += delegate
            {
                btnClean.Location = new Point(bottom.Width - btnClean.Width - (int)Math.Round(20 * s),
                    (bottom.Height - btnClean.Height) / 2);
            };

            box.ItemCheck += delegate { BeginInvoke((MethodInvoker)delegate { UpdateCleanText(); }); };

            Controls.Add(box);
            Controls.Add(tip);
            Controls.Add(bottom);
            UpdateCleanText();
        }

        private int CheckedCount()
        {
            int n = 0;
            foreach (int i in box.CheckedIndices) n++;
            return n;
        }

        private void UpdateCleanText()
        {
            btnClean.Text = "清理选中（" + CheckedCount() + "）";
        }

        private void SetAll(bool on)
        {
            for (int i = 0; i < box.Items.Count; i++)
                box.SetItemChecked(i, on);
        }

        private async void DoClean()
        {
            var todo = new List<CleanItem>();
            foreach (int i in box.CheckedIndices)
                todo.Add(items[i]);
            if (todo.Count == 0) return;

            btnClean.Enabled = false;
            btnAll.Enabled = false;
            btnNone.Enabled = false;
            var fails = new List<string>();

            foreach (CleanItem it in todo)
            {
                btnClean.Text = "正在清理…";
                bool ok = await Task.Run<bool>(delegate { return CleanOne(it); });
                if (!ok) fails.Add("[" + it.Kind + "] " + it.Title);
            }

            string msg = "清理完成！成功 " + (todo.Count - fails.Count) + " 项。";
            if (fails.Count > 0)
            {
                msg += "\n\n以下 " + fails.Count + " 项失败（可能被占用，重启电脑后再试）：\n";
                foreach (string f in fails) msg += "· " + f + "\n";
            }
            MessageBox.Show(msg, "极速卸载", MessageBoxButtons.OK,
                fails.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            DialogResult = DialogResult.OK;
            Close();
        }

        private bool CleanOne(CleanItem it)
        {
            try
            {
                if (it.Kind == "目录")
                {
                    if (!Directory.Exists(it.DirPath)) return true;
                    // 学 Mole：删除先入回收站，可反悔（不直接永久删除）
                    try
                    {
                        Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(it.DirPath,
                            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                            Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                            Microsoft.VisualBasic.FileIO.UICancelOption.DoNothing);
                        Logger.Write("RECYCLE", it.DirPath, it.Source);
                        return !Directory.Exists(it.DirPath);
                    }
                    catch (Exception rex)
                    {
                        Logger.Write("RECYCLE-FAIL", it.DirPath, rex.Message);
                        return false;
                    }
                }
                if (it.Kind == "卸载记录")
                {
                    // 先导出 .reg 备份再删（注册表没有回收站，备份就是反悔药）
                    try
                    {
                        string backupDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reg备份");
                        if (!Directory.Exists(backupDir)) Directory.CreateDirectory(backupDir);
                        string hiveArg = it.Hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
                        string fileName = "bak_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".reg";
                        Util.RunHidden("reg.exe", "export \"" + hiveArg + "\\" + it.RegKeyPath + "\" \"" + Path.Combine(backupDir, fileName) + "\" /y");
                        Logger.Write("REG-BAK", it.RegKeyPath, fileName);
                    }
                    catch { }
                    using (RegistryKey baseKey = RegistryKey.OpenBaseKey(it.Hive, it.View))
                    {
                        baseKey.DeleteSubKeyTree(it.RegKeyPath, false);
                    }
                    Logger.Write("REG-DEL", it.RegKeyPath, it.Source);
                    return true;
                }
                if (it.Kind == "开机启动")
                {
                    using (RegistryKey baseKey = RegistryKey.OpenBaseKey(it.Hive, it.View))
                    using (RegistryKey k = baseKey.OpenSubKey(it.RegKeyPath, true))
                    {
                        if (k != null) k.DeleteValue(it.ValueName, false);
                    }
                    Logger.Write("RUN-DEL", it.ValueName, it.Source);
                    return true;
                }
                if (it.Kind == "服务/驱动")
                {
                    bool ok = Util.RunHidden("sc.exe", "delete \"" + it.SvcName + "\"") == 0;
                    Logger.Write(ok ? "SVC-DEL" : "SVC-FAIL", it.SvcName, it.Source);
                    return ok;
                }
                if (it.Kind == "计划任务")
                {
                    bool ok = Util.RunHidden("schtasks.exe", "/Delete /TN \"" + it.TaskPath + "\" /F") == 0;
                    Logger.Write(ok ? "TASK-DEL" : "TASK-FAIL", it.TaskPath, it.Source);
                    return ok;
                }
                if (it.Kind == "快捷方式")
                {
                    File.Delete(it.FilePath);
                    Logger.Write("LNK-DEL", it.FilePath, it.Source);
                    return true;
                }
                return true;
            }
            catch (Exception ex)
            {
                Logger.Write("CLEAN-FAIL", it.Title, ex.Message);
                return false;
            }
        }
    }
}
