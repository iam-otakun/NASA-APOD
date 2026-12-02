// NASA APOD for Windows
// A system-tray app that shows NASA's Astronomy Picture of the Day in a
// popup by the tray — and quietly archives the original picture every
// day. It is the Windows sibling of the SwiftBar plugin
// swiftbar-nasa-apod and mirrors it feature for feature: the day's
// photo from the hero figure in front of the page's main heading
// (NASA's og:image is a fixed site template and is never used), the
// full-size original archived as "YYYY-MM-DD Title.jpg" with a
// same-named .txt holding the credit and the full explanation, video
// days archived as .mp4 (first frame shown in the popup), pure-black
// borders trimmed for display only, a Refresh that answers back
// ("Up to date!" / "Update successfully"), and an Archive submenu
// that owns the archive folder (default Pictures\NASA-Apod, stored
// in ~/.nasa-apod.conf — the same file format as the macOS plugin).
//
// Single-file C# (C# 5, .NET Framework 4.8), built with the framework's
// csc.exe — the same recipe as our BingWallpaper and NetworkSwitch
// tools. No SDK, no NuGet.
//
// Based on Jake Vossen's xbar plugin (MIT, (c) 2019 Jacob Vossen),
// revived and extended by Otakun and Dash. Idea by Fred (Otakun),
// code by Dash.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("NasaApod")]
[assembly: AssemblyProduct("NASA APOD for Windows")]
[assembly: AssemblyVersion("2.1.1.0")]
[assembly: AssemblyFileVersion("2.1.1.0")]

namespace NasaApod
{
    // ------------------------------------------------------------------
    // Settings: the archive config lives in ~/.nasa-apod.conf exactly
    // like the macOS plugin (one line, ARCHIVE_DIR=<path>; an empty
    // value disables archiving; a missing file means "not set up yet"
    // until the first run writes it). The last shown APOD date lives in
    // ~/.nasa-apod.state. App-internal settings (login autostart, last
    // update check) live in %AppData%\NasaApod\settings.txt.
    // ------------------------------------------------------------------

    static class Settings
    {
        public static readonly string ConfPath = Path.Combine(HomeDir, ".nasa-apod.conf");
        public static readonly string StatePath = Path.Combine(HomeDir, ".nasa-apod.state");
        public static readonly string StateDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NasaApod");

        private static string HomeDir
        {
            get { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); }
        }

