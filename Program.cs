// Win11 Builder v1.9 - by Duy Anh
// Tích hợp driver Intel RST (VMD) + Wi-Fi vào bộ cài Windows 10/11 (boot.wim + install.wim),
// chép kèm 1 thư mục vào ổ C: sau khi cài, rồi đóng lại thành ISO.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace Win11Builder
{
    static class Program
    {
        public const string Version = "1.14";

        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            if (!IsAdmin())
            {
                try
                {
                    Process.Start(new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = true, Verb = "runas" });
                }
                catch
                {
                    MessageBox.Show("Win11 Builder cần quyền Administrator để chạy DISM.", "Win11 Builder",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }

        static bool IsAdmin()
        {
            try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
            catch { return false; }
        }
    }

    // ---------------- config.json (cài đặt nhỏ, sửa tay được) ----------------
    class Config
    {
        public static string AppDir = Path.GetDirectoryName(Application.ExecutablePath);
        static string FilePath { get { return Path.Combine(AppDir, "config.json"); } }
        Dictionary<string, string> d = new Dictionary<string, string>();

        public void Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    d = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath, Encoding.UTF8))
                        ?? new Dictionary<string, string>();
            }
            catch { d = new Dictionary<string, string>(); }
        }

        public void Save()
        {
            try
            {
                string json = new JavaScriptSerializer().Serialize(d);
                json = json.Replace("\",\"", "\",\r\n  \"").Replace("{\"", "{\r\n  \"").Replace("\"}", "\"\r\n}");
                File.WriteAllText(FilePath, json, new UTF8Encoding(false));
            }
            catch { }
        }

        public string Get(string k, string def = "")
        {
            string v;
            return d.TryGetValue(k, out v) && v != null ? v : def;
        }

        public void Set(string k, string v) { d[k] = v ?? ""; }
    }

    class WimImage
    {
        public int Index;
        public string Name = "";
        public override string ToString() { return Index + " - " + Name; }
    }

    class Job
    {
        public string Iso, Out, Work, Wifi, Folder, UnattendXml, UnattendDesc, Other = "", Script = "", Updates = "", Fonts = "";
        public List<string> FontFiles = new List<string>();
        public bool NetFx3, Gpedit, LangDefault;
        public string LangDir = "", WifiXml;
        public List<string> RtFiles = new List<string>();
        public string RtCmd, AppCmd, AppTarget;
        public bool RtPreLogon;
        public List<RegOp> RegOps = new List<RegOp>();
        public List<string> Features = new List<string>();
        public List<string> Appx = new List<string>();
        public bool TouchInstall { get { return HasRst || Wifi != "" || Other != "" || Folder != "" || Script != "" || Updates != "" || Fonts != "" || WifiXml != null || NetFx3 || Gpedit || LangDir != "" || RegOps.Count > 0 || Features.Count > 0 || Appx.Count > 0 || RtFiles.Count > 0 || AppCmd != null; } }
        public string[] Rst = new string[4];
        public List<int> Indexes; // null = tất cả
        public bool Optimize, Cleanup;
        public bool HasRst { get { return Rst.Any(r => !string.IsNullOrEmpty(r)); } }
    }

    // ============================== TẢI DRIVER INTEL ==============================
    static class DrvCatalog
    {
        // trang Intel (đọc link mới nhất) + link dự phòng nếu không đọc được trang
        public static readonly string[] RstPages =
        {
            "https://www.intel.com/content/www/us/en/download/920456/",
            "https://www.intel.com/content/www/us/en/download/930427/intel-rapid-storage-technology-intel-rst-installation-for-12th-to-15th-gen-platforms.html",
            "https://www.intel.com/content/www/us/en/download/19512/intel-rapid-storage-technology-driver-installation-software-with-intel-optane-memory-10th-and-11th-gen-platforms.html",
            "https://www.intel.com/content/www/us/en/download/19755/intel-rapid-storage-technology-driver-installation-software-with-intel-optane-memory-8th-and-9th-gen-platforms.html"
        };
        static readonly string[] RstFallback =
        {
            "https://downloadmirror.intel.com/920457/SetupRST.exe",
            "https://downloadmirror.intel.com/930430/SetupRST.exe",
            "https://downloadmirror.intel.com/773229/SetupRST.exe",
            "https://downloadmirror.intel.com/773230/SetupRST.exe"
        };
        public const string WifiPage = "https://www.intel.com/content/www/us/en/download/18231/intel-proset-wireless-software-and-wi-fi-drivers-for-it-administrators.html";
        const string WifiFallback = "https://downloadmirror.intel.com/930341/WiFi-24.80.0-Driver64-Win10-Win11.zip";
        const string UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";

        static WebClient Client()
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
            var wc = new WebClient { Encoding = Encoding.UTF8 };
            wc.Headers[HttpRequestHeader.UserAgent] = UA;
            wc.Headers[HttpRequestHeader.Accept] = "text/html,application/xhtml+xml,*/*";
            wc.Headers[HttpRequestHeader.AcceptLanguage] = "en-US,en;q=0.9";
            return wc;
        }

        // key: rst0..rst3, wifi. Trả về link tải + phiên bản (nếu đọc được)
        static string Resolve(string key, out string ver, Action<string> note)
        {
            ver = "";
            bool wifi = key == "wifi";
            int i = wifi ? -1 : int.Parse(key.Substring(3));
            string page = wifi ? WifiPage : RstPages[i];
            string html = null;
            try { using (var wc = Client()) html = wc.DownloadString(page).Replace("\\/", "/"); }
            catch (Exception ex) { note("Không đọc được trang Intel (" + ex.Message + ") — dùng link dự phòng."); }
            if (html != null)
            {
                var links = Regex.Matches(html, @"https?://downloadmirror\.intel\.com/(\d+)/[^""'\s<>\\]+").Cast<Match>().Select(m => m.Value).Distinct().ToList();
                if (wifi)
                {
                    string z = links.FirstOrDefault(u => Regex.IsMatch(u, @"WiFi-[\d.]+-Driver64-Win10-Win11\.zip$", RegexOptions.IgnoreCase));
                    if (z != null)
                    {
                        ver = Regex.Match(z, @"WiFi-([\d.]+)-").Groups[1].Value;
                        return z;
                    }
                }
                else
                {
                    var mv = Regex.Match(html, @"Driver\s*\(?\s*(\d+\.\d+\.\d+\.\d+(?:\.\d+)?)");
                    if (mv.Success) ver = mv.Groups[1].Value;
                    string ex = links.FirstOrDefault(u => u.EndsWith("/SetupRST.exe", StringComparison.OrdinalIgnoreCase));
                    if (ex != null) return ex;
                    // trang chỉ có link ReadMe/Release notes: SetupRST.exe nằm cùng thư mục tải
                    var id = links.Select(u => Regex.Match(u, @"intel\.com/(\d+)/").Groups[1].Value).FirstOrDefault(x => x != "");
                    if (id != null) return "https://downloadmirror.intel.com/" + id + "/SetupRST.exe";
                }
                note("Trang Intel không có link tải trực tiếp — dùng link dự phòng.");
            }
            return wifi ? WifiFallback : RstFallback[i];
        }

        public static string Download(string key, string dir, Action<int> progress, Action<string> note, out string ver)
        {
            string url = Resolve(key, out ver, note);
            string name = Uri.UnescapeDataString(Path.GetFileName(new Uri(url).AbsolutePath));
            Directory.CreateDirectory(dir);
            string dst = Path.Combine(dir, name), tmp = dst + ".part";
            using (var wc = Client())
            using (var done = new ManualResetEvent(false))
            {
                Exception err = null;
                wc.Headers[HttpRequestHeader.Referer] = "https://www.intel.com/";
                wc.DownloadProgressChanged += (s, e) => { if (progress != null) progress(e.ProgressPercentage); };
                wc.DownloadFileCompleted += (s, e) => { err = e.Error; done.Set(); };
                wc.DownloadFileAsync(new Uri(url), tmp);
                done.WaitOne();
                if (err != null) { try { File.Delete(tmp); } catch { } throw new Exception(err.Message + " (" + url + ")"); }
            }
            byte[] h = new byte[2];
            using (var fs = File.OpenRead(tmp)) fs.Read(h, 0, 2);
            bool zip = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            bool ok = zip ? (h[0] == 'P' && h[1] == 'K') : (h[0] == 'M' && h[1] == 'Z');
            if (!ok || new FileInfo(tmp).Length < 1000000) { File.Delete(tmp); throw new Exception("file tải về không hợp lệ (" + url + ")"); }
            foreach (var old in Directory.GetFiles(dir)) if (!old.EndsWith(".part")) try { File.Delete(old); } catch { }
            File.Move(tmp, dst);
            return dst;
        }
    }

    // ============================== PHẦN MỀM NỀN (RUNTIME) ==============================
    class RtDef
    {
        public string Key, Name, Note, File;
        public bool FromIso;
    }

    static class RtCatalog
    {
        public static readonly List<RtDef> All = new List<RtDef>
        {
            new RtDef { Key = "vc", Name = "Visual C++ Redistributable AIO (2005 → mới nhất, x86 + x64)", Note = "Bản gộp đủ các đời VC++ của abbodi1406 (GitHub)", File = "VisualCppRedist_AIO_x86_x64.exe" },
            new RtDef { Key = "java", Name = "Java 8 (Eclipse Temurin JRE, x64)", Note = "Java miễn phí, chạy được app viết cho Oracle Java 8", File = "Java8_JRE_x64.msi" },
            new RtDef { Key = "py", Name = "Python 3 mới nhất (x64)", Note = "Cài cho mọi tài khoản, tự thêm vào PATH", File = "Python3_x64.exe" },
            new RtDef { Key = "netfx35", Name = ".NET Framework 3.5", Note = "Bật offline từ chính ISO (sources\\sxs), không cần tải. Cùng công tắc với tab 4", FromIso = true },
            new RtDef { Key = "ndp481", Name = ".NET Framework 4.8.1 (bộ cài offline)", Note = "Win 10 (1903 trở lên) và Win 11 đã có sẵn .NET 4.8. Chọn khi app đòi 4.8.1 trên Win 10", File = "NDP481_x86_x64.exe" },
        };

        public static RtDef Get(string k) { return All.FirstOrDefault(d => d.Key == k); }
        public const string CmdFile = @"C:\Windows\Setup\Scripts\W11B\Runtimes\CaiRuntime.cmd";
        public const string DoneFile = @"C:\Windows\Setup\Scripts\W11B\Runtimes\W11B.done";

        public static string Dir { get { return DirOf("runtimes"); } }

        // thư mục cạnh tool (không ghi được thì dùng %LocalAppData%\Win11Builder)
        public static string DirOf(string sub)
        {
            {
                string dir = Path.Combine(Config.AppDir, sub);
                try
                {
                    Directory.CreateDirectory(dir);
                    string probe = Path.Combine(dir, ".w11b");
                    System.IO.File.WriteAllText(probe, "");
                    System.IO.File.Delete(probe);
                }
                catch
                {
                    dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Win11Builder", sub);
                    Directory.CreateDirectory(dir);
                }
                return dir;
            }
        }

        public static string PathOf(RtDef d) { return d.File == null ? null : Path.Combine(Dir, d.File); }

        // Dòng lệnh cài im lặng (trong CaiRuntime.cmd, %D% = thư mục chứa bộ cài)
        public static string InstallLine(RtDef d)
        {
            switch (d.Key)
            {
                case "vc": return "start \"\" /wait \"%D%" + d.File + "\" /ai /gm2";
                case "java": return "start \"\" /wait msiexec /i \"%D%" + d.File + "\" /qn /norestart ADDLOCAL=FeatureMain,FeatureEnvironment,FeatureJarFileRunWith,FeatureJavaHome";
                case "py": return "start \"\" /wait \"%D%" + d.File + "\" /quiet InstallAllUsers=1 PrependPath=1 Include_test=0 Include_launcher=1";
                case "ndp481": return "start \"\" /wait \"%D%" + d.File + "\" /q /norestart";
            }
            return null;
        }

        public static string InstallCmd(List<RtDef> list)
        {
            var b = new StringBuilder();
            b.AppendLine("@echo off");
            b.AppendLine("rem Win11 Builder - cai phan mem nen (chay 1 lan o lan dang nhap dau)");
            b.AppendLine("title Dang cai phan mem nen (C++, Java, Python, .NET)...");
            b.AppendLine("set \"D=%~dp0\"");
            b.AppendLine("set \"LOG=C:\\Windows\\Setup\\Scripts\\W11B\\Runtimes.log\"");
            b.AppendLine("if exist \"%D%W11B.done\" exit /b 0");
            b.AppendLine(">>\"%LOG%\" echo ==== %date% %time% bat dau (%USERNAME%)");
            foreach (var d in list)
            {
                b.AppendLine("echo Dang cai: " + Path.GetFileNameWithoutExtension(d.File) + " ...");
                b.AppendLine(">>\"%LOG%\" echo %date% %time% Bat dau: " + d.File);
                b.AppendLine(InstallLine(d));
                b.AppendLine(">>\"%LOG%\" echo %date% %time% Xong: " + d.File + " - ma thoat %errorlevel%");
            }
            b.AppendLine(">\"%D%W11B.done\" echo %date% %time%");
            b.AppendLine("del /f /q \"%D%*.exe\" \"%D%*.msi\" >nul 2>&1");
            b.AppendLine("exit /b 0");
            return b.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
        }

        // Tải bộ cài mới nhất. Trả về phiên bản (nếu biết).
        public static string Download(RtDef d, Action<int> progress)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
            string url = null, ver = "", zipUrl = null;
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "Win11Builder";
                var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                switch (d.Key)
                {
                    case "vc":
                    {
                        var rel = js.Deserialize<Dictionary<string, object>>(wc.DownloadString("https://api.github.com/repos/abbodi1406/vcredist/releases/latest"));
                        object o;
                        if (rel.TryGetValue("tag_name", out o)) ver = Convert.ToString(o);
                        var assets = rel.TryGetValue("assets", out o) ? o as System.Collections.IEnumerable : null;
                        if (assets != null)
                            foreach (var a0 in assets)
                            {
                                var a = a0 as IDictionary<string, object>;
                                if (a == null || !a.ContainsKey("name")) continue;
                                string n = Convert.ToString(a["name"]), u = Convert.ToString(a["browser_download_url"]);
                                if (Regex.IsMatch(n, @"AIO.*x86_x64.*\.exe$", RegexOptions.IgnoreCase) && url == null) url = u;
                                else if (Regex.IsMatch(n, @"AIO.*x86_x64.*\.zip$", RegexOptions.IgnoreCase) && zipUrl == null) zipUrl = u;
                            }
                        if (url == null && zipUrl == null) throw new Exception("không thấy file VisualCppRedist_AIO_x86_x64 trong bản phát hành mới nhất");
                        break;
                    }
                    case "java":
                    {
                        var arr = js.Deserialize<object[]>(wc.DownloadString("https://api.adoptium.net/v3/assets/latest/8/hotspot?os=windows&architecture=x64&image_type=jre&vendor=eclipse"));
                        foreach (var a0 in arr)
                        {
                            var a = a0 as IDictionary<string, object>;
                            var bin = a != null && a.ContainsKey("binary") ? a["binary"] as IDictionary<string, object> : null;
                            var inst = bin != null && bin.ContainsKey("installer") ? bin["installer"] as IDictionary<string, object> : null;
                            if (inst == null || !inst.ContainsKey("link")) continue;
                            url = Convert.ToString(inst["link"]);
                            if (a.ContainsKey("release_name")) ver = Convert.ToString(a["release_name"]);
                            break;
                        }
                        if (url == null) url = "https://api.adoptium.net/v3/installer/latest/8/ga/windows/x64/jre/hotspot/normal/eclipse";
                        break;
                    }
                    case "py":
                    {
                        string html = wc.DownloadString("https://www.python.org/downloads/windows/");
                        Version best = null;
                        foreach (Match m in Regex.Matches(html, @"python-(3\.\d+\.\d+)-amd64\.exe"))
                        {
                            var v = new Version(m.Groups[1].Value);
                            if (best == null || v > best) best = v;
                        }
                        if (best == null) throw new Exception("không đọc được phiên bản Python mới nhất trên python.org");
                        ver = best.ToString();
                        url = "https://www.python.org/ftp/python/" + ver + "/python-" + ver + "-amd64.exe";
                        break;
                    }
                    case "ndp481":
                        url = "https://go.microsoft.com/fwlink/?linkid=2203305";
                        ver = "4.8.1";
                        break;
                    default: throw new Exception("mục này không cần tải");
                }
            }

            string dst = PathOf(d), tmp = dst + ".part";
            DownloadFile(url ?? zipUrl, tmp, progress);
            if (url == null)
            {
                // bản phát hành chỉ có zip: lấy file exe ra
                string tmp2 = tmp + ".exe";
                using (var z = ZipFile.OpenRead(tmp))
                {
                    var e = z.Entries.FirstOrDefault(x => x.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
                    if (e == null) throw new Exception("file zip không có exe");
                    e.ExtractToFile(tmp2, true);
                }
                System.IO.File.Delete(tmp);
                System.IO.File.Move(tmp2, tmp);
            }
            var fi = new FileInfo(tmp);
            byte[] head = new byte[4];
            using (var fs = System.IO.File.OpenRead(tmp)) fs.Read(head, 0, 4);
            bool isMsi = d.File.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);
            bool okHead = isMsi ? (head[0] == 0xD0 && head[1] == 0xCF && head[2] == 0x11 && head[3] == 0xE0) : (head[0] == 'M' && head[1] == 'Z');
            if (fi.Length < 1000000 || !okHead) { System.IO.File.Delete(tmp); throw new Exception("file tải về không hợp lệ"); }
            if (System.IO.File.Exists(dst)) System.IO.File.Delete(dst);
            System.IO.File.Move(tmp, dst);
            return ver;
        }

        static void DownloadFile(string url, string dst, Action<int> progress)
        {
            using (var wc = new WebClient())
            using (var done = new ManualResetEvent(false))
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "Win11Builder";
                Exception err = null;
                wc.DownloadProgressChanged += (s, e) => { if (progress != null) progress(e.ProgressPercentage); };
                wc.DownloadFileCompleted += (s, e) => { err = e.Error; done.Set(); };
                wc.DownloadFileAsync(new Uri(url), dst);
                done.WaitOne();
                if (err != null) { try { System.IO.File.Delete(dst); } catch { } throw err; }
            }
        }
    }

    // ============================== APP MỞ LẦN ĐẦU ==============================
    static class AutoApp
    {
        public static readonly string[] Presets =
        {
            "",
            "/S",
            "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-",
            "/quiet /norestart",
            "/qn /norestart",
            "/silent",
            "--auto",
        };

        // Đoán kiểu bộ cài để gợi ý thông số cài im lặng
        public static string Detect(string file, out string args)
        {
            args = null;
            if (file.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) { args = "/qn /norestart"; return "Bộ cài MSI"; }
            try
            {
                byte[] buf;
                using (var fs = File.OpenRead(file))
                {
                    buf = new byte[(int)Math.Min(fs.Length, 6 * 1024 * 1024)];
                    int n = 0, r;
                    while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
                }
                string s = Encoding.ASCII.GetString(buf);
                if (s.Contains("Inno Setup")) { args = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-"; return "Bộ cài Inno Setup"; }
                if (s.Contains("Nullsoft") || s.Contains("NullsoftInst")) { args = "/S"; return "Bộ cài NSIS"; }
                if (s.Contains("InstallShield")) { args = "/s /v\"/qn /norestart\""; return "Bộ cài InstallShield"; }
                if (s.Contains("WiX Toolset") || s.Contains("WixBundle")) { args = "/quiet /norestart"; return "Bộ cài WiX"; }
            }
            catch { }
            return null;
        }

        public static string LaunchCmd(string target, string args, bool waitNet)
        {
            bool msi = target.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);
            string a = (args ?? "").Trim().Replace("%", "%%");
            var b = new StringBuilder();
            b.AppendLine("@echo off");
            b.AppendLine("chcp 65001 >nul");
            b.AppendLine("rem Win11 Builder - mo app 1 lan o lan dang nhap dau");
            b.AppendLine("title Mo app lan dau - Win11 Builder");
            b.AppendLine("set \"EXE=" + target + "\"");
            b.AppendLine("set \"LOG=C:\\Windows\\Setup\\Scripts\\W11B\\MoApp.log\"");
            b.AppendLine("if exist \"%EXE%\" goto :found");
            b.AppendLine("echo Khong tim thay \"%EXE%\"");
            b.AppendLine(">>\"%LOG%\" echo %date% %time% Khong tim thay \"%EXE%\"");
            b.AppendLine("timeout /t 30");
            b.AppendLine("exit /b 1");
            b.AppendLine(":found");
            if (waitNet)
            {
                b.AppendLine("set /a N=0");
                b.AppendLine(":waitnet");
                b.AppendLine("ping -n 1 -w 2000 8.8.8.8 2>nul | find \"TTL=\" >nul && goto :netok");
                b.AppendLine("ping -n 1 -w 2000 1.1.1.1 2>nul | find \"TTL=\" >nul && goto :netok");
                b.AppendLine("if %N%==0 echo Dang cho ket noi mang... bam Y de mo app luon.");
                b.AppendLine("set /a N+=1");
                b.AppendLine("if %N% geq 120 goto :netok");
                b.AppendLine("choice /c YN /t 5 /d N /n >nul");
                b.AppendLine("if errorlevel 2 goto :waitnet");
                b.AppendLine(":netok");
            }
            b.AppendLine("for %%D in (\"%EXE%\") do set \"DIR=%%~dpD\"");
            b.AppendLine(">>\"%LOG%\" echo %date% %time% Chay \"%EXE%\" " + a);
            b.AppendLine("echo Dang mo \"%EXE%\" ...");
            if (msi) b.AppendLine("start \"\" /wait msiexec /i \"%EXE%\" " + (a == "" ? "/qn /norestart" : a));
            else b.AppendLine("start \"\" /D \"%DIR%\" \"%EXE%\"" + (a == "" ? "" : " " + a));
            b.AppendLine("exit /b 0");
            return b.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
        }
    }

    // ============================== AUTOUNATTEND ==============================
    class Opt
    {
        public string Value, Text;
        public Opt(string v, string t) { Value = v; Text = t; }
        public override string ToString() { return Text; }
    }

    class UaSettings
    {
        public static readonly Opt[] UiLangs =
        {
            new Opt("", "Theo ISO (tự nhận ngôn ngữ của ISO)"), new Opt("en-US", "English (United States) - en-US"),
            new Opt("vi-VN", "Tiếng Việt - vi-VN (ISO phải có tiếng Việt)"), new Opt("en-GB", "English (United Kingdom) - en-GB")
        };
        public static readonly Opt[] Regions =
        {
            new Opt("vi-VN", "Việt Nam - vi-VN"), new Opt("en-US", "United States - en-US"), new Opt("en-GB", "United Kingdom - en-GB")
        };
        public static readonly Opt[] Keyboards =
        {
            new Opt("0409:00000409", "US (bàn phím Mỹ)"), new Opt("042a:0000042a", "Vietnamese")
        };
        public static readonly Opt[] TimeZones =
        {
            new Opt("SE Asia Standard Time", "(UTC+07:00) Bangkok, Hà Nội, Jakarta"),
            new Opt("China Standard Time", "(UTC+08:00) Bắc Kinh, Hồng Kông"),
            new Opt("Singapore Standard Time", "(UTC+08:00) Singapore, Kuala Lumpur"),
            new Opt("Tokyo Standard Time", "(UTC+09:00) Tokyo, Osaka"),
            new Opt("UTC", "(UTC) Coordinated Universal Time"),
            new Opt("GMT Standard Time", "(UTC+00:00) London, Dublin"),
            new Opt("Eastern Standard Time", "(UTC-05:00) Eastern Time (US)"),
            new Opt("Pacific Standard Time", "(UTC-08:00) Pacific Time (US)")
        };
        public static readonly Opt[] WifiSecs =
        {
            new Opt("WPA2PSK", "WPA2-Personal (phổ biến nhất)"), new Opt("WPA3SAE", "WPA3-Personal"), new Opt("open", "Không mật khẩu")
        };

        // Key cài đặt mặc định (generic) của Microsoft: chỉ để chọn phiên bản khi cài, KHÔNG kích hoạt bản quyền.
        static readonly Dictionary<string, string> GenericKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Home", "YTMG3-N6DKC-DKB77-7M9GH-8HVX7" },
            { "Home N", "4CPRK-NM3K3-X6XXQ-RXX86-WXCHW" },
            { "Home Single Language", "BT79Q-G7N6G-PGBYW-4YWX6-6F4BT" },
            { "Pro", "VK7JG-NPHTM-C97JM-9MPGT-3V66T" },
            { "Pro N", "2B87N-8KFHP-DKV6R-Y2C8J-PKCKT" },
            { "Pro for Workstations", "DXG7C-N36C4-C4HTG-X4T3X-2YV77" },
            { "Pro Education", "8PTT6-RNW4C-6V7J2-C2D3X-MHBPB" },
            { "Education", "YNMGQ-8RYV3-4PGQ3-C8XTP-7CFBY" },
            { "Enterprise", "NPPR9-FWDCX-D2C8J-H872K-2YT43" }
        };

        public string UiLang = "", Region = "vi-VN", Keyboard = "0409:00000409", TimeZone = "SE Asia Standard Time";
        public string PcName = "", User = "Admin", Pass = "";
        public bool BypassTpm = true, BypassMsa = true, HideOobe = true, NoOobeUpdate = true;
        public string Edition = "";        // tên phiên bản cài (tự chọn Pro nếu trống)
        public string WifiSsid = "", WifiPass = "", WifiSec = "WPA2PSK";
        public string IsoLang = "", ImageLang = ""; // không lưu: ngôn ngữ của ISO / ngôn ngữ mặc định đã tích hợp

        public void Load(Config c)
        {
            UiLang = c.Get("ua_uilang", UiLang); Region = c.Get("ua_region", Region);
            Keyboard = c.Get("ua_keyboard", Keyboard); TimeZone = c.Get("ua_timezone", TimeZone);
            PcName = c.Get("ua_pcname", PcName); User = c.Get("ua_user", User); Pass = c.Get("ua_pass", Pass);
            BypassTpm = c.Get("ua_bypass_tpm", "1") == "1"; BypassMsa = c.Get("ua_bypass_msa", "1") == "1";
            HideOobe = c.Get("ua_hide_oobe", "1") == "1"; NoOobeUpdate = c.Get("ua_no_oobe_update", "1") == "1";
            Edition = c.Get("ua_edition", "");
            WifiSsid = c.Get("ua_wifi_ssid", WifiSsid); WifiPass = c.Get("ua_wifi_pass", WifiPass); WifiSec = c.Get("ua_wifi_sec", WifiSec);
        }

        public void Save(Config c)
        {
            c.Set("ua_uilang", UiLang); c.Set("ua_region", Region); c.Set("ua_keyboard", Keyboard);
            c.Set("ua_timezone", TimeZone); c.Set("ua_pcname", PcName); c.Set("ua_user", User); c.Set("ua_pass", Pass);
            c.Set("ua_bypass_tpm", BypassTpm ? "1" : "0"); c.Set("ua_bypass_msa", BypassMsa ? "1" : "0");
            c.Set("ua_hide_oobe", HideOobe ? "1" : "0"); c.Set("ua_no_oobe_update", NoOobeUpdate ? "1" : "0");
            c.Set("ua_edition", Edition);
            c.Set("ua_wifi_ssid", WifiSsid); c.Set("ua_wifi_pass", WifiPass); c.Set("ua_wifi_sec", WifiSec);
        }

        public string Validate()
        {
            if (PcName != "")
            {
                if (!Regex.IsMatch(PcName, @"^[A-Za-z0-9-]{1,15}$")) return "Tên máy chỉ gồm chữ không dấu, số, dấu '-' và tối đa 15 ký tự.";
                if (Regex.IsMatch(PcName, @"^\d+$")) return "Tên máy không được chỉ toàn số.";
            }
            if (User != "")
            {
                if (User.Length > 20) return "Tên tài khoản tối đa 20 ký tự.";
                if (Regex.IsMatch(User, "[\\\\/\\[\\]:;|=,+*?<>\"@]")) return "Tên tài khoản có ký tự không hợp lệ.";
                string u = User.ToLowerInvariant();
                if (u == "administrator" || u == "guest" || u == "defaultaccount") return "Không dùng được tên tài khoản hệ thống: " + User;
            }
            if (WifiSsid != "")
            {
                if (Encoding.UTF8.GetByteCount(WifiSsid) > 32) return "Tên Wi-Fi (SSID) tối đa 32 ký tự.";
                if (WifiSsid.Contains("\"")) return "Tên Wi-Fi không được chứa dấu \".";
                if (WifiSec != "open" && (WifiPass.Length < 8 || WifiPass.Length > 63)) return "Mật khẩu Wi-Fi phải dài 8–63 ký tự.";
            }
            return null;
        }

        public string Summary()
        {
            var p = new List<string>();
            p.Add(Region);
            p.Add("máy: " + (PcName == "" ? "ngẫu nhiên" : PcName));
            p.Add("user: " + (User == "" ? "nhập khi cài" : User));
            if (Edition != "") p.Add(Edition);
            if (WifiSsid != "") p.Add("Wi-Fi " + WifiSsid);
            if (BypassTpm) p.Add("bỏ TPM");
            if (BypassMsa) p.Add("bỏ TK Microsoft");
            if (NoOobeUpdate) p.Add("không cập nhật lúc cài");
            return string.Join(" · ", p);
        }

        public static string PickEdition(List<string> names, string current)
        {
            if (names == null || names.Count == 0) return current ?? "";
            if (!string.IsNullOrEmpty(current) && names.Contains(current)) return current;
            var pro = names.FirstOrDefault(n => Regex.IsMatch(n, @"\sPro$", RegexOptions.IgnoreCase));
            return pro ?? names[0];
        }

        public string EditionKey()
        {
            if (Edition == "") return null;
            string n = Regex.Replace(Edition, @"^Windows\s+1[01]\s+", "", RegexOptions.IgnoreCase).Trim();
            string k;
            return GenericKeys.TryGetValue(n, out k) ? k : null;
        }

        public string WifiProfileXml()
        {
            if (WifiSsid == "") return null;
            string x = System.Security.SecurityElement.Escape(WifiSsid);
            bool open = WifiSec == "open";
            var b = new StringBuilder();
            b.AppendLine("<?xml version=\"1.0\"?>");
            b.AppendLine("<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">");
            b.AppendLine("  <name>" + x + "</name>");
            b.AppendLine("  <SSIDConfig><SSID><name>" + x + "</name></SSID></SSIDConfig>");
            b.AppendLine("  <connectionType>ESS</connectionType>");
            b.AppendLine("  <connectionMode>auto</connectionMode>");
            b.AppendLine("  <MSM><security>");
            b.AppendLine("    <authEncryption><authentication>" + (open ? "open" : WifiSec) + "</authentication><encryption>" + (open ? "none" : "AES") +
                         "</encryption><useOneX>false</useOneX></authEncryption>");
            if (!open)
                b.AppendLine("    <sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>" +
                             System.Security.SecurityElement.Escape(WifiPass) + "</keyMaterial></sharedKey>");
            b.AppendLine("  </security></MSM>");
            b.AppendLine("</WLANProfile>");
            return b.ToString();
        }

        // Chặn Windows Update tạm thời trong lúc cài/OOBE (kể cả khi cắm dây LAN):
        // trỏ WU về máy chủ WSUS giả 127.0.0.1 + không cho nối WU trên Internet. Gỡ bỏ ở FirstLogon.
        const string WuKey = "HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate";
        public static readonly string[] WuBlockCmds = {
            "reg.exe add \"" + WuKey + "\" /v WUServer /t REG_SZ /d http://127.0.0.1 /f",
            "reg.exe add \"" + WuKey + "\" /v WUStatusServer /t REG_SZ /d http://127.0.0.1 /f",
            "reg.exe add \"" + WuKey + "\" /v DoNotConnectToWindowsUpdateInternetLocations /t REG_DWORD /d 1 /f",
            "reg.exe add \"" + WuKey + "\" /v DisableWindowsUpdateAccess /t REG_DWORD /d 1 /f",
            "reg.exe add \"" + WuKey + "\\AU\" /v UseWUServer /t REG_DWORD /d 1 /f",
        };
        public const string WuUnblockCmd = "cmd /c reg delete \"" + WuKey + "\" /v WUServer /f & reg delete \"" + WuKey +
            "\" /v WUStatusServer /f & reg delete \"" + WuKey + "\" /v DoNotConnectToWindowsUpdateInternetLocations /f & reg delete \"" + WuKey +
            "\" /v DisableWindowsUpdateAccess /f & reg delete \"" + WuKey + "\\AU\" /v UseWUServer /f";

        public const string WifiFile = @"C:\Windows\Setup\Scripts\W11B\wifi.xml";

        public string WifiFirstLogonCmd()
        {
            if (WifiSsid == "") return null;
            return "cmd /c netsh wlan add profile filename=\"" + WifiFile + "\" user=all & netsh wlan connect name=\"" + WifiSsid + "\"";
        }
    }

    static class Unattend
    {
        const string Comp = "processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\"";
        static string X(string s) { return System.Security.SecurityElement.Escape(s ?? ""); }

        static void Intl(StringBuilder b, UaSettings u, bool pe)
        {
            // windowsPE: ngôn ngữ phải có trong boot.wim -> dùng ngôn ngữ chọn, không thì ngôn ngữ của ISO
            string ui = u.UiLang != "" ? u.UiLang : (!pe && u.ImageLang != "" ? u.ImageLang : u.IsoLang);
            b.AppendLine("    <component name=\"Microsoft-Windows-International-Core" + (pe ? "-WinPE" : "") + "\" " + Comp + ">");
            b.AppendLine("      <InputLocale>" + X(u.Keyboard) + "</InputLocale>");
            if (pe && ui != "") b.AppendLine("      <SetupUILanguage><UILanguage>" + X(ui) + "</UILanguage></SetupUILanguage>");
            b.AppendLine("      <SystemLocale>" + X(u.Region) + "</SystemLocale>");
            if (ui != "") b.AppendLine("      <UILanguage>" + X(ui) + "</UILanguage>");
            b.AppendLine("      <UserLocale>" + X(u.Region) + "</UserLocale>");
            b.AppendLine("    </component>");
        }

        static void Cmd(StringBuilder b, int order, string path)
        {
            b.AppendLine("        <RunSynchronousCommand wcm:action=\"add\"><Order>" + order + "</Order><Path>" + X(path) + "</Path></RunSynchronousCommand>");
        }

        static void FirstLogon(StringBuilder b, List<string[]> cmds)
        {
            if (cmds == null || cmds.Count == 0) return;
            b.AppendLine("      <FirstLogonCommands>");
            for (int i = 0; i < cmds.Count; i++)
                b.AppendLine("        <SynchronousCommand wcm:action=\"add\"><Order>" + (i + 1) + "</Order><CommandLine>" + X(cmds[i][0]) +
                    "</CommandLine><Description>" + X(cmds[i][1]) + "</Description></SynchronousCommand>");
            b.AppendLine("      </FirstLogonCommands>");
        }

        public static string Build(UaSettings u, List<string[]> cmds, List<string> spExtra = null)
        {
            var b = new StringBuilder();
            b.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            b.AppendLine("<!-- Created by Win11 Builder v" + Program.Version + " - by Duy Anh. No disk partitioning: choose the install disk manually. -->");
            b.AppendLine("<unattend xmlns=\"urn:schemas-microsoft-com:unattend\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\">");

            if (u == null)
            {
                b.AppendLine("  <settings pass=\"oobeSystem\">");
                b.AppendLine("    <component name=\"Microsoft-Windows-Shell-Setup\" " + Comp + ">");
                FirstLogon(b, cmds);
                b.AppendLine("    </component>");
                b.AppendLine("  </settings>");
                b.AppendLine("</unattend>");
                return b.ToString();
            }

            // ----- windowsPE -----
            b.AppendLine("  <settings pass=\"windowsPE\">");
            Intl(b, u, true);
            b.AppendLine("    <component name=\"Microsoft-Windows-Setup\" " + Comp + ">");
            if (u.Edition != "")
            {
                b.AppendLine("      <ImageInstall>");
                b.AppendLine("        <OSImage>");
                b.AppendLine("          <InstallFrom><MetaData wcm:action=\"add\"><Key>/IMAGE/NAME</Key><Value>" + X(u.Edition) + "</Value></MetaData></InstallFrom>");
                b.AppendLine("          <WillShowUI>OnError</WillShowUI>");
                b.AppendLine("        </OSImage>");
                b.AppendLine("      </ImageInstall>");
            }
            if (u.BypassTpm)
            {
                b.AppendLine("      <RunSynchronous>");
                Cmd(b, 1, "reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassTPMCheck /t REG_DWORD /d 1 /f");
                Cmd(b, 2, "reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassSecureBootCheck /t REG_DWORD /d 1 /f");
                Cmd(b, 3, "reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassRAMCheck /t REG_DWORD /d 1 /f");
                Cmd(b, 4, "reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassCPUCheck /t REG_DWORD /d 1 /f");
                Cmd(b, 5, "reg.exe add \"HKLM\\SYSTEM\\Setup\\LabConfig\" /v BypassStorageCheck /t REG_DWORD /d 1 /f");
                b.AppendLine("      </RunSynchronous>");
            }
            b.AppendLine("      <UserData>");
            b.AppendLine("        <AcceptEula>true</AcceptEula>");
            string key = u.EditionKey();
            if (key != null) b.AppendLine("        <ProductKey><Key>" + key + "</Key><WillShowUI>OnError</WillShowUI></ProductKey>");
            b.AppendLine("      </UserData>");
            b.AppendLine("    </component>");
            b.AppendLine("  </settings>");

            // ----- specialize -----
            b.AppendLine("  <settings pass=\"specialize\">");
            var sp = new List<string>();
            if (u.BypassMsa) sp.Add("reg.exe add \"HKLM\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\OOBE\" /v BypassNRO /t REG_DWORD /d 1 /f");
            // Wi-Fi KHÔNG nạp ở specialize (nếu nạp, máy có mạng trong OOBE -> OOBE tự kiểm tra/tải cập nhật).
            // Wi-Fi chỉ nạp + kết nối ở FirstLogon, sau khi đã vào Desktop.
            if (u.NoOobeUpdate) sp.AddRange(UaSettings.WuBlockCmds);
            if (spExtra != null) sp.AddRange(spExtra);
            if (sp.Count > 0)
            {
                b.AppendLine("    <component name=\"Microsoft-Windows-Deployment\" " + Comp + ">");
                b.AppendLine("      <RunSynchronous>");
                for (int i = 0; i < sp.Count; i++) Cmd(b, i + 1, sp[i]);
                b.AppendLine("      </RunSynchronous>");
                b.AppendLine("    </component>");
            }
            b.AppendLine("    <component name=\"Microsoft-Windows-Shell-Setup\" " + Comp + ">");
            b.AppendLine("      <ComputerName>" + (u.PcName == "" ? "*" : X(u.PcName)) + "</ComputerName>");
            b.AppendLine("      <TimeZone>" + X(u.TimeZone) + "</TimeZone>");
            b.AppendLine("    </component>");
            b.AppendLine("  </settings>");

            // ----- oobeSystem -----
            if (u.NoOobeUpdate)
            {
                cmds = cmds == null ? new List<string[]>() : new List<string[]>(cmds);
                cmds.Insert(0, new[] { UaSettings.WuUnblockCmd, "W11B Mo lai Windows Update" });
            }
            b.AppendLine("  <settings pass=\"oobeSystem\">");
            Intl(b, u, false);
            b.AppendLine("    <component name=\"Microsoft-Windows-Shell-Setup\" " + Comp + ">");
            if (u.User != "")
                b.AppendLine("      <AutoLogon><Username>" + X(u.User) + "</Username><Enabled>true</Enabled><LogonCount>1</LogonCount>" +
                    "<Password><Value>" + X(u.Pass) + "</Value><PlainText>true</PlainText></Password></AutoLogon>");
            FirstLogon(b, cmds);
            b.AppendLine("      <OOBE>");
            b.AppendLine("        <HideEULAPage>true</HideEULAPage>");
            if (u.User != "") b.AppendLine("        <HideLocalAccountScreen>true</HideLocalAccountScreen>");
            b.AppendLine("        <HideOEMRegistrationScreen>true</HideOEMRegistrationScreen>");
            if (u.BypassMsa) b.AppendLine("        <HideOnlineAccountScreens>true</HideOnlineAccountScreens>");
            if (u.HideOobe || u.WifiSsid != "" || u.User != "")
            {
                b.AppendLine("        <HideWirelessSetupInOOBE>true</HideWirelessSetupInOOBE>");
                b.AppendLine("        <ProtectYourPC>3</ProtectYourPC>");
            }
            b.AppendLine("      </OOBE>");
            b.AppendLine("      <TimeZone>" + X(u.TimeZone) + "</TimeZone>");
            if (u.User != "")
            {
                b.AppendLine("      <UserAccounts><LocalAccounts><LocalAccount wcm:action=\"add\">");
                b.AppendLine("        <Name>" + X(u.User) + "</Name><DisplayName>" + X(u.User) + "</DisplayName><Group>Administrators</Group>");
                b.AppendLine("        <Password><Value>" + X(u.Pass) + "</Value><PlainText>true</PlainText></Password>");
                b.AppendLine("      </LocalAccount></LocalAccounts></UserAccounts>");
            }
            b.AppendLine("    </component>");
            b.AppendLine("  </settings>");
            b.AppendLine("</unattend>");
            return b.ToString();
        }
    }

    // ============================== TINH CHỈNH (danh mục) ==============================
    class RegOp
    {
        public string Hive, Key, Name, Type, Val; // Hive: SOFT / SYS / DEF (user mặc định) / UDEF (.DEFAULT); Name null = (Default)
    }

    class TweakDef
    {
        public string Key, Text, Info = "", Glyph;
        public bool W11, Default, Special;
        public string Feature, FirstLogon;
        public List<RegOp> Reg = new List<RegOp>();
        public bool NeedsImage { get { return Reg.Count > 0 || Feature != null || Special; } }
        public TweakDef D(string hive, string key, string name, int v) { Reg.Add(new RegOp { Hive = hive, Key = key, Name = name, Type = "dword", Val = v.ToString(CultureInfo.InvariantCulture) }); return this; }
        public TweakDef S(string hive, string key, string name, string v) { Reg.Add(new RegOp { Hive = hive, Key = key, Name = name, Type = "sz", Val = v }); return this; }
        public TweakDef F(string feature) { Feature = feature; return this; }
        public TweakDef FL(string cmd) { FirstLogon = cmd; return this; }
        public TweakDef W() { W11 = true; return this; }
        public TweakDef Def() { Default = true; return this; }
        public TweakDef Sp() { Special = true; return this; }
    }

    class SubDef
    {
        public string Key, Text;
        public List<RegOp> Reg = new List<RegOp>();
        public override string ToString() { return Text; }
        public SubDef S(string key, string name, string v) { Reg.Add(new RegOp { Hive = "SOFT", Key = key, Name = name, Type = "sz", Val = v }); return this; }
    }

    static class TweakCatalog
    {
        const string ADV = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string CDM = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
        const string PS = "powershell -NoProfile -ExecutionPolicy Bypass -Command ";
        public const string HiPerf = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

        static TweakDef T(string key, string glyph, string text, string info)
        {
            return new TweakDef { Key = key, Glyph = glyph, Text = text, Info = info };
        }

        public static readonly List<TweakDef> All = Build();
        public static readonly List<SubDef> CtxSubs = BuildSubs();

        static List<TweakDef> Build()
        {
            var noads = T("noads", "", "Tắt quảng cáo và app gợi ý", "Menu Start, Cài đặt, tự cài app quảng cáo, gợi ý trong Start.").Def()
                .D("SOFT", @"Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1)
                .D("SOFT", @"Policies\Microsoft\Windows\CloudContent", "DisableConsumerAccountStateContent", 1)
                .D("SOFT", @"Policies\Microsoft\Windows\CloudContent", "DisableCloudOptimizedContent", 1)
                .D("DEF", ADV, "Start_IrisRecommendations", 0);
            foreach (var v in new[] { "OemPreInstalledAppsEnabled", "PreInstalledAppsEnabled", "PreInstalledAppsEverEnabled", "SilentInstalledAppsEnabled",
                "SystemPaneSuggestionsEnabled", "SoftLandingEnabled", "SubscribedContent-310093Enabled", "SubscribedContent-338388Enabled",
                "SubscribedContent-338389Enabled", "SubscribedContent-338393Enabled", "SubscribedContent-353694Enabled", "SubscribedContent-353696Enabled" })
                noads.D("DEF", CDM, v, 0);

            return new List<TweakDef>
            {
                T("netfx35", "", "Bật .NET Framework 3.5 (SXS ISO)", "Bật offline, lấy từ sources\\sxs của ISO. Phần mềm kế toán, phần mềm cũ hay cần.").Sp(),
                T("netfx48", "", "Bật .NET Framework 4.8 mở rộng (ASP.NET 4.8)", "Bật thêm thành phần mở rộng của .NET 4.8 có sẵn trong ISO.").F("NetFx4Extended-ASPNET45"),
                T("tzauto", "", "Đồng bộ giờ (TimeZone Auto)", "Tự đặt múi giờ và đồng bộ giờ Internet khi máy có mạng.")
                    .D("SYS", @"ControlSet001\Services\tzautoupdate", "Start", 3).D("SYS", @"ControlSet001\Services\W32Time", "Start", 2),
                T("nowu", "", "Tắt Windows Update tự động", "Không tự tải/cài bản cập nhật. Vẫn cập nhật tay được trong Cài đặt.")
                    .D("SOFT", @"Policies\Microsoft\Windows\WindowsUpdate\AU", "NoAutoUpdate", 1),
                T("hyperv", "", "Bật Hyper-V", "Máy ảo Hyper-V. Bản Home không có tính năng này.").F("Microsoft-Hyper-V-All"),
                T("nocortana", "", "Tắt Cortana", "").D("SOFT", @"Policies\Microsoft\Windows\Windows Search", "AllowCortana", 0),
                T("nobing", "", "Tắt Bing Search", "Ô tìm kiếm Start chỉ tìm trong máy, không gợi ý web Bing.")
                    .D("DEF", @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1)
                    .D("DEF", @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0),
                T("clocksec", "", "Hiện giây đồng hồ Taskbar", "").D("DEF", ADV, "ShowSecondsInSystemClock", 1),
                T("gpedit", "", "Add Group Policy (gpedit.msc)", "Thêm gpedit.msc cho bản Home (bản Pro trở lên đã có sẵn).").Sp(),
                T("nohvci", "", "Tắt Core Isolation (HVCI)", "Tắt Memory Integrity: tăng hiệu năng game, chạy được driver cũ. Đổi lại giảm bảo mật.")
                    .D("SYS", @"ControlSet001\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", 0),
                T("tbtrans", "", "Taskbar trong suốt", "Bật hiệu ứng trong suốt và làm Taskbar trong hơn.").W()
                    .D("DEF", ADV, "TaskbarAcrylicOpacity", 0)
                    .D("DEF", @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 1),
                T("sharelan", "", "Share Data LAN", "Mở tường lửa Chia sẻ file và Khám phá mạng; cho vào thư mục chia sẻ không cần mật khẩu (máy cũ, NAS).")
                    .D("SYS", @"ControlSet001\Services\LanmanWorkstation\Parameters", "AllowInsecureGuestAuth", 1)
                    .D("SYS", @"ControlSet001\Services\LanmanWorkstation\Parameters", "RequireSecuritySignature", 0)
                    .D("SOFT", @"Policies\Microsoft\Windows\LanmanWorkstation", "AllowInsecureGuestAuth", 1)
                    .FL(PS + "\"Enable-NetFirewallRule -Group '@FirewallAPI.dll,-28502','@FirewallAPI.dll,-32752'\""),
                T("shareprint", "", "Auto Share Printer", "Mở tường lửa chia sẻ máy in, sửa lỗi kết nối máy in chia sẻ 0x0000011b / 0x00000709.")
                    .D("SYS", @"ControlSet001\Control\Print", "RpcAuthnLevelPrivacyEnabled", 0)
                    .D("SOFT", @"Policies\Microsoft\Windows NT\Printers\RPC", "RpcUseNamedPipeProtocol", 1)
                    .D("SOFT", @"Policies\Microsoft\Windows NT\Printers\RPC", "RpcProtocols", 7)
                    .FL(PS + "\"Enable-NetFirewallRule -Group '@FirewallAPI.dll,-28502'\""),
                T("oldmenu", "", "Chuột phải Win 10 (Win 11)", "Menu chuột phải kiểu cũ, đủ lệnh, không phải bấm 'Show more options'.").W()
                    .S("DEF", @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32", null, ""),
                T("showhidden", "", "Hiển thị file ẩn", "").D("DEF", ADV, "Hidden", 1),
                T("desktopicons", "", "This PC & Control Panel Desktop", "")
                    .D("DEF", @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel", "{20D04FE0-3AEA-1069-A2D8-08002B30309D}", 0)
                    .D("DEF", @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel", "{5399E694-6CE5-4D6C-8FCE-1D8870FDCBA0}", 0),
                T("nowidgets", "", "Tắt Widgets Taskbar", "").W()
                    .D("DEF", ADV, "TaskbarDa", 0).D("SOFT", @"Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0),
                T("ctxtools", "", "Tiện ích chuột phải", "Thêm lệnh vào menu chuột phải. Bấm \"Chọn\" để chọn lệnh.").Sp(),
                T("nouac", "", "Tắt UAC (Giảm YES/NO)", "Mức Never notify: không hỏi Yes/No nữa, vẫn giữ UAC để app Store chạy được.")
                    .D("SOFT", @"Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", 0)
                    .D("SOFT", @"Microsoft\Windows\CurrentVersion\Policies\System", "PromptOnSecureDesktop", 0),
                T("notelemetry", "", "Tắt Telemetry & Apps nền", "Giảm gửi dữ liệu chẩn đoán, chặn app Store chạy nền.")
                    .D("SOFT", @"Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0)
                    .D("SOFT", @"Policies\Microsoft\Windows\AppPrivacy", "LetAppsRunInBackground", 2)
                    .D("DEF", @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1),
                T("showext", "", "Hiện đuôi tệp mở rộng", "").D("DEF", ADV, "HideFileExt", 0),
                T("nofaststart", "", "Tắt Fast Startup (Hiberboot)", "Tránh lỗi driver và lỗi ổ NTFS khi cắm ổ sang máy khác.")
                    .D("SYS", @"ControlSet001\Control\Session Manager\Power", "HiberbootEnabled", 0),
                T("longpath", "", "Hỗ trợ đường dẫn dài (>260 ký tự)", "").D("SYS", @"ControlSet001\Control\FileSystem", "LongPathsEnabled", 1),
                T("numlock", "", "Tự bật Num Lock khi khởi động", "")
                    .S("DEF", @"Control Panel\Keyboard", "InitialKeyboardIndicators", "2")
                    .S("UDEF", @"Control Panel\Keyboard", "InitialKeyboardIndicators", "2147483650"),
                T("noedgefirst", "", "Bỏ màn hình chào Microsoft Edge", "").D("SOFT", @"Policies\Microsoft\Edge", "HideFirstRunExperience", 1),
                T("visualfx", "", "Hiệu ứng giao diện mượt nhất", "Chọn 'Hiển thị đẹp nhất' trong Performance Options.")
                    .D("DEF", @"Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", 1),
                T("nobitlocker", "", "Tắt BitLocker tự mã hóa ổ đĩa", "Win 11 24H2 tự bật mã hóa ổ — dễ mất dữ liệu nếu khách không có khóa khôi phục.").Def()
                    .D("SYS", @"ControlSet001\Control\BitLocker", "PreventDeviceEncryption", 1),
                noads,
                T("hiperf", "", "Chế độ nguồn High Performance", "Áp dụng ở lần đăng nhập đầu.")
                    .FL("cmd /c powercfg /setactive " + HiPerf + " || (powercfg -duplicatescheme " + HiPerf + " " + HiPerf + " & powercfg /setactive " + HiPerf + ")")
            };
        }

        static List<SubDef> BuildSubs()
        {
            string toFile = "cmd.exe /c takeown /f \"%1\" && icacls \"%1\" /grant *S-1-5-32-544:F";
            string toDir = "cmd.exe /c takeown /f \"%1\" /r /d y && icacls \"%1\" /grant *S-1-5-32-544:F /t /c /q";
            string cmdHere = "powershell.exe -WindowStyle Hidden -NoProfile -Command \"Start-Process cmd.exe -ArgumentList '/s','/k','pushd \\\"%V\\\"' -Verb RunAs\"";
            string psHere = "powershell.exe -WindowStyle Hidden -NoProfile -Command \"Start-Process powershell.exe -ArgumentList '-NoExit','-Command','Set-Location -LiteralPath \\\"%V\\\"' -Verb RunAs\"";
            var subs = new List<SubDef>();

            var take = new SubDef { Key = "takeown", Text = "Take Ownership (lấy quyền file / thư mục)" };
            foreach (var root in new[] { @"Classes\*\shell\runas", @"Classes\Directory\shell\runas" })
            {
                string c = root.Contains("Directory") ? toDir : toFile;
                take.S(root, null, "Take Ownership").S(root, "HasLUAShield", "").S(root, "NoWorkingDirectory", "")
                    .S(root + @"\command", null, c).S(root + @"\command", "IsolatedCommand", c);
            }
            subs.Add(take);

            var cmd = new SubDef { Key = "cmdhere", Text = "Mở CMD tại đây (Admin)" };
            foreach (var root in new[] { @"Classes\Directory\Background\shell\W11B_CmdAdmin", @"Classes\Directory\shell\W11B_CmdAdmin" })
                cmd.S(root, null, "Mở CMD tại đây (Admin)").S(root, "HasLUAShield", "").S(root, "Icon", "cmd.exe").S(root + @"\command", null, cmdHere);
            subs.Add(cmd);

            var ps = new SubDef { Key = "pshere", Text = "Mở PowerShell tại đây (Admin)" };
            foreach (var root in new[] { @"Classes\Directory\Background\shell\W11B_PsAdmin", @"Classes\Directory\shell\W11B_PsAdmin" })
                ps.S(root, null, "Mở PowerShell tại đây (Admin)").S(root, "HasLUAShield", "").S(root, "Icon", "powershell.exe").S(root + @"\command", null, psHere);
            subs.Add(ps);

            subs.Add(new SubDef { Key = "copyto", Text = "Copy To Folder..." }
                .S(@"Classes\AllFilesystemObjects\shellex\ContextMenuHandlers\{C2FBB630-2971-11D1-A18C-00C04FB68F35}", null, ""));
            subs.Add(new SubDef { Key = "moveto", Text = "Move To Folder..." }
                .S(@"Classes\AllFilesystemObjects\shellex\ContextMenuHandlers\{C2FBB631-2971-11D1-A18C-00C04FB68F35}", null, ""));

            string rx = @"Classes\DesktopBackground\Shell\W11B_RestartExplorer";
            subs.Add(new SubDef { Key = "restartexp", Text = "Khởi động lại Explorer (chuột phải Desktop)" }
                .S(rx, null, "Khởi động lại Explorer").S(rx, "Icon", "explorer.exe").S(rx, "Position", "Bottom")
                .S(rx + @"\command", null, "cmd.exe /c taskkill /f /im explorer.exe & start explorer.exe"));
            return subs;
        }

        public static HashSet<string> Defaults() { return new HashSet<string>(All.Where(t => t.Default).Select(t => t.Key)); }
        public static TweakDef Get(string key) { return All.FirstOrDefault(t => t.Key == key); }
    }

    // ============================== GỠ BLOATWARE (danh mục) ==============================
    class AppDef
    {
        public string Key, Name, Cat, Safety; // Safety: safe / keep / opt
        public string[] Prefixes;
        public string Pkg { get { return Prefixes[0]; } }
    }

    static class AppCatalog
    {
        public static readonly string[] Cats = { "office", "media", "game", "suggest", "util", "system" };
        public static readonly string[] CatNames = { "Văn phòng", "Ảnh/Video", "Xbox/Game", "Gợi ý", "Tiện ích", "Hệ thống" };
        public static readonly string[] CatGlyph = { "", "", "", "", "", "" };

        static AppDef A(string key, string name, string cat, string safety, params string[] p)
        {
            return new AppDef { Key = key, Name = name, Cat = cat, Safety = safety, Prefixes = p };
        }

        public static readonly AppDef[] All =
        {
            A("officehub", "Microsoft 365 (Office Hub)", "office", "safe", "Microsoft.MicrosoftOfficeHub"),
            A("outlook", "Outlook for Windows", "office", "opt", "Microsoft.OutlookForWindows"),
            A("todo", "Microsoft To Do", "office", "opt", "Microsoft.Todos"),
            A("teams", "Microsoft Teams", "office", "opt", "MSTeams", "MicrosoftTeams"),
            A("stickynotes", "Sticky Notes", "office", "keep", "Microsoft.MicrosoftStickyNotes"),
            A("clipchamp", "Clipchamp", "media", "safe", "Clipchamp.Clipchamp"),
            A("photos", "Microsoft Photos", "media", "keep", "Microsoft.Windows.Photos"),
            A("mediaplayer", "Media Player", "media", "keep", "Microsoft.ZuneMusic"),
            A("moviestv", "Phim & TV (Movies & TV)", "media", "safe", "Microsoft.ZuneVideo"),
            A("camera", "Camera", "media", "keep", "Microsoft.WindowsCamera"),
            A("xbox", "Xbox App", "game", "safe", "Microsoft.GamingApp", "Microsoft.XboxApp"),
            A("gamebar", "Xbox Game Bar", "game", "opt", "Microsoft.XboxGamingOverlay", "Microsoft.XboxGameOverlay"),
            A("xboxid", "Xbox Identity & TCUI", "game", "opt", "Microsoft.XboxIdentityProvider", "Microsoft.Xbox.TCUI", "Microsoft.XboxSpeechToTextOverlay"),
            A("solitaire", "Solitaire & Casual Games", "game", "safe", "Microsoft.MicrosoftSolitaireCollection"),
            A("bingsearch", "Microsoft Bing", "suggest", "safe", "Microsoft.BingSearch"),
            A("news", "Microsoft News", "suggest", "safe", "Microsoft.BingNews"),
            A("weather", "MSN Weather", "suggest", "safe", "Microsoft.BingWeather"),
            A("gethelp", "Get Help", "suggest", "safe", "Microsoft.GetHelp"),
            A("tips", "Tips (Mẹo)", "suggest", "safe", "Microsoft.Getstarted"),
            A("feedback", "Feedback Hub", "suggest", "safe", "Microsoft.WindowsFeedbackHub"),
            A("copilot", "Copilot", "suggest", "opt", "Microsoft.Copilot"),
            A("powerautomate", "Power Automate", "util", "safe", "Microsoft.PowerAutomateDesktop"),
            A("quickassist", "Quick Assist", "util", "opt", "MicrosoftCorporationII.QuickAssist"),
            A("phonelink", "Phone Link", "util", "opt", "Microsoft.YourPhone"),
            A("family", "Microsoft Family", "util", "safe", "MicrosoftCorporationII.MicrosoftFamily"),
            A("devhome", "Dev Home", "util", "safe", "Microsoft.Windows.DevHome"),
            A("maps", "Bản đồ (Maps)", "util", "safe", "Microsoft.WindowsMaps"),
            A("people", "People", "util", "safe", "Microsoft.People"),
            A("soundrec", "Sound Recorder", "util", "keep", "Microsoft.WindowsSoundRecorder"),
            A("alarms", "Đồng hồ (Alarms & Clock)", "util", "keep", "Microsoft.WindowsAlarms"),
            A("snipping", "Snipping Tool", "util", "keep", "Microsoft.ScreenSketch"),
            A("paint", "Paint", "util", "keep", "Microsoft.Paint"),
            A("mpeg2", "MPEG-2 Video Extension", "system", "opt", "Microsoft.MPEG2VideoExtension"),
            A("rawimage", "Raw Image Extension", "system", "keep", "Microsoft.RawImageExtension"),
            A("heif", "HEIF Image Extensions", "system", "keep", "Microsoft.HEIFImageExtension"),
            A("vp9", "VP9 Video Extensions", "system", "keep", "Microsoft.VP9VideoExtensions"),
            A("webp", "WebP Image Extension", "system", "keep", "Microsoft.WebpImageExtension")
        };

        public static HashSet<string> Defaults() { return new HashSet<string>(All.Where(a => a.Safety == "safe" && a.Key != "weather").Select(a => a.Key)); }
        public static HashSet<string> Parse(string csv)
        {
            var known = new HashSet<string>(All.Select(a => a.Key));
            return new HashSet<string>((csv ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(known.Contains));
        }
    }

    // ============================== CONTROL VẼ TAY ==============================
    static class Gfx
    {
        public static System.Drawing.Drawing2D.GraphicsPath Round(Rectangle r, int rad)
        {
            var p = new System.Drawing.Drawing2D.GraphicsPath();
            int d = Math.Max(2, Math.Min(rad * 2, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static Font IconFont(float size)
        {
            foreach (var n in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
                try
                {
                    var f = new Font(n, size);
                    if (f.Name == n) return f;
                    f.Dispose();
                }
                catch { }
            return new Font("Segoe UI Symbol", size);
        }
    }

    class Toggle : Control
    {
        bool on;
        public event EventHandler CheckedChanged;
        public Color OnColor = Color.FromArgb(22, 163, 74);

        public Toggle()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            Size = new Size(Ui.S(42), Ui.S(22));
            Cursor = Cursors.Hand;
            Margin = new Padding(Ui.S(4), 0, 0, 0);
        }

        public bool Checked
        {
            get { return on; }
            set
            {
                if (on == value) return;
                on = value;
                Invalidate();
                var h = CheckedChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
        }

        public void SetSilently(bool v) { on = v; Invalidate(); }

        protected override void OnClick(EventArgs e) { if (Enabled) Checked = !Checked; base.OnClick(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            Color track = on ? OnColor : Color.FromArgb(209, 213, 219);
            if (!Enabled) track = Color.FromArgb(229, 231, 235);
            using (var p = Gfx.Round(r, r.Height / 2))
            using (var b = new SolidBrush(track)) g.FillPath(b, p);
            int pad = Math.Max(2, Ui.S(3));
            int d = r.Height - pad * 2;
            int x = on ? r.Right - d - pad : r.X + pad;
            using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, x, r.Y + pad, d, d);
        }
    }

    class RowPanel : Panel
    {
        public RowPanel()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
            Margin = new Padding(0, 0, 0, Ui.S(4));
            Padding = new Padding(1);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(Color.FromArgb(226, 232, 240))) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    class CardPanel : TableLayoutPanel
    {
        public CardPanel()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.White;
            ColumnCount = 1;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Dock = DockStyle.Fill;
            Padding = new Padding(Ui.S(12));
            Margin = new Padding(Ui.S(6));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(Color.FromArgb(219, 226, 236))) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    // ============================== HỘP THOẠI: TIỆN ÍCH CHUỘT PHẢI ==============================
    class CtxForm : Form
    {
        CheckedListBox clb;
        public HashSet<string> Selected;

        public CtxForm(HashSet<string> current)
        {
            Selected = new HashSet<string>(current);
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Segoe UI", 9F);
            Text = "Tiện ích chuột phải";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.White;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(Ui.S(14)) };
            t.Controls.Add(new Label { Text = "Chọn lệnh sẽ thêm vào menu chuột phải:", AutoSize = true, Margin = new Padding(Ui.S(3), 0, 0, Ui.S(6)) }, 0, 0);
            clb = new CheckedListBox { CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, Size = new Size(Ui.S(400), Ui.S(170)) };
            foreach (var s in TweakCatalog.CtxSubs) clb.Items.Add(s, current.Contains(s.Key));
            t.Controls.Add(clb, 0, 1);
            var bar = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Anchor = AnchorStyles.Right, Margin = new Padding(0, Ui.S(8), 0, 0) };
            var bCancel = new Button { Text = "Hủy", AutoSize = true, MinimumSize = new Size(Ui.S(90), Ui.S(30)), DialogResult = DialogResult.Cancel, FlatStyle = FlatStyle.System };
            var bOk = new Button { Text = "OK", AutoSize = true, MinimumSize = new Size(Ui.S(90), Ui.S(30)), FlatStyle = FlatStyle.System };
            bOk.Click += (s, e) =>
            {
                Selected = new HashSet<string>(clb.CheckedItems.Cast<SubDef>().Select(x => x.Key));
                DialogResult = DialogResult.OK;
                Close();
            };
            bar.Controls.Add(bCancel);
            bar.Controls.Add(bOk);
            t.Controls.Add(bar, 0, 2);
            Controls.Add(t);
            AcceptButton = bOk;
            CancelButton = bCancel;
        }
    }

    // ============================== HỘP THOẠI: NGÔN NGỮ WINDOWS ==============================
    class LangForm : Form
    {
        TextBox tbDir;
        Label lblFound;
        CheckBox cbDefault;
        public string Dir;
        public bool SetDefault;

        public LangForm(string dir, bool setDefault, string isoBuild)
        {
            Dir = dir;
            SetDefault = setDefault;
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Segoe UI", 9F);
            Text = "Ngôn ngữ Windows — Tiếng Việt";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.White;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Padding = new Padding(Ui.S(14)) };
            for (int i = 0; i < 3; i++) t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            int row = 0;
            Action<Control> span = c => { t.Controls.Add(c, 0, row); t.SetColumnSpan(c, 3); row++; };

            span(new Label
            {
                Text = "Tích hợp gói tiếng Việt (vi-VN) vào bộ cài. Cần gói .cab đúng bản Windows của ISO:\n" +
                       "• Gói ngôn ngữ: Microsoft-Windows-Lip-Language-Pack_x64_vi-vn.cab (hoặc Client-Language-Pack)\n" +
                       "• Gói tính năng: Microsoft-Windows-LanguageFeatures-*-vi-vn-Package~...amd64~~.cab\n" +
                       "Lấy từ ISO \"Languages and Optional Features\" của Microsoft, hoặc tải qua UUP dump (file từ máy chủ Microsoft).",
                AutoSize = true, MaximumSize = new Size(Ui.S(600), 0), UseMnemonic = false, Margin = new Padding(Ui.S(3), 0, Ui.S(3), Ui.S(8))
            });
            span(new Label
            {
                Text = "Bản Windows trong ISO: " + (string.IsNullOrEmpty(isoBuild) ? "(chọn ISO trước để biết)" : isoBuild) +
                       "  —  gói tiếng Việt phải cùng số bản (ví dụ 26100).",
                AutoSize = true, ForeColor = Color.FromArgb(30, 58, 138), Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                UseMnemonic = false, Margin = new Padding(Ui.S(3), 0, Ui.S(3), Ui.S(8))
            });

            t.Controls.Add(new Label { Text = "Thư mục gói:", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(Ui.S(3), Ui.S(3), Ui.S(8), Ui.S(3)) }, 0, row);
            tbDir = new TextBox { Width = Ui.S(380), ReadOnly = true, Text = dir, Anchor = AnchorStyles.Left };
            t.Controls.Add(tbDir, 1, row);
            var pick = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            var bPick = Btn("Chọn thư mục...");
            bPick.Click += (s, e) =>
            {
                using (var d = new FolderBrowserDialog { Description = "Chọn thư mục (hoặc ổ ISO đã mount) chứa các file .cab tiếng Việt" })
                {
                    if (Directory.Exists(tbDir.Text)) d.SelectedPath = tbDir.Text;
                    if (d.ShowDialog(this) == DialogResult.OK) { tbDir.Text = d.SelectedPath; Scan(); }
                }
            };
            var bX = Btn("X");
            bX.MinimumSize = new Size(Ui.S(36), Ui.S(28));
            bX.Click += (s, e) => { tbDir.Text = ""; Scan(); };
            pick.Controls.Add(bPick);
            pick.Controls.Add(bX);
            t.Controls.Add(pick, 2, row);
            row++;
            lblFound = new Label { AutoSize = true, MaximumSize = new Size(Ui.S(600), 0), UseMnemonic = false, Margin = new Padding(Ui.S(3), Ui.S(4), Ui.S(3), Ui.S(6)) };
            span(lblFound);
            cbDefault = new CheckBox { Text = "Đặt tiếng Việt làm ngôn ngữ hiển thị mặc định (vùng và định dạng vi-VN, bàn phím giữ US)", AutoSize = true, Checked = setDefault, UseMnemonic = false };
            span(cbDefault);

            var links = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, Ui.S(8), 0, 0) };
            var bUup = Btn("Tải gói qua UUP dump...");
            bUup.Click += (s, e) =>
            {
                string b = isoBuild ?? "";
                var m = Regex.Match(b, @"10\.0\.(\d+)");
                if (m.Success) try { Clipboard.SetText(m.Groups[1].Value); } catch { }
                MessageBox.Show(this, "Trang UUP dump sẽ mở trong trình duyệt.\n\n1. Tìm bản " + (m.Success ? m.Groups[1].Value + " (đã chép vào clipboard)" : "Windows của ISO") +
                    ", chọn đúng bản x64.\n2. Chọn ngôn ngữ \"Vietnamese\", bấm \"Browse a list of files\".\n" +
                    "3. Tải các file có chữ \"vi-vn\" (LanguagePack, LanguageFeatures-Basic, Handwriting, OCR, Speech, TextToSpeech).\n" +
                    "4. Bỏ chung một thư mục rồi chọn thư mục đó ở đây.\n\nLưu ý: UUP dump đôi khi chỉ có gói ngôn ngữ dạng .esd. Tool vẫn thử thêm; nếu DISM báo lỗi thì dùng gói .cab trong ISO \"Languages and Optional Features\", hoặc dùng luôn ISO Windows tiếng Việt của Microsoft.",
                    "Tải gói tiếng Việt", MessageBoxButtons.OK, MessageBoxIcon.Information);
                try { Process.Start("https://uupdump.net/"); } catch { }
            };
            var bIso = Btn("ISO Windows 11 tiếng Việt (Microsoft)...");
            bIso.Click += (s, e) => { try { Process.Start("https://www.microsoft.com/vi-vn/software-download/windows11"); } catch { } };
            links.Controls.Add(bUup);
            links.Controls.Add(bIso);
            span(links);

            var bar = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Anchor = AnchorStyles.Right, Margin = new Padding(0, Ui.S(10), 0, 0) };
            var bCancel = Btn("Hủy");
            bCancel.DialogResult = DialogResult.Cancel;
            var bOk = Btn("OK");
            bOk.Click += (s, e) => { Dir = tbDir.Text.Trim(); SetDefault = cbDefault.Checked; DialogResult = DialogResult.OK; Close(); };
            bar.Controls.Add(bCancel);
            bar.Controls.Add(bOk);
            span(bar);
            Controls.Add(t);
            AcceptButton = bOk;
            CancelButton = bCancel;
            Shown += (s, e) => Scan();
        }

        static Button Btn(string text)
        {
            return new Button
            {
                Text = text, AutoSize = true, FlatStyle = FlatStyle.System, UseMnemonic = false,
                MinimumSize = new Size(Ui.S(90), Ui.S(28)), Padding = new Padding(Ui.S(6), 0, Ui.S(6), 0), Margin = new Padding(Ui.S(3))
            };
        }

        void Scan()
        {
            string dir = tbDir.Text.Trim();
            if (dir == "") { lblFound.Text = "Chưa chọn — bộ cài giữ nguyên ngôn ngữ của ISO."; lblFound.ForeColor = Color.DimGray; return; }
            string lp;
            List<string> fods;
            MainForm.FindLangPackages(dir, out lp, out fods);
            if (lp == null)
            {
                lblFound.Text = "Không thấy gói ngôn ngữ tiếng Việt (LanguagePack ... vi-vn .cab/.esd) trong thư mục này.";
                lblFound.ForeColor = Color.FromArgb(185, 28, 28);
            }
            else
            {
                lblFound.Text = "✔ Gói ngôn ngữ: " + Path.GetFileName(lp) + "\n✔ Gói tính năng: " + fods.Count +
                    (fods.Count > 0 ? " (" + string.Join(", ", fods.Select(f => Regex.Match(Path.GetFileName(f), @"LanguageFeatures-([A-Za-z]+)").Groups[1].Value).Where(x => x != "")) + ")" : "");
                lblFound.ForeColor = Color.FromArgb(21, 128, 61);
            }
        }
    }

    static class Ui
    {
        public static readonly float Scale = GetScale();
        static float GetScale()
        {
            try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return Math.Max(1f, g.DpiX / 96f); }
            catch { return 1f; }
        }
        public static int S(int v) { return (int)Math.Round(v * Scale); }
    }

    class UnattendForm : Form
    {
        UaSettings u;
        ComboBox cbUi, cbRegion, cbKb, cbTz, cbEd, cbWsec;
        TextBox tbPc, tbUser, tbPass, tbWssid, tbWpass;
        CheckBox chTpm, chMsa, chOobe, chNoUpd;
        TableLayoutPanel t;
        int row;

        public UnattendForm(UaSettings settings, List<string> editions)
        {
            u = settings;
            SuspendLayout();
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Segoe UI", 9F);
            Text = "Thiết lập autounattend.xml — cài Windows tự động";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.White;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            var root = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Location = Point.Empty, Padding = new Padding(Ui.S(14)) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            // ---- cột trái: ngôn ngữ, tài khoản ----
            t = NewCol();
            Head("Ngôn ngữ và tài khoản");
            cbUi = Combo("Ngôn ngữ giao diện:", UaSettings.UiLangs, u.UiLang);
            cbRegion = Combo("Vùng và định dạng:", UaSettings.Regions, u.Region);
            cbKb = Combo("Bàn phím:", UaSettings.Keyboards, u.Keyboard);
            cbTz = Combo("Múi giờ:", UaSettings.TimeZones, u.TimeZone);
            tbPc = Text1("Tên máy:", u.PcName, "trống = tên ngẫu nhiên");
            tbUser = Text1("Tài khoản:", u.User, "trống = tự nhập khi cài");
            tbPass = Text1("Mật khẩu:", u.Pass, "trống = không mật khẩu");
            tbPass.UseSystemPasswordChar = true;
            chTpm = Check("Bỏ qua kiểm tra TPM 2.0 / Secure Boot / RAM / CPU", u.BypassTpm, Ui.S(8));
            chMsa = Check("Bỏ qua tài khoản Microsoft (tài khoản local, không bắt mạng)", u.BypassMsa, 0);
            chOobe = Check("Ẩn các màn hình thiết lập (Wi-Fi, quyền riêng tư)", u.HideOobe, 0);
            chNoUpd = Check("Không kiểm tra / tải cập nhật trong lúc cài và OOBE", u.NoOobeUpdate, 0);
            var left = t;

            // ---- cột phải: cài 1 lèo, Wi-Fi ----
            t = NewCol();
            row = 0;
            Head("1. Lúc cài từ USB");
            var eds = new List<Opt>();
            foreach (var e in editions ?? new List<string>()) eds.Add(new Opt(e, e));
            string pick = UaSettings.PickEdition(editions, u.Edition);
            if (pick != "" && !eds.Any(o => o.Value == pick)) eds.Add(new Opt(pick, pick + " (không có trong ISO đang chọn)"));
            if (eds.Count == 0) eds.Add(new Opt("", "(chọn ISO trước để có danh sách)"));
            cbEd = Combo("Phiên bản cài:", eds.ToArray(), pick);
            Span(new Label
            {
                Text = "Tự bỏ qua: chọn ngôn ngữ, bàn phím, nhập key, chọn phiên bản, điều khoản.\n" +
                       "CHỈ DỪNG Ở BƯỚC CHỌN Ổ ĐĨA để bạn tự chọn ổ cài — tránh xóa nhầm dữ liệu.\n" +
                       "Key dùng là key cài đặt chung của Microsoft (không kích hoạt bản quyền); máy có bản quyền số tự kích hoạt khi lên mạng.",
                AutoSize = true, MaximumSize = new Size(Ui.S(470), 0), ForeColor = Color.DimGray, UseMnemonic = false,
                Margin = new Padding(Ui.S(3), 0, Ui.S(3), Ui.S(6))
            });
            Head("2. Lúc OOBE (vào thẳng Windows)");
            Span(new Label
            {
                Text = "Bỏ qua: vùng, bàn phím, mạng, tài khoản, quyền riêng tư. Tạo sẵn tài khoản ở cột trái (mặc định Admin), tự đăng nhập lần đầu.",
                AutoSize = true, MaximumSize = new Size(Ui.S(470), 0), ForeColor = Color.DimGray, UseMnemonic = false,
                Margin = new Padding(Ui.S(3), 0, Ui.S(3), Ui.S(6))
            });
            tbWssid = Text1("Tên Wi-Fi (SSID):", u.WifiSsid, "trống = không cài Wi-Fi");
            tbWpass = Text1("Mật khẩu Wi-Fi:", u.WifiPass, "8–63 ký tự");
            tbWpass.UseSystemPasswordChar = true;
            cbWsec = Combo("Bảo mật:", UaSettings.WifiSecs, u.WifiSec);
            var right = t;

            root.Controls.Add(left, 0, 0);
            root.Controls.Add(right, 1, 0);

            var note = new Label
            {
                Text = "Mật khẩu tài khoản và Wi-Fi được lưu dạng chữ thường trong config.json và trong file XML trên USB.",
                AutoSize = true, ForeColor = Color.DimGray, UseMnemonic = false, Margin = new Padding(Ui.S(3), Ui.S(10), Ui.S(3), Ui.S(4))
            };
            root.Controls.Add(note, 0, 1);
            root.SetColumnSpan(note, 2);

            var bar = new TableLayoutPanel { ColumnCount = 4, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, Ui.S(6), 0, 0) };
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var bSave = Btn("Lưu file XML...");
            bSave.Click += (s, e) => SaveXml();
            var bOk = Btn("OK");
            bOk.Click += (s, e) => { if (Apply()) { DialogResult = DialogResult.OK; Close(); } };
            var bCancel = Btn("Hủy");
            bCancel.DialogResult = DialogResult.Cancel;
            bar.Controls.Add(bSave, 0, 0);
            bar.Controls.Add(bOk, 2, 0);
            bar.Controls.Add(bCancel, 3, 0);
            root.Controls.Add(bar, 0, 2);
            root.SetColumnSpan(bar, 2);

            Controls.Add(root);
            AcceptButton = bOk;
            CancelButton = bCancel;
            ResumeLayout(false);
            PerformLayout();
        }

        TableLayoutPanel NewCol()
        {
            row = 0;
            var c = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Anchor = AnchorStyles.Top | AnchorStyles.Left, Margin = new Padding(0, 0, Ui.S(18), 0) };
            for (int i = 0; i < 3; i++) c.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            return c;
        }

        void Head(string text)
        {
            Span(new Label
            {
                Text = text, AutoSize = true, UseMnemonic = false, ForeColor = Color.FromArgb(30, 58, 138),
                Font = new Font("Segoe UI", 10F, FontStyle.Bold), Margin = new Padding(Ui.S(3), row == 0 ? 0 : Ui.S(8), Ui.S(3), Ui.S(6))
            });
        }

        static Button Btn(string text)
        {
            return new Button
            {
                Text = text, AutoSize = true, FlatStyle = FlatStyle.System, UseMnemonic = false,
                MinimumSize = new Size(Ui.S(96), Ui.S(30)), Padding = new Padding(Ui.S(6), 0, Ui.S(6), 0), Margin = new Padding(Ui.S(3))
            };
        }

        Label Lbl(string text)
        {
            return new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, UseMnemonic = false, Margin = new Padding(Ui.S(3), Ui.S(3), Ui.S(12), Ui.S(3)) };
        }

        void Span(Control c)
        {
            t.Controls.Add(c, 0, row);
            t.SetColumnSpan(c, 3);
            row++;
        }

        ComboBox Combo(string label, Opt[] opts, string val)
        {
            t.Controls.Add(Lbl(label), 0, row);
            var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Ui.S(330), Anchor = AnchorStyles.Left, Margin = new Padding(Ui.S(3), Ui.S(4), Ui.S(3), Ui.S(4)) };
            c.Items.AddRange(opts);
            int idx = Array.FindIndex(opts, o => o.Value == val);
            c.SelectedIndex = idx >= 0 ? idx : 0;
            t.Controls.Add(c, 1, row);
            t.SetColumnSpan(c, 2);
            row++;
            return c;
        }

        TextBox Text1(string label, string val, string hint)
        {
            t.Controls.Add(Lbl(label), 0, row);
            var tb = new TextBox { Width = Ui.S(170), Text = val, Anchor = AnchorStyles.Left, Margin = new Padding(Ui.S(3), Ui.S(4), Ui.S(3), Ui.S(4)) };
            t.Controls.Add(tb, 1, row);
            t.Controls.Add(new Label { Text = hint, AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Color.DimGray, UseMnemonic = false, Margin = new Padding(Ui.S(6), Ui.S(3), Ui.S(3), Ui.S(3)) }, 2, row);
            row++;
            return tb;
        }

        CheckBox Check(string text, bool val, int top)
        {
            var c = new CheckBox { Text = text, AutoSize = true, Checked = val, UseMnemonic = false, Margin = new Padding(Ui.S(3), Ui.S(3) + top, Ui.S(3), Ui.S(3)) };
            Span(c);
            return c;
        }

        UaSettings Read()
        {
            return new UaSettings
            {
                UiLang = ((Opt)cbUi.SelectedItem).Value, Region = ((Opt)cbRegion.SelectedItem).Value,
                Keyboard = ((Opt)cbKb.SelectedItem).Value, TimeZone = ((Opt)cbTz.SelectedItem).Value,
                PcName = tbPc.Text.Trim(), User = tbUser.Text.Trim(), Pass = tbPass.Text,
                BypassTpm = chTpm.Checked, BypassMsa = chMsa.Checked, HideOobe = chOobe.Checked, NoOobeUpdate = chNoUpd.Checked,
                Edition = ((Opt)cbEd.SelectedItem).Value,
                WifiSsid = tbWssid.Text.Trim(), WifiPass = tbWpass.Text, WifiSec = ((Opt)cbWsec.SelectedItem).Value,
                IsoLang = u.IsoLang, ImageLang = u.ImageLang
            };
        }

        bool Apply()
        {
            var n = Read();
            string err = n.Validate();
            if (err != null) { MessageBox.Show(this, err, "autounattend.xml", MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
            u.UiLang = n.UiLang; u.Region = n.Region; u.Keyboard = n.Keyboard; u.TimeZone = n.TimeZone;
            u.PcName = n.PcName; u.User = n.User; u.Pass = n.Pass;
            u.BypassTpm = n.BypassTpm; u.BypassMsa = n.BypassMsa; u.HideOobe = n.HideOobe; u.NoOobeUpdate = n.NoOobeUpdate;
            u.Edition = n.Edition;
            u.WifiSsid = n.WifiSsid; u.WifiPass = n.WifiPass; u.WifiSec = n.WifiSec;
            return true;
        }

        void SaveXml()
        {
            var n = Read();
            string err = n.Validate();
            if (err != null) { MessageBox.Show(this, err, "autounattend.xml", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            using (var d = new SaveFileDialog { Filter = "XML|*.xml", FileName = "autounattend.xml" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                var cmds = new List<string[]>();
                if (n.WifiFirstLogonCmd() != null) cmds.Add(new[] { n.WifiFirstLogonCmd(), "W11B Wi-Fi" });
                File.WriteAllText(d.FileName, Unattend.Build(n, cmds), new UTF8Encoding(false));
            }
        }
    }

    public class MainForm : Form
    {
        static readonly string[] RstNames = { "Core Ultra Series 3", "Gen 12 đến 15", "Gen 10 và 11", "Gen 8 và 9" };
        static readonly string[] RstVers = { "RST 21.x", "RST 20.x", "RST 18.7", "RST 17.11" };
        static readonly string[] RstKeys = { "CoreUltra3", "Gen12-15", "Gen10-11", "Gen8-9" };
        static readonly string[] RstUrls =
        {
            "https://www.intel.com/content/www/us/en/download/920456/",
            "https://www.intel.com/content/www/us/en/download/930427/intel-rapid-storage-technology-intel-rst-installation-for-12th-to-15th-gen-platforms.html",
            "https://www.intel.com/content/www/us/en/download/19512/intel-rapid-storage-technology-driver-installation-software-with-intel-optane-memory-10th-and-11th-gen-platforms.html",
            "https://www.intel.com/content/www/us/en/download/19755/intel-rapid-storage-technology-driver-installation-software-with-intel-optane-memory-8th-and-9th-gen-platforms.html"
        };
        const string WifiUrl = "https://www.intel.com/content/www/us/en/download/18231/intel-proset-wireless-software-and-wi-fi-drivers-for-it-administrators.html";

        static readonly Color Accent = Color.FromArgb(37, 99, 235);
        static readonly Color HeaderBg = Color.FromArgb(30, 58, 138);

        Config cfg = new Config();
        TextBox tbIso, tbOut, tbWifi, tbFolder;
        TextBox[] tbRst = new TextBox[4];
        CheckedListBox clbEd;
        Label lblEd, lblStatus, lblIsoTool;
        CheckBox cbOptimize, cbCleanup;
        Button btnStart, btnCancel, btnPickIso;
        ProgressBar pb;
        RichTextBox rtLog;
        CheckBox cbUa;
        Label lblUa;
        UaSettings ua = new UaSettings();
        TabControl tabs;
        TabPage tabLog;
        TextBox tbOther, tbScript, tbUpdates;
        TextBox tbApp;
        Label lblRstSt, lblWifiSt;
        Dictionary<string, TextBox> drvTb = new Dictionary<string, TextBox>();
        Dictionary<string, Button> drvBtn = new Dictionary<string, Button>();
        HashSet<string> drvBusy = new HashSet<string>();
        ComboBox cbArgs;
        CheckBox chAppNet;
        Label lblArgHint;
        Button btnApp;
        string autoAppRel = "";
        Dictionary<string, CheckBox> rtChecks = new Dictionary<string, CheckBox>();
        Dictionary<string, Label> rtStatus = new Dictionary<string, Label>();
        Dictionary<string, Button> rtBtns = new Dictionary<string, Button>();
        HashSet<string> rtBusy = new HashSet<string>();
        CheckBox chRtPre;
        Button btnExport, btnRufus;
        TextBox tbFonts;
        HashSet<string> appxSel = AppCatalog.Defaults();
        List<Action> fits = new List<Action>();
        const string CatalogUrl = "https://www.catalog.update.microsoft.com/Home.aspx";
        const string HiPerf = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

        List<WimImage> edList = new List<WimImage>();
        bool edIsEsd;
        volatile bool busy, cancel, closeAfter;
        Process curProc;
        int stepNo = -1, stepTotal = 1;
        string stepName = "";
        string logFile = Path.Combine(Config.AppDir, "Win11Builder.log");

        public MainForm()
        {
            SuspendLayout();
            AutoScaleMode = AutoScaleMode.None;
            Font = new Font("Segoe UI", 9F);
            Text = "Win11 Builder v" + Program.Version + " - by Duy Anh";
            Size = new Size(Ui.S(1000), Ui.S(820));
            MinimumSize = new Size(Ui.S(820), Ui.S(600));
            StartPosition = FormStartPosition.CenterScreen;
            WindowState = FormWindowState.Maximized;
            BackColor = Color.FromArgb(243, 246, 251);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Margin = Padding.Empty, Padding = Padding.Empty };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Controls.Add(root);
            int row = 0;
            Action<Control, bool> addRow = (c, fill) =>
            {
                root.RowStyles.Add(fill ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
                root.RowCount = row + 1;
                root.Controls.Add(c, 0, row++);
            };

            // Header
            var header = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                BackColor = HeaderBg, Margin = Padding.Empty, Padding = new Padding(Ui.S(14), Ui.S(6), Ui.S(14), Ui.S(8))
            };
            header.Controls.Add(new Label
            {
                Text = "WIN11 BUILDER", ForeColor = Color.White, AutoSize = true, Margin = Padding.Empty,
                Font = new Font("Segoe UI", 16F, FontStyle.Bold)
            });
            header.Controls.Add(new Label
            {
                Text = "Tích hợp driver, cập nhật, tinh chỉnh và autounattend vào bộ cài Windows 10/11  ·  v" + Program.Version + "  ·  by Duy Anh",
                ForeColor = Color.FromArgb(191, 219, 254), AutoSize = true, Margin = new Padding(Ui.S(3), 0, 0, 0)
            });
            header.Dock = DockStyle.None;
            header.Anchor = AnchorStyles.Left;
            header.Padding = Padding.Empty;
            var hdr = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, BackColor = HeaderBg, Margin = Padding.Empty,
                Padding = new Padding(Ui.S(14), Ui.S(6), Ui.S(14), Ui.S(8))
            };
            hdr.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            hdr.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            btnUpdate = new Button
            {
                Text = "Kiểm tra cập nhật", AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = Color.White,
                BackColor = Color.FromArgb(37, 99, 235), Font = new Font("Segoe UI", 9.5F, FontStyle.Bold), Cursor = Cursors.Hand,
                Padding = new Padding(Ui.S(10), Ui.S(3), Ui.S(10), Ui.S(3)), Anchor = AnchorStyles.Right, UseMnemonic = false
            };
            btnUpdate.FlatAppearance.BorderColor = Color.FromArgb(147, 197, 253);
            btnUpdate.Click += (s, e) => CheckUpdate(false);
            hdr.Controls.Add(header, 0, 0);
            hdr.Controls.Add(btnUpdate, 1, 0);
            addRow(hdr, false);

            // 1. ISO
            var t1 = Table("PA");
            tbIso = TextIn();
            tbIso.ReadOnly = true;
            btnPickIso = Button("Chọn ISO...", (s, e) => PickIso());
            t1.Controls.Add(tbIso, 0, 0);
            t1.Controls.Add(btnPickIso, 1, 0);
            clbEd = new CheckedListBox
            {
                CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle,
                Height = Ui.S(84), Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top, Margin = new Padding(Ui.S(3))
            };
            t1.Controls.Add(clbEd, 0, 1);
            var side = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty };
            var pair = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            pair.Controls.Add(Button("Chọn hết", (s, e) => CheckAll(true)));
            pair.Controls.Add(Button("Bỏ hết", (s, e) => CheckAll(false)));
            side.Controls.Add(pair);
            lblEd = new Label
            {
                AutoSize = true, MaximumSize = new Size(Ui.S(240), 0), ForeColor = Color.DimGray,
                Text = "Chọn ISO để đọc danh sách phiên bản", Margin = new Padding(Ui.S(3), Ui.S(4), Ui.S(3), 0)
            };
            side.Controls.Add(lblEd);
            t1.Controls.Add(side, 1, 1);
            addRow(Group("1. ISO Windows gốc", t1), false);

            // Tabs
            tabs = new TabControl { Dock = DockStyle.Fill, Margin = new Padding(Ui.S(12), Ui.S(10), Ui.S(12), 0), Padding = new Point(Ui.S(14), Ui.S(5)) };
            addRow(tabs, true);

            // --- Tab: Driver ---
            var pDrv = Page("2. Driver");
            var t2 = Table("APAAAAA");
            for (int i = 0; i < 4; i++)
                tbRst[i] = DriverRow(t2, i, RstNames[i] + "  (" + RstVers[i] + ")",
                    "SetupRST.exe / zip|*.exe;*.zip|Tất cả|*.*", RstUrls[i], "rst" + i);
            var fr = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, Ui.S(4), 0, 0) };
            fr.Controls.Add(Button("Tải tất cả RST", (s, e) => { for (int i = 0; i < 4; i++) DrvDownload("rst" + i); }));
            fr.Controls.Add(Button("Mở thư mục driver", (s, e) => { try { Process.Start(RtCatalog.DirOf("drivers")); } catch { } }));
            lblRstSt = DrvStatusLabel();
            fr.Controls.Add(lblRstSt);
            t2.Controls.Add(fr, 0, 4);
            t2.SetColumnSpan(fr, 7);
            pDrv.Controls.Add(Group("Driver Intel RST / VMD  (SetupRST.exe, file .zip hoặc thư mục đã giải nén — bỏ trống mục nào thì bỏ qua)", t2));
            var t3 = Table("APAAAAA");
            tbWifi = DriverRow(t3, 0, "Intel Wi-Fi (Driver64 .zip)", "Wi-Fi driver zip|*.zip|Tất cả|*.*", WifiUrl, "wifi");
            tbOther = DriverRow(t3, 1, "Driver khác", "Driver zip|*.zip|Tất cả|*.*", null);
            btnExport = Button("Lấy từ máy này...", (s, e) => ExportDrivers());
            t3.Controls.Add(btnExport, 5, 1);
            t3.SetColumnSpan(btnExport, 2);
            lblWifiSt = DrvStatusLabel();
            t3.Controls.Add(lblWifiSt, 1, 2);
            t3.SetColumnSpan(lblWifiSt, 6);
            pDrv.Controls.Add(Group("Wi-Fi và driver khác: LAN, chipset, Serial IO, touchpad...  (.zip hoặc thư mục chứa .inf — quét cả thư mục con)", t3));

            // --- Tab: Thêm vào bộ cài ---
            var pAdd = Page("3. Thêm vào bộ cài");
            tabAdd = (TabPage)pAdd.Parent;
            var t4 = Table("APAA");
            t4.Controls.Add(LabelIn("Thư mục vào C:\\"), 0, 0);
            tbFolder = TextIn();
            tbFolder.ReadOnly = true;
            t4.Controls.Add(tbFolder, 1, 0);
            t4.Controls.Add(Button("Chọn thư mục...", (s, e) =>
            {
                using (var d = new FolderBrowserDialog { Description = "Chọn thư mục — toàn bộ nội dung sẽ được chép vào ổ C: sau khi cài Windows" })
                {
                    if (Directory.Exists(tbFolder.Text)) d.SelectedPath = tbFolder.Text;
                    if (d.ShowDialog(this) == DialogResult.OK) tbFolder.Text = d.SelectedPath;
                }
            }), 2, 0);
            t4.Controls.Add(Button("X", (s, e) => tbFolder.Text = "", 36), 3, 0);
            // --- app trong thư mục C:\ mở ở lần đầu ---
            t4.Controls.Add(LabelIn("App mở lần đầu"), 0, 1);
            tbApp = TextIn();
            tbApp.ReadOnly = true;
            t4.Controls.Add(tbApp, 1, 1);
            btnApp = Button("Chọn app...", (s, e) => PickAutoApp());
            t4.Controls.Add(btnApp, 2, 1);
            t4.Controls.Add(Button("X", (s, e) => SetAutoApp("", null), 36), 3, 1);
            t4.Controls.Add(LabelIn("Thông số tự cài"), 0, 2);
            var fa = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = Padding.Empty };
            cbArgs = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = Ui.S(330), Margin = new Padding(Ui.S(3), Ui.S(4), Ui.S(10), Ui.S(4)) };
            cbArgs.Items.AddRange(AutoApp.Presets.Where(x => x != "").Cast<object>().ToArray());
            chAppNet = new CheckBox { Text = "Chờ có mạng rồi mới mở (tối đa 10 phút)", AutoSize = true, Checked = true, Margin = new Padding(Ui.S(3), Ui.S(6), Ui.S(10), Ui.S(3)) };
            lblArgHint = new Label
            {
                AutoSize = false, AutoEllipsis = true, UseMnemonic = false, ForeColor = Color.DimGray, TextAlign = ContentAlignment.TopLeft,
                Height = Font.Height + Ui.S(4), Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(Ui.S(3), 0, Ui.S(3), Ui.S(4))
            };
            fa.Controls.AddRange(new Control[] { cbArgs, chAppNet });
            t4.Controls.Add(fa, 1, 2);
            t4.SetColumnSpan(fa, 3);
            t4.Controls.Add(lblArgHint, 1, 3);
            t4.SetColumnSpan(lblArgHint, 3);
            tbFolder.TextChanged += (s, e) => RefreshAutoApp();
            t4.Controls.Add(LabelIn("Script lần đầu đăng nhập"), 0, 4);
            tbScript = TextIn();
            tbScript.ReadOnly = true;
            t4.Controls.Add(tbScript, 1, 4);
            t4.Controls.Add(Button("Chọn file...", (s, e) =>
            {
                using (var d = new OpenFileDialog { Filter = "Script / chương trình|*.cmd;*.bat;*.ps1;*.exe|Tất cả|*.*", Title = "Script chạy 1 lần ở lần đăng nhập đầu" })
                {
                    if (File.Exists(tbScript.Text)) d.InitialDirectory = Path.GetDirectoryName(tbScript.Text);
                    if (d.ShowDialog(this) == DialogResult.OK) tbScript.Text = d.FileName;
                }
            }), 2, 4);
            t4.Controls.Add(Button("X", (s, e) => tbScript.Text = "", 36), 3, 4);
            cbUa = new CheckBox { Text = "Tạo autounattend.xml", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(Ui.S(3)) };
            t4.Controls.Add(cbUa, 0, 5);
            lblUa = new Label
            {
                AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false,
                Height = Font.Height + Ui.S(8), Anchor = AnchorStyles.Left | AnchorStyles.Right, ForeColor = Color.DimGray
            };
            t4.Controls.Add(lblUa, 1, 5);
            var bUa = Button("Thiết lập...", (s, e) =>
            {
                ua.IsoLang = isoLang;
                using (var f = new UnattendForm(ua, EditionNames()))
                    if (f.ShowDialog(this) == DialogResult.OK) { cbUa.Checked = true; UpdateUaLabel(); SaveCfg(); }
            });
            t4.Controls.Add(bUa, 2, 5);
            t4.SetColumnSpan(bUa, 2);
            cbUa.CheckedChanged += (s, e) => UpdateUaLabel();
            pAdd.Controls.Add(Group("Thư mục, app mở lần đầu, script và autounattend.xml  (chạy 1 lần ở lần đăng nhập đầu, quyền admin)", t4));
            pAdd.Controls.Add(BuildRuntimeGroup());

            var t6 = Table("APAAAA");
            tbUpdates = DriverRow(t6, 0, "Bản cập nhật (.msu/.cab)", "Bản cập nhật|*.msu;*.cab|Tất cả|*.*", CatalogUrl);
            tbFonts = DriverRow(t6, 1, "Font chữ (.zip)", "Font chữ|*.zip;*.ttf;*.otf;*.ttc|Tất cả|*.*", null);
            pAdd.Controls.Add(Group("Cập nhật và font chữ  (Win 11 24H2 có nhiều file .msu: để chung 1 thư mục rồi bấm \"Thư mục...\")", t6));

            // --- Tab: Tinh chỉnh ---
            var pTw = new TabPage("4. Tinh chỉnh và gỡ app") { BackColor = BackColor, UseVisualStyleBackColor = false, Padding = new Padding(Ui.S(4)) };
            pTw.Controls.Add(BuildTweakTab());
            tabs.TabPages.Add(pTw);

            // --- Tab: Nhật ký ---
            tabLog = new TabPage("Nhật ký") { Padding = new Padding(Ui.S(6)), BackColor = Color.White, UseVisualStyleBackColor = false };
            rtLog = new RichTextBox
            {
                Dock = DockStyle.Fill, ReadOnly = true, BackColor = Color.White, BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9F)
            };
            tabLog.Controls.Add(rtLog);
            tabs.TabPages.Add(tabLog);

            // 5. Output
            var t5 = Table("APA");
            t5.Controls.Add(LabelIn("File ISO xuất:"), 0, 0);
            tbOut = TextIn();
            t5.Controls.Add(tbOut, 1, 0);
            t5.Controls.Add(Button("Lưu thành...", (s, e) => PickOut()), 2, 0);
            var opts = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = Padding.Empty };
            cbOptimize = new CheckBox { Text = "Tối ưu dung lượng install.wim (lâu hơn vài phút)", AutoSize = true, Checked = true, Margin = new Padding(Ui.S(3), Ui.S(4), Ui.S(24), Ui.S(2)) };
            cbCleanup = new CheckBox { Text = "Xóa thư mục tạm khi xong", AutoSize = true, Checked = true, Margin = new Padding(Ui.S(3), Ui.S(4), Ui.S(24), Ui.S(2)) };
            lblIsoTool = new Label { AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(Ui.S(3), Ui.S(6), Ui.S(3), Ui.S(2)) };
            opts.Controls.AddRange(new Control[] { cbOptimize, cbCleanup, lblIsoTool });
            t5.Controls.Add(opts, 0, 1);
            t5.SetColumnSpan(opts, 3);
            var tools = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = Padding.Empty };
            btnAdk = Button("Tải và cài Windows ADK", (s, e) => InstallAdk());
            btnRufusDl = Button("Tải Rufus mới nhất", (s, e) => RufusDownloadOnly());
            lblRufus = new Label { AutoSize = true, ForeColor = Color.DimGray, UseMnemonic = false, Margin = new Padding(Ui.S(3), Ui.S(9), Ui.S(24), Ui.S(2)) };
            tools.Controls.AddRange(new Control[] { btnAdk, btnRufusDl, lblRufus });
            t5.Controls.Add(tools, 0, 2);
            t5.SetColumnSpan(tools, 3);
            addRow(Group("5. Xuất bộ cài", t5), false);

            // Actions
            var ta = Table("AAAP");
            ta.Margin = new Padding(Ui.S(12), Ui.S(10), Ui.S(12), Ui.S(12));
            btnStart = new Button
            {
                Text = "BẮT ĐẦU BUILD", Size = new Size(Ui.S(200), Ui.S(42)),
                FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold), Cursor = Cursors.Hand, Margin = new Padding(0, 0, Ui.S(6), 0)
            };
            btnStart.FlatAppearance.BorderSize = 0;
            btnStart.Click += (s, e) => StartBuild();
            btnCancel = new Button
            {
                Text = "Hủy", Size = new Size(Ui.S(100), Ui.S(42)),
                FlatStyle = FlatStyle.Flat, Enabled = false, BackColor = Color.White, Margin = new Padding(0, 0, Ui.S(6), 0)
            };
            btnCancel.Click += (s, e) => DoCancel();
            btnRufus = new Button
            {
                Text = "GHI USB (Rufus)", Size = new Size(Ui.S(160), Ui.S(42)), FlatStyle = FlatStyle.Flat, BackColor = Color.White,
                ForeColor = HeaderBg, Font = new Font("Segoe UI", 9.5F, FontStyle.Bold), Cursor = Cursors.Hand, Margin = new Padding(0, 0, Ui.S(10), 0)
            };
            btnRufus.FlatAppearance.BorderColor = HeaderBg;
            btnRufus.Click += (s, e) => { string o = tbOut.Text.Trim(); OpenRufus(o != "" && File.Exists(o) ? o : null); };
            var prog = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = Padding.Empty };
            prog.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pb = new ProgressBar { Maximum = 1000, Height = Ui.S(18), Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, Ui.S(2), 0, Ui.S(2)) };
            lblStatus = new Label
            {
                Text = "Sẵn sàng.", AutoSize = false, AutoEllipsis = true, Height = Font.Height + Ui.S(6),
                Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = Padding.Empty
            };
            prog.Controls.Add(pb, 0, 0);
            prog.Controls.Add(lblStatus, 0, 1);
            ta.Controls.Add(btnStart, 0, 0);
            ta.Controls.Add(btnCancel, 1, 0);
            ta.Controls.Add(btnRufus, 2, 0);
            ta.Controls.Add(prog, 3, 0);
            addRow(ta, false);

            ResumeLayout(false);
            PerformLayout();

            LoadCfg();
            Shown += (s, e) =>
            {
                foreach (var f in fits) f();
                UpdateIsoToolLabel();
                Log("Win11 Builder v" + Program.Version + " sẵn sàng. Thư mục tạm sẽ tạo cạnh file ISO xuất (ổ NTFS, trống ~3 lần dung lượng ISO).");
                if (File.Exists(tbIso.Text)) LoadEditions(tbIso.Text);
                CheckUpdate(true);   // kiểm tra âm thầm, có bản mới thì nút chuyển màu xanh lá
            };
            FormClosing += OnClosing;
        }

        // ---------- cập nhật tool từ GitHub Releases ----------
        const string RepoApi = "https://api.github.com/repos/laocuumon1982-cpu/Win11-Builder/releases/latest";
        const string RepoPage = "https://github.com/laocuumon1982-cpu/Win11-Builder/releases";
        Button btnUpdate;
        bool updBusy;

        static Version ParseVer(string s)
        {
            var m = Regex.Match(s ?? "", @"\d+(\.\d+){0,3}");
            Version v;
            if (!m.Success || !Version.TryParse(m.Value.Contains(".") ? m.Value : m.Value + ".0", out v)) return new Version(0, 0);
            return v;
        }

        // Trả về (tag, link exe, ghi chú) của bản phát hành mới nhất
        static string[] LatestRelease()
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            using (var wc = new WebClient { Encoding = Encoding.UTF8 })
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "Win11Builder";
                wc.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
                var rel = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(wc.DownloadString(RepoApi));
                object o;
                string tag = rel.TryGetValue("tag_name", out o) ? Convert.ToString(o) : "";
                string body = rel.TryGetValue("body", out o) ? Convert.ToString(o) : "";
                string url = null;
                var assets = rel.TryGetValue("assets", out o) ? o as System.Collections.IEnumerable : null;
                if (assets != null)
                    foreach (var a0 in assets)
                    {
                        var a = a0 as IDictionary<string, object>;
                        if (a == null || !a.ContainsKey("name")) continue;
                        if (string.Equals(Convert.ToString(a["name"]), "Win11Builder.exe", StringComparison.OrdinalIgnoreCase))
                            url = Convert.ToString(a["browser_download_url"]);
                    }
                return new[] { tag, url, body };
            }
        }

        void CheckUpdate(bool silent)
        {
            if (updBusy) return;
            updBusy = true;
            if (!silent) { btnUpdate.Text = "Đang kiểm tra..."; btnUpdate.Enabled = false; }
            new Thread(() =>
            {
                string[] r = null;
                string err = null;
                try { r = LatestRelease(); } catch (Exception ex) { err = ex.Message; }
                UI(() =>
                {
                    updBusy = false;
                    btnUpdate.Enabled = true;
                    bool newer = r != null && r[1] != null && ParseVer(r[0]) > ParseVer(Program.Version);
                    btnUpdate.Text = newer ? "⬆ Có bản mới " + r[0] : "Kiểm tra cập nhật";
                    btnUpdate.BackColor = newer ? Color.FromArgb(22, 163, 74) : Color.FromArgb(37, 99, 235);
                    if (silent) return;
                    if (err != null)
                    {
                        if (MessageBox.Show(this, "Không kiểm tra được bản mới: " + err + "\n\nMở trang tải trên GitHub?", "Cập nhật",
                                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                            try { Process.Start(RepoPage); } catch { }
                        return;
                    }
                    if (!newer) { MessageBox.Show(this, "Bạn đang dùng bản mới nhất (v" + Program.Version + ").", "Cập nhật", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
                    string notes = (r[2] ?? "").Trim();
                    if (notes.Length > 1200) notes = notes.Substring(0, 1200) + "...";
                    if (MessageBox.Show(this, "Có bản mới " + r[0] + " (đang dùng v" + Program.Version + ").\n\n" + notes + "\n\nTải và cập nhật ngay? Tool sẽ tự đóng rồi mở lại.",
                            "Cập nhật Win11 Builder", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        DoUpdate(r[1], r[0]);
                });
            }) { IsBackground = true }.Start();
        }

        void DoUpdate(string url, string tag)
        {
            if (busy) { Warn("Đang build — đợi xong rồi cập nhật."); return; }
            string exe = Application.ExecutablePath;
            string newFile = exe + ".new";
            btnUpdate.Enabled = false;
            new Thread(() =>
            {
                try
                {
                    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                    using (var wc = new WebClient())
                    using (var done = new ManualResetEvent(false))
                    {
                        Exception err = null;
                        wc.Headers[HttpRequestHeader.UserAgent] = "Win11Builder";
                        wc.DownloadProgressChanged += (s, e) => UI(() => btnUpdate.Text = "Đang tải " + e.ProgressPercentage + "%");
                        wc.DownloadFileCompleted += (s, e) => { err = e.Error; done.Set(); };
                        wc.DownloadFileAsync(new Uri(url), newFile);
                        done.WaitOne();
                        if (err != null) throw err;
                    }
                    byte[] h = new byte[2];
                    using (var fs = File.OpenRead(newFile)) fs.Read(h, 0, 2);
                    if (h[0] != 'M' || h[1] != 'Z' || new FileInfo(newFile).Length < 50000) throw new Exception("file tải về không hợp lệ");
                    // script nhỏ: đợi tool đóng → thay file → mở lại
                    string cmd = Path.Combine(Path.GetTempPath(), "W11B_update.cmd");
                    var b = new StringBuilder();
                    b.AppendLine("@echo off");
                    b.AppendLine("chcp 65001 >nul");
                    b.AppendLine("set \"OLD=" + exe + "\"");
                    b.AppendLine("set \"NEW=" + newFile + "\"");
                    b.AppendLine("set /a N=0");
                    b.AppendLine(":wait");
                    b.AppendLine("tasklist /fi \"PID eq " + Process.GetCurrentProcess().Id + "\" 2>nul | find \"" + Process.GetCurrentProcess().Id + "\" >nul || goto :swap");
                    b.AppendLine("set /a N+=1");
                    b.AppendLine("if %N% geq 60 goto :swap");
                    b.AppendLine("timeout /t 1 /nobreak >nul");
                    b.AppendLine("goto :wait");
                    b.AppendLine(":swap");
                    b.AppendLine("move /y \"%NEW%\" \"%OLD%\" >nul || (echo Khong thay duoc file. Hay chep tay \"%NEW%\" & pause & exit /b 1)");
                    b.AppendLine("start \"\" \"%OLD%\"");
                    b.AppendLine("del \"%~f0\" >nul 2>&1");
                    File.WriteAllText(cmd, b.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
                    UI(() =>
                    {
                        SaveCfg();
                        Process.Start(new ProcessStartInfo("cmd.exe", "/c \"\"" + cmd + "\"\"") { WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true, UseShellExecute = false });
                        Close();
                    });
                }
                catch (Exception ex)
                {
                    try { File.Delete(newFile); } catch { }
                    string msg = ex.Message;
                    UI(() =>
                    {
                        btnUpdate.Enabled = true;
                        btnUpdate.Text = "⬆ Có bản mới " + tag;
                        Warn("Cập nhật lỗi: " + msg + "\nCó thể tải tay ở: " + RepoPage);
                    });
                }
            }) { IsBackground = true }.Start();
        }

        TableLayoutPanel Page(string title)
        {
            var pg = new TabPage(title) { AutoScroll = true, BackColor = BackColor, UseVisualStyleBackColor = false, Padding = Padding.Empty };
            var st = new TableLayoutPanel { ColumnCount = 1, Location = Point.Empty, Margin = Padding.Empty, Padding = new Padding(0, 0, 0, Ui.S(10)) };
            st.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            pg.Controls.Add(st);
            Action fit = () =>
            {
                int w = pg.ClientSize.Width;
                if (w <= 0) return;
                int h = st.GetPreferredSize(new Size(w, 0)).Height;
                if (h > pg.ClientSize.Height && !pg.VerticalScroll.Visible)
                {
                    w -= SystemInformation.VerticalScrollBarWidth;
                    h = st.GetPreferredSize(new Size(w, 0)).Height;
                }
                st.Size = new Size(w, h);
            };
            pg.Resize += (s, e) => fit();
            pg.VisibleChanged += (s, e) => fit();
            fits.Add(fit);
            tabs.TabPages.Add(pg);
            return st;
        }

        static CheckBox Chk(string text)
        {
            return new CheckBox { Text = text, AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Left, Margin = new Padding(Ui.S(3), Ui.S(4), Ui.S(3), Ui.S(4)) };
        }

        // ---------- lấy driver máy này ----------
        void ExportDrivers()
        {
            if (busy) return;
            string def = Path.Combine(Config.AppDir, "Drivers_" + Environment.MachineName);
            try { Directory.CreateDirectory(def); } catch { def = Config.AppDir; }
            string dest;
            using (var d = new FolderBrowserDialog { Description = "Chọn thư mục lưu driver của máy này (" + Environment.MachineName + ")", SelectedPath = def })
            {
                if (d.ShowDialog(this) != DialogResult.OK) { TryRemoveEmpty(def); return; }
                dest = d.SelectedPath;
            }
            if (!string.Equals(dest, def, StringComparison.OrdinalIgnoreCase)) TryRemoveEmpty(def);
            busy = true;
            cancel = false;
            SetUiBusy(true, false);
            tabs.SelectedTab = tabLog;
            new Thread(() =>
            {
                try
                {
                    Log("■ Lấy driver từ máy này → " + dest, Accent, true);
                    int c = Run(Dism, "/English /Online /Export-Driver /Destination:" + Q(dest), null);
                    int n = CountInf(dest);
                    if (n == 0) Log("Không xuất được driver nào (mã " + c + ").", Color.Red);
                    else
                    {
                        Log("Đã xuất " + n + " file .inf vào " + dest + " — đã điền vào ô \"Driver khác\".", Color.DarkGreen);
                        UI(() => { tbOther.Text = dest; SaveCfg(); });
                    }
                }
                catch (Exception ex) { Log("Lỗi: " + ex.Message, Color.Red); }
                UI(() => { busy = false; SetUiBusy(false, false); });
            }) { IsBackground = true }.Start();
        }

        static void TryRemoveEmpty(string d)
        {
            try { if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d); } catch { }
        }

        // ============================== TAB 4: TINH CHỈNH + GỠ BLOATWARE ==============================
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        static void Cue(TextBox tb, string text)
        {
            tb.HandleCreated += (s, e) => { try { SendMessage(tb.Handle, 0x1501, (IntPtr)1, text); } catch { } };
        }

        static readonly Color TextDark = Color.FromArgb(31, 41, 55);
        static readonly Color Muted = Color.FromArgb(107, 114, 128);
        static readonly Color Line = Color.FromArgb(209, 213, 219);
        static readonly Color[] CatColors =
        {
            Color.FromArgb(37, 99, 235), Color.FromArgb(219, 39, 119), Color.FromArgb(22, 163, 74),
            Color.FromArgb(234, 88, 12), Color.FromArgb(124, 58, 237), Color.FromArgb(71, 85, 105)
        };

        HashSet<string> tweakOn = TweakCatalog.Defaults();
        HashSet<string> ctxSel = new HashSet<string>(TweakCatalog.CtxSubs.Select(s => s.Key));
        HashSet<string> appPresent;
        string langDir = "", isoBuild = "", isoLang = "";
        bool langDefault = true;
        TabPage tabAdd;
        Label lblTwCount, lblAppCount, lblAppHint;
        Button btnCtx, btnLang, btnScan;
        TextBox tbTwSearch, tbAppSearch;
        FlowLayoutPanel twList, appList, chips;
        List<RowPanel> twRows = new List<RowPanel>(), appRows = new List<RowPanel>();
        Dictionary<string, Toggle> twToggles = new Dictionary<string, Toggle>();
        List<Button> twSeg = new List<Button>(), appSeg = new List<Button>(), chipBtns = new List<Button>();
        int twFilter, appFilter;
        string appCat;
        Font iconFont, rowFont, smallFont;
        ToolTip tip2 = new ToolTip { AutoPopDelay = 15000 };

        Control BuildTweakTab()
        {
            iconFont = Gfx.IconFont(11F);
            rowFont = new Font("Segoe UI", 9.5F);
            smallFont = new Font("Segoe UI", 8.25F);
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty, Padding = Padding.Empty };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            grid.Controls.Add(BuildTweakCard(), 0, 0);
            grid.Controls.Add(BuildAppCard(), 1, 0);
            return grid;
        }

        static Label Pill(Color bg, Color fg)
        {
            return new Label
            {
                AutoSize = true, BackColor = bg, ForeColor = fg, Font = new Font("Segoe UI", 8.5F, FontStyle.Bold), UseMnemonic = false,
                Padding = new Padding(Ui.S(7), Ui.S(2), Ui.S(7), Ui.S(2)), Anchor = AnchorStyles.Left, Margin = new Padding(Ui.S(10), 0, 0, 0)
            };
        }

        static Label Badge(string text, Color bg, Color fg)
        {
            return new Label
            {
                Text = text, AutoSize = true, BackColor = bg, ForeColor = fg, Font = new Font("Segoe UI", 7.5F, FontStyle.Bold), UseMnemonic = false,
                Padding = new Padding(Ui.S(4), Ui.S(1), Ui.S(4), Ui.S(1)), Anchor = AnchorStyles.Left, Margin = new Padding(Ui.S(6), Ui.S(2), 0, 0)
            };
        }

        static Button FlatBtn(string text, EventHandler click)
        {
            var b = new Button
            {
                Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = Color.FromArgb(55, 65, 81),
                MinimumSize = new Size(Ui.S(52), Ui.S(30)), Padding = new Padding(Ui.S(6), 0, Ui.S(6), 0), Margin = new Padding(Ui.S(4), 0, 0, 0),
                UseMnemonic = false, Cursor = Cursors.Hand, Anchor = AnchorStyles.Right
            };
            b.FlatAppearance.BorderColor = Line;
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(243, 244, 246);
            if (click != null) b.Click += click;
            return b;
        }

        TableLayoutPanel HeaderBar(string glyph, string title, Label pill, params Control[] right)
        {
            var h = new TableLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, ColumnCount = 4 + right.Length, Margin = new Padding(0, 0, 0, Ui.S(10)) };
            for (int i = 0; i < 3; i++) h.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            h.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < right.Length; i++) h.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            h.Controls.Add(new Label { Text = glyph, Font = Gfx.IconFont(13F), ForeColor = Accent, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Ui.S(6), 0) }, 0, 0);
            h.Controls.Add(new Label { Text = title, Font = new Font("Segoe UI", 11.5F, FontStyle.Bold), ForeColor = HeaderBg, AutoSize = true, Anchor = AnchorStyles.Left, UseMnemonic = false }, 1, 0);
            h.Controls.Add(pill, 2, 0);
            for (int i = 0; i < right.Length; i++) h.Controls.Add(right[i], 4 + i, 0);
            return h;
        }

        FlowLayoutPanel Segments(List<Button> store, string[] names, Action<int> onSel)
        {
            var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = new Padding(Ui.S(6), 0, 0, 0), Padding = Padding.Empty };
            for (int i = 0; i < names.Length; i++)
            {
                int k = i;
                var b = FlatBtn(names[i], null);
                b.Margin = Padding.Empty;
                b.MinimumSize = new Size(Ui.S(60), Ui.S(30));
                b.Click += (s, e) => { SelectSeg(store, k); onSel(k); };
                store.Add(b);
                f.Controls.Add(b);
            }
            SelectSeg(store, 0);
            return f;
        }

        static void SelectSeg(List<Button> store, int k)
        {
            for (int i = 0; i < store.Count; i++)
            {
                bool sel = i == k;
                store[i].BackColor = sel ? Accent : Color.White;
                store[i].ForeColor = sel ? Color.White : Color.FromArgb(55, 65, 81);
                store[i].FlatAppearance.BorderColor = sel ? Accent : Line;
                store[i].FlatAppearance.MouseOverBackColor = sel ? Accent : Color.FromArgb(243, 244, 246);
            }
        }

        FlowLayoutPanel ListBox2()
        {
            var f = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
                Margin = new Padding(0, Ui.S(6), 0, 0), Padding = new Padding(0, 0, Ui.S(2), 0), BackColor = Color.White
            };
            f.HorizontalScroll.Maximum = 0;
            f.AutoScroll = false;
            f.HorizontalScroll.Visible = false;
            f.HorizontalScroll.Enabled = false;
            f.AutoScroll = true;
            f.Resize += (s, e) => FitRows(f);
            return f;
        }

        static void FitRows(FlowLayoutPanel f)
        {
            int w = f.Width - SystemInformation.VerticalScrollBarWidth - Ui.S(6);
            if (w < 50) return;
            f.SuspendLayout();
            foreach (Control c in f.Controls) if (c.Width != w) c.Width = w;
            f.ResumeLayout();
        }

        TableLayoutPanel SearchRow(out TextBox tb, string cue, Control seg)
        {
            var r = new TableLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, ColumnCount = 2, Margin = new Padding(0, 0, 0, Ui.S(4)) };
            r.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            r.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tb = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Font = new Font("Segoe UI", 10F), Margin = new Padding(0, Ui.S(2), 0, 0) };
            Cue(tb, cue);
            r.Controls.Add(tb, 0, 0);
            r.Controls.Add(seg, 1, 0);
            return r;
        }

        // ---------- thẻ TUỲ CHỈNH WINDOWS ----------
        Control BuildTweakCard()
        {
            var card = new CardPanel();
            lblTwCount = Pill(Color.FromArgb(219, 234, 254), Color.FromArgb(30, 64, 175));
            card.Controls.Add(HeaderBar("", "TUỲ CHỈNH WINDOWS", lblTwCount,
                FlatBtn("Mặc định", (s, e) => SetTweaks(TweakCatalog.Defaults())),
                FlatBtn("Hết", (s, e) => SetTweaks(new HashSet<string>(TweakCatalog.All.Select(t => t.Key)))),
                FlatBtn("Bỏ", (s, e) => SetTweaks(new HashSet<string>()))), 0, 0);

            var two = new TableLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, ColumnCount = 2, Margin = new Padding(0, 0, 0, Ui.S(10)) };
            two.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            two.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            var bKb = FlatBtn("↓   Tích hợp cập nhật các gói KB vào ISO", (s, e) => { tabs.SelectedTab = tabAdd; tbUpdates.Focus(); });
            bKb.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            bKb.Margin = new Padding(0, 0, Ui.S(4), 0);
            bKb.MinimumSize = new Size(0, Ui.S(36));
            btnLang = FlatBtn("Ngôn ngữ Windows", (s, e) => OpenLang());
            btnLang.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            btnLang.Margin = new Padding(Ui.S(4), 0, 0, 0);
            btnLang.MinimumSize = new Size(0, Ui.S(36));
            two.Controls.Add(bKb, 0, 0);
            two.Controls.Add(btnLang, 1, 0);
            card.Controls.Add(two, 0, 1);

            card.Controls.Add(SearchRow(out tbTwSearch, "Tìm tùy chỉnh...", Segments(twSeg, new[] { "Tất cả", "Đã bật" }, k => { twFilter = k; FilterTweaks(); })), 0, 2);
            tbTwSearch.TextChanged += (s, e) => FilterTweaks();

            twList = ListBox2();
            foreach (var t in TweakCatalog.All) { var r = MakeTweakRow(t); twRows.Add(r); twList.Controls.Add(r); }
            card.Controls.Add(twList, 0, 3);
            for (int i = 0; i < 3; i++) card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            card.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            return card;
        }

        RowPanel MakeTweakRow(TweakDef t)
        {
            var row = new RowPanel { Height = Ui.S(38), Tag = t };
            var tl = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, BackColor = Color.White, Margin = Padding.Empty, Padding = new Padding(Ui.S(8), 0, Ui.S(8), 0) };
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tl.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            tl.Controls.Add(new Label { Text = t.Glyph, Font = iconFont, ForeColor = Accent, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Ui.S(8), 0) }, 0, 0);
            var flow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Left, Margin = Padding.Empty };
            var lb = new Label { Text = t.Text, AutoSize = true, ForeColor = TextDark, Font = rowFont, UseMnemonic = false, Margin = Padding.Empty, Cursor = Cursors.Hand };
            flow.Controls.Add(lb);
            if (t.W11) flow.Controls.Add(Badge("W11", Color.FromArgb(237, 233, 254), Color.FromArgb(109, 40, 217)));
            tl.Controls.Add(flow, 1, 0);
            if (t.Key == "ctxtools")
            {
                btnCtx = FlatBtn("Chọn", (s, e) =>
                {
                    using (var f = new CtxForm(ctxSel))
                        if (f.ShowDialog(this) == DialogResult.OK) { ctxSel = f.Selected; UpdateTweakCount(); SaveCfg(); }
                });
                btnCtx.MinimumSize = new Size(Ui.S(60), Ui.S(26));
                btnCtx.ForeColor = Accent;
                btnCtx.FlatAppearance.BorderColor = Color.FromArgb(147, 197, 253);
                btnCtx.Anchor = AnchorStyles.Left;
                tl.Controls.Add(btnCtx, 2, 0);
            }
            var info = new Label { Text = "ⓘ", AutoSize = true, ForeColor = Muted, Anchor = AnchorStyles.Left, Cursor = Cursors.Help, Font = new Font("Segoe UI", 10F), Margin = new Padding(Ui.S(6), 0, Ui.S(2), 0) };
            string tipText = t.Text + (t.Info != "" ? "\n" + t.Info : "") + (t.W11 ? "\n(Chỉ có tác dụng trên Windows 11)" : "");
            tip2.SetToolTip(info, tipText);
            tip2.SetToolTip(lb, tipText);
            tl.Controls.Add(info, 3, 0);
            var tg = new Toggle { Anchor = AnchorStyles.Right };
            tg.SetSilently(tweakOn.Contains(t.Key));
            tg.CheckedChanged += (s, e) =>
            {
                if (tg.Checked) tweakOn.Add(t.Key); else tweakOn.Remove(t.Key);
                UpdateTweakCount();
                CheckBox rc;
                if (rtChecks.TryGetValue(t.Key, out rc) && rc.Checked != tg.Checked) rc.Checked = tg.Checked;
            };
            lb.Click += (s, e) => tg.Checked = !tg.Checked;
            tl.Controls.Add(tg, 4, 0);
            twToggles[t.Key] = tg;
            row.Controls.Add(tl);
            return row;
        }

        void SetTweaks(HashSet<string> set)
        {
            tweakOn = new HashSet<string>(set.Where(k => TweakCatalog.Get(k) != null));
            foreach (var kv in twToggles) kv.Value.SetSilently(tweakOn.Contains(kv.Key));
            foreach (var kv in rtChecks) if (RtCatalog.Get(kv.Key).FromIso) kv.Value.Checked = tweakOn.Contains(kv.Key);
            UpdateTweakCount();
            FilterTweaks();
        }

        void UpdateTweakCount()
        {
            if (lblTwCount == null) return;
            lblTwCount.Text = tweakOn.Count + "/" + TweakCatalog.All.Count;
            if (btnCtx != null) btnCtx.Text = "Chọn (" + ctxSel.Count + ")";
        }

        static string Fold(string s)
        {
            string d = (s ?? "").Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder();
            foreach (char c in d) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
            return sb.ToString().Replace('đ', 'd').Replace('Đ', 'D').ToLowerInvariant();
        }

        void FilterTweaks()
        {
            if (twList == null) return;
            string q = Fold(tbTwSearch.Text.Trim());
            twList.SuspendLayout();
            foreach (var r in twRows)
            {
                var t = (TweakDef)r.Tag;
                r.Visible = (q == "" || Fold(t.Text + " " + t.Info).Contains(q)) && (twFilter == 0 || tweakOn.Contains(t.Key));
            }
            twList.ResumeLayout();
        }

        void OpenLang()
        {
            using (var f = new LangForm(langDir, langDefault, isoBuild))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                langDir = f.Dir ?? "";
                langDefault = f.SetDefault;
                UpdateLangBtn();
                SaveCfg();
            }
        }

        void UpdateLangBtn()
        {
            if (btnLang == null) return;
            bool on = langDir != "";
            btnLang.Text = on ? "✔   Ngôn ngữ Windows: Tiếng Việt" : "Ngôn ngữ Windows";
            btnLang.ForeColor = on ? Color.FromArgb(21, 128, 61) : Color.FromArgb(55, 65, 81);
            btnLang.FlatAppearance.BorderColor = on ? Color.FromArgb(134, 239, 172) : Line;
        }

        // ---------- thẻ GỠ BLOATWARE ----------
        Control BuildAppCard()
        {
            var card = new CardPanel();
            lblAppCount = Pill(Color.FromArgb(241, 245, 249), Color.FromArgb(51, 65, 85));
            btnScan = FlatBtn("Quét ISO", (s, e) => ScanIso());
            tip2.SetToolTip(btnScan, "Mở thử install.wim trong ISO (chỉ đọc) để xem app nào thật sự có sẵn. Mất khoảng 1–2 phút.");
            var bMenu = FlatBtn("Chọn ▾", null);
            var menu = new ContextMenuStrip();
            menu.Items.Add("Gỡ tất cả mục \"An toàn\"", null, (s, e) => SetAppSel(new HashSet<string>(AppCatalog.All.Where(a => a.Safety == "safe").Select(a => a.Key))));
            menu.Items.Add("Gỡ tất cả", null, (s, e) => SetAppSel(new HashSet<string>(AppCatalog.All.Select(a => a.Key))));
            menu.Items.Add("Giữ tất cả", null, (s, e) => SetAppSel(new HashSet<string>()));
            menu.Items.Add("Mặc định", null, (s, e) => SetAppSel(AppCatalog.Defaults()));
            bMenu.Click += (s, e) => menu.Show(bMenu, new Point(0, bMenu.Height));
            card.Controls.Add(HeaderBar("", "GỠ BLOATWARE", lblAppCount, btnScan, bMenu), 0, 0);

            card.Controls.Add(SearchRow(out tbAppSearch, "Tìm bloatware...", Segments(appSeg, new[] { "Tất cả", "Sẽ gỡ", "Giữ" }, k => { appFilter = k; FilterApps(); })), 0, 1);
            tbAppSearch.TextChanged += (s, e) => FilterApps();

            chips = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, Ui.S(4), 0, 0) };
            for (int i = -1; i < AppCatalog.Cats.Length; i++)
            {
                string cat = i < 0 ? null : AppCatalog.Cats[i];
                var b = FlatBtn("", null);
                b.Margin = new Padding(0, 0, Ui.S(6), Ui.S(6));
                b.MinimumSize = new Size(Ui.S(40), Ui.S(28));
                b.Tag = cat;
                b.Click += (s, e) => { appCat = cat; UpdateChips(); FilterApps(); };
                chipBtns.Add(b);
                chips.Controls.Add(b);
            }
            card.Controls.Add(chips, 0, 2);
            lblAppHint = new Label
            {
                AutoSize = true, ForeColor = Muted, UseMnemonic = false, Margin = new Padding(0, 0, 0, Ui.S(2)),
                Text = AppCatalog.All.Length + " ứng dụng Windows chuẩn. Gạt tắt để gỡ khi build ISO. Store, Máy tính, Notepad, Terminal, Windows Security luôn được giữ."
            };
            card.Controls.Add(lblAppHint, 0, 3);

            appList = ListBox2();
            foreach (var a in AppCatalog.All) { var r = MakeAppRow(a); appRows.Add(r); appList.Controls.Add(r); }
            card.Controls.Add(appList, 0, 4);
            for (int i = 0; i < 4; i++) card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            card.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            return card;
        }

        class AppRowParts { public AppDef App; public Toggle Tg; public Label Status; }

        RowPanel MakeAppRow(AppDef a)
        {
            int ci = Array.IndexOf(AppCatalog.Cats, a.Cat);
            var row = new RowPanel { Height = Ui.S(52) };
            var tl = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = Color.White, Margin = Padding.Empty, Padding = new Padding(Ui.S(8), 0, Ui.S(10), 0) };
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            tl.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            tl.Controls.Add(new Label
            {
                Text = AppCatalog.CatGlyph[ci], Font = iconFont, ForeColor = Color.White, BackColor = CatColors[ci], AutoSize = false,
                Size = new Size(Ui.S(30), Ui.S(30)), TextAlign = ContentAlignment.MiddleCenter, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, Ui.S(10), 0)
            }, 0, 0);
            var txt = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Anchor = AnchorStyles.Left, Margin = Padding.Empty };
            var line1 = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            line1.Controls.Add(new Label { Text = a.Name, AutoSize = true, ForeColor = TextDark, Font = new Font("Segoe UI", 9.75F, FontStyle.Bold), UseMnemonic = false, Margin = Padding.Empty });
            if (a.Safety == "safe") line1.Controls.Add(Badge("An toàn", Color.FromArgb(220, 252, 231), Color.FromArgb(21, 128, 61)));
            else if (a.Safety == "keep") line1.Controls.Add(Badge("Nên giữ", Color.FromArgb(255, 237, 213), Color.FromArgb(194, 65, 12)));
            else line1.Controls.Add(Badge("Tùy chọn", Color.FromArgb(219, 234, 254), Color.FromArgb(29, 78, 216)));
            txt.Controls.Add(line1, 0, 0);
            txt.Controls.Add(new Label { Text = a.Pkg, AutoSize = true, ForeColor = Muted, Font = smallFont, UseMnemonic = false, Margin = Padding.Empty }, 0, 1);
            tl.Controls.Add(txt, 1, 0);
            var st = new Label { AutoSize = true, Font = new Font("Segoe UI", 9F, FontStyle.Bold), Anchor = AnchorStyles.Right, Margin = new Padding(Ui.S(6), 0, Ui.S(4), 0), UseMnemonic = false };
            tl.Controls.Add(st, 2, 0);
            var tg = new Toggle { Anchor = AnchorStyles.Right };
            tg.SetSilently(!appxSel.Contains(a.Key));
            var parts = new AppRowParts { App = a, Tg = tg, Status = st };
            row.Tag = parts;
            tg.CheckedChanged += (s, e) =>
            {
                if (tg.Checked) appxSel.Remove(a.Key); else appxSel.Add(a.Key);
                UpdateAppRow(parts);
                UpdateAppCounts();
            };
            tl.Controls.Add(tg, 3, 0);
            row.Controls.Add(tl);
            UpdateAppRow(parts);
            return row;
        }

        void UpdateAppRow(AppRowParts p)
        {
            bool keep = !appxSel.Contains(p.App.Key);
            bool missing = appPresent != null && !p.App.Prefixes.Any(appPresent.Contains);
            if (missing)
            {
                p.Status.Text = "Không có trong ISO";
                p.Status.ForeColor = Color.FromArgb(156, 163, 175);
            }
            else
            {
                p.Status.Text = keep ? "Đang giữ" : "Sẽ gỡ";
                p.Status.ForeColor = keep ? Color.FromArgb(21, 128, 61) : Color.FromArgb(220, 38, 38);
            }
        }

        void SetAppSel(HashSet<string> set)
        {
            appxSel = new HashSet<string>(set);
            foreach (var r in appRows)
            {
                var p = (AppRowParts)r.Tag;
                p.Tg.SetSilently(!appxSel.Contains(p.App.Key));
                UpdateAppRow(p);
            }
            UpdateAppCounts();
            FilterApps();
        }

        void UpdateAppCounts()
        {
            if (lblAppCount == null) return;
            int total = AppCatalog.All.Length;
            int rem = AppCatalog.All.Count(a => appxSel.Contains(a.Key));
            lblAppCount.Text = total + "/" + total + " mục · Sẽ gỡ " + rem;
            UpdateChips();
        }

        void UpdateChips()
        {
            foreach (var b in chipBtns)
            {
                string cat = b.Tag as string;
                var apps = AppCatalog.All.Where(a => cat == null || a.Cat == cat).ToList();
                int rem = apps.Count(a => appxSel.Contains(a.Key));
                string name = cat == null ? "Tất cả" : AppCatalog.CatNames[Array.IndexOf(AppCatalog.Cats, cat)];
                b.Text = name + "  " + rem + "/" + apps.Count;
                bool sel = cat == appCat;
                b.BackColor = sel ? Accent : Color.White;
                b.ForeColor = sel ? Color.White : Color.FromArgb(55, 65, 81);
                b.FlatAppearance.BorderColor = sel ? Accent : Line;
                b.FlatAppearance.MouseOverBackColor = sel ? Accent : Color.FromArgb(243, 244, 246);
            }
        }

        void FilterApps()
        {
            if (appList == null) return;
            string q = Fold(tbAppSearch.Text.Trim());
            appList.SuspendLayout();
            foreach (var r in appRows)
            {
                var a = ((AppRowParts)r.Tag).App;
                bool rem = appxSel.Contains(a.Key);
                r.Visible = (q == "" || Fold(a.Name + " " + string.Join(" ", a.Prefixes)).Contains(q)) &&
                            (appCat == null || a.Cat == appCat) &&
                            (appFilter == 0 || (appFilter == 1 ? rem : !rem));
            }
            appList.ResumeLayout();
        }

        void ScanIso()
        {
            if (busy) return;
            string iso = tbIso.Text;
            if (!File.Exists(iso)) { Warn("Hãy chọn ISO trước."); return; }
            int idx = 1;
            var chk = clbEd.CheckedItems.Cast<WimImage>().FirstOrDefault();
            if (chk != null) idx = chk.Index; else if (edList.Count > 0) idx = edList[0].Index;
            busy = true;
            cancel = false;
            SetUiBusy(true, false);
            lblStatus.Text = "Đang quét app có sẵn trong ISO (1–2 phút)...";
            new Thread(() =>
            {
                HashSet<string> found = null;
                string err = null;
                string sm = Path.Combine(Path.GetTempPath(), "W11B_Scan");
                bool isoM = false, wimM = false;
                try
                {
                    string label;
                    string dl = MountIso(iso, out label);
                    isoM = true;
                    bool esd;
                    string src = FindInstallImage(dl + ":\\sources", out esd);
                    if (esd) throw new Exception("ISO dùng install.esd nên không quét trước được. Khi build, tool vẫn gỡ đúng các app đã chọn.");
                    if (Directory.Exists(sm) && Directory.EnumerateFileSystemEntries(sm).Any())
                        Run(Dism, "/English /Unmount-Image /MountDir:" + Q(sm) + " /Discard", null, null, -1, true, true);
                    Directory.CreateDirectory(sm);
                    Log("■ Quét app có sẵn trong ISO (phiên bản " + idx + ")...", Accent, true);
                    wimM = true;
                    Check(Run(Dism, "/English /Mount-Image /ImageFile:" + Q(src) + " /Index:" + idx + " /MountDir:" + Q(sm) + " /ReadOnly", null), "Mount-Image");
                    var cap = new StringBuilder();
                    Run(Dism, "/English /Image:" + Q(sm) + " /Get-ProvisionedAppxPackages", null, cap, -1, true);
                    found = new HashSet<string>(Regex.Matches(cap.ToString(), @"DisplayName\s*:\s*(\S+)").Cast<Match>().Select(m => m.Groups[1].Value), StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception ex) { err = ex.Message; }
                finally
                {
                    if (wimM) Run(Dism, "/English /Unmount-Image /MountDir:" + Q(sm) + " /Discard", null, null, -1, true, true);
                    if (isoM) DismountIso(iso);
                }
                UI(() =>
                {
                    busy = false;
                    SetUiBusy(false, false);
                    lblStatus.Text = "Sẵn sàng.";
                    if (err != null) { Log("Quét ISO: " + err, Color.DarkOrange); Warn(err); return; }
                    appPresent = found;
                    int have = 0;
                    foreach (var r in appRows)
                    {
                        var p = (AppRowParts)r.Tag;
                        if (p.App.Prefixes.Any(found.Contains)) have++;
                        UpdateAppRow(p);
                    }
                    var known = new HashSet<string>(AppCatalog.All.SelectMany(a => a.Prefixes), StringComparer.OrdinalIgnoreCase);
                    var extra = found.Where(f => !known.Contains(f)).OrderBy(f => f).ToList();
                    lblAppHint.Text = "Quét ISO: " + have + "/" + AppCatalog.All.Length + " app trong danh sách có sẵn trong ISO. App ghi \"Không có trong ISO\" thì bỏ qua.";
                    Log("Quét ISO xong: " + have + "/" + AppCatalog.All.Length + " app trong danh sách có trong ISO.", Color.DarkGreen);
                    if (extra.Count > 0) Log("   App khác có trong ISO (giữ nguyên): " + string.Join(", ", extra));
                });
            }) { IsBackground = true }.Start();
        }

        // ---------- áp dụng khi build ----------
        public static void FindLangPackages(string dir, out string lp, out List<string> fods)
        {
            lp = null;
            fods = new List<string>();
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            var files = new List<string>();
            var stack = new Stack<string>();
            stack.Push(dir);
            while (stack.Count > 0 && files.Count < 5000)
            {
                string d = stack.Pop();
                try
                {
                    foreach (var f in Directory.GetFiles(d))
                    {
                        string n = Path.GetFileName(f), e = Path.GetExtension(f).ToLowerInvariant();
                        if ((e == ".cab" || e == ".esd") && n.IndexOf("vi-vn", StringComparison.OrdinalIgnoreCase) >= 0) files.Add(f);
                    }
                    foreach (var s in Directory.GetDirectories(d)) stack.Push(s);
                }
                catch { }
            }
            Func<string, bool> x64 = f => { string n = Path.GetFileName(f).ToLowerInvariant(); return n.Contains("amd64") || n.Contains("x64"); };
            lp = files.Where(f => Regex.IsMatch(Path.GetFileName(f), "Language-?Pack", RegexOptions.IgnoreCase) && x64(f))
                      .OrderBy(f => Path.GetExtension(f).ToLowerInvariant() == ".cab" ? 0 : 1).FirstOrDefault();
            fods = files.Where(f => Path.GetFileName(f).IndexOf("LanguageFeatures-", StringComparison.OrdinalIgnoreCase) >= 0 && x64(f) &&
                                    Path.GetExtension(f).ToLowerInvariant() == ".cab")
                        .OrderBy(f => Path.GetFileName(f).IndexOf("-Basic-", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 1).ThenBy(f => f).ToList();
        }

        void AddLanguage(string mnt, Job j)
        {
            string lp;
            List<string> fods;
            FindLangPackages(j.LangDir, out lp, out fods);
            if (lp == null) { Log("   Bỏ qua tiếng Việt: không thấy gói ngôn ngữ.", Color.DarkOrange); return; }
            Log("   Thêm gói tiếng Việt: " + Path.GetFileName(lp));
            int c = Run(Dism, "/English /Image:" + Q(mnt) + " /Add-Package /PackagePath:" + Q(lp), null);
            if (c != 0 && c != 3010)
            {
                Log("   Cảnh báo: thêm gói tiếng Việt lỗi (mã " + c + ") — gói có thể không đúng bản Windows của ISO.", Color.DarkOrange);
                return;
            }
            foreach (var f in fods)
            {
                c = Run(Dism, "/English /Image:" + Q(mnt) + " /Add-Package /PackagePath:" + Q(f), null, null, -1, true);
                if (c != 0 && c != 3010) Log("   Cảnh báo: không thêm được " + Path.GetFileName(f) + " (mã " + c + ")", Color.DarkOrange);
            }
            Log("   Gói tính năng tiếng Việt: " + fods.Count);
            if (j.LangDefault)
            {
                c = Run(Dism, "/English /Image:" + Q(mnt) + " /Set-UILang:vi-VN /Set-UILangFallback:en-US /Set-SysLocale:vi-VN /Set-UserLocale:vi-VN", null);
                if (c != 0) Log("   Cảnh báo: đặt tiếng Việt mặc định lỗi (mã " + c + ")", Color.DarkOrange);
                else Log("   Đặt tiếng Việt làm ngôn ngữ mặc định");
            }
        }

        void AddGpedit(string mnt)
        {
            string pk = Path.Combine(mnt, @"Windows\servicing\Packages");
            string[] mums;
            try { mums = Directory.GetFiles(pk, "Microsoft-Windows-GroupPolicy-Client*-Package~*.mum"); } catch { mums = new string[0]; }
            if (mums.Length == 0) { Log("   Bỏ qua gpedit: bản này không có gói Group Policy.", Color.DarkOrange); return; }
            int ok = 0;
            foreach (var m in mums.OrderBy(x => x))
                if (Run(Dism, "/English /Image:" + Q(mnt) + " /Add-Package /PackagePath:" + Q(m), null, null, -1, true) == 0) ok++;
            Log("   Group Policy (gpedit.msc): thêm " + ok + "/" + mums.Length + " gói" + (ok == 0 ? " (bản Pro trở lên đã có sẵn)" : ""));
        }

        void ApplyTweaks(string mnt, List<RegOp> ops)
        {
            var hives = new[]
            {
                new[] { "SOFT", "W11B_SOFT", @"Windows\System32\config\SOFTWARE" },
                new[] { "SYS", "W11B_SYS", @"Windows\System32\config\SYSTEM" },
                new[] { "DEF", "W11B_DEF", @"Users\Default\NTUSER.DAT" },
                new[] { "UDEF", "W11B_UDEF", @"Windows\System32\config\DEFAULT" }
            };
            string work = Path.GetDirectoryName(mnt);
            try
            {
                foreach (var h in hives)
                {
                    var mine = ops.Where(o => o.Hive == h[0]).ToList();
                    if (mine.Count == 0) continue;
                    var sb = new StringBuilder("Windows Registry Editor Version 5.00\r\n");
                    foreach (var g in mine.GroupBy(o => o.Key))
                    {
                        sb.Append("\r\n[HKEY_LOCAL_MACHINE\\" + h[1] + "\\" + g.Key + "]\r\n");
                        foreach (var o in g)
                        {
                            string n = o.Name == null ? "@" : "\"" + RegEsc(o.Name) + "\"";
                            string v = o.Type == "dword"
                                ? "dword:" + unchecked((uint)int.Parse(o.Val, CultureInfo.InvariantCulture)).ToString("x8")
                                : "\"" + RegEsc(o.Val) + "\"";
                            sb.Append(n + "=" + v + "\r\n");
                        }
                    }
                    string file = Path.Combine(work, "tweaks_" + h[0] + ".reg");
                    File.WriteAllText(file, sb.ToString(), Encoding.Unicode);
                    RegLoad(@"HKLM\" + h[1], Path.Combine(mnt, h[2]));
                    int c = Run(RegExe, "import " + Q(file), null, null, 120000, true);
                    if (c != 0) Log("   Cảnh báo: ghi registry " + h[0] + " lỗi (mã " + c + ")", Color.DarkOrange);
                }
            }
            finally { RegUnloadAll(); }
            Log("   Tinh chỉnh registry: " + ops.Count + " giá trị");
        }

        // ---------- helpers tạo control ----------
        static TableLayoutPanel Table(string spec)
        {
            var t = new TableLayoutPanel
            {
                Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = spec.Length, Margin = Padding.Empty, Padding = Padding.Empty
            };
            foreach (char c in spec)
                t.ColumnStyles.Add(c == 'P' ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.AutoSize));
            return t;
        }

        static Control Group(string title, TableLayoutPanel inner)
        {
            var g = new TableLayoutPanel
            {
                ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top, BackColor = Color.White,
                Padding = new Padding(Ui.S(10), Ui.S(8), Ui.S(10), Ui.S(8)), Margin = new Padding(Ui.S(12), Ui.S(8), Ui.S(12), 0)
            };
            g.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            g.Controls.Add(new Label
            {
                Text = title, AutoSize = true, UseMnemonic = false, ForeColor = HeaderBg,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold), Margin = new Padding(Ui.S(3), 0, Ui.S(3), Ui.S(4))
            }, 0, 0);
            g.Controls.Add(inner, 0, 1);
            return g;
        }

        static Label LabelIn(string text)
        {
            return new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, UseMnemonic = false, Margin = new Padding(Ui.S(3), Ui.S(3), Ui.S(10), Ui.S(3)) };
        }

        static TextBox TextIn()
        {
            return new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(Ui.S(3), Ui.S(4), Ui.S(3), Ui.S(4)) };
        }

        static Button Button(string text, EventHandler onClick, int minW = 90)
        {
            var b = new Button
            {
                Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowOnly, FlatStyle = FlatStyle.System,
                MinimumSize = new Size(Ui.S(minW), Ui.S(28)), Padding = new Padding(Ui.S(6), 0, Ui.S(6), 0),
                Anchor = AnchorStyles.Left, UseMnemonic = false, Margin = new Padding(Ui.S(3))
            };
            b.Click += onClick;
            return b;
        }

        // ---------- tải driver Intel (RST, Wi-Fi) ----------
        Label DrvStatusLabel()
        {
            return new Label { AutoSize = true, ForeColor = Color.DimGray, UseMnemonic = false, Anchor = AnchorStyles.Left, Margin = new Padding(Ui.S(8), Ui.S(9), Ui.S(3), Ui.S(3)) };
        }

        string DrvName(string key)
        {
            return key == "wifi" ? "Intel Wi-Fi" : "RST " + RstNames[int.Parse(key.Substring(3))];
        }

        void DrvDownload(string key)
        {
            if (drvBusy.Contains(key)) return;
            drvBusy.Add(key);
            var bt = drvBtn[key];
            var lbl = key == "wifi" ? lblWifiSt : lblRstSt;
            string sub = key == "wifi" ? @"drivers\WiFi" : @"drivers\RST_" + RstKeys[int.Parse(key.Substring(3))];
            string dir = RtCatalog.DirOf(sub);
            bt.Enabled = false;
            bt.Text = "...";
            new Thread(() =>
            {
                string ver, path = null, err = null;
                int last = -1;
                try
                {
                    path = DrvCatalog.Download(key, dir,
                        p => { if (p != last) { last = p; UI(() => bt.Text = p + "%"); } },
                        m => UI(() => { lbl.Text = DrvName(key) + ": " + m; lbl.ForeColor = Color.DarkOrange; }),
                        out ver);
                    UI(() =>
                    {
                        drvTb[key].Text = path;
                        lbl.Text = "Đã tải " + DrvName(key) + (ver != "" ? " " + ver : "") + " → " + path;
                        lbl.ForeColor = Color.DarkGreen;
                        SaveCfg();
                    });
                }
                catch (Exception ex) { err = ex.Message; }
                UI(() =>
                {
                    drvBusy.Remove(key);
                    bt.Enabled = true;
                    bt.Text = path != null ? "Tải lại" : "Tải";
                    if (err != null)
                    {
                        lbl.Text = "Lỗi tải " + DrvName(key) + ": " + err + "  — bấm \"Trang\" để tải tay.";
                        lbl.ForeColor = Color.Red;
                    }
                });
            }) { IsBackground = true }.Start();
        }

        // ---------- app mở lần đầu (nằm trong "Thư mục vào C:\") ----------
        static string FolderNameOf(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return "";
            string n = Path.GetFileName(folder.TrimEnd('\\', '/'));
            return n == "" ? "Tools" : n;
        }

        string AutoAppTarget()
        {
            if (autoAppRel == "" || tbFolder.Text.Trim() == "") return null;
            return @"C:\" + FolderNameOf(tbFolder.Text.Trim()) + @"\" + autoAppRel;
        }

        void RefreshAutoApp()
        {
            string folder = tbFolder.Text.Trim();
            bool has = folder != "" && Directory.Exists(folder);
            btnApp.Enabled = has;
            if (autoAppRel != "" && (!has || !File.Exists(Path.Combine(folder, autoAppRel)))) autoAppRel = "";
            tbApp.Text = AutoAppTarget() ?? "";
            cbArgs.Enabled = chAppNet.Enabled = autoAppRel != "";
            if (!has) lblArgHint.Text = "Chọn \"Thư mục vào C:\\\" trước, rồi chọn app (.exe / .msi) nằm trong thư mục đó.";
            else if (autoAppRel == "") lblArgHint.Text = "Chưa chọn app — bỏ trống thì không mở app nào.";
            else if (lblArgHint.Text == "" || lblArgHint.Text.StartsWith("Chưa chọn") || lblArgHint.Text.StartsWith("Chọn \""))
                lblArgHint.Text = "Trống = chỉ mở app. Bộ cài NSIS: /S · Inno Setup: /VERYSILENT · MSI: /qn · app tự viết: thông số app hỗ trợ (vd. --auto).";
        }

        void SetAutoApp(string rel, string args)
        {
            autoAppRel = rel ?? "";
            if (args != null) cbArgs.Text = args;
            if (autoAppRel == "") cbArgs.Text = "";
            RefreshAutoApp();
        }

        void PickAutoApp()
        {
            string folder = tbFolder.Text.Trim();
            if (folder == "" || !Directory.Exists(folder)) { Warn("Hãy chọn \"Thư mục vào C:\\\" trước."); return; }
            using (var d = new OpenFileDialog
            {
                Filter = "App / bộ cài|*.exe;*.msi|Tất cả|*.*",
                Title = "Chọn app trong thư mục " + FolderNameOf(folder) + " để mở ở lần đầu khởi động Windows",
                InitialDirectory = autoAppRel != "" ? Path.GetDirectoryName(Path.Combine(folder, autoAppRel)) : folder
            })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string root = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
                string f = Path.GetFullPath(d.FileName);
                if (!f.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    Warn("App phải nằm trong thư mục đã chọn:\n" + folder + "\n\n(Chỉ thư mục này được chép vào ổ C:.)");
                    return;
                }
                string args;
                string kind = AutoApp.Detect(f, out args);
                SetAutoApp(f.Substring(root.Length), args ?? "");
                lblArgHint.Text = kind != null
                    ? "Nhận ra: " + kind + " → đã điền thông số cài im lặng."
                    : "Không nhận ra kiểu bộ cài. App tự viết thì nhập thông số app hỗ trợ (vd. --auto); để trống = chỉ mở app.";
                SaveCfg();
            }
        }

        // ---------- phần mềm nền: C++, Java, Python, .NET ----------
        Control BuildRuntimeGroup()
        {
            var t = Table("APAA");
            int r = 0;
            foreach (var d in RtCatalog.All)
            {
                var def = d;
                var cb = new CheckBox { Text = d.Name, AutoSize = true, Anchor = AnchorStyles.Left, UseMnemonic = false, Margin = new Padding(Ui.S(3), Ui.S(5), Ui.S(12), Ui.S(3)) };
                tip2.SetToolTip(cb, d.Note);
                t.Controls.Add(cb, 0, r);
                var st = new Label
                {
                    AutoSize = false, AutoEllipsis = true, Height = Font.Height + Ui.S(4), Anchor = AnchorStyles.Left | AnchorStyles.Right,
                    ForeColor = Color.DimGray, UseMnemonic = false, Margin = new Padding(Ui.S(3), Ui.S(5), Ui.S(3), Ui.S(3))
                };
                tip2.SetToolTip(st, d.Note);
                t.Controls.Add(st, 1, r);
                rtChecks[d.Key] = cb;
                rtStatus[d.Key] = st;
                if (d.FromIso)
                {
                    st.Text = d.Note;
                    cb.CheckedChanged += (s, e) =>
                    {
                        Toggle tg;
                        if (twToggles.TryGetValue(def.Key, out tg) && tg.Checked != cb.Checked) tg.Checked = cb.Checked;
                        else if (!twToggles.ContainsKey(def.Key)) { if (cb.Checked) tweakOn.Add(def.Key); else tweakOn.Remove(def.Key); }
                    };
                }
                else
                {
                    var bt = Button("Tải", (s, e) => RtDownload(new[] { def }), 70);
                    t.Controls.Add(bt, 2, r);
                    rtBtns[d.Key] = bt;
                    var lk = new LinkLabel { Text = "Xóa", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(Ui.S(6), Ui.S(3), Ui.S(3), Ui.S(3)) };
                    lk.LinkClicked += (s, e) =>
                    {
                        try { File.Delete(RtCatalog.PathOf(def)); } catch { }
                        RtRefresh();
                    };
                    t.Controls.Add(lk, 3, r);
                }
                r++;
            }
            var bar = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, Ui.S(4), 0, 0) };
            bar.Controls.Add(Button("Tải các mục đã chọn", (s, e) =>
                RtDownload(RtCatalog.All.Where(d => !d.FromIso && rtChecks[d.Key].Checked && !File.Exists(RtCatalog.PathOf(d))).ToArray())));
            bar.Controls.Add(Button("Mở thư mục runtimes", (s, e) => { try { Process.Start(RtCatalog.Dir); } catch { } }));
            chRtPre = new CheckBox
            {
                Text = "Cài sẵn trong lúc cài Windows (vào Desktop là có, không phải chờ)", AutoSize = true, Checked = true,
                Margin = new Padding(Ui.S(12), Ui.S(9), Ui.S(3), Ui.S(3))
            };
            tip2.SetToolTip(chRtPre, "Cài ở bước specialize (khi bật autounattend) và SetupComplete.cmd — chạy bằng quyền SYSTEM trước màn hình đăng nhập.\nNếu vì lý do nào đó chưa cài được, tool tự cài lại ở lần đăng nhập đầu.");
            bar.Controls.Add(chRtPre);
            t.Controls.Add(bar, 0, r);
            t.SetColumnSpan(bar, 4);
            RtRefresh();
            return Group("Phần mềm nền: C++, Java, Python, .NET  (tải 1 lần, lưu cạnh tool — tự cài im lặng ở lần đăng nhập đầu, trước khi mở app)", t);
        }

        void RtRefresh()
        {
            foreach (var d in RtCatalog.All)
            {
                if (d.FromIso || rtBusy.Contains(d.Key)) continue;
                string f = RtCatalog.PathOf(d);
                bool ok = File.Exists(f);
                string ver = cfg.Get("rtver_" + d.Key);
                rtStatus[d.Key].Text = ok
                    ? string.Format("Đã tải{0} · {1:0.0} MB · {2:dd/MM/yyyy}", ver != "" ? " " + ver : "", new FileInfo(f).Length / 1048576.0, File.GetLastWriteTime(f))
                    : "Chưa tải — " + d.Note;
                rtStatus[d.Key].ForeColor = ok ? Color.DarkGreen : Color.DimGray;
                rtBtns[d.Key].Text = ok ? "Tải lại" : "Tải";
                rtBtns[d.Key].Enabled = true;
            }
        }

        void RtDownload(RtDef[] list)
        {
            list = list.Where(d => !rtBusy.Contains(d.Key)).ToArray();
            if (list.Length == 0) { RtRefresh(); return; }
            foreach (var d in list)
            {
                rtBusy.Add(d.Key);
                rtBtns[d.Key].Enabled = false;
                rtStatus[d.Key].Text = "Đang chờ tải...";
                rtStatus[d.Key].ForeColor = Accent;
            }
            new Thread(() =>
            {
                foreach (var d in list)
                {
                    var def = d;
                    int last = -1;
                    try
                    {
                        UI(() => rtStatus[def.Key].Text = "Đang tải...");
                        string ver = RtCatalog.Download(def, p =>
                        {
                            if (p == last) return;
                            last = p;
                            UI(() => rtStatus[def.Key].Text = "Đang tải... " + p + "%");
                        });
                        UI(() =>
                        {
                            cfg.Set("rtver_" + def.Key, ver ?? "");
                            rtChecks[def.Key].Checked = true;
                            rtBusy.Remove(def.Key);
                            SaveCfg();
                            RtRefresh();
                        });
                    }
                    catch (Exception ex)
                    {
                        string msg = ex.Message;
                        UI(() =>
                        {
                            rtBusy.Remove(def.Key);
                            RtRefresh();
                            rtStatus[def.Key].Text = "Lỗi tải: " + msg;
                            rtStatus[def.Key].ForeColor = Color.Red;
                        });
                    }
                }
            }) { IsBackground = true }.Start();
        }

        TextBox DriverRow(TableLayoutPanel t, int r, string label, string filter, string url, string dlKey = null)
        {
            t.Controls.Add(LabelIn(label), 0, r);
            var tb = TextIn();
            t.Controls.Add(tb, 1, r);
            t.Controls.Add(Button("Chọn file...", (s, e) =>
            {
                using (var d = new OpenFileDialog { Filter = filter, Title = label })
                {
                    if (File.Exists(tb.Text)) d.InitialDirectory = Path.GetDirectoryName(tb.Text);
                    if (d.ShowDialog(this) == DialogResult.OK) tb.Text = d.FileName;
                }
            }), 2, r);
            t.Controls.Add(Button("Thư mục...", (s, e) =>
            {
                using (var d = new FolderBrowserDialog { Description = label + " — chọn thư mục" })
                    if (d.ShowDialog(this) == DialogResult.OK) tb.Text = d.SelectedPath;
            }), 3, r);
            t.Controls.Add(Button("X", (s, e) => tb.Text = "", 36), 4, r);
            if (dlKey != null)
            {
                var bt = Button("Tải", null, 70);
                bt.Click += (s, e) => DrvDownload(dlKey);
                tip2.SetToolTip(bt, "Tải bản mới nhất từ Intel rồi tự điền vào ô bên trái");
                t.Controls.Add(bt, 5, r);
                drvTb[dlKey] = tb;
                drvBtn[dlKey] = bt;
            }
            if (url != null)
            {
                var lk = new LinkLabel { Text = dlKey != null ? "Trang" : "Tải", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(Ui.S(6), Ui.S(3), Ui.S(3), Ui.S(3)) };
                lk.LinkClicked += (s, e) => { try { Process.Start(url); } catch { } };
                tip2.SetToolTip(lk, "Mở trang tải của " + (dlKey != null ? "Intel" : "Microsoft") + " trên trình duyệt");
                t.Controls.Add(lk, dlKey != null ? 6 : 5, r);
            }
            return tb;
        }

        // ---------- config ----------
        void LoadCfg()
        {
            cfg.Load();
            tbIso.Text = cfg.Get("iso");
            for (int i = 0; i < 4; i++) tbRst[i].Text = cfg.Get("rst_" + RstKeys[i]);
            tbWifi.Text = cfg.Get("wifi");
            tbFolder.Text = cfg.Get("folder");
            tbOther.Text = cfg.Get("other");
            tbScript.Text = cfg.Get("script");
            tbUpdates.Text = cfg.Get("updates");
            tbFonts.Text = cfg.Get("fonts");
            autoAppRel = cfg.Get("autoapp");
            cbArgs.Text = cfg.Get("autoapp_args");
            chAppNet.Checked = cfg.Get("autoapp_net", "1") == "1";
            chRtPre.Checked = cfg.Get("rt_prelogon", "1") == "1";
            RefreshAutoApp();
            foreach (var k in cfg.Get("rt_on").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                if (rtChecks.ContainsKey(k.Trim()) && !RtCatalog.Get(k.Trim()).FromIso) rtChecks[k.Trim()].Checked = true;
            HashSet<string> tw;
            if (cfg.Get("tweaks_set") == "1")
                tw = new HashSet<string>(cfg.Get("tweaks").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()));
            else
            {
                tw = TweakCatalog.Defaults();   // chuyển từ cài đặt bản cũ
                if (cfg.Get("tw_bitlocker", "1") == "0") tw.Remove("nobitlocker");
                if (cfg.Get("tw_ads", "1") == "0") tw.Remove("noads");
                if (cfg.Get("tw_power", "0") == "1") tw.Add("hiperf");
                if (cfg.Get("netfx3", "0") == "1") tw.Add("netfx35");
            }
            if (cfg.Get("ctx_set") == "1")
                ctxSel = new HashSet<string>(cfg.Get("ctx").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()));
            SetTweaks(tw);
            SetAppSel(cfg.Get("appx_set") == "1" ? AppCatalog.Parse(cfg.Get("appx")) : AppCatalog.Defaults());
            langDir = cfg.Get("lang_dir");
            langDefault = cfg.Get("lang_default", "1") == "1";
            UpdateLangBtn();
            ua.Load(cfg);
            cbUa.Checked = cfg.Get("ua_enable", "0") == "1";
            UpdateUaLabel();
            tbOut.Text = cfg.Get("out");
            cbOptimize.Checked = cfg.Get("optimize", "1") == "1";
            cbCleanup.Checked = cfg.Get("cleanup", "1") == "1";
        }

        void SaveCfg()
        {
            cfg.Set("iso", tbIso.Text);
            for (int i = 0; i < 4; i++) cfg.Set("rst_" + RstKeys[i], tbRst[i].Text);
            cfg.Set("wifi", tbWifi.Text);
            cfg.Set("folder", tbFolder.Text);
            cfg.Set("other", tbOther.Text);
            cfg.Set("script", tbScript.Text);
            cfg.Set("updates", tbUpdates.Text);
            cfg.Set("fonts", tbFonts.Text);
            cfg.Set("autoapp", autoAppRel);
            cfg.Set("autoapp_args", cbArgs.Text.Trim());
            cfg.Set("autoapp_net", chAppNet.Checked ? "1" : "0");
            cfg.Set("rt_prelogon", chRtPre.Checked ? "1" : "0");
            cfg.Set("rt_on", string.Join(",", RtCatalog.All.Where(d => !d.FromIso && rtChecks[d.Key].Checked).Select(d => d.Key)));
            cfg.Set("tweaks_set", "1");
            cfg.Set("tweaks", string.Join(",", tweakOn));
            cfg.Set("ctx_set", "1");
            cfg.Set("ctx", string.Join(",", ctxSel));
            cfg.Set("lang_dir", langDir);
            cfg.Set("lang_default", langDefault ? "1" : "0");
            cfg.Set("appx_set", "1");
            cfg.Set("appx", string.Join(",", appxSel));
            cfg.Set("ua_enable", cbUa.Checked ? "1" : "0");
            ua.Save(cfg);
            cfg.Set("out", tbOut.Text);
            cfg.Set("optimize", cbOptimize.Checked ? "1" : "0");
            cfg.Set("cleanup", cbCleanup.Checked ? "1" : "0");
            cfg.Set("oscdimg", cfg.Get("oscdimg"));
            cfg.Save();
        }

        void UpdateUaLabel()
        {
            lblUa.Text = cbUa.Checked ? ua.Summary() : "Tắt — bấm \"Thiết lập...\" để chọn ngôn ngữ, tên máy, tài khoản...";
            lblUa.ForeColor = cbUa.Checked ? Color.FromArgb(21, 94, 117) : Color.DimGray;
        }

        void UpdateIsoToolLabel()
        {
            string osc = FindOscdimg();
            lblIsoTool.Text = osc != null ? "Tạo ISO bằng: oscdimg (Windows ADK)" : "Tạo ISO bằng: IMAPI2 có sẵn của Windows (cài ADK để dùng oscdimg)";
            if (btnAdk != null) btnAdk.Visible = osc == null;
            UpdateRufusLabel();
        }

        // ---------- chọn file ----------
        void PickIso()
        {
            using (var d = new OpenFileDialog { Filter = "ISO Windows|*.iso", Title = "Chọn ISO Windows gốc" })
            {
                if (File.Exists(tbIso.Text)) d.InitialDirectory = Path.GetDirectoryName(tbIso.Text);
                if (d.ShowDialog(this) != DialogResult.OK) return;
                tbIso.Text = d.FileName;
                tbOut.Text = Path.Combine(Path.GetDirectoryName(d.FileName),
                    Path.GetFileNameWithoutExtension(d.FileName) + "_RST_WiFi.iso");
                SaveCfg();
                LoadEditions(d.FileName);
            }
        }

        void PickOut()
        {
            using (var d = new SaveFileDialog { Filter = "ISO|*.iso", Title = "Lưu ISO mới", FileName = Path.GetFileName(tbOut.Text) })
            {
                try { if (tbOut.Text != "") d.InitialDirectory = Path.GetDirectoryName(tbOut.Text); } catch { }
                if (d.ShowDialog(this) == DialogResult.OK) tbOut.Text = d.FileName;
            }
        }

        void CheckAll(bool v)
        {
            for (int i = 0; i < clbEd.Items.Count; i++) clbEd.SetItemChecked(i, v);
        }

        void LoadEditions(string iso)
        {
            if (busy) return;
            busy = true;
            cancel = false;
            SetUiBusy(true, false);
            clbEd.Items.Clear();
            edList.Clear();
            lblEd.Text = "Đang đọc ISO...";
            var th = new Thread(() =>
            {
                string err = null;
                List<WimImage> list = null;
                bool esd = false;
                string build = "", lng = "";
                try
                {
                    string label;
                    string dl = MountIso(iso, out label);
                    try
                    {
                        string src = FindInstallImage(dl + ":\\sources", out esd);
                        list = GetWimInfo(src);
                        try { build = GetBuild(src, list[0].Index, out lng); } catch { }
                    }
                    finally { DismountIso(iso); }
                }
                catch (Exception ex) { err = ex.Message; }
                UI(() =>
                {
                    busy = false;
                    SetUiBusy(false, false);
                    if (err != null)
                    {
                        lblEd.Text = "Lỗi đọc ISO";
                        Log("Lỗi đọc ISO: " + err, Color.Red);
                        return;
                    }
                    edList = list;
                    edIsEsd = esd;
                    isoBuild = build;
                    isoLang = lng;
                    ua.IsoLang = lng;
                    foreach (var w in list) clbEd.Items.Add(w, true);
                    lblEd.Text = list.Count + " phiên bản (" + (esd ? "install.esd" : "install.wim") + "). Bỏ chọn = xóa khỏi bộ cài.";
                    Log("Đọc ISO xong: " + list.Count + " phiên bản" + (build != "" ? ", Windows " + build : "") + (lng != "" ? ", ngôn ngữ " + lng : "") + ".", Color.DarkGreen);
                });
            }) { IsBackground = true };
            th.Start();
        }

        void SetUiBusy(bool b, bool building)
        {
            btnStart.Enabled = !b;
            btnPickIso.Enabled = !b;
            if (btnExport != null) btnExport.Enabled = !b;
            if (btnRufus != null) btnRufus.Enabled = !b;
            if (btnScan != null) btnScan.Enabled = !b;
            btnCancel.Enabled = b && building;
            btnStart.BackColor = b ? Color.Gray : Accent;
        }

        // ---------- bắt đầu ----------
        void StartBuild()
        {
            if (busy) return;
            var j = new Job();
            j.Iso = tbIso.Text.Trim();
            j.Out = tbOut.Text.Trim();
            for (int i = 0; i < 4; i++) j.Rst[i] = tbRst[i].Text.Trim();
            j.Wifi = tbWifi.Text.Trim();
            j.Folder = tbFolder.Text.Trim();
            j.Other = tbOther.Text.Trim();
            j.Script = tbScript.Text.Trim();
            j.Updates = tbUpdates.Text.Trim();
            j.Fonts = tbFonts.Text.Trim();
            var twOn = TweakCatalog.All.Where(t => tweakOn.Contains(t.Key)).ToList();
            j.NetFx3 = tweakOn.Contains("netfx35");
            j.Gpedit = tweakOn.Contains("gpedit");
            j.Features = twOn.Where(t => t.Feature != null).Select(t => t.Feature).ToList();
            j.RegOps = twOn.SelectMany(t => t.Reg).ToList();
            if (tweakOn.Contains("ctxtools"))
                j.RegOps.AddRange(TweakCatalog.CtxSubs.Where(sd => ctxSel.Contains(sd.Key)).SelectMany(sd => sd.Reg));
            j.LangDir = langDir;
            j.LangDefault = langDefault;
            j.Appx = AppCatalog.All.Where(a => appxSel.Contains(a.Key)).SelectMany(a => a.Prefixes).ToList();
            j.Optimize = cbOptimize.Checked;
            j.Cleanup = cbCleanup.Checked;

            if (!File.Exists(j.Iso)) { Warn("Hãy chọn file ISO Windows gốc."); return; }
            var cmds = new List<string[]>();
            foreach (var t in twOn.Where(t => t.FirstLogon != null))
                cmds.Add(new[] { t.FirstLogon, "W11B " + t.Key });
            if (j.LangDir != "")
            {
                string lp;
                List<string> fods;
                FindLangPackages(j.LangDir, out lp, out fods);
                if (lp == null) { Warn("Thư mục gói tiếng Việt không có gói ngôn ngữ vi-vn.\nMở \"Ngôn ngữ Windows\" ở tab 4 để chọn lại hoặc bỏ chọn."); return; }
            }
            var spExtra = new List<string>();
            var rtSel = RtCatalog.All.Where(d => !d.FromIso && rtChecks[d.Key].Checked).ToList();
            if (rtSel.Count > 0)
            {
                var miss = rtSel.Where(d => !File.Exists(RtCatalog.PathOf(d))).Select(d => d.Name).ToList();
                if (miss.Count > 0) { Warn("Chưa tải bộ cài:\n• " + string.Join("\n• ", miss) + "\n\nBấm \"Tải các mục đã chọn\" ở tab 3, hoặc bỏ chọn."); return; }
                if (rtBusy.Count > 0) { Warn("Đang tải phần mềm nền — đợi tải xong rồi build."); return; }
                j.RtFiles = rtSel.Select(d => RtCatalog.PathOf(d)).ToList();
                j.RtCmd = RtCatalog.InstallCmd(rtSel);
                // Dự phòng: nếu chưa cài được trước khi đăng nhập thì cài ở lần đăng nhập đầu
                cmds.Add(new[] { "cmd /c if not exist \"" + RtCatalog.DoneFile + "\" \"" + RtCatalog.CmdFile + "\"", "W11B Runtimes" });
                j.RtPreLogon = chRtPre.Checked;
                if (j.RtPreLogon) spExtra.Add("cmd.exe /c \"" + RtCatalog.CmdFile + "\"");
            }
            if (autoAppRel != "")
            {
                if (j.Folder == "" || !File.Exists(Path.Combine(j.Folder, autoAppRel))) { Warn("Không tìm thấy app mở lần đầu trong thư mục vào C:\\. Chọn lại app."); return; }
                j.AppTarget = AutoAppTarget();
                j.AppCmd = AutoApp.LaunchCmd(j.AppTarget, cbArgs.Text, chAppNet.Checked);
                cmds.Add(new[] { "cmd /c start \"Mo app lan dau\" cmd /c \"\"C:\\Windows\\Setup\\Scripts\\W11B\\MoApp.cmd\"\"", "W11B Auto app" });
            }
            if (j.Script != "")
            {
                string target = @"C:\Windows\Setup\Scripts\W11B\" + Path.GetFileName(j.Script);
                string ext = Path.GetExtension(j.Script).ToLowerInvariant();
                string cl = ext == ".ps1" ? "powershell -NoProfile -ExecutionPolicy Bypass -File \"" + target + "\""
                          : ext == ".exe" ? "\"" + target + "\""
                          : "cmd /c \"\"" + target + "\"\"";
                cmds.Add(new[] { cl, "W11B First logon script" });
            }
            if (cbUa.Checked && ua.WifiSsid != "")
            {
                cmds.Insert(0, new[] { ua.WifiFirstLogonCmd(), "W11B Wi-Fi" });
                j.WifiXml = ua.WifiProfileXml();
            }
            if (cbUa.Checked)
            {
                string uerr = ua.Validate();
                if (uerr != null) { Warn("autounattend.xml: " + uerr); return; }
                ua.IsoLang = isoLang;
                ua.ImageLang = (langDir != "" && langDefault) ? "vi-VN" : "";
                if (edList.Count == 0) { Warn("Hãy đợi tool đọc xong danh sách phiên bản của ISO (mục 1) rồi build."); return; }
                string ed = UaSettings.PickEdition(EditionNames(), ua.Edition);
                if (ed != ua.Edition)
                {
                    Log("autounattend: phiên bản cài tự chọn = " + ed, Color.DimGray);
                    ua.Edition = ed;
                }
                if (ua.EditionKey() == null)
                    Log("Cảnh báo: không có key cài đặt chung cho \"" + ua.Edition + "\" — Windows có thể vẫn hỏi key.", Color.DarkOrange);
                j.UnattendXml = Unattend.Build(ua, cmds, spExtra);
                j.UnattendDesc = ua.Summary() + (cmds.Count > 0 ? " · " + cmds.Count + " lệnh lần đầu đăng nhập" : "");
            }
            else if (cmds.Count > 0)
            {
                j.UnattendXml = Unattend.Build(null, cmds);
                j.UnattendDesc = "chỉ gồm " + cmds.Count + " lệnh chạy lần đầu đăng nhập";
            }
            if (!j.TouchInstall && j.UnattendXml == null) { Warn("Chưa chọn gì để thêm vào bộ cài."); return; }
            if (j.Other != "" && !File.Exists(j.Other) && !Directory.Exists(j.Other)) { Warn("Không tìm thấy driver khác: " + j.Other); return; }
            if (j.Script != "" && !File.Exists(j.Script)) { Warn("Không tìm thấy script: " + j.Script); return; }
            if (j.Updates != "" && !File.Exists(j.Updates) && !Directory.Exists(j.Updates)) { Warn("Không tìm thấy bản cập nhật: " + j.Updates); return; }
            if (j.Fonts != "" && !File.Exists(j.Fonts) && !Directory.Exists(j.Fonts)) { Warn("Không tìm thấy font: " + j.Fonts); return; }
            for (int i = 0; i < 4; i++)
                if (j.Rst[i] != "" && !File.Exists(j.Rst[i]) && !Directory.Exists(j.Rst[i])) { Warn("Không tìm thấy: " + j.Rst[i]); return; }
            if (j.Wifi != "" && !File.Exists(j.Wifi) && !Directory.Exists(j.Wifi)) { Warn("Không tìm thấy: " + j.Wifi); return; }
            if (j.Folder != "" && !Directory.Exists(j.Folder)) { Warn("Không tìm thấy thư mục chép kèm: " + j.Folder); return; }
            if (j.Out == "") { Warn("Hãy chọn nơi lưu ISO xuất."); return; }
            if (!j.Out.EndsWith(".iso", StringComparison.OrdinalIgnoreCase)) j.Out += ".iso";
            try { j.Out = Path.GetFullPath(j.Out); j.Iso = Path.GetFullPath(j.Iso); }
            catch { Warn("Đường dẫn ISO xuất không hợp lệ."); return; }
            if (string.Equals(j.Out, j.Iso, StringComparison.OrdinalIgnoreCase)) { Warn("File xuất phải khác file ISO gốc."); return; }

            if (edList.Count > 0)
            {
                j.Indexes = clbEd.CheckedItems.Cast<WimImage>().Select(w => w.Index).ToList();
                if (j.Indexes.Count == 0) { Warn("Hãy chọn ít nhất một phiên bản Windows."); return; }
                if (j.Indexes.Count == edList.Count) j.Indexes = null;
            }

            string outDir = Path.GetDirectoryName(j.Out);
            try { Directory.CreateDirectory(outDir); } catch { Warn("Không tạo được thư mục: " + outDir); return; }
            j.Work = Path.Combine(outDir, "W11B_Temp");

            try
            {
                var di = new DriveInfo(Path.GetPathRoot(outDir));
                if (!string.Equals(di.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                { Warn("Ổ " + di.Name + " là " + di.DriveFormat + ". DISM cần ổ NTFS để mount — hãy lưu ISO xuất vào ổ NTFS."); return; }
                long need = new FileInfo(j.Iso).Length * 3;
                if (di.AvailableFreeSpace < need &&
                    MessageBox.Show(this, string.Format("Ổ {0} còn trống {1:0.0} GB, khuyến nghị ít nhất {2:0.0} GB.\nVẫn tiếp tục?",
                        di.Name, di.AvailableFreeSpace / 1073741824.0, need / 1073741824.0), "Win11 Builder",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            }
            catch { }

            if (File.Exists(j.Out) && MessageBox.Show(this, "File " + Path.GetFileName(j.Out) + " đã có. Ghi đè?", "Win11 Builder",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            SaveCfg();
            busy = true;
            cancel = false;
            SetUiBusy(true, true);
            rtLog.Clear();
            tabs.SelectedTab = tabLog;
            pb.Value = 0;
            var th = new Thread(() => DoBuild(j)) { IsBackground = true };
            th.Start();
        }

        void Warn(string s) { MessageBox.Show(this, s, "Win11 Builder", MessageBoxButtons.OK, MessageBoxIcon.Warning); }

        void DoCancel()
        {
            if (!busy) return;
            if (MessageBox.Show(this, "Hủy quá trình build?", "Win11 Builder", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            cancel = true;
            btnCancel.Enabled = false;
            Log("Đang hủy...", Color.OrangeRed);
            try { var p = curProc; if (p != null && !p.HasExited) p.Kill(); } catch { }
        }

        void OnClosing(object sender, FormClosingEventArgs e)
        {
            if (!busy) { SaveCfg(); return; }
            e.Cancel = true;
            if (closeAfter) return;
            if (MessageBox.Show(this, "Đang build. Hủy và thoát?", "Win11 Builder", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
            {
                closeAfter = true;
                cancel = true;
                Log("Đang hủy và dọn dẹp trước khi thoát...", Color.OrangeRed);
                try { var p = curProc; if (p != null && !p.HasExited) p.Kill(); } catch { }
            }
        }

        // ============================== BUILD ==============================
        void DoBuild(Job j)
        {
            var sw = Stopwatch.StartNew();
            string isoDir = Path.Combine(j.Work, "ISO");
            string drvDir = Path.Combine(j.Work, "Drivers");
            string mnt = Path.Combine(j.Work, "Mount");
            string rstRoot = Path.Combine(drvDir, "RST");
            string wifiRoot = Path.Combine(drvDir, "WiFi");
            string otherRoot = Path.Combine(drvDir, "Other");
            bool isoMounted = false, wimMounted = false, success = false, keepWork = false;
            string label = "";
            string folderName = j.Folder != "" ? Path.GetFileName(j.Folder.TrimEnd('\\', '/')) : "";
            if (j.Folder != "" && folderName == "") folderName = "Tools";
            stepNo = -1;
            stepTotal = 5 + (j.HasRst ? 1 : 0) + (j.Optimize && j.TouchInstall ? 1 : 0) + ((j.Indexes != null || edIsEsd) ? 1 : 0);

            try
            {
                Log("ISO gốc : " + j.Iso);
                Log("ISO xuất: " + j.Out);
                if (j.Folder != "") Log("Thư mục chép vào C:\\" + folderName + "  ←  " + j.Folder);
                Log("Thư mục tạm: " + j.Work);

                // --- dọn dẹp ---
                Step("Dọn dẹp");
                Run(Dism, "/English /Cleanup-Mountpoints", null, null, -1, true);
                if (Directory.Exists(j.Work))
                {
                    if (Directory.Exists(mnt) && Directory.EnumerateFileSystemEntries(mnt).Any())
                        Run(Dism, "/English /Unmount-Image /MountDir:" + Q(mnt) + " /Discard", null, null, -1, true);
                    ForceDelete(j.Work);
                }
                Directory.CreateDirectory(isoDir);
                Directory.CreateDirectory(mnt);

                // --- driver ---
                Step("Chuẩn bị driver và font");
                int nDrv = 0;
                for (int i = 0; i < 4; i++)
                {
                    if (j.Rst[i] == "") continue;
                    Log("RST " + RstNames[i] + ": " + j.Rst[i]);
                    int n = PrepareDriver(j.Rst[i], Path.Combine(rstRoot, RstKeys[i]), true);
                    Log("   → " + n + " file .inf", Color.DarkGreen);
                    nDrv++;
                    Sub(nDrv / 5.0);
                }
                if (j.Wifi != "")
                {
                    Log("Wi-Fi: " + j.Wifi);
                    int n = PrepareDriver(j.Wifi, wifiRoot, false);
                    Log("   → " + n + " file .inf", Color.DarkGreen);
                }
                if (j.Other != "")
                {
                    Log("Driver khác: " + j.Other);
                    int n = PrepareDriver(j.Other, otherRoot, false);
                    Log("   → " + n + " file .inf", Color.DarkGreen);
                }
                if (j.Fonts != "")
                {
                    Log("Font chữ: " + j.Fonts);
                    j.FontFiles = PrepareFonts(j.Fonts, Path.Combine(j.Work, "Fonts"));
                    Log("   → " + j.FontFiles.Count + " file font", Color.DarkGreen);
                }

                // --- chép ISO ---
                Step("Chép file từ ISO");
                string dl = MountIso(j.Iso, out label);
                isoMounted = true;
                CopyTree(dl + ":\\", isoDir, true);
                DismountIso(j.Iso);
                isoMounted = false;

                string sources = Path.Combine(isoDir, "sources");
                bool esd;
                string src = FindInstallImage(sources, out esd);
                var all = GetWimInfo(src);
                var sel = (j.Indexes == null ? all.Select(w => w.Index) : j.Indexes.Where(ix => all.Any(w => w.Index == ix))).ToList();
                if (sel.Count == 0) sel = all.Select(w => w.Index).ToList();
                bool needExport = esd || sel.Count < all.Count;
                stepTotal = 5 + (j.HasRst ? 1 : 0) + (j.Optimize && j.TouchInstall ? 1 : 0) + (needExport ? 1 : 0);
                string wim = Path.Combine(sources, "install.wim");

                // --- xuất phiên bản đã chọn ---
                if (needExport)
                {
                    Step(esd ? "Chuyển install.esd → install.wim" : "Giữ lại các phiên bản đã chọn");
                    string nw = Path.Combine(j.Work, "install_new.wim");
                    for (int k = 0; k < sel.Count; k++)
                    {
                        int kk = k;
                        var w = all.First(x => x.Index == sel[kk]);
                        Log("Xuất: " + w);
                        Check(Run(Dism, "/English /Export-Image /SourceImageFile:" + Q(src) + " /SourceIndex:" + w.Index +
                            " /DestinationImageFile:" + Q(nw) + " /Compress:max /CheckIntegrity",
                            p => Sub((kk + p / 100.0) / sel.Count)), "Export-Image");
                    }
                    File.Delete(src);
                    File.Move(nw, wim);
                }

                // --- boot.wim ---
                if (j.HasRst)
                {
                    Step("Thêm RST vào boot.wim (màn hình cài Win)");
                    string boot = Path.Combine(sources, "boot.wim");
                    var bi = GetWimInfo(boot);
                    for (int k = 0; k < bi.Count; k++)
                    {
                        int kk = k, cnt = bi.Count;
                        Log("boot.wim: " + bi[k]);
                        wimMounted = true;
                        Check(Run(Dism, "/English /Mount-Image /ImageFile:" + Q(boot) + " /Index:" + bi[k].Index + " /MountDir:" + Q(mnt),
                            p => Sub((kk + p / 100.0 * 0.4) / cnt)), "Mount-Image");
                        AddDrivers(mnt, rstRoot);
                        Check(Run(Dism, "/English /Unmount-Image /MountDir:" + Q(mnt) + " /Commit",
                            p => Sub((kk + 0.5 + p / 100.0 * 0.5) / cnt)), "Unmount-Image");
                        wimMounted = false;
                    }
                }
                else Log("Không có driver RST → bỏ qua boot.wim.");

                // --- install.wim ---
                bool touchInstall = j.TouchInstall;
                string sxs = Path.Combine(sources, "sxs");
                Step(touchInstall ? "Tùy biến install.wim (driver, cập nhật, app, tinh chỉnh...)" : "install.wim: không có gì để thêm");
                var ii = GetWimInfo(wim);
                for (int k = 0; touchInstall && k < ii.Count; k++)
                {
                    int kk = k, cnt = ii.Count;
                    Log("install.wim: " + ii[k]);
                    wimMounted = true;
                    Check(Run(Dism, "/English /Mount-Image /ImageFile:" + Q(wim) + " /Index:" + ii[k].Index + " /MountDir:" + Q(mnt),
                        p => Sub((kk + p / 100.0 * 0.2) / cnt)), "Mount-Image");
                    if (j.LangDir != "") AddLanguage(mnt, j);
                    if (j.NetFx3)
                    {
                        if (Directory.Exists(sxs))
                        {
                            Log("   Bật .NET Framework 3.5 (offline từ sources\\sxs)");
                            int c = Run(Dism, "/English /Image:" + Q(mnt) + " /Enable-Feature /FeatureName:NetFx3 /All /LimitAccess /Source:" + Q(sxs), null);
                            if (c != 0 && c != 3010) Log("   Cảnh báo: bật .NET 3.5 lỗi (mã " + c + ").", Color.DarkOrange);
                        }
                        else Log("   Bỏ qua .NET 3.5: ISO không có sources\\sxs.", Color.DarkOrange);
                    }
                    foreach (var feat in j.Features)
                    {
                        Log("   Bật tính năng " + feat);
                        int c = Run(Dism, "/English /Image:" + Q(mnt) + " /Enable-Feature /FeatureName:" + feat + " /All", null);
                        if (c != 0 && c != 3010) Log("   Cảnh báo: không bật được " + feat + " (mã " + c + ") — bản Windows này có thể không hỗ trợ.", Color.DarkOrange);
                    }
                    if (j.Gpedit) AddGpedit(mnt);
                    if (j.Updates != "")
                    {
                        Log("   Tích hợp bản cập nhật (có thể mất 10–30 phút mỗi phiên bản)...");
                        int c = Run(Dism, "/English /Image:" + Q(mnt) + " /Add-Package /PackagePath:" + Q(j.Updates),
                            p => Sub((kk + 0.2 + p / 100.0 * 0.25) / cnt));
                        if (c != 0 && c != 3010) Log("   Cảnh báo: thêm bản cập nhật lỗi (mã " + c + ") — kiểm tra bản cập nhật có đúng phiên bản/kiến trúc Windows.", Color.DarkOrange);
                    }
                    if (j.HasRst) AddDrivers(mnt, rstRoot);
                    if (j.Wifi != "") AddDrivers(mnt, wifiRoot);
                    if (j.Other != "") AddDrivers(mnt, otherRoot);
                    if (j.Appx.Count > 0) RemoveAppx(mnt, j.Appx);
                    if (j.Folder != "")
                    {
                        Log("   Chép thư mục kèm → C:\\" + folderName);
                        CopyTree(j.Folder, Path.Combine(mnt, folderName), false);
                    }
                    if (j.Script != "")
                    {
                        string sd = Path.Combine(mnt, @"Windows\Setup\Scripts\W11B");
                        Directory.CreateDirectory(sd);
                        File.Copy(j.Script, Path.Combine(sd, Path.GetFileName(j.Script)), true);
                        Log("   Chép script lần đầu đăng nhập: " + Path.GetFileName(j.Script));
                    }
                    if (j.RtFiles.Count > 0)
                    {
                        string sd = Path.Combine(mnt, @"Windows\Setup\Scripts\W11B\Runtimes");
                        Directory.CreateDirectory(sd);
                        foreach (var f in j.RtFiles) File.Copy(f, Path.Combine(sd, Path.GetFileName(f)), true);
                        File.WriteAllText(Path.Combine(sd, "CaiRuntime.cmd"), j.RtCmd, Encoding.ASCII);
                        if (j.RtPreLogon)
                        {
                            // SetupComplete.cmd: chạy bằng quyền SYSTEM sau khi cài xong, trước màn hình đăng nhập
                            // (Windows bỏ qua file này trên máy có key OEM trong BIOS — khi đó đã có lệnh ở bước specialize / lần đăng nhập đầu)
                            string scDir = Path.Combine(mnt, @"Windows\Setup\Scripts");
                            string sc = Path.Combine(scDir, "SetupComplete.cmd");
                            string line = "if not exist \"" + RtCatalog.DoneFile + "\" call \"" + RtCatalog.CmdFile + "\"\r\n";
                            string old = File.Exists(sc) ? File.ReadAllText(sc) : "@echo off\r\n";
                            if (!old.Contains("CaiRuntime.cmd")) File.WriteAllText(sc, old.TrimEnd() + "\r\n" + line, Encoding.ASCII);
                        }
                        Log("   Thêm phần mềm nền: " + string.Join(", ", j.RtFiles.Select(Path.GetFileName)));
                    }
                    if (j.AppCmd != null)
                    {
                        string sd = Path.Combine(mnt, @"Windows\Setup\Scripts\W11B");
                        Directory.CreateDirectory(sd);
                        File.WriteAllText(Path.Combine(sd, "MoApp.cmd"), j.AppCmd, new UTF8Encoding(false));
                        Log("   App mở lần đầu: " + j.AppTarget);
                    }
                    if (j.WifiXml != null)
                    {
                        string sd = Path.Combine(mnt, @"Windows\Setup\Scripts\W11B");
                        Directory.CreateDirectory(sd);
                        File.WriteAllText(Path.Combine(sd, "wifi.xml"), j.WifiXml, new UTF8Encoding(false));
                        Log("   Thêm cấu hình Wi-Fi tự kết nối");
                    }
                    if (j.RegOps.Count > 0) ApplyTweaks(mnt, j.RegOps);
                    if (j.FontFiles.Count > 0) InstallFonts(mnt, j.FontFiles);
                    Sub((kk + 0.5) / cnt);
                    Check(Run(Dism, "/English /Unmount-Image /MountDir:" + Q(mnt) + " /Commit",
                        p => Sub((kk + 0.5 + p / 100.0 * 0.5) / cnt)), "Unmount-Image");
                    wimMounted = false;
                }

                // --- tối ưu ---
                if (j.Optimize && touchInstall)
                {
                    Step("Tối ưu dung lượng install.wim");
                    string ow = Path.Combine(j.Work, "install_opt.wim");
                    for (int k = 0; k < ii.Count; k++)
                    {
                        int kk = k, cnt = ii.Count;
                        Check(Run(Dism, "/English /Export-Image /SourceImageFile:" + Q(wim) + " /SourceIndex:" + ii[k].Index +
                            " /DestinationImageFile:" + Q(ow) + " /Compress:max",
                            p => Sub((kk + p / 100.0) / cnt)), "Export-Image");
                    }
                    long before = new FileInfo(wim).Length;
                    File.Delete(wim);
                    File.Move(ow, wim);
                    Log(string.Format("install.wim: {0:0.00} GB → {1:0.00} GB", before / 1073741824.0, new FileInfo(wim).Length / 1073741824.0));
                }

                // --- autounattend.xml ---
                if (j.UnattendXml != null)
                {
                    File.WriteAllText(Path.Combine(isoDir, "autounattend.xml"), j.UnattendXml, new UTF8Encoding(false));
                    Log("Đã thêm autounattend.xml vào gốc ISO (" + j.UnattendDesc + ")", Color.DarkGreen);
                }

                // --- tạo ISO ---
                Step("Tạo file ISO");
                keepWork = true; // nếu tạo ISO lỗi thì giữ lại thư mục để ghi USB bằng Rufus
                if (File.Exists(j.Out)) File.Delete(j.Out);
                MakeIso(isoDir, j.Out, label);
                keepWork = false;

                success = true;
                Sub(1);
            }
            catch (OperationCanceledException)
            {
                Log("Đã hủy.", Color.OrangeRed);
            }
            catch (Exception ex)
            {
                Log("LỖI: " + ex.Message, Color.Red);
                keepWork = true;
            }
            finally
            {
                if (loadedHives.Count > 0) RegUnloadAll();
                if (wimMounted)
                {
                    Log("Gỡ mount (bỏ thay đổi)...");
                    Run(Dism, "/English /Unmount-Image /MountDir:" + Q(mnt) + " /Discard", null, null, -1, true, true);
                    Run(Dism, "/English /Cleanup-Mountpoints", null, null, -1, true, true);
                }
                if (isoMounted) DismountIso(j.Iso);
                if (success && j.Cleanup || (!success && !keepWork && j.Cleanup))
                {
                    Log("Xóa thư mục tạm...");
                    ForceDelete(j.Work);
                }
                else if (!success && keepWork)
                    Log("Giữ lại thư mục tạm: " + j.Work + (Directory.Exists(isoDir) ? "  (thư mục ISO\\ đã có driver — có thể ghi USB bằng Rufus)" : ""), Color.DarkOrange);
            }

            sw.Stop();
            string took = string.Format("{0}:{1:00}", (int)sw.Elapsed.TotalMinutes, sw.Elapsed.Seconds);
            UI(() =>
            {
                busy = false;
                SetUiBusy(false, false);
                if (success)
                {
                    pb.Value = 1000;
                    lblStatus.Text = "Hoàn tất trong " + took + ".";
                    Log("HOÀN TẤT (" + took + "): " + j.Out, Color.DarkGreen);
                    if (!closeAfter)
                    {
                        var ans = MessageBox.Show(this, "Đã tạo xong:\n" + j.Out + "\n\nYes = Ghi ra USB bằng Rufus\nNo = Mở thư mục chứa file\nCancel = Đóng",
                            "Win11 Builder", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);
                        if (ans == DialogResult.Yes) OpenRufus(j.Out);
                        else if (ans == DialogResult.No) try { Process.Start("explorer.exe", "/select,\"" + j.Out + "\""); } catch { }
                    }
                }
                else lblStatus.Text = cancel ? "Đã hủy." : "Có lỗi — xem log.";
                if (closeAfter) Close();
            });
        }

        void Step(string name)
        {
            stepNo++;
            stepName = name;
            Log("■ " + name, Accent, true);
            Sub(0);
        }

        double lastSub = -1;
        void Sub(double f)
        {
            if (f < 0) f = 0;
            if (f > 1) f = 1;
            if (Math.Abs(f - lastSub) < 0.002 && f != 0 && f != 1) return;
            lastSub = f;
            int sn = Math.Max(0, stepNo), st = Math.Max(stepTotal, sn + 1);
            int v = (int)((sn + f) / st * 1000);
            string txt = string.Format("Bước {0}/{1}: {2} — {3:0}%", sn + 1, st, stepName, f * 100);
            UI(() => { pb.Value = Math.Max(0, Math.Min(1000, v)); lblStatus.Text = txt; });
        }

        static void Check(int code, string what)
        {
            if (code != 0) throw new Exception("DISM " + what + " thất bại (mã " + code + "). Xem chi tiết trong log hoặc C:\\Windows\\Logs\\DISM\\dism.log");
        }

        void AddDrivers(string mnt, string folder)
        {
            if (!Directory.Exists(folder)) return;
            int code = Run(Dism, "/English /Image:" + Q(mnt) + " /Add-Driver /Driver:" + Q(folder) + " /Recurse", null);
            if (code != 0) Log("   Cảnh báo: một số driver không thêm được (mã " + code + ") — thường do driver không hợp kiến trúc. Tiếp tục.", Color.DarkOrange);
        }

        // ---------- gỡ app / registry offline ----------
        void RemoveAppx(string mnt, List<string> prefixes)
        {
            var cap = new StringBuilder();
            Run(Dism, "/English /Image:" + Q(mnt) + " /Get-ProvisionedAppxPackages", null, cap, -1, true);
            var names = Regex.Matches(cap.ToString(), @"PackageName\s*:\s*(\S+)").Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            int n = 0;
            foreach (var nm in names)
            {
                if (!prefixes.Any(p => nm.StartsWith(p + "_", StringComparison.OrdinalIgnoreCase))) continue;
                int c = Run(Dism, "/English /Image:" + Q(mnt) + " /Remove-ProvisionedAppxPackage /PackageName:" + nm, null, null, -1, true);
                if (c == 0) n++;
                else Log("   Cảnh báo: không gỡ được " + nm + " (mã " + c + ")", Color.DarkOrange);
            }
            Log("   Đã gỡ " + n + " app có sẵn.");
        }

        List<string> loadedHives = new List<string>();
        static string RegExe { get { return Path.Combine(Environment.SystemDirectory, "reg.exe"); } }

        void RegLoad(string key, string file)
        {
            if (!File.Exists(file)) throw new Exception("Không thấy " + file);
            int c = Run(RegExe, "load " + key + " " + Q(file), null, null, 60000, true);
            if (c != 0) throw new Exception("Không nạp được registry " + Path.GetFileName(file) + " (mã " + c + ")");
            loadedHives.Add(key);
        }

        void RegDword(string key, string name, int val)
        {
            int c = Run(RegExe, "add " + Q(key) + " /v " + name + " /t REG_DWORD /d " + val + " /f", null, null, 30000, true);
            if (c != 0) Log("   Cảnh báo: không ghi được " + name + " (mã " + c + ")", Color.DarkOrange);
        }

        void RegUnloadAll()
        {
            for (int i = loadedHives.Count - 1; i >= 0; i--)
            {
                for (int t = 0; t < 5; t++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    if (Run(RegExe, "unload " + loadedHives[i], null, null, 30000, true, true) == 0) break;
                    Thread.Sleep(1000);
                }
            }
            loadedHives.Clear();
        }

        // ---------- font chữ ----------
        static readonly string[] FontExt = { ".ttf", ".otf", ".ttc" };

        List<string> PrepareFonts(string src, string dest)
        {
            Directory.CreateDirectory(dest);
            string ext = Path.GetExtension(src).ToLowerInvariant();
            if (Directory.Exists(src)) CopyTree(src, dest, false);
            else if (ext == ".zip") ZipFile.ExtractToDirectory(src, dest);
            else if (FontExt.Contains(ext)) File.Copy(src, Path.Combine(dest, Path.GetFileName(src)), true);
            else throw new Exception("Font phải là file .zip, .ttf, .otf, .ttc hoặc thư mục: " + src);
            for (int round = 0; round < 3; round++)
            {
                var zips = Directory.GetFiles(dest, "*.zip", SearchOption.AllDirectories);
                if (zips.Length == 0) break;
                foreach (var z in zips)
                {
                    try { ZipFile.ExtractToDirectory(z, Path.Combine(Path.GetDirectoryName(z), Path.GetFileNameWithoutExtension(z) + "_zip")); } catch { }
                    try { File.Delete(z); } catch { }
                }
            }
            var files = Directory.GetFiles(dest, "*.*", SearchOption.AllDirectories)
                .Where(f => FontExt.Contains(Path.GetExtension(f).ToLowerInvariant()) && !Path.GetFileName(f).StartsWith("._") && f.IndexOf("__MACOSX", StringComparison.OrdinalIgnoreCase) < 0)
                .GroupBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            if (files.Count == 0) throw new Exception("Không tìm thấy font (.ttf/.otf/.ttc) trong: " + src);
            return files;
        }

        void InstallFonts(string mnt, List<string> files)
        {
            string dstDir = Path.Combine(mnt, @"Windows\Fonts");
            var sb = new StringBuilder("Windows Registry Editor Version 5.00\r\n\r\n[HKEY_LOCAL_MACHINE\\W11B_FONT\\Microsoft\\Windows NT\\CurrentVersion\\Fonts]\r\n");
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int added = 0, skipped = 0;
            foreach (var f in files)
            {
                CheckCancel();
                string fn = Path.GetFileName(f);
                string dst = Path.Combine(dstDir, fn);
                if (File.Exists(dst)) { skipped++; continue; }
                File.Copy(f, dst);
                File.SetAttributes(dst, FileAttributes.Normal);
                string suffix = Path.GetExtension(f).ToLowerInvariant() == ".otf" ? " (OpenType)" : " (TrueType)";
                string name = FontFullName(f) ?? Path.GetFileNameWithoutExtension(f);
                string key = name + suffix;
                if (!used.Add(key)) { key = name + " " + Path.GetFileNameWithoutExtension(f) + suffix; used.Add(key); }
                sb.Append("\"" + RegEsc(key) + "\"=\"" + RegEsc(fn) + "\"\r\n");
                added++;
            }
            if (added > 0)
            {
                string regFile = Path.Combine(Path.GetDirectoryName(mnt), "fonts.reg");
                File.WriteAllText(regFile, sb.ToString(), Encoding.Unicode);
                try
                {
                    RegLoad(@"HKLM\W11B_FONT", Path.Combine(mnt, @"Windows\System32\config\SOFTWARE"));
                    int c = Run(RegExe, "import " + Q(regFile), null, null, 120000, true);
                    if (c != 0) Log("   Cảnh báo: đăng ký font vào registry lỗi (mã " + c + ")", Color.DarkOrange);
                }
                finally { RegUnloadAll(); }
            }
            Log("   Font chữ: thêm " + added + (skipped > 0 ? ", bỏ qua " + skipped + " font trùng tên file với font có sẵn của Windows" : ""));
        }

        static string RegEsc(string s) { return s.Replace("\\", "\\\\").Replace("\"", "\\\""); }
        static int BE16(byte[] d, int o) { return (d[o] << 8) | d[o + 1]; }
        static int BE32(byte[] d, int o) { return (d[o] << 24) | (d[o + 1] << 16) | (d[o + 2] << 8) | d[o + 3]; }

        // Tên đầy đủ của font (nameID 4) đọc từ bảng 'name'; .ttc ghép các tên bằng " & " như Windows.
        static string FontFullName(string file)
        {
            try
            {
                byte[] d = File.ReadAllBytes(file);
                var names = new List<string>();
                if (d.Length > 16 && d[0] == 't' && d[1] == 't' && d[2] == 'c' && d[3] == 'f')
                {
                    int num = BE32(d, 8);
                    for (int i = 0; i < num && i < 64; i++)
                    {
                        string n = SfntName(d, BE32(d, 12 + 4 * i));
                        if (n != null && !names.Contains(n)) names.Add(n);
                    }
                }
                else
                {
                    string n = SfntName(d, 0);
                    if (n != null) names.Add(n);
                }
                if (names.Count > 0) return string.Join(" & ", names);
            }
            catch { }
            return null;
        }

        static string SfntName(byte[] d, int off)
        {
            int numTables = BE16(d, off + 4);
            for (int i = 0; i < numTables; i++)
            {
                int rec = off + 12 + 16 * i;
                if (d[rec] != 'n' || d[rec + 1] != 'a' || d[rec + 2] != 'm' || d[rec + 3] != 'e') continue;
                int t = BE32(d, rec + 8);
                int count = BE16(d, t + 2), strOff = t + BE16(d, t + 4);
                string win = null, winAny = null, mac = null;
                for (int k = 0; k < count; k++)
                {
                    int r = t + 6 + 12 * k;
                    int pid = BE16(d, r), eid = BE16(d, r + 2), lid = BE16(d, r + 4), nid = BE16(d, r + 6), len = BE16(d, r + 8), so = BE16(d, r + 10);
                    if (nid != 4) continue;
                    int p = strOff + so;
                    if (p < 0 || p + len > d.Length) continue;
                    if (pid == 3 && (eid == 0 || eid == 1 || eid == 10))
                    {
                        string s = Encoding.BigEndianUnicode.GetString(d, p, len);
                        if (lid == 0x409) win = s; else if (winAny == null) winAny = s;
                    }
                    else if (pid == 1 && eid == 0 && mac == null) mac = Encoding.ASCII.GetString(d, p, len);
                }
                string n2 = win ?? winAny ?? mac;
                return string.IsNullOrWhiteSpace(n2) ? null : n2.Replace("\0", "").Trim();
            }
            return null;
        }

        // ---------- Rufus ----------
        const string RufusApi = "https://api.github.com/repos/pbatard/rufus/releases/latest";

        string FindRufus()
        {
            string lad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Win11Builder");
            var c = new List<string> { cfg.Get("rufus"), Path.Combine(Config.AppDir, "rufus.exe"), Path.Combine(Config.AppDir, "tools", "rufus.exe"), Path.Combine(lad, "rufus.exe") };
            foreach (var dir in new[] { Config.AppDir, Path.Combine(Config.AppDir, "tools") })
                try { if (Directory.Exists(dir)) c.AddRange(Directory.GetFiles(dir, "rufus*.exe").OrderByDescending(x => x)); } catch { }
            return c.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
        }

        void OpenRufus(string iso)
        {
            if (busy) return;
            string rufus = FindRufus();
            if (rufus != null) { LaunchRufus(rufus, iso); return; }
            if (MessageBox.Show(this, "Chưa có Rufus.\nTải bản portable mới nhất (khoảng 2 MB) từ trang GitHub chính thức của Rufus (github.com/pbatard/rufus)?",
                    "Win11 Builder", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            busy = true;
            cancel = false;
            SetUiBusy(true, false);
            tabs.SelectedTab = tabLog;
            new Thread(() =>
            {
                string path = null;
                try { path = DownloadRufus(); }
                catch (Exception ex) { Log("Không tải được Rufus: " + ex.Message + " — tải tay ở rufus.ie rồi chép rufus.exe cạnh Win11Builder.exe.", Color.Red); }
                UI(() => { busy = false; SetUiBusy(false, false); if (path != null) LaunchRufus(path, iso); });
            }) { IsBackground = true }.Start();
        }

        // ---------- Rufus & Windows ADK ----------
        const string AdkUrl = "https://go.microsoft.com/fwlink/?linkid=2289980";   // Windows ADK 10.1.26100.x (bản chính cho Win 10/11 x64)
        Label lblRufus;
        Button btnRufusDl, btnAdk;

        void UpdateRufusLabel()
        {
            if (lblRufus == null) return;
            string r = FindRufus();
            string v = cfg.Get("rufus_ver");
            lblRufus.Text = r != null ? "Rufus: " + (v != "" ? v + " · " : "") + r : "Rufus: chưa có";
            btnRufusDl.Text = r != null ? "Tải lại Rufus mới nhất" : "Tải Rufus mới nhất";
        }

        void RufusDownloadOnly()
        {
            if (busy) return;
            busy = true;
            SetUiBusy(true, false);
            btnRufusDl.Enabled = false;
            new Thread(() =>
            {
                try { DownloadRufus(); }
                catch (Exception ex) { Log("Không tải được Rufus: " + ex.Message + " — tải tay ở rufus.ie rồi chép rufus.exe cạnh Win11Builder.exe.", Color.Red); UI(() => tabs.SelectedTab = tabLog); }
                UI(() => { busy = false; SetUiBusy(false, false); btnRufusDl.Enabled = true; UpdateRufusLabel(); });
            }) { IsBackground = true }.Start();
        }

        void InstallAdk()
        {
            if (busy) return;
            if (FindOscdimg() != null) { UpdateIsoToolLabel(); return; }
            if (MessageBox.Show(this,
                    "Tải và cài Windows ADK (chỉ phần Deployment Tools, khoảng 100 MB) từ Microsoft?\n\n" +
                    "Có ADK thì tool dùng oscdimg để tạo ISO: nhanh và chuẩn hơn IMAPI2.\nMáy cần có mạng, mất vài phút.",
                    "Windows ADK", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            busy = true;
            SetUiBusy(true, false);
            btnAdk.Enabled = false;
            tabs.SelectedTab = tabLog;
            new Thread(() =>
            {
                try
                {
                    Log("■ Tải Windows ADK từ Microsoft...", Accent, true);
                    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                    string dir = Path.Combine(Path.GetTempPath(), "W11B_ADK");
                    Directory.CreateDirectory(dir);
                    string setup = Path.Combine(dir, "adksetup.exe");
                    using (var wc = new WebClient())
                    {
                        wc.Headers[HttpRequestHeader.UserAgent] = "Win11Builder";
                        wc.DownloadFile(AdkUrl, setup);
                    }
                    Log("Đang cài Deployment Tools (tự tải thêm khoảng 100 MB, vài phút — đừng tắt tool)...");
                    var psi = new ProcessStartInfo(setup, "/quiet /norestart /ceip off /features OptionId.DeploymentTools /log \"" + Path.Combine(dir, "adk.log") + "\"")
                    { UseShellExecute = false, CreateNoWindow = true };
                    using (var p = Process.Start(psi))
                    {
                        while (!p.WaitForExit(15000)) Log("   ... vẫn đang cài ADK", Color.DimGray);
                        Log("adksetup kết thúc, mã " + p.ExitCode + (p.ExitCode == 0 || p.ExitCode == 3010 ? "" : " (lỗi — xem " + Path.Combine(dir, "adk.log") + ")"),
                            p.ExitCode == 0 || p.ExitCode == 3010 ? Color.DarkGreen : Color.Red);
                    }
                    string osc = FindOscdimg();
                    if (osc != null) { Log("Đã có oscdimg: " + osc, Color.DarkGreen); UI(() => { cfg.Set("oscdimg", osc); cfg.Save(); }); }
                    else Log("Chưa thấy oscdimg.exe sau khi cài ADK. Có thể cài tay: " + AdkUrl, Color.Red);
                }
                catch (Exception ex) { Log("Không cài được ADK: " + ex.Message + " — tải tay ở " + AdkUrl, Color.Red); }
                UI(() => { busy = false; SetUiBusy(false, false); btnAdk.Enabled = true; UpdateIsoToolLabel(); });
            }) { IsBackground = true }.Start();
        }

        string DownloadRufus()
        {
            Log("■ Tải Rufus portable mới nhất từ GitHub...", Accent, true);
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "Win11Builder";
                var rel = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(wc.DownloadString(RufusApi));
                object ao;
                var assets = rel.TryGetValue("assets", out ao) ? ao as System.Collections.IEnumerable : null;
                string url = null, name = null;
                foreach (var pat in new[] { @"^rufus-[\d.]+p\.exe$", @"^rufus-[\d.]+\.exe$" })
                {
                    if (assets == null || url != null) break;
                    foreach (var o in assets)
                    {
                        var a = o as IDictionary<string, object>;
                        if (a == null || !a.ContainsKey("name") || !a.ContainsKey("browser_download_url")) continue;
                        string n = Convert.ToString(a["name"]);
                        if (Regex.IsMatch(n, pat, RegexOptions.IgnoreCase)) { name = n; url = Convert.ToString(a["browser_download_url"]); break; }
                    }
                }
                if (url == null) throw new Exception("không thấy file rufus-x.xxp.exe trong bản phát hành mới nhất");
                object tg;
                string rver = rel.TryGetValue("tag_name", out tg) ? Convert.ToString(tg) : "";
                string dir = Config.AppDir;   // đặt rufus.exe ngay cạnh Win11Builder.exe
                try
                {
                    Directory.CreateDirectory(dir);
                    string probe = Path.Combine(dir, ".w11b");
                    File.WriteAllText(probe, "");
                    File.Delete(probe);
                }
                catch
                {
                    dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Win11Builder");
                    Directory.CreateDirectory(dir);
                }
                string dst = Path.Combine(dir, "rufus.exe"), tmp = dst + ".part";
                wc.DownloadFile(url, tmp);
                if (new FileInfo(tmp).Length < 500000) { File.Delete(tmp); throw new Exception("file tải về không hợp lệ"); }
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(tmp, dst);
                Log("Đã tải " + name + " → " + dst, Color.DarkGreen);
                UI(() => { cfg.Set("rufus", dst); cfg.Set("rufus_ver", rver); cfg.Save(); UpdateRufusLabel(); });
                return dst;
            }
        }

        void LaunchRufus(string rufus, string iso)
        {
            try
            {
                var psi = new ProcessStartInfo(rufus) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(rufus) };
                if (iso != null) psi.Arguments = "-i \"" + iso + "\"";
                Process.Start(psi);
                Log("Đã mở Rufus" + (iso != null ? " với " + Path.GetFileName(iso) : "") + ". Chọn USB rồi bấm START.", Color.DarkGreen);
                Log("   Nếu Rufus hiện bảng \"Windows User Experience\" (tùy chỉnh cài Windows): bỏ tick hết để giữ autounattend.xml của Win11 Builder.", Color.DarkOrange);
            }
            catch (Exception ex) { Log("Không mở được Rufus: " + ex.Message, Color.Red); }
        }

        // ---------- driver ----------
        int PrepareDriver(string src, string dest, bool isRst)
        {
            Directory.CreateDirectory(dest);
            if (Directory.Exists(src)) CopyTree(src, dest, false);
            else
            {
                string ext = Path.GetExtension(src).ToLowerInvariant();
                if (ext == ".zip") ZipFile.ExtractToDirectory(src, dest);
                else if (ext == ".exe")
                {
                    if (!isRst) throw new Exception("Driver phải là file .zip hoặc thư mục: " + src);
                    ExtractSetupRst(src, dest);
                }
                else throw new Exception("Không hỗ trợ loại file: " + src);
            }

            if (CountInf(dest) == 0)
            {
                // zip lồng zip, hoặc zip chứa SetupRST.exe
                foreach (var z in Directory.GetFiles(dest, "*.zip", SearchOption.AllDirectories))
                    try { ZipFile.ExtractToDirectory(z, Path.Combine(Path.GetDirectoryName(z), Path.GetFileNameWithoutExtension(z))); } catch { }
                if (isRst && CountInf(dest) == 0)
                    foreach (var exe in Directory.GetFiles(dest, "Setup*.exe", SearchOption.AllDirectories))
                        ExtractSetupRst(exe, Path.Combine(dest, "x_" + Path.GetFileNameWithoutExtension(exe)));
            }
            int n = CountInf(dest);
            if (n == 0) throw new Exception("Không tìm thấy file .inf trong: " + src + "\nHãy giải nén driver thủ công rồi chọn thư mục.");
            return n;
        }

        void ExtractSetupRst(string exe, string dest)
        {
            Directory.CreateDirectory(dest);
            Log("   Giải nén " + Path.GetFileName(exe) + " -extractdrivers ...");
            Run(exe, "-extractdrivers " + Q(dest), null, null, 180000);
        }

        static int CountInf(string dir)
        {
            try { return Directory.GetFiles(dir, "*.inf", SearchOption.AllDirectories).Length; } catch { return 0; }
        }

        // ---------- ISO mount ----------
        string MountIso(string iso, out string label)
        {
            string p = Path.GetFullPath(iso).Replace("'", "''");
            string ps =
                "$ErrorActionPreference='Stop'; $p='" + p + "';" +
                "$i=Get-DiskImage -ImagePath $p; if(-not $i.Attached){ $null=Mount-DiskImage -ImagePath $p }" +
                "$v=$null; for($k=0; $k -lt 40; $k++){ $v=Get-DiskImage -ImagePath $p | Get-Volume | Select-Object -First 1; if($v -and $v.DriveLetter){break}; Start-Sleep -Milliseconds 500 }" +
                "Write-Output ('DL=' + $v.DriveLetter); Write-Output ('LB=' + $v.FileSystemLabel)";
            var cap = new StringBuilder();
            Log("Mount ISO: " + Path.GetFileName(iso));
            Run(PowerShell, "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(ps)), null, cap, 120000, true);
            string outp = cap.ToString();
            var m = Regex.Match(outp, @"DL=([A-Za-z])");
            if (!m.Success) throw new Exception("Không mount được ISO. " + outp.Trim());
            var mb = Regex.Match(outp, @"LB=(.*)");
            label = mb.Success ? mb.Groups[1].Value.Trim() : "";
            return m.Groups[1].Value.ToUpperInvariant();
        }

        void DismountIso(string iso)
        {
            string p = Path.GetFullPath(iso).Replace("'", "''");
            string ps = "Dismount-DiskImage -ImagePath '" + p + "' | Out-Null";
            Run(PowerShell, "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(ps)), null, null, 60000, true, true);
        }

        static string FindInstallImage(string sources, out bool esd)
        {
            string wim = Path.Combine(sources, "install.wim"), e = Path.Combine(sources, "install.esd");
            if (File.Exists(wim)) { esd = false; return wim; }
            if (File.Exists(e)) { esd = true; return e; }
            if (File.Exists(Path.Combine(sources, "install.swm"))) throw new Exception("ISO dùng install.swm (đã chia nhỏ) — chưa hỗ trợ. Hãy dùng ISO gốc của Microsoft.");
            throw new Exception("Không tìm thấy sources\\install.wim / install.esd — đây có phải ISO cài Windows?");
        }

        List<string> EditionNames()
        {
            var sel = clbEd.CheckedItems.Cast<WimImage>().Select(w => w.Name).ToList();
            return sel.Count > 0 ? sel : edList.Select(w => w.Name).ToList();
        }

        string GetBuild(string wim, int index, out string lang)
        {
            var cap = new StringBuilder();
            Run(Dism, "/English /Get-WimInfo /WimFile:" + Q(wim) + " /Index:" + index, null, cap, -1, true);
            var lm = Regex.Match(cap.ToString(), @"([a-z]{2,3}-[A-Za-z]{2,4})\s*\(Default\)");
            lang = lm.Success ? lm.Groups[1].Value : "";
            var v = Regex.Match(cap.ToString(), @"Version\s*:\s*([\d.]+)");
            var sp = Regex.Match(cap.ToString(), @"ServicePack Build\s*:\s*(\d+)");
            if (!v.Success) return "";
            return v.Groups[1].Value + (sp.Success ? "." + sp.Groups[1].Value : "");
        }

        List<WimImage> GetWimInfo(string wim)
        {
            var cap = new StringBuilder();
            int code = Run(Dism, "/English /Get-WimInfo /WimFile:" + Q(wim), null, cap, -1, true);
            var list = new List<WimImage>();
            WimImage cur = null;
            foreach (var line in cap.ToString().Split('\n'))
            {
                var m = Regex.Match(line, @"^\s*Index\s*:\s*(\d+)");
                if (m.Success) { cur = new WimImage { Index = int.Parse(m.Groups[1].Value) }; list.Add(cur); continue; }
                m = Regex.Match(line, @"^\s*Name\s*:\s*(.+?)\s*$");
                if (m.Success && cur != null) cur.Name = m.Groups[1].Value;
            }
            if (list.Count == 0) throw new Exception("Không đọc được " + Path.GetFileName(wim) + " (DISM mã " + code + ").");
            return list;
        }

        // ---------- copy ----------
        void CopyTree(string src, string dst, bool progress)
        {
            src = src.TrimEnd('\\') + "\\";
            var files = Directory.GetFiles(src, "*", SearchOption.AllDirectories);
            long total = 0, done = 0;
            foreach (var f in files) total += new FileInfo(f).Length;
            byte[] buf = new byte[4 << 20];
            foreach (var f in files)
            {
                CheckCancel();
                string rel = f.Substring(src.Length);
                string to = Path.Combine(dst, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                using (var a = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                using (var b = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                {
                    int n;
                    while ((n = a.Read(buf, 0, buf.Length)) > 0)
                    {
                        b.Write(buf, 0, n);
                        done += n;
                        if (progress && total > 0) Sub((double)done / total);
                        if (cancel) break;
                    }
                }
                File.SetAttributes(to, FileAttributes.Normal);
            }
            CheckCancel();
        }

        void ForceDelete(string dir)
        {
            for (int t = 0; t < 3; t++)
            {
                try
                {
                    if (!Directory.Exists(dir)) return;
                    foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                        try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                    Directory.Delete(dir, true);
                    return;
                }
                catch (Exception ex)
                {
                    if (t == 2) Log("Không xóa được " + dir + ": " + ex.Message, Color.DarkOrange);
                    Thread.Sleep(1500);
                }
            }
        }

        // ---------- tạo ISO ----------
        string FindOscdimg()
        {
            var c = new List<string>
            {
                cfg.Get("oscdimg"),
                Path.Combine(Config.AppDir, "oscdimg.exe"),
                Path.Combine(Config.AppDir, "tools", "oscdimg.exe")
            };
            foreach (var pf in new[] {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
                foreach (var arch in new[] { "amd64", "x86", "arm64" })
                    c.Add(Path.Combine(pf, @"Windows Kits\10\Assessment and Deployment Kit\Deployment Tools", arch, @"Oscdimg\oscdimg.exe"));
            return c.FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));
        }

        static string CleanLabel(string label)
        {
            string l = Regex.Replace((label ?? "").ToUpperInvariant(), @"[^A-Z0-9_]", "_");
            if (l.Trim('_') == "") l = "W11_RST_WIFI";
            return l.Length > 32 ? l.Substring(0, 32) : l;
        }

        void MakeIso(string dir, string outPath, string label)
        {
            label = CleanLabel(label);
            string etfs = Path.Combine(dir, @"boot\etfsboot.com");
            string efi = Path.Combine(dir, @"efi\microsoft\boot\efisys.bin");
            if (!File.Exists(efi) && !File.Exists(etfs)) throw new Exception("Không thấy file boot (etfsboot.com / efisys.bin) trong ISO.");

            string osc = FindOscdimg();
            if (osc != null)
            {
                Log("Dùng oscdimg: " + osc);
                string bootdata;
                if (File.Exists(etfs) && File.Exists(efi)) bootdata = "2#p0,e,b" + Q(etfs) + "#pEF,e,b" + Q(efi);
                else if (File.Exists(efi)) bootdata = "1#pEF,e,b" + Q(efi);
                else bootdata = "1#p0,e,b" + Q(etfs);
                int code = Run(osc, "-m -o -u2 -udfver102 -l" + label + " -bootdata:" + bootdata + " " + Q(dir) + " " + Q(outPath), p => Sub(p / 100.0));
                if (code != 0 || !File.Exists(outPath)) throw new Exception("oscdimg lỗi (mã " + code + ").");
                return;
            }

            Log("Không có oscdimg (Windows ADK) → dùng IMAPI2 có sẵn của Windows.");
            try { ImapiIso(dir, outPath, label, etfs, efi); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                throw new Exception("Tạo ISO bằng IMAPI2 thất bại: " + ex.Message +
                    "\nCách xử lý: cài Windows ADK (chỉ cần Deployment Tools) hoặc chép oscdimg.exe cạnh Win11Builder.exe rồi chạy lại," +
                    " hoặc dùng Rufus ghi thẳng thư mục ISO tạm ra USB.");
            }
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        static extern void SHCreateStreamOnFileEx(string pszFile, uint grfMode, uint dwAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool fCreate, IStream pstmTemplate, out IStream ppstm);

        void ImapiIso(string dir, string outPath, string label, string etfs, string efi)
        {
            dynamic fsi = Activator.CreateInstance(Type.GetTypeFromProgID("IMAPI2FS.MsftFileSystemImage"));
            fsi.ChooseImageDefaultsForMediaType(18); // BD-R: đủ chỗ cho ISO > 4.7GB
            fsi.FileSystemsToCreate = 4;             // UDF (hỗ trợ file > 4GB)
            fsi.UDFRevision = 0x102;
            fsi.VolumeName = label;

            var boots = new List<object>();
            if (File.Exists(etfs)) boots.Add(MakeBoot(etfs, 0));
            if (File.Exists(efi)) boots.Add(MakeBoot(efi, 0xEF));
            if (boots.Count == 1) fsi.BootImageOptions = boots[0];
            else fsi.BootImageOptionsArray = boots.ToArray();

            Log("IMAPI2: đang quét file...");
            fsi.Root.AddTree(dir, false);
            CheckCancel();
            Log("IMAPI2: đang ghi ISO...");
            dynamic res = fsi.CreateResultImage();
            IStream img = (IStream)res.ImageStream;
            long total = (long)(int)res.TotalBlocks * (int)res.BlockSize;
            long done = 0;
            byte[] buf = new byte[4 << 20];
            IntPtr pRead = Marshal.AllocHGlobal(4);
            try
            {
                using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                {
                    while (true)
                    {
                        CheckCancel();
                        img.Read(buf, buf.Length, pRead);
                        int n = Marshal.ReadInt32(pRead);
                        if (n <= 0) break;
                        fs.Write(buf, 0, n);
                        done += n;
                        if (total > 0) Sub((double)done / total);
                    }
                }
            }
            finally { Marshal.FreeHGlobal(pRead); }
            if (cancel) { try { File.Delete(outPath); } catch { } CheckCancel(); }
        }

        static object MakeBoot(string file, int platform)
        {
            dynamic b = Activator.CreateInstance(Type.GetTypeFromProgID("IMAPI2FS.BootOptions"));
            IStream s;
            SHCreateStreamOnFileEx(file, 0x20 /*STGM_READ | STGM_SHARE_DENY_WRITE*/, 0, false, null, out s);
            b.AssignBootImage(s);
            b.Manufacturer = "Microsoft";
            b.PlatformId = platform;
            b.Emulation = 0;
            return b;
        }

        // ---------- chạy tiến trình ----------
        static string Dism { get { return Path.Combine(Environment.SystemDirectory, "dism.exe"); } }
        static string PowerShell { get { return Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"); } }
        static string Q(string s) { return "\"" + s.TrimEnd('\\') + "\""; }
        static readonly Regex PctRx = new Regex(@"(\d+(?:\.\d+)?)\s*%");

        void CheckCancel() { if (cancel) throw new OperationCanceledException(); }

        int Run(string exe, string args, Action<double> onPct, StringBuilder cap = null, int timeoutMs = -1, bool quiet = false, bool ignoreCancel = false)
        {
            if (!ignoreCancel) CheckCancel();
            if (!quiet) Log("> " + Path.GetFileName(exe) + " " + args, Color.Gray);
            int oem = 437;
            try { oem = CultureInfo.CurrentCulture.TextInfo.OEMCodePage; } catch { }
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.GetEncoding(oem), StandardErrorEncoding = Encoding.GetEncoding(oem),
                WorkingDirectory = Path.GetDirectoryName(exe)
            };
            var p = new Process { StartInfo = psi };
            try { p.Start(); }
            catch (Exception ex) { throw new Exception("Không chạy được " + exe + ": " + ex.Message); }
            curProc = p;
            var t1 = new Thread(() => Pump(p.StandardOutput, onPct, cap, quiet)) { IsBackground = true };
            var t2 = new Thread(() => Pump(p.StandardError, onPct, cap, quiet)) { IsBackground = true };
            t1.Start();
            t2.Start();
            if (timeoutMs > 0 && !p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                Log("   Hết thời gian chờ: " + Path.GetFileName(exe), Color.DarkOrange);
            }
            p.WaitForExit();
            t1.Join(5000);
            t2.Join(5000);
            curProc = null;
            int code = -1;
            try { code = p.ExitCode; } catch { }
            if (!ignoreCancel) CheckCancel();
            return code;
        }

        void Pump(StreamReader r, Action<double> onPct, StringBuilder cap, bool quiet)
        {
            var sb = new StringBuilder();
            try
            {
                int c;
                while ((c = r.Read()) >= 0)
                {
                    if (c == '\r' || c == '\n') { if (sb.Length > 0) { HandleLine(sb.ToString(), onPct, cap, quiet); sb.Clear(); } }
                    else sb.Append((char)c);
                }
                if (sb.Length > 0) HandleLine(sb.ToString(), onPct, cap, quiet);
            }
            catch { }
        }

        void HandleLine(string line, Action<double> onPct, StringBuilder cap, bool quiet)
        {
            if (cap != null) lock (cap) cap.AppendLine(line);
            string t = line.Trim();
            if (t.Length == 0) return;
            var m = PctRx.Match(t);
            if (m.Success && (t.StartsWith("[") || t.IndexOf("complete", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                double v;
                if (onPct != null && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) onPct(v);
                return;
            }
            if (!quiet && !t.StartsWith("Deployment Image Servicing") && !t.StartsWith("Version:")) Log("  " + t, Color.DimGray);
        }

        // ---------- log / UI ----------
        void UI(Action a)
        {
            try
            {
                if (IsDisposed) return;
                if (InvokeRequired) BeginInvoke(a); else a();
            }
            catch { }
        }

        void Log(string s, Color? color = null, bool bold = false)
        {
            try { File.AppendAllText(logFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + s + Environment.NewLine, Encoding.UTF8); } catch { }
            UI(() =>
            {
                rtLog.SelectionStart = rtLog.TextLength;
                rtLog.SelectionLength = 0;
                rtLog.SelectionColor = color ?? Color.Black;
                rtLog.SelectionFont = bold ? new Font(rtLog.Font, FontStyle.Bold) : rtLog.Font;
                rtLog.AppendText(s + "\n");
                rtLog.ScrollToCaret();
            });
        }
    }
}