        public static string DefaultArchiveDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "NASA-Apod");
            }
        }

        // null = never configured; "" = archiving off; otherwise a path.
        public static string ConfValue()
        {
            try
            {
                if (!File.Exists(ConfPath)) return null;
                foreach (string line in File.ReadAllLines(ConfPath))
                {
                    if (line.StartsWith("ARCHIVE_DIR=", StringComparison.Ordinal))
                        return line.Substring("ARCHIVE_DIR=".Length).Trim();
                }
            }
            catch { }
            return null;
        }

        // The folder archiving actually writes to (null = off).
        public static string EffectiveDir()
        {
            string v = ConfValue();
            if (v == null) return DefaultArchiveDir;
            if (v.Length == 0) return null;
            return ExpandHome(v);
        }

        public static string ExpandHome(string p)
        {
            if (p == "~") return HomeDir;
            if (p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith("~\\", StringComparison.Ordinal))
                return Path.Combine(HomeDir, p.Substring(2));
            return p;
        }

        public static void SaveConf(string value)
        {
            try { File.WriteAllText(ConfPath, "ARCHIVE_DIR=" + value + "\n"); }
            catch (Exception ex) { Core.Log("SaveConf failed: " + ex.Message); }
        }

        public static string StateDate()
        {
            try
            {
                if (File.Exists(StatePath))
                {
                    string s = File.ReadAllText(StatePath).Trim();
                    return s.Length == 0 ? null : s;
                }
            }
            catch { }
            return null;
        }

        public static void SaveStateDate(string date)
        {
            try { File.WriteAllText(StatePath, date + "\n"); }
            catch { }
        }

        // ---- app-internal key=value store ----

        private static string StorePath
        {
            get { return Path.Combine(StateDir, "settings.txt"); }
        }

        public static string GetString(string key, string fallback)
        {
            try
            {
                if (File.Exists(StorePath))
                {
                    foreach (string line in File.ReadAllLines(StorePath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0 && line.Substring(0, eq) == key)
                            return line.Substring(eq + 1);
                    }
                }
            }
            catch { }
            return fallback;
        }

        public static void SetString(string key, string value)
        {
            try
            {
                if (!Directory.Exists(StateDir)) Directory.CreateDirectory(StateDir);
                var lines = new List<string>();
                bool found = false;
                if (File.Exists(StorePath))
                {
                    foreach (string line in File.ReadAllLines(StorePath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0 && line.Substring(0, eq) == key)
                        {
                            lines.Add(key + "=" + value);
                            found = true;
                        }
                        else lines.Add(line);
                    }
                }
                if (!found) lines.Add(key + "=" + value);
                File.WriteAllLines(StorePath, lines.ToArray());
            }
            catch (Exception ex) { Core.Log("SetString failed: " + ex.Message); }
        }

        public static DateTime LastAppCheck
        {
            get
            {
                DateTime dt;
                if (DateTime.TryParse(GetString("LastAppCheck", ""), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out dt))
                    return dt;
                return DateTime.MinValue;
            }
            set { SetString("LastAppCheck", value.ToString("o", CultureInfo.InvariantCulture)); }
        }

        // Hovering over the tray icon pops the preview (Settings...
        // can turn it on). Default off since 2.0.2 (Fred, 2026-11-30):
        // with the icon tucked into the tray overflow area, the
        // pop-up preview fights the right-click menu.
        public static bool HoverPreview
        {
            get { return GetString("HoverPreview", "0") != "0"; }
            set { SetString("HoverPreview", value ? "1" : "0"); }
        }

        // Check GitHub for a newer release at launch (default on);
        // the Settings checkbox, with the same wording and the same
        // ask-then-install flow as NetworkSwitch (Fred, 2026-12-02:
        // the three brothers alike).
        public static bool AutoUpdate
        {
            get { return GetString("AutoUpdate", "1") != "0"; }
            set { SetString("AutoUpdate", value ? "1" : "0"); }
        }

        // How the tray menu's preview picture is framed (2.0.4,
        // Fred: "adults take both"): false = the frame follows the
        // picture (the default — minimal margins, nothing cropped),
        // true = a fixed 320x240 frame on a dark backing, the way
        // BW's preview card presents its picture.
        public static bool MenuPreviewFixed
        {
            get { return GetString("MenuPreviewFixed", "0") != "0"; }
            set { SetString("MenuPreviewFixed", value ? "1" : "0"); }
        }

        // Explanation translation (2.1.0): the display mode is
        // picked in the explanation window itself, where it is
        // used, and remembered here — "original" / "bilingual"
        // (sentence pairs, the default) / "translated".
        public static string TranslationMode
        {
            get
            {
                string v = GetString("TranslationMode", "bilingual");
                if (v != "original" && v != "translated") v = "bilingual";
                return v;
            }
            set { SetString("TranslationMode", value); }
        }

        // Explanation translation target language: "" follows the
        // system UI language; anything else is a language code
        // ("zh-Hans", "ja", ...) picked in Settings.
        public static string TranslationLanguage
        {
            get { return GetString("TranslationLanguage", ""); }
            set { SetString("TranslationLanguage", value ?? ""); }
        }

        // UI language override (2.1.0, Fred 2026-12-02): "" follows
        // the system, "zh-Hans" / "en" pin the interface language —
        // the bilingual UI is the user's choice, not the OS's.
        public static string UILanguage
        {
            get { return GetString("UILanguage", ""); }
            set { SetString("UILanguage", value ?? ""); }
        }

        // Explanation text size in the detail window, adjusted with
        // the − / + buttons in that window and remembered here.
        // Same range and step as the macOS edition (Fred settled
        // them there, 2026-11-30); the default sits at the low end,
        // a point above the size the text used to be fixed at.
        public static int ExplanationFontSize
        {
            get
            {
                int v;
                if (!int.TryParse(GetString("ExplanationFontSize", "11"), out v)) v = 11;
                if (v < 11) v = 11;
                if (v > 20) v = 20;
                return v;
            }
            set { SetString("ExplanationFontSize", value.ToString(CultureInfo.InvariantCulture)); }
        }

        // The explanation window's splitter position (2.0.3): the
        // picture pane's height, remembered across launches.
        public static int ExplanationSplit
        {
            get
            {
                int v;
                if (!int.TryParse(GetString("ExplanationSplit", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)
                    || v < 60 || v > 4000) v = 430;
                return v;
            }
            set { SetString("ExplanationSplit", value.ToString(CultureInfo.InvariantCulture)); }
        }

        public static DateTime LastFetch
        {
            get
            {
                DateTime dt;
                if (DateTime.TryParse(GetString("LastFetch", ""), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out dt))
                    return dt;
                return DateTime.MinValue;
            }
            set { SetString("LastFetch", value.ToString("o", CultureInfo.InvariantCulture)); }
        }

        public static bool LaunchAtLogin
        {
            get
            {
                try
                {
                    using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(
                        "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", false))
                    {
                        if (rk == null) return false;
                        object v = rk.GetValue("NasaApod");
                        return v != null && (v as string) == "\"" + Application.ExecutablePath + "\"";
                    }
                }
                catch { return false; }
            }
            set
            {
                try
                {
                    using (RegistryKey rk = Registry.CurrentUser.OpenSubKey(
                        "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", true))
                    {
                        if (rk == null) return;
                        if (value) rk.SetValue("NasaApod", "\"" + Application.ExecutablePath + "\"");
                        else rk.DeleteValue("NasaApod", false);
                    }
                }
                catch (Exception ex) { Core.Log("LaunchAtLogin failed: " + ex.Message); }
            }
        }
    }

    // ------------------------------------------------------------------
    // UI strings: Chinese on Chinese systems, English elsewhere — the
    // same rule (and mostly the same strings) as the macOS plugin.
    // ------------------------------------------------------------------

    static class S
    {
        private static bool zh = DetectZh();

        public static bool Zh { get { return zh; } }

        // Re-resolve after the Settings dialog changes UILanguage;
        // every string property reads Zh live, and the tray menu is
        // rebuilt by the caller, so the switch lands at once.
        public static void ReloadLanguage() { zh = DetectZh(); }

        private static bool DetectZh()
        {
            string ui = Settings.UILanguage;
            if (ui == "zh-Hans") return true;
            if (ui == "en") return false;
            string ov = Environment.GetEnvironmentVariable("APOD_LANG");
            if (!string.IsNullOrEmpty(ov)) return ov.Trim().ToLowerInvariant().StartsWith("zh");
            return CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        }

        public static string T(string zh, string en) { return Zh ? zh : en; }

        public static string SetupTitle { get { return T("归档设置", "Archive Settings"); } }
        public static string FirstMsg { get { return T("欢迎使用 NASA 每日一图。", "Welcome to NASA APOD."); } }
        public static string FirstBody
        {
            get
            {
                return T("每天的原图会归档到下面的文件夹：可以直接改，也可以点「选择文件夹…」挑选；清空则不归档。点「取消」将使用默认目录，之后随时可在托盘菜单的「归档」里更改。",
                         "Each day's original picture is archived to the folder below. Edit it, or click \"Choose Folder...\" to pick one; clear it to disable archiving. \"Cancel\" uses the default folder. You can change this any time in the tray menu's Archive submenu.");
            }
        }
        public static string Cancel { get { return T("取消", "Cancel"); } }
        public static string Ok { get { return T("确定", "OK"); } }
        public static string Save { get { return T("保存", "Save"); } }
        public static string ChooseBtn { get { return T("选择文件夹…", "Choose Folder..."); } }
        public static string ChoosePrompt { get { return T("选择归档 NASA 每日图片的文件夹", "Choose a folder for archiving the NASA picture of the day"); } }
        public static string InputMsg { get { return T("输入归档目录（清空 = 不归档）", "Archive folder (clear it to disable archiving)"); } }
        public static string Archive { get { return T("归档", "Archive"); } }
        public static string Colon { get { return Zh ? "：" : ": "; } }
        public static string Off { get { return T("已关闭", "Off"); } }
        public static string MChoose { get { return T("选择文件夹…", "Choose Folder..."); } }
        public static string MInput { get { return T("输入路径…", "Type a Path..."); } }
        public static string MDisable { get { return T("关闭归档", "Turn Off Archiving"); } }
        public static string MDefault { get { return T("恢复默认目录", "Restore Default Folder"); } }
        public static string MRefresh { get { return T("刷新", "Refresh"); } }
        public static string MsgUpToDate { get { return "Up to date!"; } }
        public static string MsgUpdated { get { return "Update successfully"; } }
        public static string Error { get { return T("未能完成请求：今天的每日一图可能是视频，或网络暂时不通", "Could not complete the request: today's picture may be a video, or the network is unreachable."); } }
        public static string MOpenSite { get { return T("打开 APOD 网站", "Open APOD Website"); } }
        public static string MOpenFolder { get { return T("打开归档文件夹", "Open Archive Folder"); } }
        public static string MLogin { get { return T("开机自启", "Launch at Login"); } }
        public static string MSettings { get { return T("设置…", "Settings..."); } }
        public static string SHover { get { return T("鼠标悬停在图标上时弹出预览", "Show preview when hovering over the tray icon"); } }
        public static string SPreviewStyle { get { return T("预览图样式", "Menu Preview Style"); } }
        public static string SPreviewFit { get { return T("框随图走", "Frame follows picture"); } }
        public static string SPreviewFixed { get { return T("固定框＋深色衬底", "Fixed frame, dark backing"); } }
        public static string SWallpaperFill { get { return T("填充", "Fill"); } }
        public static string SWallpaperCenter { get { return T("居中", "Center"); } }
        public static string SWallpaperFit { get { return T("适应", "Fit"); } }
        public static string SettingsMsg { get { return T("归档设置", "Archive Settings"); } }
        public static string SettingsBody
        {
            get
            {
                return T("每天的原图会归档到下面的文件夹：可以直接改，也可以点「选择文件夹…」挑选；清空则不归档。",
                         "Each day's original picture is archived to the folder below. Edit it, or click \"Choose Folder...\" to pick one; clear it to disable archiving.");
            }
        }
        public static string MUpdate { get { return T("检查更新…", "Check for Updates..."); } }
        public static string MQuit { get { return T("退出", "Quit"); } }
        public static string MAbout { get { return T("关于…", "About…"); } }
        public static string MClose { get { return T("关闭", "Close"); } }
        public static string NoImageYet { get { return T("（还没有图片）", "(no image yet)"); } }
        public static string MExplanation { get { return T("查看说明…", "Explanation..."); } }
        public static string MWallpaper { get { return T("设为壁纸", "Set as Wallpaper"); } }
        public static string MPrevDay { get { return T("◀ 前一天", "◀ Previous Day"); } }
        public static string MNextDay { get { return T("后一天 ▶", "Next Day ▶"); } }
        public static string MPlayVideo { get { return T("播放视频", "Play Video"); } }
        public static string MVideoNote { get { return T("今日条目是视频", "Today's entry is a video"); } }
        public static string WallpaperSet { get { return T("已设为壁纸", "Wallpaper set"); } }
        public static string ZoomHint { get { return T("滚轮放大 · 按住拖动看细节", "Scroll to zoom · drag to look closer"); } }
        public static string TransOriginal { get { return T("原文", "Original"); } }
        public static string TransBilingual { get { return T("逐句对照", "Bilingual"); } }
        public static string TransTranslated { get { return T("译文", "Translation"); } }
        public static string Translating { get { return T("正在翻译…", "Translating..."); } }
        public static string TransFailed { get { return T("翻译失败，显示原文", "Translation failed — original shown"); } }
        public static string TransEnglishNote { get { return T("原文就是英文——在设置里选个翻译语言就能看译文", "Already in English — choose a translation language in Settings to see a translation"); } }
        public static string SUILang { get { return T("界面语言", "UI language"); } }
        public static string SAutoUpdate { get { return T("自动检查更新（确认后自动安装）", "Auto-check for updates (asks, then installs)"); } }

        // The UI font follows the UI language (Fred, 2026-12-02:
        // English text set in Microsoft YaHei UI looks off — its
        // Latin glyphs are wide and crude next to Segoe UI, and on
        // an English Windows YaHei may not even be installed, so
        // GDI substitutes something worse). Chinese UI keeps YaHei
        // UI; English UI gets Segoe UI, the Windows-native face.
        public static Font UIFont(float size) { return new Font(Zh ? "Microsoft YaHei UI" : "Segoe UI", size); }
        public static Font UIFont(float size, FontStyle style) { return new Font(Zh ? "Microsoft YaHei UI" : "Segoe UI", size, style); }
        public static string STransLang { get { return T("说明文字的翻译语言", "Explanation translation language"); } }
        public static string STransLangAuto { get { return T("跟随系统", "Follow system"); } }
    }

    // ------------------------------------------------------------------
    // Core fetch logic — a direct port of the macOS plugin's:
    // the day's photo hangs off the hero figure in front of the
    // entry's title; og:image is a fixed site template and is never
    // used. The archive stores the full-size original (the
    // content/dam twin of the rendered dynamicimage file).
    // ------------------------------------------------------------------

    public class ApodInfo
    {
        public string Date;        // yyyy-MM-dd
        public string Title;       // as written on the page, unescaped
        public string ImageUrl;    // rendered image for display
        public string ArchiveUrl;  // full-size original for the archive
        public string Credit = "";
        public string Explanation = "";
        public bool IsVideo;
        public string VideoUrl;
    }

    public class FetchResult
    {
        public ApodInfo Info;
        public Image DisplayImage;   // black borders trimmed, full size
        public string ArchivePath;   // where today's original lives (null = archiving off)
        public string TxtPath;       // today's same-named .txt sidecar
        public string VideoPath;     // today's archived .mp4 (video days)
        public bool VideoTooLarge;   // video day, over the 100 MB cap: link only
        public string Error;         // non-null when the fetch failed
    }

    public static class Core
    {
        public const string PageUrl = "https://apod.nasa.gov/apod/";

        public static void Log(string message)
        {
            try
            {
                if (!Directory.Exists(Settings.StateDir)) Directory.CreateDirectory(Settings.StateDir);
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + " " + message + Environment.NewLine;
                File.AppendAllText(Path.Combine(Settings.StateDir, "NasaApod.log"), line);
            }
            catch { }
        }

        private static HttpClient MakeClient()
        {
            return MakeClient(60);
        }

        private static HttpClient MakeClient(int timeoutSeconds)
        {
            var client = new HttpClient();
            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
            client.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) NasaApod-Windows/1.1");
            return client;
        }

        public static string Describe(Exception ex)
        {
            var sb = new StringBuilder();
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                if (sb.Length > 0) sb.Append(" <- ");
                sb.Append(e.GetType().Name).Append(": ").Append(e.Message);
            }
            return sb.ToString();
        }

        // One retry: a single dropped request on a home line should
        // not fail the whole cycle (seen in the wild, 2026-11-24).
        // (C# 5 has no await inside catch, so the retry sits outside.)
        public static async Task<string> FetchText(string url)
        {
            try
            {
                using (HttpClient client = MakeClient())
                {
                    return await client.GetStringAsync(url).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log("FetchText first attempt failed (" + url + "): " + Describe(ex));
            }
            await Task.Delay(1500).ConfigureAwait(false);
            using (HttpClient client = MakeClient())
            {
                return await client.GetStringAsync(url).ConfigureAwait(false);
            }
        }

        public static async Task<byte[]> DownloadBinary(string url)
        {
            try
            {
                using (HttpClient client = MakeClient())
                {
                    return await client.GetByteArrayAsync(url).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log("DownloadBinary first attempt failed (" + url + "): " + Describe(ex));
            }
            await Task.Delay(1500).ConfigureAwait(false);
            using (HttpClient client = MakeClient())
            {
                return await client.GetByteArrayAsync(url).ConfigureAwait(false);
            }
        }

        private static readonly Dictionary<string, int> Months = new Dictionary<string, int>
        {
            { "january", 1 }, { "february", 2 }, { "march", 3 }, { "april", 4 },
            { "may", 5 }, { "june", 6 }, { "july", 7 }, { "august", 8 },
            { "september", 9 }, { "october", 10 }, { "november", 11 }, { "december", 12 }
        };

        // --------------------------------------------------------------
        // Page parsing — a 1:1 port of plugin v1.9.3's extraction.
        // Everything anchors on the entry's own title heading: the
        // page's first image-article links and "YYYY Month DD" strings
        // belong to the PREVIOUS entry's navigation, and og:image is
        // the site's template image — all three have silently poisoned
        // archives before, so none of them is consulted any more.
        // --------------------------------------------------------------

        private static readonly Regex TitleRe =
            new Regex("display-48 margin-top-0 margin-bottom-3\">([^<]+)<");

        private static bool FindTitle(string html, out string title, out int start, out int end)
        {
            title = null; start = -1; end = -1;
            if (string.IsNullOrEmpty(html)) return false;
            var m = TitleRe.Match(html);
            if (!m.Success) return false;
            title = HttpUtility.HtmlDecode(m.Groups[1].Value).Trim();
            start = m.Index;
            end = m.Index + m.Length;
            return true;
        }

        // The entry's date, from the byline near its own title
        // ("November 25, 2026"); null when the byline is not found.
        public static string ParseDate(string html)
        {
            string title; int start, end;
            if (!FindTitle(html, out title, out start, out end)) return null;
            int segStart = Math.Max(0, start - 4000);
            int segLen = Math.Min(html.Length - segStart, (start - segStart) + 8000);
            string seg = html.Substring(segStart, segLen);
            var m = Regex.Match(seg,
                "(January|February|March|April|May|June|July|August|September|October|November|December) (\\d{1,2}), (\\d{4})");
            if (!m.Success) return null;
            int month;
            if (!Months.TryGetValue(m.Groups[1].Value.ToLowerInvariant(), out month)) return null;
            return string.Format(CultureInfo.InvariantCulture, "{0}-{1:00}-{2:00}",
                m.Groups[3].Value, month, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
        }

        public class HeroMedia
        {
            public string ImageUrl;
            public string ArchiveUrl;
            public string VideoUrl;
        }

        private static string AbsUrl(string u)
        {
            if (string.IsNullOrEmpty(u)) return u;
            if (u.StartsWith("/", StringComparison.Ordinal)) return "https://www.nasa.gov" + u;
            return u;
        }

        // The day's media hangs in the hero figure in front of the
        // title (hds-media-inner): on image days the figure's link is
        // the original file and its <img> the rendered one; on video
        // days the figure holds a <video>. Only the last figure/video
        // in the 30,000 characters before the title counts.
        public static HeroMedia ParseHero(string html)
        {
            string title; int start, end;
            if (!FindTitle(html, out title, out start, out end)) return null;
            int winStart = Math.Max(0, start - 30000);
            string win = html.Substring(winStart, start - winStart);
            int fi = win.LastIndexOf("<figure class=\"hds-media-inner", StringComparison.Ordinal);
            if (fi >= 0)
            {
                string seg = win.Substring(fi, Math.Min(6000, win.Length - fi));
                var im = Regex.Match(seg, "<img[^>]+src=\"([^\"]+)\"");
                if (im.Success)
                {
                    var hero = new HeroMedia();
                    string disp = HttpUtility.HtmlDecode(im.Groups[1].Value);
                    var am = Regex.Match(seg, "<a[^>]+href=\"([^\"]+)\"");
                    string href = am.Success ? HttpUtility.HtmlDecode(am.Groups[1].Value) : "";
                    string hrefNoQ = href.Split('?')[0];
                    if (href.IndexOf("/content/dam/", StringComparison.Ordinal) >= 0
                        || Regex.IsMatch(hrefNoQ, "\\.(jpg|jpeg|png)$", RegexOptions.IgnoreCase))
                    {
                        hero.ArchiveUrl = AbsUrl(href);
                    }
                    else
                    {
                        string arch = disp.Replace("dynamicimage/assets/science/", "content/dam/science/");
                        int q = arch.IndexOf('?');
                        if (q >= 0) arch = arch.Substring(0, q);
                        hero.ArchiveUrl = AbsUrl(arch);
                    }
                    hero.ImageUrl = AbsUrl(disp);
                    return hero;
                }
            }
            // The December 2026 template dropped the <figure> wrapper
            // altogether: the hero now sits in a media-detail-hero__media
            // block as an image rollover whose first <img> is the
            // primary frame (the second is its annotated rollover
            // partner). No link wraps it, so the archive URL is the
            // derived content/dam twin of the display URL.
            int mi = win.LastIndexOf("media-detail-hero__media", StringComparison.Ordinal);
            if (mi >= 0)
            {
                string seg = win.Substring(mi, Math.Min(8000, win.Length - mi));
                var im = Regex.Match(seg, "<img[^>]+src=\"([^\"]+)\"");
                if (im.Success)
                {
                    var hero = new HeroMedia();
                    string disp = HttpUtility.HtmlDecode(im.Groups[1].Value);
                    hero.ImageUrl = AbsUrl(disp);
                    string arch = disp.Replace("dynamicimage/assets/science/", "content/dam/science/");
                    int q = arch.IndexOf('?');
                    if (q >= 0) arch = arch.Substring(0, q);
                    hero.ArchiveUrl = AbsUrl(arch);
                    return hero;
                }
            }
            int vi = win.LastIndexOf("<video", StringComparison.Ordinal);
            if (vi >= 0)
            {
                string seg = win.Substring(vi, Math.Min(4000, win.Length - vi));
                var sm = Regex.Match(seg, "<source[^>]+src=\"([^\"]+)\"");
                if (sm.Success)
                {
                    var hero = new HeroMedia();
                    hero.VideoUrl = AbsUrl(HttpUtility.HtmlDecode(sm.Groups[1].Value));
                    return hero;
                }
            }
            return null;
        }

        private static string PlainText(string frag)
        {
            frag = Regex.Replace(frag, "(?i)<br\\s*/?>", "\n");
            frag = Regex.Replace(frag, "<[^>]+>", "");
            frag = HttpUtility.HtmlDecode(frag);
            var lines = new List<string>();
            foreach (string ln in frag.Split('\n'))
            {
                string t = Regex.Replace(ln, "\\s+", " ").Trim();
                if (t.Length > 0) lines.Add(t);
            }
            return string.Join("\n", lines.ToArray());
        }

        // Credit (the hds-credits block in front of the title) and the
        // explanation (the media-detail-hero__description paragraph
        // after the title that carries the "Explanation:" lead-in,
        // cut at "Tomorrow's picture"). The page mixes in JSON-escaped
        // copies, so escapes are undone before any tag work.
        public static void ParseEntryText(string html, out string credit, out string explanation)
        {
            credit = "";
            explanation = "";
            string title; int start, end;
            if (!FindTitle(html, out title, out start, out end)) return;
            int preStart = Math.Max(0, start - 6000);
            string pre = html.Substring(preStart, start - preStart);
            int ci = pre.LastIndexOf("hds-credits", StringComparison.Ordinal);
            if (ci >= 0)
            {
                string seg = pre.Substring(ci, Math.Min(3000, pre.Length - ci));
                var cm = Regex.Match(seg, "<div>(.*?)</div>", RegexOptions.Singleline);
                if (cm.Success) credit = PlainText(cm.Groups[1].Value);
            }
            int pos = end;
            for (int i = 0; i < 6; i++)
            {
                int ei = html.IndexOf("media-detail-hero__description", pos, StringComparison.Ordinal);
                if (ei < 0) break;
                int gt = html.IndexOf('>', ei);
                int pe = gt >= 0 ? html.IndexOf("</p>", gt, StringComparison.Ordinal) : -1;
                if (gt >= 0 && pe > gt)
                {
                    string frag = html.Substring(gt + 1, pe - gt - 1);
                    frag = frag.Replace("\\/", "/").Replace("\\'", "'")
                        .Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\\"", "\"");
                    if (frag.IndexOf("Explanation:", StringComparison.Ordinal) >= 0)
                    {
                        var lead = Regex.Match(frag, "(?is)^.*?<strong>\\s*Explanation:\\s*</strong>");
                        if (lead.Success) frag = frag.Substring(lead.Length);
                        int cut = frag.IndexOf("Tomorrow's picture", StringComparison.Ordinal);
                        if (cut >= 0)
                        {
                            frag = frag.Substring(0, cut);
                            frag = Regex.Replace(frag, "(?i)<strong>\\s*$", "");
                        }
                        explanation = PlainText(frag);
                        break;
                    }
                }
                pos = ei + 10;
            }
        }

        // APOD's day rolls over at midnight US Eastern.
        public static string EasternToday()
        {
            try
            {
                TimeZoneInfo et = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
                return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, et)
                    .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            catch { return DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
        }

        // The same-named .txt sidecar: title, date, credit, the full
        // explanation and the source links. Written once, never
        // overwritten — the plugin's completeness rule (every day
        // leaves its artefact in the archive).
        public static string WriteEntryTxt(string dir, string date, string title,
            string credit, string expl, string mediaLabel, string mediaUrl)
        {
            try
            {
                string name = !string.IsNullOrEmpty(title) ? date + " " + title + ".txt" : date + ".txt";
                string path = Path.Combine(dir, name);
                if (File.Exists(path)) return path;
                var lines = new List<string>();
                lines.Add(title ?? "");
                lines.Add("Date: " + date);
                if (!string.IsNullOrEmpty(credit)) lines.Add(credit);
                lines.Add("");
                lines.Add("Explanation:");
                lines.Add(!string.IsNullOrEmpty(expl) ? expl : "(extraction failed)");
                lines.Add("");
                if (!string.IsNullOrEmpty(mediaUrl)) lines.Add(mediaLabel + ": " + mediaUrl);
                lines.Add("APOD: https://apod.nasa.gov/apod/");
                File.WriteAllText(path, string.Join("\n", lines.ToArray()) + "\n", new UTF8Encoding(false));
                return path;
            }
            catch (Exception ex)
            {
                Log("WriteEntryTxt failed: " + ex.Message);
                return null;
            }
        }

        public static async Task<long?> HeadLength(string url)
        {
            try
            {
                using (HttpClient client = MakeClient())
                {
                    var req = new HttpRequestMessage(HttpMethod.Head, url);
                    HttpResponseMessage resp = await client.SendAsync(req).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode && resp.Content.Headers.ContentLength.HasValue)
                        return resp.Content.Headers.ContentLength.Value;
                }
            }
            catch (Exception ex) { Log("HEAD failed (" + url + "): " + Describe(ex)); }
            return null;
        }

        public class BinaryResult
        {
            public byte[] Data;
            public bool TooLarge;
        }

        // Download with a size cap (the video rule): the length header
        // is checked before a single byte is read, and the body again
        // after, in case the header lied or was absent.
        public static async Task<BinaryResult> DownloadCapped(string url, long maxBytes)
        {
            try
            {
                return await DownloadCappedOnce(url, maxBytes).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("DownloadCapped first attempt failed (" + url + "): " + Describe(ex));
            }
            await Task.Delay(1500).ConfigureAwait(false);
            return await DownloadCappedOnce(url, maxBytes).ConfigureAwait(false);
        }

        private static async Task<BinaryResult> DownloadCappedOnce(string url, long maxBytes)
        {
            var r = new BinaryResult();
            using (HttpClient client = MakeClient(300))
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                HttpResponseMessage resp = await client.SendAsync(req,
                    HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                if (resp.Content.Headers.ContentLength.HasValue
                    && resp.Content.Headers.ContentLength.Value > maxBytes)
                {
                    r.TooLarge = true;
                    return r;
                }
                byte[] data = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (data.Length > maxBytes) { r.TooLarge = true; return r; }
                r.Data = data;
                return r;
            }
        }

        // Just the latest entry's date, for the Refresh comparison.
        public static async Task<string> PeekLatestDate()
        {
            try
            {
                string html = await FetchText(PageUrl).ConfigureAwait(false);
                return ParseDate(html);
            }
            catch (Exception ex)
            {
                Log("PeekLatestDate failed: " + Describe(ex));
                return null;
            }
        }

        public static string SanitizeFileName(string title)
        {
            if (string.IsNullOrEmpty(title)) return "";
            var sb = new StringBuilder();
            foreach (char c in title)
            {
                bool bad = c == '/' || c == '\\' || c == ':' || c == '*' || c == '?'
                    || c == '"' || c == '<' || c == '>' || c == '|' || char.IsControl(c);
                sb.Append(bad ? '-' : c);
            }
            return sb.ToString().Trim();
        }

        // One full cycle: fetch the page, extract the day (plugin
        // 1.9.3's rules), archive the artefact plus its .txt, remember
        // the date. Video days archive the .mp4 itself (100 MB cap)
        // and show its first frame.
        public static async Task<FetchResult> FetchLatest()
        {
            var result = new FetchResult();
            string html;
            try
            {
                html = await FetchText(PageUrl).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("Fetch failed: " + Describe(ex));
                result.Error = S.Error;
                return result;
            }
            string title; int tStart, tEnd;
            if (!FindTitle(html, out title, out tStart, out tEnd))
            {
                Log("Title anchor not found on the APOD page");
                result.Error = S.Error;
                return result;
            }
            var info = new ApodInfo();
            info.Title = title;
            info.Date = ParseDate(html) ?? EasternToday();
            string credit, expl;
            ParseEntryText(html, out credit, out expl);
            info.Credit = credit;
            info.Explanation = expl;
            result.Info = info;

            HeroMedia hero = ParseHero(html);
            if (hero == null)
            {
                Log("Hero extraction failed");
                result.Error = S.Error;
                return result;
            }

            Settings.SaveStateDate(info.Date);
            Settings.LastFetch = DateTime.Now;
            string dir = Settings.EffectiveDir();
            string safeTitle = SanitizeFileName(info.Title);

            if (!string.IsNullOrEmpty(hero.VideoUrl))
            {
                info.IsVideo = true;
                info.VideoUrl = hero.VideoUrl;
                await ArchiveVideoDay(result, dir, safeTitle).ConfigureAwait(false);
                return result;
            }

            info.ImageUrl = hero.ImageUrl;
            info.ArchiveUrl = hero.ArchiveUrl;
            byte[] displayBytes;
            try
            {
                displayBytes = await DownloadBinary(info.ImageUrl).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("Display download failed: " + Describe(ex));
                result.Error = S.Error;
                return result;
            }

            // Archive the full-size original (never overwrite) and
            // the day's .txt sidecar.
            if (dir != null)
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    string name = safeTitle.Length > 0 ? info.Date + " " + safeTitle + ".jpg" : info.Date + ".jpg";
                    string path = Path.Combine(dir, name);
                    result.ArchivePath = path;
                    if (!File.Exists(path))
                    {
                        byte[] data = null;
                        if (!string.IsNullOrEmpty(info.ArchiveUrl) && info.ArchiveUrl != info.ImageUrl)
                        {
                            try { data = await DownloadBinary(info.ArchiveUrl).ConfigureAwait(false); }
                            catch (Exception ex) { Log("Archive download failed, using display image: " + Describe(ex)); data = null; }
                        }
                        File.WriteAllBytes(path, data ?? displayBytes);
                    }
                    result.TxtPath = WriteEntryTxt(dir, info.Date, safeTitle, info.Credit,
                        info.Explanation, "Image",
                        !string.IsNullOrEmpty(info.ArchiveUrl) ? info.ArchiveUrl : info.ImageUrl);
                }
                catch (Exception ex)
                {
                    Log("Archive failed: " + ex.Message);
                }
            }

            // Display image with the pure-black borders trimmed off.
            try
            {
                using (var ms = new MemoryStream(displayBytes))
                using (var raw = Image.FromStream(ms))
                {
                    result.DisplayImage = TrimBlackBorders(new Bitmap(raw));
                }
            }
            catch (Exception ex)
            {
                Log("Display image failed: " + ex.Message);
                result.Error = S.Error;
            }
            return result;
        }

        // A video day: the .txt always lands; the .mp4 itself too,
        // unless it exceeds the 100 MB cap (then the .txt's link is
        // the artefact). The popup shows the video's first frame,
        // taken by the shell's image factory — no poster exists on
        // the site for these videos.
        private static async Task ArchiveVideoDay(FetchResult result, string dir, string safeTitle)
        {
            ApodInfo info = result.Info;
            if (dir == null) return;
            try
            {
                Directory.CreateDirectory(dir);
                result.TxtPath = WriteEntryTxt(dir, info.Date, safeTitle, info.Credit,
                    info.Explanation, "Video", info.VideoUrl);
                string vname = safeTitle.Length > 0 ? info.Date + " " + safeTitle + ".mp4" : info.Date + ".mp4";
                string vpath = Path.Combine(dir, vname);
                if (File.Exists(vpath))
                {
                    result.VideoPath = vpath;
                }
                else
                {
                    long? size = await HeadLength(info.VideoUrl).ConfigureAwait(false);
                    if (size.HasValue && size.Value > 100L * 1024 * 1024)
                    {
                        result.VideoTooLarge = true;
                        Log("Video too large (" + size.Value + " bytes), link only");
                    }
                    else
                    {
                        BinaryResult dl = await DownloadCapped(info.VideoUrl, 100L * 1024 * 1024)
                            .ConfigureAwait(false);
                        if (dl.TooLarge)
                        {
                            result.VideoTooLarge = true;
                            Log("Video too large (download), link only");
                        }
                        else if (dl.Data != null)
                        {
                            File.WriteAllBytes(vpath, dl.Data);
                            result.VideoPath = vpath;
                            Log("Archived video " + vname + " (" + dl.Data.Length + " bytes)");
                        }
                    }
                }
                result.ArchivePath = result.VideoPath ?? result.TxtPath;
                if (result.VideoPath != null)
                {
                    Image frame = ShellThumb.GetImage(result.VideoPath, 720);
                    if (frame != null)
                    {
                        result.DisplayImage = TrimBlackBorders(new Bitmap(frame));
                        frame.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                Log("Video archive failed: " + ex.Message);
            }
        }

        // Trim rows/columns that are entirely (sampled) pure black —
        // some of NASA's files bake black side bars around a portrait
        // photo. Display only; the archive keeps the original bytes.
        public static Bitmap TrimBlackBorders(Bitmap src)
        {
            try
            {
                int w = src.Width, h = src.Height;
                Func<int, int, bool> black = delegate(int x, int y)
                {
                    Color c = src.GetPixel(x, y);
                    return (c.R + c.G + c.B) / 3 <= 10;
                };
                Func<int, bool> colBlack = delegate(int x)
                {
                    for (int y = 0; y < h; y += 7) if (!black(x, y)) return false;
                    return true;
                };
                Func<int, bool> rowBlack = delegate(int y)
                {
                    for (int x = 0; x < w; x += 7) if (!black(x, y)) return false;
                    return true;
                };
                int l = 0; while (l < w && colBlack(l)) l++;
                int r = 0; while (r < w && colBlack(w - 1 - r)) r++;
                int t = 0; while (t < h && rowBlack(t)) t++;
                int b = 0; while (b < h && rowBlack(h - 1 - b)) b++;
                if ((l + r) < w && (t + b) < h && (l > 0 || r > 0 || t > 0 || b > 0))
                {
                    var rect = new Rectangle(l, t, w - l - r, h - t - b);
                    Bitmap cropped = src.Clone(rect, src.PixelFormat);
                    src.Dispose();
                    return cropped;
                }
            }
            catch (Exception ex)
            {
                Log("Trim failed: " + ex.Message);
            }
            return src;
        }
    }

    public class ReleaseInfo
    {
        public string Tag;
        public Version Version;
        public string ZipUrl;
    }

    // ------------------------------------------------------------------
    // Self-update from GitHub Releases — the same mechanism as
    // BingWallpaper for Windows: check the latest release, download its
    // zip, swap the running exe (rename to .old, copy the new one in,
    // relaunch with --updated so the new instance waits for the old
    // one's mutex). Any failure before the swap leaves the install
    // untouched.
    // ------------------------------------------------------------------

    public static class AppUpdate
    {
        private const string LatestUrl = "https://api.github.com/repos/iam-otakun/NASA-APOD/releases/latest";

        public static Version CurrentVersion
        {
            get { return Assembly.GetExecutingAssembly().GetName().Version; }
        }

        public static async Task<ReleaseInfo> FetchLatest()
        {
            try
            {
                string json;
                using (var client = new HttpClient())
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, LatestUrl);
                    req.Headers.TryAddWithoutValidation("User-Agent", "NasaApod-Windows/" + CurrentVersion.ToString());
                    req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                    HttpResponseMessage resp = await client.SendAsync(req).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        Core.Log("Update check failed: HTTP " + (int)resp.StatusCode);
                        return null;
                    }
                    json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
                var ser = new JavaScriptSerializer();
                var root = ser.Deserialize<Dictionary<string, object>>(json);
                object tagObj;
                if (!root.TryGetValue("tag_name", out tagObj)) return null;
                string tag = tagObj as string;
                if (string.IsNullOrEmpty(tag)) return null;
                Version ver;
                if (!Version.TryParse(tag.TrimStart('v', 'V'), out ver)) return null;
                string zip = null;
                object assetsObj;
                if (root.TryGetValue("assets", out assetsObj))
                {
                    var assets = assetsObj as System.Collections.ArrayList;
                    if (assets != null)
                    {
                        foreach (object a in assets)
                        {
                            var d = a as Dictionary<string, object>;
                            if (d == null) continue;
                            object nameObj, urlObj;
                            string name = d.TryGetValue("name", out nameObj) ? nameObj as string : null;
                            if (name != null
                                && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                                && d.TryGetValue("browser_download_url", out urlObj))
                            {
                                zip = urlObj as string;
                                break;
                            }
                        }
                    }
                }
                if (zip == null) return null;
                var info = new ReleaseInfo();
                info.Tag = tag;
                info.Version = ver;
                info.ZipUrl = zip;
                return info;
            }
            catch (Exception ex)
            {
                Core.Log("Update check failed: " + ex.Message);
                return null;
            }
        }

        public static async Task<string> Stage(ReleaseInfo rel)
        {
            try
            {
                string dir = Path.Combine(Settings.StateDir, "update");
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                Directory.CreateDirectory(dir);
                byte[] zipBytes = await Core.DownloadBinary(rel.ZipUrl).ConfigureAwait(false);
                string zipPath = Path.Combine(dir, "pkg.zip");
                File.WriteAllBytes(zipPath, zipBytes);
                string extract = Path.Combine(dir, "extract");
                ZipFile.ExtractToDirectory(zipPath, extract);
                string exe = FindExe(extract);
                if (exe == null)
                {
                    Core.Log("Update package has no NasaApod.exe");
                    return null;
                }
                var fi = new FileInfo(exe);
                if (fi.Length < 30000)
                {
                    Core.Log("Staged exe looks too small: " + fi.Length);
                    return null;
                }
                return exe;
            }
            catch (Exception ex)
            {
                Core.Log("Update staging failed: " + ex.Message);
                return null;
            }
        }

        private static string FindExe(string dir)
        {
            string direct = Path.Combine(dir, "NasaApod.exe");
            if (File.Exists(direct)) return direct;
            foreach (string f in Directory.GetFiles(dir, "NasaApod.exe", SearchOption.AllDirectories))
                return f;
            return null;
        }

        public static bool SwapAndRelaunch(string stagedExe)
        {
            string exePath = Application.ExecutablePath;
            string oldPath = exePath + ".old";
            try
            {
                if (File.Exists(oldPath)) File.Delete(oldPath);
                File.Move(exePath, oldPath);
                try
                {
                    File.Copy(stagedExe, exePath);
                }
                catch
                {
                    File.Move(oldPath, exePath);
                    throw;
                }
                Process.Start(exePath, "--updated");
                return true;
            }
            catch (Exception ex)
            {
                Core.Log("Update swap failed: " + ex.Message);
                return false;
            }
        }

        public static void CleanupOld()
        {
            try
            {
                string oldPath = Application.ExecutablePath + ".old";
                if (File.Exists(oldPath)) File.Delete(oldPath);
                string dir = Path.Combine(Settings.StateDir, "update");
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // Small dialogs: the first-run archive setup (the plugin's setup
    // dialog, with its Choose Folder loop), a type-a-path dialog, and
    // a message that answers and dismisses itself after 3 seconds —
    // the plugin's "giving up after 3" refresh answer.
    // ------------------------------------------------------------------

    class SetupForm : Form
    {
        private TextBox box;
        private CheckBox loginBox;
        private CheckBox hoverBox;
        private CheckBox updateBox;
        private ComboBox langCombo;
        private ComboBox uiLangCombo;
        private static readonly string[] LangCodes =
            { "", "zh-Hans", "zh-Hant", "en", "ja", "ko", "fr", "de", "es", "ru" };
        private static readonly string[] UILangCodes = { "", "zh-Hans", "en" };
        public string PathText { get { return box.Text.Trim(); } }
        public bool LaunchChecked { get { return loginBox != null && loginBox.Checked; } }
        public bool HoverChecked { get { return hoverBox != null && hoverBox.Checked; } }
        public bool UpdateChecked { get { return updateBox != null && updateBox.Checked; } }
        public string LangCode
        {
            get
            {
                if (langCombo == null || langCombo.SelectedIndex < 0) return "";
                return LangCodes[langCombo.SelectedIndex];
            }
        }
        public string UILangCode
        {
            get
            {
                if (uiLangCombo == null || uiLangCombo.SelectedIndex < 0) return "";
                return UILangCodes[uiLangCombo.SelectedIndex];
            }
        }

        // firstRun: the one-time welcome (no startup checkbox, Cancel
        // means "use the default"). Otherwise this is the Settings
        // dialog: seeded with the current folder, plus the launch-at-
        // login checkbox, and Cancel simply discards changes.
        public SetupForm(string initialPath, bool firstRun)
        {
            Text = S.SetupTitle;
            // Carry the program's own icon (title bar + taskbar);
            // without it the window shows the generic Windows icon
            // (Fred, 2026-11-30). The tray icon already did this.
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }
            Font = S.UIFont(9f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(520, firstRun ? 218 : 378);

            var msg = new Label();
            msg.Text = firstRun ? S.FirstMsg : S.SettingsMsg;
            msg.Location = new Point(14, 12);
            msg.Size = new Size(492, 20);
            msg.Font = new Font(Font, FontStyle.Bold);
            Controls.Add(msg);

            var body = new Label();
            body.Text = firstRun ? S.FirstBody : S.SettingsBody;
            body.Location = new Point(14, 36);
            body.Size = new Size(492, 58);
            Controls.Add(body);

            box = new TextBox();
            box.Location = new Point(14, 102);
            box.Size = new Size(492, 23);
            box.Text = initialPath;
            Controls.Add(box);

            int btnY = 140;
            if (!firstRun)
            {
                loginBox = new CheckBox();
                loginBox.Text = S.MLogin;
                loginBox.Location = new Point(14, 140);
                loginBox.Size = new Size(300, 24);
                loginBox.Checked = Settings.LaunchAtLogin;
                Controls.Add(loginBox);

                var turnOff = new Button();
                turnOff.Text = S.MDisable;
                turnOff.Location = new Point(330, 138);
                turnOff.Size = new Size(176, 26);
                turnOff.Click += delegate { box.Text = ""; };
                Controls.Add(turnOff);

                hoverBox = new CheckBox();
                hoverBox.Text = S.SHover;
                hoverBox.Location = new Point(14, 168);
                hoverBox.Size = new Size(400, 24);
                hoverBox.Checked = Settings.HoverPreview;
                Controls.Add(hoverBox);

                updateBox = new CheckBox();
                updateBox.Text = S.SAutoUpdate;
                updateBox.Location = new Point(14, 196);
                updateBox.Size = new Size(400, 24);
                updateBox.Checked = Settings.AutoUpdate;
                Controls.Add(updateBox);

                // The preview's framing used to be picked here
                // too; it lives in the menu now, under the title
                // (Fred, 2026-12-01) — one place, picked where
                // it is used.

                // UI language (2.1.0, Fred 2026-12-02): the app is
                // bilingual by design, so which language the menus
                // and dialogs speak is the user's choice — follow
                // the system, or pin Chinese / English. Applies the
                // moment Settings is saved (menu rebuilt).
                var uiLangLabel = new Label();
                uiLangLabel.Text = S.SUILang;
                uiLangLabel.Location = new Point(14, 228);
                uiLangLabel.Size = new Size(180, 24);
                Controls.Add(uiLangLabel);

                uiLangCombo = new ComboBox();
                uiLangCombo.DropDownStyle = ComboBoxStyle.DropDownList;
                uiLangCombo.Location = new Point(198, 226);
                uiLangCombo.Size = new Size(160, 24);
                uiLangCombo.Items.Add(S.STransLangAuto);
                uiLangCombo.Items.Add("简体中文");
                uiLangCombo.Items.Add("English");
                int uiSel = 0;
                for (int i = 0; i < UILangCodes.Length; i++)
                    if (UILangCodes[i] == Settings.UILanguage) { uiSel = i; break; }
                uiLangCombo.SelectedIndex = uiSel;
                Controls.Add(uiLangCombo);

                // Translation target language (2.1.0): follows the
                // system by default; the display mode itself is
                // picked in the explanation window, not here.
                var langLabel = new Label();
                langLabel.Text = S.STransLang;
                langLabel.Location = new Point(14, 260);
                langLabel.Size = new Size(180, 24);
                Controls.Add(langLabel);

                langCombo = new ComboBox();
                langCombo.DropDownStyle = ComboBoxStyle.DropDownList;
                langCombo.Location = new Point(198, 258);
                langCombo.Size = new Size(160, 24);
                langCombo.Items.Add(S.STransLangAuto);
                langCombo.Items.Add("简体中文");
                langCombo.Items.Add("繁體中文");
                langCombo.Items.Add("English");
                langCombo.Items.Add("日本語");
                langCombo.Items.Add("한국어");
                langCombo.Items.Add("Français");
                langCombo.Items.Add("Deutsch");
                langCombo.Items.Add("Español");
                langCombo.Items.Add("Русский");
                int sel = 0;
                for (int i = 0; i < LangCodes.Length; i++)
                    if (LangCodes[i] == Settings.TranslationLanguage) { sel = i; break; }
                langCombo.SelectedIndex = sel;
                Controls.Add(langCombo);

                btnY = 300;
            }

            var choose = new Button();
            choose.Text = S.ChooseBtn;
            choose.Location = new Point(14, btnY);
            choose.Size = new Size(firstRun ? 140 : 126, 30);
            choose.Click += delegate
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.Description = S.ChoosePrompt;
                    if (Directory.Exists(box.Text)) dlg.SelectedPath = box.Text;
                    if (dlg.ShowDialog(this) == DialogResult.OK) box.Text = dlg.SelectedPath;
                }
            };
            Controls.Add(choose);

            if (!firstRun)
            {
                var defBtn = new Button();
                defBtn.Text = S.MDefault;
                defBtn.Location = new Point(148, btnY);
                defBtn.Size = new Size(164, 30);
                defBtn.Click += delegate { box.Text = Settings.DefaultArchiveDir; };
                Controls.Add(defBtn);
            }

            var ok = new Button();
            ok.Text = S.Ok;
            ok.Location = new Point(firstRun ? 336 : 330, btnY);
            ok.Size = new Size(80, 30);
            ok.DialogResult = DialogResult.OK;
            Controls.Add(ok);

            var cancel = new Button();
            cancel.Text = S.Cancel;
            cancel.Location = new Point(firstRun ? 426 : 420, btnY);
            cancel.Size = new Size(80, 30);
            cancel.DialogResult = DialogResult.Cancel;
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;
        }
    }

    static class TimedMessage
    {
        public static void Show(string text)
        {
            var form = new Form();
            form.Text = "NASA APOD";
            try { form.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.MaximizeBox = false;
            form.MinimizeBox = false;
            form.StartPosition = FormStartPosition.CenterScreen;
            form.ClientSize = new Size(360, 110);

            var label = new Label();
            label.Text = text;
            label.Location = new Point(14, 14);
            label.Size = new Size(332, 46);
            label.TextAlign = ContentAlignment.MiddleCenter;
            form.Controls.Add(label);

            var ok = new Button();
            ok.Text = S.Ok;
            ok.Location = new Point(140, 68);
            ok.Size = new Size(80, 28);
            ok.Click += delegate { form.Close(); };
            form.Controls.Add(ok);
            form.AcceptButton = ok;

            var timer = new System.Windows.Forms.Timer();
            timer.Interval = 3000;
            timer.Tick += delegate { timer.Stop(); form.Close(); };
            form.Shown += delegate { timer.Start(); };
            form.FormClosed += delegate { timer.Dispose(); };
            form.ShowDialog();
        }
    }

    // ------------------------------------------------------------------
    // The preview popup: the picture (trimmed, scaled to fit), its
    // title underneath — click the title to reveal the archived file
    // in Explorer, like the plugin's clickable title in Finder.
    // ------------------------------------------------------------------

    class PreviewForm : Form
    {
        private PictureBox pic;
        private Label titleLabel;
        private Label dateLabel;
        private string revealPath;

        public PreviewForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(24, 24, 28);
            StartPosition = FormStartPosition.Manual;

            pic = new PictureBox();
            pic.SizeMode = PictureBoxSizeMode.Zoom;
            pic.BackColor = Color.Black;
            Controls.Add(pic);

            titleLabel = new Label();
            titleLabel.ForeColor = Color.White;
            titleLabel.Font = new Font("Segoe UI", 10.5f, FontStyle.Bold);
            titleLabel.Cursor = Cursors.Hand;
            titleLabel.TextAlign = ContentAlignment.MiddleLeft;
            titleLabel.AutoEllipsis = true;
            titleLabel.Click += delegate
            {
                if (!string.IsNullOrEmpty(revealPath) && File.Exists(revealPath))
                {
                    Process.Start("explorer.exe", "/select,\"" + revealPath + "\"");
                    Hide();
                }
            };
            Controls.Add(titleLabel);

            dateLabel = new Label();
            dateLabel.ForeColor = Color.FromArgb(170, 170, 175);
            dateLabel.Font = new Font("Segoe UI", 9f);
            Controls.Add(dateLabel);

            Deactivate += delegate { Hide(); };
            KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) Hide();
            };
        }

        public void ShowFor(FetchResult result)
        {
            if (result == null || result.DisplayImage == null)
            {
                // Nothing to show (a video day or a failed fetch): the
                // menu carries the message; the popup stays away.
                return;
            }
            Image img = result.DisplayImage;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int maxW = Math.Min(720, wa.Width - 24);
            int maxH = (int)((wa.Height - 110) * 0.85);
            double scale = Math.Min(1.0, Math.Min((double)maxW / img.Width, (double)maxH / img.Height));
            int iw = Math.Max(160, (int)(img.Width * scale));
            int ih = Math.Max(120, (int)(img.Height * scale));

            ClientSize = new Size(iw + 16, ih + 66);
            pic.Location = new Point(8, 8);
            pic.Size = new Size(iw, ih);
            pic.Image = img;
            titleLabel.Location = new Point(10, ih + 14);
            titleLabel.Size = new Size(iw - 4, 22);
            titleLabel.Text = result.Info != null ? result.Info.Title : "";
            dateLabel.Location = new Point(10, ih + 38);
            dateLabel.Size = new Size(iw - 4, 18);
            dateLabel.Text = result.Info != null ? result.Info.Date : "";
            revealPath = result.ArchivePath;

            Location = new Point(wa.Right - Width - 12, wa.Bottom - Height - 12);
            Show();
            Activate();
        }
    }

    // ------------------------------------------------------------------
    // Shell thumbnails: a video's first frame (or any file's preview)
    // through the same image factory Explorer uses. Null when
    // Windows has no thumbnail for the file.
    // ------------------------------------------------------------------

    static class ShellThumb
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SIZE
        {
            public int cx;
            public int cy;
            public SIZE(int x, int y) { cx = x; cy = y; }
        }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItemImageFactory
        {
            void GetImage(SIZE size, int flags, out IntPtr phbm);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(string pszPath, IntPtr pbc,
            ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        public static Image GetImage(string path, int maxDim)
        {
            IntPtr hbm = IntPtr.Zero;
            try
            {
                Guid iid = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
                IShellItemImageFactory factory;
                SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory);
                factory.GetImage(new SIZE(maxDim, maxDim), 0x1 /* SIIGBF_BIGGERSIZEOK */, out hbm);
                if (hbm == IntPtr.Zero) return null;
                using (Image img = Image.FromHbitmap(hbm))
                {
                    return new Bitmap(img);
                }
            }
            catch { return null; }
            finally { if (hbm != IntPtr.Zero) DeleteObject(hbm); }
        }
    }

    static class Wallpaper
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SystemParametersInfo(int uAction, int uParam, string lpvParam, int fuWinIni);

        // The fit arrives with the call: it is picked in the
        // Set-as-Wallpaper menu at the moment of setting (Fred's
        // call, 2026-11-30 — no Settings detour), so nothing is
        // stored. WallpaperStyle 10 = fill, 6 = fit, 0 = center;
        // TileWallpaper stays 0 (never tiled).
        public static bool Set(string path, string style)
        {
            try
            {
                string v = style == "center" ? "0" : style == "fit" ? "6" : "10";
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Control Panel\\Desktop", true))
                {
                    if (key != null)
                    {
                        key.SetValue("WallpaperStyle", v);
                        key.SetValue("TileWallpaper", "0");
                    }
                }
            }
            catch { }
            // SPI_SETDESKWALLPAPER, persisted + broadcast.
            return SystemParametersInfo(20, 0, path, 0x01 | 0x02);
        }
    }

    // ------------------------------------------------------------------
    // The explanation window's data: one entry per archived day,
    // rebuilt from the archive folder itself (the .txt sidecars are
    // the record — the same files the Mac app pages through).
    // ------------------------------------------------------------------

    class ArchiveDay
    {
        public string Date;
        public string Title = "";
        public string Credit = "";
        public string Explanation = "";
        public string ImagePath;
        public string VideoPath;
        public string MediaUrl = "";
    }

    static class ArchiveScan
    {
        public static List<ArchiveDay> Scan(string dir)
        {
            var map = new Dictionary<string, ArchiveDay>();
            if (dir != null && Directory.Exists(dir))
            {
                foreach (string f in Directory.GetFiles(dir))
                {
                    string name = Path.GetFileName(f);
                    var m = Regex.Match(name, "^(\\d{4}-\\d{2}-\\d{2})");
                    if (!m.Success) continue;
                    string date = m.Groups[1].Value;
                    ArchiveDay day;
                    if (!map.TryGetValue(date, out day))
                    {
                        day = new ArchiveDay();
                        day.Date = date;
                        map[date] = day;
                    }
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext == ".jpg" || ext == ".jpeg" || ext == ".png") day.ImagePath = f;
                    else if (ext == ".mp4") day.VideoPath = f;
                    else if (ext == ".txt") ReadTxt(f, day);
                }
            }
            var list = new List<ArchiveDay>(map.Values);
            list.Sort(delegate(ArchiveDay a, ArchiveDay b)
            {
                return string.Compare(a.Date, b.Date, StringComparison.Ordinal);
            });
            return list;
        }

        private static void ReadTxt(string path, ArchiveDay day)
        {
            try
            {
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                if (lines.Length > 0) day.Title = lines[0];
                var expl = new List<string>();
                bool inExpl = false;
                foreach (string ln in lines)
                {
                    if (ln.StartsWith("Image: ", StringComparison.Ordinal)
                        || ln.StartsWith("Video: ", StringComparison.Ordinal))
                    {
                        int c = ln.IndexOf(':');
                        if (c >= 0) day.MediaUrl = ln.Substring(c + 2);
                        inExpl = false;
                        continue;
                    }
                    if (ln.StartsWith("APOD: ", StringComparison.Ordinal)) { inExpl = false; continue; }
                    if (inExpl) { expl.Add(ln); continue; }
                    if (ln == "Explanation:") inExpl = true;
                }
                for (int i = 1; i < lines.Length; i++)
                {
                    if (lines[i].StartsWith("Date: ", StringComparison.Ordinal))
                    {
                        if (i + 1 < lines.Length && lines[i + 1].Length > 0 && lines[i + 1] != "Explanation:")
                            day.Credit = lines[i + 1];
                        break;
                    }
                }
                while (expl.Count > 0 && expl[expl.Count - 1].Length == 0) expl.RemoveAt(expl.Count - 1);
                day.Explanation = string.Join("\n", expl.ToArray());
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // Explanation window: the day's picture (or a video's first
    // frame) with its title, date, credit and full explanation, and
    // prev/next paging through the local archive — the Mac app's
    // detail window, Windows-style.
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // Zoomable image canvas for the explanation window (2.0.3, Fred's
    // idea of 2026-11-30: he loves looking up at the sky, and a fitted
    // thumbnail wastes a 6000-pixel original). The wheel zooms around
    // the cursor — hovering is enough, no click needed — with the
    // fitted view as the floor (never smaller), 8x as the ceiling and
    // x1.2 per notch; the left button drags the picture with its edges
    // clamped to the canvas; a double-click resets to fit, and a fresh
    // image always starts fitted. While zooming, the magnification
    // (fitted view = 100%) briefly shows in the top-right corner. The
    // first time a picture's native pixels are clearly larger than
    // the fitted view, a one-off hint with a magnifier offers the
    // gesture; it retires for good once the user zooms or drags, and
    // fades after a few seconds otherwise.
    // ------------------------------------------------------------------
    class ZoomCanvas : Control
    {
        private Image image;
        private double zoom = 1.0;      // relative to the fit scale
        private double offsetX;         // image top-left, control coords
        private double offsetY;
        private bool dragging;
        private Point dragStart;
        private double dragOffsetX;
        private double dragOffsetY;
        private Label pctLabel;
        private Label hintLabel;
        private System.Windows.Forms.Timer pctTimer;

        public ZoomCanvas()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Black;
            TabStop = false;

            pctLabel = new Label();
            pctLabel.AutoSize = true;
            pctLabel.Font = S.UIFont(9f);
            pctLabel.ForeColor = Color.White;
            pctLabel.BackColor = Color.FromArgb(70, 70, 74);
            pctLabel.Padding = new Padding(6, 2, 6, 2);
            pctLabel.Visible = false;
            Controls.Add(pctLabel);

            hintLabel = new Label();
            hintLabel.AutoSize = true;
            hintLabel.Font = S.UIFont(9f);
            hintLabel.ForeColor = Color.White;
            hintLabel.BackColor = Color.FromArgb(70, 70, 74);
            hintLabel.Padding = new Padding(8, 3, 8, 3);
            hintLabel.Text = "🔍 " + S.ZoomHint;
            hintLabel.Visible = false;
            Controls.Add(hintLabel);

            pctTimer = new System.Windows.Forms.Timer();
            pctTimer.Interval = 900;
            pctTimer.Tick += delegate { pctTimer.Stop(); pctLabel.Visible = false; };

            // Hovering takes focus so the wheel lands here; wheel
            // events that arrive while the cursor is over the text
            // box below are ignored by the bounds check in ApplyWheel.
            MouseEnter += delegate { if (!Focused) Focus(); };
            MouseWheel += delegate(object s, MouseEventArgs e) { ApplyWheel(e); };
            MouseDown += HandleMouseDown;
            MouseMove += HandleMouseMove;
            MouseUp += delegate { dragging = false; };
            MouseLeave += delegate { dragging = false; };
            DoubleClick += delegate { ResetZoom(); };
            Resize += delegate { ClampOffsets(); UpdateHint(); };
        }

        private double FitScale
        {
            get
            {
                if (image == null || image.Width == 0 || image.Height == 0) return 1.0;
                double sx = (double)ClientSize.Width / image.Width;
                double sy = (double)ClientSize.Height / image.Height;
                return Math.Min(sx, sy);
            }
        }

        private double DispW { get { return image == null ? 0 : image.Width * FitScale * zoom; } }
        private double DispH { get { return image == null ? 0 : image.Height * FitScale * zoom; } }

        public void SetImage(Image img)
        {
            image = img;
            zoom = 1.0;
            CenterImage();
            UpdateCursor();
            UpdateHint();
            Invalidate();
        }

        public void ResetZoom()
        {
            zoom = 1.0;
            CenterImage();
            UpdateCursor();
            Invalidate();
        }

        private void CenterImage()
        {
            offsetX = (ClientSize.Width - DispW) / 2.0;
            offsetY = (ClientSize.Height - DispH) / 2.0;
        }

        private void ClampOffsets()
        {
            if (image == null) return;
            double dw = DispW, dh = DispH;
            if (dw <= ClientSize.Width) offsetX = (ClientSize.Width - dw) / 2.0;
            else
            {
                if (offsetX < ClientSize.Width - dw) offsetX = ClientSize.Width - dw;
                if (offsetX > 0) offsetX = 0;
            }
            if (dh <= ClientSize.Height) offsetY = (ClientSize.Height - dh) / 2.0;
            else
            {
                if (offsetY < ClientSize.Height - dh) offsetY = ClientSize.Height - dh;
                if (offsetY > 0) offsetY = 0;
            }
        }

        private void UpdateCursor()
        {
            Cursor = (image != null && zoom > 1.0) ? Cursors.Hand : Cursors.Default;
        }

        public void ApplyWheel(MouseEventArgs e)
        {
            if (image == null) return;
            if (!ClientRectangle.Contains(e.Location)) return;
            double steps = e.Delta / 120.0;
            if (steps == 0) return;
            ZoomTo(zoom * Math.Pow(1.2, steps), e.Location);
        }

        // Keyboard zoom (2.0.3, Fred): one 1.2x step around the
        // centre of the view, the same step the wheel takes.
        public void StepZoom(double factor)
        {
            if (image == null) return;
            ZoomTo(zoom * factor,
                new Point(ClientSize.Width / 2, ClientSize.Height / 2));
        }

        // Zoom towards newZoom, clamped to [fit, 8x], keeping the
        // picture point under the anchor stationary.
        private void ZoomTo(double newZoom, Point anchor)
        {
            if (newZoom < 1.0) newZoom = 1.0;
            if (newZoom > 8.0) newZoom = 8.0;
            if (newZoom == zoom) { ShowPct(); return; }
            double scaleOld = FitScale * zoom;
            double scaleNew = FitScale * newZoom;
            double ix = (anchor.X - offsetX) / scaleOld;
            double iy = (anchor.Y - offsetY) / scaleOld;
            zoom = newZoom;
            offsetX = anchor.X - ix * scaleNew;
            offsetY = anchor.Y - iy * scaleNew;
            ClampOffsets();
            UpdateCursor();
            ShowPct();
            Invalidate();
        }

        private void ShowPct()
        {
            pctLabel.Text = ((int)Math.Round(zoom * 100)).ToString(CultureInfo.InvariantCulture) + "%";
            pctLabel.Location = new Point(ClientSize.Width - pctLabel.Width - 10, 10);
            pctLabel.Visible = true;
            pctLabel.BringToFront();
            pctTimer.Stop();
            pctTimer.Start();
        }

        // The zoom hint is a standing affordance, not a one-shot
        // tutorial (Fred, 2026-12-01: the first cut hid after five
        // seconds and retired for good on the first zoom, which in
        // real testing meant it was never actually seen). While a
        // picture whose native pixels are clearly larger than its
        // fitted view is on screen, the hint simply stays at the
        // bottom centre; a picture with no hidden detail to reveal
        // shows nothing.
        private void UpdateHint()
        {
            bool show = image != null && FitScale <= 0.66;
            if (!show)
            {
                hintLabel.Visible = false;
                return;
            }
            hintLabel.Location = new Point((ClientSize.Width - hintLabel.Width) / 2,
                ClientSize.Height - hintLabel.Height - 12);
            hintLabel.Visible = true;
            hintLabel.BringToFront();
        }

        private void HandleMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || image == null || zoom <= 1.0) return;
            dragging = true;
            dragStart = e.Location;
            dragOffsetX = offsetX;
            dragOffsetY = offsetY;
        }

        private void HandleMouseMove(object sender, MouseEventArgs e)
        {
            if (!dragging) return;
            offsetX = dragOffsetX + (e.X - dragStart.X);
            offsetY = dragOffsetY + (e.Y - dragStart.Y);
            ClampOffsets();
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.Clear(BackColor);
            if (image == null) return;
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            var dest = new Rectangle((int)Math.Round(offsetX), (int)Math.Round(offsetY),
                (int)Math.Round(DispW), (int)Math.Round(DispH));
            e.Graphics.DrawImage(image, dest);
        }
    }

    // ------------------------------------------------------------------
    // Explanation translation (2.1.0): the engine is its own layer,
    // walled off from the rest of the app so it can be swapped
    // without touching anything else. Fred's "three insurances":
    // Microsoft first (the free Bing Translator web endpoint —
    // the same Microsoft engine, reachable direct from China, no
    // key; the old Edge auth endpoint was retired and answers
    // 404 as of 2026-12), Google's free endpoint as fallback.
    // Only NASA's public text is ever sent. Results are cached per
    // date + language under the state dir, so a day is translated
    // once and reads back offline afterwards.
    // ------------------------------------------------------------------

    static class Translator
    {
        public class Pair
        {
            public string En;
            public string Zh;
        }

        public class CacheFile
        {
            public string Hash;
            public List<int> ParaCounts;
            public List<Pair> Pairs;
        }

        // Which engine served the last successful translation
        // ("microsoft" / "google"); diagnostics and the self-test.
        public static string LastEngine;

        // Target language: the Settings override, else "follow
        // the system" — walk the user's language preference list
        // and take the first language that is not English. The
        // APOD text is English, so resolving to English would
        // silently show the original in bilingual mode and leave
        // the user thinking translation is broken (Fred hit
        // exactly this on his English-system Mac, 2026-12-02, and
        // asked whether other users would be confused — they
        // would). Only a preference list that is English all the
        // way down resolves to English.
        public static string TargetLang()
        {
            string set = Settings.TranslationLanguage;
            if (!string.IsNullOrEmpty(set)) return set;
            foreach (string pref in UserLanguagePreferences())
            {
                string code = MapUiName(pref);
                if (code != "en") return code;
            }
            return MapUiName(CultureInfo.CurrentUICulture.Name);
        }

        private static string MapUiName(string ui)
        {
            if (string.IsNullOrEmpty(ui)) return "en";
            if (ui.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                return IsTraditionalUi(ui) ? "zh-Hant" : "zh-Hans";
            if (ui.Length >= 2) return ui.Substring(0, 2).ToLowerInvariant();
            return "en";
        }

        // The user's ordered language preferences (the same list
        // the Settings language page edits); empty when unreadable.
        private static List<string> UserLanguagePreferences()
        {
            var list = new List<string>();
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Control Panel\International\User Profile"))
                {
                    var langs = (key != null) ? key.GetValue("Languages") as string[] : null;
                    if (langs != null) list.AddRange(langs);
                }
            }
            catch { }
            return list;
        }

        private static bool IsTraditionalUi(string ui)
        {
            return ui.IndexOf("TW", StringComparison.OrdinalIgnoreCase) >= 0
                || ui.IndexOf("HK", StringComparison.OrdinalIgnoreCase) >= 0
                || ui.IndexOf("Hant", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GoogleLang(string ms)
        {
            if (ms == "zh-Hans") return "zh-CN";
            if (ms == "zh-Hant") return "zh-TW";
            return ms;
        }

        // ---- sentence splitting ----

        private static readonly HashSet<string> Abbrev = new HashSet<string>
        {
            "Dr", "Mr", "Mrs", "Ms", "St", "Prof", "Sr", "Jr", "vs", "etc",
            "e.g", "i.e", "U.S", "U.K", "No", "Fig", "Eq", "approx",
            "Jan", "Feb", "Mar", "Apr", "Jun", "Jul", "Aug", "Sep", "Sept",
            "Oct", "Nov", "Dec", "a.m", "p.m", "NASA", "ESA", "JPL"
        };

        public static List<List<string>> SplitParagraphs(string text)
        {
            var paras = new List<List<string>>();
            if (string.IsNullOrEmpty(text)) return paras;
            string norm = text.Replace("\r\n", "\n").Replace("\r", "\n");
            foreach (string raw in norm.Split('\n'))
            {
                string p = raw.Trim();
                if (p.Length == 0) continue;
                paras.Add(SplitSentences(p));
            }
            return paras;
        }

        public static List<string> SplitSentences(string para)
        {
            var result = new List<string>();
            int start = 0;
            int i = 0;
            while (i < para.Length)
            {
                char c = para[i];
                if (c == '.' || c == '!' || c == '?')
                {
                    int end = i + 1;
                    // An ellipsis run counts as one terminator.
                    while (end < para.Length && para[end] == '.') end++;
                    // Closing quotes / brackets belong to the sentence.
                    while (end < para.Length && (para[end] == '"' || para[end] == '’' || para[end] == '\'' || para[end] == ')' || para[end] == ']')) end++;
                    bool boundary = false;
                    if (end >= para.Length) boundary = true;
                    else if (char.IsWhiteSpace(para[end]))
                    {
                        int next = end;
                        while (next < para.Length && char.IsWhiteSpace(para[next])) next++;
                        if (next >= para.Length) boundary = true;
                        else
                        {
                            char n = para[next];
                            if (char.IsUpper(n) || char.IsDigit(n) || n == '"' || n == '‘' || n == '(' || n == '[') boundary = true;
                        }
                    }
                    if (boundary && c == '.')
                    {
                        // Abbreviations and initials do not end a sentence.
                        int b = i - 1;
                        while (b >= 0 && (char.IsLetter(para[b]) || para[b] == '.')) b--;
                        string token = para.Substring(b + 1, i - b - 1);
                        if (Abbrev.Contains(token) || (token.Length == 1 && char.IsUpper(token[0]))) boundary = false;
                    }
                    if (boundary)
                    {
                        string s = para.Substring(start, end - start).Trim();
                        if (s.Length > 0) result.Add(s);
                        start = end;
                        i = end;
                        continue;
                    }
                    i = end;
                    continue;
                }
                i++;
            }
            string tail = para.Substring(start).Trim();
            if (tail.Length > 0) result.Add(tail);
            return result;
        }

        // ---- per-date cache ----

        private static string CachePath(string date, string lang)
        {
            string dir = Path.Combine(Settings.StateDir, "translations");
            return Path.Combine(dir, date + "." + lang + ".json");
        }

        private static string HashOf(string text)
        {
            using (var sha = System.Security.Cryptography.SHA1.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                var sb = new StringBuilder();
                foreach (byte b in h) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        public static CacheFile LoadCache(string date, string lang, string sourceText)
        {
            try
            {
                string path = CachePath(date, lang);
                if (!File.Exists(path)) return null;
                var ser = new JavaScriptSerializer();
                var cf = ser.Deserialize<CacheFile>(File.ReadAllText(path));
                if (cf == null || cf.Hash != HashOf(sourceText) || cf.Pairs == null || cf.ParaCounts == null) return null;
                return cf;
            }
            catch { return null; }
        }

        public static void SaveCache(string date, string lang, string sourceText,
            List<List<string>> paras, List<string> flatTranslated)
        {
            try
            {
                var cf = new CacheFile();
                cf.Hash = HashOf(sourceText);
                cf.ParaCounts = new List<int>();
                cf.Pairs = new List<Pair>();
                int k = 0;
                foreach (var para in paras)
                {
                    cf.ParaCounts.Add(para.Count);
                    foreach (string en in para)
                    {
                        cf.Pairs.Add(new Pair { En = en, Zh = flatTranslated[k] });
                        k++;
                    }
                }
                string dir = Path.Combine(Settings.StateDir, "translations");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var ser = new JavaScriptSerializer();
                File.WriteAllText(CachePath(date, lang), ser.Serialize(cf));
            }
            catch (Exception ex) { Core.Log("Translation cache save failed: " + ex.Message); }
        }

        // ---- engines ----

        public static async Task<List<string>> TranslateAsync(List<string> sentences, string targetLang)
        {
            if (sentences == null || sentences.Count == 0) return new List<string>();
            List<string> r = await TranslateMicrosoft(sentences, targetLang).ConfigureAwait(false);
            if (r != null) { LastEngine = "microsoft"; return r; }
            r = await TranslateGoogle(sentences, targetLang).ConfigureAwait(false);
            if (r != null) { LastEngine = "google"; return r; }
            LastEngine = null;
            return null;
        }

        private static HttpClient MakeClient()
        {
            var client = new HttpClient();
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36 Edg/120.0");
            return client;
        }

        // The Bing Translator page hands out a short-lived abuse-
        // prevention token; scrape it (with its session cookies),
        // translate one sentence per call, and rescrape once if a
        // pass fails — the token is the usual cause.
        private class BingCreds
        {
            public string Token;
            public string Key;
            public string Ig;
            public string Base; // scheme + host the translator page landed on
            public HttpClient Client;
            public DateTime FetchedUtc;
        }

        private static BingCreds bingCreds;

        private static async Task<BingCreds> FetchBingCreds()
        {
            try
            {
                var handler = new HttpClientHandler();
                handler.CookieContainer = new System.Net.CookieContainer();
                handler.UseCookies = true;
                var client = new HttpClient(handler);
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36 Edg/120.0");
                HttpResponseMessage page = await client.GetAsync("https://www.bing.com/translator").ConfigureAwait(false);
                page.EnsureSuccessStatusCode();
                string html = await page.Content.ReadAsStringAsync().ConfigureAwait(false);
                var m = System.Text.RegularExpressions.Regex.Match(html,
                    @"params_AbusePreventionHelper\s*=\s*\[(\d+),""([^""]+)"",(\d+)\]");
                if (!m.Success) { Core.Log("Bing translate: token not found on page"); return null; }
                var creds = new BingCreds();
                creds.Key = m.Groups[1].Value;
                creds.Token = m.Groups[2].Value;
                // The translate call must go to the host the page
                // actually landed on (www.bing.com redirects to
                // cn.bing.com from China; a cross-host call is
                // answered 200 with an empty body, 2026-12-02).
                Uri finalUri = (page.RequestMessage != null && page.RequestMessage.RequestUri != null)
                    ? page.RequestMessage.RequestUri
                    : new Uri("https://www.bing.com/translator");
                creds.Base = finalUri.Scheme + "://" + finalUri.Host;
                // Page variants differ: "IG":"..." on some, IG:"..."
                // on others — accept both, and treat a missing IG as
                // fatal (an empty one is answered with statusCode 400).
                var ig = System.Text.RegularExpressions.Regex.Match(html, @"""?IG""?:""([0-9A-Fa-f]+)""");
                if (!ig.Success) { Core.Log("Bing translate: IG not found on page"); return null; }
                creds.Ig = ig.Groups[1].Value;
                creds.Client = client;
                creds.FetchedUtc = DateTime.UtcNow;
                return creds;
            }
            catch (Exception ex) { Core.Log("Bing creds failed: " + Core.Describe(ex)); return null; }
        }

        private static async Task<List<string>> TranslateMicrosoft(List<string> sentences, string lang)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                BingCreds creds = bingCreds;
                if (creds == null || (DateTime.UtcNow - creds.FetchedUtc).TotalMinutes > 50)
                {
                    creds = await FetchBingCreds().ConfigureAwait(false);
                    if (creds == null) return null;
                    bingCreds = creds;
                }
                var results = new List<string>();
                bool ok = true;
                foreach (string s in sentences)
                {
                    string t = await BingOne(creds, s, lang).ConfigureAwait(false);
                    if (t == null) { ok = false; break; }
                    results.Add(t);
                }
                if (ok) return results;
                bingCreds = null; // stale token is the usual cause; rescrape and retry once
            }
            return null;
        }

        private static async Task<string> BingOne(BingCreds creds, string text, string lang)
        {
            try
            {
                string url = creds.Base + "/ttranslatev3?isVertical=1&&IG="
                    + creds.Ig + "&IID=translator.5028.1";
                var form = new Dictionary<string, string>
                {
                    { "fromLang", "en" },
                    { "to", lang },
                    { "text", text },
                    { "token", creds.Token },
                    { "key", creds.Key }
                };
                using (var content = new FormUrlEncodedContent(form))
                {
                    HttpResponseMessage resp = await creds.Client.PostAsync(url, content).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        Core.Log("Bing translate HTTP " + (int)resp.StatusCode);
                        return null;
                    }
                    string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (string.IsNullOrEmpty(json))
                    {
                        Core.Log("Bing translate: empty body");
                        return null;
                    }
                    var ser = new JavaScriptSerializer();
                    var arr = ser.Deserialize<List<Dictionary<string, object>>>(json);
                    if (arr == null || arr.Count == 0)
                    {
                        Core.Log("Bing translate: unexpected body: " + json.Substring(0, Math.Min(120, json.Length)));
                        return null;
                    }
                    var trs = arr[0]["translations"] as System.Collections.ArrayList;
                    if (trs == null || trs.Count == 0) return null;
                    var first = trs[0] as Dictionary<string, object>;
                    if (first == null) return null;
                    return first["text"] as string;
                }
            }
            catch (Exception ex) { Core.Log("Bing translate failed: " + Core.Describe(ex)); return null; }
        }

        private static async Task<List<string>> TranslateGoogle(List<string> sentences, string lang)
        {
            var results = new List<string>();
            foreach (string s in sentences)
            {
                string t = await GoogleOne(s, GoogleLang(lang)).ConfigureAwait(false);
                if (t == null) return null;
                results.Add(t);
            }
            return results;
        }

        private static async Task<string> GoogleOne(string text, string lang)
        {
            try
            {
                string url = "https://translate.googleapis.com/translate_a/single?client=gtx&sl=en&tl="
                    + Uri.EscapeDataString(lang) + "&dt=t&q=" + Uri.EscapeDataString(text);
                string json;
                using (HttpClient client = MakeClient())
                {
                    json = await client.GetStringAsync(url).ConfigureAwait(false);
                }
                var ser = new JavaScriptSerializer();
                var root = ser.Deserialize<System.Collections.ArrayList>(json);
                var segs = root[0] as System.Collections.ArrayList;
                var sb = new StringBuilder();
                foreach (object segObj in segs)
                {
                    var seg = segObj as System.Collections.ArrayList;
                    if (seg != null && seg.Count > 0 && seg[0] is string) sb.Append((string)seg[0]);
                }
                return sb.ToString();
            }
            catch (Exception ex) { Core.Log("Google translate failed: " + Core.Describe(ex)); return null; }
        }
    }

    class ExplanationForm : Form
    {
        private List<ArchiveDay> days;
        private int index;
        private ZoomCanvas pic;
        private SplitContainer split;
        private System.Windows.Forms.Timer splitSaveTimer;
        private Label titleLabel;
        private Label metaLabel;
        private TextBox explBox;
        private Button prevBtn;
        private Button nextBtn;
        private Button playBtn;
        private Button wallBtn;
        private Button fontMinusBtn;
        private Button fontPlusBtn;
        private Image shownImage;
        private Button[] modeBtns;
        private string mode;
        private int renderGen;

        // The − / + pair beside the day buttons, as on macOS:
        // one point per click, 11–20, remembered across launches.
        private void StepFontSize(int delta)
        {
            int size = Settings.ExplanationFontSize + delta;
            if (size < 11) size = 11;
            if (size > 20) size = 20;
            Settings.ExplanationFontSize = size;
            explBox.Font = new Font(explBox.Font.FontFamily, size);
            RefreshFontButtons();
        }

        private void RefreshFontButtons()
        {
            int size = Settings.ExplanationFontSize;
            fontMinusBtn.Enabled = size > 11;
            fontPlusBtn.Enabled = size < 20;
        }

        public ExplanationForm(List<ArchiveDay> days, string startDate)
        {
            this.days = days;
            index = days.Count - 1;
            if (startDate != null)
            {
                for (int i = 0; i < days.Count; i++)
                    if (days[i].Date == startDate) { index = i; break; }
            }

            Text = "NASA APOD";
            // Every titled window carries the program icon — the
            // About and Settings windows already did; this one was
            // missed (Fred, 2026-12-02: consistency across all
            // three apps' windows).
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true; // the form hears + / - / Esc first (2.0.3)
            ClientSize = new Size(780, 860);
            MinimumSize = new Size(640, 600);
            Font = S.UIFont(9f);
            FormClosed += delegate { SetImage(null); };

            // 2.0.3 (Fred): a draggable splitter between the picture
            // and the text block — the fixed picture height wasted a
            // large window and cramped a small one. The picture pane
            // keeps the height he sets (FixedPanel), the text side
            // absorbs window resizing, each pane has a floor it
            // cannot be dragged past, and the position is
            // remembered. The picture re-fits itself when its pane
            // changes height (ZoomCanvas paints to its client size)
            // and the text re-wraps on its own.
            split = new SplitContainer();
            split.Orientation = Orientation.Horizontal;
            split.Location = new Point(12, 12);
            split.Size = new Size(756, 792);
            split.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            split.FixedPanel = FixedPanel.Panel1;
            split.Panel1MinSize = 120;
            split.Panel2MinSize = 150;
            split.SplitterWidth = 6;
            split.Panel2.Padding = new Padding(0, 6, 0, 0);
            Controls.Add(split);

            pic = new ZoomCanvas();
            pic.Dock = DockStyle.Fill;
            pic.BackColor = Color.Black;
            split.Panel1.Controls.Add(pic);

            titleLabel = new Label();
            titleLabel.Dock = DockStyle.Top;
            titleLabel.Height = 28;
            titleLabel.Font = S.UIFont(13f, FontStyle.Bold);
            titleLabel.AutoEllipsis = true;

            metaLabel = new Label();
            metaLabel.Dock = DockStyle.Top;
            metaLabel.Height = 22;
            metaLabel.ForeColor = Color.FromArgb(110, 110, 115);
            metaLabel.AutoEllipsis = true;

            explBox = new TextBox();
            explBox.Dock = DockStyle.Fill;
            explBox.Multiline = true;
            explBox.ReadOnly = true;
            explBox.ScrollBars = ScrollBars.Vertical;
            explBox.Font = S.UIFont(Settings.ExplanationFontSize);

            // Translation display modes (2.1.0): a small segmented
            // row under the meta line — Original / Bilingual /
            // Translation, the choice made where it is used and
            // remembered across launches. Bilingual is the default
            // (Fred: read the stars, pick up English on the way).
            mode = Settings.TranslationMode;
            var modeBar = new Panel();
            modeBar.Dock = DockStyle.Top;
            modeBar.Height = 30;
            modeBtns = new Button[3];
            string[] modeKeys = { "original", "bilingual", "translated" };
            string[] modeTexts = { S.TransOriginal, S.TransBilingual, S.TransTranslated };
            for (int i = 0; i < 3; i++)
            {
                var b = new Button();
                b.Text = modeTexts[i];
                b.Location = new Point(i * 100, 2);
                b.Size = new Size(96, 26);
                b.Tag = modeKeys[i];
                b.Click += delegate(object sender, EventArgs e)
                {
                    string m = (string)((Button)sender).Tag;
                    if (m != mode)
                    {
                        mode = m;
                        Settings.TranslationMode = m;
                        RefreshModeButtons();
                        RenderText();
                    }
                };
                modeBar.Controls.Add(b);
                modeBtns[i] = b;
            }
            RefreshModeButtons();

            // Docking claims the last-added control first, so the
            // fill goes in first and the labels take their strips.
            split.Panel2.Controls.Add(explBox);
            split.Panel2.Controls.Add(modeBar);
            split.Panel2.Controls.Add(metaLabel);
            split.Panel2.Controls.Add(titleLabel);

            int savedSplit = Settings.ExplanationSplit;
            int maxSplit = split.Height - split.Panel2MinSize - split.SplitterWidth;
            split.SplitterDistance = Math.Max(split.Panel1MinSize, Math.Min(savedSplit, maxSplit));
            splitSaveTimer = new System.Windows.Forms.Timer();
            splitSaveTimer.Interval = 600;
            splitSaveTimer.Tick += delegate
            {
                splitSaveTimer.Stop();
                Settings.ExplanationSplit = split.SplitterDistance;
            };
            split.SplitterMoved += delegate { splitSaveTimer.Stop(); splitSaveTimer.Start(); };
            FormClosed += delegate { Settings.ExplanationSplit = split.SplitterDistance; };

            prevBtn = new Button();
            prevBtn.Text = S.MPrevDay;
            prevBtn.Location = new Point(12, 816);
            prevBtn.Size = new Size(110, 30);
            prevBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            prevBtn.Click += delegate { if (index > 0) { index--; ShowDay(); } };
            Controls.Add(prevBtn);

            nextBtn = new Button();
            nextBtn.Text = S.MNextDay;
            nextBtn.Location = new Point(130, 816);
            nextBtn.Size = new Size(110, 30);
            nextBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            nextBtn.Click += delegate { if (index < days.Count - 1) { index++; ShowDay(); } };
            Controls.Add(nextBtn);

            fontMinusBtn = new Button();
            fontMinusBtn.Text = "−";
            fontMinusBtn.Location = new Point(252, 816);
            fontMinusBtn.Size = new Size(36, 30);
            fontMinusBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            fontMinusBtn.Click += delegate { StepFontSize(-1); };
            Controls.Add(fontMinusBtn);

            fontPlusBtn = new Button();
            fontPlusBtn.Text = "+";
            fontPlusBtn.Location = new Point(294, 816);
            fontPlusBtn.Size = new Size(36, 30);
            fontPlusBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            fontPlusBtn.Click += delegate { StepFontSize(1); };
            Controls.Add(fontPlusBtn);
            RefreshFontButtons();

            playBtn = new Button();
            playBtn.Text = S.MPlayVideo;
            playBtn.Location = new Point(360, 816);
            playBtn.Size = new Size(110, 30);
            playBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            playBtn.Click += delegate
            {
                ArchiveDay d = days[index];
                if (d.VideoPath != null && File.Exists(d.VideoPath)) Process.Start(d.VideoPath);
                else if (d.MediaUrl.Length > 0) Process.Start(d.MediaUrl);
            };
            Controls.Add(playBtn);

            wallBtn = new Button();
            wallBtn.Text = S.MWallpaper;
            wallBtn.Location = new Point(478, 816);
            wallBtn.Size = new Size(132, 30);
            wallBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            // Same three-fit choice as the tray menu, popped at the
            // button; picking one sets the wallpaper at once.
            var wallMenu = new ContextMenuStrip();
            var wmFill = new ToolStripMenuItem(S.SWallpaperFill);
            wmFill.Click += delegate { SetWallpaperForDay("fill"); };
            var wmCenter = new ToolStripMenuItem(S.SWallpaperCenter);
            wmCenter.Click += delegate { SetWallpaperForDay("center"); };
            var wmFit = new ToolStripMenuItem(S.SWallpaperFit);
            wmFit.Click += delegate { SetWallpaperForDay("fit"); };
            wallMenu.Items.Add(wmFill);
            wallMenu.Items.Add(wmCenter);
            wallMenu.Items.Add(wmFit);
            wallBtn.Click += delegate { wallMenu.Show(wallBtn, new Point(0, wallBtn.Height)); };
            Controls.Add(wallBtn);

            var closeBtn = new Button();
            closeBtn.Text = S.MClose;
            closeBtn.Location = new Point(658, 816);
            closeBtn.Size = new Size(110, 30);
            closeBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            closeBtn.Click += delegate { Close(); };
            Controls.Add(closeBtn);

            ShowDay();
        }

        private void SetWallpaperForDay(string style)
        {
            ArchiveDay d = days[index];
            if (d.ImagePath != null && File.Exists(d.ImagePath))
            {
                if (Wallpaper.Set(d.ImagePath, style)) TimedMessage.Show(S.WallpaperSet);
            }
        }

        private void SetImage(Image img)
        {
            Image old = shownImage;
            shownImage = img;
            pic.SetImage(img);
            if (old != null) old.Dispose();
        }

        // Until the canvas first takes focus (on hover), wheel
        // messages land on the form; pass the ones over the picture
        // through, translated into canvas coordinates.
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (!pic.Focused)
            {
                Point p = pic.PointToClient(MousePosition);
                if (pic.ClientRectangle.Contains(p))
                    pic.ApplyWheel(new MouseEventArgs(e.Button, e.Clicks, p.X, p.Y, e.Delta));
            }
            base.OnMouseWheel(e);
        }

        // Keyboard control for the picture (2.0.3, Fred): + zooms
        // in one step, - zooms out, Esc returns to the fitted view.
        // KeyPreview routes the keys here before the focused child
        // (usually the read-only explanation box) can swallow them.
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Add || e.KeyCode == Keys.Oemplus)
            {
                pic.StepZoom(1.2);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Subtract || e.KeyCode == Keys.OemMinus)
            {
                pic.StepZoom(1.0 / 1.2);
                e.Handled = true;
            }
            else if (e.KeyCode == Keys.Escape)
            {
                pic.ResetZoom();
                e.Handled = true;
            }
            base.OnKeyDown(e);
        }

        private void ShowDay()
        {
            ArchiveDay d = days[index];
            titleLabel.Text = d.Title;
            string meta = d.Date;
            if (d.Credit.Length > 0) meta += "  ·  " + d.Credit;
            if (d.VideoPath != null || (d.ImagePath == null && d.MediaUrl.Length > 0)) meta += "  ·  " + S.MVideoNote;
            metaLabel.Text = meta;
            RenderText();
            prevBtn.Enabled = index > 0;
            nextBtn.Enabled = index < days.Count - 1;
            playBtn.Visible = d.VideoPath != null || (d.ImagePath == null && d.MediaUrl.Length > 0);
            wallBtn.Enabled = d.ImagePath != null && File.Exists(d.ImagePath);
            Image img = null;
            try
            {
                if (d.ImagePath != null && File.Exists(d.ImagePath))
                {
                    using (var ms = new MemoryStream(File.ReadAllBytes(d.ImagePath)))
                    using (var raw = Image.FromStream(ms))
                    {
                        img = Core.TrimBlackBorders(new Bitmap(raw));
                    }
                }
                else if (d.VideoPath != null && File.Exists(d.VideoPath))
                {
                    Image frame = ShellThumb.GetImage(d.VideoPath, 900);
                    if (frame != null)
                    {
                        img = Core.TrimBlackBorders(new Bitmap(frame));
                        frame.Dispose();
                    }
                }
            }
            catch (Exception ex) { Core.Log("Explanation image failed: " + ex.Message); }
            SetImage(img);
        }

        private void RefreshModeButtons()
        {
            foreach (Button b in modeBtns)
            {
                bool active = (string)b.Tag == mode;
                b.UseVisualStyleBackColor = !active;
                b.BackColor = active ? Color.FromArgb(216, 216, 222) : SystemColors.Control;
                b.Font = new Font(b.Font, active ? FontStyle.Bold : FontStyle.Regular);
            }
        }

        // Fill the text box for the current day and display mode.
        // Original shows at once; the translated modes read the
        // per-date cache first and only go to the network on a
        // miss, filling in when the answer lands (a generation
        // counter drops results the user has already navigated
        // away from). Total failure falls back to the original
        // with a note on the meta line.
        private async void RenderText()
        {
            ArchiveDay d = days[index];
            string source = d.Explanation ?? "";
            int gen = ++renderGen;
            explBox.Text = source;
            explBox.SelectionStart = 0;
            explBox.ScrollToCaret();
            if (mode == "original") return;
            string lang = Translator.TargetLang();
            if (source.Trim().Length == 0) return;
            if (lang == "en")
            {
                // Nothing to translate into — say so on the meta
                // line instead of silently showing the original
                // (Fred, 2026-12-02: a silent no-op reads as a
                // broken feature).
                if (metaLabel.Text.IndexOf(S.TransEnglishNote, StringComparison.Ordinal) < 0)
                    metaLabel.Text = metaLabel.Text + "  ·  " + S.TransEnglishNote;
                return;
            }
            var paras = Translator.SplitParagraphs(source);
            if (paras.Count == 0) return;
            var cache = Translator.LoadCache(d.Date, lang, source);
            if (cache != null)
            {
                explBox.Text = BuildDisplay(cache, lang);
                explBox.SelectionStart = 0;
                explBox.ScrollToCaret();
                return;
            }
            explBox.Text = S.Translating + "\r\n\r\n" + source;
            explBox.SelectionStart = 0;
            explBox.ScrollToCaret();
            var flat = new List<string>();
            foreach (var p in paras) flat.AddRange(p);
            List<string> translated = null;
            try { translated = await Translator.TranslateAsync(flat, lang); }
            catch { translated = null; }
            if (gen != renderGen || IsDisposed) return;
            if (translated == null || translated.Count != flat.Count)
            {
                explBox.Text = source;
                explBox.SelectionStart = 0;
                explBox.ScrollToCaret();
                metaLabel.Text = metaLabel.Text + "  ·  " + S.TransFailed;
                return;
            }
            Translator.SaveCache(d.Date, lang, source, paras, translated);
            var fresh = Translator.LoadCache(d.Date, lang, source);
            if (fresh != null)
            {
                explBox.Text = BuildDisplay(fresh, lang);
                explBox.SelectionStart = 0;
                explBox.ScrollToCaret();
            }
        }

        private string BuildDisplay(Translator.CacheFile cache, string lang)
        {
            var sb = new StringBuilder();
            int k = 0;
            bool noSpace = lang.StartsWith("zh", StringComparison.Ordinal)
                || lang == "ja" || lang == "ko";
            foreach (int count in cache.ParaCounts)
            {
                if (mode == "bilingual")
                {
                    for (int j = 0; j < count; j++)
                    {
                        Translator.Pair pair = cache.Pairs[k++];
                        if (sb.Length > 0) sb.Append("\r\n\r\n");
                        sb.Append(pair.En).Append("\r\n").Append(pair.Zh);
                    }
                }
                else
                {
                    if (sb.Length > 0) sb.Append("\r\n\r\n");
                    for (int j = 0; j < count; j++)
                    {
                        Translator.Pair pair = cache.Pairs[k++];
                        if (j > 0 && !noSpace) sb.Append(" ");
                        sb.Append(pair.Zh);
                    }
                }
            }
            return sb.ToString();
        }
    }

    // ------------------------------------------------------------------
    // Tray application: the telescope in the tray. Left-click toggles
    // the preview popup; the menu mirrors the plugin's dropdown —
    // title (clickable), Refresh with its answer, the Archive submenu,
    // plus the Windows-sibling extras (launch at login, self-update).
    // ------------------------------------------------------------------

    // ---------------- about dialog ----------------
    // The house About, shared by all three Windows tray apps:
    // name, version, Idea: Otakun, Coding: Dash, and a link labelled
    // "GitHub Repository" (never the raw URL as the link text).
    class AboutForm : Form
    {
        public AboutForm()
        {
            Text = S.MAbout.Replace("…", "");
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(340, 196);
            Font = S.UIFont(9f);

            var title = new Label();
            title.Text = "NASA APOD for Windows";
            title.Font = S.UIFont(12f, FontStyle.Bold);
            title.Location = new Point(16, 14);
            title.Size = new Size(308, 24);
            Controls.Add(title);

            var ver = new Label();
            ver.Text = "Version " + Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
            ver.Location = new Point(16, 46);
            ver.Size = new Size(308, 18);
            Controls.Add(ver);

            var idea = new Label();
            idea.Text = "Idea: Otakun";
            idea.Location = new Point(16, 78);
            idea.Size = new Size(308, 18);
            Controls.Add(idea);

            var coding = new Label();
            coding.Text = "Coding: Dash";
            coding.Location = new Point(16, 100);
            coding.Size = new Size(308, 18);
            Controls.Add(coding);

            var link = new LinkLabel();
            link.Text = "GitHub Repository";
            link.Location = new Point(16, 128);
            link.Size = new Size(308, 18);
            link.LinkClicked += delegate { Process.Start("https://github.com/iam-otakun/NASA-APOD"); };
            Controls.Add(link);

            var btn = new Button();
            btn.Text = S.MClose;
            btn.Location = new Point(244, 158);
            btn.Size = new Size(80, 28);
            btn.DialogResult = DialogResult.OK;
            Controls.Add(btn);
            AcceptButton = btn;
            CancelButton = btn;
        }
    }

    class TrayApp : ApplicationContext
    {
        private NotifyIcon tray;
        private ToolStripControlHost previewItem;
        private Panel menuPicPanel;
        private PictureBox menuPic;
        private ToolStripMenuItem titleItem;
        private ToolStripMenuItem updateItem;
        private ToolStripMenuItem wallpaperItem;
        private ToolStripMenuItem previewFitItem;
        private ToolStripMenuItem previewFixedItem;
        private System.Windows.Forms.Timer hoverTimer;
        private System.Windows.Forms.Timer hoverWatchdog;
        private DateTime lastTrayMove = DateTime.MinValue;
        private bool hoverPending;
        private bool hoverShown;
        private PreviewForm preview;
        private FetchResult current;
        private ReleaseInfo pendingUpdate;
        private bool fetching;
        private bool checkingUpdate;
        private System.Windows.Forms.Timer timer;

        private ContextMenuStrip BuildMenu()
        {
            var menu = new ContextMenuStrip();

            // The day's picture leads the menu as a real preview,
            // the way BW's card and the Mac version's thumbnail item
            // present it (Fred, 2026-12-01) — no longer squeezed
            // into the title item as a 56-pixel icon. Display only,
            // like the Mac thumbnail; shown once a picture exists.
            menuPic = new PictureBox();
            menuPic.SizeMode = PictureBoxSizeMode.Zoom;
            menuPicPanel = new Panel();
            menuPicPanel.BackColor = Color.Transparent;
            menuPicPanel.Controls.Add(menuPic);
            previewItem = new ToolStripControlHost(menuPicPanel);
            previewItem.AutoSize = false;
            previewItem.Visible = false;
            menu.Items.Add(previewItem);

            titleItem = new ToolStripMenuItem(S.NoImageYet);
            titleItem.Click += delegate { RevealCurrent(); };
            menu.Items.Add(titleItem);

            // The preview's framing is picked right here, under
            // the title it belongs to (Fred, 2026-12-01, from his
            // own testing): two choices do not earn a Settings
            // detour. The check mark shows the current framing;
            // picking the other one applies at once. Same
            // MenuPreviewFixed setting the Settings form edits.
            var previewStyleItem = new ToolStripMenuItem(S.SPreviewStyle);
            previewFitItem = new ToolStripMenuItem(S.SPreviewFit);
            previewFitItem.Click += delegate { SetMenuPreviewStyle(false); };
            previewFixedItem = new ToolStripMenuItem(S.SPreviewFixed);
            previewFixedItem.Click += delegate { SetMenuPreviewStyle(true); };
            previewStyleItem.DropDownItems.Add(previewFitItem);
            previewStyleItem.DropDownItems.Add(previewFixedItem);
            menu.Items.Add(previewStyleItem);
            SyncPreviewStyleChecks();

            // The title names the current day; Refresh and below
            // are actions — different groups, hence the break
            // (Fred, 2026-12-01).
            menu.Items.Add(new ToolStripSeparator());

            var refreshItem = new ToolStripMenuItem(S.MRefresh);
            refreshItem.Click += async delegate { await ManualRefresh(); };
            menu.Items.Add(refreshItem);

            var siteItem = new ToolStripMenuItem(S.MOpenSite);
            siteItem.Click += delegate { Process.Start(Core.PageUrl); };
            menu.Items.Add(siteItem);

            var explanationItem = new ToolStripMenuItem(S.MExplanation);
            explanationItem.Click += delegate { ShowExplanation(); };
            menu.Items.Add(explanationItem);

            // The fit is picked right here, in the submenu, and
            // applies at once (Fred, 2026-11-30) — no Settings
            // detour for a three-way choice made at the moment.
            wallpaperItem = new ToolStripMenuItem(S.MWallpaper);
            var wpFill = new ToolStripMenuItem(S.SWallpaperFill);
            wpFill.Click += delegate { SetWallpaperCurrent("fill"); };
            var wpCenter = new ToolStripMenuItem(S.SWallpaperCenter);
            wpCenter.Click += delegate { SetWallpaperCurrent("center"); };
            var wpFit = new ToolStripMenuItem(S.SWallpaperFit);
            wpFit.Click += delegate { SetWallpaperCurrent("fit"); };
            wallpaperItem.DropDownItems.Add(wpFill);
            wallpaperItem.DropDownItems.Add(wpCenter);
            wallpaperItem.DropDownItems.Add(wpFit);
            menu.Items.Add(wallpaperItem);

            menu.Items.Add(new ToolStripSeparator());

            var settingsItem = new ToolStripMenuItem(S.MSettings);
            settingsItem.Click += delegate { ShowSettings(); };
            menu.Items.Add(settingsItem);

            updateItem = new ToolStripMenuItem(S.MUpdate);
            updateItem.Click += async delegate { await CheckForUpdates(true); };
            menu.Items.Add(updateItem);

            var aboutItem = new ToolStripMenuItem(S.MAbout);
            aboutItem.Click += delegate
            {
                using (var f = new AboutForm()) f.ShowDialog();
            };
            menu.Items.Add(aboutItem);

            var quitItem = new ToolStripMenuItem(S.MQuit);
            quitItem.Click += delegate { ExitThread(); };
            menu.Items.Add(quitItem);

            return menu;
        }

        // Language switch: rebuild the menu so every item's text is
        // re-read from S in the new language, then re-apply state.
        private void RebuildMenu()
        {
            var old = tray.ContextMenuStrip;
            tray.ContextMenuStrip = BuildMenu();
            if (old != null) old.Dispose();
            RefreshMenuState();
        }

        public TrayApp()
        {
            tray = new NotifyIcon();
            tray.Text = "NASA APOD";
            try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { tray.Icon = SystemIcons.Application; }
            tray.Visible = true;
            tray.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) TogglePreview();
            };
            tray.MouseMove += delegate { NoteTrayMove(); };
            hoverTimer = new System.Windows.Forms.Timer();
            hoverTimer.Tick += delegate { HoverPop(); };
            hoverWatchdog = new System.Windows.Forms.Timer();
            hoverWatchdog.Interval = 250;
            hoverWatchdog.Tick += delegate
            {
                // Re-arm the hover pop only after the pointer has
                // left the icon for a while (no move events).
                if (hoverShown && preview != null && !preview.Visible
                    && (DateTime.Now - lastTrayMove).TotalMilliseconds > 900)
                    hoverShown = false;
            };
            hoverWatchdog.Start();
            tray.BalloonTipClicked += delegate
            {
                if (pendingUpdate != null)
                {
                    if (MessageBox.Show("Download and install NASA APOD " + pendingUpdate.Tag + " now? The app will restart.", "Update available", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    {
                        var ignored = InstallUpdate();
                    }
                }
            };

            tray.ContextMenuStrip = BuildMenu();
            preview = new PreviewForm();

            // First run: offer the archive setup once, like the plugin.
            if (Settings.ConfValue() == null)
            {
                using (var form = new SetupForm(Settings.DefaultArchiveDir, true))
                {
                    if (form.ShowDialog() == DialogResult.OK) Settings.SaveConf(Settings.ExpandHome(form.PathText));
                    else Settings.SaveConf(Settings.DefaultArchiveDir);
                }
            }
            else if (Settings.ConfValue() == "~/Pictures/NASA-Apod" || Settings.ConfValue() == "~/Pictures\\NASA-Apod")
            {
                // Heal the pre-1.0.2 default, which was saved in the
                // macOS plugin's tilde form instead of a Windows path.
                Settings.SaveConf(Settings.DefaultArchiveDir);
            }

            // The archive folder exists from the moment the app runs,
            // not only after the first picture lands in it.
            string archiveDir = Settings.EffectiveDir();
            if (archiveDir != null)
            {
                try { Directory.CreateDirectory(archiveDir); }
                catch (Exception ex) { Core.Log("Create archive dir failed: " + ex.Message); }
            }

            PreloadFromArchive();
            RefreshMenuState();

            if (NeedsFetch())
            {
                var ignored = SilentFetch();
            }

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 30 * 60 * 1000;
            timer.Tick += delegate
            {
                if (NeedsFetch())
                {
                    var ignored = SilentFetch();
                }
            };
            timer.Start();

            AppUpdate.CleanupOld();
            if (Settings.AutoUpdate && DateTime.Now - Settings.LastAppCheck > TimeSpan.FromHours(20))
            {
                var ignoredCheck = CheckForUpdates(false);
            }
        }

        protected override void ExitThreadCore()
        {
            if (timer != null) timer.Stop();
            if (hoverTimer != null) hoverTimer.Stop();
            if (hoverWatchdog != null) hoverWatchdog.Stop();
            if (preview != null) preview.Dispose();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            base.ExitThreadCore();
        }

        // APOD rolls over at midnight US Eastern; fetch when the
        // remembered date is behind, or when the last fetch is stale
        // (the plugin's 12-hour cycle).
        private static bool NeedsFetch()
        {
            string state = Settings.StateDate();
            string easternToday;
            try
            {
                TimeZoneInfo et = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
                easternToday = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, et)
                    .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            catch { easternToday = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }
            if (state == null || string.Compare(state, easternToday, StringComparison.Ordinal) < 0) return true;
            return DateTime.Now - Settings.LastFetch > TimeSpan.FromHours(12);
        }

        // Startup preload (2.0.4, Fred's ask of 2026-12-01): fill the
        // menu, tooltip and preview from the newest archived day
        // before any fetch completes, so a slow or failed first fetch
        // no longer leaves the tray showing "no image yet" (or, after
        // a failed fetch, the bare error line). A successful fetch
        // replaces the preloaded day as usual.
        private void PreloadFromArchive()
        {
            try
            {
                var days = ArchiveScan.Scan(Settings.EffectiveDir());
                for (int i = days.Count - 1; i >= 0; i--)
                {
                    ArchiveDay d = days[i];
                    try
                    {
                        var result = new FetchResult();
                        var info = new ApodInfo();
                        info.Title = d.Title;
                        info.Date = d.Date;
                        info.Credit = d.Credit;
                        info.Explanation = d.Explanation;
                        result.Info = info;
                        if (d.ImagePath != null && File.Exists(d.ImagePath))
                        {
                            using (var raw = Image.FromFile(d.ImagePath))
                                result.DisplayImage = Core.TrimBlackBorders(new Bitmap(raw));
                            result.ArchivePath = d.ImagePath;
                        }
                        else if (d.VideoPath != null && File.Exists(d.VideoPath))
                        {
                            info.IsVideo = true;
                            info.VideoUrl = d.MediaUrl;
                            result.VideoPath = d.VideoPath;
                            result.ArchivePath = d.VideoPath;
                            Image frame = ShellThumb.GetImage(d.VideoPath, 720);
                            if (frame == null) continue;
                            result.DisplayImage = Core.TrimBlackBorders(new Bitmap(frame));
                            frame.Dispose();
                        }
                        else continue;
                        current = result;
                        Core.Log("Preloaded archive day " + d.Date);
                        return;
                    }
                    catch (Exception ex) { Core.Log("Preload skipped " + d.Date + ": " + ex.Message); }
                }
            }
            catch (Exception ex) { Core.Log("Preload failed: " + ex.Message); }
        }

        private async Task<FetchResult> SilentFetch()
        {
            if (fetching) return null;
            fetching = true;
            try
            {
                FetchResult result = await Core.FetchLatest();
                if (result.Error == null && result.Info != null)
                {
                    FetchResult old = current;
                    current = result;
                    if (preview != null && preview.Visible) preview.Hide();
                    if (old != null && old.DisplayImage != null && !object.ReferenceEquals(old.DisplayImage, result.DisplayImage))
                        old.DisplayImage.Dispose();
                }
                else if (current == null)
                {
                    titleItem.Text = result.Error ?? S.Error;
                }
                RefreshMenuState();
                return result;
            }
            catch (Exception ex) { Core.Log("SilentFetch failed: " + ex.Message); return null; }
            finally { fetching = false; }
        }

        // The plugin's Refresh, reordered in 2.0.4: fetch first and
        // announce only what the fetch actually did. The old order
        // compared dates and cried success before the download had
        // even run, so a fetch that then failed (the December 2026
        // template change) still toasted "Update successfully".
        private async Task ManualRefresh()
        {
            if (fetching) return;
            string prev = Settings.StateDate();
            FetchResult result = await SilentFetch();
            if (result == null || result.Error != null || result.Info == null)
                TimedMessage.Show(S.Error);
            else if (prev != null && string.Compare(result.Info.Date, prev, StringComparison.Ordinal) <= 0)
                TimedMessage.Show(S.MsgUpToDate);
            else
                TimedMessage.Show(S.MsgUpdated);
            if (current != null && current.DisplayImage != null && preview != null && preview.Visible)
                preview.ShowFor(current);
        }

        // The two preview-framing choices in the menu's style
        // submenu: one setting (MenuPreviewFixed), a check mark
        // on the active choice, applied the moment it is picked
        // (Fred, 2026-12-01).
        private void SetMenuPreviewStyle(bool fixedFrame)
        {
            Settings.MenuPreviewFixed = fixedFrame;
            SyncPreviewStyleChecks();
            UpdateMenuPreview();
        }

        private void SyncPreviewStyleChecks()
        {
            if (previewFitItem == null || previewFixedItem == null) return;
            previewFitItem.Checked = !Settings.MenuPreviewFixed;
            previewFixedItem.Checked = Settings.MenuPreviewFixed;
        }

        private void RefreshMenuState()
        {
            SyncPreviewStyleChecks();
            if (current != null && current.Info != null)
            {
                titleItem.Text = WrapTitle(current.Info.Title);
                string trayText = "NASA APOD - " + current.Info.Title;
                if (trayText.Length >= 64) trayText = trayText.Substring(0, 63);
                tray.Text = trayText;
                UpdateMenuPreview();
                if (wallpaperItem != null)
                {
                    wallpaperItem.Enabled = !current.Info.IsVideo
                        && !string.IsNullOrEmpty(current.ArchivePath)
                        && File.Exists(current.ArchivePath);
                }
            }
        }

        // The menu's preview picture, sized by the picture itself
        // (Fred's pick of 2026-12-01, over a fixed frame or a
        // cropped fill): fit inside 320x240 keeping the aspect,
        // then the box hugs the result — a portrait day no longer
        // leaves two white slabs beside it, and the menu's width
        // falls to the title and action items. Nothing is cropped.
        private void UpdateMenuPreview()
        {
            if (previewItem == null) return;
            if (current == null || current.DisplayImage == null)
            {
                previewItem.Visible = false;
                return;
            }
            Image img = current.DisplayImage;
            menuPic.Image = img;
            if (Settings.MenuPreviewFixed)
            {
                // The fixed frame: a 320x240 stage on the same dark
                // ground as the hover preview, the picture centred
                // whole inside it — BW's card without the arrows.
                var dark = Color.FromArgb(24, 24, 28);
                menuPicPanel.BackColor = dark;
                menuPic.BackColor = dark;
                menuPic.Location = new Point(10, 4);
                menuPic.Size = new Size(320, 240);
                menuPicPanel.Size = new Size(340, 248);
            }
            else
            {
                double scale = Math.Min(320.0 / Math.Max(1, img.Width), 240.0 / Math.Max(1, img.Height));
                int w = Math.Max(1, (int)(img.Width * scale));
                int h = Math.Max(1, (int)(img.Height * scale));
                menuPicPanel.BackColor = Color.Transparent;
                menuPic.BackColor = Color.Transparent;
                menuPic.Location = new Point(10, 4);
                menuPic.Size = new Size(w, h);
                menuPicPanel.Size = new Size(w + 20, h + 8);
            }
            previewItem.Size = menuPicPanel.Size;
            previewItem.Visible = true;
        }

        // The title item wraps instead of stretching the menu: at
        // most two lines of about 42 characters, broken at word
        // boundaries, the tail of an over-long title closed with
        // an ellipsis (Fred's polish note, 2026-12-01). The tray
        // tooltip keeps its own 64-char truncation.
        private static string WrapTitle(string title)
        {
            if (string.IsNullOrEmpty(title) || title.Length <= 42) return title;
            var words = title.Split(' ');
            var lines = new System.Collections.Generic.List<string>();
            string line = "";
            foreach (string word in words)
            {
                string w = word;
                while (w.Length > 42)
                {
                    if (line.Length > 0) { lines.Add(line); line = ""; }
                    lines.Add(w.Substring(0, 42));
                    w = w.Substring(42);
                    if (lines.Count == 2) break;
                }
                if (lines.Count == 2) break;
                if (line.Length == 0) line = w;
                else if (line.Length + 1 + w.Length <= 42) line += " " + w;
                else { lines.Add(line); line = w; }
                if (lines.Count == 2) break;
            }
            if (lines.Count < 2 && line.Length > 0) lines.Add(line);
            string joined = string.Join(" ", words);
            string shown = string.Join("\r\n", lines.ToArray());
            if (shown.Replace("\r\n", " ") != joined)
            {
                // Something was left over: close the last line with
                // an ellipsis, trimming back to a word boundary.
                string last = lines[1];
                if (last.Length > 39) last = last.Substring(0, 39);
                int sp = last.LastIndexOf(' ');
                if (sp > 20) last = last.Substring(0, sp);
                shown = lines[0] + "\r\n" + last + "…";
            }
            return shown;
        }

        private void ShowExplanation()
        {
            var days = ArchiveScan.Scan(Settings.EffectiveDir());
            if (days.Count == 0)
            {
                if (current != null && current.Info != null)
                {
                    var d = new ArchiveDay();
                    d.Date = current.Info.Date;
                    d.Title = current.Info.Title;
                    d.Credit = current.Info.Credit;
                    d.Explanation = current.Info.Explanation;
                    d.ImagePath = current.Info.IsVideo ? null : current.ArchivePath;
                    d.VideoPath = current.VideoPath;
                    d.MediaUrl = current.Info.IsVideo ? current.Info.VideoUrl : (current.Info.ArchiveUrl ?? "");
                    days.Add(d);
                }
                else
                {
                    TimedMessage.Show(S.NoImageYet);
                    return;
                }
            }
            string start = current != null && current.Info != null ? current.Info.Date : null;
            using (var f = new ExplanationForm(days, start)) f.ShowDialog();
        }

        private void SetWallpaperCurrent(string style)
        {
            if (current != null && current.Info != null && !current.Info.IsVideo
                && !string.IsNullOrEmpty(current.ArchivePath) && File.Exists(current.ArchivePath))
            {
                if (Wallpaper.Set(current.ArchivePath, style)) TimedMessage.Show(S.WallpaperSet);
                else TimedMessage.Show(S.Error);
            }
        }

        // Hover pop: a tray icon raises no enter/leave events, only
        // MouseMove, so a fresh approach (first move after a quiet
        // gap) starts a short dwell; if the preview is still down
        // when it elapses, it pops. Once shown or dismissed it will
        // not pop again until the pointer has left and returned
        // (the watchdog re-arms it), so sweeping across the tray or
        // wiggling on the icon never makes it flicker.
        private void NoteTrayMove()
        {
            DateTime now = DateTime.Now;
            bool fresh = (now - lastTrayMove).TotalMilliseconds > 900;
            lastTrayMove = now;
            if (!fresh || hoverShown || hoverPending) return;
            if (!Settings.HoverPreview || preview == null || preview.Visible) return;
            hoverPending = true;
            hoverTimer.Interval = 450;
            hoverTimer.Start();
        }

        private void HoverPop()
        {
            hoverTimer.Stop();
            hoverPending = false;
            if (!Settings.HoverPreview || preview == null || preview.Visible) return;
            if (current != null && current.DisplayImage != null)
            {
                preview.ShowFor(current);
                hoverShown = true;
            }
        }

        private void TogglePreview()
        {
            if (preview == null) return;
            if (preview.Visible) { preview.Hide(); return; }
            if (current != null && current.DisplayImage != null)
            {
                preview.ShowFor(current);
            }
            else if (!fetching)
            {
                var ignored = SilentFetch();
            }
        }

        private void RevealCurrent()
        {
            if (current != null && !string.IsNullOrEmpty(current.ArchivePath) && File.Exists(current.ArchivePath))
            {
                Process.Start("explorer.exe", "/select,\"" + current.ArchivePath + "\"");
                return;
            }
            string dir = Settings.EffectiveDir();
            if (dir != null && Directory.Exists(dir)) Process.Start("explorer.exe", "\"" + dir + "\"");
        }

        // The Settings... item in the menu's last group (the same
        // final group as our other apps): the archive folder plus
        // launch-at-login, in the first-run form's Settings mode.
        private void ShowSettings()
        {
            string cur = Settings.EffectiveDir() ?? "";
            using (var form = new SetupForm(cur, false))
            {
                if (form.ShowDialog() == DialogResult.OK)
                {
                    Settings.SaveConf(Settings.ExpandHome(form.PathText));
                    Settings.LaunchAtLogin = form.LaunchChecked;
                    Settings.HoverPreview = form.HoverChecked;
                    Settings.AutoUpdate = form.UpdateChecked;
                    Settings.TranslationLanguage = form.LangCode;
                    bool langChanged = Settings.UILanguage != form.UILangCode;
                    Settings.UILanguage = form.UILangCode;
                    if (langChanged)
                    {
                        S.ReloadLanguage();
                        RebuildMenu();
                    }
                    else RefreshMenuState();
                    var ignored = SilentFetch();
                }
            }
        }

        private async Task CheckForUpdates(bool interactive)
        {
            if (checkingUpdate) return;
            checkingUpdate = true;
            try
            {
                ReleaseInfo rel = await AppUpdate.FetchLatest();
                if (rel == null)
                {
                    if (interactive)
                        MessageBox.Show("Could not check for updates. Please try again later.", "NASA APOD", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                Settings.LastAppCheck = DateTime.Now;
                Version cur = AppUpdate.CurrentVersion;
                if (rel.Version > cur)
                {
                    pendingUpdate = rel;
                    updateItem.Text = (S.Zh ? "更新到 " : "Update to ") + rel.Tag + "…";
                    if (interactive)
                    {
                        if (MessageBox.Show("NASA APOD " + rel.Tag + " is available (you have v" + cur.ToString(3) + ").\n\nDownload and install it now? The app will restart.", "Update available", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                        {
                            await InstallUpdate();
                        }
                    }
                    else
                    {
                        tray.BalloonTipTitle = "NASA APOD update";
                        tray.BalloonTipText = "Version " + rel.Tag + " is available. Click to update.";
                        tray.BalloonTipIcon = ToolTipIcon.Info;
                        tray.ShowBalloonTip(8000);
                    }
                }
                else if (interactive)
                {
                    MessageBox.Show("NASA APOD is up to date (v" + cur.ToString(3) + ").", S.MUpdate.Replace("…", ""), MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex) { Core.Log("CheckForUpdates failed: " + ex.Message); }
            finally { checkingUpdate = false; }
        }

        private async Task InstallUpdate()
        {
            if (pendingUpdate == null) return;
            updateItem.Enabled = false;
            try
            {
                tray.BalloonTipTitle = "NASA APOD";
                tray.BalloonTipText = "Downloading update " + pendingUpdate.Tag + "…";
                tray.BalloonTipIcon = ToolTipIcon.Info;
                tray.ShowBalloonTip(4000);
                string staged = await AppUpdate.Stage(pendingUpdate);
                if (staged == null)
                {
                    MessageBox.Show("The update could not be downloaded. Please try again later, or download it from GitHub.", "Update failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (AppUpdate.SwapAndRelaunch(staged))
                {
                    ExitThread();
                }
                else
                {
                    MessageBox.Show("The update could not be installed. Your current version is untouched.", "Update failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex) { Core.Log("InstallUpdate failed: " + ex.Message); }
            finally { updateItem.Enabled = true; }
        }
    }

    // ------------------------------------------------------------------
    // Entry point
    // ------------------------------------------------------------------

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            // A bare csc-built exe gets legacy TLS defaults (strong
            // crypto off) and modern hosts refuse the handshake —
            // NASA did (2026-11-24). Opt into strong crypto and
            // TLS 1.2 before the networking stack wakes up. The
            // shipped NasaApod.exe.config declares the same.
            try { AppContext.SetSwitch("Switch.System.Net.DontEnableSchUseStrongCrypto", false); }
            catch { }
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11; }
            catch { }

            bool selftest = false;
            bool updated = false;
            bool transTest = false;
            foreach (string a in args)
            {
                if (a == "--selftest") selftest = true;
                if (a == "--updated") updated = true;
                if (a == "--translate-test") transTest = true;
            }

            if (selftest) return RunSelfTest();
            if (transTest) return RunTranslateTest();

            bool createdNew = false;
            Mutex mutex = null;
            int attempts = updated ? 50 : 1;
            for (int i = 0; i < attempts && !createdNew; i++)
            {
                if (i > 0) Thread.Sleep(200);
                mutex = new Mutex(true, "NasaApodForWindows", out createdNew);
                if (!createdNew) { mutex.Dispose(); mutex = null; }
            }
            if (!createdNew) return 0; // already running

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayApp());
            GC.KeepAlive(mutex);
            return 0;
        }

        // Headless verification: one fetch cycle, results written to
        // selftest.txt in the state dir; exit code 0 unless it failed.
        private static int RunSelfTest()
        {
            var lines = new List<string>();
            int code = 0;
            try
            {
                FetchResult result = Core.FetchLatest().GetAwaiter().GetResult();
                if (result.Info != null)
                {
                    lines.Add("Date=" + result.Info.Date);
                    lines.Add("Title=" + result.Info.Title);
                    lines.Add("ArchivePath=" + (result.ArchivePath ?? ""));
                    lines.Add("DisplaySize=" + (result.DisplayImage == null
                        ? "none"
                        : result.DisplayImage.Width + "x" + result.DisplayImage.Height));
                }
                if (result.Error != null)
                {
                    lines.Add("Error=" + result.Error);
                    code = 2;
                }
            }
            catch (Exception ex)
            {
                lines.Add("EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                code = 3;
            }
            try
            {
                if (!Directory.Exists(Settings.StateDir)) Directory.CreateDirectory(Settings.StateDir);
                File.WriteAllLines(Path.Combine(Settings.StateDir, "selftest.txt"), lines.ToArray());
            }
            catch { }
            return code;
        }

        // Headless verification of the translation layer (2.1.0):
        // split a sample paragraph (abbreviations, a decimal and a
        // question included), translate it to Simplified Chinese,
        // round-trip the per-date cache; results land in
        // translate-test.txt in the state dir.
        private static int RunTranslateTest()
        {
            var lines = new List<string>();
            int code = 0;
            try
            {
                string sample = "Dr. Elena Vasquez first noticed the anomaly in 2024. "
                    + "The nebula lies 3.5 billion light-years from Earth, e.g., far beyond the U.S. team's earlier targets. "
                    + "Was anyone expecting this? No. The results appeared in the journal Nature.";
                var paras = Translator.SplitParagraphs(sample);
                var flat = new List<string>();
                foreach (var p in paras) flat.AddRange(p);
                lines.Add("Sentences=" + flat.Count);
                foreach (string s in flat) lines.Add("EN: " + s);
                List<string> zh = Translator.TranslateAsync(flat, "zh-Hans").GetAwaiter().GetResult();
                if (zh == null)
                {
                    lines.Add("Error=all engines failed");
                    code = 2;
                }
                else
                {
                    lines.Add("Engine=" + Translator.LastEngine);
                    for (int i = 0; i < zh.Count; i++) lines.Add("ZH: " + zh[i]);
                    Translator.SaveCache("test", "zh-Hans", sample, paras, zh);
                    var back = Translator.LoadCache("test", "zh-Hans", sample);
                    lines.Add("CacheRoundtrip=" + (back != null && back.Pairs.Count == flat.Count ? "ok" : "FAILED"));
                }
            }
            catch (Exception ex)
            {
                lines.Add("EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                code = 3;
            }
            try
            {
                if (!Directory.Exists(Settings.StateDir)) Directory.CreateDirectory(Settings.StateDir);
                File.WriteAllLines(Path.Combine(Settings.StateDir, "translate-test.txt"), lines.ToArray());
            }
            catch { }
            return code;
        }
    }
}
