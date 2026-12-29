// SlideDock v4 - dock rounded yang sepenuhnya menggantikan taskbar Windows.
// Compiler: C# 5 bawaan .NET Framework 4.8 (tanpa SDK tambahan).
using System;
using System.Collections.Generic;
using System.Data.OleDb;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WF = System.Windows.Forms;
using DR = System.Drawing;

// target .NET 4.8 agar WPF memakai skala per-monitor (tajam di monitor 125% maupun 100%)
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace SlideDock
{
    // ================= data =================
    class WinInfo { public IntPtr H; public string Title; public string Exe; public uint Pid; public string Cls; public string Aumid; }

    class DockItem
    {
        public string Key;
        public string Name;
        public string Exe;
        public string Lnk;
        public string Aumid;
        public bool Pinned;
        public IntPtr IconWin;
        public bool Active;
        public List<IntPtr> Wins = new List<IntPtr>();
    }

    class AppEntry { public string Name; public string Target; public bool Desktop; }

    class PinItem { public string Target; public string Name; }

    static class Store
    {
        public static readonly string Dir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SlideDock");
        static readonly string HiddenFile = System.IO.Path.Combine(Dir, "hidden.txt");

        public static string[] DesktopDirs()
        {
            return new string[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
            };
        }

        public static string PinnedDir()
        {
            return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
        }

        public static HashSet<string> Hidden()
        {
            HashSet<string> h = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(HiddenFile))
                foreach (string l in File.ReadAllLines(HiddenFile)) if (l.Trim().Length > 0) h.Add(l.Trim());
            return h;
        }

        public static void Hide(string target)
        {
            Directory.CreateDirectory(Dir);
            File.AppendAllText(HiddenFile, target + Environment.NewLine);
        }
    }

    // ----- identitas app: versi (dari file VERSION saat build) & mode Microsoft Store -----
    static class AppInfo
    {
        public const string Repo = "hubble99/slidedock-windows";
        public static readonly Version Ver = Norm(typeof(AppInfo).Assembly.GetName().Version);
        public static string Version { get { return Ver.ToString(3); } }
        public static string ReleasesPage { get { return "https://github.com/" + Repo + "/releases"; } }

        public static Version Norm(Version v) { return new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build)); }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetCurrentPackageFullName(ref int len, StringBuilder name);
        static bool? packaged;

        // dipasang dari Microsoft Store (MSIX): update diurus Store, mulai bersama Windows lewat StartupTask
        public static bool Packaged
        {
            get
            {
                if (packaged == null)
                {
                    try { int len = 0; packaged = GetCurrentPackageFullName(ref len, null) != 15700; }   // 15700 = bukan paket
                    catch { packaged = false; }
                }
                return packaged.Value;
            }
        }
    }

    // ----- update otomatis dari GitHub Releases (versi biasa, bukan versi Store) -----
    class UpdateInfo { public Version Ver; public string Tag, Page, ExeUrl, ShaUrl; public List<string> Notes = new List<string>(); }

    static class Updater
    {
        public static UpdateInfo Available;              // null = sudah versi terbaru / belum dicek
        public static bool Busy, Checking;
        public static DateTime LastCheck = DateTime.MinValue;
        public static string LastError;
        public static Action Changed;                    // dipanggil di thread UI setiap status berubah
        public static bool AutoCheck { get { return Prefs.Get("autoupdate", 1) != 0; } set { Prefs.Set("autoupdate", value ? 1 : 0); } }
        public static bool Enabled { get { return !AppInfo.Packaged; } }

        static WebClient Client()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            WebClient wc = new WebClient();
            wc.Headers[HttpRequestHeader.UserAgent] = "SlideDock/" + AppInfo.Version;
            return wc;
        }

        static UpdateInfo Fetch()
        {
            string json;
            using (WebClient wc = Client())
            {
                wc.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
                wc.Encoding = Encoding.UTF8;
                json = wc.DownloadString("https://api.github.com/repos/" + AppInfo.Repo + "/releases/latest");
            }
            System.Web.Script.Serialization.JavaScriptSerializer js = new System.Web.Script.Serialization.JavaScriptSerializer();
            js.MaxJsonLength = 20000000;
            Dictionary<string, object> d = js.Deserialize<Dictionary<string, object>>(json);
            string tag = d.ContainsKey("tag_name") ? d["tag_name"] as string : null;
            Version v;
            if (tag == null || !System.Version.TryParse(tag.TrimStart('v', 'V'), out v)) return null;
            UpdateInfo u = new UpdateInfo();
            u.Ver = AppInfo.Norm(v);
            u.Tag = tag;
            u.Page = d.ContainsKey("html_url") ? d["html_url"] as string : AppInfo.ReleasesPage;
            u.Notes = Summary(d.ContainsKey("body") ? d["body"] as string : null);
            System.Collections.IEnumerable assets = d.ContainsKey("assets") ? d["assets"] as System.Collections.IEnumerable : null;
            if (assets != null)
                foreach (object o in assets)
                {
                    Dictionary<string, object> a = o as Dictionary<string, object>;
                    if (a == null) continue;
                    string name = a["name"] as string, url = a["browser_download_url"] as string;
                    if (name == "SlideDock.exe") u.ExeUrl = url;
                    else if (name == "SlideDock.exe.sha256") u.ShaUrl = url;
                }
            return u;
        }

        // ringkasan rilis: butir "- ..." dari catatan rilis (ditulis CI dari pesan commit rilis), tanpa format Markdown
        static List<string> Summary(string body)
        {
            List<string> l = new List<string>();
            if (string.IsNullOrEmpty(body)) return l;
            foreach (string raw in body.Replace("\r", "").Split('\n'))
            {
                if (raw.StartsWith("- ")) l.Add(raw.Substring(2).Trim());
                else if (l.Count > 0 && raw.StartsWith("  ") && raw.Trim().Length > 0) l[l.Count - 1] += " " + raw.Trim();
                else if (l.Count > 0 && raw.Trim().Length == 0) break;     // butir berikutnya = bagian lain (daftar otomatis GitHub)
            }
            for (int i = 0; i < l.Count; i++)
            {
                string t = Regex.Replace(l[i], @"\[([^\]]+)\]\([^)]*\)", "$1");
                l[i] = t.Replace("**", "").Replace("`", "");
            }
            return l.Take(8).ToList();
        }

        // cek rilis terbaru di thread latar; done(pesan) di thread UI (pesan null = berhasil)
        public static void Check(Dispatcher ui, Action<string> done)
        {
            if (!Enabled || Checking) return;
            Checking = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                UpdateInfo u = null;
                string err = null;
                try { u = Fetch(); } catch (Exception ex) { err = ex.Message; }
                ui.BeginInvoke(new Action(delegate
                {
                    Checking = false;
                    LastCheck = DateTime.Now;
                    LastError = err;
                    if (err == null) Available = u != null && u.ExeUrl != null && u.Ver > AppInfo.Ver ? u : null;
                    if (Changed != null) Changed();
                    if (done != null) done(err);
                }));
            });
        }

        // unduh versi baru, cek sidik jari SHA-256, lalu tukar file .exe. File .exe yang sedang berjalan boleh
        // diganti namanya di Windows: SlideDock.exe -> SlideDock.exe.old, file baru -> SlideDock.exe, lalu restart.
        public static void Install(Dispatcher ui, Action restart, Action<string> fail)
        {
            UpdateInfo u = Available;
            if (u == null || Busy) return;
            Busy = true;
            if (Changed != null) Changed();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                string fresh = exe + ".new", old = exe + ".old";
                string err = null;
                try
                {
                    using (WebClient wc = Client()) wc.DownloadFile(u.ExeUrl, fresh);
                    byte[] data = File.ReadAllBytes(fresh);
                    if (data.Length < 100000 || data[0] != 'M' || data[1] != 'Z') throw new Exception("The downloaded file is not a valid app.");
                    if (u.ShaUrl != null)
                    {
                        string expect;
                        using (WebClient wc = Client()) expect = wc.DownloadString(u.ShaUrl).Trim().Split(' ', '\t', '\r', '\n')[0];
                        string got;
                        using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                            got = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
                        if (!string.Equals(expect, got, StringComparison.OrdinalIgnoreCase)) throw new Exception("The download was damaged (checksum mismatch).");
                    }
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(exe, old);
                    try { File.Move(fresh, exe); }
                    catch { File.Move(old, exe); throw; }            // gagal: kembalikan file lama
                }
                catch (UnauthorizedAccessException) { err = "SlideDock can't update itself in this folder."; }
                catch (Exception ex) { err = ex.Message; }
                if (err != null) { try { if (File.Exists(fresh)) File.Delete(fresh); } catch { } }
                ui.BeginInvoke(new Action(delegate
                {
                    Busy = false;
                    if (err == null) { restart(); return; }
                    if (Changed != null) Changed();
                    fail(err);
                }));
            });
        }

        // sisa update sebelumnya
        public static void Cleanup()
        {
            try
            {
                string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                if (File.Exists(exe + ".old")) File.Delete(exe + ".old");
                if (File.Exists(exe + ".new")) File.Delete(exe + ".new");
            }
            catch { }
        }
    }

    // versi Microsoft Store: "Start with Windows" memakai StartupTask milik paket (bukan Task Scheduler)
    static class PackagedStartup
    {
        const string Id = "SlideDockStartup";

        public static bool On()
        {
            try
            {
                global::Windows.ApplicationModel.StartupTask st = Notifs.Wait(global::Windows.ApplicationModel.StartupTask.GetAsync(Id));
                return st.State == global::Windows.ApplicationModel.StartupTaskState.Enabled
                    || st.State == global::Windows.ApplicationModel.StartupTaskState.EnabledByPolicy;
            }
            catch { return false; }
        }

        public static void Set(bool on)
        {
            try
            {
                global::Windows.ApplicationModel.StartupTask st = Notifs.Wait(global::Windows.ApplicationModel.StartupTask.GetAsync(Id));
                if (on) Notifs.Wait(st.RequestEnableAsync()); else st.Disable();
            }
            catch { }
        }
    }

    // pengaturan dock kecil-kecil (key=angka) di %APPDATA%\SlideDock\prefs.txt
    static class Prefs
    {
        static readonly string FileP = System.IO.Path.Combine(Store.Dir, "prefs.txt");
        static Dictionary<string, int> map;

        static void Load()
        {
            if (map != null) return;
            map = new Dictionary<string, int>();
            try
            {
                if (!File.Exists(FileP)) return;
                foreach (string l in File.ReadAllLines(FileP))
                {
                    int eq = l.IndexOf('=');
                    int v;
                    if (eq > 0 && int.TryParse(l.Substring(eq + 1).Trim(), out v)) map[l.Substring(0, eq).Trim()] = v;
                }
            }
            catch { }
        }

        public static int Get(string key, int def)
        {
            Load();
            int v;
            return map.TryGetValue(key, out v) ? v : def;
        }

        public static void Set(string key, int v)
        {
            Load();
            map[key] = v;
            try
            {
                Directory.CreateDirectory(Store.Dir);
                File.WriteAllLines(FileP, map.Select(kv => kv.Key + "=" + kv.Value).ToArray());
            }
            catch { }
        }

        // 0 = mati, 1 = halus, 2 = kuat
        public static int Magnify { get { return Get("magnify", 2); } set { Set("magnify", value); } }
        public static bool Notch { get { return Get("notch", 1) != 0; } set { Set("notch", value ? 1 : 0); } }
        // 0 = otomatis (menurut ukuran layar), 1 = kecil, 2 = sedang, 3 = besar
        public static int DockSize { get { return Get("docksize", 0); } set { Set("docksize", value); } }
        public static bool DockMove { get { return Get("dockmove", 0) != 0; } set { Set("dockmove", value ? 1 : 0); } }
        // panel Volume & Battery: true = Simple (tombol ikon + tooltip), false = Detailed (tombol berlabel)
        public static bool SimplePanels { get { return Get("simplepanels", 0) != 0; } set { Set("simplepanels", value ? 1 : 0); } }

        // ---- perilaku dock ----
        // 0 = Floating (melayang di atas app, bisa jadi notch), 1 = Fixed (memesan ruang layar seperti taskbar),
        // 2 = Auto-hide (sembunyi penuh, muncul saat kursor menyentuh tepi layar)
        public static int DockMode { get { return Get("dockmode", 0); } set { Set("dockmode", value); } }
        public static bool HideFullscreen { get { return Get("hidefullscreen", 1) != 0; } set { Set("hidefullscreen", value ? 1 : 0); } }
        // notch hanya dipakai di mode Floating
        public static bool NotchOn { get { return Notch && DockMode == 0; } }

        // ---- isi dock ----
        // 0 = pin & app terbuka, 1 = pin saja, 2 = app terbuka saja
        public static int ShowApps { get { return Get("showapps", 0); } set { Set("showapps", value); } }
        // 0 = app dari semua layar, 1 = hanya app yang jendelanya di layar dock ini
        public static int AppsFrom { get { return Get("appsfrom", 0); } set { Set("appsfrom", value); } }
        public static bool Shows(string part) { return Get("show." + part, part == "bin" ? 0 : 1) != 0; }
        public static void SetShows(string part, bool on) { Set("show." + part, on ? 1 : 0); }

        // ---- interaksi ----
        // 0 = bawa ke depan saja, 1 = bawa ke depan atau minimize (klik app yang sedang aktif)
        public static int ClickOpen { get { return Get("clickopen", 1); } set { Set("clickopen", value); } }
        // 0 = buka jendela baru, 1 = tutup, 2 = tidak ada
        public static int MiddleClick { get { return Get("middleclick", 2); } set { Set("middleclick", value); } }
        public static bool Previews { get { return Get("previews", 1) != 0; } set { Set("previews", value ? 1 : 0); } }

        // ---- tampilan kecil ----
        public static bool Clock12 { get { return Get("clock12", 0) != 0; } set { Set("clock12", value ? 1 : 0); } }
        public static bool ShowDate { get { return Get("showdate", 1) != 0; } set { Set("showdate", value ? 1 : 0); } }
        // tampilan jam di dock: 0 = jam & tanggal, 1 = jam saja, 2 = tanggal saja
        public static int DockClock
        {
            get
            {
                int v = Get("dockclock", -1);
                if (v >= 0 && v <= 2) return v;
                return ShowDate ? 0 : 1;
            }
            set { Set("dockclock", value); ShowDate = value != 1; }
        }
        public static bool BatteryPct { get { return Get("batterypct", 1) != 0; } set { Set("batterypct", value ? 1 : 0); } }
        // penanda app terbuka: 0 = garis (aktif panjang), 1 = titik, 2 = tidak ada
        public static int Indicator { get { return Get("indicator", 0); } set { Set("indicator", value); } }

        // ---- widget jam terpisah (mini pill) ----
        public static bool ClockOn { get { return Get("clockon", 0) != 0; } set { Set("clockon", value ? 1 : 0); } }
        // 0 = mengambang bebas, 1 = nempel di tepi atas (bisa digeser horizontal)
        public static int ClockPlace { get { return Get("clockplace", 0); } set { Set("clockplace", value); } }
        // 0 = always on top, 1 = behind windows (layer desktop)
        public static int ClockLayer { get { return Get("clocklayer", 0); } set { Set("clocklayer", value); } }
        // 0 = Space Grotesk, 1 = Doto (Smoked OLED), 2 = Fraunces
        public static int ClockFont
        {
            get { int v = Get("clockfont", 0); return v >= 0 && v <= 2 ? v : 0; }
            set { Set("clockfont", value >= 0 && value <= 2 ? value : 0); }
        }
        public static int ClockFloatX { get { return Get("clockfx", int.MinValue); } set { Set("clockfx", value); } }
        public static int ClockFloatY { get { return Get("clockfy", int.MinValue); } set { Set("clockfy", value); } }
        public static int ClockTopX { get { return Get("clocktx", int.MinValue); } set { Set("clocktx", value); } }
    }

    static class Launcher
    {
        public static void Open(string target)
        {
            try
            {
                if (target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                {
                    Process.Start("explorer.exe", target);
                    return;
                }
                ProcessStartInfo psi = new ProcessStartInfo(target);
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open:\n" + target + "\n\n" + ex.Message, "SlideDock");
            }
        }
    }

    // Daftar app: shortcut Desktop (langsung dari folder) + semua app terpasang (termasuk app Microsoft Store)
    static class Catalog
    {
        static List<AppEntry> all;
        static DateTime loadedAt = DateTime.MinValue;

        public static List<AppEntry> Desktop()
        {
            List<AppEntry> l = new List<AppEntry>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string d in Store.DesktopDirs())
            {
                if (!Directory.Exists(d)) continue;
                foreach (string f in Directory.GetFiles(d))
                {
                    string ext = System.IO.Path.GetExtension(f).ToLowerInvariant();
                    if (ext != ".lnk" && ext != ".url" && ext != ".appref-ms") continue;
                    string n = System.IO.Path.GetFileNameWithoutExtension(f);
                    if (!seen.Add(n)) continue;
                    AppEntry e = new AppEntry();
                    e.Name = n;
                    e.Target = f;
                    e.Desktop = true;
                    l.Add(e);
                }
            }
            return l.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        public static List<AppEntry> All()
        {
            if (all == null) Load();
            else if ((DateTime.Now - loadedAt).TotalSeconds > 120) LoadAsync(null);   // segarkan di latar, pakai daftar lama dulu
            return all;
        }

        public static bool Ready { get { return all != null; } }

        // memuat daftar app di thread latar (STA, untuk COM Shell). done dipanggil di thread UI.
        static bool loading;
        static readonly List<Action> waiters = new List<Action>();
        public static void LoadAsync(Action done)
        {
            System.Windows.Threading.Dispatcher ui = Application.Current != null ? Application.Current.Dispatcher : null;
            lock (waiters)
            {
                if (done != null) waiters.Add(done);
                if (loading) return;
                loading = true;
            }
            Thread t = new Thread(delegate()
            {
                try { Load(); } catch { }
                List<Action> l;
                lock (waiters) { loading = false; l = new List<Action>(waiters); waiters.Clear(); }
                if (ui != null) foreach (Action a in l) ui.BeginInvoke(a);
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
        }

        static void Load()
        {
            List<AppEntry> l = new List<AppEntry>();
            try
            {
                Type t = Type.GetTypeFromProgID("Shell.Application");
                object shell = Activator.CreateInstance(t);
                object folder = t.InvokeMember("NameSpace", System.Reflection.BindingFlags.InvokeMethod, null, shell, new object[] { "shell:AppsFolder" });
                object items = folder.GetType().InvokeMember("Items", System.Reflection.BindingFlags.InvokeMethod, null, folder, null);
                int count = (int)items.GetType().InvokeMember("Count", System.Reflection.BindingFlags.GetProperty, null, items, null);
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < count; i++)
                {
                    object it = items.GetType().InvokeMember("Item", System.Reflection.BindingFlags.InvokeMethod, null, items, new object[] { i });
                    if (it == null) continue;
                    string name = (string)it.GetType().InvokeMember("Name", System.Reflection.BindingFlags.GetProperty, null, it, null);
                    string path = (string)it.GetType().InvokeMember("Path", System.Reflection.BindingFlags.GetProperty, null, it, null);
                    if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(path)) continue;
                    if (name.StartsWith("Uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!seen.Add(name)) continue;
                    AppEntry e = new AppEntry();
                    e.Name = name;
                    e.Target = "shell:AppsFolder\\" + path;
                    l.Add(e);
                }
            }
            catch { }
            all = l.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            loadedAt = DateTime.Now;
        }
    }

    static class PinStore
    {
        static readonly string FileP = System.IO.Path.Combine(Store.Dir, "pins.txt");
        static List<PinItem> cache;
        static DateTime cacheStamp = DateTime.MinValue;

        public static List<PinItem> Load()
        {
            DateTime stamp = File.Exists(FileP) ? File.GetLastWriteTimeUtc(FileP) : DateTime.MinValue;
            if (cache != null && stamp == cacheStamp) return cache;
            cacheStamp = stamp;
            List<PinItem> l = new List<PinItem>();
            if (File.Exists(FileP))
            {
                foreach (string line in File.ReadAllLines(FileP))
                {
                    int i = line.IndexOf('|');
                    if (i <= 0) continue;
                    PinItem p = new PinItem();
                    p.Target = line.Substring(0, i);
                    p.Name = line.Substring(i + 1);
                    l.Add(p);
                }
            }
            else
            {
                l = Seed();
                Save(l);
            }
            cache = l;
            return l;
        }

        public static void Save(List<PinItem> l)
        {
            Directory.CreateDirectory(Store.Dir);
            File.WriteAllLines(FileP, l.Select(p => p.Target + "|" + p.Name).ToArray());
            cache = l;
            cacheStamp = File.GetLastWriteTimeUtc(FileP);
        }

        public static void Add(string target, string name)
        {
            List<PinItem> l = new List<PinItem>(Load());
            if (l.Any(p => string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase))) return;
            PinItem n = new PinItem();
            n.Target = target;
            n.Name = name;
            l.Add(n);
            Save(l);
        }

        // urutan baru dari dock (ikon pin digeser): pin yang tidak disebut tetap ikut, di belakang
        public static void Reorder(List<string> targets)
        {
            List<PinItem> l = Load();
            List<PinItem> n = new List<PinItem>();
            foreach (string t in targets)
            {
                PinItem p = l.FirstOrDefault(x => string.Equals(x.Target, t, StringComparison.OrdinalIgnoreCase));
                if (p != null && !n.Contains(p)) n.Add(p);
            }
            foreach (PinItem p in l) if (!n.Contains(p)) n.Add(p);
            if (n.SequenceEqual(l)) return;
            Save(n);
        }

        public static void Remove(string target)
        {
            Save(Load().Where(p => !string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase)).ToList());
        }

        // Pin yang menunjuk ke file yang sudah dihapus ikut dibuang
        public static void Prune()
        {
            List<PinItem> l = Load();
            List<PinItem> keep = l.Where(p => p.Target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
                                           || File.Exists(p.Target) || Directory.Exists(p.Target)).ToList();
            if (keep.Count != l.Count) Save(keep);
        }

        static List<PinItem> Seed()
        {
            List<PinItem> l = new List<PinItem>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string pd = Store.PinnedDir();
            if (Directory.Exists(pd))
            {
                foreach (string f in Directory.GetFiles(pd, "*.lnk"))
                {
                    PinItem p = new PinItem();
                    p.Target = f;
                    p.Name = System.IO.Path.GetFileNameWithoutExtension(f);
                    if (seen.Add(p.Target)) l.Add(p);
                }
            }
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband"))
                {
                    byte[] b = k == null ? null : k.GetValue("FavoritesResolve") as byte[];
                    if (b != null)
                    {
                        string s = Encoding.Unicode.GetString(b);
                        foreach (Match m in Regex.Matches(s, @"[A-Za-z0-9_.\-]+_[a-z0-9]{13}![A-Za-z0-9.]+"))
                        {
                            PinItem p = new PinItem();
                            p.Target = "shell:AppsFolder\\" + m.Value;
                            string nm = Icons.ShellName(p.Target);
                            p.Name = string.IsNullOrEmpty(nm) ? m.Value : nm;
                            if (seen.Add(p.Target)) l.Add(p);
                        }
                    }
                }
            }
            catch { }
            return l;
        }
    }

    // ================= native =================
    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public INPUTUNION u; }
    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

    delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
    delegate IntPtr LowLevelProc(int code, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential)]
    struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Sequential)]
    struct PROPVARIANT { public ushort vt; ushort r1, r2, r3; public IntPtr p; IntPtr p2; }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint c);
        [PreserveSig] int GetAt(uint i, out PROPERTYKEY k);
        [PreserveSig] int GetValue(ref PROPERTYKEY k, out PROPVARIANT v);
        [PreserveSig] int SetValue(ref PROPERTYKEY k, ref PROPVARIANT v);
        [PreserveSig] int Commit();
    }

    static class Native
    {
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_NOACTIVATE = 0x08000000;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_APPWINDOW = 0x00040000;
        public const int WM_HOTKEY = 0x0312;
        public const uint MOD_ALT = 0x1, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
        public const uint VK_SPACE = 0x20;

        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] public static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] public static extern IntPtr GetClassLongPtr(IntPtr h, int idx);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessage(string s);
        [DllImport("user32.dll")] public static extern IntPtr SetWindowsHookEx(int id, LowLevelProc cb, IntPtr mod, uint tid);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int val, int size);
        [DllImport("shell32.dll")] public static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA d);
        [DllImport("shell32.dll")] public static extern int SHQueryUserNotificationState(out int state);
        [DllImport("shell32.dll")] public static extern int SHGetSpecialFolderLocation(IntPtr h, int csidl, out IntPtr pidl);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int SHParseDisplayName(string name, IntPtr bc, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SHGetFileInfo(IntPtr pidl, uint attrs, ref SHFILEINFO fi, uint cb, uint flags);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int SHEmptyRecycleBin(IntPtr h, string root, uint flags);

        // ----- identitas app (AUMID) + nama -----
        [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);
        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT pv);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetApplicationUserModelId(IntPtr hProcess, ref uint len, StringBuilder sb);
        [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

        static readonly Dictionary<IntPtr, string> aumidCache = new Dictionary<IntPtr, string>();
        static readonly Dictionary<string, string> descCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static readonly Dictionary<IntPtr, DateTime> aumidMiss = new Dictionary<IntPtr, DateTime>();
        static readonly Dictionary<long, string> exeCache = new Dictionary<long, string>();

        public static string AumidOf(IntPtr h, uint pid)
        {
            string a;
            if (aumidCache.TryGetValue(h, out a)) return a;
            DateTime miss;
            if (aumidMiss.TryGetValue(h, out miss) && (DateTime.Now - miss).TotalSeconds < 10) return null;   // jangan tanya ulang tiap detik
            a = WindowAumid(h);
            if (string.IsNullOrEmpty(a)) a = ProcessAumid(pid);
            if (string.IsNullOrEmpty(a))
            {
                if (aumidMiss.Count > 500) aumidMiss.Clear();
                aumidMiss[h] = DateTime.Now;
                return null;
            }
            if (aumidCache.Count > 500) aumidCache.Clear();
            aumidCache[h] = a;
            return a;
        }

        // lokasi program per proses tidak berubah selama proses hidup: simpan sementara
        public static string ExeOfCached(uint pid, IntPtr h)
        {
            long k = ((long)pid << 32) ^ h.ToInt64();
            string e;
            if (exeCache.TryGetValue(k, out e)) return e;
            e = ExeOf(pid);
            if (exeCache.Count > 800) exeCache.Clear();
            exeCache[k] = e;
            return e;
        }

        static string WindowAumid(IntPtr h)
        {
            try
            {
                Guid iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
                IPropertyStore st;
                if (SHGetPropertyStoreForWindow(h, ref iid, out st) != 0 || st == null) return null;
                try
                {
                    PROPERTYKEY k = new PROPERTYKEY();
                    k.fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
                    k.pid = 5;
                    PROPVARIANT v;
                    if (st.GetValue(ref k, out v) != 0) return null;
                    string s = v.vt == 31 ? Marshal.PtrToStringUni(v.p) : null;
                    PropVariantClear(ref v);
                    return s;
                }
                finally { Marshal.ReleaseComObject(st); }
            }
            catch { return null; }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bc, int flags, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

        static readonly Dictionary<string, string> lnkAumidCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // ID app yang tersimpan di file shortcut (.lnk)
        public static string LnkAumid(string path)
        {
            string a;
            if (lnkAumidCache.TryGetValue(path, out a)) return a;
            a = null;
            try
            {
                Guid iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
                IPropertyStore st;
                if (SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, 0, ref iid, out st) == 0 && st != null)
                {
                    try
                    {
                        PROPERTYKEY k = new PROPERTYKEY();
                        k.fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
                        k.pid = 5;
                        PROPVARIANT v;
                        if (st.GetValue(ref k, out v) == 0)
                        {
                            if (v.vt == 31) a = Marshal.PtrToStringUni(v.p);
                            PropVariantClear(ref v);
                        }
                    }
                    finally { Marshal.ReleaseComObject(st); }
                }
            }
            catch { }
            if (string.IsNullOrEmpty(a)) a = null;
            lnkAumidCache[path] = a;
            return a;
        }

        static string ProcessAumid(uint pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                uint len = 512;
                StringBuilder sb = new StringBuilder((int)len);
                return GetApplicationUserModelId(h, ref len, sb) == 0 ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        // ID app dari daftar "Semua app" kadang berupa path: "{GUID-folder}\Vendor\app.exe"
        public static string ExpandAppPath(string id)
        {
            try
            {
                Match m = Regex.Match(id, @"^\{([0-9A-Fa-f\-]{36})\}\\(.+)$");
                if (m.Success)
                {
                    Guid g = new Guid(m.Groups[1].Value);
                    IntPtr p;
                    if (SHGetKnownFolderPath(ref g, 0, IntPtr.Zero, out p) == 0)
                    {
                        string root = Marshal.PtrToStringUni(p);
                        Marshal.FreeCoTaskMem(p);
                        string full = System.IO.Path.Combine(root, m.Groups[2].Value);
                        if (File.Exists(full)) return full;
                    }
                    return null;
                }
                if (id.Length > 3 && id[1] == ':' && File.Exists(id)) return id;
            }
            catch { }
            return null;
        }

        static readonly Dictionary<string, string> appExeCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // program (.exe) di balik ID app dari Start. ID app desktop sering berupa nama (mis. "Chrome",
        // "Microsoft.Office.EXCEL.EXE.15", "Microsoft.AutoGenerated.{...}"), bukan path: Windows menyimpan
        // tujuan shortcut-nya sebagai System.Link.TargetParsingPath. Tanpa ini jendela app tersebut tidak
        // dikenali sebagai milik pin-nya dan ikonnya muncul dua kali di dock.
        public static string AppExe(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            string r;
            if (appExeCache.TryGetValue(id, out r)) return r;
            r = ExpandAppPath(id);
            if (r == null && id.IndexOf('!') < 0)                     // app Store dikenali lewat ID-nya
            {
                try
                {
                    Guid iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
                    IPropertyStore st;
                    if (SHGetPropertyStoreFromParsingName("shell:AppsFolder\\" + id, IntPtr.Zero, 0, ref iid, out st) == 0 && st != null)
                    {
                        try
                        {
                            PROPERTYKEY k = new PROPERTYKEY();
                            k.fmtid = new Guid("B9B4B3FC-2B51-4A42-B5D8-324146AFCF25");
                            k.pid = 2;
                            PROPVARIANT v;
                            if (st.GetValue(ref k, out v) == 0)
                            {
                                string s = v.vt == 31 ? Marshal.PtrToStringUni(v.p) : null;
                                PropVariantClear(ref v);
                                if (!string.IsNullOrEmpty(s))
                                {
                                    s = Environment.ExpandEnvironmentVariables(s.Trim('"'));
                                    if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(s)) r = s;
                                }
                            }
                        }
                        finally { Marshal.ReleaseComObject(st); }
                    }
                }
                catch { }
            }
            if (appExeCache.Count > 500) appExeCache.Clear();
            appExeCache[id] = r;
            return r;
        }

        public static string DescOf(string exe)
        {
            if (exe == null) return null;
            string d;
            lock (descCache) { if (descCache.TryGetValue(exe, out d)) return d; }
            try
            {
                FileVersionInfo fi = FileVersionInfo.GetVersionInfo(exe);
                d = !string.IsNullOrEmpty(fi.FileDescription) ? fi.FileDescription : fi.ProductName;
            }
            catch { d = null; }
            if (string.IsNullOrEmpty(d)) d = System.IO.Path.GetFileNameWithoutExtension(exe);
            lock (descCache) descCache[exe] = d;
            return d;
        }

        public static string ExeOf(uint pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                StringBuilder sb = new StringBuilder(1024);
                int n = sb.Capacity;
                if (QueryFullProcessImageName(h, 0, sb, ref n)) return sb.ToString();
            }
            finally { CloseHandle(h); }
            return null;
        }

        public static List<WinInfo> Windows(uint ownPid)
        {
            List<WinInfo> res = new List<WinInfo>();
            EnumWindowsProc cb = delegate(IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h)) return true;
                if (GetWindow(h, 4) != IntPtr.Zero) return true;
                int ex = GetWindowLong(h, GWL_EXSTYLE);
                if ((ex & WS_EX_TOOLWINDOW) != 0 && (ex & WS_EX_APPWINDOW) == 0) return true;
                if ((ex & WS_EX_NOACTIVATE) != 0) return true;
                int cloaked;
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                int len = GetWindowTextLength(h);
                if (len == 0) return true;
                StringBuilder sb = new StringBuilder(len + 1);
                GetWindowText(h, sb, sb.Capacity);
                StringBuilder cs = new StringBuilder(256);
                GetClassName(h, cs, 256);
                string cls = cs.ToString();
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") return true;
                uint pid;
                GetWindowThreadProcessId(h, out pid);
                if (pid == ownPid) return true;
                WinInfo w = new WinInfo();
                w.H = h; w.Title = sb.ToString(); w.Pid = pid; w.Cls = cls; w.Exe = ExeOfCached(pid, h); w.Aumid = AumidOf(h, pid);
                if (w.Aumid == null && w.Exe != null && w.Exe.EndsWith("\\explorer.exe", StringComparison.OrdinalIgnoreCase))
                    w.Aumid = "Microsoft.Windows.Explorer";
                res.Add(w);
                return true;
            };
            EnumWindows(cb, IntPtr.Zero);
            return res;
        }
    }

    // ================= shortcut + ikon =================
    static class ShellUtil
    {
        static readonly Dictionary<string, string[]> cache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

        public static string[] ResolveLnk(string path)
        {
            string[] r;
            if (cache.TryGetValue(path, out r)) return r;
            string target = null, icon = null;
            try
            {
                Type t = Type.GetTypeFromProgID("WScript.Shell");
                object sh = Activator.CreateInstance(t);
                object lnk = t.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, sh, new object[] { path });
                target = (string)lnk.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, lnk, null);
                string il = (string)lnk.GetType().InvokeMember("IconLocation", System.Reflection.BindingFlags.GetProperty, null, lnk, null);
                if (!string.IsNullOrEmpty(il))
                {
                    string ip = Environment.ExpandEnvironmentVariables(il.Split(',')[0].Trim('"'));
                    if (ip.Length > 0 && File.Exists(ip)) icon = ip;
                }
                if (string.IsNullOrEmpty(target) || !File.Exists(target)) target = null;
            }
            catch { }
            r = new string[] { target, icon };
            cache[path] = r;
            return r;
        }
    }

    static class Icons
    {
        static readonly Dictionary<string, ImageSource> cache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        static ImageSource Extract(string p)
        {
            try
            {
                using (DR.Icon ic = DR.Icon.ExtractAssociatedIcon(p))
                {
                    if (ic == null) return null;
                    BitmapSource bs = Imaging.CreateBitmapSourceFromHIcon(ic.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    bs.Freeze();
                    return bs;
                }
            }
            catch { return null; }
        }

        public static ImageSource For(string target)
        {
            if (target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) return FromShell(target);
            return FromPath(target);
        }

        public static ImageSource FromPath(string path)
        {
            ImageSource c;
            if (cache.TryGetValue(path, out c)) return c;
            string src = path;
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                string[] r = ShellUtil.ResolveLnk(path);
                if (r[1] != null) src = r[1];
                else if (r[0] != null) src = r[0];
            }
            ImageSource img = Extract(src);
            if (img == null && src != path) img = Extract(path);
            cache[path] = img;
            return img;
        }

        static ImageSource ShellIcon(string shellPath, out string name)
        {
            name = null;
            try
            {
                IntPtr pidl;
                uint o;
                if (Native.SHParseDisplayName(shellPath, IntPtr.Zero, out pidl, 0, out o) != 0) return null;
                try
                {
                    SHFILEINFO fi = new SHFILEINFO();
                    Native.SHGetFileInfo(pidl, 0, ref fi, (uint)Marshal.SizeOf(typeof(SHFILEINFO)), 0x8 | 0x100 | 0x200);
                    name = fi.szDisplayName;
                    if (fi.hIcon == IntPtr.Zero) return null;
                    BitmapSource bs = Imaging.CreateBitmapSourceFromHIcon(fi.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    Native.DestroyIcon(fi.hIcon);
                    bs.Freeze();
                    return bs;
                }
                finally { Marshal.FreeCoTaskMem(pidl); }
            }
            catch { return null; }
        }

        public static ImageSource FromShell(string shellPath)
        {
            ImageSource c;
            if (cache.TryGetValue(shellPath, out c)) return c;
            string n;
            ImageSource r = ShellIcon(shellPath, out n);
            cache[shellPath] = r;
            return r;
        }

        static readonly Dictionary<string, string> nameCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static string ShellName(string shellPath)
        {
            string n;
            if (nameCache.TryGetValue(shellPath, out n)) return n;
            ShellIcon(shellPath, out n);
            nameCache[shellPath] = n;
            return n;
        }

        public static ImageSource FromWindow(IntPtr h)
        {
            try
            {
                IntPtr r;
                Native.SendMessageTimeout(h, 0x7F, (IntPtr)1, IntPtr.Zero, 2, 60, out r);
                if (r == IntPtr.Zero) Native.SendMessageTimeout(h, 0x7F, (IntPtr)2, IntPtr.Zero, 2, 60, out r);
                if (r == IntPtr.Zero) r = Native.GetClassLongPtr(h, -14);
                if (r == IntPtr.Zero) return null;
                BitmapSource bs = Imaging.CreateBitmapSourceFromHIcon(r, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bs.Freeze();
                return bs;
            }
            catch { return null; }
        }

        public static ImageSource RecycleBin()
        {
            try
            {
                IntPtr pidl;
                if (Native.SHGetSpecialFolderLocation(IntPtr.Zero, 0x0A, out pidl) != 0) return null;
                try
                {
                    SHFILEINFO fi = new SHFILEINFO();
                    Native.SHGetFileInfo(pidl, 0, ref fi, (uint)Marshal.SizeOf(typeof(SHFILEINFO)), 0x8 | 0x100);
                    if (fi.hIcon == IntPtr.Zero) return null;
                    BitmapSource bs = Imaging.CreateBitmapSourceFromHIcon(fi.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    Native.DestroyIcon(fi.hIcon);
                    bs.Freeze();
                    return bs;
                }
                finally { Marshal.FreeCoTaskMem(pidl); }
            }
            catch { return null; }
        }
    }

    // ================= tombol Windows + kirim pintasan =================
    static class WinKeyHook
    {
        public static Action OnWinTap;
        public static Func<bool> Enabled;
        public static bool Active = true;
        static IntPtr hook = IntPtr.Zero;
        static LowLevelProc proc;
        static bool winHeld, comboUsed;
        static uint winVk;
        static int winDownAt;
        static readonly IntPtr Marker = (IntPtr)0x53444B31;

        public static void Install()
        {
            if (hook != IntPtr.Zero) return;
            proc = Callback;
            hook = Native.SetWindowsHookEx(13, proc, Native.GetModuleHandle(null), 0);
        }

        public static void Uninstall()
        {
            if (hook == IntPtr.Zero) return;
            Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        }

        static INPUT Key(ushort vk, bool up)
        {
            INPUT i = new INPUT();
            i.type = 1;
            i.u.ki.wVk = vk;
            i.u.ki.dwFlags = up ? 2u : 0u;
            i.u.ki.dwExtraInfo = Marker;
            return i;
        }

        static void InjectWinDown(uint vk)
        {
            INPUT[] a = new INPUT[] { Key((ushort)vk, false) };
            Native.SendInput(1, a, Marshal.SizeOf(typeof(INPUT)));
        }

        // Kirim Win+<huruf> (mis. Win+S = Search, Win+A = Quick Settings, Win+N = notifikasi)
        public static void SendWinCombo(ushort vk)
        {
            INPUT[] a = new INPUT[] { Key(0x5B, false), Key(vk, false), Key(vk, true), Key(0x5B, true) };
            Native.SendInput((uint)a.Length, a, Marshal.SizeOf(typeof(INPUT)));
        }

        // Win sendirian = buka dock. Win + tombol lain tetap bekerja normal.
        static IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && Active && (Enabled == null || Enabled()))
            {
                KBDLLHOOKSTRUCT k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                bool ours = (k.flags & 0x10) != 0 && k.dwExtraInfo == Marker;
                if (!ours)
                {
                    int w = wParam.ToInt32();
                    bool down = w == 0x100 || w == 0x104;
                    bool up = w == 0x101 || w == 0x105;
                    bool isWin = k.vkCode == 0x5B || k.vkCode == 0x5C;
                    if (winHeld && !isWin && Environment.TickCount - winDownAt > 5000) winHeld = false;
                    if (isWin)
                    {
                        if (down)
                        {
                            if (!winHeld) { winHeld = true; comboUsed = false; winVk = k.vkCode; winDownAt = Environment.TickCount; }
                            return (IntPtr)1;
                        }
                        if (up && winHeld)
                        {
                            winHeld = false;
                            if (!comboUsed)
                            {
                                Action a = OnWinTap;
                                if (a != null) Application.Current.Dispatcher.BeginInvoke((Delegate)a);
                                return (IntPtr)1;
                            }
                        }
                    }
                    else if (winHeld && down && !comboUsed)
                    {
                        comboUsed = true;
                        InjectWinDown(winVk);
                    }
                }
            }
            return Native.CallNextHookEx(hook, code, wParam, lParam);
        }
    }

    // ================= menu klik kanan: tutup saat klik di mana pun di luar menu =================
    static class MenuCloser
    {
        [StructLayout(LayoutKind.Sequential)]
        struct MSLLHOOKSTRUCT { public int x, y; public uint mouseData, flags, time; public IntPtr extra; }
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);

        static IntPtr hook = IntPtr.Zero;
        static LowLevelProc proc;
        static readonly List<ContextMenu> open = new List<ContextMenu>();

        public static void Install()
        {
            proc = Callback;
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler(delegate(object s, RoutedEventArgs e)
            {
                ContextMenu m = s as ContextMenu;
                if (m != null && !open.Contains(m)) open.Add(m);
                if (open.Count > 0 && hook == IntPtr.Zero)
                    hook = Native.SetWindowsHookEx(14, proc, Native.GetModuleHandle(null), 0);   // pasang WH_MOUSE_LL hanya saat menu terbuka
            }));
            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.ClosedEvent, new RoutedEventHandler(delegate(object s, RoutedEventArgs e)
            {
                open.Remove(s as ContextMenu);
                if (open.Count == 0 && hook != IntPtr.Zero) Uninstall();                         // lepas hook segera saat semua menu tertutup
            }));
        }

        public static void CloseAll()
        {
            foreach (ContextMenu cm in open.ToArray()) cm.IsOpen = false;
        }

        public static void Uninstall()
        {
            if (hook == IntPtr.Zero) return;
            Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        }

        static IntPtr Callback(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0 && open.Count > 0)
            {
                int m = w.ToInt32();
                if (m == 0x201 || m == 0x204 || m == 0x207)   // klik kiri / kanan / tengah
                {
                    MSLLHOOKSTRUCT s = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(MSLLHOOKSTRUCT));
                    int x = s.x, y = s.y;
                    Application.Current.Dispatcher.BeginInvoke(new Action(delegate
                    {
                        foreach (ContextMenu cm in open.ToArray())
                            if (!Inside(cm, x, y)) cm.IsOpen = false;
                    }));
                }
            }
            return Native.CallNextHookEx(hook, code, w, l);
        }

        static bool Inside(ContextMenu cm, int x, int y)
        {
            HwndSource src = PresentationSource.FromVisual(cm) as HwndSource;
            if (src == null) return false;
            RECT r;
            if (!GetWindowRect(src.Handle, out r)) return false;
            return x >= r.left && x < r.right && y >= r.top && y < r.bottom;
        }
    }

    // ================= taskbar Windows: disembunyikan total =================
    static class TaskbarCtl
    {
        public static bool HideEnabled = true;
        static int prev = -1;

        static List<IntPtr> Trays()
        {
            List<IntPtr> l = new List<IntPtr>();
            IntPtr t = Native.FindWindow("Shell_TrayWnd", null);
            if (t != IntPtr.Zero) l.Add(t);
            IntPtr s = IntPtr.Zero;
            while ((s = Native.FindWindowEx(IntPtr.Zero, s, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero) l.Add(s);
            return l;
        }

        static void SetAutoHide(bool on)
        {
            IntPtr tray = Native.FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return;
            APPBARDATA d = new APPBARDATA();
            d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
            d.hWnd = tray;
            if (prev < 0)
            {
                // pengaturan asli taskbar disimpan sekali ke file: auto-hide sengaja dibiarkan aktif saat Windows
                // dimatikan, jadi keadaan "sekarang" belum tentu pengaturan asli Anda
                prev = LoadOriginal();
                if (prev < 0) { prev = (int)Native.SHAppBarMessage(4, ref d); SaveOriginal(prev); }
            }
            d.lParam = (IntPtr)(on ? (prev | 1) : prev);
            Native.SHAppBarMessage(0xA, ref d);
        }

        static readonly string OrigFile = System.IO.Path.Combine(Store.Dir, "taskbar-original.txt");
        static int LoadOriginal()
        {
            try { int v; if (File.Exists(OrigFile) && int.TryParse(File.ReadAllText(OrigFile).Trim(), out v)) return v; } catch { }
            return -1;
        }
        static void SaveOriginal(int v)
        {
            try { Directory.CreateDirectory(Store.Dir); File.WriteAllText(OrigFile, v.ToString()); } catch { }
        }

        // Windows dimatikan / restart / sign out: biarkan auto-hide aktif agar saat login berikutnya taskbar lama
        // sudah tersembunyi sebelum SlideDock berjalan. Hanya jendela taskbar yang ditampilkan lagi.
        public static void KeepHiddenForNextLogin()
        {
            if (Releasing) return;
            SetAutoHide(true);
        }

        // SlideDock dilepas untuk seterusnya (uninstall, atau Windows menutup app untuk uninstall/update paket):
        // jangan sisakan auto-hide untuk login berikutnya
        public static bool Releasing;

        // kembalikan taskbar Windows seperti sebelum SlideDock dipakai: semua taskbar tampil, auto-hide &
        // pengaturan lain sesuai aslinya (tanpa catatan asli: auto-hide dimatikan, bawaan Windows)
        public static void RestoreDefaults()
        {
            Releasing = true;
            HideEnabled = false;
            ShowAll();
            IntPtr tray = Native.FindWindow("Shell_TrayWnd", null);
            if (tray != IntPtr.Zero)
            {
                APPBARDATA d = new APPBARDATA();
                d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
                d.hWnd = tray;
                int orig = prev >= 0 ? prev : LoadOriginal();
                if (orig < 0) orig = (int)Native.SHAppBarMessage(4, ref d) & ~1;
                d.lParam = (IntPtr)orig;
                Native.SHAppBarMessage(0xA, ref d);
            }
            try { if (File.Exists(OrigFile)) File.Delete(OrigFile); } catch { }
        }

        public static void Apply()
        {
            if (Releasing) return;
            SetAutoHide(true);
            if (HideEnabled) foreach (IntPtr t in Trays()) Native.ShowWindow(t, 0);
        }

        public static void ShowAll()
        {
            foreach (IntPtr t in Trays()) Native.ShowWindow(t, 5);
        }

        static int lastAutoHideCheck;

        public static void Enforce()
        {
            if (!HideEnabled) return;
            // bila auto-hide terlepas (mis. Explorer dimulai ulang), Windows menyisakan ruang taskbar: pasang lagi
            if (Environment.TickCount - lastAutoHideCheck > 2000)
            {
                lastAutoHideCheck = Environment.TickCount;
                IntPtr tray = Native.FindWindow("Shell_TrayWnd", null);
                if (tray != IntPtr.Zero)
                {
                    APPBARDATA d = new APPBARDATA();
                    d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
                    d.hWnd = tray;
                    int st = (int)Native.SHAppBarMessage(4, ref d);
                    if ((st & 1) == 0) SetAutoHide(true);
                }
            }
            foreach (IntPtr t in Trays()) if (Native.IsWindowVisible(t)) Native.ShowWindow(t, 0);
        }

        public static void Restore()
        {
            ShowAll();
            if (prev < 0) return;
            IntPtr tray = Native.FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return;
            APPBARDATA d = new APPBARDATA();
            d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
            d.hWnd = tray;
            d.lParam = (IntPtr)prev;
            Native.SHAppBarMessage(0xA, ref d);
        }
    }

    // ================= posisi dock: bawah / kiri / kanan =================
    static class Layout
    {
        public static int Side;   // 0 = bawah, 1 = kiri, 2 = kanan
        public static bool V { get { return Side != 0; } }
        static readonly string FileP = System.IO.Path.Combine(Store.Dir, "position.txt");

        // titik tumpu animasi: tepi yang menempel ke layar
        public static Point Origin { get { return Side == 1 ? new Point(0, 0.5) : Side == 2 ? new Point(1, 0.5) : new Point(0.5, 1); } }

        public static void Load()
        {
            try
            {
                int v;
                if (File.Exists(FileP) && int.TryParse(File.ReadAllText(FileP).Trim(), out v) && v >= 0 && v <= 2) Side = v;
            }
            catch { }
        }

        public static void Save(int v)
        {
            Side = v;
            try { Directory.CreateDirectory(Store.Dir); File.WriteAllText(FileP, v.ToString()); } catch { }
        }
    }

    // ================= gaya bersama =================
    static class UI
    {
        public static readonly FontFamily Fluent = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        public static readonly FontFamily Text = new FontFamily("Segoe UI Variable Text, Segoe UI Variable, Segoe UI");
        public static string Theme = "glass";

        public static Border Card(double radius, double margin)
        {
            Border card = new Border();
            card.Margin = new Thickness(margin);
            card.CornerRadius = new CornerRadius(radius);
            card.Background = new SolidColorBrush(Color.FromArgb(0xF8, 0x1B, 0x1B, 0x21));
            card.BorderBrush = UI.Ink(0x40);
            card.BorderThickness = new Thickness(1);
            card.Effect = new DropShadowEffect { BlurRadius = 28, ShadowDepth = 4, Opacity = 0.5, Color = Colors.Black };
            return card;
        }

        public static TextBlock Glyph(string code, double size)
        {
            TextBlock t = new TextBlock();
            t.Text = code;
            t.FontFamily = Fluent;
            t.FontSize = size;
            t.Foreground = UI.Fg;
            t.VerticalAlignment = VerticalAlignment.Center;
            t.HorizontalAlignment = HorizontalAlignment.Center;
            return t;
        }

        // gaya menu klik kanan untuk seluruh app: gelap, sudut membulat
        public static void ApplyMenuStyle(Application app)
        {
            string ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";
            bool lt = Light;
            string mBg = lt ? "#FAF8F8FA" : "#FA1E1E24", mEdge = lt ? "#26000000" : "#40FFFFFF", mFg = lt ? "#16161C" : "White";
            string mHi = lt ? "#16000000" : "#30FFFFFF", tBg = lt ? "#F8FAFAFC" : "#F2202026", sh = lt ? "0.22" : "0.5";
            string th1 = lt ? "#40000000" : "#50FFFFFF", th2 = lt ? "#70000000" : "#90FFFFFF", th3 = lt ? "#90000000" : "#B0FFFFFF";
            string menuXaml =
                "<Style " + ns + " TargetType='ContextMenu'>" +
                "<Setter Property='OverridesDefaultStyle' Value='True'/>" +
                "<Setter Property='HasDropShadow' Value='False'/>" +
                "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ContextMenu'>" +
                "<Border Background='" + mBg + "' BorderBrush='" + mEdge + "' BorderThickness='1' CornerRadius='12' Padding='5' Margin='10'>" +
                "<Border.Effect><DropShadowEffect BlurRadius='18' ShadowDepth='3' Opacity='" + sh + "'/></Border.Effect>" +
                "<StackPanel IsItemsHost='True' KeyboardNavigation.DirectionalNavigation='Cycle'/>" +
                "</Border></ControlTemplate></Setter.Value></Setter></Style>";
            string itemXaml =
                "<Style " + ns + " TargetType='MenuItem'>" +
                "<Setter Property='OverridesDefaultStyle' Value='True'/>" +
                "<Setter Property='Foreground' Value='" + mFg + "'/>" +
                "<Setter Property='FontFamily' Value='Segoe UI Variable Text, Segoe UI Variable, Segoe UI'/>" +
                "<Setter Property='FontSize' Value='13'/>" +
                "<Setter Property='Cursor' Value='Hand'/>" +
                "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='MenuItem'>" +
                "<Border x:Name='bd' Background='Transparent' CornerRadius='8' Padding='12,8,22,8' MinWidth='170'>" +
                "<ContentPresenter ContentSource='Header' RecognizesAccessKey='True'/></Border>" +
                "<ControlTemplate.Triggers><Trigger Property='IsHighlighted' Value='True'>" +
                "<Setter TargetName='bd' Property='Background' Value='" + mHi + "'/></Trigger></ControlTemplate.Triggers>" +
                "</ControlTemplate></Setter.Value></Setter></Style>";
            // tooltip gelap membulat, senada dengan dock (bukan kotak putih bawaan Windows)
            string tipXaml =
                "<Style " + ns + " TargetType='ToolTip'>" +
                "<Setter Property='OverridesDefaultStyle' Value='True'/>" +
                "<Setter Property='HasDropShadow' Value='False'/>" +
                "<Setter Property='Foreground' Value='" + mFg + "'/>" +
                "<Setter Property='FontFamily' Value='Segoe UI Variable Text, Segoe UI Variable, Segoe UI'/>" +
                "<Setter Property='FontSize' Value='12'/>" +
                "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ToolTip'>" +
                "<Border Background='" + tBg + "' BorderBrush='" + mEdge + "' BorderThickness='1' CornerRadius='8' Padding='10,5,10,6' Margin='8'>" +
                "<Border.Effect><DropShadowEffect BlurRadius='12' ShadowDepth='2' Opacity='" + sh + "'/></Border.Effect>" +
                "<ContentPresenter/></Border></ControlTemplate></Setter.Value></Setter></Style>";
            // scrollbar tipis & gelap (bukan scrollbar putih bawaan Windows)
            string thumb = "<Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'>" +
                "<Border x:Name='t' CornerRadius='3' Background='" + th1 + "'/>" +
                "<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='t' Property='Background' Value='" + th2 + "'/></Trigger>" +
                "<Trigger Property='IsDragging' Value='True'><Setter TargetName='t' Property='Background' Value='" + th3 + "'/></Trigger></ControlTemplate.Triggers>" +
                "</ControlTemplate></Thumb.Template></Thumb></Track.Thumb>";
            string barXaml =
                "<Style " + ns + " TargetType='ScrollBar'>" +
                "<Setter Property='OverridesDefaultStyle' Value='True'/>" +
                "<Setter Property='Background' Value='Transparent'/>" +
                "<Setter Property='Width' Value='8'/><Setter Property='MinWidth' Value='8'/>" +
                "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>" +
                "<Border Background='Transparent' Padding='2,2,1,2'><Track x:Name='PART_Track' IsDirectionReversed='True'>" + thumb + "</Track></Border>" +
                "</ControlTemplate></Setter.Value></Setter>" +
                "<Style.Triggers><Trigger Property='Orientation' Value='Horizontal'>" +
                "<Setter Property='Width' Value='Auto'/><Setter Property='MinWidth' Value='0'/><Setter Property='Height' Value='8'/><Setter Property='MinHeight' Value='8'/>" +
                "<Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>" +
                "<Border Background='Transparent' Padding='2,2,2,1'><Track x:Name='PART_Track' IsDirectionReversed='False'>" + thumb + "</Track></Border>" +
                "</ControlTemplate></Setter.Value></Setter></Trigger></Style.Triggers></Style>";
            try { app.Resources[typeof(ScrollBar)] = System.Windows.Markup.XamlReader.Parse(barXaml); } catch { }
            try
            {
                app.Resources[typeof(ContextMenu)] = System.Windows.Markup.XamlReader.Parse(menuXaml);
                app.Resources[typeof(MenuItem)] = System.Windows.Markup.XamlReader.Parse(itemXaml);
                app.Resources[typeof(ToolTip)] = System.Windows.Markup.XamlReader.Parse(tipXaml);
            }
            catch { }
        }

        // ---- tema: "glass" (Glass 1, kaca gelap), "glass2" (Glass 2, kaca putih, teks hitam), "dark" ----
        public static bool Light { get { return Theme == "glass2"; } }
        static bool themeApplied;

        // tema tersimpan; "aurora" (versi lama) menjadi Glass 2
        public static string NormTheme(string t)
        {
            t = (t ?? "").Trim();
            if (t == "aurora") return "glass2";
            return t == "dark" || t == "glass2" ? t : "glass";
        }

        public static string SavedTheme()
        {
            try
            {
                string f = System.IO.Path.Combine(Store.Dir, "theme.txt");
                if (File.Exists(f)) return NormTheme(File.ReadAllText(f));
            }
            catch { }
            return "glass";
        }

        // warna teks & garis yang ikut tema: putih di Glass 1 / Dark, hitam di Glass 2.
        // Satu brush per tingkat transparansi dipakai bersama, jadi ganti tema langsung mengubah semua yang sudah tampil.
        static readonly Dictionary<byte, SolidColorBrush> inks = new Dictionary<byte, SolidColorBrush>();
        public static Color InkColor(byte a) { return Light ? Color.FromArgb(a, 0x16, 0x16, 0x1C) : Color.FromArgb(a, 255, 255, 255); }
        public static SolidColorBrush Ink(byte a)
        {
            SolidColorBrush b;
            if (!inks.TryGetValue(a, out b)) { b = new SolidColorBrush(InkColor(a)); inks[a] = b; }
            return b;
        }
        public static SolidColorBrush Fg { get { return Ink(0xFF); } }

        // teks berwarna biru: biru terang di latar gelap, biru tua di latar putih
        static SolidColorBrush accentInk;
        static Color AccentInkColor() { return Light ? Color.FromRgb(0x00, 0x5F, 0xB8) : Color.FromRgb(0x60, 0xCD, 0xFF); }
        public static SolidColorBrush AccentInk { get { if (accentInk == null) accentInk = new SolidColorBrush(AccentInkColor()); return accentInk; } }

        public static void SetTheme(string t)
        {
            t = NormTheme(t);
            if (themeApplied && t == Theme) return;
            themeApplied = true;
            Theme = t;
            foreach (KeyValuePair<byte, SolidColorBrush> kv in inks) kv.Value.Color = InkColor(kv.Key);
            if (accentInk != null) accentInk.Color = AccentInkColor();
            if (Application.Current != null) ApplyMenuStyle(Application.Current);
        }

        // tooltip dock: muncul tepat di atas ikon (atau di sampingnya untuk dock kiri/kanan), bukan di bawah kursor
        public static ToolTip Tip(FrameworkElement el, object content)
        {
            ToolTip tt = new ToolTip();
            tt.Content = content;
            tt.Placement = PlacementMode.Custom;
            tt.CustomPopupPlacementCallback = DockTipPlacement;
            el.ToolTip = tt;
            ToolTipService.SetInitialShowDelay(el, 300);
            return tt;
        }

        static CustomPopupPlacement[] DockTipPlacement(Size popup, Size target, Point offset)
        {
            const double g = 2;      // tooltip punya margin 8 untuk bayangan: jarak tampak ~6
            Point p = Layout.Side == 1 ? new Point(target.Width - g, (target.Height - popup.Height) / 2)
                    : Layout.Side == 2 ? new Point(-popup.Width + g, (target.Height - popup.Height) / 2)
                    : new Point((target.Width - popup.Width) / 2, -popup.Height + g);
            return new CustomPopupPlacement[] { new CustomPopupPlacement(p, PopupPrimaryAxis.None) };
        }

        [StructLayout(LayoutKind.Sequential)] struct MPOINT { public int X, Y; }
        [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(MPOINT p, uint flags);
        [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr mon, int type, out uint dx, out uint dy);

        // skala tampilan monitor (1.25 = 125%)
        public static double ScaleOf(WF.Screen sc)
        {
            try
            {
                MPOINT p;
                p.X = sc.Bounds.Left + sc.Bounds.Width / 2;
                p.Y = sc.Bounds.Top + sc.Bounds.Height / 2;
                uint dx, dy;
                if (GetDpiForMonitor(MonitorFromPoint(p, 2), 0, out dx, out dy) == 0 && dx > 0) return dx / 96.0;
            }
            catch { }
            return 1;
        }

        public static void Hover(Border b, byte alpha)
        {
            b.MouseEnter += delegate { b.Background = UI.Ink(alpha); };
            b.MouseLeave += delegate { b.Background = Brushes.Transparent; };
        }

        // ---- rasa klik: tombol mengecil sedikit saat ditekan, lalu memantul balik saat dilepas ----
        // ScaleTransform milik elemen (dibuat bila elemen belum punya transform). null = elemen memakai transform lain.
        public static ScaleTransform PressScale(UIElement el)
        {
            Transform t = el.RenderTransform;
            ScaleTransform st = t as ScaleTransform;
            TransformGroup g = t as TransformGroup;
            if (st == null && g != null)
                foreach (Transform x in g.Children) { st = x as ScaleTransform; if (st != null) break; }
            if (st == null)
            {
                if (t != null && t != Transform.Identity) return null;
                st = new ScaleTransform(1, 1);
                el.RenderTransformOrigin = new Point(0.5, 0.5);
                el.RenderTransform = st;
            }
            return st.IsFrozen ? null : st;
        }

        static void ScaleTo(ScaleTransform st, AnimationTimeline a)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, a);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, a);
        }

        // seberapa dalam tombol "masuk": tombol kecil terasa jelas, baris lebar cukup sedikit (maks ~6 px)
        public static double PressDepth(FrameworkElement el)
        {
            double big = Math.Max(el.ActualWidth, el.ActualHeight);
            return big > 0 ? 1 - Math.Min(0.08, 6 / big) : 0.95;
        }

        public static void PressIn(UIElement el, double scale)
        {
            ScaleTransform st = PressScale(el);
            if (st == null) return;
            ScaleTo(st, new DoubleAnimation(scale, TimeSpan.FromMilliseconds(90)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        }

        // heldMs = lama tombol ditekan. Klik yang sangat cepat tetap "masuk" penuh dulu, baru memantul,
        // jadi setiap klik terasa walau tombol hanya disentuh sekejap.
        public static void PressOut(UIElement el, double scale, double heldMs)
        {
            ScaleTransform st = PressScale(el);
            if (st == null) return;
            double rest = Math.Max(0, 90 - heldMs);
            DoubleAnimationUsingKeyFrames a = new DoubleAnimationUsingKeyFrames();
            if (rest > 0)
                a.KeyFrames.Add(new EasingDoubleKeyFrame(scale, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(rest)),
                    new QuadraticEase { EasingMode = EasingMode.EaseOut }));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(rest + 280)),
                new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.6 }));
            ScaleTo(st, a);
        }

        // cari tombol yang ditekan: elemen terdekat (dari titik klik ke atas) yang ber-kursor tangan
        public static FrameworkElement PressTarget(DependencyObject d, DependencyObject stop)
        {
            while (d != null && d != stop)
            {
                if (d is FlatSlider) return null;                 // slider diseret, bukan diklik
                FrameworkElement fe = d as FrameworkElement;
                if (fe != null && fe.ReadLocalValue(FrameworkElement.CursorProperty) == (object)Cursors.Hand)
                    return fe.IsEnabled ? fe : null;
                d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return null;
        }
    }

    // baterai sebagai cincin: lingkaran putih terisi sesuai persen, angka di tengah.
    // Petir biru saat mengisi daya, merah saat 20% ke bawah (dan tidak mengisi).
    class BatteryRing : Grid
    {
        readonly System.Windows.Shapes.Ellipse track = new System.Windows.Shapes.Ellipse();
        readonly System.Windows.Shapes.Path arc = new System.Windows.Shapes.Path();
        readonly TextBlock num = new TextBlock();
        readonly TextBlock bolt;
        readonly double d, th;
        int lastPct = -1;
        bool lastCharging;

        public BatteryRing(double size)
        {
            d = size;
            th = Math.Max(2, Math.Round(size * 0.11 * 2) / 2);
            Width = d;
            Height = d;
            track.Stroke = UI.Ink(0x40);
            track.StrokeThickness = th;
            arc.StrokeThickness = th;
            arc.StrokeStartLineCap = PenLineCap.Round;
            arc.StrokeEndLineCap = PenLineCap.Round;
            num.Foreground = UI.Fg;
            num.FontFamily = UI.Text;
            num.FontWeight = FontWeights.SemiBold;
            num.HorizontalAlignment = HorizontalAlignment.Center;
            num.VerticalAlignment = VerticalAlignment.Center;
            num.TextAlignment = TextAlignment.Center;
            num.Margin = new Thickness(0, 0, 0, size * 0.03);
            // penanda mengisi daya: petir biru di pojok kanan bawah cincin (bayangan tipis agar tetap jelas di atas garis cincin)
            double bs = Math.Max(10, Math.Min(17, Math.Round(size * 0.48)));
            bolt = UI.Glyph("\uE945", bs);
            bolt.Foreground = new SolidColorBrush(Blue);
            bolt.HorizontalAlignment = HorizontalAlignment.Right;
            bolt.VerticalAlignment = VerticalAlignment.Bottom;
            bolt.Margin = new Thickness(0, 0, -bs * 0.38, -bs * 0.2);
            bolt.Effect = new DropShadowEffect { BlurRadius = 3, ShadowDepth = 0, Opacity = 0.9, Color = Color.FromRgb(0x10, 0x10, 0x16) };
            bolt.Visibility = Visibility.Collapsed;
            Children.Add(track);
            Children.Add(arc);
            Children.Add(num);
            Children.Add(bolt);
            Set(100, false);
        }

        // angka persen di tengah cincin (bisa dimatikan: cincin saja, persen di tooltip)
        public bool ShowNumber
        {
            get { return num.Visibility == Visibility.Visible; }
            set { num.Visibility = value ? Visibility.Visible : Visibility.Collapsed; }
        }

        public static readonly Color Blue = Color.FromRgb(0x60, 0xCD, 0xFF);
        public static readonly Color Red = Color.FromRgb(0xFF, 0x60, 0x5C);

        public void Set(int pct, bool charging)
        {
            pct = Math.Max(0, Math.Min(100, pct));
            if (pct == lastPct && charging == lastCharging) return;
            lastPct = pct;
            lastCharging = charging;
            num.Text = pct.ToString();
            bolt.Visibility = charging ? Visibility.Visible : Visibility.Collapsed;
            num.FontSize = d * (pct >= 100 ? 0.33 : 0.4);
            arc.Stroke = !charging && pct <= 20 ? (Brush)new SolidColorBrush(Red) : UI.Fg;
            double r = (d - th) / 2, c = d / 2;
            if (pct >= 100) { arc.Data = new EllipseGeometry(new Point(c, c), r, r); return; }
            if (pct <= 0) { arc.Data = null; return; }
            double a = 2 * Math.PI * pct / 100.0;
            PathFigure f = new PathFigure();
            f.StartPoint = new Point(c, c - r);
            f.Segments.Add(new ArcSegment(new Point(c + r * Math.Sin(a), c - r * Math.Cos(a)), new Size(r, r), 0, pct > 50, SweepDirection.Clockwise, true));
            PathGeometry g = new PathGeometry();
            g.Figures.Add(f);
            arc.Data = g;
        }
    }

    // jam animasi: waktu bertambah sesuai frame, tetapi satu frame yang terlambat (sistem sibuk) dihitung
    // paling lama ~2 frame. Hasilnya animasi tidak pernah "melompat" — paling-paling sedikit lebih lambat.
    class AnimClock
    {
        readonly Stopwatch sw = Stopwatch.StartNew();
        double last, t;
        public double Tick()
        {
            double now = sw.Elapsed.TotalMilliseconds;
            double dt = now - last;
            last = now;
            t += Math.Min(dt, 34);
            return t;
        }
    }

    // ================= jendela popup (panel Start & menu daya) =================
    class Popover : Window
    {
        const double SlideDistance = 30;
        bool closing;
        int openGen;
        DateTime shownAt = DateTime.MinValue;
        double anchorBottom = -1;
        public static double SideGap = 80;
        protected bool FixedSize;          // ukuran tidak berubah setelah tampil: cukup tangkap area di belakangnya saja

        // dock di kiri/kanan: popup muncul di samping dock, tegak di tengah layar
        // posisi dock di layar (DIP). Dock bisa digeser, jadi popup mengikuti dock, bukan tengah layar.
        public static Rect DockSpan = Rect.Empty;
        // dock kiri/kanan: titik tengah tegak yang diinginkan (mis. ikon/jam yang diklik); NaN = tengah dock
        protected double SideAnchor = double.NaN;

        // dock di bawah: posisi kiri popup agar tengahnya sejajar dengan cx (NaN = tengah dock).
        // Batas layar diterapkan kemudian (ClampX), karena tergantung margin bayangan tiap popup.
        protected static double AlongX(double w, double cx)
        {
            if (double.IsNaN(cx)) cx = DockSpan.IsEmpty ? Scr.Left + Scr.Width / 2 : DockSpan.Left + DockSpan.Width / 2;
            return cx - w / 2;
        }

        // aturan posisi yang sama untuk semua popup & semua posisi dock (dihitung dari tepi KARTU, bukan jendela)
        const double Gap = 8;               // jarak kartu ke dock
        const double Pad = 8;               // jarak minimum kartu ke tepi layar

        // jendela popup lebih besar dari kartunya (ruang bayangan): margin kartu di satu sisi
        // side: 0 = bawah, 1 = kiri, 2 = kanan, 3 = atas
        double Inset(int side)
        {
            List<Border> cards = Cards;
            if (cards == null)
            {
                Border c0 = Content as Border;
                if (c0 == null) return 0;
                cards = new List<Border> { c0 };
            }
            double m = 0;
            foreach (Border c in cards)
            {
                Thickness t = c.Margin;
                m = Math.Max(m, side == 0 ? t.Bottom : side == 1 ? t.Left : side == 2 ? t.Right : t.Top);
            }
            return m;
        }

        double ClampX(double x, double w)
        {
            double lo = Scr.Left + Pad - Inset(1), hi = Scr.Right - Pad + Inset(2) - w;
            return hi < lo ? lo : Math.Max(lo, Math.Min(hi, x));
        }

        double ClampY(double y, double h)
        {
            double lo = Scr.Top + Pad - Inset(3), hi = Scr.Bottom - Pad + Inset(0) - h;
            return hi < lo ? lo : Math.Max(lo, Math.Min(hi, y));
        }

        // dock kiri/kanan: tegak di tengah SideAnchor, lalu dijaga sejajar dock (tepi kartu tidak melewati
        // ujung atas/bawah dock selama muat), lalu dijaga di dalam layar.
        // resize = ukuran berubah saat terbuka: tepi yang dekat ujung dock tetap, popup tumbuh ke arah lain.
        Point sideTarget;
        double sideH;

        Point SidePlace(Size s, bool resize)
        {
            double c = !double.IsNaN(SideAnchor) ? SideAnchor : DockSpan.IsEmpty ? Scr.Top + Scr.Height / 2 : DockSpan.Top + DockSpan.Height / 2;
            double y = c - s.Height / 2;
            if (resize && sideH > 0)
            {
                double mid = DockSpan.IsEmpty ? Scr.Top + Scr.Height / 2 : DockSpan.Top + DockSpan.Height / 2;
                y = c >= mid ? sideTarget.Y + sideH - s.Height : sideTarget.Y;
            }
            double x;
            if (!DockSpan.IsEmpty)
            {
                double a = DockSpan.Top - Inset(3);                 // tepi atas kartu = ujung atas dock
                double b = DockSpan.Bottom + Inset(0) - s.Height;   // tepi bawah kartu = ujung bawah dock
                y = Math.Max(Math.Min(a, b), Math.Min(Math.Max(a, b), y));
                x = Layout.Side == 1 ? DockSpan.Right + Gap - Inset(1) : DockSpan.Left - Gap + Inset(2) - s.Width;
            }
            else x = Layout.Side == 1 ? Scr.Left + SideGap : Scr.Right - SideGap - s.Width;
            Point p = new Point(x, ClampY(y, s.Height));
            sideTarget = p;
            sideH = s.Height;
            return p;
        }

        // dock di bawah: kartu berdiri Gap di atas dock
        double BottomY(double h, double fallbackTop)
        {
            double top = DockSpan.IsEmpty ? fallbackTop : DockSpan.Top;
            return top - Gap + Inset(0) - h;
        }
        protected List<Border> Cards;
        public static Rect Scr = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        public static double TargetScale = 1;     // skala DPI monitor tujuan (agar popup tidak meleset saat pindah monitor beda DPI)
        double anchorRight = -1;
        protected bool AnchorRight;
        protected bool AnchorCenter;
        protected bool freeAnchor;
        Rect freeRect;
        bool freeAbove;
        double anchorCenter = -1;
        public DateTime HiddenAt = DateTime.MinValue;

        FrameworkElement pressEl;
        double pressDepth = 1;
        DateTime pressAt;

        // lepaskan tombol yang sedang ditekan (memantul balik ke ukuran normal)
        protected void CancelPress()
        {
            if (pressEl == null) return;
            FrameworkElement el = pressEl;
            pressEl = null;
            UI.PressOut(el, pressDepth, (DateTime.Now - pressAt).TotalMilliseconds);
        }

        public bool IsOpen { get { return IsVisible && !closing; } }
        public bool JustHidden { get { return (DateTime.Now - HiddenAt).TotalMilliseconds < 400; } }

        public Popover()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            Deactivated += delegate
            {
                CancelPress();
                if (IsOpen && (DateTime.Now - shownAt).TotalMilliseconds > 300) HidePanel();
            };
            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape) { HidePanel(); e.Handled = true; }
            };
            // rasa klik untuk semua tombol di popup: tekan = mengecil, lepas = memantul balik
            PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                CancelPress();
                FrameworkElement el = UI.PressTarget(e.OriginalSource as DependencyObject, this);
                if (el == null || UI.PressScale(el) == null) return;
                pressEl = el;
                pressDepth = UI.PressDepth(el);
                pressAt = DateTime.Now;
                UI.PressIn(el, pressDepth);
            };
            PreviewMouseLeftButtonUp += delegate { CancelPress(); };
            PreviewMouseMove += delegate(object s, MouseEventArgs e)
            {
                if (pressEl == null) return;
                Point q = e.GetPosition(pressEl);                 // kursor keluar dari tombol: batal, tombol kembali
                if (q.X < 0 || q.Y < 0 || q.X > pressEl.ActualWidth || q.Y > pressEl.ActualHeight) CancelPress();
            };
            IsVisibleChanged += delegate { if (!IsVisible) CancelPress(); };
            SizeChanged += delegate
            {
                if (!IsOpen || (!freeAnchor && anchorBottom < 0)) return;
                if (slidePending)
                {
                    // ukuran berubah sebelum animasi buka dimulai (mis. isi baru dimuat saat dibuka ulang):
                    // perbarui tujuan animasi, jangan meluncur ke posisi lama yang dihitung dari ukuran lama
                    Point np = freeAnchor ? FreePoint(new Size(ActualWidth, ActualHeight))
                        : Layout.V ? SidePlace(new Size(ActualWidth, ActualHeight), true) : AnchoredPoint(slideTarget.X);
                    slideTarget = np;
                    Left = np.X;
                    Top = np.Y;
                    UpdateLayout();
                    ApplySurface(false);
                    Point f = OpenOffset(np, SlideDistance);
                    MoveNow(f.X, f.Y);
                    return;
                }
                BeginAnimation(Window.TopProperty, null);
                ++glideGen;                   // ukuran berubah di tengah animasi: langsung ke posisi akhir
                if (freeAnchor)
                {
                    Point fp = FreePoint(new Size(ActualWidth, ActualHeight));
                    Left = fp.X;
                    Top = fp.Y;
                    curPos = fp;
                    UpdateLayout();
                    ApplySurface(false);
                    return;
                }
                if (Layout.V)
                {
                    Point sp2 = SidePlace(new Size(ActualWidth, ActualHeight), true);
                    Left = sp2.X;
                    Top = sp2.Y;
                    curPos = sp2;
                    UpdateLayout();
                    ApplySurface(false);
                    return;
                }
                PlaceAnchored();
            };
        }

        double heldLeft = double.NaN;      // HoldEdge(true): tepi kiri ditahan di sini

        Point AnchoredPoint(double left)
        {
            double w = ActualWidth;
            if (!double.IsNaN(heldLeft)) left = heldLeft;
            if (anchorRight > 0) left = anchorRight - w;
            if (anchorCenter > 0) left = anchorCenter - w / 2;
            return new Point(ClampX(left, w), anchorBottom - ActualHeight);
        }

        // posisi kiri akhir popup (bukan posisi sesaat selama animasi)
        protected double FinalLeft { get { return Layout.V ? sideTarget.X : AnchoredPoint(Left).X; } }

        // isi akan melebar/menyempit di satu sisi (mis. panel Wi-Fi di Quick Settings): sisi lain ditahan
        // supaya isi yang sudah ada tidak bergeser dari bawah kursor.
        // Dock kiri/kanan tidak perlu: sisi yang menghadap dock memang selalu tetap.
        protected void HoldEdge(bool keepLeft)
        {
            if (Layout.V || !IsOpen) return;
            double left = AnchoredPoint(Left).X;
            double w = ActualWidth;
            anchorCenter = -1;
            anchorRight = -1;
            heldLeft = double.NaN;
            if (keepLeft) heldLeft = left;
            else anchorRight = left + w;
        }

        bool slidePending;                 // popup tampil, animasi buka belum mulai
        Point slideTarget;

        void PlaceAnchored()
        {
            Point ap = AnchoredPoint(Left);
            Left = ap.X;
            Top = ap.Y;
            curPos = ap;
            if (slidePending) slideTarget = curPos;
            UpdateLayout();
            ApplySurface(false);
        }

        // terapkan koordinat DIP monitor tujuan ke properti Left/Top WPF (kompensasi bila DPI popup belum berpindah)
        void SetWpfPos(double x, double y)
        {
            double ds = DeviceScale();
            double ratio = (TargetScale > 0 && ds > 0) ? (TargetScale / ds) : 1.0;
            Left = x * ratio;
            Top = y * ratio;
        }

        // popup yang sedang terbuka pindah ke tengah titik lain (mis. ikon dock lain yang diklik)
        protected void Reanchor(Point center)
        {
            if (!IsOpen) return;
            BeginAnimation(Window.TopProperty, null);
            ++glideGen;
            SideAnchor = center.Y;
            heldLeft = double.NaN;
            if (Layout.V)
            {
                Point sp = SidePlace(new Size(ActualWidth, ActualHeight), false);
                MoveNow(sp.X, sp.Y);
                SetWpfPos(sp.X, sp.Y);
                curPos = sp;
                if (slidePending) slideTarget = sp;
                UpdateLayout();
                ApplySurface(false);
                return;
            }
            if (!AnchorCenter) return;
            anchorRight = -1;
            anchorCenter = center.X;
            PlaceAnchored();
        }

        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, uint op);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, int sw, int sh, uint op);
        [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")] static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr old);

        // tema Glass: latar di belakang popup diambil, diperkecil, lalu diburamkan (kaca buram)
        BitmapSource capImg;
        int capX, capY, capW, capH;

        void ApplySurface() { ApplySurface(true); }

        void ApplySurface(bool recapture)
        {
            List<Border> cards = Cards;
            if (cards == null)
            {
                Border c0 = Content as Border;
                if (c0 == null) return;
                cards = new List<Border> { c0 };
            }
            bool dark = UI.Theme == "dark";
            bool light = UI.Light;
            try
            {
                PresentationSource ps = PresentationSource.FromVisual(this);
                double s = ps != null ? ps.CompositionTarget.TransformToDevice.M11 : 1;
                Point wtl = PointToScreen(new Point(0, 0));
                int ww = (int)(ActualWidth * s), wh = (int)(ActualHeight * s);
                if (ww <= 0 || wh <= 0) return;
                if (recapture || capImg == null)
                {
                    // area tangkapan lebih luas dari jendela agar tetap pas bila popup melebar/meninggi
                    int pad = 40, extraTop = FixedSize ? 0 : 500, extraSide = FixedSize ? 0 : 420;
                    System.Drawing.Rectangle vs = WF.SystemInformation.VirtualScreen;   // semua monitor
                    int x0 = Math.Max(vs.Left, (int)wtl.X - pad - extraSide);
                    int y0 = Math.Max(vs.Top, (int)wtl.Y - pad - extraTop);
                    int x1 = Math.Min(vs.Right, (int)wtl.X + ww + pad + extraSide);
                    int y1 = Math.Min(vs.Bottom, (int)wtl.Y + wh + pad);
                    if (x1 - x0 <= 0 || y1 - y0 <= 0) return;
                    capImg = Frost(x0, y0, x1 - x0, y1 - y0);
                    capX = x0; capY = y0; capW = x1 - x0; capH = y1 - y0;
                }
                // latar tetap ditangkap di tema Dark: bila tema diganti saat popup terbuka, kaca langsung siap
                if (dark)
                {
                    foreach (Border c in cards)
                    {
                        c.Background = new SolidColorBrush(Color.FromArgb(0xF8, 0x1B, 0x1B, 0x21));
                        c.BorderBrush = UI.Ink(0x40);
                    }
                    return;
                }
                foreach (Border card in cards)
                {
                    Point tl = card.PointToScreen(new Point(0, 0));
                    int w = (int)(card.ActualWidth * s), h = (int)(card.ActualHeight * s);
                    if (w <= 0 || h <= 0) continue;
                    ImageBrush ib = new ImageBrush(capImg);
                    ib.Stretch = Stretch.Fill;
                    ib.ViewboxUnits = BrushMappingMode.RelativeToBoundingBox;
                    ib.Viewbox = new Rect((tl.X - capX) / capW, (tl.Y - capY) / capH, (double)w / capW, (double)h / capH);
                    Rect unit = new Rect(0, 0, 1, 1);
                    DrawingGroup dg = new DrawingGroup();
                    dg.Children.Add(new GeometryDrawing(ib, null, new RectangleGeometry(unit)));
                    // Glass 1: lapisan gelap tipis; Glass 2: lapisan putih tebal (teks hitam tetap jelas)
                    Color tint = light ? Color.FromArgb(0x84, 0xF6, 0xF6, 0xF8) : Color.FromArgb(0x6E, 0x14, 0x14, 0x1C);
                    dg.Children.Add(new GeometryDrawing(new SolidColorBrush(tint), null, new RectangleGeometry(unit)));
                    // aksen putih tipis: kabut putih merata + kilau dari atas yang turun pelan
                    dg.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromArgb(0x10, 255, 255, 255)), null, new RectangleGeometry(unit)));
                    LinearGradientBrush gl = new LinearGradientBrush();
                    gl.StartPoint = new Point(0, 0);
                    gl.EndPoint = new Point(0, 1);
                    gl.GradientStops.Add(new GradientStop(Color.FromArgb(0x30, 255, 255, 255), 0));
                    gl.GradientStops.Add(new GradientStop(Color.FromArgb(0x0C, 255, 255, 255), 0.35));
                    gl.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.7));
                    dg.Children.Add(new GeometryDrawing(gl, null, new RectangleGeometry(unit)));
                    DrawingBrush db = new DrawingBrush(dg);
                    db.Stretch = Stretch.Fill;
                    card.Background = db;
                    // tepi lebih terang di atas (seperti cahaya mengenai kaca), memudar ke bawah
                    LinearGradientBrush edge = new LinearGradientBrush();
                    edge.StartPoint = new Point(0, 0);
                    edge.EndPoint = new Point(0, 1);
                    edge.GradientStops.Add(new GradientStop(Color.FromArgb(0xA8, 255, 255, 255), 0));
                    edge.GradientStops.Add(new GradientStop(Color.FromArgb(0x58, 255, 255, 255), 0.4));
                    edge.GradientStops.Add(new GradientStop(Color.FromArgb(0x48, 255, 255, 255), 1));
                    if (light)
                    {
                        // kaca putih: tepi atas putih terang, sisi lain garis abu tipis agar kartu tidak menyatu dengan latar
                        edge = new LinearGradientBrush();
                        edge.StartPoint = new Point(0, 0);
                        edge.EndPoint = new Point(0, 1);
                        edge.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 255, 255, 255), 0));
                        edge.GradientStops.Add(new GradientStop(Color.FromArgb(0x30, 0, 0, 0), 0.5));
                        edge.GradientStops.Add(new GradientStop(Color.FromArgb(0x38, 0, 0, 0), 1));
                    }
                    card.BorderBrush = edge;
                }
            }
            catch { }
        }

        // tema diganti saat popup terbuka: gambar ulang permukaannya
        public void RefreshSurface()
        {
            if (IsOpen) ApplySurface(false);
        }
        public static BitmapSource Frost(int x, int y, int w, int h)
        {
            // salin layar apa adanya (tanpa CAPTUREBLT yang lambat & membuat kursor berkedip),
            // lalu perkecil 1/5 di memori: jauh lebih cepat daripada memperkecil langsung dari layar
            int sw = Math.Max(1, w / 5), sh = Math.Max(1, h / 5);
            IntPtr screen = GetDC(IntPtr.Zero);
            IntPtr mem = CreateCompatibleDC(screen);
            IntPtr mem2 = CreateCompatibleDC(screen);
            IntPtr big = CreateCompatibleBitmap(screen, w, h);
            IntPtr bmp = CreateCompatibleBitmap(screen, sw, sh);
            IntPtr old = SelectObject(mem, big);
            IntPtr old2 = SelectObject(mem2, bmp);
            BitBlt(mem, 0, 0, w, h, screen, x, y, 0x00CC0020);
            SetStretchBltMode(mem2, 4);                // HALFTONE: hasil kecil tetap halus
            SetBrushOrgEx(mem2, 0, 0, IntPtr.Zero);
            StretchBlt(mem2, 0, 0, sw, sh, mem, 0, 0, w, h, 0x00CC0020);
            SelectObject(mem, old);
            SelectObject(mem2, old2);
            BitmapSource small;
            try
            {
                BitmapSource raw = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                // StretchBlt mengosongkan kanal alpha (semua piksel transparan) -> kaca tidak terlihat.
                // Paksa setiap piksel buram (alpha 255) agar gambar latar kaca tampil.
                int stride = sw * 4;
                byte[] px = new byte[stride * sh];
                raw.CopyPixels(px, stride, 0);
                for (int i = 3; i < px.Length; i += 4) px[i] = 255;
                small = BitmapSource.Create(sw, sh, 96, 96, PixelFormats.Bgra32, null, px, stride);
            }
            finally { DeleteObject(bmp); DeleteObject(big); DeleteDC(mem); DeleteDC(mem2); ReleaseDC(IntPtr.Zero, screen); }
            Image im = new Image();
            im.Source = small;
            im.Stretch = Stretch.Fill;
            im.Width = sw;
            im.Height = sh;
            im.Effect = new BlurEffect { Radius = 8, KernelType = KernelType.Gaussian };
            im.Measure(new Size(sw, sh));
            im.Arrange(new Rect(0, 0, sw, sh));
            RenderTargetBitmap rtb = new RenderTargetBitmap(sw, sh, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(im);
            rtb.Freeze();
            return rtb;
        }

        Point FreePoint(Size s)
        {
            double cx = freeRect.Left + freeRect.Width / 2;
            double x = ClampX(cx - s.Width / 2, s.Width);
            double belowY = freeRect.Bottom + Gap - Inset(3);
            double aboveY = freeRect.Top - Gap + Inset(0) - s.Height;
            double cardBottomBelow = belowY + s.Height - Inset(0);
            if (cardBottomBelow <= Scr.Bottom - Pad || aboveY < Scr.Top + Pad - Inset(3))
            {
                freeAbove = false;
                return new Point(x, ClampY(belowY, s.Height));
            }
            freeAbove = true;
            return new Point(x, ClampY(aboveY, s.Height));
        }

        Point OpenOffset(Point p, double d)
        {
            if (freeAnchor) return new Point(p.X, p.Y + (freeAbove ? d : -Math.Min(d, 18)));
            return SlideOffset(p, d);
        }

        protected void SlideInFree(Rect anchor)
        {
            MenuCloser.CloseAll();
            freeAnchor = true;
            freeRect = anchor;
            closing = false;
            ++glideGen;
            BeginAnimation(Window.TopProperty, null);
            BeginAnimation(Window.OpacityProperty, null);
            Opacity = 0;
            Show();
            if (TargetScale > 0 && Math.Abs(DeviceScale() - TargetScale) > 0.01)
            {
                MoveNow(Scr.Left + 8, Scr.Top + 8);
                UpdateLayout();
            }
            UpdateLayout();
            Point p = FreePoint(new Size(ActualWidth, ActualHeight));
            heldLeft = double.NaN;
            anchorBottom = -1;
            anchorRight = -1;
            anchorCenter = -1;
            MoveNow(p.X, p.Y);
            SetWpfPos(p.X, p.Y);
            UpdateLayout();
            ApplySurface();
            shownAt = DateTime.Now;
            Point from = OpenOffset(p, SlideDistance);
            slideTarget = p;
            slidePending = true;
            MoveNow(from.X, from.Y);
            Opacity = 1;
            Activate();
            int ticks = 0, gen = ++openGen;
            EventHandler onFrame = null;
            onFrame = delegate
            {
                if (++ticks < 2) return;
                CompositionTarget.Rendering -= onFrame;
                if (gen != openGen) return;
                slidePending = false;
                if (closing || !IsVisible) return;
                Glide(OpenOffset(slideTarget, SlideDistance), slideTarget, 240, false, null);
            };
            CompositionTarget.Rendering += onFrame;
        }

        protected void SlideIn(Func<Size, Point> place)
        {
            MenuCloser.CloseAll();
            freeAnchor = false;
            closing = false;
            ++glideGen;                       // hentikan animasi tutup yang mungkin masih berjalan
            BeginAnimation(Window.TopProperty, null);
            BeginAnimation(Window.OpacityProperty, null);
            Opacity = 0;
            Show();
            // bila monitor tujuan punya DPI berbeda dari posisi popup sebelumnya, pindahkan dulu ke monitor
            // tujuan dalam piksel fisik agar Windows langsung mengirim WM_DPICHANGED sebelum layout dihitung
            if (TargetScale > 0 && Math.Abs(DeviceScale() - TargetScale) > 0.01)
            {
                MoveNow(Scr.Left + 8, Scr.Top + 8);
                UpdateLayout();
            }
            UpdateLayout();
            Size sz = new Size(ActualWidth, ActualHeight);
            Point p = place(sz);
            heldLeft = double.NaN;
            // place() memakai dockTop - tinggi + 6 (cadangan bila posisi dock belum diketahui)
            if (Layout.V) p = SidePlace(sz, false);
            else p = new Point(ClampX(p.X, sz.Width), BottomY(sz.Height, p.Y + sz.Height - 6));
            MoveNow(p.X, p.Y);
            SetWpfPos(p.X, p.Y);
            double target = p.Y;
            UpdateLayout();
            MoveNow(p.X, target);
            SetWpfPos(p.X, target);
            UpdateLayout();
            anchorBottom = target + ActualHeight;
            anchorRight = AnchorRight ? p.X + ActualWidth : -1;
            anchorCenter = AnchorCenter ? p.X + ActualWidth / 2 : -1;
            ApplySurface();
            shownAt = DateTime.Now;
            // geser masuk dari arah dock (bawah, atau samping untuk dock kiri/kanan), tanpa fade:
            // memudarkan jendela transparan memaksa seluruh panel digambar ulang tiap frame, menggeser jendela murah.
            Point from = SlideOffset(p, SlideDistance);
            slideTarget = p;
            slidePending = true;
            MoveNow(from.X, from.Y);          // frame pertama sudah di titik awal (tidak melompat dari posisi akhir)
            Opacity = 1;
            Activate();
            // frame pertama setelah tampil butuh ~100 ms untuk digambar: mulai geser SETELAH frame itu jadi,
            // supaya animasi tidak "terlewat" separuh lalu tersentak di akhir.
            int ticks = 0, gen = ++openGen;
            EventHandler onFrame = null;
            onFrame = delegate
            {
                if (++ticks < 2) return;
                CompositionTarget.Rendering -= onFrame;
                if (gen != openGen) return;
                slidePending = false;
                if (closing || !IsVisible) return;
                Glide(SlideOffset(slideTarget, SlideDistance), slideTarget, 260, false, null);
            };
            CompositionTarget.Rendering += onFrame;
        }

        // titik awal/akhir geser: dari arah dock
        static Point SlideOffset(Point p, double d)
        {
            if (Layout.Side == 1) return new Point(p.X - d, p.Y);
            if (Layout.Side == 2) return new Point(p.X + d, p.Y);
            return new Point(p.X, p.Y + d);
        }

        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        double DeviceScale()
        {
            PresentationSource ps = PresentationSource.FromVisual(this);
            return ps != null ? ps.CompositionTarget.TransformToDevice.M11 : 1;
        }

        // pindahkan jendela langsung (piksel layar, x & y sekaligus) tanpa melewati sistem layout WPF
        void MoveNow(double x, double y)
        {
            IntPtr h = new WindowInteropHelper(this).Handle;
            curPos = new Point(x, y);
            if (h == IntPtr.Zero) { SetWpfPos(x, y); return; }
            double k = TargetScale > 0 ? TargetScale : DeviceScale();
            SetWindowPos(h, IntPtr.Zero, (int)Math.Round(x * k), (int)Math.Round(y * k), 0, 0, 0x0001 | 0x0004 | 0x0010);
        }

        // gerak halus: posisi dihitung dari waktu yang benar-benar berlalu tiap frame layar,
        // jadi tetap mulus & selesai tepat waktu walau ada frame yang terlambat
        int glideGen;
        Point curPos;
        void Glide(Point from, Point to, int ms, bool accelerate, Action done)
        {
            int gen = ++glideGen;
            Stopwatch sw = Stopwatch.StartNew();
            AnimClock clock = new AnimClock();
            EventHandler step = null;
            step = delegate
            {
                if (gen != glideGen) { CompositionTarget.Rendering -= step; return; }
                double t = Math.Min(1, clock.Tick() / ms);
                double e = accelerate ? t * t * t : 1 - Math.Pow(1 - t, 3);      // ease-in (tutup) / ease-out (buka)
                MoveNow(from.X + (to.X - from.X) * e, from.Y + (to.Y - from.Y) * e);
                if (t < 1) return;
                CompositionTarget.Rendering -= step;
                MoveNow(to.X, to.Y);
                SetWpfPos(to.X, to.Y);
                if (done != null) done();
            };
            CompositionTarget.Rendering += step;
        }

        public void HidePanel()
        {
            if (!IsOpen) return;
            HiddenAt = DateTime.Now;
            closing = true;
            slidePending = false;
            ++openGen;
            BeginAnimation(Window.TopProperty, null);
            BeginAnimation(Window.OpacityProperty, null);
            // geser turun (atau kembali ke arah dock / pil jam) lalu sembunyikan
            Point cur = curPos;
            Glide(cur, OpenOffset(cur, SlideDistance), 170, true, delegate
            {
                if (!closing) return;            // sudah dibuka lagi di tengah animasi
                // jendela transparan menyimpan gambar terakhirnya & menampilkannya lagi sesaat ketika dibuka ulang.
                // Kosongkan dulu (opacity 0), tunggu frame itu tergambar, baru sembunyikan.
                Opacity = 0;
                int ticks = 0;
                EventHandler onFrame = null;
                onFrame = delegate
                {
                    if (++ticks < 3) return;
                    CompositionTarget.Rendering -= onFrame;
                    if (!closing) return;
                    Hide();
                    closing = false;
                };
                CompositionTarget.Rendering += onFrame;
            });
        }
    }

    // ----- daftar Start (hanya app yang Anda tambahkan) -----
    static class StartStore
    {
        static readonly string FileP = System.IO.Path.Combine(Store.Dir, "start.txt");
        static readonly string RbFlag = System.IO.Path.Combine(Store.Dir, "start-rb.flag");
        public const string RecycleTarget = "shell:RecycleBinFolder";

        public static List<PinItem> Load()
        {
            List<PinItem> l = new List<PinItem>();
            if (!File.Exists(FileP)) return l;
            foreach (string line in File.ReadAllLines(FileP))
            {
                int i = line.IndexOf('|');
                if (i <= 0) continue;
                PinItem p = new PinItem();
                p.Target = line.Substring(0, i);
                p.Name = line.Substring(i + 1);
                if (p.Target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) || File.Exists(p.Target) || Directory.Exists(p.Target))
                    l.Add(p);   // shortcut yang sudah dihapus otomatis hilang
            }
            // Recycle Bin jadi item Start biasa (bisa diseret); disisipkan sekali di posisi pertama
            if (!File.Exists(RbFlag))
            {
                if (!l.Any(x => string.Equals(x.Target, RecycleTarget, StringComparison.OrdinalIgnoreCase)))
                {
                    PinItem rb = new PinItem();
                    rb.Target = RecycleTarget;
                    rb.Name = "Recycle Bin";
                    l.Insert(0, rb);
                    Save(l);
                }
                try { Directory.CreateDirectory(Store.Dir); File.WriteAllText(RbFlag, "1"); } catch { }
            }
            return l;
        }

        static void Save(List<PinItem> l)
        {
            Directory.CreateDirectory(Store.Dir);
            File.WriteAllLines(FileP, l.Select(p => p.Target + "|" + p.Name).ToArray());
        }

        // simpan urutan baru (hasil seret di Start); item yang tidak ada di daftar tetap di belakang
        public static void Reorder(List<string> order)
        {
            List<PinItem> l = Load();
            List<PinItem> res = new List<PinItem>();
            foreach (string t in order)
            {
                int i = l.FindIndex(p => string.Equals(p.Target, t, StringComparison.OrdinalIgnoreCase));
                if (i < 0) continue;
                res.Add(l[i]);
                l.RemoveAt(i);
            }
            res.AddRange(l);
            Save(res);
        }

        public static bool Contains(string target)
        {
            return Load().Any(p => string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase));
        }

        public static void Add(string target, string name)
        {
            List<PinItem> l = Load();
            if (l.Any(p => string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase))) return;
            PinItem n = new PinItem();
            n.Target = target;
            n.Name = name;
            l.Add(n);
            Save(l);
        }

        public static void Remove(string target)
        {
            Save(Load().Where(p => !string.Equals(p.Target, target, StringComparison.OrdinalIgnoreCase)).ToList());
        }
    }

    // ----- cari file lewat indeks Windows Search -----
    static class FileSearch
    {
        public static List<string> Query(string q, int max)
        {
            try
            {
                string clean = q.Replace("'", "''").Replace("%", "").Replace("_", " ");
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).Replace('\\', '/');
                string sql = "SELECT TOP " + max + " System.ItemPathDisplay FROM SYSTEMINDEX WHERE SCOPE='file:" + home +
                             "' AND System.ItemNameDisplay LIKE '%" + clean + "%' ORDER BY System.DateModified DESC";
                List<string> l = new List<string>();
                using (OleDbConnection c = new OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';"))
                {
                    c.Open();
                    using (OleDbCommand cmd = new OleDbCommand(sql, c))
                    using (OleDbDataReader r = cmd.ExecuteReader())
                    {
                        while (r.Read())
                        {
                            object v = r[0];
                            if (v != null && v != DBNull.Value) l.Add(v.ToString());
                        }
                    }
                }
                return l;
            }
            catch { return null; }
        }
    }

    // ----- info sistem: volume, kecerahan, Wi-Fi, baterai, disk -----
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice dev);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr p);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr p);
        [PreserveSig] int GetChannelCount(out uint c);
        [PreserveSig] int SetMasterVolumeLevel(float l, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float l, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float l);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float l);
        [PreserveSig] int SetChannelVolumeLevel(uint ch, float l, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float l, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint ch, out float l);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float l);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool m, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool m);
    }

    static class SysInfo
    {
        static IAudioEndpointVolume vol;

        static IAudioEndpointVolume Vol()
        {
            if (vol != null) return vol;
            try
            {
                IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                IMMDevice dev;
                if (en.GetDefaultAudioEndpoint(0, 1, out dev) != 0 || dev == null) return null;
                Guid iid = typeof(IAudioEndpointVolume).GUID;
                object o;
                if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) return null;
                vol = (IAudioEndpointVolume)o;
            }
            catch { vol = null; }
            return vol;
        }

        public static void ResetAudio() { vol = null; }

        public static double Volume()
        {
            IAudioEndpointVolume v = Vol();
            float f;
            if (v == null || v.GetMasterVolumeLevelScalar(out f) != 0) return -1;
            return f;
        }

        public static void SetVolume(double x)
        {
            IAudioEndpointVolume v = Vol();
            if (v == null) return;
            Guid g = Guid.Empty;
            v.SetMasterVolumeLevelScalar((float)Math.Max(0, Math.Min(1, x)), ref g);
            if (x > 0.001) v.SetMute(false, ref g);
        }

        public static bool Muted()
        {
            IAudioEndpointVolume v = Vol();
            bool m = false;
            if (v != null) v.GetMute(out m);
            return m;
        }

        public static void SetMute(bool m)
        {
            IAudioEndpointVolume v = Vol();
            if (v == null) return;
            Guid g = Guid.Empty;
            v.SetMute(m, ref g);
        }

        public static int Brightness()
        {
            try
            {
                using (System.Management.ManagementObjectSearcher s = new System.Management.ManagementObjectSearcher(
                    new System.Management.ManagementScope(@"root\WMI"), new System.Management.SelectQuery("WmiMonitorBrightness")))
                {
                    foreach (System.Management.ManagementObject o in s.Get()) return Convert.ToInt32(o["CurrentBrightness"]);
                }
            }
            catch { }
            return -1;
        }

        public static void SetBrightness(int v)
        {
            try
            {
                using (System.Management.ManagementObjectSearcher s = new System.Management.ManagementObjectSearcher(
                    new System.Management.ManagementScope(@"root\WMI"), new System.Management.SelectQuery("WmiMonitorBrightnessMethods")))
                {
                    foreach (System.Management.ManagementObject o in s.Get())
                    {
                        o.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)Math.Max(0, Math.Min(100, v)) });
                        break;
                    }
                }
            }
            catch { }
        }

        public static string Ssid()
        {
            List<WifiNet> nat = Wifi.NativeNetworks();
            if (nat != null)
            {
                WifiNet c = nat.FirstOrDefault(x => x.Connected);
                return c != null ? c.Ssid : null;
            }
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("netsh", "wlan show interfaces");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    string o = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(3000);
                    Match m = Regex.Match(o, @"^\s*SSID\s*:\s*(.+)$", RegexOptions.Multiline);
                    if (m.Success) return m.Groups[1].Value.Trim();
                }
            }
            catch { }
            return null;
        }

        public static string BatteryText()
        {
            WF.PowerStatus ps = WF.SystemInformation.PowerStatus;
            if ((ps.BatteryChargeStatus & WF.BatteryChargeStatus.NoSystemBattery) != 0 || ps.BatteryLifePercent > 1.0f) return "No battery";
            int pct = (int)Math.Round(ps.BatteryLifePercent * 100);
            return pct + "%" + (ps.PowerLineStatus == WF.PowerLineStatus.Online ? " (charging)" : "");
        }

        // ikon baterai sesuai isi (0-100% dalam 11 tingkat), versi petir saat mengisi daya
        public static string BatteryGlyph()
        {
            WF.PowerStatus ps = WF.SystemInformation.PowerStatus;
            if ((ps.BatteryChargeStatus & WF.BatteryChargeStatus.NoSystemBattery) != 0 || ps.BatteryLifePercent > 1.0f) return "\uE83E";
            int lvl = Math.Max(0, Math.Min(10, (int)Math.Round(ps.BatteryLifePercent * 10)));
            if (ps.PowerLineStatus == WF.PowerLineStatus.Online)
                return lvl == 10 ? "\uEA93" : lvl == 9 ? "\uE83E" : ((char)(0xE85A + lvl)).ToString();
            return lvl == 10 ? "\uE83F" : ((char)(0xE850 + lvl)).ToString();
        }

        public static string DiskText()
        {
            try
            {
                DriveInfo d = new DriveInfo("C");
                return (d.AvailableFreeSpace / 1073741824.0).ToString("0") + " GB free of " + (d.TotalSize / 1073741824.0).ToString("0") + " GB";
            }
            catch { return "-"; }
        }
    }

    // ----- slider datar bergaya dock -----
    class FlatSlider : Grid
    {
        public Action<double> Changed;
        public Action<double> Committed;
        double val;
        readonly Border track = new Border();
        readonly Border fill = new Border();
        readonly Border thumb = new Border();
        readonly bool vertical;

        public FlatSlider() : this(false) { }

        // vertical = slider tegak berbentuk pil (terisi dari bawah), untuk popup di samping dock kiri/kanan
        public FlatSlider(bool vertical)
        {
            this.vertical = vertical;
            Background = Brushes.Transparent;
            Cursor = Cursors.Hand;
            Brush accent = new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF));
            if (vertical)
            {
                Width = 46;
                track.Background = UI.Ink(0x26);
                fill.Background = accent;
                fill.VerticalAlignment = VerticalAlignment.Bottom;
                track.Child = fill;
                Children.Add(track);
                SizeChanged += delegate { Layout(); };
                MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { CaptureMouse(); FromMouse(e); };
                MouseMove += delegate(object s, MouseEventArgs e) { if (IsMouseCaptured) FromMouse(e); };
                MouseLeftButtonUp += delegate
                {
                    if (!IsMouseCaptured) return;
                    ReleaseMouseCapture();
                    if (Committed != null) Committed(val);
                };
                return;
            }
            Height = 26;
            track.Height = 4;
            track.CornerRadius = new CornerRadius(2);
            track.Background = UI.Ink(0x50);
            track.VerticalAlignment = VerticalAlignment.Center;
            track.Margin = new Thickness(8, 0, 8, 0);
            fill.Height = 4;
            fill.CornerRadius = new CornerRadius(2);
            fill.Background = accent;
            fill.HorizontalAlignment = HorizontalAlignment.Left;
            fill.VerticalAlignment = VerticalAlignment.Center;
            fill.Margin = new Thickness(8, 0, 0, 0);
            thumb.Width = 16;
            thumb.Height = 16;
            thumb.CornerRadius = new CornerRadius(8);
            thumb.Background = Brushes.White;
            thumb.BorderBrush = accent;
            thumb.BorderThickness = new Thickness(3);
            thumb.HorizontalAlignment = HorizontalAlignment.Left;
            thumb.VerticalAlignment = VerticalAlignment.Center;
            Children.Add(track);
            Children.Add(fill);
            Children.Add(thumb);
            SizeChanged += delegate { Layout(); };
            MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { CaptureMouse(); FromMouse(e); };
            MouseMove += delegate(object s, MouseEventArgs e) { if (IsMouseCaptured) FromMouse(e); };
            MouseLeftButtonUp += delegate
            {
                if (!IsMouseCaptured) return;
                ReleaseMouseCapture();
                if (Committed != null) Committed(val);
            };
        }

        public double Value
        {
            get { return val; }
            set { val = Math.Max(0, Math.Min(1, value)); Layout(); }
        }

        void FromMouse(MouseEventArgs e)
        {
            if (vertical)
            {
                if (ActualHeight <= 0) return;
                Value = 1 - e.GetPosition(this).Y / ActualHeight;
                if (Changed != null) Changed(val);
                return;
            }
            double w = ActualWidth - 16;
            if (w <= 0) return;
            Value = (e.GetPosition(this).X - 8) / w;
            if (Changed != null) Changed(val);
        }

        void Layout()
        {
            if (vertical)
            {
                track.Clip = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight), 14, 14);
                fill.Height = ActualHeight * val;
                return;
            }
            double w = Math.Max(0, ActualWidth - 16);
            fill.Width = w * val;
            thumb.Margin = new Thickness(w * val, 0, 0, 0);
        }
    }

    // ----- aksi daya -----
    static class Power
    {
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

        static void RunCmd(string exe, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                Process.Start(psi);
            }
            catch (Exception ex) { MessageBox.Show(ex.Message, "SlideDock"); }
        }

        // Laptop ini memakai Modern Standby (S0): mematikan layar = masuk sleep.
        public static void Sleep()
        {
            Thread.Sleep(400);
            SendMessage((IntPtr)0xFFFF, 0x0112, (IntPtr)0xF170, (IntPtr)2);
        }

        public static void Hibernate() { RunCmd("shutdown.exe", "/h"); }
        public static void Restart()
        {
            if (UpdatePending() && InitiateWithUpdates(0x4)) return;     // SHUTDOWN_RESTART
            RunCmd("shutdown.exe", "/r /t 0");
        }

        public static void Shutdown()
        {
            if (UpdatePending() && InitiateWithUpdates(0x8)) return;     // SHUTDOWN_POWEROFF
            RunCmd("shutdown.exe", "/s /t 0");
        }

        // ada update Windows yang menunggu restart? (penanda resmi Windows Update / servicing)
        public static bool UpdatePending()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
                    if (k != null) return true;
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"))
                    if (k != null) return true;
            }
            catch { }
            return false;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        struct TOKEN_PRIV { public int Count; public long Luid; public int Attr; }
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr h, int access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool LookupPrivilegeValue(string sys, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIV ns, int len, IntPtr prev, IntPtr ret);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint InitiateShutdown(string machine, string message, uint grace, uint flags, uint reason);

        // sama seperti "Update and restart/shut down" di Start Windows
        static bool InitiateWithUpdates(uint mode)
        {
            try
            {
                IntPtr tok;
                if (OpenProcessToken(Process.GetCurrentProcess().Handle, 0x28, out tok))
                {
                    TOKEN_PRIV tp = new TOKEN_PRIV();
                    tp.Count = 1;
                    LookupPrivilegeValue(null, "SeShutdownPrivilege", out tp.Luid);
                    tp.Attr = 2;                                              // SE_PRIVILEGE_ENABLED
                    AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                    Native.CloseHandle(tok);
                }
                uint flags = mode | 0x40;                                      // SHUTDOWN_INSTALL_UPDATES
                uint reason = 0x80000000 | 0x00020000 | 0x00000003;           // terencana, OS, upgrade
                return InitiateShutdown(null, null, 0, flags, reason) == 0;
            }
            catch { return false; }
        }
    }

    // ----- elemen bersama untuk Start & Search -----
    static class Tiles
    {
        public static TextBlock Header(string text)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.Foreground = UI.Ink(0xB0);
            t.FontSize = 12.5;
            t.FontWeight = FontWeights.SemiBold;
            t.FontFamily = UI.Text;
            t.Margin = new Thickness(8, 10, 0, 4);
            return t;
        }

        public static TextBlock Note(string text)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.Foreground = UI.Ink(0x90);
            t.FontSize = 13;
            t.FontFamily = UI.Text;
            t.TextWrapping = TextWrapping.Wrap;
            t.Margin = new Thickness(8, 4, 8, 6);
            return t;
        }

        public static Border App(string name, ImageSource icon, Action click)
        {
            Border tile = new Border();
            tile.Width = 92;
            tile.Height = 88;
            tile.Margin = new Thickness(2);
            tile.CornerRadius = new CornerRadius(14);
            tile.Background = Brushes.Transparent;
            tile.Cursor = Cursors.Hand;
            tile.ToolTip = name;
            UI.Hover(tile, 0x30);
            StackPanel sp = new StackPanel();
            sp.VerticalAlignment = VerticalAlignment.Center;
            Image img = new Image();
            img.Width = 36;
            img.Height = 36;
            img.Source = icon;
            img.Margin = new Thickness(0, 0, 0, 6);
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            TextBlock tb = new TextBlock();
            tb.Text = name;
            tb.Foreground = UI.Fg;
            tb.FontSize = 11.5;
            tb.FontFamily = UI.Text;
            tb.TextAlignment = TextAlignment.Center;
            tb.TextTrimming = TextTrimming.CharacterEllipsis;
            tb.MaxWidth = 84;
            tb.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(img);
            sp.Children.Add(tb);
            tile.Child = sp;
            tile.MouseLeftButtonUp += delegate { click(); };
            return tile;
        }

        public static Border Row(string glyph, string title, string sub, ImageSource icon, Action click)
        {
            Border b = new Border();
            b.CornerRadius = new CornerRadius(10);
            b.Padding = new Thickness(10, 7, 10, 7);
            b.Margin = new Thickness(2, 1, 2, 1);
            b.Background = Brushes.Transparent;
            b.Cursor = Cursors.Hand;
            UI.Hover(b, 0x30);
            StackPanel row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            FrameworkElement ic;
            if (icon != null)
            {
                Image img = new Image();
                img.Source = icon;
                img.Width = 22;
                img.Height = 22;
                ic = img;
            }
            else ic = UI.Glyph(glyph ?? "", 16);
            ic.Width = 24;
            row.Children.Add(ic);
            StackPanel txt = new StackPanel();
            txt.Margin = new Thickness(10, 0, 0, 0);
            TextBlock t = new TextBlock();
            t.Text = title;
            t.Foreground = UI.Fg;
            t.FontSize = 13.5;
            t.FontFamily = UI.Text;
            txt.Children.Add(t);
            if (!string.IsNullOrEmpty(sub))
            {
                TextBlock s = new TextBlock();
                s.Text = sub;
                s.Foreground = UI.Ink(0x90);
                s.FontSize = 11;
                s.FontFamily = UI.Text;
                s.TextTrimming = TextTrimming.CharacterEllipsis;
                s.MaxWidth = 560;
                txt.Children.Add(s);
            }
            row.Children.Add(txt);
            b.Child = row;
            b.MouseLeftButtonUp += delegate { click(); };
            return b;
        }

        public static void Menu(FrameworkElement el, params object[] labelsAndActions)
        {
            ContextMenu cm = new ContextMenu();
            for (int i = 0; i + 1 < labelsAndActions.Length; i += 2)
            {
                MenuItem mi = new MenuItem();
                mi.Header = labelsAndActions[i];
                Action a = (Action)labelsAndActions[i + 1];
                mi.Click += delegate { a(); };
                cm.Items.Add(mi);
            }
            el.ContextMenu = cm;
        }

        // aman untuk path yang sangat panjang (> 260 karakter)
        public static string SafeName(string path)
        {
            int i = path.LastIndexOfAny(new char[] { '\\', '/' });
            return i >= 0 ? path.Substring(i + 1) : path;
        }

        public static string SafeDir(string path)
        {
            int i = path.LastIndexOfAny(new char[] { '\\', '/' });
            return i > 0 ? path.Substring(0, i) : "";
        }

        public static void OpenLocation(string path)
        {
            try { Process.Start("explorer.exe", "/select,\"" + path + "\""); } catch { }
        }
    }

    // ----- Search: cari app, file, web (seperti Search di taskbar lama) -----
    class SearchWindow : Popover
    {
        readonly TextBox search = new TextBox();
        readonly TextBlock hint = new TextBlock();
        readonly StackPanel content = new StackPanel();
        readonly ScrollViewer sv = new ScrollViewer();
        readonly DispatcherTimer fileTimer = new DispatcherTimer();
        StackPanel fileList;
        List<AppEntry> visibleApps = new List<AppEntry>();
        int searchSeq;

        public SearchWindow()
        {
            SizeToContent = SizeToContent.Manual;
            Width = 740;
            Height = 540;

            Border card = UI.Card(24, 16);
            Grid root = new Grid();
            root.Margin = new Thickness(18, 16, 18, 14);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            Border sBox = new Border();
            sBox.CornerRadius = new CornerRadius(14);
            sBox.Background = UI.Ink(0x26);
            sBox.Padding = new Thickness(12, 9, 14, 9);
            sBox.Margin = new Thickness(0, 0, 0, 8);
            Grid sGrid = new Grid();
            sGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            sGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            TextBlock lens = UI.Glyph("", 15);
            lens.Opacity = 0.7;
            lens.Margin = new Thickness(0, 0, 10, 0);
            sGrid.Children.Add(lens);
            search.Background = Brushes.Transparent;
            search.BorderThickness = new Thickness(0);
            search.Foreground = UI.Fg;
            search.CaretBrush = UI.Fg;
            search.FontSize = 15;
            search.FontFamily = UI.Text;
            hint.Text = "Search apps, files, or the web";
            hint.Foreground = UI.Ink(0x99);
            hint.FontSize = 15;
            hint.FontFamily = UI.Text;
            hint.IsHitTestVisible = false;
            hint.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(search, 1);
            Grid.SetColumn(hint, 1);
            sGrid.Children.Add(search);
            sGrid.Children.Add(hint);
            sBox.Child = sGrid;
            root.Children.Add(sBox);

            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.Content = content;
            Grid.SetRow(sv, 1);
            root.Children.Add(sv);
            card.Child = root;
            Content = card;

            fileTimer.Interval = TimeSpan.FromMilliseconds(300);
            fileTimer.Tick += delegate { fileTimer.Stop(); StartFileSearch(); };
            search.TextChanged += delegate
            {
                hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                Rebuild();
                fileTimer.Stop();
                if (search.Text.Trim().Length > 1) fileTimer.Start();
            };
            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                string q = search.Text.Trim();
                if (visibleApps.Count > 0) { HidePanel(); Launcher.Open(visibleApps[0].Target); }
                else if (q.Length > 0) { HidePanel(); WebSearch(q); }
            };
        }

        static void WebSearch(string q)
        {
            Launcher.Open("https://www.google.com/search?q=" + Uri.EscapeDataString(q));
        }

        public void Prewarm() { Catalog.LoadAsync(null); }   // di latar: tidak membekukan dock saat app baru jalan

        public void ShowPanel(double dockTop)
        {
            if (IsOpen) return;
            search.Text = "";
            Rebuild();
            SideAnchor = double.NaN;
            SlideIn(delegate(Size s) { return new Point(AlongX(s.Width, double.NaN), dockTop - s.Height + 6); });
            search.Focus();
        }

        void Rebuild()
        {
            content.Children.Clear();
            fileList = null;
            string q = search.Text.Trim();
            if (q.Length == 0)
            {
                visibleApps = new List<AppEntry>();
                content.Children.Add(Tiles.Note("Type to search apps, your files, or the web."));
                return;
            }

            HashSet<string> seen = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            visibleApps = Catalog.Desktop().Concat(Catalog.All())
                .Where(e => e.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0)
                .OrderBy(e => e.Name.StartsWith(q, StringComparison.CurrentCultureIgnoreCase) ? 0 : 1)
                .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .Where(e => seen.Add(e.Name))
                .Take(18).ToList();

            content.Children.Add(Tiles.Header("App"));
            if (visibleApps.Count == 0) content.Children.Add(Tiles.Note("No matching apps."));
            else
            {
                WrapPanel w = new WrapPanel();
                foreach (AppEntry a in visibleApps)
                {
                    AppEntry e = a;
                    Border t = Tiles.App(e.Name, Icons.For(e.Target), delegate { HidePanel(); Launcher.Open(e.Target); });
                    Tiles.Menu(t,
                        "Add to Start", (Action)delegate { StartStore.Add(e.Target, e.Name); },
                        "Pin to dock", (Action)delegate { PinStore.Add(e.Target, e.Name); });
                    w.Children.Add(t);
                }
                content.Children.Add(w);
            }

            content.Children.Add(Tiles.Header("File"));
            fileList = new StackPanel();
            fileList.Children.Add(Tiles.Note(q.Length < 2 ? "Type at least 2 letters to search files." : "Searching files..."));
            content.Children.Add(fileList);

            content.Children.Add(Tiles.Header("Web"));
            content.Children.Add(Tiles.Row("", "Search the web for \"" + q + "\"", null, null, delegate { HidePanel(); WebSearch(q); }));
        }

        void StartFileSearch()
        {
            string q = search.Text.Trim();
            if (q.Length < 2 || fileList == null) return;
            int seq = ++searchSeq;
            StackPanel target = fileList;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<string> res = FileSearch.Query(q, 8);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (seq != searchSeq || target != fileList) return;
                    target.Children.Clear();
                    if (res == null) target.Children.Add(Tiles.Note("Windows file search is not available."));
                    else if (res.Count == 0) target.Children.Add(Tiles.Note("No matching files."));
                    else foreach (string p in res)
                    {
                        string path = p;
                        Border row = Tiles.Row(null, Tiles.SafeName(path), Tiles.SafeDir(path),
                            Icons.FromPath(path), delegate { HidePanel(); Launcher.Open(path); });
                        Tiles.Menu(row, "Open file location", (Action)delegate { Tiles.OpenLocation(path); });
                        target.Children.Add(row);
                    }
                }));
            });
        }
    }

    // jendela kecil tembus-klik yang membawa ikon saat diseret
    class GhostWin : Window
    {
        public GhostWin(UIElement content) : this(content, 84, 84) { }

        public GhostWin(UIElement content, double winW, double winH)
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            Width = winW;
            Height = winH;
            FrameworkElement fe = content as FrameworkElement;
            if (fe != null) { fe.HorizontalAlignment = HorizontalAlignment.Center; fe.VerticalAlignment = VerticalAlignment.Center; }
            Content = content;
            SourceInitialized += delegate
            {
                IntPtr h = new WindowInteropHelper(this).Handle;
                int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                Native.SetWindowLong(h, Native.GWL_EXSTYLE, ex | 0x20 | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);   // 0x20 = klik tembus
            };
        }
    }

    // ----- Start: app pilihan Anda (70%) + info & daya (30%) -----
    // satu baris di Dock settings: pilihan (Choices), saklar (Toggle) atau tautan (Click)
    class DockSetting
    {
        public string Section, Label;
        public string[] Choices;
        public bool Toggle;
        public Func<int> Get;
        public Action<int> Set;
        public Action Click;
        public bool Input;                     // kotak teks + Save (mis. link kalender)
        public string Placeholder;
        public Action<string> SetText;
    }

    class StartWindow : Popover
    {
        static readonly CultureInfo Id = new CultureInfo("en-US");
        readonly WrapPanel grid = new WrapPanel();
        readonly TextBlock leftTitle = new TextBlock();
        readonly TextBlock addText = new TextBlock();
        readonly TextBox filter = new TextBox();
        readonly Border filterBox = new Border();
        readonly ScrollViewer sv = new ScrollViewer();
        readonly TextBlock greet = new TextBlock();
        readonly TextBlock clock = new TextBlock();
        readonly TextBlock date = new TextBlock();
        readonly TextBlock wifiInfo = new TextBlock();
        readonly TextBlock batInfo = new TextBlock();
        readonly TextBlock batGlyph = UI.Glyph("\uE83F", 14);
        readonly TextBlock diskInfo = new TextBlock();
        readonly DispatcherTimer clockTimer = new DispatcherTimer();
        bool addMode;
        readonly WrapPanel trayWrap = new WrapPanel();

        // Dock settings: menggantikan daftar app (kiri) & tombol daya (kanan bawah) sampai "Done" diklik.
        // Tiap pilihan langsung berlaku.
        public Func<List<DockSetting>> SettingsProvider;
        bool settingsMode;
        Grid headRow;
        readonly ScrollViewer settingsScroll = new ScrollViewer();
        readonly StackPanel settingsList = new StackPanel();
        UniformGrid powerGrid;
        readonly Border doneBtn = new Border();
        Border dockSettingsRow;

        public StartWindow()
        {
            SizeToContent = SizeToContent.Manual;
            Width = 840;
            Height = 560;
            FixedSize = true;

            Border card = UI.Card(24, 16);
            Grid root = new Grid();
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });

            // ---- kiri: app ----
            Grid left = new Grid();
            left.Margin = new Thickness(18, 16, 12, 14);
            left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            Grid head = new Grid();
            headRow = head;
            head.Margin = new Thickness(6, 0, 0, 8);
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            leftTitle.Foreground = UI.Fg;
            leftTitle.FontSize = 16;
            leftTitle.FontWeight = FontWeights.SemiBold;
            leftTitle.FontFamily = UI.Text;
            leftTitle.VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(leftTitle);
            Border addBtn = new Border();
            addBtn.CornerRadius = new CornerRadius(10);
            addBtn.Padding = new Thickness(12, 6, 12, 6);
            addBtn.Background = UI.Ink(0x26);
            addBtn.Cursor = Cursors.Hand;
            addText.Foreground = UI.Fg;
            addText.FontSize = 12.5;
            addText.FontFamily = UI.Text;
            addBtn.Child = addText;
            addBtn.MouseEnter += delegate { addBtn.Background = UI.Ink(0x40); };
            addBtn.MouseLeave += delegate { addBtn.Background = UI.Ink(0x26); };
            addBtn.MouseLeftButtonUp += delegate
            {
                addMode = !addMode;
                filter.Text = "";
                Rebuild();
                if (addMode) filter.Focus();
            };
            Grid.SetColumn(addBtn, 1);
            head.Children.Add(addBtn);
            left.Children.Add(head);

            filterBox.CornerRadius = new CornerRadius(12);
            filterBox.Background = UI.Ink(0x20);
            filterBox.Padding = new Thickness(12, 7, 12, 7);
            filterBox.Margin = new Thickness(4, 0, 4, 8);
            filter.Background = Brushes.Transparent;
            filter.BorderThickness = new Thickness(0);
            filter.Foreground = UI.Fg;
            filter.CaretBrush = UI.Fg;
            filter.FontSize = 13.5;
            filter.FontFamily = UI.Text;
            filter.ToolTip = "Filter apps";
            filterBox.Child = filter;
            filter.TextChanged += delegate { if (addMode) Rebuild(); };
            Grid.SetRow(filterBox, 1);
            left.Children.Add(filterBox);

            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.Content = grid;
            // lebar tile mengikuti lebar area: kolom mengisi penuh, tanpa sisa ruang kosong di kanan
            sv.ScrollChanged += delegate(object s, ScrollChangedEventArgs e) { if (e.ViewportWidthChange != 0) FitTiles(); };
            Grid.SetRow(sv, 2);
            left.Children.Add(sv);
            settingsScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            settingsScroll.Content = settingsList;
            // scroll bawaan (3 baris = 48 px per putaran) terasa terlalu cepat di daftar pengaturan: 20 px per putaran
            settingsScroll.PreviewMouseWheel += delegate(object o, MouseWheelEventArgs e)
            {
                e.Handled = true;
                settingsScroll.ScrollToVerticalOffset(settingsScroll.VerticalOffset - e.Delta / 120.0 * 20);
            };
            settingsList.Margin = new Thickness(6, 0, 14, 8);
            settingsScroll.Visibility = Visibility.Collapsed;
            Grid.SetRowSpan(settingsScroll, 3);
            left.Children.Add(settingsScroll);
            root.Children.Add(left);

            // ---- kanan: info & daya ----
            Border right = new Border();
            right.CornerRadius = new CornerRadius(0, 23, 23, 0);
            right.Background = UI.Ink(0x14);
            right.BorderBrush = UI.Ink(0x22);
            right.BorderThickness = new Thickness(1, 0, 0, 0);
            right.Padding = new Thickness(18, 20, 18, 16);
            Grid.SetColumn(right, 1);
            DockPanel rp = new DockPanel();

            StackPanel power = new StackPanel();
            DockPanel.SetDock(power, Dock.Bottom);
            TextBlock pt = new TextBlock();
            pt.Visibility = Visibility.Collapsed;
            pt.Foreground = UI.Ink(0xB0);
            pt.FontSize = 12;
            pt.FontWeight = FontWeights.SemiBold;
            pt.FontFamily = UI.Text;
            pt.Margin = new Thickness(2, 0, 0, 6);
            power.Children.Add(pt);
            UniformGrid pg = new UniformGrid();
            pg.Columns = 4;
            pg.Children.Add(PowerButton("", "Sleep", Power.Sleep));
            pg.Children.Add(PowerButton("", "Hibernate", Power.Hibernate));
            restartBtn = (StackPanel)PowerButton("", "Restart", Power.Restart);
            pg.Children.Add(restartBtn);
            shutdownBtn = (StackPanel)PowerButton("", "Shut down", Power.Shutdown);
            pg.Children.Add(shutdownBtn);
            power.Children.Add(pg);
            powerGrid = pg;
            doneBtn.CornerRadius = new CornerRadius(12);
            doneBtn.Height = 40;
            doneBtn.Cursor = Cursors.Hand;
            doneBtn.Background = new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF));
            doneBtn.MouseEnter += delegate { doneBtn.Background = new SolidColorBrush(Color.FromRgb(0x7D, 0xD8, 0xFF)); };
            doneBtn.MouseLeave += delegate { doneBtn.Background = new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)); };
            TextBlock dt = new TextBlock();
            dt.Text = "Done";
            dt.FontSize = 13.5;
            dt.FontWeight = FontWeights.SemiBold;
            dt.FontFamily = UI.Text;
            dt.Foreground = Brushes.Black;
            dt.HorizontalAlignment = HorizontalAlignment.Center;
            dt.VerticalAlignment = VerticalAlignment.Center;
            doneBtn.Child = dt;
            doneBtn.Visibility = Visibility.Collapsed;
            doneBtn.MouseLeftButtonUp += delegate { SetSettingsMode(false); };
            power.Children.Add(doneBtn);
            rp.Children.Add(power);

            StackPanel info = new StackPanel();
            greet.Foreground = UI.Ink(0xC0);
            greet.FontSize = 13;
            greet.FontFamily = UI.Text;
            clock.Foreground = UI.Fg;
            clock.FontSize = 40;
            clock.FontWeight = FontWeights.SemiBold;
            clock.FontFamily = UI.Text;
            clock.Margin = new Thickness(0, 2, 0, 0);
            date.Foreground = UI.Ink(0xC0);
            date.FontSize = 12.5;
            date.FontFamily = UI.Text;
            date.TextWrapping = TextWrapping.Wrap;
            // pojok kanan atas: PC settings, Dock settings & Task Manager cukup sebagai ikon
            Grid top = new Grid();
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            greet.VerticalAlignment = VerticalAlignment.Center;
            greet.TextTrimming = TextTrimming.CharacterEllipsis;
            top.Children.Add(greet);
            StackPanel icons = new StackPanel();
            icons.Orientation = Orientation.Horizontal;
            icons.Margin = new Thickness(0, -6, -6, 0);
            top.Margin = new Thickness(0, 0, 0, 2);
            Border pcBtn = IconBtn("\uE713", "PC settings");
            UI.Hover(pcBtn, 0x30);
            pcBtn.MouseLeftButtonUp += delegate { HidePanel(); Launcher.Open("ms-settings:"); };
            icons.Children.Add(pcBtn);
            dockSettingsRow = IconBtn("\uE771", "Dock settings");
            dockSettingsRow.MouseEnter += delegate { if (!settingsMode) dockSettingsRow.Background = UI.Ink(0x30); };
            dockSettingsRow.MouseLeave += delegate { if (!settingsMode) dockSettingsRow.Background = Brushes.Transparent; };
            dockSettingsRow.MouseLeftButtonUp += delegate { SetSettingsMode(!settingsMode); };
            icons.Children.Add(dockSettingsRow);
            Border tmBtn = IconBtn("\uE9D9", "Task Manager (Ctrl+Shift+Esc)");
            UI.Hover(tmBtn, 0x30);
            tmBtn.MouseLeftButtonUp += delegate { HidePanel(); Launcher.Open("taskmgr.exe"); };
            icons.Children.Add(tmBtn);
            Grid.SetColumn(icons, 1);
            top.Children.Add(icons);
            // di luar area gulir: tidak ikut terpotong (sebelumnya kotak hover terpotong di atas & kanan)
            DockPanel.SetDock(top, Dock.Top);
            rp.Children.Add(top);
            info.Children.Add(clock);
            info.Children.Add(date);
            BuildUpdateBar();
            info.Children.Add(updateBar);
            Border sep = new Border();
            sep.Height = 1;
            sep.Margin = new Thickness(0, 16, 0, 12);
            sep.Background = UI.Ink(0x26);
            info.Children.Add(sep);
            info.Children.Add(InfoRow("", wifiInfo, null));
            info.Children.Add(InfoRow("", batInfo, batGlyph));
            info.Children.Add(InfoRow("", diskInfo, null));
            TextBlock trayTitle = new TextBlock();
            trayTitle.Text = "Running in background";
            trayTitle.Foreground = UI.Ink(0xB0);
            trayTitle.FontSize = 12;
            trayTitle.FontWeight = FontWeights.SemiBold;
            trayTitle.FontFamily = UI.Text;
            trayTitle.Margin = new Thickness(0, 14, 0, 4);
            info.Children.Add(trayTitle);
            trayWrap.MaxWidth = 220;
            trayWrap.Margin = new Thickness(-6, 0, 0, 0);
            info.Children.Add(trayWrap);
            // banyak app di latar belakang: kolom info bisa digulir, tidak pernah menimpa tombol daya / Done
            ScrollViewer isv = new ScrollViewer();
            isv.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            isv.Content = info;
            isv.Margin = new Thickness(0, 0, 0, 10);
            rp.Children.Add(isv);

            right.Child = rp;
            root.Children.Add(right);
            dragLayer.IsHitTestVisible = false;
            Grid.SetColumnSpan(dragLayer, 2);
            root.Children.Add(dragLayer);
            PreviewMouseMove += delegate(object s, MouseEventArgs e) { DragUpdate(e); };
            PreviewMouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { if (DragEnd()) e.Handled = true; };
            LostMouseCapture += delegate(object s, MouseEventArgs e) { if (e.OriginalSource == this && dragging && !ending) { pressed = false; ResetDrag(); } };
            scrollTimer.Interval = TimeSpan.FromMilliseconds(16);
            scrollTimer.Tick += delegate { AutoScroll(); };
            card.Child = root;
            Content = card;

            clockTimer.Interval = TimeSpan.FromSeconds(1);
            clockTimer.Tick += delegate { UpdateClock(); };
            IsVisibleChanged += delegate { if (IsVisible) clockTimer.Start(); else clockTimer.Stop(); };
        }

        // ----- banner "Update available" di kolom kanan Start -----
        public Action OnUpdate;
        readonly Border updateBar = new Border();
        readonly TextBlock updateText = new TextBlock();
        readonly TextBlock updateNotes = new TextBlock();
        readonly Border updateBtn = new Border();
        readonly TextBlock updateBtnText = new TextBlock();

        void BuildUpdateBar()
        {
            updateBar.CornerRadius = new CornerRadius(12);
            updateBar.Margin = new Thickness(0, 14, 0, 0);
            updateBar.Padding = new Thickness(12, 9, 9, 9);
            updateBar.Background = new SolidColorBrush(Color.FromArgb(0x33, 0x60, 0xCD, 0xFF));
            updateBar.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0x60, 0xCD, 0xFF));
            updateBar.BorderThickness = new Thickness(1);
            updateBar.Visibility = Visibility.Collapsed;
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            updateNotes.Foreground = UI.Ink(0xC8);
            updateNotes.FontSize = 11.5;
            updateNotes.FontFamily = UI.Text;
            updateNotes.TextWrapping = TextWrapping.Wrap;
            updateNotes.LineHeight = 16;
            updateNotes.Margin = new Thickness(0, 7, 0, 1);
            updateNotes.Visibility = Visibility.Collapsed;
            updateText.Foreground = UI.Fg;
            updateText.FontSize = 12.5;
            updateText.FontFamily = UI.Text;
            updateText.TextWrapping = TextWrapping.Wrap;
            updateText.VerticalAlignment = VerticalAlignment.Center;
            g.Children.Add(updateText);
            updateBtn.CornerRadius = new CornerRadius(8);
            updateBtn.Padding = new Thickness(12, 5, 12, 6);
            updateBtn.Margin = new Thickness(8, 0, 0, 0);
            updateBtn.Cursor = Cursors.Hand;
            updateBtn.VerticalAlignment = VerticalAlignment.Center;
            updateBtn.Background = new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF));
            updateBtnText.Text = "Update";
            updateBtnText.FontSize = 12.5;
            updateBtnText.FontWeight = FontWeights.SemiBold;
            updateBtnText.FontFamily = UI.Text;
            updateBtnText.Foreground = Brushes.Black;
            updateBtn.Child = updateBtnText;
            updateBtn.MouseLeftButtonUp += delegate { if (OnUpdate != null) OnUpdate(); };
            Grid.SetColumn(updateBtn, 1);
            g.Children.Add(updateBtn);
            StackPanel ub = new StackPanel();
            ub.Children.Add(g);
            ub.Children.Add(updateNotes);
            updateBar.Child = ub;
        }

        // dipanggil setiap status update berubah
        public void RefreshUpdate()
        {
            UpdateInfo u = Updater.Available;
            updateBar.Visibility = u != null ? Visibility.Visible : Visibility.Collapsed;
            if (u != null)
            {
                updateText.Text = Updater.Busy ? "Downloading SlideDock " + u.Ver.ToString(3) + "..." : "SlideDock " + u.Ver.ToString(3) + " is available";
                updateBtn.Visibility = Updater.Busy ? Visibility.Collapsed : Visibility.Visible;
                updateNotes.Text = string.Join("\n", u.Notes.Select(x => "\u2022  " + x).ToArray());
                updateNotes.Visibility = u.Notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            if (settingsMode && IsOpen) RenderSettings();
        }

        static Border IconBtn(string glyph, string tip)
        {
            Border b = new Border();
            b.Width = 32;
            b.Height = 30;
            b.Margin = new Thickness(2, 0, 0, 0);
            b.CornerRadius = new CornerRadius(8);
            b.Background = Brushes.Transparent;
            b.Cursor = Cursors.Hand;
            b.ToolTip = tip;
            b.Child = UI.Glyph(glyph, 14);
            return b;
        }

        FrameworkElement InfoRow(string glyph, TextBlock text, TextBlock icon)
        {
            StackPanel r = new StackPanel();
            r.Orientation = Orientation.Horizontal;
            r.Margin = new Thickness(0, 4, 0, 4);
            TextBlock g = icon ?? UI.Glyph(glyph, 14);
            g.Text = glyph;
            g.Width = 20;
            g.Opacity = 0.85;
            text.Foreground = UI.Fg;
            text.FontSize = 12.5;
            text.FontFamily = UI.Text;
            text.TextWrapping = TextWrapping.Wrap;
            text.MaxWidth = 180;
            text.Margin = new Thickness(10, 0, 0, 0);
            text.VerticalAlignment = VerticalAlignment.Center;
            r.Children.Add(g);
            r.Children.Add(text);
            return r;
        }

        StackPanel restartBtn, shutdownBtn;

        // ada update menunggu: tombol diberi lingkaran oranye & label "Update & ..."
        void UpdatePowerLabels()
        {
            bool up = Power.UpdatePending();
            MarkUpdate(restartBtn, up, "Update & restart", "Restart");
            MarkUpdate(shutdownBtn, up, "Update & shut down", "Shut down");
        }

        static void MarkUpdate(StackPanel sp, bool up, string upLabel, string normal)
        {
            if (sp == null || sp.Children.Count < 2) return;
            Border b = sp.Children[0] as Border;
            TextBlock t = sp.Children[1] as TextBlock;
            if (b != null)
            {
                b.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xA3, 0x3A));
                b.BorderThickness = new Thickness(up ? 2 : 0);
            }
            if (t != null)
            {
                t.Text = up ? upLabel : normal;
                t.Foreground = up ? new SolidColorBrush(Color.FromRgb(0xFF, 0xB8, 0x66)) : UI.Ink(0xC0);
            }
            sp.ToolTip = up ? "Windows updates will be installed" : normal;
        }

        FrameworkElement PowerButton(string glyph, string label, Action act)
        {
            StackPanel sp = new StackPanel();
            sp.Cursor = Cursors.Hand;
            sp.ToolTip = label;
            Border b = new Border();
            b.Width = 40;
            b.Height = 40;
            b.CornerRadius = new CornerRadius(20);
            b.Background = UI.Ink(0x22);
            b.Child = UI.Glyph(glyph, 15);
            b.HorizontalAlignment = HorizontalAlignment.Center;
            sp.MouseEnter += delegate { b.Background = UI.Ink(0x45); };
            sp.MouseLeave += delegate { b.Background = UI.Ink(0x22); };
            TextBlock t = new TextBlock();
            t.Text = label;
            t.Foreground = UI.Ink(0xC0);
            t.FontSize = 10;
            t.FontFamily = UI.Text;
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.TextAlignment = TextAlignment.Center;
            t.TextWrapping = TextWrapping.Wrap;
            t.MaxWidth = 58;
            t.Margin = new Thickness(0, 4, 0, 0);
            sp.Children.Add(b);
            sp.Children.Add(t);
            sp.MouseLeftButtonUp += delegate
            {
                HidePanel();
                Dispatcher.BeginInvoke((Delegate)act, DispatcherPriority.Background);
            };
            return sp;
        }

        void UpdateClock()
        {
            DateTime now = DateTime.Now;
            int h = now.Hour;
            greet.Text = h < 12 ? "Good morning" : h < 18 ? "Good afternoon" : "Good evening";
            clock.Text = now.ToString("HH:mm");
            string d = now.ToString("dddd, d MMMM yyyy", Id);
            date.Text = d.Length > 0 ? char.ToUpper(d[0]) + d.Substring(1) : d;
        }

        // matikan app latar belakang: coba tutup baik-baik dulu, lalu paksa berhenti
        void QuitApp(string exe, string name)
        {
            MessageBoxResult ok = MessageBox.Show("Quit " + name + "?\n\nUnsaved work in this app may be lost.", "SlideDock",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ok != MessageBoxResult.Yes) return;
            int denied = 0;
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    string pe = Native.ExeOf((uint)p.Id);
                    if (pe == null || !string.Equals(pe, exe, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!p.CloseMainWindow() || !p.WaitForExit(1500)) p.Kill();
                }
                catch { denied++; }
                finally { p.Dispose(); }
            }
            if (denied > 0)
                MessageBox.Show(name + " could not be closed completely (it may need administrator rights).", "SlideDock",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            DispatcherTimer t = new DispatcherTimer();
            t.Interval = TimeSpan.FromMilliseconds(900);
            t.Tick += delegate { t.Stop(); if (IsVisible) FillTray(); };
            t.Start();
        }

        // daftar app latar dibaca di thread lain: panel Start tidak menunggu (sebelumnya ~90 ms tiap buka)
        string traySig;
        bool trayBusy;
        void FillTray()
        {
            if (trayBusy) return;
            trayBusy = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<TrayEntry> list;
                try { list = TrayApps.Running(); } catch { list = new List<TrayEntry>(); }
                Dispatcher.BeginInvoke(new Action(delegate { trayBusy = false; ShowTray(list); }), DispatcherPriority.Background);
            });
        }

        void ShowTray(List<TrayEntry> list)
        {
            string sig = string.Join("|", list.Select(x => x.Exe + ":" + x.Tip).ToArray());
            if (sig == traySig && trayWrap.Children.Count > 0) return;   // tidak berubah: jangan gambar ulang
            traySig = sig;
            trayWrap.Children.Clear();
            foreach (TrayEntry t in list)
            {
                TrayEntry e = t;
                if (e.Icon == null) e.Icon = Icons.FromPath(e.Exe);
                Border b = new Border();
                b.Width = 34;
                b.Height = 34;
                b.Margin = new Thickness(1);
                b.CornerRadius = new CornerRadius(9);
                b.Background = Brushes.Transparent;
                b.Cursor = Cursors.Hand;
                b.ToolTip = e.Tip;
                UI.Hover(b, 0x30);
                Image img = new Image();
                img.Source = e.Icon;
                img.Width = 18;
                img.Height = 18;
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                b.Child = img;
                b.MouseLeftButtonUp += delegate { HidePanel(); Launcher.Open(e.Exe); };
                string appName = Native.DescOf(e.Exe);
                Tiles.Menu(b,
                    "Open " + appName, (Action)delegate { HidePanel(); Launcher.Open(e.Exe); },
                    "Quit " + appName, (Action)delegate { QuitApp(e.Exe, appName); },
                    "Open file location", (Action)delegate { HidePanel(); Tiles.OpenLocation(e.Exe); });
                trayWrap.Children.Add(b);
            }
            if (trayWrap.Children.Count == 0)
            {
                TextBlock n = new TextBlock();
                n.Text = "None";
                n.Foreground = UI.Ink(0x90);
                n.FontSize = 12;
                n.FontFamily = UI.Text;
                n.Margin = new Thickness(6, 2, 0, 0);
                trayWrap.Children.Add(n);
            }
        }

        void FillInfo()
        {
            UpdateClock();
            batInfo.Text = "Battery " + SysInfo.BatteryText();
            batGlyph.Text = SysInfo.BatteryGlyph();
            diskInfo.Text = "Disk C: " + SysInfo.DiskText();
            UpdatePowerLabels();
            FillTray();
            wifiInfo.Text = "Wi-Fi: checking...";
            ThreadPool.QueueUserWorkItem(delegate
            {
                string ssid = SysInfo.Ssid();
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    wifiInfo.Text = ssid != null ? "Wi-Fi: " + ssid : "Wi-Fi not connected";
                }));
            });
        }

        void SetSettingsMode(bool on)
        {
            settingsMode = on;
            Visibility apps = on ? Visibility.Collapsed : Visibility.Visible;
            headRow.Visibility = apps;
            filterBox.Visibility = apps;
            sv.Visibility = apps;
            powerGrid.Visibility = apps;
            settingsScroll.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            doneBtn.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            dockSettingsRow.Background = on ? UI.Ink(0x30) : Brushes.Transparent;
            if (on) { RenderSettings(); settingsScroll.ScrollToTop(); }
            else if (addMode) { addMode = false; filter.Text = ""; Rebuild(); }
        }

        public void ShowSettings(double dockTop)
        {
            if (IsOpen) { SetSettingsMode(true); return; }
            ShowPanel(dockTop);
            SetSettingsMode(true);
        }

        // gambar ulang daftar pengaturan (dipanggil setelah tiap perubahan agar pilihan aktif ikut berpindah)
        public void RenderSettings()
        {
            settingsList.Children.Clear();
            TextBlock title = new TextBlock();
            title.Text = "Dock settings";
            title.Foreground = UI.Fg;
            title.FontSize = 16;
            title.FontWeight = FontWeights.SemiBold;
            title.FontFamily = UI.Text;
            title.Margin = new Thickness(0, 6, 0, 2);
            settingsList.Children.Add(title);
            TextBlock hint = new TextBlock();
            hint.Text = "Changes apply right away.";
            hint.Foreground = UI.Ink(0x90);
            hint.FontSize = 12;
            hint.FontFamily = UI.Text;
            settingsList.Children.Add(hint);
            if (SettingsProvider == null) return;
            string section = null;
            foreach (DockSetting s in SettingsProvider())
            {
                if (s.Section != section)
                {
                    section = s.Section;
                    TextBlock h = new TextBlock();
                    h.Text = section.ToUpperInvariant();
                    h.Foreground = UI.Ink(0x90);
                    h.FontSize = 11;
                    h.FontWeight = FontWeights.SemiBold;
                    h.FontFamily = UI.Text;
                    h.Margin = new Thickness(0, 18, 0, 6);
                    settingsList.Children.Add(h);
                }
                settingsList.Children.Add(SettingRow(s));
            }
        }

        FrameworkElement SettingRow(DockSetting s)
        {
            if (s.Input) return InputRow(s);
            Border row = new Border();
            row.CornerRadius = new CornerRadius(12);
            row.Background = UI.Ink(0x14);
            row.Padding = new Thickness(14, 8, 8, 8);
            row.Margin = new Thickness(0, 0, 0, 4);
            row.MinHeight = 46;
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock label = new TextBlock();
            label.Text = s.Label;
            label.Foreground = UI.Fg;
            label.FontSize = 13;
            label.FontFamily = UI.Text;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            g.Children.Add(label);
            row.Child = g;
            if (s.Click != null)
            {
                // tautan: seluruh baris bisa diklik
                row.Cursor = Cursors.Hand;
                row.MouseEnter += delegate { row.Background = UI.Ink(0x2A); };
                row.MouseLeave += delegate { row.Background = UI.Ink(0x14); };
                TextBlock chev = UI.Glyph("\uE76C", 11);
                chev.Opacity = 0.7;
                chev.Margin = new Thickness(0, 0, 6, 0);
                Grid.SetColumn(chev, 1);
                g.Children.Add(chev);
                Action click = s.Click;
                row.MouseLeftButtonUp += delegate { click(); };
                return row;
            }
            if (!s.Toggle && s.Choices == null)
            {
                label.Foreground = UI.Ink(0xB0);   // baris info saja
                label.TextWrapping = TextWrapping.Wrap;
                label.FontSize = 12;
                return row;
            }
            int cur = s.Get != null ? s.Get() : 0;
            FrameworkElement ctl;
            if (s.Toggle) ctl = Switch(cur != 0, delegate { s.Set(cur != 0 ? 0 : 1); RenderSettings(); });
            else
            {
                Border seg = new Border();
                seg.CornerRadius = new CornerRadius(10);
                seg.Background = UI.Ink(0x1E);
                seg.Padding = new Thickness(3);
                StackPanel sp = new StackPanel();
                sp.Orientation = Orientation.Horizontal;
                for (int i = 0; i < s.Choices.Length; i++)
                {
                    int idx = i;
                    bool on = idx == cur;
                    Border b = new Border();
                    b.CornerRadius = new CornerRadius(8);
                    b.Padding = new Thickness(12, 5, 12, 6);
                    b.Cursor = on ? Cursors.Arrow : Cursors.Hand;
                    b.Background = on ? new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)) : Brushes.Transparent;
                    if (!on) UI.Hover(b, 0x26);
                    TextBlock bt = new TextBlock();
                    bt.Text = s.Choices[i];
                    bt.FontSize = 12.5;
                    bt.FontFamily = UI.Text;
                    bt.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
                    bt.Foreground = on ? Brushes.Black : UI.Fg;
                    b.Child = bt;
                    b.MouseLeftButtonUp += delegate { if (idx == cur) return; s.Set(idx); RenderSettings(); };
                    sp.Children.Add(b);
                }
                seg.Child = sp;
                ctl = seg;
            }
            ctl.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(ctl, 1);
            g.Children.Add(ctl);
            return row;
        }

        FrameworkElement InputRow(DockSetting s)
        {
            Border row = new Border();
            row.CornerRadius = new CornerRadius(12);
            row.Background = UI.Ink(0x14);
            row.Padding = new Thickness(14, 10, 10, 10);
            row.Margin = new Thickness(0, 0, 0, 4);
            StackPanel col = new StackPanel();
            TextBlock label = new TextBlock();
            label.Text = s.Label;
            label.Foreground = UI.Fg;
            label.FontSize = 13;
            label.FontFamily = UI.Text;
            label.Margin = new Thickness(0, 0, 0, 8);
            col.Children.Add(label);
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Border box = new Border();
            box.CornerRadius = new CornerRadius(8);
            box.Background = UI.Ink(0x22);
            box.Padding = new Thickness(8, 5, 8, 5);
            Grid inner = new Grid();
            TextBox tb = new TextBox();
            tb.Background = Brushes.Transparent;
            tb.BorderThickness = new Thickness(0);
            tb.Foreground = UI.Fg;
            tb.CaretBrush = UI.Fg;
            tb.FontSize = 12.5;
            tb.FontFamily = UI.Text;
            TextBlock hint = new TextBlock();
            hint.Text = s.Placeholder ?? "";
            hint.Foreground = UI.Ink(0x70);
            hint.FontSize = 12.5;
            hint.FontFamily = UI.Text;
            hint.IsHitTestVisible = false;
            hint.Margin = new Thickness(2, 0, 0, 0);
            hint.VerticalAlignment = VerticalAlignment.Center;
            hint.TextTrimming = TextTrimming.CharacterEllipsis;
            tb.TextChanged += delegate { hint.Visibility = tb.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; };
            inner.Children.Add(tb);
            inner.Children.Add(hint);
            box.Child = inner;
            g.Children.Add(box);
            Border save = new Border();
            save.CornerRadius = new CornerRadius(8);
            save.Padding = new Thickness(14, 5, 14, 6);
            save.Margin = new Thickness(8, 0, 0, 0);
            save.Cursor = Cursors.Hand;
            save.Background = new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF));
            TextBlock st = new TextBlock();
            st.Text = "Save";
            st.FontSize = 12.5;
            st.FontWeight = FontWeights.SemiBold;
            st.FontFamily = UI.Text;
            st.Foreground = Brushes.Black;
            save.Child = st;
            Action go = delegate { if (tb.Text.Trim().Length > 0 && s.SetText != null) s.SetText(tb.Text); };
            save.MouseLeftButtonUp += delegate { go(); };
            tb.KeyDown += delegate(object o, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; go(); } };
            Grid.SetColumn(save, 1);
            g.Children.Add(save);
            col.Children.Add(g);
            row.Child = col;
            return row;
        }

        public void RefreshSettings() { if (settingsMode && IsOpen) RenderSettings(); }

        static FrameworkElement Switch(bool on, Action toggle)
        {
            Border b = new Border();
            b.Width = 42;
            b.Height = 22;
            b.Margin = new Thickness(0, 0, 6, 0);
            b.CornerRadius = new CornerRadius(11);
            b.Cursor = Cursors.Hand;
            b.Background = on ? new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)) : UI.Ink(0x40);
            Border knob = new Border();
            knob.Width = 16;
            knob.Height = 16;
            knob.CornerRadius = new CornerRadius(8);
            knob.Background = on ? Brushes.Black : UI.Fg;
            knob.Margin = new Thickness(3);
            knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            b.Child = knob;
            // kenop meluncur & warna berganti dulu (~170 ms), baru pengaturan diterapkan (daftar digambar ulang)
            bool busy = false;
            b.MouseLeftButtonUp += delegate
            {
                if (busy) return;
                busy = true;
                TimeSpan d = TimeSpan.FromMilliseconds(170);
                IEasingFunction ease = new CubicEase { EasingMode = EasingMode.EaseInOut };
                TranslateTransform tt = new TranslateTransform();
                knob.RenderTransform = tt;
                DoubleAnimation slide = new DoubleAnimation(on ? -20 : 20, d) { EasingFunction = ease };
                slide.Completed += delegate { toggle(); };
                tt.BeginAnimation(TranslateTransform.XProperty, slide);
                Color offC = UI.InkColor(0x40), onC = Color.FromRgb(0x60, 0xCD, 0xFF);
                SolidColorBrush track = new SolidColorBrush(on ? onC : offC);
                b.Background = track;
                track.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(on ? offC : onC, d) { EasingFunction = ease });
                SolidColorBrush kb = new SolidColorBrush(on ? Colors.Black : UI.InkColor(0xFF));
                knob.Background = kb;
                kb.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(on ? UI.InkColor(0xFF) : Colors.Black, d) { EasingFunction = ease });
            };
            return b;
        }

        public void ShowPanel(double dockTop)
        {
            if (IsOpen) return;
            addMode = false;
            filter.Text = "";
            if (settingsMode) SetSettingsMode(false);
            Rebuild();
            FillInfo();
            sv.ScrollToTop();
            SideAnchor = double.NaN;
            SlideIn(delegate(Size s) { return new Point(AlongX(s.Width, double.NaN), dockTop - s.Height + 6); });
        }

        public void RefreshIfOpen()
        {
            if (IsOpen) Rebuild();
        }

        // dipanggil saat app baru jalan (waktu senggang): ikon, daftar app latar, jendela & efek kaca disiapkan
        // lebih dulu agar Start pertama kali dibuka tidak lambat
        public void Prewarm()
        {
            try
            {
                Rebuild();
                FillTray();
                bool act = ShowActivated;
                ShowActivated = false;
                Opacity = 0;
                Left = -20000; Top = -20000;
                Show();
                UpdateLayout();
                Hide();
                ShowActivated = act;
                Frost(0, 0, 64, 64);
            }
            catch { }
        }

        // ----- susun ulang: seret ikon ke posisi baru; ikon lain bergeser (kiri/kanan) memberi tempat -----
        // Ikon tidak ditukar: ikon yang diseret disisipkan di posisi tujuan, ikon di antaranya bergeser satu slot.
        readonly Canvas dragLayer = new Canvas();
        Border dragSrc, ghost;
        GhostWin ghostWin;
        Point downPt;
        Point ghostPx;                         // pojok kiri atas jendela ghost (piksel layar)
        bool pressed, dragging, ending, settling;
        List<Border> reTiles;                  // tile Start, urutan saat seret dimulai
        List<Rect> reSlots;                    // posisi slot tiap tile di grid (tanpa geseran)
        int reFrom, reTo;
        Vector iconOff;                        // pusat ikon dihitung dari pojok kiri atas tile
        readonly DispatcherTimer scrollTimer = new DispatcherTimer();
        EventHandler flight;
        Action flightDone;

        void EnableSwap(Border t, string target)
        {
            t.Tag = target;
            t.RenderTransformOrigin = new Point(0.5, 0.5);
            // skala (rasa klik & mendarat) + geser (memberi tempat) dipakai bersama tanpa saling menimpa
            TransformGroup g = new TransformGroup();
            g.Children.Add(new ScaleTransform(1, 1));
            g.Children.Add(new TranslateTransform());
            t.RenderTransform = g;
            t.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (settling) return;
                pressed = true;
                dragSrc = t;
                downPt = e.GetPosition(dragLayer);
            };
        }

        static TranslateTransform ShiftOf(UIElement el)
        {
            TransformGroup g = el.RenderTransform as TransformGroup;
            if (g == null) return null;
            foreach (Transform x in g.Children) { TranslateTransform tt = x as TranslateTransform; if (tt != null) return tt; }
            return null;
        }

        static void ShiftTo(UIElement el, double x, double y, int ms)
        {
            TranslateTransform tt = ShiftOf(el);
            if (tt == null) return;
            if (ms <= 0)
            {
                tt.BeginAnimation(TranslateTransform.XProperty, null);
                tt.BeginAnimation(TranslateTransform.YProperty, null);
                tt.X = x;
                tt.Y = y;
                return;
            }
            IEasingFunction ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            tt.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
            tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
        }

        static void Fade(UIElement el, double to, int ms)
        {
            el.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
        }

        static Image IconImageOf(Border tile)
        {
            StackPanel sp = tile.Child as StackPanel;
            if (sp == null || sp.Children.Count == 0) return null;
            return sp.Children[0] as Image;
        }

        static ImageSource IconOfTile(Border tile)
        {
            Image im = IconImageOf(tile);
            return im != null ? im.Source : null;
        }

        double Dpi()
        {
            PresentationSource ps = PresentationSource.FromVisual(this);
            return ps != null ? ps.CompositionTarget.TransformToDevice.M11 : 1;
        }

        Border MakeGhost(Border tile)
        {
            Border g = new Border();
            g.Width = 68;
            g.Height = 68;
            g.CornerRadius = new CornerRadius(18);
            g.Background = new SolidColorBrush(Color.FromArgb(0x55, 255, 255, 255));
            g.BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, 255, 255, 255));
            g.BorderThickness = new Thickness(1);
            g.Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 5, Opacity = 0.5, Color = Colors.Black };
            g.IsHitTestVisible = false;
            Image im = new Image();
            im.Width = 42;
            im.Height = 42;
            im.Source = IconOfTile(tile);
            RenderOptions.SetBitmapScalingMode(im, BitmapScalingMode.HighQuality);
            g.Child = im;
            ScaleTransform st = new ScaleTransform(0.8, 0.8);
            g.RenderTransformOrigin = new Point(0.5, 0.5);
            g.RenderTransform = st;
            DoubleAnimation pop = new DoubleAnimation(1.1, TimeSpan.FromMilliseconds(160));
            pop.EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 };
            st.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
            return g;
        }

        // catat slot semua tile sebelum ada yang bergeser
        bool BeginReorder()
        {
            reTiles = new List<Border>();
            reSlots = new List<Rect>();
            foreach (UIElement c in grid.Children)
            {
                Border b = c as Border;
                if (b == null || !(b.Tag is string)) continue;
                ShiftTo(b, 0, 0, 0);
                Vector o = VisualTreeHelper.GetOffset(b);
                reTiles.Add(b);
                reSlots.Add(new Rect(new Point(o.X, o.Y), b.RenderSize));
            }
            reFrom = reTo = reTiles.IndexOf(dragSrc);
            if (reFrom < 0) { reTiles = null; reSlots = null; return false; }
            Image im = IconImageOf(dragSrc);
            iconOff = im != null && im.ActualWidth > 0
                ? (Vector)im.TranslatePoint(new Point(im.ActualWidth / 2, im.ActualHeight / 2), dragSrc)
                : new Vector(dragSrc.ActualWidth / 2, 34);
            return true;
        }

        void DragUpdate(MouseEventArgs e)
        {
            if (!pressed || dragSrc == null) return;
            if (e.LeftButton != MouseButtonState.Pressed) { pressed = false; return; }
            Point p = e.GetPosition(dragLayer);
            if (!dragging)
            {
                if (Math.Abs(p.X - downPt.X) < 6 && Math.Abs(p.Y - downPt.Y) < 6) return;
                if (!BeginReorder()) { pressed = false; return; }
                dragging = true;         // tandai dulu: CaptureMouse bisa memicu event gerak lagi
                CaptureMouse();
                CancelPress();
                dragSrc.Background = Brushes.Transparent;
                Fade(dragSrc, 0.25, 140);   // tile asal jadi bayangan tipis yang menandai tempat mendarat
                ghost = MakeGhost(dragSrc);
                ghostWin = new GhostWin(ghost);
                Point w0 = e.GetPosition(this);
                ghostWin.Left = Left + w0.X - 42;
                ghostWin.Top = Top + w0.Y - 42;
                ghostWin.Show();
                scrollTimer.Start();
            }
            if (ghostWin == null) return;
            MoveGhost(PointToScreen(e.GetPosition(this)));
            UpdateTarget(e.GetPosition(grid));
        }

        // geser ghost dengan satu panggilan (x & y sekaligus, piksel layar) agar tidak ada langkah setengah-jalan
        void MoveGhost(Point screen)
        {
            double k = Dpi();
            ghostPx = new Point(Math.Round(screen.X - 42 * k), Math.Round(screen.Y - 42 * k));
            IntPtr gh = ghostWin != null ? new WindowInteropHelper(ghostWin).Handle : IntPtr.Zero;
            if (gh != IntPtr.Zero)
                Native.SetWindowPos(gh, IntPtr.Zero, (int)ghostPx.X, (int)ghostPx.Y, 0, 0, 0x0001 | 0x0004 | 0x0010);
        }

        // slot tujuan dari posisi kursor (koordinat grid): pilih baris dulu, lalu kolom terdekat di baris itu.
        // Kursor jauh di luar daftar = kembali ke posisi asal.
        void UpdateTarget(Point p)
        {
            if (reSlots == null || reSlots.Count == 0) return;
            Rect area = reSlots[0];
            foreach (Rect r in reSlots) area.Union(r);
            area.Inflate(40, 40);
            int to = reFrom;
            if (area.Contains(p))
            {
                double rowTop = reSlots[0].Top, bestDy = double.MaxValue;
                foreach (Rect r in reSlots)
                {
                    double dy = Math.Max(0, Math.Max(r.Top - p.Y, p.Y - r.Bottom));
                    if (dy < bestDy - 0.5) { bestDy = dy; rowTop = r.Top; }
                }
                double bestDx = double.MaxValue;
                for (int i = 0; i < reSlots.Count; i++)
                {
                    Rect r = reSlots[i];
                    if (Math.Abs(r.Top - rowTop) > 1) continue;
                    double dx = Math.Max(0, Math.Max(r.Left - p.X, p.X - r.Right));
                    if (dx < bestDx) { bestDx = dx; to = i; }
                }
            }
            if (to == reTo) return;
            reTo = to;
            for (int i = 0; i < reTiles.Count; i++)
            {
                int n = SlotOf(i);
                ShiftTo(reTiles[i], reSlots[n].X - reSlots[i].X, reSlots[n].Y - reSlots[i].Y, 230);
            }
        }

        // slot baru tile ke-i bila tile reFrom disisipkan di reTo
        int SlotOf(int i)
        {
            if (i == reFrom) return reTo;
            if (reFrom < reTo && i > reFrom && i <= reTo) return i - 1;
            if (reTo < reFrom && i >= reTo && i < reFrom) return i + 1;
            return i;
        }

        // kursor di dekat tepi atas/bawah daftar: daftar ikut bergulir (makin dekat tepi makin cepat)
        void AutoScroll()
        {
            if (!dragging) { scrollTimer.Stop(); return; }
            Point p = Mouse.GetPosition(sv);
            if (p.X < -40 || p.X > sv.ActualWidth + 40 || p.Y < -60 || p.Y > sv.ActualHeight + 60) return;
            const double edge = 40, max = 14;
            double v = 0;
            if (p.Y < edge) v = -Math.Min(1, (edge - p.Y) / edge) * max;
            else if (p.Y > sv.ActualHeight - edge) v = Math.Min(1, (p.Y - (sv.ActualHeight - edge)) / edge) * max;
            if (v == 0) return;
            double before = sv.VerticalOffset;
            sv.ScrollToVerticalOffset(before + v);
            sv.UpdateLayout();
            if (sv.VerticalOffset != before) UpdateTarget(Mouse.GetPosition(grid));
        }

        bool DragEnd()
        {
            pressed = false;
            if (!dragging) return false;
            ending = true;
            ReleaseMouseCapture();
            ending = false;
            scrollTimer.Stop();
            dragging = false;
            DropTile();
            return true;
        }

        // lepas: urutan langsung disimpan, ghost terbang & mengecil ke slot tujuan, lalu "mendarat" jadi ikon tile
        void DropTile()
        {
            Border src = dragSrc;
            List<Border> tiles = reTiles;
            int from = reFrom, to = reTo;
            dragSrc = null;
            reTiles = null;
            if (src == null || tiles == null || ghostWin == null) { CloseGhost(); return; }
            if (to != from)
            {
                List<Border> order = new List<Border>(tiles);
                order.RemoveAt(from);
                order.Insert(to, src);
                try { StartStore.Reorder(order.Select(b => (string)b.Tag).ToList()); } catch { }
            }
            Point dest = grid.PointToScreen(reSlots[to].TopLeft + iconOff);
            reSlots = null;
            settling = true;
            const double landScale = 1.06;            // tile mendarat sedikit besar lalu kembali (terasa "jatuh di tempat")
            flightDone = delegate { Land(src, tiles, from, to, landScale); };
            FlyGhost(dest, 36.0 / 42 * landScale);
        }

        void FlyGhost(Point dest, double endScale)
        {
            double k = Dpi();
            Point a = ghostPx, b = new Point(Math.Round(dest.X - 42 * k), Math.Round(dest.Y - 42 * k));
            double dist = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y)) / k;
            double dur = Math.Max(150, Math.Min(260, 140 + dist * 0.5));
            TimeSpan ts = TimeSpan.FromMilliseconds(dur);
            IEasingFunction ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            if (ghost != null)
            {
                ScaleTransform st = ghost.RenderTransform as ScaleTransform;
                if (st != null)
                {
                    DoubleAnimation sa = new DoubleAnimation(endScale, ts) { EasingFunction = ease };
                    st.BeginAnimation(ScaleTransform.ScaleXProperty, sa);
                    st.BeginAnimation(ScaleTransform.ScaleYProperty, sa);
                }
                // kotak kaca & bayangan memudar: yang tersisa hanya ikonnya, persis seperti di tile
                foreach (Brush br in new Brush[] { ghost.Background, ghost.BorderBrush })
                    if (br != null && !br.IsFrozen) br.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(0, ts) { EasingFunction = ease });
                DropShadowEffect fx = ghost.Effect as DropShadowEffect;
                if (fx != null) fx.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(0, ts) { EasingFunction = ease });
            }
            IntPtr gh = ghostWin != null ? new WindowInteropHelper(ghostWin).Handle : IntPtr.Zero;
            Stopwatch sw = Stopwatch.StartNew();
            flight = delegate
            {
                double t = Math.Min(1, sw.Elapsed.TotalMilliseconds / dur);
                double e = 1 - Math.Pow(1 - t, 3);
                if (gh != IntPtr.Zero)
                    Native.SetWindowPos(gh, IntPtr.Zero, (int)Math.Round(a.X + (b.X - a.X) * e), (int)Math.Round(a.Y + (b.Y - a.Y) * e), 0, 0, 0x0001 | 0x0004 | 0x0010);
                if (t >= 1) EndFlight();
            };
            CompositionTarget.Rendering += flight;
        }

        void EndFlight()
        {
            if (flight != null) { CompositionTarget.Rendering -= flight; flight = null; }
            Action d = flightDone;
            flightDone = null;
            if (d != null) d();
            else CloseGhost();
            settling = false;
        }

        // susun anak grid sesuai urutan baru & hapus semua geseran dalam satu langkah: posisi tampak tidak berubah
        void Land(Border src, List<Border> tiles, int from, int to, double landScale)
        {
            if (grid.Children.Contains(src))
            {
                if (to != from)
                {
                    int ci = grid.Children.IndexOf(tiles[to]);
                    grid.Children.Remove(src);
                    grid.Children.Insert(ci, src);
                }
                foreach (Border b in tiles) ShiftTo(b, 0, 0, 0);
                src.BeginAnimation(UIElement.OpacityProperty, null);
                src.Opacity = 1;
                ScaleTransform sc = UI.PressScale(src);
                if (sc != null)
                {
                    sc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    sc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    sc.ScaleX = sc.ScaleY = landScale;
                }
                // ghost (sama persis dengan ikon tile) ditutup setelah tile tergambar: tidak ada kedipan
                DispatcherTimer t = new DispatcherTimer();
                t.Interval = TimeSpan.FromMilliseconds(30);
                t.Tick += delegate
                {
                    t.Stop();
                    CloseGhost();
                    if (sc != null)
                    {
                        DoubleAnimation back = new DoubleAnimation(1, TimeSpan.FromMilliseconds(240)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 } };
                        sc.BeginAnimation(ScaleTransform.ScaleXProperty, back);
                        sc.BeginAnimation(ScaleTransform.ScaleYProperty, back);
                    }
                };
                t.Start();
            }
            else CloseGhost();            // panel sudah dibangun ulang: urutan baru sudah tersimpan
        }

        void CloseGhost()
        {
            if (ghostWin != null) { ghostWin.Close(); ghostWin = null; }
            ghost = null;
        }

        // seret dibatalkan (mis. jendela kehilangan fokus): semua ikon kembali ke tempat asalnya
        void ResetDrag()
        {
            scrollTimer.Stop();
            CloseGhost();
            if (reTiles != null) foreach (Border b in reTiles) ShiftTo(b, 0, 0, 200);
            if (dragSrc != null) Fade(dragSrc, 1, 160);
            dragging = false;
            dragSrc = null;
            reTiles = null;
            reSlots = null;
        }

        Border RecycleTile()
        {
            Border t = Tiles.App("Recycle Bin", Icons.RecycleBin(), delegate { HidePanel(); Launcher.Open("shell:RecycleBinFolder"); });
            Tiles.Menu(t,
                "Open", (Action)delegate { HidePanel(); Launcher.Open("shell:RecycleBinFolder"); },
                "Empty Recycle Bin...", (Action)delegate { Native.SHEmptyRecycleBin(IntPtr.Zero, null, 0); },
                "Remove from Start", (Action)delegate { StartStore.Remove(StartStore.RecycleTarget); Rebuild(); });
            return t;
        }

        void FitTiles()
        {
            double w = sv.ViewportWidth > 0 ? sv.ViewportWidth : sv.ActualWidth;
            if (w <= 0) return;
            int cols = Math.Max(1, (int)(w / 96));                 // 96 = lebar tile minimum + margin
            double tw = Math.Floor(w / cols) - 4;
            foreach (UIElement c in grid.Children)
            {
                Border b = c as Border;
                if (b == null) continue;
                b.Width = tw;
                StackPanel sp = b.Child as StackPanel;
                Grid wrap = b.Child as Grid;                       // tile dengan centang (mode Add apps)
                if (sp == null && wrap != null && wrap.Children.Count > 0) sp = wrap.Children[0] as StackPanel;
                if (sp != null && sp.Children.Count > 1) { TextBlock tb = sp.Children[1] as TextBlock; if (tb != null) tb.MaxWidth = tw - 8; }
            }
        }

        void Rebuild()
        {
            try { RebuildItems(); } finally { FitTiles(); }
        }

        void RebuildItems()
        {
            grid.Children.Clear();
            List<PinItem> items = StartStore.Load();
            if (!addMode)
            {
                leftTitle.Text = "Start";

                addText.Text = "+  Add apps";
                filterBox.Visibility = Visibility.Collapsed;
                foreach (PinItem p in items)
                {
                    PinItem e = p;
                    if (string.Equals(e.Target, StartStore.RecycleTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        Border rb = RecycleTile();
                        EnableSwap(rb, e.Target);
                        grid.Children.Add(rb);
                        continue;
                    }
                    Border t = Tiles.App(e.Name, Icons.For(e.Target), delegate { HidePanel(); Launcher.Open(e.Target); });
                    EnableSwap(t, e.Target);
                    if (e.Target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                        Tiles.Menu(t,
                            "Remove from Start", (Action)delegate { StartStore.Remove(e.Target); Rebuild(); },
                            "Pin to dock", (Action)delegate { PinStore.Add(e.Target, e.Name); });
                    else
                        Tiles.Menu(t,
                            "Remove from Start", (Action)delegate { StartStore.Remove(e.Target); Rebuild(); },
                            "Pin to dock", (Action)delegate { PinStore.Add(e.Target, e.Name); },
                            "Open file location", (Action)delegate { Tiles.OpenLocation(e.Target); });
                    grid.Children.Add(t);
                }
                if (items.Count(x => !string.Equals(x.Target, StartStore.RecycleTarget, StringComparison.OrdinalIgnoreCase)) == 0)
                {
                    TextBlock n = Tiles.Note("Click \"+ Add apps\" at the top right to choose the apps you want in Start.");
                    n.Width = 420;
                    n.Margin = new Thickness(12, 30, 8, 6);
                    grid.Children.Add(n);
                }
                return;
            }

            leftTitle.Text = "Choose apps for Start";
            addText.Text = "Done";
            filterBox.Visibility = Visibility.Visible;
            int gen = ++addGen;
            if (!Catalog.Ready)
            {
                // daftar app belum siap: tampilkan pesan, muat di latar, lalu susun ulang (dock tidak membeku)
                TextBlock wait = Tiles.Note("Loading apps...");
                wait.Margin = new Thickness(12, 30, 8, 6);
                grid.Children.Add(wait);
                Catalog.LoadAsync(delegate { if (addMode && gen == addGen) Rebuild(); });
                return;
            }
            HashSet<string> inStart = new HashSet<string>(items.Select(p => p.Target), StringComparer.OrdinalIgnoreCase);
            string q = filter.Text.Trim();
            HashSet<string> seen = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            List<AppEntry> apps = new List<AppEntry>();
            foreach (AppEntry a in Catalog.Desktop().Concat(Catalog.All()).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                if (!seen.Add(a.Name)) continue;
                if (q.Length > 0 && a.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                apps.Add(a);
            }
            // ~200 tile sekaligus membekukan panel ~0,6 detik: tampilkan 30 pertama langsung (yang terlihat),
            // sisanya ditambahkan bertahap di latar
            int idx = 0;
            Action addBatch = null;
            addBatch = delegate
            {
                if (gen != addGen || !addMode) return;
                List<KeyValuePair<Image, string>> icons = new List<KeyValuePair<Image, string>>();
                int n = idx == 0 ? 30 : 24;
                for (; idx < apps.Count && n > 0; idx++, n--) AddAppTile(apps[idx], inStart, icons);
                FitTiles();
                LoadIconsGradually(icons, gen);
                if (idx < apps.Count) Dispatcher.BeginInvoke(addBatch, DispatcherPriority.Background);
            };
            addBatch();
        }

        void AddAppTile(AppEntry a, HashSet<string> inStart, List<KeyValuePair<Image, string>> pendingIcons)
        {
                AppEntry e = a;
                Border check = CheckBadge();
                check.Visibility = inStart.Contains(e.Target) ? Visibility.Visible : Visibility.Collapsed;
                Border t = null;
                // klik = tambahkan (centang hijau muncul), klik lagi = hapus dari Start. App tetap di daftar.
                t = Tiles.App(e.Name, null, delegate
                {
                    if (inStart.Contains(e.Target)) { StartStore.Remove(e.Target); inStart.Remove(e.Target); }
                    else { StartStore.Add(e.Target, e.Name); inStart.Add(e.Target); }
                    bool on = inStart.Contains(e.Target);
                    check.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                    t.ToolTip = on ? e.Name + " is in Start (click to remove)" : "Click to add " + e.Name + " to Start";
                });
                t.ToolTip = inStart.Contains(e.Target) ? e.Name + " is in Start (click to remove)" : "Click to add " + e.Name + " to Start";
                StackPanel sp = t.Child as StackPanel;
                if (sp != null)
                {
                    t.Child = null;
                    Grid g = new Grid();
                    g.Children.Add(sp);
                    g.Children.Add(check);
                    t.Child = g;
                    Image img = sp.Children.Count > 0 ? sp.Children[0] as Image : null;
                    if (img != null) pendingIcons.Add(new KeyValuePair<Image, string>(img, e.Target));
                }
                grid.Children.Add(t);
        }

        int addGen;

        // centang hijau di pojok kanan atas tile
        static Border CheckBadge()
        {
            Border b = new Border();
            b.Width = 20;
            b.Height = 20;
            b.CornerRadius = new CornerRadius(10);
            b.Background = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
            b.BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, 255, 255, 255));
            b.BorderThickness = new Thickness(1.5);
            b.HorizontalAlignment = HorizontalAlignment.Right;
            b.VerticalAlignment = VerticalAlignment.Top;
            b.Margin = new Thickness(0, 4, 10, 0);
            b.IsHitTestVisible = false;
            TextBlock g = UI.Glyph("", 10);
            g.FontWeight = FontWeights.Bold;
            b.Child = g;
            return b;
        }

        // ikon dimuat sedikit demi sedikit (maks ~12 ms per giliran) agar panel tetap responsif
        void LoadIconsGradually(List<KeyValuePair<Image, string>> list, int gen)
        {
            int i = 0;
            Action step = null;
            step = delegate
            {
                if (gen != addGen || !addMode) return;
                Stopwatch sw = Stopwatch.StartNew();
                while (i < list.Count && sw.ElapsedMilliseconds < 12)
                {
                    try { list[i].Key.Source = Icons.For(list[i].Value); } catch { }
                    i++;
                }
                if (i < list.Count) Dispatcher.BeginInvoke(step, DispatcherPriority.Background);
            };
            Dispatcher.BeginInvoke(step, DispatcherPriority.Background);
        }
    }

    // ----- Wi-Fi versi dock -----
    class WifiNet
    {
        public string Ssid; public string Auth; public int Signal; public bool Known; public bool Connected;
        public int Cipher;          // DOT11_CIPHER_ALGORITHM jaringan (2 TKIP, 4 CCMP/AES, 8 GCMP, 9 GCMP-256)
        public bool Connectable;    // Windows bilang entri ini bisa disambung
        public bool Stale;          // ada profil tersimpan, tapi tidak cocok lagi dengan jaringannya
    }

    static class Wifi
    {
        static string Run(string args)
        {
            string o;
            RunCode(args, out o);
            return o;
        }

        static int RunCode(string args, out string output)
        {
            output = "";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("netsh", args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    output = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(8000)) return -1;
                    return p.ExitCode;
                }
            }
            catch { return -1; }
        }

        [DllImport("wlanapi.dll")] static extern int WlanGetAvailableNetworkList(IntPtr h, ref Guid iface, uint flags, IntPtr res, out IntPtr list);

        // nama keamanan yang dipakai Connect() (cocok dengan teks netsh versi Inggris)
        static string AuthName(int algo, bool secured)
        {
            switch (algo)
            {
                case 1: return secured ? "WEP" : "Open";
                case 4: return "WPA-Personal";
                case 7: return "WPA2-Personal";
                case 9: return "WPA3-Personal";
                case 10: return "OWE";
                case 3: case 6: case 8: case 11: return "WPA2-Enterprise";
                default: return secured ? "Secured" : "Open";
            }
        }

        // daftar jaringan langsung dari Windows (WLAN API). Sama di semua bahasa Windows, tidak seperti
        // teks netsh ("Signal" / "Sinyal"...). null = API tidak tersedia (mis. PC tanpa Wi-Fi).
        public static List<WifiNet> NativeNetworks()
        {
            IntPtr h = IntPtr.Zero, ifs = IntPtr.Zero;
            try
            {
                uint ver;
                if (WlanOpenHandle(2, IntPtr.Zero, out ver, out h) != 0) return null;
                if (WlanEnumInterfaces(h, IntPtr.Zero, out ifs) != 0) return null;
                List<WifiNet> l = new List<WifiNet>();
                int count = Marshal.ReadInt32(ifs);
                for (int i = 0; i < count; i++)
                {
                    Guid g = (Guid)Marshal.PtrToStructure(new IntPtr(ifs.ToInt64() + 8 + i * 532), typeof(Guid));
                    IntPtr nl;
                    if (WlanGetAvailableNetworkList(h, ref g, 0, IntPtr.Zero, out nl) != 0) continue;
                    try
                    {
                        int n = Marshal.ReadInt32(nl);
                        for (int k = 0; k < n; k++)
                        {
                            long b = nl.ToInt64() + 8 + (long)k * 628;        // WLAN_AVAILABLE_NETWORK = 628 byte
                            int len = Marshal.ReadInt32(new IntPtr(b + 512));
                            if (len <= 0 || len > 32) continue;                 // jaringan tersembunyi
                            byte[] raw = new byte[len];
                            Marshal.Copy(new IntPtr(b + 516), raw, 0, len);
                            WifiNet w = new WifiNet();
                            w.Ssid = Encoding.UTF8.GetString(raw);
                            w.Connectable = Marshal.ReadInt32(new IntPtr(b + 556)) != 0;
                            w.Signal = Marshal.ReadInt32(new IntPtr(b + 604));
                            bool sec = Marshal.ReadInt32(new IntPtr(b + 608)) != 0;
                            w.Auth = AuthName(Marshal.ReadInt32(new IntPtr(b + 612)), sec);
                            w.Cipher = Marshal.ReadInt32(new IntPtr(b + 616));
                            int flags = Marshal.ReadInt32(new IntPtr(b + 620));
                            w.Connected = (flags & 1) != 0;                    // WLAN_AVAILABLE_NETWORK_CONNECTED
                            w.Known = (flags & 2) != 0;                        // ..._HAS_PROFILE
                            l.Add(w);
                        }
                    }
                    finally { WlanFreeMemory(nl); }
                }
                return l;
            }
            catch { return null; }
            finally
            {
                if (ifs != IntPtr.Zero) WlanFreeMemory(ifs);
                if (h != IntPtr.Zero) WlanCloseHandle(h, IntPtr.Zero);
            }
        }

        public static List<WifiNet> Scan()
        {
            List<WifiNet> nat = NativeNetworks();
            if (nat != null)
            {
                // satu SSID bisa muncul dua kali (dengan & tanpa profil tersimpan): gabungkan
                // keamanan diambil dari entri tanpa profil bila ada: itu yang disiarkan jaringan sekarang
                List<WifiNet> merged = nat.Where(x => x.Ssid.Length > 0).GroupBy(x => x.Ssid).Select(g =>
                {
                    WifiNet src = g.Where(x => !x.Known).OrderByDescending(x => x.Signal).FirstOrDefault()
                                  ?? g.OrderByDescending(x => x.Signal).First();
                    WifiNet m = new WifiNet();
                    m.Ssid = g.Key;
                    m.Auth = src.Auth;
                    m.Cipher = src.Cipher;
                    m.Signal = g.Max(x => x.Signal);
                    m.Known = g.Any(x => x.Known);
                    m.Connected = g.Any(x => x.Connected);
                    m.Connectable = g.Any(x => x.Connectable);
                    // profil tersimpan ditolak Windows (mis. jaringan pindah WPA3 -> WPA2): "not connectible"
                    m.Stale = m.Known && !m.Connected && !g.Any(x => x.Known && x.Connectable);
                    return m;
                }).ToList();
                return merged.OrderByDescending(x => x.Connected).ThenByDescending(x => x.Signal).ToList();
            }
            return ScanNetsh();
        }

        // cadangan bila WLAN API tidak tersedia (hanya akurat di Windows berbahasa Inggris)
        static List<WifiNet> ScanNetsh()
        {
            string cur = SysInfo.Ssid();
            HashSet<string> known = new HashSet<string>();
            foreach (Match m in Regex.Matches(Run("wlan show profiles"), @"All User Profile\s*:\s*(.+)$", RegexOptions.Multiline))
                known.Add(m.Groups[1].Value.Trim());
            List<WifiNet> l = new List<WifiNet>();
            WifiNet n = null;
            foreach (string raw in Run("wlan show networks mode=bssid").Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                Match ms = Regex.Match(line, @"^SSID \d+\s*:\s*(.*)$");
                if (ms.Success) { n = new WifiNet(); n.Ssid = ms.Groups[1].Value.Trim(); l.Add(n); continue; }
                if (n == null) continue;
                Match ma = Regex.Match(line, @"^\s*Authentication\s*:\s*(.+)$");
                if (ma.Success) n.Auth = ma.Groups[1].Value.Trim();
                Match me = Regex.Match(line, @"^\s*Encryption\s*:\s*(.+)$");
                if (me.Success)
                {
                    string e = me.Groups[1].Value.Trim().ToUpperInvariant();
                    n.Cipher = e == "TKIP" ? 2 : e == "GCMP-256" ? 9 : e == "GCMP" ? 8 : 4;
                }
                Match sg = Regex.Match(line, @"^\s*Signal\s*:\s*(\d+)%");
                if (sg.Success) n.Signal = Math.Max(n.Signal, int.Parse(sg.Groups[1].Value));
            }
            l = l.Where(x => x.Ssid.Length > 0).GroupBy(x => x.Ssid).Select(g => g.OrderByDescending(x => x.Signal).First()).ToList();
            foreach (WifiNet x in l) { x.Known = known.Contains(x.Ssid); x.Connected = x.Ssid == cur; }
            return l.OrderByDescending(x => x.Connected).ThenByDescending(x => x.Signal).ToList();
        }

        [DllImport("wlanapi.dll")] static extern int WlanOpenHandle(uint ver, IntPtr res, out uint negotiated, out IntPtr handle);
        [DllImport("wlanapi.dll")] static extern int WlanEnumInterfaces(IntPtr h, IntPtr res, out IntPtr list);
        [DllImport("wlanapi.dll")] static extern int WlanScan(IntPtr h, ref Guid iface, IntPtr ssid, IntPtr ie, IntPtr res);
        [DllImport("wlanapi.dll")] static extern void WlanFreeMemory(IntPtr p);
        [DllImport("wlanapi.dll")] static extern int WlanCloseHandle(IntPtr h, IntPtr res);

        // minta Windows memindai ulang jaringan sekitar (seperti saat panel Wi-Fi Windows dibuka)
        public static void TriggerScan()
        {
            IntPtr h = IntPtr.Zero, list = IntPtr.Zero;
            try
            {
                uint ver;
                if (WlanOpenHandle(2, IntPtr.Zero, out ver, out h) != 0) return;
                if (WlanEnumInterfaces(h, IntPtr.Zero, out list) != 0) return;
                int count = Marshal.ReadInt32(list);
                for (int i = 0; i < count; i++)
                {
                    IntPtr item = new IntPtr(list.ToInt64() + 8 + i * 532);
                    Guid g = (Guid)Marshal.PtrToStructure(item, typeof(Guid));
                    WlanScan(h, ref g, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch { }
            finally
            {
                if (list != IntPtr.Zero) WlanFreeMemory(list);
                if (h != IntPtr.Zero) WlanCloseHandle(h, IntPtr.Zero);
            }
        }

        public static bool IsOpen(WifiNet n) { return (n.Auth ?? "").ToLowerInvariant().Contains("open"); }

        // mengembalikan pesan error, atau null bila perintah sambung terkirim
        public static string Connect(WifiNet n, string password)
        {
            if (!n.Known)
            {
                string a = (n.Auth ?? "").ToLowerInvariant();
                string auth, enc;
                if (a.Contains("enterprise")) return "Enterprise networks need Network settings.";
                if (a.Contains("open")) { auth = "open"; enc = "none"; }
                else if (a.Contains("wpa3")) { auth = "WPA3SAE"; enc = EncName(n.Cipher); }
                else if (a.Contains("wpa2")) { auth = "WPA2PSK"; enc = EncName(n.Cipher); }
                else if (a.Contains("wpa")) { auth = "WPAPSK"; enc = EncName(n.Cipher); }
                else return "This network type is not supported here.";
                string ssid = System.Security.SecurityElement.Escape(n.Ssid);
                string key = enc == "none" ? "" :
                    "<sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>" +
                    System.Security.SecurityElement.Escape(password ?? "") + "</keyMaterial></sharedKey>";
                string xml = "<?xml version=\"1.0\"?><WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">" +
                    "<name>" + ssid + "</name><SSIDConfig><SSID><name>" + ssid + "</name></SSID></SSIDConfig>" +
                    "<connectionType>ESS</connectionType><connectionMode>auto</connectionMode><MSM><security>" +
                    "<authEncryption><authentication>" + auth + "</authentication><encryption>" + enc + "</encryption><useOneX>false</useOneX></authEncryption>" +
                    key + "</security></MSM></WLANProfile>";
                string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sd-" + Guid.NewGuid().ToString("N") + ".xml");
                try
                {
                    File.WriteAllText(file, xml);
                    Run("wlan add profile filename=\"" + file + "\" user=current");
                }
                finally { try { File.Delete(file); } catch { } }   // file berisi kata sandi: langsung dihapus
            }
            // berhasil/tidak dilihat dari kode keluar netsh, bukan teksnya: teks "successfully" hanya ada di
            // Windows berbahasa Inggris (dulu di bahasa lain sambungan dianggap gagal & profil baru dihapus)
            string o;
            int code = RunCode("wlan connect name=\"" + n.Ssid.Replace("\"", "") + "\"", out o);
            return code == 0 ? null : (o.Trim().Length > 0 ? o.Trim() : "Could not connect to " + n.Ssid + ".");
        }

        public static void Disconnect() { Run("wlan disconnect"); }

        // enkripsi profil baru mengikuti jaringannya (dulu selalu AES: router TKIP/GCMP ditolak "cipher not found")
        static string EncName(int cipher)
        {
            switch (cipher)
            {
                case 2: return "TKIP";
                case 8: return "GCMP";
                case 9: return "GCMP256";
                default: return "AES";
            }
        }

        public static bool DeleteProfile(string ssid) { string o; return RunCode("wlan delete profile name=\"" + ssid.Replace("\"", "") + "\"", out o) == 0; }
    }

    class WifiPanel : StackPanel
    {
        readonly StackPanel list = new StackPanel();
        readonly TextBlock status = new TextBlock();
        List<WifiNet> last = new List<WifiNet>();
        string expanded;
        string message;
        string busySsid;                // jaringan yang sedang connect/disconnect
        string forgetSsid;              // jaringan tersimpan yang gagal: tampilkan saran "Forget lalu sambung ulang"

        public WifiPanel()
        {
            StackPanel sp = this;
            sp.Width = 300;

            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock title = new TextBlock();
            title.Text = "Wi-Fi";
            title.Foreground = UI.Fg;
            title.FontSize = 15;
            title.FontWeight = FontWeights.SemiBold;
            title.FontFamily = UI.Text;
            title.Margin = new Thickness(4, 0, 0, 0);
            head.Children.Add(title);
            Border refresh = IconButton("", "Refresh");
            refresh.MouseLeftButtonUp += delegate { Refresh(); };
            Grid.SetColumn(refresh, 1);
            head.Children.Add(refresh);
            sp.Children.Add(head);

            status.Foreground = UI.Ink(0xB0);
            status.FontSize = 12;
            status.FontFamily = UI.Text;
            status.TextWrapping = TextWrapping.Wrap;
            status.Margin = new Thickness(4, 2, 4, 8);

            // tinggi tetap: panel tidak memanjang saat daftar jaringan muncul, jadi popup tidak melompat
            // (dock kiri/kanan di bawah layar: dulu turun melewati layar lalu naik lagi)
            Grid body = new Grid();
            body.Height = 340;
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            body.Children.Add(status);
            ScrollViewer sv = new ScrollViewer();
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.Content = list;
            Grid.SetRow(sv, 1);
            body.Children.Add(sv);
            sp.Children.Add(body);

            Border settings = new Border();
            settings.CornerRadius = new CornerRadius(10);
            settings.Padding = new Thickness(8, 7, 8, 7);
            settings.Margin = new Thickness(0, 8, 0, 0);
            settings.Background = Brushes.Transparent;
            settings.Cursor = Cursors.Hand;
            UI.Hover(settings, 0x30);
            StackPanel sr = new StackPanel();
            sr.Orientation = Orientation.Horizontal;
            sr.Children.Add(UI.Glyph("", 13));
            TextBlock st = new TextBlock();
            st.Text = "Network settings";
            st.Foreground = UI.Fg;
            st.FontSize = 12.5;
            st.FontFamily = UI.Text;
            st.Margin = new Thickness(10, 0, 0, 0);
            sr.Children.Add(st);
            settings.Child = sr;
            settings.MouseLeftButtonUp += delegate { if (OnClose != null) OnClose(); Launcher.Open("ms-settings:network-wifi"); };
            sp.Children.Add(settings);

        }

        public Action OnClose;

        static Border IconButton(string glyph, string tip)
        {
            Border b = new Border();
            b.Width = 30;
            b.Height = 28;
            b.CornerRadius = new CornerRadius(8);
            b.Background = Brushes.Transparent;
            b.Cursor = Cursors.Hand;
            b.ToolTip = tip;
            UI.Hover(b, 0x30);
            b.Child = UI.Glyph(glyph, 13);
            return b;
        }

        public void Start()
        {
            expanded = null;
            forgetSsid = null;
            message = null;
            list.Children.Clear();
            status.Text = "Scanning...";
            Refresh();
        }
        void Refresh()
        {
            if (message == null) status.Text = "Scanning...";
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<WifiNet> nets = Wifi.Scan();
                Dispatcher.BeginInvoke(new Action(delegate { Render(nets); }));
                Wifi.TriggerScan();
                Thread.Sleep(3500);
                List<WifiNet> fresh = Wifi.Scan();
                Dispatcher.BeginInvoke(new Action(delegate { if (IsVisible) Render(fresh); }));
            });
        }

        void Render(List<WifiNet> nets)
        {
            last = nets;
            list.Children.Clear();
            WifiNet cur = nets.FirstOrDefault(n => n.Connected);
            if (message != null) { status.Text = message; message = null; }
            else if (nets.Count == 0) status.Text = "No networks found.";
            else status.Text = cur != null ? "Connected to " + cur.Ssid : "Not connected";
            foreach (WifiNet n in nets) list.Children.Add(Row(n));
        }

        // tombol bulat di samping nama jaringan: satu-satunya cara connect / disconnect
        Border LinkButton(WifiNet n)
        {
            bool busy = busySsid == n.Ssid;
            Border b = new Border();
            b.Width = 30;
            b.Height = 30;
            b.CornerRadius = new CornerRadius(15);
            b.Margin = new Thickness(8, 0, 0, 0);
            b.VerticalAlignment = VerticalAlignment.Center;
            b.Cursor = busy ? Cursors.Arrow : Cursors.Hand;
            b.ToolTip = busy ? (n.Connected ? "Disconnecting..." : "Connecting...") : n.Connected ? "Disconnect" : "Connect";
            Brush normal = n.Connected ? (Brush)new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)) : UI.Ink(0x26);
            Brush hover = n.Connected ? (Brush)new SolidColorBrush(Color.FromRgb(0x7D, 0xD8, 0xFF)) : UI.Ink(0x48);
            b.Background = normal;
            if (!busy)
            {
                b.MouseEnter += delegate { b.Background = hover; };
                b.MouseLeave += delegate { b.Background = normal; };
            }
            TextBlock g = UI.Glyph(busy ? "" : "", 14);
            if (n.Connected) g.Foreground = Brushes.Black;
            b.Child = g;
            return b;
        }

        FrameworkElement Row(WifiNet n)
        {
            StackPanel outer = new StackPanel();
            Border b = new Border();
            b.CornerRadius = new CornerRadius(10);
            b.Padding = new Thickness(10, 6, 6, 6);
            b.Margin = new Thickness(0, 1, 0, 1);
            bool open = expanded == n.Ssid;
            b.Background = open ? UI.Ink(0x26) : Brushes.Transparent;
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            string bars = n.Signal < 30 ? "" : n.Signal < 55 ? "" : n.Signal < 80 ? "" : "";
            TextBlock sig = UI.Glyph(bars, 16);
            sig.Width = 22;
            g.Children.Add(sig);
            StackPanel txt = new StackPanel();
            txt.Margin = new Thickness(10, 0, 0, 0);
            txt.VerticalAlignment = VerticalAlignment.Center;
            TextBlock name = new TextBlock();
            name.Text = n.Ssid;
            name.Foreground = UI.Fg;
            name.FontSize = 13.5;
            name.FontFamily = UI.Text;
            name.FontWeight = n.Connected ? FontWeights.SemiBold : FontWeights.Normal;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            txt.Children.Add(name);
            TextBlock sub = new TextBlock();
            sub.Text = (n.Connected ? "Connected" : Wifi.IsOpen(n) ? "Open" : "Secured") + (n.Known && !n.Connected ? " · saved" : "") + " · " + n.Signal + "%";
            sub.Foreground = n.Connected ? (Brush)UI.AccentInk : UI.Ink(0x90);
            sub.FontSize = 11;
            sub.FontFamily = UI.Text;
            txt.Children.Add(sub);
            Grid.SetColumn(txt, 1);
            g.Children.Add(txt);
            if (!Wifi.IsOpen(n))
            {
                TextBlock lk = UI.Glyph("", 12);
                lk.Opacity = 0.6;
                lk.Margin = new Thickness(6, 0, 0, 0);
                Grid.SetColumn(lk, 2);
                g.Children.Add(lk);
            }
            Border link = LinkButton(n);
            Grid.SetColumn(link, 3);
            g.Children.Add(link);
            b.Child = g;
            outer.Children.Add(b);

            // jaringan baru yang berkunci: kotak kata sandi muncul di bawahnya, Enter atau ikon = connect
            PasswordBox pw = null;
            if (open && !n.Connected)
            {
                StackPanel act = new StackPanel();
                act.Margin = new Thickness(42, 4, 6, 8);
                Border pwBox = new Border();
                pwBox.CornerRadius = new CornerRadius(9);
                pwBox.Background = UI.Ink(0x26);
                pwBox.Padding = new Thickness(10, 6, 10, 6);
                pw = new PasswordBox();
                pw.Background = Brushes.Transparent;
                pw.BorderThickness = new Thickness(0);
                pw.Foreground = UI.Fg;
                pw.CaretBrush = UI.Fg;
                pw.FontSize = 13;
                pw.ToolTip = "Network password";
                pwBox.Child = pw;
                act.Children.Add(pwBox);
                TextBlock hint = new TextBlock();
                hint.Text = "Type the password, then press Enter or the link icon";
                hint.Foreground = UI.Ink(0x90);
                hint.FontSize = 11;
                hint.FontFamily = UI.Text;
                hint.TextWrapping = TextWrapping.Wrap;
                hint.Margin = new Thickness(2, 5, 0, 0);
                act.Children.Add(hint);
                outer.Children.Add(act);
                PasswordBox pwRef = pw;
                pw.KeyDown += delegate(object s, KeyEventArgs e)
                {
                    if (e.Key == Key.Enter && pwRef.Password.Length > 0) DoConnect(n, pwRef.Password);
                    else if (e.Key == Key.Escape) { expanded = null; Render(last); e.Handled = true; }
                };
                Dispatcher.BeginInvoke(new Action(delegate { pwRef.Focus(); }), DispatcherPriority.Input);
            }

            // profil tersimpan tidak bisa dipakai lagi: sarankan Forget dulu, bukan langsung minta kata sandi
            if (forgetSsid == n.Ssid && n.Known && !n.Connected) outer.Children.Add(ForgetHint(n));

            PasswordBox pwFinal = pw;
            link.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                if (busySsid != null) return;
                if (n.Connected)
                {
                    busySsid = n.Ssid;
                    Render(last);
                    status.Text = "Disconnecting from " + n.Ssid + "...";
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Wifi.Disconnect();
                        Thread.Sleep(1200);
                        Dispatcher.BeginInvoke(new Action(delegate { busySsid = null; message = "Disconnected from " + n.Ssid; Refresh(); }));
                    });
                    return;
                }
                if (n.Known && n.Stale)
                {
                    // Windows sudah menolak profil ini; netsh hanya akan memberi error yang membingungkan
                    forgetSsid = forgetSsid == n.Ssid ? null : n.Ssid;
                    expanded = null;
                    Render(last);
                    return;
                }
                if (n.Known || Wifi.IsOpen(n)) { DoConnect(n, null); return; }
                if (pwFinal != null && pwFinal.Password.Length > 0) { DoConnect(n, pwFinal.Password); return; }
                expanded = open ? null : n.Ssid;    // minta kata sandi dulu
                Render(last);
            };
            return outer;
        }

        void DoConnect(WifiNet n, string password)
        {
            busySsid = n.Ssid;
            Render(last);
            status.Text = "Connecting to " + n.Ssid + "...";
            bool wasKnown = n.Known;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = Wifi.Connect(n, password);
                bool ok = false;
                if (err == null)
                {
                    for (int i = 0; i < 12 && !ok; i++) { Thread.Sleep(700); ok = SysInfo.Ssid() == n.Ssid; }
                }
                if (!ok && !wasKnown) Wifi.DeleteProfile(n.Ssid);   // kata sandi salah: profil baru dibuang
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    busySsid = null;
                    if (ok) { expanded = null; forgetSsid = null; message = "Connected to " + n.Ssid; }
                    else if (wasKnown) { forgetSsid = n.Ssid; message = "Could not connect to " + n.Ssid + " with its saved settings."; }
                    else message = err ?? "Could not connect to " + n.Ssid + ". Check the password.";
                    Refresh();
                }));
            });
        }

        FrameworkElement ForgetHint(WifiNet n)
        {
            StackPanel act = new StackPanel();
            act.Margin = new Thickness(42, 4, 6, 8);
            TextBlock t = new TextBlock();
            t.Text = "The saved settings for this network don't work anymore. Its password or security may have changed. Forget it, then connect again.";
            t.Foreground = UI.Ink(0xB0);
            t.FontSize = 11.5;
            t.FontFamily = UI.Text;
            t.TextWrapping = TextWrapping.Wrap;
            act.Children.Add(t);

            bool busy = busySsid != null;
            Border btn = new Border();
            btn.CornerRadius = new CornerRadius(8);
            btn.Padding = new Thickness(12, 5, 12, 5);
            btn.Margin = new Thickness(0, 7, 0, 0);
            btn.HorizontalAlignment = HorizontalAlignment.Left;
            btn.Background = UI.Ink(0x26);
            btn.Cursor = busy ? Cursors.Arrow : Cursors.Hand;
            if (!busy)
            {
                btn.MouseEnter += delegate { btn.Background = UI.Ink(0x48); };
                btn.MouseLeave += delegate { btn.Background = UI.Ink(0x26); };
            }
            TextBlock bt = new TextBlock();
            bt.Text = busySsid == n.Ssid ? "Forgetting..." : "Forget network";
            bt.Foreground = UI.Fg;
            bt.FontSize = 12;
            bt.FontFamily = UI.Text;
            btn.Child = bt;
            btn.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                if (busySsid != null) return;
                busySsid = n.Ssid;
                Render(last);
                status.Text = "Forgetting " + n.Ssid + "...";
                ThreadPool.QueueUserWorkItem(delegate
                {
                    bool ok = Wifi.DeleteProfile(n.Ssid);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        busySsid = null;
                        forgetSsid = null;
                        if (ok)
                        {
                            n.Known = false;
                            n.Stale = false;
                            bool open = Wifi.IsOpen(n);
                            expanded = open ? null : n.Ssid;     // langsung tampilkan kotak kata sandi
                            message = "Forgot " + n.Ssid + (open ? ". Press the link icon to connect again." : ". Type the password to connect again.");
                        }
                        else message = "Could not forget " + n.Ssid + ". Open Network settings > Manage known networks.";
                        Refresh();
                    }));
                });
            };
            act.Children.Add(btn);
            return act;
        }
    }

    // ----- Bluetooth: radio, daftar perangkat, connect/disconnect audio -----
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumeratorFull
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDeviceFull dev);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDeviceFull dev);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint n);
        [PreserveSig] int Item(uint i, out IMMDeviceFull dev);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceFull
    {
        [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDeviceTopology
    {
        [PreserveSig] int GetConnectorCount(out uint n);
        [PreserveSig] int GetConnector(uint i, out IConnector c);
    }

    [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IConnector
    {
        [PreserveSig] int GetConnType(out int t);
        [PreserveSig] int GetDataFlow(out int f);
        [PreserveSig] int ConnectTo(IntPtr other);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected([MarshalAs(UnmanagedType.Bool)] out bool c);
        [PreserveSig] int GetConnectedTo(out IntPtr other);
        [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KSPROPERTY { public Guid Set; public uint Id; public uint Flags; }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KSPROPERTY p, uint len, IntPtr data, uint dataLen, out uint ret);
    }

    class BtDev
    {
        public string Key;                  // nama (perangkat dual-mode muncul 2x: klasik + LE)
        public string Name;
        public string Address;              // AABBCCDDEEFF
        public bool Paired, Connected;
        public int Major = -1;              // kelas perangkat klasik (4 = audio, 5 = keyboard/mouse, 2 = ponsel)
        public int Signal = int.MinValue;
        public global::Windows.Devices.Enumeration.DeviceInformation Info;
    }

    class BtAudio { public string FilterId; public string Name; public string Friendly; }

    static class Bt
    {
        public static readonly string[] Props = {
            "System.Devices.Aep.IsPaired", "System.Devices.Aep.IsConnected", "System.Devices.Aep.DeviceAddress",
            "System.Devices.Aep.SignalStrength", "System.Devices.Aep.Bluetooth.Cod.Major",
            "System.Devices.Aep.Bluetooth.Le.IsConnectable" };
        // pilihan resmi Windows: yang sudah dipasangkan langsung muncul (tanpa memindai),
        // perangkat baru di sekitar menyusul selama pemindaian berjalan
        public static string[] Selectors()
        {
            try
            {
                return new string[] {
                    global::Windows.Devices.Bluetooth.BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                    global::Windows.Devices.Bluetooth.BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                    global::Windows.Devices.Bluetooth.BluetoothDevice.GetDeviceSelectorFromPairingState(false),
                    global::Windows.Devices.Bluetooth.BluetoothLEDevice.GetDeviceSelectorFromPairingState(false) };
            }
            catch { return new string[0]; }
        }

        public static T Wait<T>(global::Windows.Foundation.IAsyncOperation<T> op, int ms)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (op.Status == global::Windows.Foundation.AsyncStatus.Started)
            {
                if (sw.ElapsedMilliseconds > ms) { op.Cancel(); throw new TimeoutException(); }
                Thread.Sleep(15);
            }
            if (op.Status != global::Windows.Foundation.AsyncStatus.Completed) throw new InvalidOperationException("WinRT call " + op.Status);
            return op.GetResults();
        }

        static global::Windows.Devices.Radios.Radio Radio()
        {
            try
            {
                foreach (var r in Wait(global::Windows.Devices.Radios.Radio.GetRadiosAsync(), 5000))
                    if (r.Kind == global::Windows.Devices.Radios.RadioKind.Bluetooth) return r;
            }
            catch { }
            return null;
        }

        // null = tidak ada adaptor Bluetooth
        public static bool? IsOn()
        {
            var r = Radio();
            if (r == null) return null;
            return r.State == global::Windows.Devices.Radios.RadioState.On;
        }

        // null = berhasil, selain itu pesan galat
        public static string SetOn(bool on)
        {
            try
            {
                var r = Radio();
                if (r == null) return "No Bluetooth adapter found";
                Wait(global::Windows.Devices.Radios.Radio.RequestAccessAsync(), 5000);
                var st = Wait(r.SetStateAsync(on ? global::Windows.Devices.Radios.RadioState.On : global::Windows.Devices.Radios.RadioState.Off), 8000);
                if (st != global::Windows.Devices.Radios.RadioAccessStatus.Allowed) return "Windows did not allow turning Bluetooth " + (on ? "on" : "off");
                return null;
            }
            catch (Exception e) { return "Could not turn Bluetooth " + (on ? "on" : "off") + " (" + e.Message + ")"; }
        }

        public static object Prop(global::Windows.Devices.Enumeration.DeviceInformation d, string key)
        {
            object v;
            try { if (d.Properties.TryGetValue(key, out v)) return v; } catch { }
            return null;
        }

        public static string Pair(global::Windows.Devices.Enumeration.DeviceInformation d, Action<string> pin)
        {
            try
            {
                var custom = d.Pairing.Custom;
                var handler = new global::Windows.Foundation.TypedEventHandler<
                    global::Windows.Devices.Enumeration.DeviceInformationCustomPairing,
                    global::Windows.Devices.Enumeration.DevicePairingRequestedEventArgs>(delegate(
                        global::Windows.Devices.Enumeration.DeviceInformationCustomPairing s,
                        global::Windows.Devices.Enumeration.DevicePairingRequestedEventArgs a)
                    {
                        if (!string.IsNullOrEmpty(a.Pin) && pin != null) pin(a.Pin);
                        a.Accept();
                    });
                custom.PairingRequested += handler;
                try
                {
                    var kinds = global::Windows.Devices.Enumeration.DevicePairingKinds.ConfirmOnly
                              | global::Windows.Devices.Enumeration.DevicePairingKinds.DisplayPin
                              | global::Windows.Devices.Enumeration.DevicePairingKinds.ConfirmPinMatch;
                    var res = Wait(custom.PairAsync(kinds), 45000);
                    if (res.Status == global::Windows.Devices.Enumeration.DevicePairingResultStatus.Paired
                        || res.Status == global::Windows.Devices.Enumeration.DevicePairingResultStatus.AlreadyPaired) return null;
                    return "Could not pair with " + d.Name + " (" + res.Status + "). Try Bluetooth settings.";
                }
                finally { custom.PairingRequested -= handler; }
            }
            catch (TimeoutException) { return "Pairing with " + d.Name + " timed out"; }
            catch (Exception e) { return "Could not pair with " + d.Name + " (" + e.Message + ")"; }
        }

        public static string Unpair(global::Windows.Devices.Enumeration.DeviceInformation d)
        {
            try
            {
                var res = Wait(d.Pairing.UnpairAsync(), 15000);
                if (res.Status == global::Windows.Devices.Enumeration.DeviceUnpairingResultStatus.Unpaired
                    || res.Status == global::Windows.Devices.Enumeration.DeviceUnpairingResultStatus.AlreadyUnpaired) return null;
                return "Could not remove " + d.Name + " (" + res.Status + ")";
            }
            catch (Exception e) { return "Could not remove " + d.Name + " (" + e.Message + ")"; }
        }

        // ----- audio: Windows tidak punya API publik untuk connect perangkat Bluetooth.
        // Pengaturan Suara memakai properti KS "oneshot reconnect/disconnect" pada filter audio Bluetooth;
        // cara yang sama dipakai di sini.
        static readonly Guid KsBtAudio = new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
        static readonly PROPERTYKEY PkFriendly = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
        static readonly PROPERTYKEY PkIface = new PROPERTYKEY { fmtid = new Guid("026e516e-b814-414b-83cd-856d6fef4822"), pid = 2 };

        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT v);

        static string ReadStr(IPropertyStore ps, PROPERTYKEY k)
        {
            PROPVARIANT v;
            if (ps.GetValue(ref k, out v) != 0) return null;
            try { return v.vt == 31 && v.p != IntPtr.Zero ? Marshal.PtrToStringUni(v.p) : null; }
            finally { PropVariantClear(ref v); }
        }

        // filter audio Bluetooth (juga yang sedang terputus)
        public static List<BtAudio> AudioFilters()
        {
            List<BtAudio> res = new List<BtAudio>();
            try
            {
                IMMDeviceEnumeratorFull en = (IMMDeviceEnumeratorFull)new MMDeviceEnumeratorCom();
                IMMDeviceCollection col;
                if (en.EnumAudioEndpoints(2, 0xF, out col) != 0 || col == null) return res;
                uint n;
                col.GetCount(out n);
                Guid iidTopo = typeof(IDeviceTopology).GUID;
                for (uint i = 0; i < n; i++)
                {
                    try
                    {
                        IMMDeviceFull dev;
                        if (col.Item(i, out dev) != 0 || dev == null) continue;
                        object o;
                        if (dev.Activate(ref iidTopo, 23, IntPtr.Zero, out o) != 0 || o == null) continue;
                        IDeviceTopology topo = (IDeviceTopology)o;
                        uint cc;
                        if (topo.GetConnectorCount(out cc) != 0 || cc == 0) continue;
                        IConnector c;
                        if (topo.GetConnector(0, out c) != 0 || c == null) continue;
                        string fid;
                        if (c.GetDeviceIdConnectedTo(out fid) != 0 || fid == null) continue;
                        if (fid.IndexOf("bth", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (res.Any(x => x.FilterId == fid)) continue;
                        BtAudio a = new BtAudio { FilterId = fid };
                        IPropertyStore ps;
                        if (dev.OpenPropertyStore(0, out ps) == 0 && ps != null)
                        {
                            a.Name = ReadStr(ps, PkIface);
                            a.Friendly = ReadStr(ps, PkFriendly);
                        }
                        res.Add(a);
                    }
                    catch { }
                }
            }
            catch { }
            return res;
        }

        public static List<BtAudio> Match(List<BtAudio> filters, BtDev d)
        {
            List<BtAudio> res = new List<BtAudio>();
            if (filters == null) return res;
            foreach (BtAudio a in filters)
            {
                bool m = (d.Address != null && a.FilterId.ToUpperInvariant().Contains(d.Address))
                      || (a.Name != null && (string.Equals(a.Name, d.Name, StringComparison.OrdinalIgnoreCase)
                                             || a.Name.StartsWith(d.Name + " ", StringComparison.OrdinalIgnoreCase)))
                      || (a.Friendly != null && a.Friendly.IndexOf("(" + d.Name + ")", StringComparison.OrdinalIgnoreCase) >= 0);
                if (m) res.Add(a);
            }
            return res;
        }

        public static bool AudioConnect(List<BtAudio> filters, bool connect)
        {
            bool ok = false;
            try
            {
                IMMDeviceEnumeratorFull en = (IMMDeviceEnumeratorFull)new MMDeviceEnumeratorCom();
                Guid iidKs = typeof(IKsControl).GUID;
                // A2DP dulu: menyambungkan/memutus itu biasanya ikut membawa profil lain (hands-free)
                foreach (BtAudio a in filters.OrderBy(x => x.FilterId.IndexOf("110b", StringComparison.OrdinalIgnoreCase) >= 0 ? 0 : 1))
                {
                    try
                    {
                        IMMDeviceFull dev;
                        if (en.GetDevice(a.FilterId, out dev) != 0 || dev == null) continue;
                        object o;
                        if (dev.Activate(ref iidKs, 23, IntPtr.Zero, out o) != 0 || o == null) continue;
                        KSPROPERTY p = new KSPROPERTY { Set = KsBtAudio, Id = connect ? 0u : 1u, Flags = 1 };
                        uint ret;
                        if (((IKsControl)o).KsProperty(ref p, (uint)Marshal.SizeOf(typeof(KSPROPERTY)), IntPtr.Zero, 0, out ret) == 0) ok = true;
                    }
                    catch { }
                    if (ok && connect) break;
                }
            }
            catch { }
            return ok;
        }
    }

    // ----- output suara: daftar speaker/headset aktif dan ganti perangkat default -----
    // Windows tidak punya API publik untuk mengganti perangkat default. Pengaturan Suara memakai IPolicyConfig;
    // cara yang sama dipakai di sini. Method sebelum SetDefaultEndpoint hanya pengisi urutan vtable (tidak dipanggil).
    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    class PolicyConfigCom { }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat();
        [PreserveSig] int GetDeviceFormat();
        [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat();
        [PreserveSig] int GetProcessingPeriod();
        [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode();
        [PreserveSig] int SetShareMode();
        [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    }

    class AudioOut
    {
        public string Id;
        public string Name;                 // "Speakers", "Headphones", atau nama yang diberi pengguna
        public string Sub;                  // nama perangkat keras, mis. "Realtek(R) Audio"
        public int Form = 10;               // EndpointFormFactor: 1 speaker, 3 headphone, 5 headset, 9 HDMI/monitor
        public bool Default;
    }

    static class AudioOuts
    {
        static readonly PROPERTYKEY PkForm = new PROPERTYKEY { fmtid = new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), pid = 0 };
        static readonly PROPERTYKEY PkDesc = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 2 };
        static readonly PROPERTYKEY PkFriendly = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
        static readonly PROPERTYKEY PkIface = new PROPERTYKEY { fmtid = new Guid("026e516e-b814-414b-83cd-856d6fef4822"), pid = 2 };

        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT v);

        static string Str(IPropertyStore ps, PROPERTYKEY k)
        {
            PROPVARIANT v;
            if (ps.GetValue(ref k, out v) != 0) return null;
            try { return v.vt == 31 && v.p != IntPtr.Zero ? Marshal.PtrToStringUni(v.p) : null; }
            finally { PropVariantClear(ref v); }
        }

        static int UInt(IPropertyStore ps, PROPERTYKEY k, int fallback)
        {
            PROPVARIANT v;
            if (ps.GetValue(ref k, out v) != 0) return fallback;
            try { return v.vt == 19 ? (int)(v.p.ToInt64() & 0xFFFFFFFF) : fallback; }
            finally { PropVariantClear(ref v); }
        }

        // perangkat output yang aktif (tercolok/tersambung), default ditandai
        public static List<AudioOut> List()
        {
            List<AudioOut> res = new List<AudioOut>();
            try
            {
                IMMDeviceEnumeratorFull en = (IMMDeviceEnumeratorFull)new MMDeviceEnumeratorCom();
                string def = null;
                IMMDeviceFull d0;
                if (en.GetDefaultAudioEndpoint(0, 0, out d0) == 0 && d0 != null) d0.GetId(out def);
                IMMDeviceCollection col;
                if (en.EnumAudioEndpoints(0, 1, out col) != 0 || col == null) return res;
                uint n;
                col.GetCount(out n);
                for (uint i = 0; i < n; i++)
                {
                    try
                    {
                        IMMDeviceFull dev;
                        if (col.Item(i, out dev) != 0 || dev == null) continue;
                        AudioOut a = new AudioOut();
                        if (dev.GetId(out a.Id) != 0 || a.Id == null) continue;
                        a.Default = a.Id == def;
                        IPropertyStore ps;
                        if (dev.OpenPropertyStore(0, out ps) == 0 && ps != null)
                        {
                            a.Name = Str(ps, PkDesc);
                            a.Sub = Str(ps, PkIface);
                            a.Form = UInt(ps, PkForm, 10);
                            if (string.IsNullOrEmpty(a.Name)) { a.Name = Str(ps, PkFriendly); a.Sub = null; }
                        }
                        if (string.IsNullOrEmpty(a.Name)) a.Name = "Audio device";
                        res.Add(a);
                    }
                    catch { }
                }
            }
            catch { }
            return res;
        }

        // jadikan default untuk semua peran (konsol, multimedia, komunikasi), sama seperti Pengaturan Suara
        public static bool SetDefault(string id)
        {
            try
            {
                IPolicyConfig pc = (IPolicyConfig)new PolicyConfigCom();
                bool ok = false;
                for (int role = 0; role < 3; role++) if (pc.SetDefaultEndpoint(id, role) == 0) ok = true;
                return ok;
            }
            catch { return false; }
        }

        public static string Glyph(AudioOut a)
        {
            switch (a.Form)
            {
                case 3: return "";            // headphone
                case 5: case 6: return "";    // headset
                case 9: return "";            // HDMI / monitor
                case 1: return "";            // speaker
            }
            string s = ((a.Name ?? "") + " " + (a.Sub ?? "")).ToLowerInvariant();
            if (s.Contains("headphone") || s.Contains("earbud") || s.Contains("buds")) return "";
            if (s.Contains("headset") || s.Contains("hands-free")) return "";
            return "";
        }
    }

    class BtPanel : StackPanel
    {
        readonly StackPanel list = new StackPanel();
        readonly TextBlock status = new TextBlock();
        readonly Border switchHost = new Border();
        readonly Dictionary<string, global::Windows.Devices.Enumeration.DeviceInformation> devs =
            new Dictionary<string, global::Windows.Devices.Enumeration.DeviceInformation>();
        readonly List<global::Windows.Devices.Enumeration.DeviceWatcher> watchers =
            new List<global::Windows.Devices.Enumeration.DeviceWatcher>();
        readonly DispatcherTimer renderTimer = new DispatcherTimer();
        readonly DispatcherTimer quietTimer = new DispatcherTimer();
        bool quiet;                         // sudah lama memindai tapi belum ada perangkat baru
        List<BtAudio> audio;
        bool? radioOn;
        bool radioBusy;
        int gen;
        string expanded;
        string busyKey;
        string message;
        string lastSig;
        public Action OnClose;
        public Action<string> OnState;      // teks kecil di ubin Bluetooth Quick Settings

        public BtPanel()
        {
            Width = 300;
            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock title = new TextBlock();
            title.Text = "Bluetooth";
            title.Foreground = UI.Fg;
            title.FontSize = 15;
            title.FontWeight = FontWeights.SemiBold;
            title.FontFamily = UI.Text;
            title.Margin = new Thickness(4, 0, 0, 0);
            title.VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(title);
            switchHost.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(switchHost, 1);
            head.Children.Add(switchHost);
            Border refresh = IconButton("", "Refresh");
            refresh.MouseLeftButtonUp += delegate { Start(); };
            Grid.SetColumn(refresh, 2);
            head.Children.Add(refresh);
            Children.Add(head);

            status.Foreground = UI.Ink(0xB0);
            status.FontSize = 12;
            status.FontFamily = UI.Text;
            status.TextWrapping = TextWrapping.Wrap;
            status.Margin = new Thickness(4, 2, 4, 8);

            // tinggi sama dengan panel Wi-Fi supaya popup tidak melompat
            Grid body = new Grid();
            body.Height = 340;
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            body.Children.Add(status);
            ScrollViewer sv = new ScrollViewer();
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.Content = list;
            Grid.SetRow(sv, 1);
            body.Children.Add(sv);
            Children.Add(body);

            Border settings = new Border();
            settings.CornerRadius = new CornerRadius(10);
            settings.Padding = new Thickness(8, 7, 8, 7);
            settings.Margin = new Thickness(0, 8, 0, 0);
            settings.Background = Brushes.Transparent;
            settings.Cursor = Cursors.Hand;
            UI.Hover(settings, 0x30);
            StackPanel sr = new StackPanel();
            sr.Orientation = Orientation.Horizontal;
            sr.Children.Add(UI.Glyph("", 13));
            TextBlock st = new TextBlock();
            st.Text = "Bluetooth settings";
            st.Foreground = UI.Fg;
            st.FontSize = 12.5;
            st.FontFamily = UI.Text;
            st.Margin = new Thickness(10, 0, 0, 0);
            sr.Children.Add(st);
            settings.Child = sr;
            settings.MouseLeftButtonUp += delegate { if (OnClose != null) OnClose(); Launcher.Open("ms-settings:bluetooth"); };
            Children.Add(settings);

            renderTimer.Interval = TimeSpan.FromMilliseconds(400);
            renderTimer.Tick += delegate { renderTimer.Stop(); Render(); };
            quietTimer.Interval = TimeSpan.FromSeconds(15);
            quietTimer.Tick += delegate { quietTimer.Stop(); quiet = true; lastSig = null; Render(); };
            IsVisibleChanged += delegate { if (!IsVisible) Stop(); };
        }

        static Border IconButton(string glyph, string tip)
        {
            Border b = new Border();
            b.Width = 30;
            b.Height = 28;
            b.CornerRadius = new CornerRadius(8);
            b.Background = Brushes.Transparent;
            b.Cursor = Cursors.Hand;
            b.ToolTip = tip;
            UI.Hover(b, 0x30);
            b.Child = UI.Glyph(glyph, 13);
            return b;
        }

        FrameworkElement Switch(bool on)
        {
            Border b = new Border();
            b.Width = 40;
            b.Height = 20;
            b.Margin = new Thickness(0, 0, 6, 0);
            b.CornerRadius = new CornerRadius(10);
            b.Cursor = radioBusy ? Cursors.Wait : Cursors.Hand;
            b.ToolTip = on ? "Turn Bluetooth off" : "Turn Bluetooth on";
            b.Opacity = radioBusy ? 0.5 : 1;
            b.Background = on ? new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)) : UI.Ink(0x40);
            Border knob = new Border();
            knob.Width = 14;
            knob.Height = 14;
            knob.CornerRadius = new CornerRadius(7);
            knob.Background = on ? Brushes.Black : UI.Fg;
            knob.Margin = new Thickness(3);
            knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            b.Child = knob;
            b.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; SetRadio(!on); };
            return b;
        }

        void SetRadio(bool on)
        {
            if (radioBusy) return;
            radioBusy = true;
            message = on ? "Turning Bluetooth on..." : "Turning Bluetooth off...";
            Render();
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = Bt.SetOn(on);
                Thread.Sleep(600);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    radioBusy = false;
                    message = err;
                    Start();
                }));
            });
        }

        public void Start()
        {
            Stop();
            int g = ++gen;
            expanded = null;
            lastSig = null;
            if (!radioBusy && message == null) status.Text = "Looking for devices...";
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool? on = Bt.IsOn();
                List<BtAudio> au = on == true ? Bt.AudioFilters() : null;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (g != gen) return;
                    radioOn = on;
                    audio = au;
                    lastSig = null;
                    Render();
                    if (on == true && IsVisible) { StartWatchers(g); quietTimer.Start(); }
                }));
            });
        }

        public void Stop()
        {
            gen++;
            renderTimer.Stop();
            quietTimer.Stop();
            quiet = false;
            foreach (var w in watchers)
            {
                try
                {
                    if (w.Status == global::Windows.Devices.Enumeration.DeviceWatcherStatus.Started
                        || w.Status == global::Windows.Devices.Enumeration.DeviceWatcherStatus.EnumerationCompleted) w.Stop();
                }
                catch { }
            }
            watchers.Clear();
            devs.Clear();
        }

        void StartWatchers(int g)
        {
            foreach (string sel in Bt.Selectors())
            {
                try
                {
                    var w = global::Windows.Devices.Enumeration.DeviceInformation.CreateWatcher(sel, Bt.Props,
                        global::Windows.Devices.Enumeration.DeviceInformationKind.AssociationEndpoint);
                    w.Added += delegate(global::Windows.Devices.Enumeration.DeviceWatcher s, global::Windows.Devices.Enumeration.DeviceInformation d)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate { if (g != gen) return; devs[d.Id] = d; Soon(); }));
                    };
                    w.Updated += delegate(global::Windows.Devices.Enumeration.DeviceWatcher s, global::Windows.Devices.Enumeration.DeviceInformationUpdate u)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            if (g != gen) return;
                            global::Windows.Devices.Enumeration.DeviceInformation d;
                            if (devs.TryGetValue(u.Id, out d)) { try { d.Update(u); } catch { } Soon(); }
                        }));
                    };
                    w.Removed += delegate(global::Windows.Devices.Enumeration.DeviceWatcher s, global::Windows.Devices.Enumeration.DeviceInformationUpdate u)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate { if (g != gen) return; if (devs.Remove(u.Id)) Soon(); }));
                    };
                    w.EnumerationCompleted += delegate(global::Windows.Devices.Enumeration.DeviceWatcher s, object o)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate { if (g != gen) return; Soon(); }));
                    };
                    watchers.Add(w);
                    w.Start();
                }
                catch { }
            }
        }

        void Soon() { if (!renderTimer.IsEnabled) renderTimer.Start(); }

        List<BtDev> Collect()
        {
            Dictionary<string, BtDev> map = new Dictionary<string, BtDev>();
            foreach (var d in devs.Values)
            {
                string name = (d.Name ?? "").Trim();
                if (name.Length == 0) continue;
                bool paired = (Bt.Prop(d, "System.Devices.Aep.IsPaired") as bool?) == true;
                bool conn = (Bt.Prop(d, "System.Devices.Aep.IsConnected") as bool?) == true;
                bool le = d.Id.IndexOf("BluetoothLE", StringComparison.OrdinalIgnoreCase) >= 0;
                // perangkat LE asing yang tidak bisa disambungkan (beacon, TV, dll) cuma bikin ramai
                if (!paired && le && (Bt.Prop(d, "System.Devices.Aep.Bluetooth.Le.IsConnectable") as bool?) != true) continue;
                string key = (paired ? "p:" : "n:") + name.ToLowerInvariant();
                BtDev x;
                if (!map.TryGetValue(key, out x))
                {
                    x = new BtDev { Key = key, Name = name, Paired = paired };
                    map[key] = x;
                }
                if (x.Info == null || (!le && x.Info.Id.IndexOf("BluetoothLE", StringComparison.OrdinalIgnoreCase) >= 0)) x.Info = d;
                if (conn) x.Connected = true;
                string addr = Bt.Prop(d, "System.Devices.Aep.DeviceAddress") as string;
                if (addr != null && (x.Address == null || !le)) x.Address = addr.Replace(":", "").Replace("-", "").ToUpperInvariant();
                object major = Bt.Prop(d, "System.Devices.Aep.Bluetooth.Cod.Major");
                if (major != null && x.Major < 0) { try { x.Major = Convert.ToInt32(major); } catch { } }
                object sig = Bt.Prop(d, "System.Devices.Aep.SignalStrength");
                if (sig != null) { try { x.Signal = Math.Max(x.Signal, Convert.ToInt32(sig)); } catch { } }
            }
            List<BtDev> res = map.Values.ToList();
            // perangkat yang sudah dipasangkan tidak usah muncul lagi di "Nearby"
            HashSet<string> pairedNames = new HashSet<string>(res.Where(x => x.Paired).Select(x => x.Name.ToLowerInvariant()));
            res.RemoveAll(x => !x.Paired && pairedNames.Contains(x.Name.ToLowerInvariant()));
            return res;
        }

        void Render()
        {
            switchHost.Child = radioOn == null ? null : Switch(radioOn == true);
            if (OnState != null) OnState(radioOn == null ? "Unavailable" : radioOn == false ? "Off" : "On");
            if (radioOn != true)
            {
                list.Children.Clear();
                lastSig = null;
                status.Text = message ?? (radioOn == null ? "No Bluetooth adapter found." : "Bluetooth is off.");
                if (busyKey == null && !radioBusy) message = null;
                return;
            }
            List<BtDev> all = Collect();
            List<BtDev> mine = all.Where(x => x.Paired).OrderBy(x => x.Connected ? 0 : 1).ThenBy(x => x.Name).ToList();
            List<BtDev> near = all.Where(x => !x.Paired).OrderByDescending(x => x.Signal).ThenBy(x => x.Name).Take(12).ToList();
            BtDev con = mine.FirstOrDefault(x => x.Connected);
            if (OnState != null && con != null) OnState(con.Name);
            if (message != null) { status.Text = message; if (busyKey == null && !radioBusy) message = null; }
            else if (con != null) status.Text = "Connected to " + con.Name + (mine.Count(x => x.Connected) > 1 ? " +" + (mine.Count(x => x.Connected) - 1) : "");
            else status.Text = "No device connected";

            // tidak usah bangun ulang kalau tidak ada yang berubah (sinyal berubah terus)
            StringBuilder sb = new StringBuilder();
            sb.Append(expanded).Append('|').Append(busyKey).Append('|').Append(quiet).Append('|');
            foreach (BtDev x in mine.Concat(near)) sb.Append(x.Key).Append(x.Connected ? '1' : '0').Append(HasAudio(x) ? 'a' : '-').Append(';');
            string sig = sb.ToString();
            if (sig == lastSig) return;
            lastSig = sig;

            list.Children.Clear();
            if (mine.Count > 0)
            {
                list.Children.Add(Section("Your devices"));
                foreach (BtDev x in mine) list.Children.Add(Row(x));
            }
            list.Children.Add(Section(near.Count > 0 ? "Nearby" : "Nearby · searching..."));
            foreach (BtDev x in near) list.Children.Add(Row(x));
            if (near.Count == 0 && quiet)
            {
                TextBlock hint = Section("Nothing new found yet. Put the device in pairing mode and keep it close.");
                hint.TextWrapping = TextWrapping.Wrap;
                hint.Margin = new Thickness(6, 0, 6, 0);
                list.Children.Add(hint);
            }
        }

        static TextBlock Section(string text)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.Foreground = UI.Ink(0x90);
            t.FontSize = 11;
            t.FontFamily = UI.Text;
            t.Margin = new Thickness(6, 6, 0, 3);
            return t;
        }

        bool HasAudio(BtDev x) { return x.Paired && Bt.Match(audio, x).Count > 0; }

        static string Icon(BtDev x)
        {
            string n = x.Name.ToLowerInvariant();
            if (x.Major == 4 || n.Contains("bud") || n.Contains("headphone") || n.Contains("headset") || n.Contains("airpods") || n.Contains("earphone")) return "";
            if (n.Contains("speaker") || n.Contains("soundbar")) return "";
            if (n.Contains("keyboard")) return "";
            if (n.Contains("mouse")) return "";
            if (n.Contains("controller") || n.Contains("gamepad")) return "";
            if (x.Major == 2) return "";
            if (x.Major == 1) return "";
            if (x.Major == 5) return "";
            return "";
        }

        FrameworkElement Row(BtDev x)
        {
            bool open = expanded == x.Key;
            bool busy = busyKey == x.Key;
            List<BtAudio> au = x.Paired ? Bt.Match(audio, x) : new List<BtAudio>();
            StackPanel outer = new StackPanel();
            Border b = new Border();
            b.CornerRadius = new CornerRadius(10);
            b.Padding = new Thickness(10, 6, 6, 6);
            b.Margin = new Thickness(0, 1, 0, 1);
            Brush normalBg = open ? UI.Ink(0x26) : Brushes.Transparent;
            b.Background = normalBg;
            b.Cursor = Cursors.Hand;
            b.MouseEnter += delegate { b.Background = UI.Ink(0x1E); };
            b.MouseLeave += delegate { b.Background = normalBg; };
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock ic = UI.Glyph(Icon(x), 16);
            ic.Width = 22;
            g.Children.Add(ic);
            StackPanel txt = new StackPanel();
            txt.Margin = new Thickness(10, 0, 0, 0);
            txt.VerticalAlignment = VerticalAlignment.Center;
            TextBlock name = new TextBlock();
            name.Text = x.Name;
            name.Foreground = UI.Fg;
            name.FontSize = 13.5;
            name.FontFamily = UI.Text;
            name.FontWeight = x.Connected ? FontWeights.SemiBold : FontWeights.Normal;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            txt.Children.Add(name);
            TextBlock sub = new TextBlock();
            sub.Text = busy ? "Working..." : x.Connected ? "Connected" : x.Paired ? "Paired" : "Ready to pair";
            sub.Foreground = x.Connected ? (Brush)UI.AccentInk : UI.Ink(0x90);
            sub.FontSize = 11;
            sub.FontFamily = UI.Text;
            txt.Children.Add(sub);
            Grid.SetColumn(txt, 1);
            g.Children.Add(txt);

            // tombol bulat: pasangkan (perangkat baru) atau connect/disconnect (audio)
            if (!x.Paired || au.Count > 0)
            {
                Border btn = new Border();
                btn.Width = 30;
                btn.Height = 30;
                btn.CornerRadius = new CornerRadius(15);
                btn.Margin = new Thickness(8, 0, 0, 0);
                btn.VerticalAlignment = VerticalAlignment.Center;
                btn.Cursor = busy ? Cursors.Arrow : Cursors.Hand;
                btn.ToolTip = busy ? "Working..." : !x.Paired ? "Pair" : x.Connected ? "Disconnect" : "Connect";
                Brush nb = x.Connected ? (Brush)new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)) : UI.Ink(0x26);
                Brush hb = x.Connected ? (Brush)new SolidColorBrush(Color.FromRgb(0x7D, 0xD8, 0xFF)) : UI.Ink(0x48);
                btn.Background = nb;
                if (!busy)
                {
                    btn.MouseEnter += delegate { btn.Background = hb; };
                    btn.MouseLeave += delegate { btn.Background = nb; };
                }
                TextBlock bg = UI.Glyph(busy ? "" : !x.Paired ? "" : "", 14);
                if (x.Connected) bg.Foreground = Brushes.Black;
                btn.Child = bg;
                btn.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    if (busyKey != null) return;
                    if (!x.Paired) DoPair(x);
                    else DoAudio(x, au, !x.Connected);
                };
                Grid.SetColumn(btn, 2);
                g.Children.Add(btn);
            }
            b.Child = g;
            b.MouseLeftButtonUp += delegate
            {
                if (busyKey != null) return;
                if (!x.Paired) { DoPair(x); return; }
                expanded = open ? null : x.Key;
                Render();
            };
            outer.Children.Add(b);

            if (open && x.Paired)
            {
                StackPanel act = new StackPanel();
                act.Orientation = Orientation.Horizontal;
                act.Margin = new Thickness(38, 2, 6, 6);
                if (au.Count == 0)
                {
                    TextBlock note = new TextBlock();
                    note.Text = x.Connected ? "Connects on its own" : "Turn the device on to connect";
                    note.Foreground = UI.Ink(0x90);
                    note.FontSize = 11;
                    note.FontFamily = UI.Text;
                    note.VerticalAlignment = VerticalAlignment.Center;
                    note.Margin = new Thickness(4, 0, 10, 0);
                    act.Children.Add(note);
                }
                Border rm = new Border();
                rm.CornerRadius = new CornerRadius(8);
                rm.Padding = new Thickness(8, 4, 8, 4);
                rm.Background = UI.Ink(0x1E);
                rm.Cursor = Cursors.Hand;
                UI.Hover(rm, 0x38);
                StackPanel rs = new StackPanel();
                rs.Orientation = Orientation.Horizontal;
                rs.Children.Add(UI.Glyph("", 11));
                TextBlock rt = new TextBlock();
                rt.Text = "Remove device";
                rt.Foreground = UI.Fg;
                rt.FontSize = 11.5;
                rt.FontFamily = UI.Text;
                rt.Margin = new Thickness(6, 0, 0, 0);
                rs.Children.Add(rt);
                rm.Child = rs;
                rm.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; DoUnpair(x); };
                act.Children.Add(rm);
                outer.Children.Add(act);
            }
            return outer;
        }

        void Busy(BtDev x, string msg)
        {
            busyKey = x.Key;
            message = msg;
            lastSig = null;
            Render();
        }

        void Done(string msg)
        {
            busyKey = null;
            message = msg;
            lastSig = null;
            Render();
        }

        void DoAudio(BtDev x, List<BtAudio> au, bool connect)
        {
            Busy(x, (connect ? "Connecting to " : "Disconnecting from ") + x.Name + "...");
            int g = gen;
            string key = x.Key;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool ok = Bt.AudioConnect(au, connect);
                // tunggu Windows melaporkan status baru lewat watcher
                bool done = false;
                for (int i = 0; i < 24 && ok && !done; i++)
                {
                    Thread.Sleep(500);
                    Dispatcher.Invoke(new Action(delegate
                    {
                        BtDev now = Collect().FirstOrDefault(d => d.Key == key);
                        done = now != null && now.Connected == connect;
                    }));
                }
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (g != gen) { busyKey = null; return; }
                    Done(!ok ? "Could not " + (connect ? "connect to " : "disconnect from ") + x.Name
                         : done ? (connect ? "Connected to " : "Disconnected from ") + x.Name
                         : connect ? "Could not reach " + x.Name + ". Is it on and nearby?" : null);
                }));
            });
        }

        void DoPair(BtDev x)
        {
            Busy(x, "Pairing with " + x.Name + "...");
            int g = gen;
            var info = x.Info;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = Bt.Pair(info, delegate(string pin)
                {
                    Dispatcher.BeginInvoke(new Action(delegate { message = "Pairing with " + x.Name + " - PIN " + pin; Render(); }));
                });
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (g != gen) { busyKey = null; return; }
                    Done(err ?? "Paired with " + x.Name);
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        List<BtAudio> au = Bt.AudioFilters();
                        Dispatcher.BeginInvoke(new Action(delegate { if (g == gen) { audio = au; lastSig = null; Render(); } }));
                    });
                }));
            });
        }

        void DoUnpair(BtDev x)
        {
            Busy(x, "Removing " + x.Name + "...");
            int g = gen;
            var info = x.Info;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = Bt.Unpair(info);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (g != gen) { busyKey = null; return; }
                    expanded = null;
                    Done(err ?? "Removed " + x.Name);
                }));
            });
        }
    }

    // ----- Quick Settings versi dock -----
    class QuickPop : Popover
    {
        readonly TextBlock wifiName = new TextBlock();
        readonly TextBlock batText = new TextBlock();
        readonly TextBlock volIcon = UI.Glyph("", 16);
        readonly FlatSlider bright = new FlatSlider();
        readonly FlatSlider volume = new FlatSlider();
        readonly FrameworkElement brightRow;
        readonly DispatcherTimer brightTimer = new DispatcherTimer();
        int pendingBright = -1;
        public Action OnWifi;
        readonly WifiPanel wifiPanel = new WifiPanel();
        readonly BtPanel btPanel = new BtPanel();
        readonly TextBlock btName = new TextBlock();
        readonly Border wifiArea = new Border();      // panel samping: Wi-Fi atau Bluetooth
        StackPanel mainCol;                           // ubin + slider Quick Settings
        bool sideLeft;                                // panel samping dibuka di kiri ubin

        // satu popup, beberapa tampilan: tiap ikon dock membuka pengaturannya sendiri,
        // "all" = Quick Settings lengkap (dibuka dari tautan "Quick Settings" di bawah tiap tampilan)
        public string Mode = "all";
        readonly Border card;
        readonly FrameworkElement allView;
        readonly StackPanel wifiView = new StackPanel();
        readonly StackPanel soundView = new StackPanel();
        readonly StackPanel batteryView = new StackPanel();
        readonly Border wifiHost = new Border();
        FlatSlider volume2 = new FlatSlider();
        readonly TextBlock volIcon2 = UI.Glyph("", 16);
        readonly TextBlock volPct = new TextBlock();
        readonly BatteryRing bigRing = new BatteryRing(56);
        readonly TextBlock batTitle = new TextBlock();
        readonly TextBlock batSub = new TextBlock();
        FlatSlider bright2 = new FlatSlider();
        FrameworkElement brightRow2;
        Action<double> onBright, onBrightDone;

        void ToggleSide(FrameworkElement panel)
        {
            bool shown = wifiArea.Visibility == Visibility.Visible;
            if (shown && wifiArea.Child == panel)
            {
                HoldEdge(!sideLeft);
                wifiArea.Visibility = Visibility.Collapsed;
                return;
            }
            if (!shown)
            {
                // dock kanan: buka ke kiri (menjauhi dock). Dock bawah: ke kanan bila muat di layar, kalau tidak ke kiri.
                double panelW = 300 + 28 + 1;
                sideLeft = Layout.Side == 2 || (Layout.Side == 0 && FinalLeft + ActualWidth + panelW > Popover.Scr.Right);
                Grid.SetColumn(mainCol, sideLeft ? 1 : 0);
                Grid.SetColumn(wifiArea, sideLeft ? 0 : 1);
                wifiArea.BorderThickness = sideLeft ? new Thickness(0, 0, 1, 0) : new Thickness(1, 0, 0, 0);
                HoldEdge(!sideLeft);
            }
            if (wifiArea.Child != panel) { Detach(panel); wifiArea.Child = panel; }
            wifiArea.Visibility = Visibility.Visible;
            if (panel == wifiPanel) wifiPanel.Start(); else btPanel.Start();
        }

        public QuickPop()
        {
            card = UI.Card(20, 14);
            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(16, 16, 16, 12);
            sp.Width = 336;

            UniformGrid tiles = new UniformGrid();
            tiles.Columns = 3;
            tiles.Children.Add(Tile("", "Wi-Fi", wifiName, "slidedock:wifi"));
            tiles.Children.Add(Tile("", "Bluetooth", btName, "slidedock:bluetooth"));
            tiles.Children.Add(Tile("", "Airplane mode", null, "ms-settings:network-airplanemode"));
            tiles.Children.Add(Tile("", "Energy saver", null, "ms-settings:batterysaver"));
            tiles.Children.Add(Tile("", "Night light", null, "ms-settings:nightlight"));
            tiles.Children.Add(Tile("", "Accessibility", null, "ms-settings:easeofaccess"));
            sp.Children.Add(tiles);

            brightRow = SliderRow(UI.Glyph("", 16), bright);
            brightRow.Margin = new Thickness(0, 14, 0, 0);
            sp.Children.Add(brightRow);
            foreach (TextBlock vi in new TextBlock[] { volIcon, volIcon2 })
            {
                vi.Cursor = Cursors.Hand;
                vi.ToolTip = "Mute / unmute";
                vi.MouseLeftButtonUp += delegate
                {
                    SysInfo.SetMute(!SysInfo.Muted());
                    UpdateVolIcon();
                };
            }
            FrameworkElement volRow = SliderRow(volIcon, volume);
            volRow.Margin = new Thickness(0, 6, 0, 0);
            sp.Children.Add(volRow);

            Border sep = new Border();
            sep.Height = 1;
            sep.Margin = new Thickness(0, 12, 0, 8);
            sep.Background = UI.Ink(0x26);
            sp.Children.Add(sep);

            Grid foot = new Grid();
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            batText.Foreground = UI.Fg;
            batText.FontSize = 12.5;
            batText.FontFamily = UI.Text;
            batText.VerticalAlignment = VerticalAlignment.Center;
            foot.Children.Add(batText);
            Border gear = new Border();
            gear.Width = 32;
            gear.Height = 30;
            gear.CornerRadius = new CornerRadius(8);
            gear.Background = Brushes.Transparent;
            gear.Cursor = Cursors.Hand;
            gear.ToolTip = "Settings";
            UI.Hover(gear, 0x30);
            gear.Child = UI.Glyph("", 14);
            gear.MouseLeftButtonUp += delegate { HidePanel(); Launcher.Open("ms-settings:"); };
            Grid.SetColumn(gear, 1);
            foot.Children.Add(gear);
            sp.Children.Add(foot);

            // Quick Settings + panel Wi-Fi di sebelah kanannya
            Grid two = new Grid();
            two.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            two.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            two.Children.Add(sp);
            mainCol = sp;
            wifiArea.BorderBrush = UI.Ink(0x26);
            wifiArea.BorderThickness = new Thickness(1, 0, 0, 0);
            wifiArea.Margin = new Thickness(0, 14, 0, 12);
            wifiArea.Padding = new Thickness(14, 0, 14, 0);
            wifiArea.Child = wifiPanel;
            wifiArea.Visibility = Visibility.Collapsed;
            Grid.SetColumn(wifiArea, 1);
            two.Children.Add(wifiArea);
            wifiPanel.OnClose = delegate { HidePanel(); };
            btPanel.OnClose = delegate { HidePanel(); };
            btPanel.OnState = delegate(string t) { btName.Text = t; };
            allView = two;

            BuildWifiView();
            AnchorCenter = true;
            card.Child = allView;
            Content = card;

            volume.Changed = delegate(double v) { SysInfo.SetVolume(v); volume2.Value = v; UpdateVolIcon(); };
            brightTimer.Interval = TimeSpan.FromMilliseconds(120);
            brightTimer.Tick += delegate
            {
                brightTimer.Stop();
                int v = pendingBright;
                if (v >= 0) ThreadPool.QueueUserWorkItem(delegate { SysInfo.SetBrightness(v); });
            };
            onBright = delegate(double v)
            {
                pendingBright = (int)Math.Round(v * 100);
                bright.Value = v;
                bright2.Value = v;
                if (!brightTimer.IsEnabled) brightTimer.Start();
            };
            onBrightDone = delegate(double v)
            {
                pendingBright = (int)Math.Round(v * 100);
                brightTimer.Stop();
                int x = pendingBright;
                ThreadPool.QueueUserWorkItem(delegate { SysInfo.SetBrightness(x); });
            };
            bright.Changed = onBright;
            bright.Committed = onBrightDone;
            BuildSideViews();
        }

        // ----- tampilan per ikon -----
        static TextBlock Heading(string text)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.Foreground = UI.Fg;
            t.FontSize = 15;
            t.FontWeight = FontWeights.SemiBold;
            t.FontFamily = UI.Text;
            t.Margin = new Thickness(4, 0, 0, 0);
            t.VerticalAlignment = VerticalAlignment.Center;
            return t;
        }

        static Border LinkButton(string glyph, string text, bool chevron)
        {
            Border b = new Border();
            b.CornerRadius = new CornerRadius(10);
            b.Padding = new Thickness(8, 7, 8, 7);
            b.Background = Brushes.Transparent;
            b.Cursor = Cursors.Hand;
            UI.Hover(b, 0x30);
            StackPanel sr = new StackPanel();
            sr.Orientation = Orientation.Horizontal;
            if (glyph != null) sr.Children.Add(UI.Glyph(glyph, 13));
            TextBlock t = new TextBlock();
            t.Text = text;
            t.Foreground = UI.Fg;
            t.FontSize = 12.5;
            t.FontFamily = UI.Text;
            t.VerticalAlignment = VerticalAlignment.Center;
            if (glyph != null) t.Margin = new Thickness(10, 0, 0, 0);
            sr.Children.Add(t);
            if (chevron)
            {
                TextBlock c = UI.Glyph("", 10);
                c.Margin = new Thickness(8, 1, 0, 0);
                c.Opacity = 0.75;
                sr.Children.Add(c);
            }
            b.Child = sr;
            return b;
        }

        // baris bawah tiap tampilan: [pengaturan terkait]  ...  [Quick Settings >]
        FrameworkElement Footer(string glyph, string text, string uri, bool stacked)
        {
            StackPanel f = new StackPanel();
            Border sep = new Border();
            sep.Height = 1;
            sep.Margin = new Thickness(0, 10, 0, 6);
            sep.Background = UI.Ink(0x26);
            f.Children.Add(sep);
            if (stacked)
            {
                // kolom sempit: tautan ditumpuk, isinya di tengah
                if (text != null)
                {
                    Border l2 = LinkButton(glyph, text, false);
                    ((FrameworkElement)l2.Child).HorizontalAlignment = HorizontalAlignment.Center;
                    l2.MouseLeftButtonUp += delegate { HidePanel(); Launcher.Open(uri); };
                    f.Children.Add(l2);
                }
                Border a2 = LinkButton(null, "Quick Settings", true);
                ((FrameworkElement)a2.Child).HorizontalAlignment = HorizontalAlignment.Center;
                a2.MouseLeftButtonUp += delegate { SwitchMode("all"); };
                f.Children.Add(a2);
                return f;
            }
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (text != null)
            {
                Border left = LinkButton(glyph, text, false);
                left.HorizontalAlignment = HorizontalAlignment.Left;
                left.MouseLeftButtonUp += delegate { HidePanel(); Launcher.Open(uri); };
                g.Children.Add(left);
            }
            Border all = LinkButton(null, "Quick Settings", true);
            all.MouseLeftButtonUp += delegate { SwitchMode("all"); };
            Grid.SetColumn(all, 1);
            g.Children.Add(all);
            f.Children.Add(g);
            return f;
        }

        void BuildWifiView()
        {
            wifiView.Margin = new Thickness(16, 16, 16, 10);
            wifiView.Children.Add(wifiHost);
            wifiView.Children.Add(Footer(null, null, null, false));
        }

        static void Detach(FrameworkElement e)
        {
            Panel p = e.Parent as Panel;
            if (p != null) { p.Children.Remove(e); return; }
            Decorator dc = e.Parent as Decorator;
            if (dc != null) dc.Child = null;
        }

        // dock di kiri/kanan: tampilan volume & baterai dibuat tegak (slider vertikal, isi ditumpuk)
        bool builtV, builtSimple;

        void BuildSideViews()
        {
            builtV = Layout.V;
            builtSimple = Prefs.SimplePanels;
            BuildSoundView();
            BuildBatteryView();
        }

        // ----- gaya Simple: tautan jadi tombol ikon (nama muncul sebagai tooltip), tanpa baris bawah -----
        const string GlyphSettings = "", GlyphQuick = "", GlyphSaver = "", GlyphPower = "";

        static Border IconLink(string glyph, string tip, Action click)
        {
            Border b = new Border();
            b.Width = 32;
            b.Height = 30;
            b.Margin = new Thickness(2, 0, 0, 0);
            b.CornerRadius = new CornerRadius(8);
            b.Background = Brushes.Transparent;
            b.Cursor = Cursors.Hand;
            b.ToolTip = tip;
            UI.Hover(b, 0x30);
            b.Child = UI.Glyph(glyph, 14);
            b.MouseLeftButtonUp += delegate { click(); };
            return b;
        }

        Border OpenLink(string glyph, string tip, string uri)
        {
            return IconLink(glyph, tip, delegate { HidePanel(); Launcher.Open(uri); });
        }

        Border QuickLink()
        {
            return IconLink(GlyphQuick, "Quick Settings", delegate { SwitchMode("all"); });
        }

        static StackPanel IconRow(params Border[] buttons)
        {
            StackPanel r = new StackPanel();
            r.Orientation = Orientation.Horizontal;
            foreach (Border b in buttons) r.Children.Add(b);
            return r;
        }

        void BuildSoundSimple()
        {
            if (Layout.V)
            {
                soundView.Width = 96;
                TextBlock h = Heading("Volume");
                h.Margin = new Thickness(0);
                h.HorizontalAlignment = HorizontalAlignment.Center;
                soundView.Children.Add(h);
                volPct.HorizontalAlignment = HorizontalAlignment.Center;
                volPct.Margin = new Thickness(0, 2, 0, 12);
                soundView.Children.Add(volPct);
                volume2.Height = 180;
                volume2.HorizontalAlignment = HorizontalAlignment.Center;
                soundView.Children.Add(volume2);
                volIcon2.Margin = new Thickness(0, 12, 0, 0);
                volIcon2.HorizontalAlignment = HorizontalAlignment.Center;
                soundView.Children.Add(volIcon2);
                AddOutputs(new Thickness(0, 14, 0, 0));
                StackPanel links = IconRow(OpenLink(GlyphSettings, "Sound settings", "ms-settings:sound"), QuickLink());
                links.HorizontalAlignment = HorizontalAlignment.Center;
                links.Margin = new Thickness(-2, 12, 0, 0);
                soundView.Children.Add(links);
                return;
            }
            // satu baris judul: Volume · persen · [ikon pengaturan suara] [ikon Quick Settings], lalu slider
            soundView.Width = 264;
            soundView.Margin = new Thickness(16, 12, 12, 14);
            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.Children.Add(Heading("Volume"));
            volPct.HorizontalAlignment = HorizontalAlignment.Right;
            volPct.Margin = new Thickness(0, 0, 6, 0);
            Grid.SetColumn(volPct, 1);
            head.Children.Add(volPct);
            StackPanel links2 = IconRow(OpenLink(GlyphSettings, "Sound settings", "ms-settings:sound"), QuickLink());
            Grid.SetColumn(links2, 2);
            head.Children.Add(links2);
            soundView.Children.Add(head);
            volIcon2.Margin = new Thickness(0);
            volIcon2.HorizontalAlignment = HorizontalAlignment.Center;
            FrameworkElement row = SliderRow(volIcon2, volume2);
            row.Margin = new Thickness(0, 8, 4, 0);
            soundView.Children.Add(row);
            AddOutputs(new Thickness(0, 12, 4, 0));
        }

        // ----- output suara: Speakers / Headphones / ...; klik = jadikan perangkat default -----
        readonly TextBlock outLabel = new TextBlock();
        Panel outHost;                                // StackPanel (baris) atau WrapPanel (ikon, dock samping)

        // judul kecil "Output" + daftar; dipasang di bawah slider volume
        void AddOutputs(Thickness margin)
        {
            Detach(outLabel);
            if (outHost != null) Detach(outHost);
            outLabel.Text = "Output";
            outLabel.Foreground = UI.Ink(0x90);
            outLabel.FontSize = 11.5;
            outLabel.FontFamily = UI.Text;
            outLabel.Margin = Layout.V ? new Thickness(0, 0, 0, 6) : new Thickness(4, 0, 0, 4);
            outLabel.HorizontalAlignment = Layout.V ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            if (Layout.V)
            {
                WrapPanel w = new WrapPanel();
                w.HorizontalAlignment = HorizontalAlignment.Center;
                outHost = w;
            }
            else outHost = new StackPanel();
            StackPanel box = new StackPanel();
            box.Margin = margin;
            box.Children.Add(outLabel);
            box.Children.Add(outHost);
            soundView.Children.Add(box);
        }

        void RenderOutputs()
        {
            if (outHost == null) return;
            outHost.Children.Clear();
            List<AudioOut> outs = AudioOuts.List();
            FrameworkElement box = (FrameworkElement)outHost.Parent;
            box.Visibility = outs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            foreach (AudioOut a in outs) outHost.Children.Add(Layout.V ? OutputIcon(a) : OutputRow(a));
        }

        void PickOutput(AudioOut a)
        {
            if (a.Default) return;
            AudioOuts.SetDefault(a.Id);
            SysInfo.ResetAudio();                     // volume & mute sekarang milik perangkat baru
            LoadData();
        }

        // baris: [ikon] nama / perangkat keras ......... [centang]; ikon sejajar dengan ikon volume di atasnya
        FrameworkElement OutputRow(AudioOut a)
        {
            Border b = new Border();
            b.CornerRadius = new CornerRadius(10);
            b.Padding = new Thickness(4, 6, 10, 6);
            b.Margin = new Thickness(0, 1, 0, 1);
            Brush normal = a.Default ? (Brush)UI.Ink(0x1E) : Brushes.Transparent;
            b.Background = normal;
            b.ToolTip = a.Sub == null ? a.Name : a.Name + " (" + a.Sub + ")";
            if (!a.Default)
            {
                b.Cursor = Cursors.Hand;
                b.MouseEnter += delegate { b.Background = UI.Ink(0x30); };
                b.MouseLeave += delegate { b.Background = normal; };
                b.MouseLeftButtonUp += delegate { PickOutput(a); };
            }
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock ic = UI.Glyph(AudioOuts.Glyph(a), 15);
            if (a.Default) ic.Foreground = UI.AccentInk;
            g.Children.Add(ic);
            StackPanel txt = new StackPanel();
            txt.Margin = new Thickness(10, 0, 0, 0);
            txt.VerticalAlignment = VerticalAlignment.Center;
            TextBlock name = new TextBlock();
            name.Text = a.Name;
            name.Foreground = UI.Fg;
            name.FontSize = 13;
            name.FontFamily = UI.Text;
            name.FontWeight = a.Default ? FontWeights.SemiBold : FontWeights.Normal;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            txt.Children.Add(name);
            if (a.Sub != null)
            {
                TextBlock sub = new TextBlock();
                sub.Text = a.Sub;
                sub.Foreground = UI.Ink(0x90);
                sub.FontSize = 11;
                sub.FontFamily = UI.Text;
                sub.TextTrimming = TextTrimming.CharacterEllipsis;
                txt.Children.Add(sub);
            }
            Grid.SetColumn(txt, 1);
            g.Children.Add(txt);
            if (a.Default)
            {
                TextBlock ck = UI.Glyph("", 12);
                ck.Foreground = UI.AccentInk;
                ck.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(ck, 2);
                g.Children.Add(ck);
            }
            b.Child = g;
            return b;
        }

        // dock kiri/kanan: kolom sempit, tiap perangkat jadi tombol ikon (nama di tooltip)
        FrameworkElement OutputIcon(AudioOut a)
        {
            Border b = new Border();
            b.Width = 36;
            b.Height = 34;
            b.Margin = new Thickness(2);
            b.CornerRadius = new CornerRadius(9);
            Brush normal = a.Default ? (Brush)UI.Ink(0x26) : Brushes.Transparent;
            b.Background = normal;
            b.ToolTip = a.Sub == null ? a.Name : a.Name + " (" + a.Sub + ")";
            TextBlock ic = UI.Glyph(AudioOuts.Glyph(a), 15);
            if (a.Default) ic.Foreground = UI.AccentInk;
            b.Child = ic;
            if (!a.Default)
            {
                b.Cursor = Cursors.Hand;
                b.MouseEnter += delegate { b.Background = UI.Ink(0x30); };
                b.MouseLeave += delegate { b.Background = normal; };
                b.MouseLeftButtonUp += delegate { PickOutput(a); };
            }
            return b;
        }

        Border[] BatteryLinks()
        {
            return new Border[] {
                OpenLink(GlyphSaver, "Energy saver", "ms-settings:batterysaver"),
                OpenLink(GlyphPower, "Power & battery", "ms-settings:powersleep"),
                QuickLink() };
        }

        void BuildBatterySimple()
        {
            if (Layout.V)
            {
                batteryView.Width = 120;
                bigRing.Margin = new Thickness(0, 4, 0, 10);
                bigRing.HorizontalAlignment = HorizontalAlignment.Center;
                batteryView.Children.Add(bigRing);
                batTitle.HorizontalAlignment = HorizontalAlignment.Center;
                batteryView.Children.Add(batTitle);
                batSub.HorizontalAlignment = HorizontalAlignment.Center;
                batSub.TextAlignment = TextAlignment.Center;
                batteryView.Children.Add(batSub);
                StackPanel br = new StackPanel();
                br.Margin = new Thickness(0, 16, 0, 0);
                bright2.Height = 140;
                bright2.HorizontalAlignment = HorizontalAlignment.Center;
                br.Children.Add(bright2);
                TextBlock sun = UI.Glyph("", 16);
                sun.Margin = new Thickness(0, 10, 0, 0);
                br.Children.Add(sun);
                brightRow2 = br;
                batteryView.Children.Add(br);
                StackPanel links = IconRow(BatteryLinks());
                links.HorizontalAlignment = HorizontalAlignment.Center;
                links.Margin = new Thickness(-2, 12, 0, 0);
                batteryView.Children.Add(links);
                return;
            }
            // cincin · persen & sisa waktu · [ikon] [ikon] [ikon], lalu slider kecerahan
            batteryView.Width = 296;
            batteryView.Margin = new Thickness(16, 14, 12, 14);
            Grid top = new Grid();
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bigRing.Margin = new Thickness(4, 0, 14, 0);
            bigRing.HorizontalAlignment = HorizontalAlignment.Left;
            top.Children.Add(bigRing);
            StackPanel txt = new StackPanel();
            txt.VerticalAlignment = VerticalAlignment.Center;
            batTitle.HorizontalAlignment = HorizontalAlignment.Left;
            txt.Children.Add(batTitle);
            batSub.HorizontalAlignment = HorizontalAlignment.Left;
            batSub.TextAlignment = TextAlignment.Left;
            txt.Children.Add(batSub);
            Grid.SetColumn(txt, 1);
            top.Children.Add(txt);
            StackPanel links2 = IconRow(BatteryLinks());
            links2.VerticalAlignment = VerticalAlignment.Top;
            links2.Margin = new Thickness(6, 0, 0, 0);
            Grid.SetColumn(links2, 2);
            top.Children.Add(links2);
            batteryView.Children.Add(top);
            brightRow2 = SliderRow(UI.Glyph("", 16), bright2);
            brightRow2.Margin = new Thickness(0, 12, 4, 0);
            batteryView.Children.Add(brightRow2);
        }

        void BuildSoundView()
        {
            soundView.Children.Clear();
            Detach(volIcon2);
            Detach(volPct);
            volume2 = new FlatSlider(Layout.V);
            volume2.Changed = delegate(double v) { SysInfo.SetVolume(v); volume.Value = v; UpdateVolIcon(); };
            volPct.Foreground = UI.Ink(0xB0);
            volPct.FontSize = 12.5;
            volPct.FontFamily = UI.Text;
            volPct.VerticalAlignment = VerticalAlignment.Center;
            soundView.Margin = new Thickness(16, 16, 16, 10);
            if (Prefs.SimplePanels) { BuildSoundSimple(); return; }
            if (Layout.V)
            {
                soundView.Width = 140;
                TextBlock h = Heading("Volume");
                h.Margin = new Thickness(0);
                h.HorizontalAlignment = HorizontalAlignment.Center;
                soundView.Children.Add(h);
                volPct.HorizontalAlignment = HorizontalAlignment.Center;
                volPct.Margin = new Thickness(0, 2, 0, 12);
                soundView.Children.Add(volPct);
                volume2.Height = 180;
                volume2.HorizontalAlignment = HorizontalAlignment.Center;
                soundView.Children.Add(volume2);
                volIcon2.Margin = new Thickness(0, 12, 0, 0);
                volIcon2.HorizontalAlignment = HorizontalAlignment.Center;
                soundView.Children.Add(volIcon2);
                AddOutputs(new Thickness(0, 14, 0, 0));
                soundView.Children.Add(Footer("", "Sound settings", "ms-settings:sound", true));
                return;
            }
            soundView.Width = 300;
            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.Children.Add(Heading("Volume"));
            volPct.HorizontalAlignment = HorizontalAlignment.Right;
            volPct.Margin = new Thickness(0, 0, 4, 0);
            Grid.SetColumn(volPct, 1);
            head.Children.Add(volPct);
            soundView.Children.Add(head);
            volIcon2.Margin = new Thickness(0);
            volIcon2.HorizontalAlignment = HorizontalAlignment.Center;
            FrameworkElement row = SliderRow(volIcon2, volume2);
            row.Margin = new Thickness(0, 12, 0, 2);
            soundView.Children.Add(row);
            AddOutputs(new Thickness(0, 10, 0, 0));
            soundView.Children.Add(Footer("", "Sound settings", "ms-settings:sound", false));
        }

        void BuildBatteryView()
        {
            batteryView.Children.Clear();
            foreach (FrameworkElement e in new FrameworkElement[] { bigRing, batTitle, batSub }) Detach(e);
            bright2 = new FlatSlider(Layout.V);
            bright2.Changed = onBright;
            bright2.Committed = onBrightDone;
            batteryView.Margin = new Thickness(16, 16, 16, 10);
            batTitle.Foreground = UI.Fg;
            batTitle.FontSize = 20;
            batTitle.FontWeight = FontWeights.SemiBold;
            batTitle.FontFamily = UI.Text;
            batSub.Foreground = UI.Ink(0xB0);
            batSub.FontSize = 12;
            batSub.FontFamily = UI.Text;
            batSub.TextWrapping = TextWrapping.Wrap;
            if (Prefs.SimplePanels) { BuildBatterySimple(); return; }
            if (Layout.V)
            {
                batteryView.Width = 150;
                bigRing.Margin = new Thickness(0, 4, 0, 10);
                bigRing.HorizontalAlignment = HorizontalAlignment.Center;
                batteryView.Children.Add(bigRing);
                batTitle.HorizontalAlignment = HorizontalAlignment.Center;
                batteryView.Children.Add(batTitle);
                batSub.HorizontalAlignment = HorizontalAlignment.Center;
                batSub.TextAlignment = TextAlignment.Center;
                batteryView.Children.Add(batSub);
                StackPanel br = new StackPanel();
                br.Margin = new Thickness(0, 16, 0, 0);
                bright2.Height = 140;
                bright2.HorizontalAlignment = HorizontalAlignment.Center;
                br.Children.Add(bright2);
                TextBlock sun = UI.Glyph("", 16);
                sun.Margin = new Thickness(0, 10, 0, 0);
                br.Children.Add(sun);
                brightRow2 = br;
                batteryView.Children.Add(br);
                StackPanel tl = new StackPanel();
                tl.Margin = new Thickness(-3, 12, -3, 0);
                foreach (FrameworkElement tile in new FrameworkElement[] {
                    Tile("", "Energy saver", null, "ms-settings:batterysaver"),
                    Tile("", "Power & battery", null, "ms-settings:powersleep") })
                {
                    tile.Height = 60;
                    tl.Children.Add(tile);
                }
                batteryView.Children.Add(tl);
                batteryView.Children.Add(Footer(null, null, null, true));
                return;
            }
            batteryView.Width = 300;
            Grid top = new Grid();
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bigRing.Margin = new Thickness(4, 0, 14, 0);
            bigRing.HorizontalAlignment = HorizontalAlignment.Left;
            top.Children.Add(bigRing);
            StackPanel txt = new StackPanel();
            txt.VerticalAlignment = VerticalAlignment.Center;
            batTitle.HorizontalAlignment = HorizontalAlignment.Left;
            txt.Children.Add(batTitle);
            batSub.HorizontalAlignment = HorizontalAlignment.Left;
            batSub.TextAlignment = TextAlignment.Left;
            txt.Children.Add(batSub);
            Grid.SetColumn(txt, 1);
            top.Children.Add(txt);
            batteryView.Children.Add(top);
            brightRow2 = SliderRow(UI.Glyph("", 16), bright2);
            brightRow2.Margin = new Thickness(0, 14, 0, 0);
            batteryView.Children.Add(brightRow2);
            UniformGrid tiles = new UniformGrid();
            tiles.Columns = 2;
            tiles.Margin = new Thickness(-3, 10, -3, 0);
            tiles.Children.Add(Tile("", "Energy saver", null, "ms-settings:batterysaver"));
            tiles.Children.Add(Tile("", "Power & battery", null, "ms-settings:powersleep"));
            batteryView.Children.Add(tiles);
            batteryView.Children.Add(Footer(null, null, null, false));
        }

        void SwitchMode(string m)
        {
            Mode = m;
            if (builtV != Layout.V || builtSimple != Prefs.SimplePanels) BuildSideViews();
            wifiArea.Child = null;
            wifiHost.Child = null;
            if (m == "wifi") wifiHost.Child = wifiPanel;
            else { wifiArea.Child = wifiPanel; wifiArea.Visibility = Visibility.Collapsed; }
            card.Child = m == "wifi" ? (UIElement)wifiView : m == "sound" ? (UIElement)soundView : m == "battery" ? (UIElement)batteryView : allView;
            LoadData();
            if (m == "wifi") wifiPanel.Start();
        }

        void LoadData()
        {
            double v = SysInfo.Volume();
            volume.Value = v < 0 ? 0 : v;
            volume2.Value = volume.Value;
            UpdateVolIcon();
            if (Mode == "sound") RenderOutputs();
            batText.Text = "Battery " + SysInfo.BatteryText();
            UpdateBattery();
            bool wantSsid = Mode == "all";
            bool wantBright = Mode == "all" || Mode == "battery";
            if (wantSsid) { wifiName.Text = "..."; btName.Text = "..."; }
            if (!wantSsid && !wantBright) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string ssid = wantSsid ? SysInfo.Ssid() : null;
                bool? bt = wantSsid ? Bt.IsOn() : null;
                int b = wantBright ? SysInfo.Brightness() : -1;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (wantSsid) wifiName.Text = ssid ?? "Not connected";
                    if (wantSsid) btName.Text = bt == null ? "Unavailable" : bt == true ? "On" : "Off";
                    if (!wantBright) return;
                    Visibility vis = b < 0 ? Visibility.Collapsed : Visibility.Visible;
                    brightRow.Visibility = vis;
                    brightRow2.Visibility = vis;
                    if (b >= 0) { bright.Value = b / 100.0; bright2.Value = b / 100.0; }
                }));
            });
        }

        void UpdateBattery()
        {
            WF.PowerStatus ps = WF.SystemInformation.PowerStatus;
            bool has = (ps.BatteryChargeStatus & WF.BatteryChargeStatus.NoSystemBattery) == 0 && ps.BatteryLifePercent <= 1.0f;
            if (!has)
            {
                bigRing.Visibility = Visibility.Collapsed;
                batTitle.Text = "No battery";
                batSub.Text = "Running on AC power";
                return;
            }
            bigRing.Visibility = Visibility.Visible;
            int pct = (int)Math.Round(ps.BatteryLifePercent * 100);
            bool charging = ps.PowerLineStatus == WF.PowerLineStatus.Online;
            bigRing.Set(pct, charging);
            batTitle.Text = pct + "%";
            if (charging) batSub.Text = pct >= 100 ? "Fully charged" : "Charging";
            else
            {
                int s = ps.BatteryLifeRemaining;
                batSub.Text = s > 0 ? "About " + (s >= 3600 ? s / 3600 + " h " : "") + (s % 3600) / 60 + " min left" : "On battery";
            }
        }

        FrameworkElement SliderRow(FrameworkElement icon, FlatSlider s)
        {
            Grid g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.Children.Add(icon);
            Grid.SetColumn(s, 1);
            g.Children.Add(s);
            return g;
        }

        FrameworkElement Tile(string glyph, string label, TextBlock sub, string uri)
        {
            Border b = new Border();
            b.Height = 72;
            b.Margin = new Thickness(3);
            b.CornerRadius = new CornerRadius(12);
            b.Background = UI.Ink(0x1E);
            b.Cursor = Cursors.Hand;
            b.MouseEnter += delegate { b.Background = UI.Ink(0x38); };
            b.MouseLeave += delegate { b.Background = UI.Ink(0x1E); };
            StackPanel sp = new StackPanel();
            sp.VerticalAlignment = VerticalAlignment.Center;
            sp.Children.Add(UI.Glyph(glyph, 17));
            TextBlock t = new TextBlock();
            t.Text = label;
            t.Foreground = UI.Fg;
            t.FontSize = 11.5;
            t.FontFamily = UI.Text;
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.Margin = new Thickness(0, 6, 0, 0);
            sp.Children.Add(t);
            if (sub != null)
            {
                sub.Foreground = UI.Ink(0xA0);
                sub.FontSize = 10;
                sub.FontFamily = UI.Text;
                sub.HorizontalAlignment = HorizontalAlignment.Center;
                sub.TextTrimming = TextTrimming.CharacterEllipsis;
                sub.MaxWidth = 96;
                sp.Children.Add(sub);
            }
            b.Child = sp;
            b.MouseLeftButtonUp += delegate
            {
                if (uri == "slidedock:wifi") { ToggleSide(wifiPanel); return; }   // Quick Settings tetap terbuka
                if (uri == "slidedock:bluetooth") { ToggleSide(btPanel); return; }
                HidePanel();
                Launcher.Open(uri);
            };
            return b;
        }

        void UpdateVolIcon()
        {
            bool m = SysInfo.Muted();
            string g = m ? "" : "";
            volIcon.Text = g;
            volIcon2.Text = g;
            volume.Opacity = m ? 0.5 : 1;
            volume2.Opacity = volume.Opacity;
            double v = SysInfo.Volume();
            volPct.Text = m ? "Muted" : v < 0 ? "" : Math.Round(v * 100) + "%";
        }

        // mode: "wifi", "sound", "battery" atau "all"; centerX = tengah ikon dock yang diklik
        public void ShowAt(string mode, Point center, double dockTop)
        {
            if (IsOpen) return;
            SysInfo.ResetAudio();
            SideAnchor = center.Y;
            SwitchMode(mode);
            SlideIn(delegate(Size s) { return new Point(AlongX(s.Width, center.X), dockTop - s.Height + 6); });
        }

        // sudah terbuka, ikon lain diklik: ganti isi & pindah ke atas ikon itu tanpa menutup
        public void Switch(string mode, Point center)
        {
            if (!IsOpen) return;
            SwitchMode(mode);
            UpdateLayout();
            Reanchor(center);
        }
    }

    // ----- notifikasi Windows (dibaca lewat UserNotificationListener) -----
    class NotifItem { public uint Id; public string App; public string Title; public string Body; public DateTime Time; }

    static class Notifs
    {
        static global::Windows.UI.Notifications.Management.UserNotificationListener L
        {
            get { return global::Windows.UI.Notifications.Management.UserNotificationListener.Current; }
        }

        // tunggu operasi WinRT selesai (dipanggil dari thread latar). Tanpa AsTask, supaya bisa di-build
        // dengan metadata bawaan Windows (System32\WinMetadata) tanpa perlu Windows SDK.
        public static T Wait<T>(global::Windows.Foundation.IAsyncOperation<T> op)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (op.Status == global::Windows.Foundation.AsyncStatus.Started)
            {
                if (sw.ElapsedMilliseconds > 10000) { op.Cancel(); throw new TimeoutException(); }
                Thread.Sleep(10);
            }
            if (op.Status != global::Windows.Foundation.AsyncStatus.Completed) throw new InvalidOperationException("WinRT call " + op.Status);
            return op.GetResults();
        }

        // null = tidak ada akses
        public static List<NotifItem> Get()
        {
            List<NotifItem> res = new List<NotifItem>();
            try
            {
                var st = Wait(L.RequestAccessAsync());
                if (st != global::Windows.UI.Notifications.Management.UserNotificationListenerAccessStatus.Allowed) return null;
                var list = Wait(L.GetNotificationsAsync(global::Windows.UI.Notifications.NotificationKinds.Toast));
                foreach (var n in list)
                {
                    NotifItem it = new NotifItem();
                    it.Id = n.Id;
                    it.Time = n.CreationTime.LocalDateTime;
                    try { it.App = n.AppInfo.DisplayInfo.DisplayName; } catch { it.App = "App"; }
                    try
                    {
                        var b = n.Notification.Visual.GetBinding(global::Windows.UI.Notifications.KnownNotificationBindings.ToastGeneric);
                        if (b != null)
                        {
                            var els = b.GetTextElements();
                            if (els.Count > 0) it.Title = els[0].Text;
                            if (els.Count > 1) it.Body = string.Join("\n", els.Skip(1).Select(x => x.Text).ToArray());
                        }
                    }
                    catch { }
                    res.Add(it);
                }
            }
            catch { return null; }
            return res.OrderByDescending(x => x.Time).ToList();
        }

        public static void Remove(uint id) { try { L.RemoveNotification(id); } catch { } }
        public static void ClearAll() { try { L.ClearNotifications(); } catch { } }
    }

    // ----- kalender -----
    // ================= kalender: hari libur (menurut region Windows) & Google Calendar (link iCal) =================
    class CalEvent
    {
        public string Uid, Title;
        public DateTime Start, End;            // waktu lokal. Acara seharian: End = hari SETELAH hari terakhir
        public bool AllDay, Cancelled;
        public int Kind;                       // 0 = acara pribadi, 1 = libur nasional, 2 = perayaan
        public string Rrule;
        public List<DateTime> ExDates = new List<DateTime>();
        public DateTime? RecurrenceId;
    }

    class DayItem { public string Title; public int Kind; public DateTime Start, End; public bool AllDay; }

    // pembaca file iCal (.ics): cukup untuk kalender Google/Outlook/iCloud, termasuk acara berulang yang umum
    static class Ics
    {
        public static List<CalEvent> Parse(string text, bool holidays)
        {
            List<CalEvent> all = new List<CalEvent>();
            if (string.IsNullOrEmpty(text)) return all;
            text = text.Replace("\r\n", "\n").Replace("\n ", "").Replace("\n\t", "");
            CalEvent e = null;
            string desc = null;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line == "BEGIN:VEVENT") { e = new CalEvent(); desc = null; continue; }
                if (line == "END:VEVENT")
                {
                    if (e != null && e.Start != DateTime.MinValue)
                    {
                        if (e.End <= e.Start) e.End = e.AllDay ? e.Start.AddDays(1) : e.Start;
                        // hari libur Google: "perayaan" punya deskripsi dua baris ("...untuk menyembunyikan..."),
                        // libur nasional satu baris. Sama di semua bahasa.
                        e.Kind = !holidays ? 0 : (desc != null && desc.Contains("\n") ? 2 : 1);
                        all.Add(e);
                    }
                    e = null;
                    continue;
                }
                if (e == null) continue;
                int colon = ValueStart(line);
                if (colon < 0) continue;
                string head = line.Substring(0, colon), value = line.Substring(colon + 1);
                int semi = head.IndexOf(';');
                string name = (semi < 0 ? head : head.Substring(0, semi)).ToUpperInvariant();
                string pars = semi < 0 ? "" : head.Substring(semi + 1);
                bool allDay;
                DateTime d;
                switch (name)
                {
                    case "SUMMARY": e.Title = Unescape(value); break;
                    case "DESCRIPTION": desc = Unescape(value); break;
                    case "UID": e.Uid = value; break;
                    case "STATUS": e.Cancelled = value.Trim().ToUpperInvariant() == "CANCELLED"; break;
                    case "RRULE": e.Rrule = value; break;
                    case "DTSTART": if (ParseDate(pars, value, out d, out allDay)) { e.Start = d; e.AllDay = allDay; } break;
                    case "DTEND": if (ParseDate(pars, value, out d, out allDay)) e.End = d; break;
                    case "DURATION": { TimeSpan ts; if (ParseDuration(value, out ts)) e.End = e.Start + ts; } break;
                    case "RECURRENCE-ID": if (ParseDate(pars, value, out d, out allDay)) e.RecurrenceId = d; break;
                    case "EXDATE":
                        foreach (string part in value.Split(','))
                            if (ParseDate(pars, part, out d, out allDay)) e.ExDates.Add(d);
                        break;
                }
            }
            // acara berulang yang satu kejadiannya diubah/dibatalkan: kejadian asli dikecualikan dari pola
            Dictionary<string, CalEvent> masters = new Dictionary<string, CalEvent>();
            foreach (CalEvent x in all) if (x.Rrule != null && x.Uid != null && !x.RecurrenceId.HasValue) masters[x.Uid] = x;
            List<CalEvent> res = new List<CalEvent>();
            foreach (CalEvent x in all)
            {
                CalEvent m;
                if (x.RecurrenceId.HasValue && x.Uid != null && masters.TryGetValue(x.Uid, out m)) m.ExDates.Add(x.RecurrenceId.Value);
                if (!x.Cancelled) res.Add(x);
            }
            return res;
        }

        static int ValueStart(string line)
        {
            bool q = false;
            for (int i = 0; i < line.Length; i++)
            {
                if (line[i] == '"') q = !q;
                else if (line[i] == ':' && !q) return i;
            }
            return -1;
        }

        static string Unescape(string v)
        {
            return v.Replace("\\n", "\n").Replace("\\N", "\n").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\").Trim();
        }

        static bool ParseDuration(string v, out TimeSpan ts)
        {
            ts = TimeSpan.Zero;
            Match m = Regex.Match(v.Trim(), @"^([+-])?P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$");
            if (!m.Success) return false;
            Func<int, int> g = delegate(int i) { return m.Groups[i].Success ? int.Parse(m.Groups[i].Value) : 0; };
            ts = new TimeSpan(g(2) * 7 + g(3), g(4), g(5), g(6));
            if (m.Groups[1].Value == "-") ts = ts.Negate();
            return true;
        }

        // nama zona waktu IANA (dipakai Google) -> zona Windows
        static readonly Dictionary<string, string> Iana = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Asia/Jakarta", "SE Asia Standard Time" }, { "Asia/Pontianak", "SE Asia Standard Time" },
            { "Asia/Makassar", "Singapore Standard Time" }, { "Asia/Jayapura", "Tokyo Standard Time" },
            { "Asia/Bangkok", "SE Asia Standard Time" }, { "Asia/Ho_Chi_Minh", "SE Asia Standard Time" }, { "Asia/Saigon", "SE Asia Standard Time" },
            { "Asia/Singapore", "Singapore Standard Time" }, { "Asia/Kuala_Lumpur", "Singapore Standard Time" }, { "Asia/Manila", "Singapore Standard Time" },
            { "Asia/Shanghai", "China Standard Time" }, { "Asia/Hong_Kong", "China Standard Time" }, { "Asia/Taipei", "Taipei Standard Time" },
            { "Asia/Tokyo", "Tokyo Standard Time" }, { "Asia/Seoul", "Korea Standard Time" }, { "Asia/Kolkata", "India Standard Time" }, { "Asia/Calcutta", "India Standard Time" },
            { "Asia/Dubai", "Arabian Standard Time" }, { "Asia/Riyadh", "Arab Standard Time" }, { "Asia/Karachi", "Pakistan Standard Time" }, { "Asia/Dhaka", "Bangladesh Standard Time" },
            { "Europe/London", "GMT Standard Time" }, { "Europe/Dublin", "GMT Standard Time" }, { "Europe/Lisbon", "GMT Standard Time" },
            { "Europe/Paris", "Romance Standard Time" }, { "Europe/Brussels", "Romance Standard Time" }, { "Europe/Madrid", "Romance Standard Time" },
            { "Europe/Berlin", "W. Europe Standard Time" }, { "Europe/Amsterdam", "W. Europe Standard Time" }, { "Europe/Rome", "W. Europe Standard Time" },
            { "Europe/Vienna", "W. Europe Standard Time" }, { "Europe/Zurich", "W. Europe Standard Time" }, { "Europe/Stockholm", "W. Europe Standard Time" },
            { "Europe/Warsaw", "Central European Standard Time" }, { "Europe/Prague", "Central Europe Standard Time" }, { "Europe/Athens", "GTB Standard Time" },
            { "Europe/Istanbul", "Turkey Standard Time" }, { "Europe/Moscow", "Russian Standard Time" }, { "Europe/Kiev", "FLE Standard Time" }, { "Europe/Kyiv", "FLE Standard Time" },
            { "America/New_York", "Eastern Standard Time" }, { "America/Toronto", "Eastern Standard Time" }, { "America/Chicago", "Central Standard Time" },
            { "America/Denver", "Mountain Standard Time" }, { "America/Phoenix", "US Mountain Standard Time" }, { "America/Los_Angeles", "Pacific Standard Time" },
            { "America/Vancouver", "Pacific Standard Time" }, { "America/Mexico_City", "Central Standard Time (Mexico)" }, { "America/Sao_Paulo", "E. South America Standard Time" },
            { "America/Argentina/Buenos_Aires", "Argentina Standard Time" }, { "America/Bogota", "SA Pacific Standard Time" }, { "America/Lima", "SA Pacific Standard Time" },
            { "Australia/Sydney", "AUS Eastern Standard Time" }, { "Australia/Melbourne", "AUS Eastern Standard Time" }, { "Australia/Brisbane", "E. Australia Standard Time" },
            { "Australia/Perth", "W. Australia Standard Time" }, { "Pacific/Auckland", "New Zealand Standard Time" },
            { "Africa/Cairo", "Egypt Standard Time" }, { "Africa/Johannesburg", "South Africa Standard Time" }, { "Africa/Lagos", "W. Central Africa Standard Time" },
            { "Africa/Nairobi", "E. Africa Standard Time" }, { "UTC", "UTC" }, { "Etc/UTC", "UTC" }, { "GMT", "UTC" }
        };

        static TimeZoneInfo Zone(string tzid)
        {
            if (string.IsNullOrEmpty(tzid)) return null;
            tzid = tzid.Trim('"');
            string win;
            try { return TimeZoneInfo.FindSystemTimeZoneById(Iana.TryGetValue(tzid, out win) ? win : tzid); }
            catch { return null; }
        }

        static bool ParseDate(string pars, string value, out DateTime d, out bool allDay)
        {
            d = DateTime.MinValue;
            allDay = false;
            value = value.Trim();
            if (value.Length == 8 || pars.IndexOf("VALUE=DATE", StringComparison.OrdinalIgnoreCase) >= 0 && value.Length == 8)
            {
                allDay = true;
                return DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d);
            }
            bool utc = value.EndsWith("Z");
            if (!DateTime.TryParseExact(value.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return false;
            if (utc) { d = DateTime.SpecifyKind(d, DateTimeKind.Utc).ToLocalTime(); d = DateTime.SpecifyKind(d, DateTimeKind.Unspecified); return true; }
            Match tz = Regex.Match(pars, @"TZID=(""[^""]*""|[^;:]*)", RegexOptions.IgnoreCase);
            TimeZoneInfo z = tz.Success ? Zone(tz.Groups[1].Value) : null;
            if (z != null)
            {
                try { d = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(d, DateTimeKind.Unspecified), z, TimeZoneInfo.Local), DateTimeKind.Unspecified); }
                catch { }
            }
            return true;                                         // tanpa zona: waktu "mengambang" = waktu lokal
        }

        static readonly string[] DayCodes = { "SU", "MO", "TU", "WE", "TH", "FR", "SA" };

        // kejadian acara yang bersinggungan dengan [from, to)
        public static IEnumerable<KeyValuePair<DateTime, DateTime>> Occurrences(CalEvent e, DateTime from, DateTime to)
        {
            TimeSpan dur = e.End - e.Start;
            if (e.Rrule == null)
            {
                if (e.Start < to && (e.End > from || e.Start >= from)) yield return new KeyValuePair<DateTime, DateTime>(e.Start, e.End);
                yield break;
            }
            Dictionary<string, string> r = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in e.Rrule.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0) r[part.Substring(0, eq).Trim()] = part.Substring(eq + 1).Trim();
            }
            string freq = r.ContainsKey("FREQ") ? r["FREQ"].ToUpperInvariant() : "";
            int interval = 1, count = 0;
            if (r.ContainsKey("INTERVAL")) int.TryParse(r["INTERVAL"], out interval);
            if (interval < 1) interval = 1;
            if (r.ContainsKey("COUNT")) int.TryParse(r["COUNT"], out count);
            DateTime until = DateTime.MaxValue;
            if (r.ContainsKey("UNTIL"))
            {
                DateTime u; bool ad;
                if (ParseDate("", r["UNTIL"], out u, out ad)) until = ad ? u.AddDays(1).AddTicks(-1) : u;
            }
            List<KeyValuePair<int, int>> byDay = new List<KeyValuePair<int, int>>();    // (urutan, hari) mis. -1FR
            if (r.ContainsKey("BYDAY"))
                foreach (string bd in r["BYDAY"].Split(','))
                {
                    string s = bd.Trim().ToUpperInvariant();
                    if (s.Length < 2) continue;
                    int dow = Array.IndexOf(DayCodes, s.Substring(s.Length - 2));
                    int ord = 0;
                    if (s.Length > 2) int.TryParse(s.Substring(0, s.Length - 2), out ord);
                    if (dow >= 0) byDay.Add(new KeyValuePair<int, int>(ord, dow));
                }
            List<int> byMonthDay = new List<int>(), byMonth = new List<int>();
            if (r.ContainsKey("BYMONTHDAY")) foreach (string s in r["BYMONTHDAY"].Split(',')) { int v; if (int.TryParse(s, out v)) byMonthDay.Add(v); }
            if (r.ContainsKey("BYMONTH")) foreach (string s in r["BYMONTH"].Split(',')) { int v; if (int.TryParse(s, out v)) byMonth.Add(v); }

            int n = 0;
            TimeSpan tod = e.Start.TimeOfDay;
            for (int p = 0; p < 5000; p++)
            {
                List<DateTime> cands = new List<DateTime>();
                if (freq == "DAILY") cands.Add(e.Start.AddDays((double)p * interval));
                else if (freq == "WEEKLY")
                {
                    DateTime week = e.Start.Date.AddDays(-(((int)e.Start.DayOfWeek + 6) % 7)).AddDays(7.0 * p * interval);
                    if (byDay.Count == 0) cands.Add(week.AddDays(((int)e.Start.DayOfWeek + 6) % 7) + tod);
                    else foreach (KeyValuePair<int, int> bd in byDay) cands.Add(week.AddDays((bd.Value + 6) % 7) + tod);
                }
                else if (freq == "MONTHLY")
                {
                    DateTime m = new DateTime(e.Start.Year, e.Start.Month, 1).AddMonths(p * interval);
                    if (byMonth.Count == 0 || byMonth.Contains(m.Month)) cands.AddRange(InMonth(m, e.Start, byDay, byMonthDay));
                }
                else if (freq == "YEARLY")
                {
                    int y = e.Start.Year + p * interval;
                    if (y > 9998) break;
                    List<int> months = byMonth.Count > 0 ? byMonth : new List<int> { e.Start.Month };
                    foreach (int mo in months) cands.AddRange(InMonth(new DateTime(y, mo, 1), e.Start, byDay, byMonthDay));
                }
                else yield break;
                cands.Sort();
                foreach (DateTime c in cands)
                {
                    if (c < e.Start) continue;
                    if (c > until) yield break;
                    n++;
                    if (count > 0 && n > count) yield break;
                    if (c >= to) yield break;
                    bool ex = e.ExDates.Any(x => e.AllDay ? x.Date == c.Date : Math.Abs((x - c).TotalMinutes) < 1);
                    if (!ex && c + dur > from) yield return new KeyValuePair<DateTime, DateTime>(c, c + dur);
                }
            }
        }

        // tanggal-tanggal kejadian dalam satu bulan menurut BYDAY / BYMONTHDAY (atau tanggal yang sama dengan awal acara)
        static List<DateTime> InMonth(DateTime month, DateTime start, List<KeyValuePair<int, int>> byDay, List<int> byMonthDay)
        {
            List<DateTime> l = new List<DateTime>();
            int dim = DateTime.DaysInMonth(month.Year, month.Month);
            TimeSpan tod = start.TimeOfDay;
            if (byMonthDay.Count > 0)
            {
                foreach (int md in byMonthDay)
                {
                    int day = md > 0 ? md : dim + md + 1;
                    if (day >= 1 && day <= dim) l.Add(new DateTime(month.Year, month.Month, day) + tod);
                }
            }
            else if (byDay.Count > 0)
            {
                foreach (KeyValuePair<int, int> bd in byDay)
                {
                    List<int> days = new List<int>();
                    for (int day = 1; day <= dim; day++) if ((int)new DateTime(month.Year, month.Month, day).DayOfWeek == bd.Value) days.Add(day);
                    if (bd.Key == 0) foreach (int day in days) l.Add(new DateTime(month.Year, month.Month, day) + tod);
                    else
                    {
                        int idx = bd.Key > 0 ? bd.Key - 1 : days.Count + bd.Key;
                        if (idx >= 0 && idx < days.Count) l.Add(new DateTime(month.Year, month.Month, days[idx]) + tod);
                    }
                }
            }
            else if (start.Day <= dim) l.Add(new DateTime(month.Year, month.Month, start.Day) + tod);
            return l;
        }
    }

    static class CalData
    {
        public static Action Changed;                    // dipanggil di thread UI saat data berubah
        static List<CalEvent> holidays = new List<CalEvent>(), personal = new List<CalEvent>();
        static readonly string Dir = System.IO.Path.Combine(Store.Dir, "calendar");
        static bool busy;
        public static string PersonalError;
        public static DateTime PersonalSynced = DateTime.MinValue;

        public static bool HolidaysOn { get { return Prefs.Get("holidays", 1) != 0; } set { Prefs.Set("holidays", value ? 1 : 0); } }
        public static bool HolidayLocal { get { return Prefs.Get("holidaylocal", 1) != 0; } set { Prefs.Set("holidaylocal", value ? 1 : 0); } }
        public static bool RedSundays { get { return Prefs.Get("redsunday", 1) != 0; } set { Prefs.Set("redsunday", value ? 1 : 0); } }

        // kalender hari libur Google per negara: (nama kalender, bahasa lokal). Diverifikasi satu per satu.
        // Negara lain memakai kode negaranya langsung (format baru Google) dengan nama dalam bahasa Inggris.
        static readonly Dictionary<string, string[]> Feeds = new Dictionary<string, string[]>
        {
            { "ID", new[] { "indonesian", "id" } }, { "MY", new[] { "malaysia", "ms" } }, { "SG", new[] { "singapore", null } },
            { "PH", new[] { "philippines", "fil" } }, { "TH", new[] { "th", "th" } }, { "VN", new[] { "vietnamese", "vi" } },
            { "JP", new[] { "japanese", "ja" } }, { "KR", new[] { "south_korea", "ko" } }, { "CN", new[] { "china", "zh-CN" } },
            { "TW", new[] { "taiwan", "zh-TW" } }, { "HK", new[] { "hong_kong", "zh-TW" } }, { "IN", new[] { "indian", "hi" } },
            { "BD", new[] { "bd", "bn" } }, { "PK", new[] { "pk", "ur" } }, { "LK", new[] { "lk", "si" } }, { "NP", new[] { "np", "ne" } },
            { "MM", new[] { "mm", "my" } }, { "KH", new[] { "kh", "km" } }, { "LA", new[] { "la", "lo" } }, { "BN", new[] { "bn", null } },
            { "AU", new[] { "australian", null } }, { "NZ", new[] { "new_zealand", null } }, { "US", new[] { "usa", null } },
            { "CA", new[] { "canadian", null } }, { "GB", new[] { "uk", null } }, { "IE", new[] { "irish", null } },
            { "DE", new[] { "german", "de" } }, { "AT", new[] { "austrian", "de" } }, { "CH", new[] { "ch", "de" } },
            { "FR", new[] { "french", "fr" } }, { "BE", new[] { "be", "nl" } }, { "NL", new[] { "dutch", "nl" } },
            { "IT", new[] { "italian", "it" } }, { "ES", new[] { "spain", "es" } }, { "PT", new[] { "portuguese", "pt-PT" } },
            { "BR", new[] { "brazilian", "pt-BR" } }, { "MX", new[] { "mexican", "es" } }, { "AR", new[] { "ar", "es" } },
            { "CL", new[] { "cl", "es" } }, { "CO", new[] { "co", "es" } }, { "PE", new[] { "pe", "es" } },
            { "PL", new[] { "polish", "pl" } }, { "CZ", new[] { "czech", "cs" } }, { "SK", new[] { "slovak", "sk" } },
            { "HU", new[] { "hungarian", "hu" } }, { "RO", new[] { "romanian", "ro" } }, { "BG", new[] { "bulgarian", "bg" } },
            { "HR", new[] { "croatian", "hr" } }, { "SI", new[] { "slovenian", "sl" } }, { "GR", new[] { "greek", "el" } },
            { "TR", new[] { "turkish", "tr" } }, { "RU", new[] { "russian", "ru" } }, { "UA", new[] { "ukrainian", "uk" } },
            { "SE", new[] { "swedish", "sv" } }, { "NO", new[] { "norwegian", "no" } }, { "DK", new[] { "danish", "da" } },
            { "FI", new[] { "finnish", "fi" } }, { "LV", new[] { "latvian", "lv" } }, { "LT", new[] { "lithuanian", "lt" } },
            { "SA", new[] { "saudiarabian", "ar" } }, { "AE", new[] { "ae", "ar" } }, { "EG", new[] { "eg", "ar" } },
            { "QA", new[] { "qa", "ar" } }, { "KW", new[] { "kw", "ar" } }, { "MA", new[] { "ma", "ar" } },
            { "IL", new[] { "jewish", "iw" } }, { "ZA", new[] { "sa", null } }, { "NG", new[] { "ng", null } }, { "KE", new[] { "ke", null } }
        };

        [DllImport("kernel32.dll")] static extern int GetUserGeoID(int geoClass);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetGeoInfo(int location, int geoType, StringBuilder data, int len, int langId);

        // negara dari Settings > Time & language > Language & region > "Country or region"
        // (bukan format tanggal: laptop bisa berformat US tapi negaranya Indonesia)
        public static string Country
        {
            get
            {
                try
                {
                    int geo = GetUserGeoID(16);                 // GEOCLASS_NATION
                    StringBuilder sb = new StringBuilder(8);
                    if (geo != -1 && GetGeoInfo(geo, 4, sb, sb.Capacity, 0) > 0 && sb.Length == 2) return sb.ToString().ToUpperInvariant();   // GEO_ISO2
                }
                catch { }
                try { return RegionInfo.CurrentRegion.TwoLetterISORegionName.ToUpperInvariant(); } catch { return "US"; }
            }
        }

        public static string CountryName
        {
            get { try { return new RegionInfo(Country).EnglishName; } catch { return Country; } }
        }

        // bahasa lokal negara ini (null = hanya bahasa Inggris)
        public static string LocalLanguage
        {
            get { string[] f; return Feeds.TryGetValue(Country, out f) ? f[1] : null; }
        }

        static string HolidayUrl(out string file)
        {
            string cc = Country;
            string[] f;
            string slug = Feeds.TryGetValue(cc, out f) ? f[0] : cc.ToLowerInvariant();
            string lang = HolidayLocal && f != null && f[1] != null ? f[1] : "en";
            file = System.IO.Path.Combine(Dir, "holidays-" + cc + "-" + lang + ".ics");
            return "https://calendar.google.com/calendar/ical/" + lang + "." + slug + "%23holiday%40group.v.calendar.google.com/public/basic.ics";
        }

        // ----- link iCal pribadi (Google Calendar "Secret address in iCal format"): disimpan terenkripsi (DPAPI) -----
        static string UrlFile { get { return System.IO.Path.Combine(Dir, "personal-url.dat"); } }
        static string PersonalFile { get { return System.IO.Path.Combine(Dir, "personal.ics"); } }

        public static string PersonalUrl
        {
            get
            {
                try
                {
                    if (!File.Exists(UrlFile)) return null;
                    byte[] b = System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(UrlFile), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
                    return Encoding.UTF8.GetString(b);
                }
                catch { return null; }
            }
        }

        static void SaveUrl(string url)
        {
            Directory.CreateDirectory(Dir);
            if (url == null) { if (File.Exists(UrlFile)) File.Delete(UrlFile); return; }
            File.WriteAllBytes(UrlFile, System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes(url), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
        }

        static string Download(string url)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (WebClient wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "SlideDock/" + AppInfo.Version;
                wc.Encoding = Encoding.UTF8;
                string s = wc.DownloadString(url);
                if (s.IndexOf("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase) < 0) throw new Exception("That link isn't an iCal calendar.");
                return s;
            }
        }

        static bool Stale(string file, TimeSpan age) { return !File.Exists(file) || DateTime.Now - File.GetLastWriteTime(file) > age; }

        // muat dari cache, unduh yang sudah lama (libur: 7 hari, pribadi: 10 menit), lalu kabari UI
        public static void Refresh(Dispatcher ui, bool force)
        {
            if (busy) return;
            busy = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<CalEvent> h = new List<CalEvent>(), mine = new List<CalEvent>();
                string err = null;
                bool synced = false;
                try
                {
                    Directory.CreateDirectory(Dir);
                    if (HolidaysOn)
                    {
                        string file;
                        string url = HolidayUrl(out file);
                        if (force || Stale(file, TimeSpan.FromDays(7)))
                            try { File.WriteAllText(file, Download(url), Encoding.UTF8); } catch { }   // offline: pakai cache
                        if (File.Exists(file)) h = Ics.Parse(File.ReadAllText(file, Encoding.UTF8), true);
                    }
                    string purl = PersonalUrl;
                    if (purl != null)
                    {
                        if (force || Stale(PersonalFile, TimeSpan.FromMinutes(10)))
                        {
                            try { File.WriteAllText(PersonalFile, Download(purl), Encoding.UTF8); synced = true; }
                            catch (Exception ex) { err = ex.Message; }
                        }
                        if (File.Exists(PersonalFile)) mine = Ics.Parse(File.ReadAllText(PersonalFile, Encoding.UTF8), false);
                    }
                }
                catch (Exception ex) { err = ex.Message; }
                ui.BeginInvoke(new Action(delegate
                {
                    busy = false;
                    holidays = h;
                    personal = mine;
                    PersonalError = err;
                    if (synced) PersonalSynced = DateTime.Now;
                    else if (PersonalSynced == DateTime.MinValue && File.Exists(PersonalFile)) PersonalSynced = File.GetLastWriteTime(PersonalFile);
                    if (Changed != null) Changed();
                }));
            });
        }

        // simpan link kalender pribadi setelah dicek bisa dibaca; done(pesan error atau null) di thread UI
        public static void Connect(string url, Dispatcher ui, Action<string> done)
        {
            url = (url ?? "").Trim();
            if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url.Substring(9);
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                done("Paste the iCal link (it starts with https://).");
                return;
            }
            string u = url;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = null;
                try
                {
                    string ics = Download(u);
                    Directory.CreateDirectory(Dir);
                    File.WriteAllText(PersonalFile, ics, Encoding.UTF8);
                    SaveUrl(u);
                }
                catch (Exception ex) { err = ex.Message; }
                ui.BeginInvoke(new Action(delegate
                {
                    if (err == null) { PersonalSynced = DateTime.Now; PersonalError = null; Refresh(ui, false); }
                    done(err);
                }));
            });
        }

        public static void Disconnect(Dispatcher ui)
        {
            try { SaveUrl(null); if (File.Exists(PersonalFile)) File.Delete(PersonalFile); } catch { }
            PersonalSynced = DateTime.MinValue;
            PersonalError = null;
            Refresh(ui, false);
        }

        // semua hari libur & acara per tanggal dalam rentang [from, to)
        public static Dictionary<DateTime, List<DayItem>> Range(DateTime from, DateTime to)
        {
            Dictionary<DateTime, List<DayItem>> map = new Dictionary<DateTime, List<DayItem>>();
            foreach (List<CalEvent> src in new List<CalEvent>[] { HolidaysOn ? holidays : new List<CalEvent>(), personal })
                foreach (CalEvent e in src)
                {
                    IEnumerable<KeyValuePair<DateTime, DateTime>> occ;
                    try { occ = Ics.Occurrences(e, from, to).ToList(); } catch { continue; }
                    foreach (KeyValuePair<DateTime, DateTime> o in occ)
                    {
                        // acara beberapa hari: masuk ke setiap harinya
                        DateTime last = e.AllDay ? o.Value.Date.AddDays(-1) : (o.Value > o.Key ? o.Value.AddTicks(-1).Date : o.Key.Date);
                        if (last < o.Key.Date) last = o.Key.Date;
                        for (DateTime d = o.Key.Date; d <= last && d < to; d = d.AddDays(1))
                        {
                            if (d < from.Date) continue;
                            List<DayItem> l;
                            if (!map.TryGetValue(d, out l)) { l = new List<DayItem>(); map[d] = l; }
                            if (e.Kind > 0 && l.Any(x => x.Kind == e.Kind && x.Title == e.Title)) continue;   // duplikat
                            l.Add(new DayItem { Title = e.Title ?? "(no title)", Kind = e.Kind, Start = o.Key, End = o.Value, AllDay = e.AllDay });
                        }
                    }
                }
            foreach (List<DayItem> l in map.Values)
                l.Sort(delegate(DayItem a, DayItem b)
                {
                    int ka = a.Kind == 0 ? 2 : a.Kind - 1, kb = b.Kind == 0 ? 2 : b.Kind - 1;     // libur, perayaan, lalu acara
                    if (ka != kb) return ka.CompareTo(kb);
                    if (a.AllDay != b.AllDay) return a.AllDay ? -1 : 1;
                    return a.Start.CompareTo(b.Start);
                });
            return map;
        }
    }

    class CalendarPop : Popover
    {
        public Action OnNotifications;
        readonly StackPanel notifList = new StackPanel();
        readonly TextBlock clearAll = new TextBlock();

        void LoadNotifs()
        {
            notifList.Children.Clear();
            notifList.Children.Add(Tiles.Note("Loading..."));
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<NotifItem> items = Notifs.Get();
                Dispatcher.BeginInvoke(new Action(delegate { RenderNotifs(items); }));
            });
        }

        void RenderNotifs(List<NotifItem> items)
        {
            notifList.Children.Clear();
            clearAll.Visibility = items != null && items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (items == null) { notifList.Children.Add(Tiles.Note("Notifications are not available.")); return; }
            if (items.Count == 0) { notifList.Children.Add(Tiles.Note("No new notifications")); return; }
            foreach (NotifItem n in items.Take(20))
            {
                NotifItem it = n;
                Border c = new Border();
                c.CornerRadius = new CornerRadius(12);
                c.Background = UI.Ink(0x1E);
                c.Padding = new Thickness(12, 9, 8, 10);
                c.Margin = new Thickness(0, 0, 0, 6);
                Grid g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                StackPanel tx = new StackPanel();
                TextBlock app = new TextBlock();
                app.Text = it.App + "  \u00B7  " + When(it.Time);
                app.Foreground = UI.Ink(0xA0);
                app.FontSize = 11;
                app.FontFamily = UI.Text;
                tx.Children.Add(app);
                if (!string.IsNullOrEmpty(it.Title))
                {
                    TextBlock ti = new TextBlock();
                    ti.Text = it.Title;
                    ti.Foreground = UI.Fg;
                    ti.FontSize = 13;
                    ti.FontWeight = FontWeights.SemiBold;
                    ti.FontFamily = UI.Text;
                    ti.TextTrimming = TextTrimming.CharacterEllipsis;
                    ti.Margin = new Thickness(0, 3, 0, 0);
                    tx.Children.Add(ti);
                }
                if (!string.IsNullOrEmpty(it.Body))
                {
                    TextBlock bo = new TextBlock();
                    bo.Text = it.Body;
                    bo.Foreground = UI.Ink(0xD0);
                    bo.FontSize = 12;
                    bo.FontFamily = UI.Text;
                    bo.TextWrapping = TextWrapping.Wrap;
                    bo.TextTrimming = TextTrimming.CharacterEllipsis;
                    bo.MaxHeight = 34;
                    bo.Margin = new Thickness(0, 2, 0, 0);
                    tx.Children.Add(bo);
                }
                g.Children.Add(tx);
                Border x = new Border();
                x.Width = 24;
                x.Height = 24;
                x.CornerRadius = new CornerRadius(6);
                x.Background = Brushes.Transparent;
                x.Cursor = Cursors.Hand;
                x.ToolTip = "Dismiss";
                x.VerticalAlignment = VerticalAlignment.Top;
                UI.Hover(x, 0x30);
                x.Child = UI.Glyph("\uE711", 10);
                x.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; DismissCard(c, it.Id); };
                Grid.SetColumn(x, 1);
                g.Children.Add(x);
                c.Child = g;
                notifList.Children.Add(c);
            }
        }

        // hapus satu notifikasi: hanya kartunya yang memudar & hilang, daftar lain tidak dimuat ulang
        void DismissCard(Border c, uint id)
        {
            c.IsHitTestVisible = false;
            ThreadPool.QueueUserWorkItem(delegate { Notifs.Remove(id); });
            DoubleAnimation fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140));
            fade.Completed += delegate
            {
                notifList.Children.Remove(c);
                if (!notifList.Children.OfType<Border>().Any()) ShowEmpty();
            };
            c.BeginAnimation(UIElement.OpacityProperty, fade);
        }

        void ShowEmpty()
        {
            notifList.Children.Clear();
            notifList.Children.Add(Tiles.Note("No new notifications"));
            clearAll.Visibility = Visibility.Collapsed;
        }

        static string When(DateTime t)
        {
            if (t.Date == DateTime.Today) return t.ToString("HH:mm");
            if (t.Date == DateTime.Today.AddDays(-1)) return "Yesterday " + t.ToString("HH:mm");
            return t.ToString("d MMM HH:mm", CultureInfo.InvariantCulture);
        }
        static readonly CultureInfo Id = new CultureInfo("en-US");
        readonly TextBlock title = new TextBlock();
        readonly TextBlock monthText = new TextBlock();
        readonly UniformGrid days = new UniformGrid();
        DateTime month;

        // tanggal yang diklik + panel hari itu (hari libur, perayaan, acara Google)
        DateTime selected = DateTime.Today;
        Dictionary<DateTime, List<DayItem>> monthItems = new Dictionary<DateTime, List<DayItem>>();
        readonly TextBlock dayTitle = new TextBlock();
        readonly TextBlock daySub = new TextBlock();
        readonly StackPanel dayList = new StackPanel();
        readonly TextBlock todayBtn = new TextBlock();
        public Action OnCalendarSettings;
        static readonly Brush HolidayRed = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B));
        static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF));
        static readonly Brush Muted = UI.Ink(0x99);

        // data hari libur/acara berubah (selesai diunduh): gambar ulang bila sedang tampil
        public void DataChanged() { if (IsOpen) Render(); }

        public CalendarPop()
        {
            Border card = UI.Card(20, 14);
            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(16, 14, 16, 12);
            sp.Width = 300;
            DockPanel nsp = new DockPanel();
            nsp.Width = 300;
            nsp.LastChildFill = true;

            Grid nh = new Grid();
            nh.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            nh.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock nTitle = new TextBlock();
            nTitle.Text = "Notifications";
            nTitle.Foreground = UI.Fg;
            nTitle.FontSize = 15;
            nTitle.FontWeight = FontWeights.SemiBold;
            nTitle.FontFamily = UI.Text;
            nTitle.VerticalAlignment = VerticalAlignment.Center;
            nh.Children.Add(nTitle);
            clearAll.Text = "Clear all";
            clearAll.Foreground = UI.AccentInk;
            clearAll.FontSize = 12;
            clearAll.FontFamily = UI.Text;
            clearAll.Cursor = Cursors.Hand;
            clearAll.VerticalAlignment = VerticalAlignment.Center;
            clearAll.MouseLeftButtonUp += delegate { ThreadPool.QueueUserWorkItem(delegate { Notifs.ClearAll(); }); ShowEmpty(); };
            Grid.SetColumn(clearAll, 1);
            nh.Children.Add(clearAll);
            nh.Margin = new Thickness(2, 0, 2, 8);
            DockPanel.SetDock(nh, Dock.Top);
            nsp.Children.Add(nh);
            ScrollViewer nsv = new ScrollViewer();
            nsv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            nsv.MaxHeight = 300;
            nsv.Content = notifList;
            Border nsep = new Border();
            nsep.Height = 1;
            nsep.Margin = new Thickness(0, 10, 0, 12);
            nsep.Background = UI.Ink(0x26);

            title.Foreground = UI.Fg;
            title.FontSize = 15;
            title.FontWeight = FontWeights.SemiBold;
            title.FontFamily = UI.Text;
            title.Margin = new Thickness(2, 0, 0, 10);
            sp.Children.Add(title);

            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            todayBtn.Text = "Today";
            todayBtn.Foreground = Accent;
            todayBtn.FontSize = 12;
            todayBtn.FontFamily = UI.Text;
            todayBtn.Cursor = Cursors.Hand;
            todayBtn.VerticalAlignment = VerticalAlignment.Center;
            todayBtn.Margin = new Thickness(0, 0, 8, 0);
            todayBtn.MouseLeftButtonUp += delegate
            {
                selected = DateTime.Today;
                month = new DateTime(selected.Year, selected.Month, 1);
                Render();
            };
            Grid.SetColumn(todayBtn, 1);
            head.Children.Add(todayBtn);
            monthText.Foreground = UI.Fg;
            monthText.FontSize = 13.5;
            monthText.FontFamily = UI.Text;
            monthText.VerticalAlignment = VerticalAlignment.Center;
            monthText.Margin = new Thickness(2, 0, 0, 0);
            head.Children.Add(monthText);
            FrameworkElement prev = NavButton("\uE76B", -1);
            FrameworkElement next = NavButton("\uE76C", 1);
            Grid.SetColumn(prev, 2);
            Grid.SetColumn(next, 3);
            head.Children.Add(prev);
            head.Children.Add(next);
            sp.Children.Add(head);

            UniformGrid wd = new UniformGrid();
            wd.Columns = 7;
            wd.Margin = new Thickness(0, 8, 0, 2);
            foreach (string d in new string[] { "Mo", "Tu", "We", "Th", "Fr", "Sa", "Su" })
            {
                TextBlock t = new TextBlock();
                t.Text = d;
                t.Foreground = UI.Ink(0x90);
                t.FontSize = 11;
                t.FontFamily = UI.Text;
                t.TextAlignment = TextAlignment.Center;
                wd.Children.Add(t);
            }
            sp.Children.Add(wd);
            days.Columns = 7;
            days.Rows = 6;
            sp.Children.Add(days);
            sp.Children.Add(BuildDayPanel());

            Border notif = new Border();
            notif.CornerRadius = new CornerRadius(10);
            notif.Padding = new Thickness(10, 7, 10, 7);
            notif.Margin = new Thickness(0, 10, 0, 0);
            notif.Background = Brushes.Transparent;
            notif.Cursor = Cursors.Hand;
            UI.Hover(notif, 0x30);
            StackPanel nr = new StackPanel();
            nr.Orientation = Orientation.Horizontal;
            nr.Children.Add(UI.Glyph("\uEA8F", 14));
            TextBlock nt = new TextBlock();
            nt.Text = "Open notification center";
            nt.Foreground = UI.Fg;
            nt.FontSize = 13;
            nt.FontFamily = UI.Text;
            nt.Margin = new Thickness(10, 0, 0, 0);
            nr.Children.Add(nt);
            notif.Child = nr;
            notif.MouseLeftButtonUp += delegate { HidePanel(); if (OnNotifications != null) OnNotifications(); };
            DockPanel.SetDock(notif, Dock.Bottom);
            nsp.Children.Add(notif);
            nsp.Children.Add(nsv);

            // dua panel: Notifications (kiri) + Calendar (kanan)
            card.Child = sp;
            card.Margin = new Thickness(6, 14, 14, 14);
            Border ncard = UI.Card(20, 14);
            ncard.Margin = new Thickness(14, 14, 6, 14);
            nsp.Margin = new Thickness(14, 14, 14, 10);
            ncard.Child = nsp;
            ncard.VerticalAlignment = VerticalAlignment.Stretch;
            card.VerticalAlignment = VerticalAlignment.Stretch;
            two.Children.Add(ncard);
            two.Children.Add(card);
            calCard = card;
            notifCard = ncard;
            notifScroll = nsv;
            Cards = new List<Border> { ncard, card };
            Content = two;
            ArrangeCards();
            // notifikasi banyak + layar pendek: perpendek daftar notifikasi (tetap bisa digulir) sampai panel muat
            SizeChanged += delegate
            {
                double over = ActualHeight - (Popover.Scr.Height - 16);
                if (over > 1 && notifScroll.ActualHeight > 90) notifScroll.MaxHeight = Math.Max(90, notifScroll.ActualHeight - over);
            };
        }

        readonly Grid two = new Grid();
        Border calCard, notifCard;
        ScrollViewer notifScroll;
        bool? arrangedV;
        double notifMax = 300;

        // dock bawah: Notifications (kiri) + Calendar (kanan).
        // dock kiri/kanan: Calendar (atas) + Notifications (bawah) agar rapi di samping dock;
        // tapi di layar yang kurang tinggi (< 980) tetap berdampingan supaya tidak melewati layar.
        void ArrangeCards()
        {
            bool v = !freeAnchor && Layout.V && Popover.Scr.Height >= 980;
            if (arrangedV == v) return;
            arrangedV = v;
            two.RowDefinitions.Clear();
            two.ColumnDefinitions.Clear();
            if (v)
            {
                two.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                two.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(calCard, 0); Grid.SetRow(calCard, 0);
                Grid.SetColumn(notifCard, 0); Grid.SetRow(notifCard, 1);
                calCard.Margin = new Thickness(14, 14, 14, 6);
                notifCard.Margin = new Thickness(14, 6, 14, 14);
                notifMax = 220;                       // jaga total tinggi tetap muat di layar
            }
            else
            {
                two.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                two.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetRow(calCard, 0); Grid.SetColumn(calCard, 1);
                Grid.SetRow(notifCard, 0); Grid.SetColumn(notifCard, 0);
                calCard.Margin = new Thickness(6, 14, 14, 14);
                notifCard.Margin = new Thickness(14, 14, 6, 14);
                notifMax = 300;
            }
            notifScroll.MaxHeight = notifMax;
        }

        FrameworkElement BuildDayPanel()
        {
            StackPanel p = new StackPanel();
            Border sep = new Border();
            sep.Height = 1;
            sep.Margin = new Thickness(0, 10, 0, 10);
            sep.Background = UI.Ink(0x26);
            p.Children.Add(sep);
            dayTitle.Foreground = UI.Fg;
            dayTitle.FontSize = 13.5;
            dayTitle.FontWeight = FontWeights.SemiBold;
            dayTitle.FontFamily = UI.Text;
            dayTitle.Margin = new Thickness(2, 0, 0, 0);
            p.Children.Add(dayTitle);
            daySub.Foreground = Muted;
            daySub.FontSize = 11.5;
            daySub.FontFamily = UI.Text;
            daySub.Margin = new Thickness(2, 1, 0, 4);
            p.Children.Add(daySub);
            ScrollViewer sv = new ScrollViewer();
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.MaxHeight = 128;
            sv.Content = dayList;
            p.Children.Add(sv);

            Grid actions = new Grid();
            actions.Margin = new Thickness(0, 10, 0, 0);
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            TextBlock open = new TextBlock();
            open.Text = "Open in Google Calendar";
            open.Foreground = Accent;
            open.FontSize = 12;
            open.FontFamily = UI.Text;
            open.Cursor = Cursors.Hand;
            open.VerticalAlignment = VerticalAlignment.Center;
            open.Margin = new Thickness(2, 0, 0, 0);
            open.MouseLeftButtonUp += delegate
            {
                HidePanel();
                Launcher.Open("https://calendar.google.com/calendar/r/day/" + selected.Year + "/" + selected.Month + "/" + selected.Day);
            };
            actions.Children.Add(open);
            Border add = new Border();
            add.CornerRadius = new CornerRadius(8);
            add.Padding = new Thickness(11, 4, 12, 5);
            add.Cursor = Cursors.Hand;
            add.Background = Accent;
            add.ToolTip = "New event on this day in Google Calendar";
            TextBlock at = new TextBlock();
            at.Text = "+ Event";
            at.FontSize = 12;
            at.FontWeight = FontWeights.SemiBold;
            at.FontFamily = UI.Text;
            at.Foreground = Brushes.Black;
            add.Child = at;
            add.MouseLeftButtonUp += delegate
            {
                HidePanel();
                string d0 = selected.ToString("yyyyMMdd", CultureInfo.InvariantCulture), d1 = selected.AddDays(1).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                Launcher.Open("https://calendar.google.com/calendar/r/eventedit?dates=" + d0 + "/" + d1);
            };
            Grid.SetColumn(add, 1);
            actions.Children.Add(add);
            p.Children.Add(actions);
            return p;
        }

        static string Relative(DateTime d)
        {
            int n = (int)(d.Date - DateTime.Today).TotalDays;
            if (n == 0) return "Today";
            if (n == 1) return "Tomorrow";
            if (n == -1) return "Yesterday";
            return n > 0 ? "In " + n + " days" : -n + " days ago";
        }

        void RenderDay()
        {
            dayTitle.Text = selected.ToString("dddd, d MMMM yyyy", Id);
            daySub.Text = Relative(selected);
            dayList.Children.Clear();
            List<DayItem> items;
            if (!monthItems.TryGetValue(selected.Date, out items) || items.Count == 0)
            {
                TextBlock none = new TextBlock();
                none.Text = "No holidays or events";
                none.Foreground = Muted;
                none.FontSize = 12;
                none.FontFamily = UI.Text;
                none.Margin = new Thickness(2, 4, 0, 0);
                dayList.Children.Add(none);
                if (CalData.PersonalUrl == null)
                {
                    TextBlock link = new TextBlock();
                    link.Text = "Show my Google Calendar events here";
                    link.Foreground = Accent;
                    link.FontSize = 12;
                    link.FontFamily = UI.Text;
                    link.Cursor = Cursors.Hand;
                    link.Margin = new Thickness(2, 4, 0, 0);
                    link.MouseLeftButtonUp += delegate { if (OnCalendarSettings != null) OnCalendarSettings(); };
                    dayList.Children.Add(link);
                }
                return;
            }
            foreach (DayItem it in items)
            {
                Grid row = new Grid();
                row.Margin = new Thickness(2, 5, 0, 0);
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Border bar = new Border();
                bar.Width = 3;
                bar.CornerRadius = new CornerRadius(1.5);
                bar.Margin = new Thickness(0, 1, 9, 1);
                bar.Background = it.Kind == 1 ? HolidayRed : it.Kind == 2 ? Muted : Accent;
                row.Children.Add(bar);
                StackPanel tx = new StackPanel();
                TextBlock title = new TextBlock();
                title.Text = it.Title;
                title.Foreground = UI.Fg;
                title.FontSize = 12.5;
                title.FontFamily = UI.Text;
                title.TextWrapping = TextWrapping.Wrap;
                tx.Children.Add(title);
                TextBlock sub = new TextBlock();
                sub.Foreground = Muted;
                sub.FontSize = 11;
                sub.FontFamily = UI.Text;
                if (it.Kind == 1) sub.Text = "Public holiday";
                else if (it.Kind == 2) sub.Text = "Observance";
                else if (it.AllDay) sub.Text = "All day";
                else if (it.Start.Date == it.End.Date || it.End <= it.Start) sub.Text = it.Start.ToString("HH:mm") + (it.End > it.Start ? " \u2013 " + it.End.ToString("HH:mm") : "");
                else sub.Text = it.Start.ToString("d MMM HH:mm", Id) + " \u2013 " + it.End.ToString("d MMM HH:mm", Id);
                tx.Children.Add(sub);
                Grid.SetColumn(tx, 1);
                row.Children.Add(tx);
                dayList.Children.Add(row);
            }
        }

        FrameworkElement NavButton(string glyph, int delta)
        {
            Border b = new Border();
            b.Width = 30;
            b.Height = 28;
            b.CornerRadius = new CornerRadius(8);
            b.Background = Brushes.Transparent;
            b.Cursor = Cursors.Hand;
            UI.Hover(b, 0x30);
            b.Child = UI.Glyph(glyph, 12);
            b.MouseLeftButtonUp += delegate { month = month.AddMonths(delta); Render(); };
            return b;
        }

        void Render()
        {
            monthText.Text = Cap(month.ToString("MMMM yyyy", Id));
            days.Children.Clear();
            DateTime first = new DateTime(month.Year, month.Month, 1);
            int offset = ((int)first.DayOfWeek + 6) % 7;
            DateTime start = first.AddDays(-offset);
            DateTime today = DateTime.Today;
            monthItems = CalData.Range(start, start.AddDays(42));
            todayBtn.Visibility = month == new DateTime(today.Year, today.Month, 1) && selected == today ? Visibility.Collapsed : Visibility.Visible;
            for (int i = 0; i < 42; i++)
            {
                DateTime d = start.AddDays(i);
                List<DayItem> items;
                monthItems.TryGetValue(d, out items);
                bool holiday = items != null && items.Any(x => x.Kind == 1);
                bool red = holiday || (CalData.RedSundays && d.DayOfWeek == DayOfWeek.Sunday);
                bool isToday = d == today, isSel = d == selected;

                Border c = new Border();
                c.Width = 32;
                c.Height = 32;
                c.Margin = new Thickness(3, 2, 3, 2);
                c.CornerRadius = new CornerRadius(16);
                c.Cursor = Cursors.Hand;
                c.Background = isToday ? Accent : Brushes.Transparent;
                if (isSel && !isToday) { c.BorderBrush = Accent; c.BorderThickness = new Thickness(1.5); }
                Grid g = new Grid();
                TextBlock t = new TextBlock();
                t.Text = d.Day.ToString();
                t.FontSize = 12.5;
                t.FontFamily = UI.Text;
                t.HorizontalAlignment = HorizontalAlignment.Center;
                t.VerticalAlignment = VerticalAlignment.Center;
                if (isToday)
                {
                    t.Foreground = Brushes.Black;
                    t.FontWeight = FontWeights.SemiBold;
                }
                else
                {
                    t.Foreground = red ? HolidayRed : UI.Fg;
                    if (holiday) t.FontWeight = FontWeights.SemiBold;
                }
                g.Children.Add(t);
                // titik kecil: merah = libur nasional, abu-abu = perayaan, biru = acara Google
                if (items != null && items.Count > 0)
                {
                    StackPanel dots = new StackPanel();
                    dots.Orientation = Orientation.Horizontal;
                    dots.HorizontalAlignment = HorizontalAlignment.Center;
                    dots.VerticalAlignment = VerticalAlignment.Bottom;
                    dots.Margin = new Thickness(0, 0, 0, 3);
                    foreach (int kind in new int[] { 1, 2, 0 })
                    {
                        if (!items.Any(x => x.Kind == kind)) continue;
                        System.Windows.Shapes.Ellipse dot = new System.Windows.Shapes.Ellipse();
                        dot.Width = 4;
                        dot.Height = 4;
                        dot.Margin = new Thickness(0.75, 0, 0.75, 0);
                        dot.Fill = kind == 1 ? HolidayRed : kind == 2 ? (isToday ? new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)) : Muted)
                                 : (isToday ? new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x1C)) : Accent);
                        dots.Children.Add(dot);
                    }
                    g.Children.Add(dots);
                }
                if (d.Month != month.Month) g.Opacity = 0.35;
                c.Child = g;
                if (!isToday)
                {
                    c.MouseEnter += delegate { c.Background = UI.Ink(0x22); };
                    c.MouseLeave += delegate { c.Background = Brushes.Transparent; };
                }
                DateTime day = d;
                c.MouseLeftButtonUp += delegate
                {
                    selected = day;
                    if (day.Month != month.Month || day.Year != month.Year) month = new DateTime(day.Year, day.Month, 1);
                    Render();
                };
                days.Children.Add(c);
            }
            RenderDay();
        }

        static string Cap(string s)
        {
            return s.Length == 0 ? s : char.ToUpper(s[0]) + s.Substring(1);
        }

        public void ShowAt(Point clock, double dockTop)
        {
            if (IsOpen) return;
            freeAnchor = false;
            SideAnchor = clock.Y;
            month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            selected = DateTime.Today;
            CalData.Refresh(Dispatcher, false);
            arrangedV = null;                         // layar bisa berbeda dari sebelumnya
            ArrangeCards();
            notifScroll.MaxHeight = notifMax;
            title.Text = Cap(DateTime.Today.ToString("dddd, d MMMM yyyy", Id));
            ArrangeCards();
            LoadNotifs();
            Render();
            AnchorCenter = true;
            SlideIn(delegate(Size s) { return new Point(AlongX(s.Width, clock.X), dockTop - s.Height + 6); });
        }

        public void ShowFromAnchor(Rect anchor, Rect scrDip, double scale)
        {
            if (IsOpen) return;
            Popover.Scr = scrDip;
            Popover.TargetScale = scale > 0 ? scale : 1;
            freeAnchor = true;
            month = new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1);
            selected = DateTime.Today;
            CalData.Refresh(Dispatcher, false);
            arrangedV = null;
            ArrangeCards();
            notifScroll.MaxHeight = notifMax;
            title.Text = Cap(DateTime.Today.ToString("dddd, d MMMM yyyy", Id));
            ArrangeCards();
            LoadNotifs();
            Render();
            AnchorCenter = true;
            SlideInFree(anchor);
        }
    }

    // ----- ikon tray (diambil dari daftar ikon tray Windows di registry) -----
    class TrayEntry { public string Exe; public string Tip; public ImageSource Icon; }

    static class TrayApps
    {
        static ImageSource Decode(byte[] data)
        {
            if (data == null || data.Length == 0) return null;
            try
            {
                using (MemoryStream ms = new MemoryStream(data))
                {
                    BitmapDecoder d = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    BitmapFrame f = d.Frames[0];
                    f.Freeze();
                    return f;
                }
            }
            catch { return null; }
        }

        static string Clean(string s)
        {
            if (s == null) return null;
            StringBuilder sb = new StringBuilder();
            foreach (char c in s) if (c < '‪' || c > '‮') sb.Append(c);
            return sb.ToString().Trim();
        }

        public static List<TrayEntry> Running()
        {
            HashSet<string> run = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    string e = Native.ExeOf((uint)p.Id);
                    if (e != null) run.Add(e);
                }
                catch { }
                finally { p.Dispose(); }
            }

            List<TrayEntry> l = new List<TrayEntry>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings"))
                {
                    if (k == null) return l;
                    foreach (string sub in k.GetSubKeyNames())
                    {
                        using (Microsoft.Win32.RegistryKey s = k.OpenSubKey(sub))
                        {
                            if (s == null) continue;
                            string raw = s.GetValue("ExecutablePath") as string;
                            if (string.IsNullOrEmpty(raw)) continue;
                            string exe = raw.StartsWith("{") ? Native.ExpandAppPath(raw) : raw;
                            if (exe == null) continue;
                            string fn = System.IO.Path.GetFileName(exe).ToLowerInvariant();
                            if (fn == "explorer.exe" || fn == "rundll32.exe" || fn == "slidedock.exe") continue;
                            if (!run.Contains(exe) || !seen.Add(exe)) continue;
                            TrayEntry t = new TrayEntry();
                            t.Exe = exe;
                            string tip = Clean(s.GetValue("InitialTooltip") as string);
                            t.Tip = string.IsNullOrEmpty(tip) ? Native.DescOf(exe) : tip;
                            t.Icon = Decode(s.GetValue("IconSnapshot") as byte[]);
                            if (t.Icon == null && Application.Current != null && Application.Current.Dispatcher.CheckAccess()) t.Icon = Icons.FromPath(exe);
                            l.Add(t);
                        }
                    }
                }
            }
            catch { }
            return l;
        }
    }

    class TrayPop : Popover
    {
        readonly WrapPanel wrap = new WrapPanel();
        readonly TextBlock empty = new TextBlock();

        public TrayPop()
        {
            Border card = UI.Card(16, 14);
            StackPanel sp = new StackPanel();
            sp.Margin = new Thickness(8);
            wrap.MaxWidth = 6 * 38;
            sp.Children.Add(wrap);
            empty.Text = "No tray apps running.";
            empty.Foreground = UI.Ink(0x90);
            empty.FontSize = 12.5;
            empty.FontFamily = UI.Text;
            empty.Margin = new Thickness(6, 4, 6, 4);
            sp.Children.Add(empty);
            card.Child = sp;
            Content = card;
        }

        void Fill()
        {
            wrap.Children.Clear();
            List<TrayEntry> list = TrayApps.Running();
            empty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (TrayEntry t in list)
            {
                TrayEntry e = t;
                Border b = new Border();
                b.Width = 36;
                b.Height = 36;
                b.Margin = new Thickness(1);
                b.CornerRadius = new CornerRadius(9);
                b.Background = Brushes.Transparent;
                b.Cursor = Cursors.Hand;
                b.ToolTip = e.Tip;
                UI.Hover(b, 0x30);
                Image img = new Image();
                img.Source = e.Icon;
                img.Width = 18;
                img.Height = 18;
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                b.Child = img;
                b.MouseLeftButtonUp += delegate { HidePanel(); Launcher.Open(e.Exe); };
                Tiles.Menu(b, "Open " + e.Tip, (Action)delegate { HidePanel(); Launcher.Open(e.Exe); });
                wrap.Children.Add(b);
            }
        }

        public void ShowAt(double left, double dockTop)
        {
            if (IsOpen) return;
            Fill();
            SlideIn(delegate(Size s)
            {
                double x = Math.Min(Popover.Scr.Right - s.Width, Math.Max(Popover.Scr.Left, left - s.Width / 2 + 23));
                return new Point(x, dockTop - s.Height + 6);
            });
        }
    }

    // ================= monitor sistem ringan (CPU / RAM / Disk & top apps) =================
    class ProcSnap
    {
        public string Name;
        public string Exe;
        public int Count;
        public double CpuPct;
        public long RamBytes;
        public double DiskBps;
        public List<int> Pids;
    }

    class SysSnap
    {
        public double CpuPct;
        public int RamPct;
        public double RamUsedGb;
        public double RamTotalGb;
        public double DiskBps;
        public int DiskUsedPct;
        public double DiskFreeGb;
        public double DiskTotalGb;
        public double TempC;
        public double PeakTempC;
        public DateTime PeakTempAt;
        public int TotalProcs;
        public List<ProcSnap> Apps;
    }

    static class SysPerf
    {
        [StructLayout(LayoutKind.Sequential)] struct FILETIME { public uint lo, hi; }
        [StructLayout(LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS io);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);

        static ulong Ft(FILETIME f) { return ((ulong)f.hi << 32) | f.lo; }

        static readonly object globLock = new object();
        static ulong prevIdle, prevKernel, prevUser;
        static bool hasPrevSys;
        public static int LastCpuPct, LastRamPct;
        public static double LastRamUsedGb, LastRamTotalGb;
        public static double LastTempC = -1, PeakTempC = -1;
        public static DateTime PeakTempAt = DateTime.MinValue;

        // pembaca suhu CPU ringan via PerformanceCounter Thermal Zone (tanpa WMI polling)
        class ThermalSensor
        {
            public PerformanceCounter Counter;
            public bool HighPrecision;
        }
        static readonly object tempLock = new object();
        static List<ThermalSensor> tempSensors;
        static int tempInitState; // 0 = belum, 1 = sedang inisialisasi, 2 = siap
        static DateTime lastTempSampleAt = DateTime.MinValue;

        static void EnsureTempSensorsAsync()
        {
            if (Interlocked.CompareExchange(ref tempInitState, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<ThermalSensor> list = new List<ThermalSensor>();
                try
                {
                    if (PerformanceCounterCategory.Exists("Thermal Zone Information"))
                    {
                        PerformanceCounterCategory cat = new PerformanceCounterCategory("Thermal Zone Information");
                        string[] names = cat.GetInstanceNames();
                        foreach (string inst in names)
                        {
                            try
                            {
                                PerformanceCounter pc = new PerformanceCounter("Thermal Zone Information", "High Precision Temperature", inst, true);
                                pc.NextValue();
                                list.Add(new ThermalSensor { Counter = pc, HighPrecision = true });
                            }
                            catch
                            {
                                try
                                {
                                    PerformanceCounter pc = new PerformanceCounter("Thermal Zone Information", "Temperature", inst, true);
                                    pc.NextValue();
                                    list.Add(new ThermalSensor { Counter = pc, HighPrecision = false });
                                }
                                catch { }
                            }
                        }
                    }
                }
                catch { }
                lock (tempLock)
                {
                    tempSensors = list;
                    tempInitState = 2;
                }
                SampleTempIfDue(true);
            });
        }

        static void SampleTempIfDue(bool force)
        {
            if (tempInitState == 0) { EnsureTempSensorsAsync(); return; }
            if (tempInitState != 2) return;
            DateTime now = DateTime.UtcNow;
            if (!force && (now - lastTempSampleAt).TotalSeconds < 2.0) return;
            lastTempSampleAt = now;

            double maxC = -1;
            lock (tempLock)
            {
                if (tempSensors == null || tempSensors.Count == 0) return;
                for (int i = 0; i < tempSensors.Count; i++)
                {
                    try
                    {
                        float raw = tempSensors[i].Counter.NextValue();
                        double c = tempSensors[i].HighPrecision ? (raw / 10.0 - 273.15) : (raw - 273.15);
                        if (c > 1.0 && c < 125.0 && c > maxC) maxC = c;
                    }
                    catch { }
                }
            }
            if (maxC > 0)
            {
                LastTempC = maxC;
                if (maxC > PeakTempC)
                {
                    PeakTempC = maxC;
                    PeakTempAt = DateTime.Now;
                }
            }
        }

        public static void ResetPeakTemp()
        {
            if (LastTempC > 0)
            {
                PeakTempC = LastTempC;
                PeakTempAt = DateTime.Now;
            }
            else
            {
                PeakTempC = -1;
                PeakTempAt = DateTime.MinValue;
            }
        }

        // baca CPU & RAM global via Win32 native (sangat ringan, tanpa WMI/PerformanceCounter)
        public static void SampleGlobal()
        {
            lock (globLock)
            {
                FILETIME id, kn, us;
                if (GetSystemTimes(out id, out kn, out us))
                {
                    ulong i = Ft(id), k = Ft(kn), u = Ft(us);
                    if (hasPrevSys)
                    {
                        ulong di = i - prevIdle;
                        ulong dt = (k - prevKernel) + (u - prevUser);
                        if (dt > 0)
                        {
                            double pct = (1.0 - (double)di / (double)dt) * 100.0;
                            LastCpuPct = (int)Math.Round(Math.Max(0, Math.Min(100, pct)));
                        }
                    }
                    prevIdle = i; prevKernel = k; prevUser = u;
                    hasPrevSys = true;
                }
                MEMORYSTATUSEX ms = new MEMORYSTATUSEX();
                ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
                if (GlobalMemoryStatusEx(ref ms) && ms.ullTotalPhys > 0)
                {
                    LastRamTotalGb = ms.ullTotalPhys / 1073741824.0;
                    LastRamUsedGb = (ms.ullTotalPhys - ms.ullAvailPhys) / 1073741824.0;
                    LastRamPct = (int)ms.dwMemoryLoad;
                }
            }
            SampleTempIfDue(false);
        }

        // state delta per proses (hanya dipakai saat popup System Monitor terbuka)
        static readonly object procLock = new object();
        static Dictionary<int, long> prevProcCpu = new Dictionary<int, long>();
        static Dictionary<int, ulong> prevProcIo = new Dictionary<int, ulong>();
        static Dictionary<int, string> exeCache = new Dictionary<int, string>();
        static DateTime prevProcAt = DateTime.MinValue;

        public static void ResetDetailed()
        {
            lock (procLock)
            {
                prevProcCpu.Clear();
                prevProcIo.Clear();
                prevProcAt = DateTime.MinValue;
            }
        }

        static ulong ReadIoBytes(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == IntPtr.Zero) return 0;
            try
            {
                IO_COUNTERS io;
                return GetProcessIoCounters(h, out io) ? (io.ReadTransferCount + io.WriteTransferCount) : 0;
            }
            catch { return 0; }
            finally { CloseHandle(h); }
        }

        // kumpulkan ringkasan sistem + top app (dikelompokkan per nama proses) di thread latar
        public static SysSnap SampleDetailed()
        {
            SampleGlobal();
            SysSnap snap = new SysSnap();
            snap.CpuPct = LastCpuPct;
            snap.RamPct = LastRamPct;
            snap.RamUsedGb = LastRamUsedGb;
            snap.RamTotalGb = LastRamTotalGb;
            snap.TempC = LastTempC;
            snap.PeakTempC = PeakTempC;
            snap.PeakTempAt = PeakTempAt;
            try
            {
                DriveInfo drv = new DriveInfo("C");
                snap.DiskTotalGb = drv.TotalSize / 1073741824.0;
                snap.DiskFreeGb = drv.AvailableFreeSpace / 1073741824.0;
                snap.DiskUsedPct = drv.TotalSize > 0 ? (int)Math.Round((1.0 - (double)drv.AvailableFreeSpace / (double)drv.TotalSize) * 100.0) : 0;
            }
            catch { }

            DateTime now = DateTime.UtcNow;
            double dtSec;
            Dictionary<int, long> nextCpu = new Dictionary<int, long>();
            Dictionary<int, ulong> nextIo = new Dictionary<int, ulong>();
            Dictionary<string, ProcSnap> grouped = new Dictionary<string, ProcSnap>(StringComparer.OrdinalIgnoreCase);
            int cores = Math.Max(1, Environment.ProcessorCount);
            double totalDiskBps = 0;

            Process[] all;
            try { all = Process.GetProcesses(); }
            catch { all = new Process[0]; }
            snap.TotalProcs = all.Length;

            lock (procLock)
            {
                dtSec = prevProcAt == DateTime.MinValue ? 0 : (now - prevProcAt).TotalSeconds;
                if (dtSec < 0.1) dtSec = 0;

                foreach (Process p in all)
                {
                    try
                    {
                        int pid = p.Id;
                        if (pid == 0 || pid == 4) continue;
                        string name = p.ProcessName;
                        if (string.IsNullOrEmpty(name)) continue;

                        long ram = 0;
                        try { ram = p.WorkingSet64; } catch { }

                        double cpuPct = 0;
                        try
                        {
                            long ticks = p.TotalProcessorTime.Ticks;
                            nextCpu[pid] = ticks;
                            long oldTicks;
                            if (dtSec > 0 && prevProcCpu.TryGetValue(pid, out oldTicks) && ticks >= oldTicks)
                            {
                                double usedSec = (ticks - oldTicks) / 10000000.0;
                                cpuPct = (usedSec / (dtSec * cores)) * 100.0;
                                if (cpuPct > 100.0) cpuPct = 100.0;
                            }
                        }
                        catch { }

                        double diskBps = 0;
                        ulong ioNow = ReadIoBytes(pid);
                        if (ioNow > 0)
                        {
                            nextIo[pid] = ioNow;
                            ulong oldIo;
                            if (dtSec > 0 && prevProcIo.TryGetValue(pid, out oldIo) && ioNow >= oldIo)
                            {
                                diskBps = (ioNow - oldIo) / dtSec;
                                totalDiskBps += diskBps;
                            }
                        }

                        string exe = null;
                        if (!exeCache.TryGetValue(pid, out exe))
                        {
                            try { exe = p.MainModule != null ? p.MainModule.FileName : null; } catch { exe = null; }
                            exeCache[pid] = exe;
                        }

                        ProcSnap g;
                        if (!grouped.TryGetValue(name, out g))
                        {
                            g = new ProcSnap { Name = name, Exe = exe, Pids = new List<int>() };
                            grouped[name] = g;
                        }
                        g.Count++;
                        g.CpuPct += cpuPct;
                        g.RamBytes += ram;
                        g.DiskBps += diskBps;
                        g.Pids.Add(pid);
                        if (g.Exe == null && exe != null) g.Exe = exe;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }

                prevProcCpu = nextCpu;
                prevProcIo = nextIo;
                prevProcAt = now;
                if (exeCache.Count > 500) exeCache.Clear();
            }

            snap.DiskBps = totalDiskBps;
            snap.Apps = grouped.Values.ToList();
            return snap;
        }

        public static string FormatBytes(long b)
        {
            if (b >= 1073741824L) return (b / 1073741824.0).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
            return (b / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + " MB";
        }

        public static string FormatRate(double bps)
        {
            if (bps < 1024) return "0 KB/s";
            if (bps >= 1048576.0) return (bps / 1048576.0).ToString("0.1", CultureInfo.InvariantCulture) + " MB/s";
            return (bps / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB/s";
        }
    }

    // popup System Monitor bergaya SlideDock: ringkasan CPU/RAM/Disk, filter nama, sort, dan daftar top app
    class SysMonPop : Popover
    {
        readonly DispatcherTimer pollTimer = new DispatcherTimer();
        readonly TextBlock subTxt = new TextBlock();
        readonly TextBlock cpuVal = new TextBlock(), cpuSub = new TextBlock();
        readonly TextBlock ramVal = new TextBlock(), ramSub = new TextBlock();
        readonly TextBlock dskVal = new TextBlock(), dskSub = new TextBlock();
        readonly TextBlock tmpVal = new TextBlock(), tmpSub = new TextBlock();
        readonly Border cpuFill = new Border(), ramFill = new Border(), dskFill = new Border(), tmpFill = new Border();
        readonly Border cpuCard, ramCard, dskCard, tmpCard;
        readonly TextBlock tmpTip = new TextBlock();
        readonly TextBox filterBox = new TextBox();
        readonly TextBlock filterHint = new TextBlock();
        readonly StackPanel sortRow = new StackPanel();
        readonly StackPanel appList = new StackPanel();
        readonly Dictionary<string, Border> sortBtns = new Dictionary<string, Border>();
        readonly Dictionary<string, TextBlock> sortLbls = new Dictionary<string, TextBlock>();

        string sortBy = "cpu";      // "cpu", "ram", "disk", "name"
        SysSnap lastSnap;
        bool busy;

        public SysMonPop()
        {
            Border card = UI.Card(20, 14);
            card.Width = 456;
            StackPanel root = new StackPanel();
            root.Margin = new Thickness(16, 14, 16, 12);

            // header: judul + tombol Task Manager
            Grid hdr = new Grid();
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            StackPanel titleBox = new StackPanel();
            TextBlock ttl = new TextBlock();
            ttl.Text = "System Monitor";
            ttl.Foreground = UI.Fg;
            ttl.FontSize = 15;
            ttl.FontWeight = FontWeights.SemiBold;
            ttl.FontFamily = UI.Text;
            subTxt.Text = "Measuring...";
            subTxt.Foreground = UI.Ink(0xA0);
            subTxt.FontSize = 11.5;
            subTxt.FontFamily = UI.Text;
            titleBox.Children.Add(ttl);
            titleBox.Children.Add(subTxt);
            hdr.Children.Add(titleBox);

            Border tmBtn = new Border();
            tmBtn.CornerRadius = new CornerRadius(8);
            tmBtn.Padding = new Thickness(9, 5, 9, 5);
            tmBtn.Background = UI.Ink(0x20);
            tmBtn.Cursor = Cursors.Hand;
            tmBtn.VerticalAlignment = VerticalAlignment.Center;
            UI.Hover(tmBtn, 0x36);
            TextBlock tmTxt = new TextBlock { Text = "Task Manager", Foreground = UI.Fg, FontSize = 11.5, FontFamily = UI.Text };
            tmBtn.Child = tmTxt;
            tmBtn.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; HidePanel(); Launcher.Open("taskmgr.exe"); };
            Grid.SetColumn(tmBtn, 1);
            hdr.Children.Add(tmBtn);
            root.Children.Add(hdr);

            // 4 kartu ringkasan: CPU, Temp, RAM, Disk (klik kartu = urutkan / reset peak suhu)
            UniformGrid metrics = new UniformGrid();
            metrics.Columns = 4;
            metrics.Margin = new Thickness(0, 12, 0, 10);
            cpuCard = MakeMetricCard("CPU", cpuVal, cpuSub, cpuFill, "cpu");
            tmpCard = MakeMetricCard("Temp", tmpVal, tmpSub, tmpFill, null);
            ramCard = MakeMetricCard("RAM", ramVal, ramSub, ramFill, "ram");
            dskCard = MakeMetricCard("Disk", dskVal, dskSub, dskFill, "disk");
            cpuCard.Margin = new Thickness(0, 0, 3, 0);
            tmpCard.Margin = new Thickness(2, 0, 2, 0);
            ramCard.Margin = new Thickness(2, 0, 2, 0);
            dskCard.Margin = new Thickness(3, 0, 0, 0);
            tmpTip.Text = "CPU temperature (click to reset peak)";
            UI.Tip(tmpCard, tmpTip);
            tmpCard.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                e.Handled = true;
                SysPerf.ResetPeakTemp();
                if (lastSnap != null)
                {
                    lastSnap.TempC = SysPerf.LastTempC;
                    lastSnap.PeakTempC = SysPerf.PeakTempC;
                    lastSnap.PeakTempAt = SysPerf.PeakTempAt;
                    RenderSummary(lastSnap);
                }
            };
            metrics.Children.Add(cpuCard);
            metrics.Children.Add(tmpCard);
            metrics.Children.Add(ramCard);
            metrics.Children.Add(dskCard);
            root.Children.Add(metrics);

            // baris filter & pilihan urutan
            Grid bar = new Grid();
            bar.Margin = new Thickness(0, 0, 0, 8);
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Border fBox = new Border();
            fBox.CornerRadius = new CornerRadius(9);
            fBox.Background = UI.Ink(0x1C);
            fBox.BorderBrush = UI.Ink(0x2C);
            fBox.BorderThickness = new Thickness(1);
            fBox.Padding = new Thickness(8, 4, 8, 4);
            fBox.Margin = new Thickness(0, 0, 8, 0);
            Grid fg = new Grid();
            fg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            fg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            TextBlock fIcon = UI.Glyph("\uE721", 11);
            fIcon.Foreground = UI.Ink(0x90);
            fIcon.VerticalAlignment = VerticalAlignment.Center;
            fIcon.Margin = new Thickness(0, 0, 6, 0);
            fg.Children.Add(fIcon);
            filterBox.Background = Brushes.Transparent;
            filterBox.BorderThickness = new Thickness(0);
            filterBox.Foreground = UI.Fg;
            filterBox.CaretBrush = UI.Fg;
            filterBox.FontSize = 12;
            filterBox.FontFamily = UI.Text;
            filterBox.VerticalContentAlignment = VerticalAlignment.Center;
            filterHint.Text = "Filter apps...";
            filterHint.Foreground = UI.Ink(0x80);
            filterHint.FontSize = 12;
            filterHint.FontFamily = UI.Text;
            filterHint.IsHitTestVisible = false;
            filterHint.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(filterBox, 1);
            Grid.SetColumn(filterHint, 1);
            fg.Children.Add(filterBox);
            fg.Children.Add(filterHint);
            fBox.Child = fg;
            bar.Children.Add(fBox);

            sortRow.Orientation = Orientation.Horizontal;
            sortRow.VerticalAlignment = VerticalAlignment.Center;
            string[][] sorts = new string[][] {
                new string[] { "cpu", "CPU" },
                new string[] { "ram", "RAM" },
                new string[] { "disk", "Disk" },
                new string[] { "name", "Name" }
            };
            foreach (string[] sr in sorts)
            {
                string key = sr[0];
                Border b = new Border();
                b.CornerRadius = new CornerRadius(7);
                b.Padding = new Thickness(7, 4, 7, 4);
                b.Margin = new Thickness(2, 0, 0, 0);
                b.Cursor = Cursors.Hand;
                TextBlock tb = new TextBlock { Text = sr[1], FontSize = 11, FontFamily = UI.Text, FontWeight = FontWeights.SemiBold };
                b.Child = tb;
                b.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; SetSort(key); };
                sortBtns[key] = b;
                sortLbls[key] = tb;
                sortRow.Children.Add(b);
            }
            Grid.SetColumn(sortRow, 1);
            bar.Children.Add(sortRow);
            root.Children.Add(bar);

            // header kolom tabel top apps
            Grid colHdr = new Grid();
            colHdr.Margin = new Thickness(6, 0, 10, 4);
            colHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            colHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
            colHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
            colHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
            colHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            AddColHdr(colHdr, 0, "Top apps", TextAlignment.Left);
            AddColHdr(colHdr, 1, "CPU", TextAlignment.Right);
            AddColHdr(colHdr, 2, "RAM", TextAlignment.Right);
            AddColHdr(colHdr, 3, "Disk", TextAlignment.Right);
            root.Children.Add(colHdr);

            ScrollViewer sv = new ScrollViewer();
            sv.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            sv.MaxHeight = 310;
            sv.Content = appList;
            root.Children.Add(sv);

            card.Child = root;
            Content = card;

            filterBox.TextChanged += delegate
            {
                filterHint.Visibility = filterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                RenderApps();
            };

            pollTimer.Interval = TimeSpan.FromMilliseconds(1500);
            pollTimer.Tick += delegate { PollAsync(); };
            IsVisibleChanged += delegate
            {
                if (!IsVisible) { pollTimer.Stop(); }
            };
            StyleSortButtons();
        }

        static void AddColHdr(Grid g, int col, string text, TextAlignment align)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.Foreground = UI.Ink(0x88);
            t.FontSize = 10.5;
            t.FontWeight = FontWeights.SemiBold;
            t.FontFamily = UI.Text;
            t.TextAlignment = align;
            Grid.SetColumn(t, col);
            g.Children.Add(t);
        }

        Border MakeMetricCard(string label, TextBlock val, TextBlock sub, Border fill, string sortKey)
        {
            Border c = new Border();
            c.CornerRadius = new CornerRadius(12);
            c.Background = UI.Ink(0x1C);
            c.BorderThickness = new Thickness(1);
            c.BorderBrush = Brushes.Transparent;
            c.Padding = new Thickness(10, 8, 10, 8);
            c.Cursor = Cursors.Hand;
            UI.Hover(c, 0x2C);
            StackPanel sp = new StackPanel();
            TextBlock lb = new TextBlock { Text = label, Foreground = UI.Ink(0x98), FontSize = 10.5, FontWeight = FontWeights.SemiBold, FontFamily = UI.Text };
            val.Text = "-";
            val.Foreground = UI.Fg;
            val.FontSize = 16;
            val.FontWeight = FontWeights.Bold;
            val.FontFamily = UI.Text;
            val.Margin = new Thickness(0, 1, 0, 1);
            sub.Text = "";
            sub.Foreground = UI.Ink(0xA0);
            sub.FontSize = 10;
            sub.FontFamily = UI.Text;
            sub.TextTrimming = TextTrimming.CharacterEllipsis;
            Border track = new Border();
            track.Height = 4;
            track.CornerRadius = new CornerRadius(2);
            track.Background = UI.Ink(0x24);
            track.Margin = new Thickness(0, 6, 0, 0);
            fill.Height = 4;
            fill.CornerRadius = new CornerRadius(2);
            fill.HorizontalAlignment = HorizontalAlignment.Left;
            fill.Background = UI.AccentInk;
            fill.Width = 0;
            track.Child = fill;
            sp.Children.Add(lb);
            sp.Children.Add(val);
            sp.Children.Add(sub);
            sp.Children.Add(track);
            c.Child = sp;
            if (!string.IsNullOrEmpty(sortKey))
                c.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; SetSort(sortKey); };
            return c;
        }

        void SetSort(string key)
        {
            if (sortBy == key) return;
            sortBy = key;
            StyleSortButtons();
            RenderApps();
        }

        void StyleSortButtons()
        {
            foreach (KeyValuePair<string, Border> kv in sortBtns)
            {
                bool active = kv.Key == sortBy;
                kv.Value.Background = active ? UI.AccentInk : UI.Ink(0x1C);
                sortLbls[kv.Key].Foreground = active ? (Brush)Brushes.Black : UI.Fg;
            }
            cpuCard.BorderBrush = sortBy == "cpu" ? UI.AccentInk : Brushes.Transparent;
            ramCard.BorderBrush = sortBy == "ram" ? UI.AccentInk : Brushes.Transparent;
            dskCard.BorderBrush = sortBy == "disk" ? UI.AccentInk : Brushes.Transparent;
        }

        void PollAsync()
        {
            if (busy || !IsOpen) return;
            busy = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                SysSnap snap = SysPerf.SampleDetailed();
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    busy = false;
                    if (!IsOpen) return;
                    lastSnap = snap;
                    RenderSummary(snap);
                    RenderApps();
                }));
            });
        }

        void RenderSummary(SysSnap s)
        {
            const double barMax = 80.0;
            subTxt.Text = s.TotalProcs + " processes  \u00B7  " + Environment.ProcessorCount + " logical cores";
            cpuVal.Text = ((int)Math.Round(s.CpuPct)) + "%";
            cpuSub.Text = Environment.ProcessorCount + " threads";
            cpuFill.Width = Math.Max(0, Math.Min(barMax, barMax * s.CpuPct / 100.0));
            cpuFill.Background = s.CpuPct >= 80 ? (Brush)new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)) : UI.AccentInk;

            if (s.TempC > 0)
            {
                int curT = (int)Math.Round(s.TempC);
                int peakT = s.PeakTempC > 0 ? (int)Math.Round(s.PeakTempC) : curT;
                tmpVal.Text = curT + "\u00B0C";
                tmpSub.Text = "Peak " + peakT + "\u00B0C";
                tmpFill.Width = Math.Max(0, Math.Min(barMax, barMax * s.TempC / 100.0));
                tmpFill.Background = s.TempC >= 85 ? (Brush)new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71))
                                   : (s.TempC >= 75 ? (Brush)new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24)) : UI.AccentInk);
                string at = s.PeakTempAt != DateTime.MinValue ? (" at " + s.PeakTempAt.ToString("HH:mm")) : "";
                tmpTip.Text = "CPU " + s.TempC.ToString("0.0", CultureInfo.InvariantCulture) + "\u00B0C  \u00B7  Peak " +
                    (s.PeakTempC > 0 ? s.PeakTempC : s.TempC).ToString("0.0", CultureInfo.InvariantCulture) + "\u00B0C" + at + "  \u00B7  Click to reset peak";
            }
            else
            {
                tmpVal.Text = "N/A";
                tmpSub.Text = "No sensor";
                tmpFill.Width = 0;
                tmpFill.Background = UI.AccentInk;
                tmpTip.Text = "No thermal zone sensor exposed";
            }

            ramVal.Text = s.RamPct + "%";
            ramSub.Text = s.RamUsedGb.ToString("0.0", CultureInfo.InvariantCulture) + " / " + s.RamTotalGb.ToString("0.0", CultureInfo.InvariantCulture) + " GB";
            ramFill.Width = Math.Max(0, Math.Min(barMax, barMax * s.RamPct / 100.0));
            ramFill.Background = s.RamPct >= 85 ? (Brush)new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24)) : UI.AccentInk;

            dskVal.Text = SysPerf.FormatRate(s.DiskBps);
            dskSub.Text = "C: " + s.DiskFreeGb.ToString("0", CultureInfo.InvariantCulture) + " GB free";
            dskFill.Width = Math.Max(0, Math.Min(barMax, barMax * s.DiskUsedPct / 100.0));
        }

        void RenderApps()
        {
            appList.Children.Clear();
            if (lastSnap == null || lastSnap.Apps == null)
            {
                appList.Children.Add(Tiles.Note("Collecting process metrics..."));
                return;
            }
            string q = (filterBox.Text ?? "").Trim();
            IEnumerable<ProcSnap> seq = lastSnap.Apps;
            if (q.Length > 0)
                seq = seq.Where(x => x.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);

            if (sortBy == "ram") seq = seq.OrderByDescending(x => x.RamBytes).ThenByDescending(x => x.CpuPct);
            else if (sortBy == "disk") seq = seq.OrderByDescending(x => x.DiskBps).ThenByDescending(x => x.CpuPct);
            else if (sortBy == "name") seq = seq.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase);
            else seq = seq.OrderByDescending(x => x.CpuPct).ThenByDescending(x => x.RamBytes);

            List<ProcSnap> top = seq.Take(15).ToList();
            if (top.Count == 0)
            {
                appList.Children.Add(Tiles.Note("No matching processes"));
                return;
            }

            long maxRam = Math.Max(1, top.Max(x => x.RamBytes));
            double maxDisk = Math.Max(1024, top.Max(x => x.DiskBps));

            foreach (ProcSnap p in top)
            {
                ProcSnap item = p;
                Border row = new Border();
                row.CornerRadius = new CornerRadius(9);
                row.Padding = new Thickness(6, 5, 6, 5);
                row.Margin = new Thickness(0, 0, 0, 3);
                row.Background = UI.Ink(0x14);
                UI.Hover(row, 0x28);

                StackPanel wrap = new StackPanel();
                Grid g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });

                Image ic = new Image();
                ic.Width = 16;
                ic.Height = 16;
                ic.Margin = new Thickness(0, 0, 8, 0);
                ic.VerticalAlignment = VerticalAlignment.Center;
                RenderOptions.SetBitmapScalingMode(ic, BitmapScalingMode.HighQuality);
                if (!string.IsNullOrEmpty(item.Exe)) ic.Source = Icons.FromPath(item.Exe);
                g.Children.Add(ic);

                TextBlock nm = new TextBlock();
                nm.Text = item.Count > 1 ? item.Name + " (" + item.Count + ")" : item.Name;
                nm.Foreground = UI.Fg;
                nm.FontSize = 12;
                nm.FontFamily = UI.Text;
                nm.FontWeight = FontWeights.Medium;
                nm.VerticalAlignment = VerticalAlignment.Center;
                nm.TextTrimming = TextTrimming.CharacterEllipsis;
                Grid.SetColumn(nm, 1);
                g.Children.Add(nm);

                TextBlock cTxt = MetricCell(item.CpuPct.ToString("0.0", CultureInfo.InvariantCulture) + "%", sortBy == "cpu");
                Grid.SetColumn(cTxt, 2);
                g.Children.Add(cTxt);

                TextBlock rTxt = MetricCell(SysPerf.FormatBytes(item.RamBytes), sortBy == "ram");
                Grid.SetColumn(rTxt, 3);
                g.Children.Add(rTxt);

                TextBlock dTxt = MetricCell(SysPerf.FormatRate(item.DiskBps), sortBy == "disk");
                Grid.SetColumn(dTxt, 4);
                g.Children.Add(dTxt);

                Border kill = new Border();
                kill.Width = 20;
                kill.Height = 20;
                kill.CornerRadius = new CornerRadius(5);
                kill.Background = Brushes.Transparent;
                kill.Cursor = Cursors.Hand;
                kill.ToolTip = "End " + item.Name;
                UI.Hover(kill, 0x38);
                kill.Child = UI.Glyph("\uE711", 9);
                kill.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    EndAppGroup(item);
                };
                Grid.SetColumn(kill, 5);
                g.Children.Add(kill);

                wrap.Children.Add(g);

                // bar indikator tipis di bawah tiap baris sesuai metrik sort aktif
                double ratio = sortBy == "ram" ? ((double)item.RamBytes / (double)maxRam)
                             : sortBy == "disk" ? (item.DiskBps / maxDisk)
                             : Math.Min(1.0, item.CpuPct / 100.0);
                if (ratio > 0.01)
                {
                    Border barTrack = new Border { Height = 2, CornerRadius = new CornerRadius(1), Background = UI.Ink(0x1A), Margin = new Thickness(24, 4, 24, 0) };
                    Border barFill = new Border { Height = 2, CornerRadius = new CornerRadius(1), HorizontalAlignment = HorizontalAlignment.Left, Background = UI.AccentInk, Width = Math.Max(4, Math.Min(330, 330.0 * ratio)) };
                    barTrack.Child = barFill;
                    wrap.Children.Add(barTrack);
                }

                row.Child = wrap;
                appList.Children.Add(row);
            }
        }

        static TextBlock MetricCell(string text, bool highlight)
        {
            TextBlock t = new TextBlock();
            t.Text = text;
            t.Foreground = highlight ? UI.AccentInk : UI.Ink(0xC0);
            t.FontSize = 11.5;
            t.FontWeight = highlight ? FontWeights.SemiBold : FontWeights.Normal;
            t.FontFamily = UI.Text;
            t.TextAlignment = TextAlignment.Right;
            t.VerticalAlignment = VerticalAlignment.Center;
            return t;
        }

        void EndAppGroup(ProcSnap item)
        {
            string msg = "End " + item.Name + (item.Count > 1 ? " (" + item.Count + " processes)" : "") + "?";
            if (MessageBox.Show(msg, "System Monitor", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            foreach (int pid in item.Pids)
            {
                try { using (Process p = Process.GetProcessById(pid)) p.Kill(); } catch { }
            }
            PollAsync();
        }

        public void ShowAt(Point center, double dockTop)
        {
            if (IsOpen) return;
            SideAnchor = center.Y;
            SysPerf.ResetDetailed();
            StyleSortButtons();
            PollAsync();
            pollTimer.Start();
            SlideIn(delegate(Size s) { return new Point(AlongX(s.Width, center.X), dockTop - s.Height + 6); });
        }
    }

    // ================= preview jendela saat hover ikon app yang berjalan =================
    class PreviewWindow : Window
    {
        [StructLayout(LayoutKind.Sequential)] struct PSIZE { public int x, y; }
        [StructLayout(LayoutKind.Sequential)]
        struct DWM_THUMBNAIL_PROPERTIES
        {
            public int dwFlags;
            public RECT rcDestination;
            public RECT rcSource;
            public byte opacity;
            [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
            [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
        }
        [StructLayout(LayoutKind.Sequential)] struct PPOINT { public int X, Y; }

        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out PSIZE size);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref DWM_THUMBNAIL_PROPERTIES p);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
        [DllImport("user32.dll")] static extern bool GetCursorPos(out PPOINT p);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);

        IntPtr hwnd = IntPtr.Zero;
        readonly StackPanel cards = new StackPanel();
        readonly List<IntPtr> thumbs = new List<IntPtr>();
        readonly List<KeyValuePair<IntPtr, FrameworkElement>> slots = new List<KeyValuePair<IntPtr, FrameworkElement>>();
        readonly DispatcherTimer watch = new DispatcherTimer();
        Rect anchor;
        double centerX, bottomY;
        bool away;
        DateTime awayAt;
        ImageSource appIcon;
        public Rect Scr = new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        public double ScrScale = 1;
        public double SideX, CenterY;
        public string Key;

        public PreviewWindow()
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            SizeToContent = SizeToContent.WidthAndHeight;
            Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x26));
            cards.Orientation = Orientation.Horizontal;
            cards.Margin = new Thickness(6);
            Content = cards;
            SourceInitialized += delegate
            {
                hwnd = new WindowInteropHelper(this).Handle;
                int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
                int round = 2;                                   // sudut membulat Windows 11
                DwmSetWindowAttribute(hwnd, 33, ref round, 4);
                int border = UI.Theme == "glass2" ? 0x00C8C4C0 : UI.Theme == "glass" ? 0x00A8A4A0 : 0x00504A48;   // garis tepi (BGR): terang untuk Glass
                DwmSetWindowAttribute(hwnd, 34, ref border, 4);
            };
            SizeChanged += delegate { Place(); ApplyGlass(); UpdateThumbs(); };
            watch.Interval = TimeSpan.FromMilliseconds(120);
            watch.Tick += delegate { CheckCursor(); };

            // seret file ke atas salah satu pratinjau & tahan sebentar: jendela itu naik ke depan,
            // file tetap terseret sehingga bisa langsung dilepas di app tersebut
            AllowDrop = true;
            dragTimer.Interval = TimeSpan.FromMilliseconds(450);
            dragTimer.Tick += delegate
            {
                dragTimer.Stop();
                IntPtr w = dragWin;
                SetDragCard(null);
                if (w == IntPtr.Zero || !IsWindow(w)) return;
                WinRaise.Raise(w);
                HidePreview();
            };
            DragEnter += delegate(object s, DragEventArgs e) { DragOverCards(e); };
            DragOver += delegate(object s, DragEventArgs e) { DragOverCards(e); };
            DragLeave += delegate(object s, DragEventArgs e)
            {
                Point q = e.GetPosition(this);
                if (q.X < 0 || q.Y < 0 || q.X >= ActualWidth || q.Y >= ActualHeight) SetDragCard(null);   // benar-benar keluar jendela
            };
            Drop += delegate(object s, DragEventArgs e) { e.Effects = DragDropEffects.None; e.Handled = true; SetDragCard(null); };
        }

        readonly DispatcherTimer dragTimer = new DispatcherTimer();
        Border dragCard;
        IntPtr dragWin = IntPtr.Zero;

        void DragOverCards(DragEventArgs e)
        {
            e.Effects = DragDropEffects.None;          // pratinjau bukan tempat menjatuhkan file
            e.Handled = true;
            Point q = e.GetPosition(this);
            Border hit = null;
            foreach (UIElement c in cards.Children)
            {
                Border card = c as Border;
                if (card == null || !(card.Tag is IntPtr)) continue;
                Point o = card.TranslatePoint(new Point(0, 0), this);
                if (new Rect(o, card.RenderSize).Contains(q)) { hit = card; break; }
            }
            SetDragCard(hit);
        }

        void SetDragCard(Border card)
        {
            if (card == dragCard) return;
            if (dragCard != null) dragCard.Background = Brushes.Transparent;
            dragCard = card;
            dragTimer.Stop();
            dragWin = card != null ? (IntPtr)card.Tag : IntPtr.Zero;
            if (card == null) return;
            card.Background = UI.Ink(0x40);
            dragTimer.Start();
        }

        public bool Showing { get { return IsVisible && Key != null; } }

        public void ShowFor(string key, List<IntPtr> wins, ImageSource icon, Rect anchorPx, double cx, double bottom)
        {
            Key = key;
            anchor = anchorPx;
            centerX = cx;
            bottomY = bottom;
            appIcon = icon;
            away = false;
            Build(wins);
            if (!IsVisible)
            {
                CaptureStrip();      // ambil latar sebelum panel tampil (agar panel sendiri tidak ikut terekam)
                Opacity = 0;
                Show();
                BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
            }
            UpdateLayout();
            Place();
            ApplyGlass();
            UpdateThumbs();
            watch.Start();
        }

        // ----- tema Glass: latar buram seperti dock & popup lain -----
        BitmapSource cap;
        double capX, capY, capW, capH, capScale = 1;

        void CaptureStrip()
        {
            cap = null;
            if (UI.Theme == "dark") return;
            try
            {
                capScale = ScrScale;
                if (Layout.V)
                {
                    // dock di samping: ambil kolom latar di sebelah dock
                    double colX = Layout.Side == 1 ? SideX : SideX - 680;
                    int cx0 = (int)(Math.Max(Scr.Left, colX) * capScale);
                    int cx1 = (int)(Math.Min(Scr.Right, colX + 680) * capScale);
                    int cy0 = (int)(Scr.Top * capScale), cy1 = (int)(Scr.Bottom * capScale);
                    if (cx1 - cx0 <= 0 || cy1 - cy0 <= 0) return;
                    cap = Popover.Frost(cx0, cy0, cx1 - cx0, cy1 - cy0);
                    capX = cx0; capY = cy0; capW = cx1 - cx0; capH = cy1 - cy0;
                    return;
                }
                int sx = (int)(Scr.Left * capScale);
                int sw = (int)(Scr.Width * capScale);
                int y1 = (int)(bottomY * capScale);
                int y0 = Math.Max((int)(Scr.Top * capScale), y1 - (int)(460 * capScale));
                if (y1 - y0 <= 0 || sw <= 0) return;
                cap = Popover.Frost(sx, y0, sw, y1 - y0);
                capX = sx; capY = y0; capW = sw; capH = y1 - y0;
            }
            catch { cap = null; }
        }

        void ApplyGlass()
        {
            if (!IsVisible) return;
            if (cap == null || UI.Theme == "dark")
            {
                Background = new SolidColorBrush(UI.Light ? Color.FromRgb(0xF3, 0xF3, 0xF5) : Color.FromRgb(0x20, 0x20, 0x26));
                return;
            }
            double s = capScale;
            Rect unit = new Rect(0, 0, 1, 1);
            ImageBrush ib = new ImageBrush(cap);
            ib.Stretch = Stretch.Fill;
            ib.ViewboxUnits = BrushMappingMode.RelativeToBoundingBox;
            ib.Viewbox = new Rect((Left * s - capX) / capW, (Top * s - capY) / capH, ActualWidth * s / capW, ActualHeight * s / capH);
            DrawingGroup dg = new DrawingGroup();
            dg.Children.Add(new GeometryDrawing(ib, null, new RectangleGeometry(unit)));
            dg.Children.Add(new GeometryDrawing(new SolidColorBrush(UI.Light ? Color.FromArgb(0x84, 0xF6, 0xF6, 0xF8) : Color.FromArgb(0x6E, 0x14, 0x14, 0x1C)), null, new RectangleGeometry(unit)));
            LinearGradientBrush gl = new LinearGradientBrush();
            gl.StartPoint = new Point(0, 0);
            gl.EndPoint = new Point(0, 1);
            gl.GradientStops.Add(new GradientStop(Color.FromArgb(0x24, 255, 255, 255), 0));
            gl.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.5));
            dg.Children.Add(new GeometryDrawing(gl, null, new RectangleGeometry(unit)));
            DrawingBrush db = new DrawingBrush(dg);
            db.Stretch = Stretch.Fill;
            Background = db;
        }

        public void HidePreview()
        {
            watch.Stop();
            dragTimer.Stop();
            dragCard = null;
            dragWin = IntPtr.Zero;
            ClearThumbs();
            Key = null;
            if (IsVisible) Hide();
        }

        static string TitleOf(IntPtr w)
        {
            int len = Native.GetWindowTextLength(w);
            if (len <= 0) return "";
            StringBuilder sb = new StringBuilder(len + 1);
            Native.GetWindowText(w, sb, sb.Capacity);
            return sb.ToString();
        }

        void Build(List<IntPtr> wins)
        {
            ClearThumbs();
            cards.Children.Clear();
            slots.Clear();
            foreach (IntPtr w in wins)
            {
                IntPtr win = w;
                Border card = new Border();
                card.Width = 224;
                card.Margin = new Thickness(3);
                card.Padding = new Thickness(8, 6, 6, 8);
                card.CornerRadius = new CornerRadius(10);
                card.Background = Brushes.Transparent;
                card.Cursor = Cursors.Hand;
                card.Tag = win;
                card.MouseEnter += delegate { card.Background = UI.Ink(0x2D); };
                card.MouseLeave += delegate { card.Background = Brushes.Transparent; };

                StackPanel col = new StackPanel();
                Grid head = new Grid();
                head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Image ic = new Image();
                ic.Source = appIcon;
                ic.Width = 16;
                ic.Height = 16;
                ic.VerticalAlignment = VerticalAlignment.Center;
                RenderOptions.SetBitmapScalingMode(ic, BitmapScalingMode.HighQuality);
                head.Children.Add(ic);
                TextBlock title = new TextBlock();
                title.Text = TitleOf(win);
                title.Foreground = UI.Fg;
                title.FontSize = 12;
                title.FontFamily = UI.Text;
                title.TextTrimming = TextTrimming.CharacterEllipsis;
                title.VerticalAlignment = VerticalAlignment.Center;
                title.Margin = new Thickness(8, 0, 6, 0);
                Grid.SetColumn(title, 1);
                head.Children.Add(title);
                Border x = new Border();
                x.Width = 24;
                x.Height = 22;
                x.CornerRadius = new CornerRadius(6);
                x.Background = Brushes.Transparent;
                x.ToolTip = "Close window";
                x.Child = UI.Glyph("", 9);
                x.MouseEnter += delegate { x.Background = new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C)); };
                x.MouseLeave += delegate { x.Background = Brushes.Transparent; };
                x.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    Native.PostMessage(win, 0x10, IntPtr.Zero, IntPtr.Zero);   // WM_CLOSE: tutup jendela ini saja
                    x.IsEnabled = false;
                    card.Opacity = 0.4;
                    DispatcherTimer chk = new DispatcherTimer();
                    chk.Interval = TimeSpan.FromMilliseconds(450);
                    chk.Tick += delegate
                    {
                        chk.Stop();
                        if (IsWindow(win) && Native.IsWindowVisible(win)) { card.Opacity = 1; x.IsEnabled = true; return; }   // app menolak/menanyakan simpan
                        List<IntPtr> rest = slots.Select(sl => sl.Key).Where(h => h != win && IsWindow(h)).ToList();
                        if (rest.Count == 0) { HidePreview(); return; }
                        Build(rest);
                        UpdateLayout();
                        Place();
                        UpdateThumbs();
                    };
                    chk.Start();
                };
                Grid.SetColumn(x, 2);
                head.Children.Add(x);
                col.Children.Add(head);

                Border slot = new Border();
                slot.Width = 208;
                slot.Height = 124;
                slot.Margin = new Thickness(0, 7, 0, 0);
                slot.CornerRadius = new CornerRadius(6);
                slot.Background = UI.Ink(0x14);
                Image big = new Image();
                big.Source = appIcon;
                big.Width = 34;
                big.Height = 34;
                big.Opacity = 0.5;
                slot.Child = big;      // tampil bila pratinjau tidak tersedia (mis. jendela diminimize)
                col.Children.Add(slot);
                card.Child = col;
                card.MouseLeftButtonUp += delegate
                {
                    if (Native.IsIconic(win)) Native.ShowWindow(win, 9);
                    Native.SetForegroundWindow(win);
                    HidePreview();
                };
                cards.Children.Add(card);
                slots.Add(new KeyValuePair<IntPtr, FrameworkElement>(win, slot));
            }
        }

        void Place()
        {
            if (!IsVisible) return;
            if (Layout.V)
            {
                double sx = Layout.Side == 1 ? SideX + 10 : SideX - ActualWidth - 10;
                double sy = Math.Max(Scr.Top + 4, Math.Min(Scr.Bottom - ActualHeight - 4, CenterY - ActualHeight / 2));
                Left = sx; Top = sy;
                Left = sx; Top = sy;
                return;
            }
            double x = centerX - ActualWidth / 2;
            x = Math.Max(Scr.Left + 4, Math.Min(Scr.Right - ActualWidth - 4, x));
            Left = x;
            Top = bottomY - ActualHeight - 10;
            Left = x;                                  // ulang setelah skala monitor diterapkan
            Top = bottomY - ActualHeight - 10;
        }

        void ClearThumbs()
        {
            foreach (IntPtr th in thumbs) DwmUnregisterThumbnail(th);
            thumbs.Clear();
        }

        void UpdateThumbs()
        {
            if (hwnd == IntPtr.Zero || !IsVisible) return;
            ClearThumbs();
            PresentationSource ps = PresentationSource.FromVisual(this);
            double s = ps != null ? ps.CompositionTarget.TransformToDevice.M11 : 1;
            foreach (KeyValuePair<IntPtr, FrameworkElement> sl in slots)
            {
                IntPtr th;
                if (DwmRegisterThumbnail(hwnd, sl.Key, out th) != 0) continue;
                thumbs.Add(th);
                PSIZE sz;
                DwmQueryThumbnailSourceSize(th, out sz);
                if (sz.x <= 0 || sz.y <= 0) continue;
                Point p = sl.Value.TransformToAncestor(this).Transform(new Point(0, 0));
                double bw = sl.Value.ActualWidth * s, bh = sl.Value.ActualHeight * s;
                double sc = Math.Min(1, Math.Min(bw / sz.x, bh / sz.y));
                int w = (int)(sz.x * sc), h = (int)(sz.y * sc);
                int x0 = (int)(p.X * s + (bw - w) / 2), y0 = (int)(p.Y * s + (bh - h) / 2);
                DWM_THUMBNAIL_PROPERTIES pr = new DWM_THUMBNAIL_PROPERTIES();
                pr.dwFlags = 0x1 | 0x4 | 0x8 | 0x10;             // tujuan, opacity, visible, tanpa bingkai luar
                pr.rcDestination.left = x0;
                pr.rcDestination.top = y0;
                pr.rcDestination.right = x0 + w;
                pr.rcDestination.bottom = y0 + h;
                pr.opacity = 255;
                pr.fVisible = true;
                pr.fSourceClientAreaOnly = false;
                DwmUpdateThumbnailProperties(th, ref pr);
                Border b = sl.Value as Border;
                if (b != null && b.Child != null) b.Child.Visibility = Visibility.Hidden;
            }
        }

        void CheckCursor()
        {
            PPOINT p;
            RECT r;
            if (!GetCursorPos(out p) || hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out r)) return;
            bool inside = anchor.Contains(new Point(p.X, p.Y))
                || (p.X >= r.left - 6 && p.X <= r.right + 6 && p.Y >= r.top - 6 && p.Y <= r.bottom + 14);
            if (inside) { away = false; return; }
            if (!away) { away = true; awayAt = DateTime.Now; return; }
            if ((DateTime.Now - awayAt).TotalMilliseconds > 300) HidePreview();
        }
    }

    // jendela dinaikkan ke paling depan walau SlideDock bukan app yang aktif (mis. saat Explorer sedang
    // menyeret file). Untuk menjatuhkan file, jendela tujuan cukup terlihat paling depan, tidak perlu aktif.
    static class WinRaise
    {
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        public static void Raise(IntPtr w)
        {
            if (Native.IsIconic(w)) Native.ShowWindow(w, 4);       // SW_SHOWNOACTIVATE: pulihkan tanpa merebut fokus
            const uint f = 0x0001 | 0x0002 | 0x0010 | 0x0040;      // NOSIZE | NOMOVE | NOACTIVATE | SHOWWINDOW
            SetWindowPos(w, new IntPtr(-1), 0, 0, 0, 0, f);        // HWND_TOPMOST: naik ke paling depan...
            SetWindowPos(w, new IntPtr(-2), 0, 0, 0, 0, f);        // ...HWND_NOTOPMOST: lalu tidak lagi "selalu di atas"
        }
    }

    // ================= dock =================
    class DockWindow : Window
    {
        public Action OnToggle, OnDoubleClick, OnFullscreen, OnSearch, OnPower, OnClock, OnTray, OnSysMon;
        public Action<bool> OnFullscreenChanged;
        public Action<string> OnQuick;      // "wifi", "sound" atau "battery": ikon status mana yang diklik
        public bool HotkeyOk;
        public double SurfaceTop
        {
            get
            {
                if (fullCard == null || fullCard.ActualHeight <= 0) return Top + ActualHeight - 70;
                return Top + fullCard.TranslatePoint(new Point(0, 0), this).Y - hideShift.Y;   // Auto-hide: posisi saat dock tampil
            }
        }
        public Func<bool> AnyPopupOpen;
        public Action OnPopup;
        public void HidePreview() { previewTimer.Stop(); preview.HidePreview(); }
        // bagian dock yang bisa disembunyikan lewat Dock settings
        FrameworkElement startTile, searchTile, sepLeft, sepRight, binTile;
        readonly TranslateTransform hideShift = new TranslateTransform();   // mode Auto-hide: geser keluar layar
        Border fullCard;
        Border notch;
        readonly Image notchIcon = new Image();
        readonly StackPanel notchApps = new StackPanel();
        readonly BatteryRing notchRing = new BatteryRing(20);
        Border notchSep;
        readonly DispatcherTimer collapseTimer = new DispatcherTimer();
        bool compact, appActive;
        string activeKey = "";
        public bool FullscreenNow { get { return hiddenForFullscreen; } }

        const double CardMargin = 10;
        readonly StackPanel itemsPanel = new StackPanel();
        readonly TextBlock clockTime = new TextBlock();
        readonly TextBlock clockDate = new TextBlock();
        readonly TextBlock sysCpuText = new TextBlock();
        readonly TextBlock sysRamText = new TextBlock();
        readonly TextBlock sysTip = new TextBlock();
        Border sysTile;
        readonly Image binImage = new Image();
        readonly TextBlock netGlyph = UI.Glyph("\uE701", 15);
        readonly TextBlock volGlyph = UI.Glyph("\uE767", 15);
        readonly BatteryRing batRing = new BatteryRing(25);
        readonly TextBlock netTip = new TextBlock(), volTip = new TextBlock(), batTip = new TextBlock();
        Border statusTile, netTile, volTile, batTile;
        string netKind = "none", ssidCache;
        bool ssidBusy;
        Border powerTile;
        Border clockTile;
        readonly uint ownPid = (uint)Process.GetCurrentProcess().Id;
        string signature = "";
        bool suppressUp, hiddenForFullscreen, appBarOn;
        int tick;
        IntPtr hwnd = IntPtr.Zero;

        public Rect ScreenDip;
        public bool IsPrimary;
        public double ScreenScale = 1;
        public double SurfaceExtent { get { return (fullCard != null && fullCard.ActualWidth > 0 ? fullCard.ActualWidth * DockScale : 70) + 10; } }
        public string Device;

        public DockWindow(Rect scr, bool primary)
        {
            ScreenDip = scr;
            IsPrimary = primary;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.Manual;
            Width = Layout.V ? 160 : scr.Width;
            Height = Layout.V ? scr.Height : 150;                       // ruang tetap: dock & notch bisa ber-morph tanpa jendela melompat
            AllowDrop = true;
            PreviewMouseDown += delegate { MenuCloser.CloseAll(); };

            Border card = UI.Card(22, CardMargin);
            StackPanel row = new StackPanel();
            row.Orientation = Layout.V ? Orientation.Vertical : Orientation.Horizontal;
            row.Margin = Layout.V ? new Thickness(6, 8, 6, 8) : new Thickness(8, 6, 8, 6);

            startTile = MakeStart();
            row.Children.Add(startTile);
            searchTile = GlyphTile("\uE721", 18, "Search apps, files, or the web", delegate { if (OnSearch != null) OnSearch(); });
            row.Children.Add(searchTile);
            sepLeft = MakeSep();
            row.Children.Add(sepLeft);
            itemsPanel.Orientation = Layout.V ? Orientation.Vertical : Orientation.Horizontal;
            itemsPanel.Background = Brushes.Transparent;
            itemsPanel.MouseMove += delegate(object s, MouseEventArgs e) { Magnify(Layout.V ? e.GetPosition(itemsPanel).Y : e.GetPosition(itemsPanel).X); };
            itemsPanel.MouseLeave += delegate { Magnify(double.NaN); };
            row.Children.Add(itemsPanel);
            sepRight = MakeSep();
            row.Children.Add(sepRight);
            binTile = MakeBin();
            row.Children.Add(binTile);
            row.Children.Add(MakeStatus());
            row.Children.Add(MakeSysMon());
            row.Children.Add(MakeClock());
            ApplyContents();

            card.Child = row;
            fullCard = card;
            // klik kanan area kosong dock = menu SlideDock (pengganti ikon tray yang ikut tersembunyi)
            AttachDockMenu(card);
            BuildNotch();
            rootGrid = new Grid();
            // lapisan bentuk transisi: satu bentuk yang melebar/menyusut antara notch & dock penuh
            morphLayer = new Canvas();
            morphLayer.IsHitTestVisible = false;
            morphPath = new System.Windows.Shapes.Path();
            morphGloss = new System.Windows.Shapes.Path();
            morphPath.Visibility = Visibility.Collapsed;
            morphGloss.Visibility = Visibility.Collapsed;
            morphLayer.Children.Add(morphPath);
            morphLayer.Children.Add(morphGloss);
            rootGrid.Children.Add(morphLayer);
            rootGrid.Children.Add(card);
            rootGrid.Children.Add(notch);
            // pembungkus tanpa skala: dipakai untuk menggeser seluruh dock keluar layar (mode Auto-hide)
            Grid host = new Grid();
            host.RenderTransform = hideShift;
            host.Children.Add(rootGrid);
            Content = host;
            ApplySize();
            SetupDrag(card, false);
            SetupDrag(notch, true);
            PreviewMouseMove += delegate(object s, MouseEventArgs e) { DragMove(e); };
            notch.SizeChanged += delegate { if (!dragging) SetSlide(slideCur); };
            card.SizeChanged += delegate { if (!dragging) ApplySlide(false); Dispatcher.BeginInvoke(new Action(UpdateAppBar), DispatcherPriority.Loaded); };
            SizeChanged += delegate { if (!dragging) ApplySlide(false); };
            LoadTheme();
            StyleSurfaces();
            StyleStartIcon();
            // cek posisi kursor tiap 150 ms: dekat dock = buka penuh, menjauh 0,7 detik = kembali ke notch
            previewTimer.Interval = TimeSpan.FromMilliseconds(380);
            previewTimer.Tick += delegate { ShowPreview(); };
            collapseTimer.Interval = TimeSpan.FromMilliseconds(150);
            collapseTimer.Tick += delegate { HoverPoll(); };
            collapseTimer.Start();

            card.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ClickCount == 2)
                {
                    suppressUp = true;
                    if (OnDoubleClick != null) OnDoubleClick();
                }
            };
            card.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (suppressUp) { suppressUp = false; return; }
                if (OnToggle != null) OnToggle();
            };
            PreviewDragEnter += delegate(object s, DragEventArgs e) { DragHover(e); };
            PreviewDragOver += delegate(object s, DragEventArgs e) { DragHover(e); };
            DragLeave += delegate(object s, DragEventArgs e)
            {
                Point q = e.GetPosition(this);
                if (q.X < 0 || q.Y < 0 || q.X >= ActualWidth || q.Y >= ActualHeight) { dragHoverEl = null; previewTimer.Stop(); }
            };
            Drop += delegate(object s, DragEventArgs e)
            {
                dragHoverEl = null;
                string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files == null) return;
                foreach (string f in files) PinStore.Add(f, System.IO.Path.GetFileNameWithoutExtension(f));
                signature = "";
                UpdateItems();
            };

            SourceInitialized += OnSourceInit;
            ContentRendered += delegate { SetupAppBar(); ApplyMode(); };
            SizeChanged += delegate { Reposition(); };
            DpiChanged += delegate { Dispatcher.BeginInvoke(new Action(Reposition), DispatcherPriority.Background); };
            Closed += delegate { RemoveAppBar(); };

            tickTimer.Interval = TimeSpan.FromSeconds(1);
            tickTimer.Tick += delegate { Tick(); };
            tickTimer.Start();
            UpdateStatus();
            UpdateSysMon();
            Tick();
        }
        readonly DispatcherTimer tickTimer = new DispatcherTimer();


        // ----- ukuran dock: kecil / sedang / besar, atau otomatis menurut ukuran layar -----
        Grid rootGrid;
        public double DockScale = 1;

        public static double ScaleFor(int size, Rect scr)
        {
            if (size == 1) return 0.8;
            if (size == 2) return 0.9;
            if (size == 3) return 1.0;
            // otomatis: layar kecil (mis. laptop 15" dengan skala 125%) memakai dock yang lebih kecil
            double h = Layout.V ? scr.Width : scr.Height;
            return h < 800 ? 0.8 : h < 1000 ? 0.9 : 1.0;
        }

        public void ApplySize()
        {
            DockScale = ScaleFor(Prefs.DockSize, ScreenDip);
            rootGrid.LayoutTransform = Math.Abs(DockScale - 1) < 0.001 ? Transform.Identity : new ScaleTransform(DockScale, DockScale);
            Dispatcher.BeginInvoke(new Action(delegate { ApplySlide(false); }), DispatcherPriority.Loaded);
        }

        // ----- pilihan dari Dock settings: dipanggil saat pengaturan berubah -----
        public void ApplyPrefs()
        {
            ApplyContents();
            ApplyMode();
            UpdateClock();
            ForceRefresh();                 // ikon app dibangun ulang (filter app, penanda app terbuka)
        }

        static void Vis(UIElement e, bool on) { if (e != null) e.Visibility = on ? Visibility.Visible : Visibility.Collapsed; }

        static bool HasBattery()
        {
            WF.PowerStatus ps = WF.SystemInformation.PowerStatus;
            return (ps.BatteryChargeStatus & WF.BatteryChargeStatus.NoSystemBattery) == 0 && ps.BatteryLifePercent <= 1.0f;
        }

        // bagian dock yang tampil (Start, Search, Recycle Bin, Wi-Fi, Volume, Battery, jam) + garis pemisahnya
        public void ApplyContents()
        {
            bool st = Prefs.Shows("start"), se = Prefs.Shows("search"), bin = Prefs.Shows("bin");
            bool wifi = Prefs.Shows("wifi"), vol = Prefs.Shows("volume"), sys = Prefs.Shows("sys"), clk = Prefs.Shows("clock");
            bool bat = Prefs.Shows("battery") && HasBattery();
            Vis(startTile, st);
            Vis(searchTile, se);
            Vis(sepLeft, st || se);
            Vis(binTile, bin);
            Vis(netTile, wifi);
            Vis(volTile, vol);
            Vis(batTile, bat);
            Vis(statusTile, wifi || vol || bat);
            Vis(sysTile, sys);
            Vis(clockTile, clk);
            Vis(sepRight, bin || wifi || vol || bat || sys || clk);
            Vis(notchRing, bat);
            Vis(notchSep, bat);
            batRing.ShowNumber = Prefs.BatteryPct;
            notchRing.ShowNumber = Prefs.BatteryPct;
            int dc = Prefs.DockClock;
            bool dateOnly = dc == 2;
            Vis(clockTime, !dateOnly);
            Vis(clockDate, dc != 1);
            clockDate.Foreground = dateOnly ? UI.Fg : UI.Ink(0xB0);
            clockDate.FontWeight = dateOnly ? FontWeights.SemiBold : FontWeights.Normal;
            clockDate.FontSize = dateOnly ? (Layout.V ? 11 : 12.5) : (Layout.V ? 9.5 : 10.5);
        }

        void UpdateClock()
        {
            DateTime now = DateTime.Now;
            CultureInfo en = CultureInfo.InvariantCulture;
            string t = !Prefs.Clock12 ? now.ToString("HH:mm") : (Layout.V ? now.ToString("h:mm", en) : now.ToString("h:mm tt", en));
            string d = now.ToString(Layout.V ? "dd/MM" : "dd/MM/yyyy");
            if (clockTime.Text != t) clockTime.Text = t;
            if (clockDate.Text != d) clockDate.Text = d;
        }

        // ----- mode dock: Floating / Fixed (memesan ruang layar) / Auto-hide -----
        bool autoHidden;
        DateTime revealedAt = DateTime.MinValue;

        public void ApplyMode()
        {
            int m = Prefs.DockMode;
            if (m != 0 && compact) { EndPeek(false); SetCompact(false); }   // notch hanya di Floating
            if (m == 1) { if (!appBarOn) SetupAppBarNow(); else UpdateAppBar(); }
            else RemoveAppBar();
            if (m != 2 && autoHidden) SetAutoHidden(false);
        }

        // jarak geser keluar layar: seluruh dock (termasuk bayangan) tidak terlihat
        Vector HideOffset()
        {
            double w = ActualWidth > 0 ? ActualWidth : Width, h = ActualHeight > 0 ? ActualHeight : Height;
            if (Layout.Side == 1) return new Vector(-w, 0);
            if (Layout.Side == 2) return new Vector(w, 0);
            return new Vector(0, h);
        }

        void SetAutoHidden(bool hide)
        {
            if (hide == autoHidden) return;
            autoHidden = hide;
            if (!hide) revealedAt = DateTime.Now;
            Vector v = hide ? HideOffset() : new Vector(0, 0);
            TimeSpan d = TimeSpan.FromMilliseconds(hide ? 220 : 260);
            IEasingFunction ease = hide ? (IEasingFunction)new CubicEase { EasingMode = EasingMode.EaseIn }
                                        : new CubicEase { EasingMode = EasingMode.EaseOut };
            hideShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(v.X, d) { EasingFunction = ease });
            hideShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(v.Y, d) { EasingFunction = ease });
            if (hide) { HidePreview(); Magnify(double.NaN); }
            collapseTimer.Interval = TimeSpan.FromMilliseconds(hide ? 80 : 150);   // tersembunyi: cek tepi layar lebih sering
        }

        // kursor menyentuh tepi layar tempat dock berada (di layar dock ini)
        bool CursorAtEdge()
        {
            POINT p;
            if (hwnd == IntPtr.Zero || !GetCursorPos(out p)) return false;
            System.Drawing.Rectangle b;
            try { b = WF.Screen.FromHandle(hwnd).Bounds; } catch { return false; }
            if (p.X < b.Left || p.X >= b.Right || p.Y < b.Top || p.Y >= b.Bottom) return false;
            if (Layout.Side == 1) return p.X <= b.Left + 1;
            if (Layout.Side == 2) return p.X >= b.Right - 2;
            return p.Y >= b.Bottom - 2;
        }

        // jarak kursor ke tepi layar tempat dock berada (px fisik); nilai besar jika di layar lain
        int CursorEdgeDist()
        {
            POINT p;
            if (hwnd == IntPtr.Zero || !GetCursorPos(out p)) return 9999;
            System.Drawing.Rectangle b;
            try { b = WF.Screen.FromHandle(hwnd).Bounds; } catch { return 9999; }
            if (p.X < b.Left || p.X >= b.Right || p.Y < b.Top || p.Y >= b.Bottom) return 9999;
            if (Layout.Side == 1) return p.X - b.Left;
            if (Layout.Side == 2) return b.Right - 1 - p.X;
            return b.Bottom - 1 - p.Y;
        }

        void SetPollMs(int ms)
        {
            if (Math.Abs(collapseTimer.Interval.TotalMilliseconds - ms) > 1)
                collapseTimer.Interval = TimeSpan.FromMilliseconds(ms);
        }

        // satu kali cek (dari HoverPoll) untuk mode Auto-hide. true = sudah ditangani.
        bool AutoHidePoll(bool busy)
        {
            if (Prefs.DockMode != 2) return false;
            if (compact) SetCompact(false);
            if (busy || dragArmed || dragging || reOn || reSettling) { lastNear = DateTime.Now; SetAutoHidden(false); SetPollMs(150); return true; }
            if (autoHidden)
            {
                int dist = CursorEdgeDist();
                if (dist <= 2) { lastNear = DateTime.Now; SetAutoHidden(false); SetPollMs(150); }
                else SetPollMs(dist <= 80 ? 70 : 250);       // adaptif: cepat saat mendekati tepi, hemat saat jauh
                return true;
            }
            SetPollMs(150);
            if (CursorNear() || CursorAtEdge()) { lastNear = DateTime.Now; return true; }
            // baru muncul: beri waktu kursor naik ke dock; setelah itu sembunyi 0,7 detik sesudah kursor pergi
            if ((DateTime.Now - lastNear).TotalMilliseconds > 700 && (DateTime.Now - revealedAt).TotalMilliseconds > 900)
                SetAutoHidden(true);
            return true;
        }

        // ----- geser dock di sepanjang tepinya (bawah: kiri-kanan, kiri/kanan: atas-bawah) -----
        // Satu posisi (pecahan -1..1) dipakai bersama: notch digeser sampai pojok = -1/1, dock penuh pun
        // menempel di ujung yang sama, jadi saat dibuka dock "tumbuh" dari tempat notch berada.
        // Notch maupun dock penuh sama-sama bisa digeser.
        readonly TranslateTransform cardShift = new TranslateTransform();
        readonly TranslateTransform notchShift = new TranslateTransform();
        double slideTarget, slideCur;          // pecahan -1..1
        bool slideLoop, dragArmed, dragging;
        Point dragStart;
        double dragFrom, dragRange;
        FrameworkElement dragEl;
        readonly Stopwatch slideWatch = new Stopwatch();

        string SlideKey { get { return "slide" + Layout.Side; } }

        // jarak geser maksimum dari tengah (satuan dalam dock, sebelum skala) agar tetap di dalam layar
        double RangeOf(FrameworkElement e)
        {
            if (e == null || DockScale <= 0) return 0;
            double win = (Layout.V ? ActualHeight : ActualWidth) / DockScale;
            double size = Layout.V ? e.ActualHeight : e.ActualWidth;
            if (size <= 0) return 0;
            return Math.Max(0, (win - size) / 2 - 8);
        }

        public void ApplySlide(bool animate)
        {
            double frac = Prefs.DockMove ? Prefs.Get(SlideKey, 0) / 1000.0 : 0;
            slideTarget = Math.Max(-1, Math.Min(1, frac));
            if (animate) { StartSlideLoop(); return; }
            slideCur = slideTarget;
            SetSlide(slideCur);
        }

        void SetSlide(double f)
        {
            double c = f * RangeOf(fullCard), n = f * RangeOf(notch);
            if (Layout.V) { cardShift.X = 0; cardShift.Y = c; notchShift.X = 0; notchShift.Y = n; }
            else { cardShift.X = c; cardShift.Y = 0; notchShift.X = n; notchShift.Y = 0; }
        }

        void StartSlideLoop()
        {
            if (slideLoop) return;
            slideLoop = true;
            slideWatch.Restart();
            CompositionTarget.Rendering += SlideStep;
        }

        // tiap frame layar (60 fps): mendekati target dengan halus, dihitung dari waktu yang berlalu
        void SlideStep(object sender, EventArgs e)
        {
            double dt = Math.Min(50, slideWatch.Elapsed.TotalMilliseconds);
            slideWatch.Restart();
            double d = slideTarget - slideCur;
            if (!dragging && Math.Abs(d) < 0.0005)
            {
                slideCur = slideTarget;
                SetSlide(slideCur);
                CompositionTarget.Rendering -= SlideStep;
                slideLoop = false;
                return;
            }
            slideCur += d * (1 - Math.Pow(1 - 0.35, dt / 16.7));
            SetSlide(slideCur);
        }

        // bagian yang bisa diklik (ikon, jam, status, app di notch) tidak memulai geser; area kosong bisa
        static bool IsInteractive(DependencyObject o, FrameworkElement stop)
        {
            while (o != null && o != stop)
            {
                FrameworkElement fe = o as FrameworkElement;
                if (fe != null && fe.Cursor == Cursors.Hand) return true;
                o = o is Visual ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o);
            }
            return false;
        }

        void SetupDrag(FrameworkElement el, bool isNotch)
        {
            el.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (!Prefs.DockMove || e.ClickCount > 1 || compact != isNotch) return;
                if (IsInteractive(e.OriginalSource as DependencyObject, el)) return;
                dragArmed = true;
                dragEl = el;
                dragStart = e.GetPosition(this);
                dragFrom = slideTarget;
            };
            el.PreviewMouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (dragging) e.Handled = true;               // digeser = bukan klik (tidak membuka Start / dock)
                EndDrag();
            };
            el.LostMouseCapture += delegate { if (dragging) EndDrag(); };
        }

        void DragMove(MouseEventArgs e)
        {
            if (!dragArmed) return;
            if (e.LeftButton != MouseButtonState.Pressed) { EndDrag(); return; }
            Point pos = e.GetPosition(this);
            double delta = Layout.V ? pos.Y - dragStart.Y : pos.X - dragStart.X;
            if (!dragging)
            {
                if (Math.Abs(delta) < 5) return;              // ambang kecil: klik biasa tidak ikut menggeser
                dragRange = RangeOf(dragEl);
                if (dragRange <= 0) { dragArmed = false; return; }
                dragging = true;
                dragEl.CaptureMouse();
                HidePreview();
                Magnify(double.NaN);
                MenuCloser.CloseAll();
                EndPeek(true);                                // menggeser notch tidak membuka dock
            }
            double f = Math.Max(-1, Math.Min(1, dragFrom + delta / DockScale / dragRange));
            // magnet di tengah: dalam jarak SnapCenter (DIP layar) dari tengah, dock menempel tepat di tengah
            if (Math.Abs(f * dragRange * DockScale) < SnapCenter) f = 0;
            slideTarget = f;
            StartSlideLoop();
        }

        const double SnapCenter = 28;

        void EndDrag()
        {
            bool was = dragging;
            dragArmed = false;
            dragging = false;
            if (dragEl != null && dragEl.IsMouseCaptured) dragEl.ReleaseMouseCapture();
            if (!was) return;
            lastNear = DateTime.Now;
            Prefs.Set(SlideKey, (int)Math.Round(slideTarget * 1000));
            if (OnDockMoved != null) OnDockMoved(this);
        }

        public Action<DockWindow> OnDockMoved;

        // ----- notch: dock mengecil saat ada app aktif (mirip Poni, tapi di bawah) -----
        // ----- tema: Glass (kaca buram) / Dark; bentuk menempel ke tepi bawah layar -----
        public string Theme = "glass";
        static readonly string ThemeFile = System.IO.Path.Combine(Store.Dir, "theme.txt");

        [StructLayout(LayoutKind.Sequential)]
        struct AccentPolicy { public int AccentState; public int AccentFlags; public uint GradientColor; public int AnimationId; }
        [StructLayout(LayoutKind.Sequential)]
        struct WinCompAttrData { public int Attribute; public IntPtr Data; public int SizeOfData; }
        [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr h, ref WinCompAttrData d);
        [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);
        [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);

        void LoadTheme()
        {
            try
            {
                if (File.Exists(ThemeFile))
                {
                    string s = File.ReadAllText(ThemeFile).Trim();
                    Theme = UI.NormTheme(s);
                }
            }
            catch { }
        }

        public void ApplyTheme(string th)
        {
            th = UI.NormTheme(th);
            Theme = th;
            try { Directory.CreateDirectory(Store.Dir); File.WriteAllText(ThemeFile, th); } catch { }
            StyleSurfaces();
            StyleStartIcon();
            ApplyBlur();
        }

        // bentuk menempel ke bawah: sudut atas membulat, kaki kiri-kanan melebar dengan lengkung cekung
        const double Flare = 12;
        bool shaped;
        System.Windows.Shapes.Path fullShape, fullGloss, notchShape, notchGloss;

        internal static Geometry FlareGeometry(double W, double H, double r, double f)
        {
            if (W < 2 * (f + r) || H < r + f) return Geometry.Empty;
            string inv = "F0 M 0,{1} C {7},{1} {2},{8} {2},{3} L {2},{4} C {2},{9} {10},0 {5},0 L {11},0 C {12},0 {13},{9} {13},{4} L {13},{3} C {13},{8} {14},{1} {0},{1} Z";
            Func<double, string> n = delegate(double v) { return v.ToString("0.##", CultureInfo.InvariantCulture); };
            string d = string.Format(inv,
                n(W), n(H), n(f), n(H - f), n(r), n(f + r),
                "", n(f * 0.55), n(H - f * 0.45), n(r * 0.45), n(f + r * 0.45),
                n(W - f - r), n(W - f - r * 0.45), n(W - f), n(W - f * 0.55));
            return Geometry.Parse(d);
        }

        // bentuk yang sama, diputar agar menempel ke tepi kiri atau kanan layar
        static Geometry ShapeFor(Size s, double radius)
        {
            if (!Layout.V) return FlareGeometry(s.Width, s.Height, radius, Flare);
            Geometry g = FlareGeometry(s.Height, s.Width, radius, Flare).CloneCurrentValue();
            Matrix m = Layout.Side == 1 ? new Matrix(0, 1, -1, 0, s.Width, 0) : new Matrix(0, 1, 1, 0, 0, 0);
            g.Transform = new MatrixTransform(m);
            return g;
        }

        void WrapWithShape(Border b, double radius, out System.Windows.Shapes.Path shape, out System.Windows.Shapes.Path gloss)
        {
            UIElement child = b.Child;
            b.Child = null;
            Grid g = new Grid();
            System.Windows.Shapes.Path p = new System.Windows.Shapes.Path();
            System.Windows.Shapes.Path gl = new System.Windows.Shapes.Path();
            gl.IsHitTestVisible = false;
            // Canvas tidak ikut menentukan ukuran -> bentuk mengikuti isi, bukan sebaliknya
            Canvas layer = new Canvas();
            layer.Children.Add(p);
            layer.Children.Add(gl);
            g.Children.Add(layer);
            g.Children.Add(child);
            g.SizeChanged += delegate(object s, SizeChangedEventArgs e)
            {
                Geometry geo = ShapeFor(e.NewSize, radius);
                p.Data = geo;
                gl.Data = geo;
            };
            b.Child = g;
            shape = p;
            gloss = gl;
        }

        void StyleSurfaces()
        {
            if (!shaped)
            {
                shaped = true;
                foreach (Border b in new Border[] { fullCard, notch })
                {
                    b.Margin = new Thickness(0);
                    b.Padding = new Thickness(0);
                    b.HorizontalAlignment = Layout.Side == 1 ? HorizontalAlignment.Left : Layout.Side == 2 ? HorizontalAlignment.Right : HorizontalAlignment.Center;
                    b.VerticalAlignment = Layout.V ? VerticalAlignment.Center : VerticalAlignment.Bottom;
                    b.RenderTransformOrigin = Layout.Origin;
                    b.RenderTransform = b == notch ? notchShift : cardShift;
                    b.Background = null;
                    b.BorderThickness = new Thickness(0);
                    b.CornerRadius = new CornerRadius(0);
                    b.Effect = null;
                    FrameworkElement c = b.Child as FrameworkElement;
                    if (c != null)
                    {
                        if (Layout.Side == 1) c.Margin = b == notch ? new Thickness(8, 16 + Flare, 7, 18 + Flare) : new Thickness(4, 8 + Flare, 6, 8 + Flare);
                        else if (Layout.Side == 2) c.Margin = b == notch ? new Thickness(7, 16 + Flare, 8, 18 + Flare) : new Thickness(6, 8 + Flare, 4, 8 + Flare);
                        else c.Margin = b == notch ? new Thickness(16 + Flare, 7, 18 + Flare, 8) : new Thickness(8 + Flare, 6, 8 + Flare, 4);
                    }
                }
                FrameworkElement nc = notch.Child as FrameworkElement;
                if (nc != null) notchContentBase = nc.Margin;
                WrapWithShape(fullCard, 20, out fullShape, out fullGloss);
                WrapWithShape(notch, 14, out notchShape, out notchGloss);
            }
            UI.SetTheme(Theme);
            bool light = Theme == "glass2";
            bool glass = Theme == "glass" || light;
            foreach (System.Windows.Shapes.Path p in new System.Windows.Shapes.Path[] { fullShape, notchShape })
            {
                if (light)
                {
                    // Glass 2: kaca putih dominan, garis tepi abu tipis
                    p.Fill = new SolidColorBrush(Color.FromArgb(0x96, 0xF6, 0xF6, 0xF8));
                    p.Stroke = new SolidColorBrush(Color.FromArgb(0x38, 0, 0, 0));
                }
                else
                {
                    p.Fill = new SolidColorBrush(glass ? Color.FromArgb(0x5C, 0x14, 0x14, 0x1C) : Color.FromArgb(0xF4, 0x1B, 0x1B, 0x21));
                    p.Stroke = new SolidColorBrush(Color.FromArgb((byte)(glass ? 0x80 : 0x40), 255, 255, 255));
                }
                p.StrokeThickness = 1;
            }
            foreach (System.Windows.Shapes.Path gl in new System.Windows.Shapes.Path[] { fullGloss, notchGloss })
            {
                LinearGradientBrush g = new LinearGradientBrush();
                g.StartPoint = Layout.Side == 1 ? new Point(1, 0) : new Point(0, 0);                       // kilau dari tepi luar
                g.EndPoint = Layout.Side == 1 ? new Point(0, 0) : Layout.Side == 2 ? new Point(1, 0) : new Point(0, 1);
                g.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(light ? 0x70 : glass ? 0x30 : 0x00), 255, 255, 255), 0));
                g.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.6));
                gl.Fill = g;
            }
        }
        void ApplyBlur()
        {
            if (hwnd == IntPtr.Zero) return;
            AccentPolicy a = new AccentPolicy();
            a.AccentState = 0;      // tanpa blur Windows: kaca digambar sendiri agar benar-benar transparan
            a.AccentFlags = 2;
            a.GradientColor = 0;
            int size = Marshal.SizeOf(typeof(AccentPolicy));
            IntPtr p = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(a, p, false);
                WinCompAttrData d = new WinCompAttrData();
                d.Attribute = 19;                           // WCA_ACCENT_POLICY
                d.Data = p;
                d.SizeOfData = size;
                SetWindowCompositionAttribute(hwnd, ref d);
            }
            catch { }
            finally { Marshal.FreeHGlobal(p); }
            UpdateRegion();
        }

        // bentuk jendela: sudut atas membulat, sisi bawah rata menempel ke layar
        void UpdateRegion()
        {
            if (hwnd == IntPtr.Zero) return;
            SetWindowRgn(hwnd, IntPtr.Zero, true);   // bentuk kini digambar oleh Path, tidak perlu region
            if (hwnd != IntPtr.Zero) return;
            double s = Scale();
            RECT wr;
            if (!GetWindowRect(hwnd, out wr)) return;
            int w = wr.right - wr.left;
            int h = wr.bottom - wr.top;
            if (w <= 0 || h <= 0) return;
            int d = (int)Math.Round((compact ? 14 : 20) * s * 2);
            IntPtr rgn = CreateRoundRectRgn(0, 0, w + 1, h + d + 1, d, d);
            SetWindowRgn(hwnd, rgn, true);
        }

        void BuildNotch()
        {
            notch = new Border();
            notch.Margin = new Thickness(10, 10, 10, 4);
            notch.CornerRadius = new CornerRadius(15);
            notch.Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x12, 0x12, 0x16));
            notch.BorderBrush = UI.Ink(0x40);
            notch.BorderThickness = new Thickness(1);
            notch.Padding = new Thickness(10, 5, 12, 5);
            notch.HorizontalAlignment = HorizontalAlignment.Center;
            notch.VerticalAlignment = VerticalAlignment.Bottom;
            notch.Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.45, Color = Colors.Black };
            notch.Opacity = 0;
            notch.IsHitTestVisible = false;
            StackPanel sp = new StackPanel();
            sp.Orientation = Layout.V ? Orientation.Vertical : Orientation.Horizontal;
            notchIcon.Width = 20;
            notchIcon.Height = 20;
            RenderOptions.SetBitmapScalingMode(notchIcon, BitmapScalingMode.HighQuality);
            notchApps.Orientation = Layout.V ? Orientation.Vertical : Orientation.Horizontal;
            notchApps.HorizontalAlignment = HorizontalAlignment.Center;
            notchApps.VerticalAlignment = VerticalAlignment.Center;
            sp.Children.Add(notchApps);
            Border dot = new Border();
            dot.Width = Layout.V ? 14 : 1;
            dot.Height = Layout.V ? 1 : 14;
            dot.Margin = Layout.V ? new Thickness(0, 8, 0, 8) : new Thickness(10, 0, 10, 0);
            dot.Background = UI.Ink(0x40);
            notchSep = dot;
            notch.Cursor = Cursors.Hand;
            // klik bagian notch yang bukan ikon app = langsung buka dock penuh (tanpa menunggu jeda)
            notch.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.Handled || !compact) return;
                e.Handled = true;
                lastNear = DateTime.Now;
                EndPeek(false);
                SetCompact(false);
            };
            sp.Children.Add(dot);
            notchRing.HorizontalAlignment = HorizontalAlignment.Center;
            notchRing.VerticalAlignment = VerticalAlignment.Center;
            sp.Children.Add(notchRing);
            notch.Child = sp;
        }

        // ----- transisi notch <-> dock penuh (gaya Dynamic Island) -----
        // SATU bentuk latar yang ukurannya berubah mulus dari notch ke dock (atau sebaliknya), digambar ulang
        // tiap frame layar dari waktu yang benar-benar berlalu. Isi (ikon/teks) tidak ikut "ditarik":
        // isi lama memudar cepat, isi baru muncul dengan sedikit membesar, ukurannya tetap proporsional.
        Canvas morphLayer;
        System.Windows.Shapes.Path morphPath, morphGloss;
        int morphGen;
        bool morphing;
        Rect morphRect;
        double morphRadius;

        Rect RectIn(FrameworkElement e)
        {
            Point p = e.TranslatePoint(new Point(0, 0), morphLayer);
            return new Rect(p, new Size(e.ActualWidth, e.ActualHeight));
        }

        static ScaleTransform ScaleOfContent(UIElement e)
        {
            ScaleTransform st = e.RenderTransform as ScaleTransform;
            if (st == null || st.IsFrozen) { st = new ScaleTransform(1, 1); e.RenderTransform = st; }
            e.RenderTransformOrigin = Layout.Origin;
            return st;
        }

        static double Clamp01(double v) { return v < 0 ? 0 : v > 1 ? 1 : v; }

        void SetCompact(bool c)
        {
            if (c == compact) return;
            if (c) ResetPeek();
            compact = c;
            Border show = c ? notch : fullCard;
            Border hide = c ? fullCard : notch;
            show.IsHitTestVisible = true;
            hide.IsHitTestVisible = false;
            Grid sg = show.Child as Grid, hg = hide.Child as Grid;
            bool ready = sg != null && hg != null && sg.Children.Count > 1 && hg.Children.Count > 1 && morphPath != null
                         && show.ActualWidth > 0 && hide.ActualWidth > 0;
            // awal: transparansi isi mengikuti keadaan terakhir (bisa sedang di tengah transisi)
            double sStart = show.Opacity < 0.01 ? 0 : (ready ? sg.Children[1].Opacity : 1);
            double hStart = hide.Opacity < 0.01 ? 0 : (ready ? hg.Children[1].Opacity : 1);
            foreach (Border b in new Border[] { show, hide })
            {
                b.BeginAnimation(UIElement.OpacityProperty, null);
                b.Opacity = 1;
            }
            if (!ready)
            {
                hide.Opacity = 0;
                return;
            }
            UIElement sLayer = sg.Children[0], sContent = sg.Children[1];
            UIElement hLayer = hg.Children[0], hContent = hg.Children[1];
            sLayer.Opacity = 0;                   // latar masing-masing disembunyikan; bentuk transisi yang tampil
            hLayer.Opacity = 0;
            Rect from = morphing ? morphRect : RectIn(hide);
            Rect to = RectIn(show);
            double rFrom = morphing ? morphRadius : (c ? 20 : 14), rTo = c ? 14 : 20;
            morphPath.Fill = fullShape.Fill;
            morphPath.Stroke = fullShape.Stroke;
            morphPath.StrokeThickness = fullShape.StrokeThickness;
            morphGloss.Fill = fullGloss.Fill;
            morphPath.Visibility = Visibility.Visible;
            morphGloss.Visibility = Visibility.Visible;
            ScaleTransform sScale = ScaleOfContent(sContent), hScale = ScaleOfContent(hContent);
            sContent.Opacity = sStart;
            int gen = ++morphGen;
            morphing = true;
            double ms = c ? 320 : 420;
            Stopwatch sw = Stopwatch.StartNew();
            AnimClock clock = new AnimClock();
            EventHandler step = null;
            step = delegate
            {
                if (gen != morphGen) { CompositionTarget.Rendering -= step; return; }
                double t = Clamp01(clock.Tick() / ms);
                double e;
                if (c) e = t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;          // menyusut: ease-in-out
                else { double k = 1.15, u = t - 1; e = 1 + (k + 1) * u * u * u + k * u * u; } // melebar: sedikit memantul
                Rect r = new Rect(from.X + (to.X - from.X) * e, from.Y + (to.Y - from.Y) * e,
                                  Math.Max(1, from.Width + (to.Width - from.Width) * e), Math.Max(1, from.Height + (to.Height - from.Height) * e));
                double rad = rFrom + (rTo - rFrom) * Clamp01(e);
                morphRect = r;
                morphRadius = rad;
                Geometry geo = ShapeFor(r.Size, rad);
                morphPath.Data = geo;
                morphGloss.Data = geo;
                Canvas.SetLeft(morphPath, r.X); Canvas.SetTop(morphPath, r.Y);
                Canvas.SetLeft(morphGloss, r.X); Canvas.SetTop(morphGloss, r.Y);
                double fin = Clamp01((t - 0.25) / 0.75); fin = 1 - (1 - fin) * (1 - fin);     // isi baru muncul setelah bentuk mulai berubah
                double fout = Clamp01(t / 0.35);                                                 // isi lama hilang cepat
                sContent.Opacity = sStart + (1 - sStart) * fin;
                hContent.Opacity = hStart * (1 - fout);
                double ss = 0.92 + 0.08 * fin, hs = 1 - 0.06 * fout;
                sScale.ScaleX = ss; sScale.ScaleY = ss;
                hScale.ScaleX = hs; hScale.ScaleY = hs;
                if (t < 1) return;
                CompositionTarget.Rendering -= step;
                morphing = false;
                sLayer.Opacity = 1;
                sContent.Opacity = 1;
                sScale.ScaleX = 1; sScale.ScaleY = 1;
                hide.Opacity = 0;
                morphPath.Visibility = Visibility.Collapsed;
                morphGloss.Visibility = Visibility.Collapsed;
            };
            CompositionTarget.Rendering += step;
        }
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        struct POINT { public int X, Y; }
        DateTime lastNear = DateTime.Now;

        bool CursorNear()
        {
            if (hwnd == IntPtr.Zero) return false;
            POINT p;
            if (!GetCursorPos(out p)) return false;
            FrameworkElement s = compact ? (FrameworkElement)notch : fullCard;
            if (s == null || s.ActualWidth <= 0) return false;
            Point tl = s.PointToScreen(new Point(0, 0));
            Point br = s.PointToScreen(new Point(s.ActualWidth, s.ActualHeight));
            return p.X >= tl.X - 4 && p.X <= br.X + 4 && p.Y >= tl.Y - 6 && p.Y <= br.Y + 8;
        }

        // ----- 3. menu klik kanan: tutup saat klik di luar menu -----
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);

        bool MenuOpen()
        {
            bool clicked = (GetAsyncKeyState(0x01) & 0x8001) != 0 || (GetAsyncKeyState(0x02) & 0x8001) != 0;
            bool open = false;
            foreach (UIElement c in itemsPanel.Children)
            {
                FrameworkElement fe = c as FrameworkElement;
                if (fe == null || fe.ContextMenu == null || !fe.ContextMenu.IsOpen) continue;
                if (clicked && !fe.ContextMenu.IsMouseOver && !fe.IsMouseOver) fe.ContextMenu.IsOpen = false;
                else open = true;
            }
            return open;
        }

        void CloseMenus()
        {
            foreach (UIElement c in itemsPanel.Children)
            {
                FrameworkElement fe = c as FrameworkElement;
                if (fe != null && fe.ContextMenu != null && fe.ContextMenu.IsOpen) fe.ContextMenu.IsOpen = false;
            }
        }

        // kursor mendekati notch: notch memanjang sedikit lalu terus pelan seperti "loading"; bila kursor
        // bertahan selama PeekDwell baru berubah jadi dock penuh. Kursor yang hanya lewat tidak membuka dock,
        // dan selama jeda app di notch bisa langsung diklik (klik = jeda diulang dari awal).
        const double PeekDwell = 750;
        DateTime peekSince = DateTime.MinValue;
        POINT peekStartAt, peekHoldAt;
        bool peekHold;

        static double Moved(POINT a, POINT b) { return Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)); }

        void HoverPoll()
        {
            if (hiddenForFullscreen) return;
            if (Prefs.DockMode == 2)
            {
                AutoHidePoll(MenuOpen() || (AnyPopupOpen != null && AnyPopupOpen()) || preview.Showing);
                return;
            }
            if (dragArmed || dragging || reOn || reSettling) { lastNear = DateTime.Now; return; }
            bool menu = MenuOpen();
            bool popup = AnyPopupOpen != null && AnyPopupOpen();
            if (preview.Showing && previewFromNotch && compact)     // pratinjau dari notch: notch tetap kecil
            {
                lastNear = DateTime.Now;
                EndPeek(true);
                return;
            }
            if (popup || menu || preview.Showing)                   // dock penuh hanya saat ada interaksi; selain itu notch
            {
                lastNear = DateTime.Now;
                EndPeek(false);
                SetCompact(false);
                return;
            }
            if (CursorNear())
            {
                lastNear = DateTime.Now;
                if (compact)
                {
                    // di atas ikon app notch: pratinjau/klik app, bukan membuka dock (loading hanya di bagian kosong).
                    // Status hanya berubah bila KURSOR yang bergerak: saat notch membesar ikon bisa bergeser ke bawah
                    // kursor yang diam, dan itu tidak boleh membatalkan loading (sebelumnya notch jadi besar-kecil terus).
                    POINT cp;
                    GetCursorPos(out cp);
                    bool overApp = CursorOverNotchApp();
                    if (peekSince == DateTime.MinValue)
                    {
                        if (overApp) return;
                        if (peekHold && Moved(cp, peekHoldAt) < 6) return;   // baru dibatalkan: tunggu kursor bergerak dulu
                        peekHold = false;
                        peekSince = DateTime.Now;
                        peekStartAt = cp;
                        Peek(true);
                        collapseTimer.Interval = TimeSpan.FromMilliseconds(40);   // cek lebih sering selama jeda
                    }
                    else if (overApp && Moved(cp, peekStartAt) >= 6)
                    {
                        EndPeek(true);                              // kursor sengaja pindah ke ikon app
                        peekHold = true;
                        peekHoldAt = cp;
                        return;
                    }
                    if ((DateTime.Now - peekSince).TotalMilliseconds < PeekDwell) return;
                }
                EndPeek(false);
                SetCompact(false);
                return;
            }
            EndPeek(true);                                          // kursor pergi sebelum jeda habis: notch kembali
            peekHold = false;
            if (!Prefs.NotchOn) { SetCompact(false); SetPollMs(350); } // notch dimatikan / mode Fixed: poll lebih jarang
            else if ((DateTime.Now - lastNear).TotalMilliseconds > 700) { SetCompact(true); SetPollMs(220); }
            else SetPollMs(150);
        }

        void EndPeek(bool shrink)
        {
            if (peekSince == DateTime.MinValue) return;
            peekSince = DateTime.MinValue;
            collapseTimer.Interval = TimeSpan.FromMilliseconds(150);
            if (shrink) Peek(false);
        }

        // jarak notch memanjang (menjauh dari tepi layar), 0..1 dianimasikan
        const double PeekGrow = 10;        // menjauh dari tepi layar
        const double PeekWiden = 20;       // ke masing-masing samping
        double peekAmt;
        int peekGen;
        Thickness notchContentBase;

        FrameworkElement NotchContent()
        {
            Grid g = notch.Child as Grid;
            return g != null && g.Children.Count > 1 ? g.Children[1] as FrameworkElement : null;
        }

        void ApplyPeek(double a)
        {
            peekAmt = a;
            FrameworkElement c = NotchContent();
            if (c == null) return;
            Thickness b = notchContentBase;
            double d = PeekGrow * a, w = PeekWiden * a;
            // notch digeser ke pinggir (f = -1..1): pelebaran lebih banyak ke arah tengah layar, sehingga tepi
            // luar tetap di pojok DAN ikon app tidak bergeser (sebelumnya ikon bisa pindah ke bawah kursor)
            double f = Math.Max(-1, Math.Min(1, slideCur));
            double lo = w * (1 + f), hi = w * (1 - f);          // sisi kiri/atas, sisi kanan/bawah
            // isi tetap di tempat; bentuk notch memanjang ke dalam layar dan melebar ke kedua sisi
            if (Layout.Side == 1) c.Margin = new Thickness(b.Left, b.Top + lo, b.Right + d, b.Bottom + hi);
            else if (Layout.Side == 2) c.Margin = new Thickness(b.Left + d, b.Top + lo, b.Right, b.Bottom + hi);
            else c.Margin = new Thickness(b.Left + lo, b.Top + d, b.Right + hi, b.Bottom);
        }

        void Peek(bool on)
        {
            double from = peekAmt, to = on ? 1 : 0;
            if (Math.Abs(from - to) < 0.001) return;
            int gen = ++peekGen;
            // membuka: cepat ke 70% (terasa responsif), lalu pelan sampai penuh tepat saat jeda habis
            double ms = on ? PeekDwell : 150, quick = 160 / PeekDwell;
            AnimClock clock = new AnimClock();
            EventHandler step = null;
            step = delegate
            {
                if (gen != peekGen) { CompositionTarget.Rendering -= step; return; }
                double k = Clamp01(clock.Tick() / ms);
                double e;
                if (!on) e = 1 - Math.Pow(1 - k, 3);
                else if (k < quick) { double u = k / quick; e = 0.7 * (1 - (1 - u) * (1 - u)); }
                else e = 0.7 + 0.3 * (k - quick) / (1 - quick);
                ApplyPeek(from + (to - from) * e);
                if (k >= 1) CompositionTarget.Rendering -= step;
            };
            CompositionTarget.Rendering += step;
        }

        // langsung ke ukuran normal (tanpa animasi): dipakai sebelum dock kembali menjadi notch
        void ResetPeek()
        {
            ++peekGen;
            if (peekAmt != 0) { ApplyPeek(0); notch.UpdateLayout(); }
        }
        static ImageSource IconOf(DockItem it)
        {
            ImageSource src = null;
            if (it.Lnk != null) src = Icons.For(it.Lnk);
            if (src == null && it.Aumid != null) src = Icons.FromShell("shell:AppsFolder\\" + it.Aumid);
            if (src == null && it.Exe != null) src = Icons.FromPath(it.Exe);
            if (src == null && it.IconWin != IntPtr.Zero) src = Icons.FromWindow(it.IconWin);
            return src;
        }

        // efek membesar seperti Dock Mac: dihitung per frame (60 fps)
        double magX = double.NaN;
        bool magLoop;

        void Magnify(double x)
        {
            magX = x;
            if (!magLoop)
            {
                magLoop = true;
                CompositionTarget.Rendering += MagStep;
            }
        }

        void MagStep(object sender, EventArgs e)
        {
            bool moving = false;
            int mag = Prefs.Magnify;                                  // 0 mati, 1 halus, 2 kuat
            double peak = mag == 0 ? 0 : mag == 1 ? 0.22 : 0.5, sigma = mag == 1 ? 34 : 28;
            foreach (UIElement c in itemsPanel.Children)
            {
                FrameworkElement fe = c as FrameworkElement;
                if (fe == null) continue;
                ScaleTransform st = fe.Tag as ScaleTransform;
                if (st == null) continue;
                double target = 1;
                if (!double.IsNaN(magX) && peak > 0)
                {
                    double cx = Layout.V ? fe.TranslatePoint(new Point(0, fe.ActualHeight / 2), itemsPanel).Y : fe.TranslatePoint(new Point(fe.ActualWidth / 2, 0), itemsPanel).X;
                    // kurva lonceng yang lebih tajam: ikon di bawah kursor ~1.5x, tetangga ~1.2x, dua ikon jauhnya hampir normal
                    double d = Math.Abs(magX - cx);
                    target = 1 + peak * Math.Exp(-(d * d) / (2 * sigma * sigma));
                }
                double cur = st.ScaleX;
                double nv = cur + (target - cur) * 0.22;
                if (Math.Abs(target - nv) < 0.002) nv = target; else moving = true;
                st.ScaleX = nv;
                st.ScaleY = nv;
                Panel.SetZIndex(fe, fe == reTile && (reOn || reSettling) ? 1000 : (int)(nv * 100));   // ikon yang diseret di atas
            }
            if (!moving)
            {
                CompositionTarget.Rendering -= MagStep;
                magLoop = false;
            }
        }
        // ----- elemen -----
        FrameworkElement MakeSep()
        {
            Border b = new Border();
            b.Width = Layout.V ? 28 : 1;
            b.Height = Layout.V ? 1 : 28;
            b.Margin = Layout.V ? new Thickness(0, 4, 0, 4) : new Thickness(4, 0, 4, 0);
            b.Background = UI.Ink(0x40);
            return b;
        }

        Border NewTile() { return NewTile(true); }

        Border NewTile(bool hover)
        {
            Border t = new Border();
            t.MinWidth = Layout.V ? 46 : 38;
            t.Height = Layout.V ? 38 : 50;
            t.Margin = Layout.V ? new Thickness(0, 1, 0, 1) : new Thickness(1, 0, 1, 0);
            t.CornerRadius = new CornerRadius(12);
            t.Background = Brushes.Transparent;
            if (hover)
            {
                t.Cursor = Cursors.Hand;
                UI.Hover(t, 0x30);
            }
            return t;
        }
        Border GlyphTile(string glyph, double size, string tip, Action click)
        {
            Border t = NewTile();
            t.Child = UI.Glyph(glyph, size);
            UI.Tip(t, tip);
            t.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; click(); };
            return t;
        }

        readonly Border updateDot = new Border();
        public void SetUpdateDot(bool on) { updateDot.Visibility = on ? Visibility.Visible : Visibility.Collapsed; }

        System.Windows.Shapes.Path startLogo;
        TranslateTransform[] startSquares;

        // d > 0: tiap kotak bergeser menjauhi pusat (merenggang), d < 0: mendekat (merapat)
        void SpreadStart(double d, int ms, bool bounce)
        {
            if (startSquares == null) return;
            IEasingFunction ease = bounce ? (IEasingFunction)new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.7 }
                                          : new CubicEase { EasingMode = EasingMode.EaseOut };
            for (int i = 0; i < 4; i++)
            {
                double sx = i % 2 == 0 ? -1 : 1, sy = i / 2 == 0 ? -1 : 1;
                startSquares[i].BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(sx * d, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
                startSquares[i].BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(sy * d, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
            }
        }

        // warna logo Start mengikuti tema: biru terang bercahaya di kaca gelap / Dark,
        // biru pekat (kontras tinggi) di Glass 2 yang putih
        void StyleStartIcon()
        {
            if (startLogo == null) return;
            bool light = Theme == "glass2";
            Color a = light ? Color.FromRgb(0x1F, 0x8F, 0xFF) : Color.FromRgb(0x8F, 0xE3, 0xFF);
            Color b = light ? Color.FromRgb(0x08, 0x4B, 0xD1) : Color.FromRgb(0x3B, 0x86, 0xFF);
            LinearGradientBrush g = new LinearGradientBrush(a, b, new Point(0, 0), new Point(1, 1));
            g.Freeze();
            startLogo.Fill = g;
            startLogo.Effect = light
                ? new DropShadowEffect { BlurRadius = 4, ShadowDepth = 1, Direction = 270, Opacity = 0.22, Color = Color.FromRgb(0x08, 0x2A, 0x70) }
                : new DropShadowEffect { BlurRadius = 9, ShadowDepth = 0, Opacity = 0.45, Color = b };
            updateDot.Background = new SolidColorBrush(light ? Color.FromRgb(0xFF, 0x7A, 0x1A) : Color.FromRgb(0xFF, 0xA3, 0x3A));
            updateDot.BorderBrush = new SolidColorBrush(light ? Color.FromRgb(0xF7, 0xF8, 0xFB) : Color.FromRgb(0x14, 0x14, 0x1C));
        }

        FrameworkElement MakeStart()
        {
            Border t = NewTile();
            // logo Start: 4 kotak membulat dalam SATU bentuk, diisi satu gradien yang mengalir melintasi keempatnya
            const double sq = 9.6, gapSq = 2.8, far = sq + gapSq;
            GeometryGroup logo = new GeometryGroup();
            startSquares = new TranslateTransform[4];
            for (int i = 0; i < 4; i++)
            {
                TranslateTransform tt = new TranslateTransform();
                startSquares[i] = tt;
                RectangleGeometry r = new RectangleGeometry(new Rect((i % 2) * far, (i / 2) * far, sq, sq), 2.8, 2.8);
                r.Transform = tt;
                logo.Children.Add(r);
            }
            startLogo = new System.Windows.Shapes.Path();
            startLogo.Data = logo;
            startLogo.Width = 2 * sq + gapSq;
            startLogo.Height = 2 * sq + gapSq;
            startLogo.HorizontalAlignment = HorizontalAlignment.Center;
            startLogo.VerticalAlignment = VerticalAlignment.Center;
            startLogo.SnapsToDevicePixels = false;
            // hover: kotak sedikit merenggang. tekan: merapat. lepas: kembali merenggang dengan pantulan kecil
            t.MouseEnter += delegate { SpreadStart(0.9, 220, false); };
            t.MouseLeave += delegate { SpreadStart(0, 260, false); };
            t.PreviewMouseLeftButtonDown += delegate { SpreadStart(-0.8, 90, false); };
            t.PreviewMouseLeftButtonUp += delegate { SpreadStart(t.IsMouseOver ? 0.9 : 0, 320, true); };
            Grid sg = new Grid();
            sg.Children.Add(startLogo);
            updateDot.Width = 8;
            updateDot.Height = 8;
            updateDot.CornerRadius = new CornerRadius(4);
            updateDot.BorderThickness = new Thickness(1.5);
            updateDot.HorizontalAlignment = HorizontalAlignment.Right;
            updateDot.VerticalAlignment = VerticalAlignment.Top;
            updateDot.Margin = Layout.V ? new Thickness(0, 4, 9, 0) : new Thickness(0, 10, 5, 0);
            updateDot.Visibility = Visibility.Collapsed;
            updateDot.IsHitTestVisible = false;
            sg.Children.Add(updateDot);
            t.Child = sg;
            UI.Tip(t, "Start  ·  right-click for SlideDock options");
            AttachDockMenu(t);
            t.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; if (OnToggle != null) OnToggle(); };
            return t;
        }

        FrameworkElement MakeBin()
        {
            Border t = NewTile();
            binImage.Width = 30;
            binImage.Height = 30;
            RenderOptions.SetBitmapScalingMode(binImage, BitmapScalingMode.HighQuality);
            t.Child = binImage;
            UI.Tip(t, "Recycle Bin");
            t.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; Launcher.Open("shell:RecycleBinFolder"); };
            ContextMenu cm = new ContextMenu();
            MenuItem open = new MenuItem();
            open.Header = "Open";
            open.Click += delegate { Launcher.Open("shell:RecycleBinFolder"); };
            MenuItem empty = new MenuItem();
            empty.Header = "Empty Recycle Bin...";
            empty.Click += delegate { Native.SHEmptyRecycleBin(IntPtr.Zero, null, 0); };
            cm.Items.Add(open);
            cm.Items.Add(empty);
            t.ContextMenu = cm;
            UpdateBin();
            return t;
        }

        // Wi-Fi, volume, baterai: masing-masing punya sorot, tooltip satu nama, dan pengaturannya sendiri saat diklik
        FrameworkElement MakeStatus()
        {
            statusTile = NewTile(false);
            StackPanel sp = new StackPanel();
            sp.Orientation = Layout.V ? Orientation.Vertical : Orientation.Horizontal;
            sp.VerticalAlignment = VerticalAlignment.Center;
            sp.HorizontalAlignment = HorizontalAlignment.Center;
            if (Layout.V)
            {
                statusTile.Height = double.NaN;
                statusTile.Padding = new Thickness(0, 4, 0, 4);
            }
            else statusTile.Padding = new Thickness(2, 0, 2, 0);
            netGlyph.Width = 20;
            netGlyph.TextAlignment = TextAlignment.Center;
            volGlyph.Width = 20;
            volGlyph.TextAlignment = TextAlignment.Center;
            netTile = StatusPart(netGlyph, "wifi", netTip);
            volTile = StatusPart(volGlyph, "sound", volTip);
            batTile = StatusPart(batRing, "battery", batTip);
            netTile.ToolTipOpening += delegate { RefreshSsid(); };
            // scroll di ikon volume = naik/turun 2% per langkah, seperti tray Windows
            volTile.MouseWheel += delegate(object s, MouseWheelEventArgs e)
            {
                e.Handled = true;
                double v = SysInfo.Volume();
                if (v < 0) return;
                v = Math.Round((v + e.Delta / 120.0 * 0.02) * 50) / 50;
                SysInfo.SetVolume(Math.Max(0, Math.Min(1, v)));
                UpdateVolume();
            };
            sp.Children.Add(netTile);
            sp.Children.Add(volTile);
            sp.Children.Add(batTile);
            statusTile.Child = sp;
            // celah di antara ikon tidak membuka Start
            statusTile.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; };
            return statusTile;
        }

        Border StatusPart(FrameworkElement content, string mode, TextBlock tip)
        {
            Border b = new Border();
            b.CornerRadius = new CornerRadius(10);
            b.Background = Brushes.Transparent;
            b.Cursor = Cursors.Hand;
            if (Layout.V)
            {
                b.Width = 38;
                b.MinHeight = 30;
                b.Padding = new Thickness(0, 4, 0, 4);
                b.Margin = new Thickness(0, 1, 0, 1);
            }
            else
            {
                b.Height = 38;
                b.MinWidth = 30;
                b.Padding = new Thickness(4, 0, 4, 0);
                b.Margin = new Thickness(1, 0, 1, 0);
            }
            UI.Hover(b, 0x30);
            content.HorizontalAlignment = HorizontalAlignment.Center;
            content.VerticalAlignment = VerticalAlignment.Center;
            b.Child = content;
            UI.Tip(b, tip);
            b.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; if (OnQuick != null) OnQuick(mode); };
            return b;
        }

        // tengah ikon status (koordinat layar) agar popup muncul tepat di atasnya
        public Point StatusCenter(string mode)
        {
            Border t = mode == "wifi" ? netTile : mode == "sound" ? volTile : mode == "battery" ? batTile : statusTile;
            if (t == null || t.ActualWidth <= 0) t = statusTile;
            return CenterOnScreen(t);
        }

        // tengah elemen dock dalam koordinat layar (DIP), sudah termasuk skala & geser dock
        Point CenterOnScreen(FrameworkElement e)
        {
            Point p = e.TranslatePoint(new Point(e.ActualWidth / 2, e.ActualHeight / 2), this);
            return new Point(Left + p.X - hideShift.X, Top + p.Y - hideShift.Y);
        }

        public Point ClockCenter() { return CenterOnScreen(clockTile); }
        public Point SysCenter() { return CenterOnScreen(sysTile); }

        // kotak dock penuh di layar (DIP): patokan posisi popup
        public Rect SurfaceRect()
        {
            if (fullCard == null || fullCard.ActualWidth <= 0) return Rect.Empty;
            Point a = fullCard.TranslatePoint(new Point(0, 0), this);
            Point b = fullCard.TranslatePoint(new Point(fullCard.ActualWidth, fullCard.ActualHeight), this);
            Vector h = new Vector(hideShift.X, hideShift.Y);
            return new Rect(new Point(Left + a.X, Top + a.Y) - h, new Point(Left + b.X, Top + b.Y) - h);
        }
        Border trayTile;
        readonly PreviewWindow preview = new PreviewWindow();
        readonly DispatcherTimer previewTimer = new DispatcherTimer();
        DockItem pendingItem;
        FrameworkElement pendingTile;
        bool previewFromNotch;
        FrameworkElement dragHoverEl;

        // ikon app (dock penuh atau notch) di titik p (koordinat jendela)
        FrameworkElement AppAt(Point p)
        {
            Panel panel = compact ? (Panel)notchApps : itemsPanel;
            foreach (UIElement c in panel.Children)
            {
                FrameworkElement fe = c as FrameworkElement;
                if (fe == null || !(fe.DataContext is DockItem) || !fe.IsVisible) continue;
                Point o = fe.TranslatePoint(new Point(0, 0), this);
                Point b = fe.TranslatePoint(new Point(fe.ActualWidth, fe.ActualHeight), this);
                if (new Rect(o, b).Contains(p)) return fe;
            }
            return null;
        }

        bool CursorOverNotchApp()
        {
            POINT c;
            if (!compact || hwnd == IntPtr.Zero || !GetCursorPos(out c)) return false;
            try { return AppAt(PointFromScreen(new Point(c.X, c.Y))) != null; }
            catch { return false; }
        }

        // file diseret dari Explorer ke atas ikon app: tampilkan pratinjau jendelanya (tanpa membuka dock)
        void DragHover(DragEventArgs e)
        {
            FrameworkElement el = AppAt(e.GetPosition(this));
            if (el == null)
            {
                if (dragHoverEl != null) { dragHoverEl = null; previewTimer.Stop(); }
                return;                                   // area lain: perilaku lama (lepas = sematkan ke dock)
            }
            e.Effects = DragDropEffects.None;             // ikon app bukan tempat menjatuhkan file
            e.Handled = true;
            if (el == dragHoverEl) return;
            dragHoverEl = el;
            DockItem it = el.DataContext as DockItem;
            if (it == null || it.Wins.Count == 0) { previewTimer.Stop(); return; }
            pendingItem = it;
            pendingTile = el;
            if (preview.Showing) ShowPreview(); else { previewTimer.Stop(); previewTimer.Start(); }
        }

        static string ItemKey(DockItem it) { return (it.Lnk ?? "") + "|" + (it.Key ?? ""); }

        void ShowPreview()
        {
            previewTimer.Stop();
            if (!Prefs.Previews) return;                  // pratinjau jendela dimatikan di Dock settings
            DockItem it = pendingItem;
            FrameworkElement t = pendingTile;
            if (it == null || t == null || it.Wins.Count == 0 || !t.IsVisible) return;
            bool fromNotch = notch.IsAncestorOf(t);
            if (fromNotch != compact) return;             // notch sudah berubah jadi dock (atau sebaliknya)
            FrameworkElement surface = fromNotch ? (FrameworkElement)notch : fullCard;
            Point tl = t.PointToScreen(new Point(0, 0));
            Point br = t.PointToScreen(new Point(t.ActualWidth, t.ActualHeight));
            Point mid = t.TranslatePoint(new Point(t.ActualWidth / 2, t.ActualHeight / 2), this);
            preview.Scr = ScreenDip;
            preview.ScrScale = Scale();
            preview.CenterY = Top + mid.Y;
            Point sl = surface.TranslatePoint(new Point(0, 0), this);
            Point sr = surface.TranslatePoint(new Point(surface.ActualWidth, 0), this);
            preview.SideX = Layout.Side == 1 ? Left + sr.X : Left + sl.X;
            previewFromNotch = fromNotch;
            preview.ShowFor(ItemKey(it), new List<IntPtr>(it.Wins), IconOf(it), new Rect(tl, br), Left + mid.X, Top + sl.Y);
        }

        public Func<List<KeyValuePair<string, Action>>> MenuProvider;

        void AttachDockMenu(FrameworkElement el)
        {
            ContextMenu cm = new ContextMenu();
            cm.Items.Add(new MenuItem { Header = "SlideDock" });   // isi awal: WPF tidak membuka menu yang kosong
            el.ContextMenu = cm;
            el.ContextMenuOpening += delegate(object s, ContextMenuEventArgs e)
            {
                cm.Items.Clear();
                if (MenuProvider == null) return;
                foreach (KeyValuePair<string, Action> kv in MenuProvider())
                {
                    if (kv.Key == null)
                    {
                        Border line = new Border();
                        line.Height = 1;
                        line.Margin = new Thickness(10, 4, 10, 4);
                        line.Background = UI.Ink(0x30);
                        line.IsHitTestVisible = false;
                        cm.Items.Add(line);
                        continue;
                    }
                    MenuItem mi = new MenuItem();
                    mi.Header = kv.Key;
                    Action a = kv.Value;
                    mi.Click += delegate { a(); };
                    cm.Items.Add(mi);
                }
            };
        }

        public double TrayLeft()
        {
            if (trayTile == null) return Left + ActualWidth / 2;          // tile tray tidak lagi dipasang di dock
            Point p = trayTile.TranslatePoint(new Point(0, 0), this);
            return Left + p.X;
        }

        public double ClockRight()
        {
            Point p = clockTile.TranslatePoint(new Point(clockTile.ActualWidth, 0), this);
            return Left + p.X;
        }

        FrameworkElement MakeSysMon()
        {
            Border t = NewTile();
            sysTile = t;
            t.Padding = new Thickness(8, 0, 8, 0);
            if (Layout.V) { t.Height = double.NaN; t.Padding = new Thickness(2, 6, 2, 6); }
            StackPanel sp = new StackPanel();
            sp.VerticalAlignment = VerticalAlignment.Center;
            sysCpuText.Foreground = UI.Fg;
            sysCpuText.FontSize = Layout.V ? 10.5 : 11.5;
            sysCpuText.FontWeight = FontWeights.SemiBold;
            sysCpuText.FontFamily = UI.Text;
            sysCpuText.TextAlignment = TextAlignment.Center;
            sysCpuText.Text = Layout.V ? "0%" : "CPU 0%";
            sysRamText.Foreground = UI.Ink(0xB0);
            sysRamText.FontSize = Layout.V ? 9.5 : 10.5;
            sysRamText.FontFamily = UI.Text;
            sysRamText.TextAlignment = TextAlignment.Center;
            sysRamText.Text = Layout.V ? "0%" : "RAM 0%";
            sp.Children.Add(sysCpuText);
            sp.Children.Add(sysRamText);
            t.Child = sp;
            sysTip.Text = "System Monitor";
            UI.Tip(t, sysTip);
            t.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; if (OnSysMon != null) OnSysMon(); };
            return t;
        }

        void UpdateSysMon()
        {
            if (sysTile == null || !Prefs.Shows("sys")) return;
            SysPerf.SampleGlobal();
            string c = Layout.V ? (SysPerf.LastCpuPct + "%") : ("CPU " + SysPerf.LastCpuPct + "%");
            string r = Layout.V ? (SysPerf.LastRamPct + "%") : ("RAM " + SysPerf.LastRamPct + "%");
            if (sysCpuText.Text != c) sysCpuText.Text = c;
            if (sysRamText.Text != r) sysRamText.Text = r;
            string tPart = SysPerf.LastTempC > 0
                ? ("  \u00B7  Temp " + ((int)Math.Round(SysPerf.LastTempC)) + "\u00B0C (Peak " + ((int)Math.Round(SysPerf.PeakTempC > 0 ? SysPerf.PeakTempC : SysPerf.LastTempC)) + "\u00B0C)")
                : "";
            sysTip.Text = "System Monitor  \u00B7  CPU " + SysPerf.LastCpuPct + "%" + tPart + "  \u00B7  RAM " + SysPerf.LastRamPct + "% (" +
                SysPerf.LastRamUsedGb.ToString("0.0", CultureInfo.InvariantCulture) + " / " +
                SysPerf.LastRamTotalGb.ToString("0.0", CultureInfo.InvariantCulture) + " GB)";
        }

        FrameworkElement MakeClock()
        {
            Border t = NewTile();
            clockTile = t;
            t.Padding = new Thickness(8, 0, 8, 0);
            if (Layout.V) { t.Height = double.NaN; t.Padding = new Thickness(2, 8, 2, 8); clockDate.FontSize = 9.5; }
            StackPanel clock = new StackPanel();
            clock.VerticalAlignment = VerticalAlignment.Center;
            clockTime.Foreground = UI.Fg;
            clockTime.FontSize = 13.5;
            clockTime.FontWeight = FontWeights.SemiBold;
            clockTime.FontFamily = UI.Text;
            clockTime.TextAlignment = TextAlignment.Center;
            clockDate.Foreground = UI.Ink(0xB0);
            clockDate.FontSize = 10.5;
            clockDate.FontFamily = UI.Text;
            clockDate.TextAlignment = TextAlignment.Center;
            clock.Children.Add(clockTime);
            clock.Children.Add(clockDate);
            t.Child = clock;
            UI.Tip(t, "Calendar");
            t.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; if (OnClock != null) OnClock(); };
            return t;
        }

        void UpdateBin()
        {
            ImageSource s = Icons.RecycleBin();
            if (s != null) binImage.Source = s;
        }

        // ----- status: internet, volume, baterai -----
        static string NetKind()
        {
            bool eth = false;
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    string d = (ni.Description + " " + ni.Name).ToLowerInvariant();
                    if (d.Contains("virtual") || d.Contains("hyper-v") || d.Contains("vmware") || d.Contains("loopback")
                        || d.Contains("wsl") || d.Contains("vethernet") || d.Contains("bluetooth")) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) return "wifi";
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet) eth = true;
                }
            }
            catch { }
            return eth ? "eth" : "none";
        }

        bool? lastHasBat;
        void UpdateStatus()
        {
            string kind = NetKind();
            if (kind != "wifi") ssidCache = null;
            else if (netKind != "wifi") ssidCache = null;     // baru tersambung: nama jaringan dibaca ulang
            netKind = kind;
            netGlyph.Text = kind == "eth" ? "" : "";
            netGlyph.Opacity = kind == "none" ? 0.35 : 1;
            UpdateNetTip();

            WF.PowerStatus ps = WF.SystemInformation.PowerStatus;
            bool hasBat = (ps.BatteryChargeStatus & WF.BatteryChargeStatus.NoSystemBattery) == 0 && ps.BatteryLifePercent <= 1.0f;
            if (lastHasBat != hasBat) { lastHasBat = hasBat; ApplyContents(); }   // hanya perbarui visibilitas bila status baterai berubah
            if (hasBat)
            {
                int pct = (int)Math.Round(ps.BatteryLifePercent * 100);
                bool charging = ps.PowerLineStatus == WF.PowerLineStatus.Online;
                batRing.Set(pct, charging);
                notchRing.Set(pct, charging);
                batTip.Text = "Battery " + pct + "%" + (charging ? (pct >= 100 ? " · fully charged" : " · charging") : "");
            }
            UpdateVolume();
        }

        void UpdateNetTip()
        {
            netTip.Text = netKind == "wifi" ? "Wi-Fi" + (string.IsNullOrEmpty(ssidCache) ? "" : " · " + ssidCache)
                        : netKind == "eth" ? "Ethernet" : "Not connected";
        }

        // nama Wi-Fi dibaca lewat netsh (lambat): di latar belakang, saat tooltip mulai tampil
        void RefreshSsid()
        {
            if (ssidBusy || netKind != "wifi") return;
            ssidBusy = true;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string s = SysInfo.Ssid();
                Dispatcher.BeginInvoke(new Action(delegate { ssidBusy = false; ssidCache = s; UpdateNetTip(); }));
            });
        }

        // ikon volume mengikuti level & mute
        void UpdateVolume()
        {
            double v = SysInfo.Volume();
            if (v < 0) { volGlyph.Text = ""; volTip.Text = "Volume"; return; }
            bool m = SysInfo.Muted();
            int p = (int)Math.Round(v * 100);
            volGlyph.Text = m ? "" : p == 0 ? "" : p < 34 ? "" : p < 67 ? "" : "";
            volTip.Text = m ? "Muted" : "Volume " + p + "%";
        }

        // ----- app pin + berjalan -----
        FrameworkElement MakeItem(DockItem it)
        {
            Border t = NewTile();
            if (Layout.V) { t.Width = 46; t.Height = 38; }
            else { t.Width = 38; }
            t.Margin = new Thickness(0);
            t.MouseEnter += delegate { t.Background = Brushes.Transparent; };   // tanpa kotak abu-abu, cukup efek membesar
            // hover sebentar di app yang berjalan = tampilkan preview semua jendelanya
            t.MouseEnter += delegate
            {
                if (it.Wins.Count == 0) return;
                pendingItem = it;
                pendingTile = t;
                if (preview.Showing) ShowPreview();
                else { previewTimer.Stop(); previewTimer.Start(); }
            };
            t.MouseLeave += delegate { previewTimer.Stop(); };
            t.PreviewMouseDown += delegate { previewTimer.Stop(); preview.HidePreview(); };
            t.DataContext = it;
            Grid g = new Grid();
            Image img = new Image();
            img.Width = 30;
            img.Height = 30;
            img.Margin = Layout.Side == 1 ? new Thickness(4, 0, 0, 0) : Layout.Side == 2 ? new Thickness(0, 0, 4, 0) : new Thickness(0, 0, 0, 4);
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            ImageSource src = null;

            if (it.Lnk != null) src = Icons.For(it.Lnk);
            if (src == null && it.Aumid != null) src = Icons.FromShell("shell:AppsFolder\\" + it.Aumid);
            if (src == null && it.Exe != null) src = Icons.FromPath(it.Exe);
            if (src == null && it.IconWin != IntPtr.Zero) src = Icons.FromWindow(it.IconWin);
            img.Source = src;
            ScaleTransform zoom = new ScaleTransform(1, 1);
            img.RenderTransformOrigin = Layout.Origin;
            img.RenderTransform = zoom;
            t.Tag = zoom;
            g.Children.Add(img);

            int ind = Prefs.Indicator;                         // 0 garis, 1 titik, 2 tidak ada
            if (it.Wins.Count > 0 && ind != 2)
            {
                // garis: app aktif bergaris panjang. titik: semua sama kecil, app aktif berwarna biru
                double len = ind == 1 ? 5 : it.Active ? 16 : 5, thick = ind == 1 ? 5 : 3.5;
                Border dot = new Border();
                dot.Height = thick;
                dot.Width = len;
                dot.CornerRadius = new CornerRadius(thick / 2);
                dot.Background = it.Active ? (Brush)new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF)) : UI.Ink(0xB0);
                dot.VerticalAlignment = VerticalAlignment.Bottom;
                dot.HorizontalAlignment = HorizontalAlignment.Center;
                dot.Margin = new Thickness(0, 0, 0, 1);
                if (Layout.V)
                {
                    // titik penanda di sisi yang menempel ke tepi layar
                    dot.Width = thick;
                    dot.Height = len;
                    dot.VerticalAlignment = VerticalAlignment.Center;
                    dot.HorizontalAlignment = Layout.Side == 1 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                    dot.Margin = Layout.Side == 1 ? new Thickness(1, 0, 0, 0) : new Thickness(0, 0, 1, 0);
                }
                g.Children.Add(dot);
            }
            t.Child = g;
            UI.Tip(t, it.Name);
            t.RenderTransform = new TranslateTransform();      // dipakai saat ikon pin diurutkan ulang
            t.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { e.Handled = true; Activate(it); };
            HookMiddleClick(t, it);
            if (it.Pinned)
            {
                t.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e) { ReorderPress(t, e); };
                t.PreviewMouseMove += delegate(object s, MouseEventArgs e) { ReorderMove(t, e); };
                t.PreviewMouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e) { if (ReorderRelease(t)) e.Handled = true; };
                t.LostMouseCapture += delegate { if (reOn && reTile == t) ReorderRelease(t); };
                t.ContextMenuOpening += delegate(object s, ContextMenuEventArgs e) { if (reOn || reSettling) e.Handled = true; };
            }

            ContextMenu cm = new ContextMenu();
            if (it.Lnk != null)
            {
                MenuItem op = new MenuItem();
                op.Header = it.Wins.Count > 0 ? "Open new window" : "Open";
                op.Click += delegate { Launcher.Open(it.Lnk); };
                cm.Items.Add(op);
            }
            if (it.Wins.Count > 0)
            {
                MenuItem cl = new MenuItem();
                cl.Header = it.Wins.Count > 1 ? "Close all windows" : "Close window";
                cl.Click += delegate { foreach (IntPtr w in it.Wins) Native.PostMessage(w, 0x10, IntPtr.Zero, IntPtr.Zero); };
                cm.Items.Add(cl);
            }
            if (it.Pinned)
            {
                MenuItem un = new MenuItem();
                un.Header = "Unpin from dock";
                un.Click += delegate { PinStore.Remove(it.Lnk); signature = ""; UpdateItems(); };
                cm.Items.Add(un);
            }
            else if (it.Aumid != null || it.Exe != null)
            {
                MenuItem pn = new MenuItem();
                pn.Header = "Pin to dock";
                string pinTarget = it.Aumid != null ? "shell:AppsFolder\\" + it.Aumid : it.Exe;
                pn.Click += delegate { PinStore.Add(pinTarget, it.Name); signature = ""; UpdateItems(); };
                cm.Items.Add(pn);
            }
            t.ContextMenu = cm;
            return t;
        }

        // ----- urutkan ikon pin: tekan lalu geser kiri-kanan (atas-bawah di dock samping) -----
        // Ikon yang diseret mengikuti kursor, ikon pin lain bergeser memberi tempat. Semua gerakan dihitung
        // tiap frame layar (CompositionTarget.Rendering, 60 fps) dari waktu yang berlalu, jadi tetap halus.
        // Saat dilepas ikon meluncur ke tempatnya, lalu urutan disimpan ke pins.txt.
        Border reTile;                       // ikon pin yang ditekan / diseret
        FrameworkElement[] rePins;           // semua ikon pin saat mulai seret (urutan lama)
        double[] reSlots;                    // posisi awal tiap ikon pin di sepanjang dock
        bool rePressed, reOn, reSettling, reLoop;
        Point reDown;
        int reFrom, reTo;
        double reGrab, reCursor;
        readonly Stopwatch reWatch = new Stopwatch();
        const double ReLift = 4;             // ikon yang diseret sedikit terangkat dari tepi layar

        static double Along(Point p) { return Layout.V ? p.Y : p.X; }

        void ReorderPress(Border t, MouseButtonEventArgs e)
        {
            if (reSettling) FinishReorder();
            rePressed = e.ClickCount == 1 && !compact;
            reTile = t;
            reDown = e.GetPosition(itemsPanel);
        }

        void ReorderMove(Border t, MouseEventArgs e)
        {
            if (!rePressed || reTile != t) return;
            if (e.LeftButton != MouseButtonState.Pressed) { if (reOn) ReorderRelease(t); rePressed = false; return; }
            double a = Along(e.GetPosition(itemsPanel));
            if (!reOn)
            {
                if (Math.Abs(a - Along(reDown)) < 6) return;      // ambang kecil: klik biasa tetap membuka app
                if (!StartReorder(t)) { rePressed = false; return; }
            }
            reCursor = a;
            UpdateReorderTarget();
            StartReorderLoop();
        }

        bool StartReorder(Border t)
        {
            List<FrameworkElement> pins = new List<FrameworkElement>();
            foreach (UIElement c in itemsPanel.Children)
            {
                FrameworkElement fe = c as FrameworkElement;
                DockItem it = fe == null ? null : fe.DataContext as DockItem;
                if (it != null && it.Pinned && fe.RenderTransform is TranslateTransform) pins.Add(fe);
            }
            int idx = pins.IndexOf(t);
            if (idx < 0 || pins.Count < 2) return false;
            rePins = pins.ToArray();
            reSlots = new double[rePins.Length];
            for (int i = 0; i < rePins.Length; i++)
            {
                Vector v = VisualTreeHelper.GetOffset(rePins[i]);           // posisi tata letak, tanpa geseran
                reSlots[i] = Layout.V ? v.Y : v.X;
            }
            reFrom = reTo = idx;
            reGrab = Along(reDown);
            reOn = true;
            t.CaptureMouse();
            previewTimer.Stop();
            preview.HidePreview();
            CloseMenus();
            foreach (FrameworkElement fe in rePins)
            {
                ToolTip tt = fe.ToolTip as ToolTip;
                if (tt != null) tt.IsOpen = false;
                ToolTipService.SetIsEnabled(fe, false);
            }
            Panel.SetZIndex(t, 1000);
            return true;
        }

        // posisi ikon yang diseret (dibatasi di antara ikon pin pertama & terakhir) dan slot tujuannya
        double ReorderOffset()
        {
            int n = reSlots.Length;
            double lo = reSlots[0] - reSlots[reFrom], hi = reSlots[n - 1] - reSlots[reFrom];
            return Math.Max(lo, Math.Min(hi, reCursor - reGrab));
        }

        void UpdateReorderTarget()
        {
            double c = reSlots[reFrom] + ReorderOffset();
            int best = reFrom;
            for (int i = 0; i < reSlots.Length; i++)
                if (Math.Abs(reSlots[i] - c) < Math.Abs(reSlots[best] - c)) best = i;
            reTo = best;
        }

        // geseran tujuan ikon pin ke-i di sepanjang dock
        double ReorderShift(int i)
        {
            if (i == reFrom) return reOn ? ReorderOffset() : reSlots[reTo] - reSlots[reFrom];
            if (reFrom < reTo && i > reFrom && i <= reTo) return reSlots[i - 1] - reSlots[i];
            if (reTo < reFrom && i >= reTo && i < reFrom) return reSlots[i + 1] - reSlots[i];
            return 0;
        }

        void StartReorderLoop()
        {
            if (reLoop) return;
            reLoop = true;
            reWatch.Restart();
            CompositionTarget.Rendering += ReorderStep;
        }

        void ReorderStep(object sender, EventArgs e)
        {
            if (rePins == null) { CompositionTarget.Rendering -= ReorderStep; reLoop = false; return; }
            double dt = Math.Min(50, reWatch.Elapsed.TotalMilliseconds);
            reWatch.Restart();
            double k = 1 - Math.Pow(1 - 0.3, dt / 16.7);          // sama cepat di 60 Hz maupun 144 Hz
            double lift = Layout.Side == 1 ? ReLift : -ReLift;    // menjauh dari tepi layar
            bool moving = reOn;
            for (int i = 0; i < rePins.Length; i++)
            {
                TranslateTransform tt = rePins[i].RenderTransform as TranslateTransform;
                if (tt == null) continue;
                double target = ReorderShift(i);
                double cur = Layout.V ? tt.Y : tt.X;
                double nv;
                if (i == reFrom && reOn) nv = target;              // ikon yang diseret menempel ke kursor
                else
                {
                    nv = cur + (target - cur) * k;
                    if (Math.Abs(target - nv) < 0.25) nv = target; else moving = true;
                }
                double up = 0;
                if (i == reFrom)
                {
                    double upTarget = reOn ? lift : 0, upCur = Layout.V ? tt.X : tt.Y;
                    up = upCur + (upTarget - upCur) * k;
                    if (Math.Abs(upTarget - up) < 0.1) up = upTarget; else moving = true;
                }
                if (Layout.V) { tt.Y = nv; tt.X = up; } else { tt.X = nv; tt.Y = up; }
            }
            if (moving) return;
            CompositionTarget.Rendering -= ReorderStep;
            reLoop = false;
            if (reSettling) FinishReorder();
        }

        bool ReorderRelease(Border t)
        {
            bool was = reOn;
            rePressed = false;
            if (!was) return false;
            reOn = false;                                         // dulu: ReleaseMouseCapture memicu LostMouseCapture
            reSettling = true;
            if (t.IsMouseCaptured) t.ReleaseMouseCapture();
            lastNear = DateTime.Now;
            StartReorderLoop();                                   // ikon meluncur ke slotnya, lalu FinishReorder
            return true;
        }

        // animasi selesai: ikon dipindah di panel (tanpa membangun ulang dock, jadi tidak berkedip) dan disimpan
        void FinishReorder()
        {
            if (!reSettling) return;
            reSettling = false;
            if (reLoop) { CompositionTarget.Rendering -= ReorderStep; reLoop = false; }
            FrameworkElement[] pins = rePins;
            Border t = reTile;
            rePins = null;
            reTile = null;
            if (pins == null) return;
            foreach (FrameworkElement fe in pins)
            {
                TranslateTransform tt = fe.RenderTransform as TranslateTransform;
                if (tt != null) { tt.X = 0; tt.Y = 0; }
                ToolTipService.SetIsEnabled(fe, true);
            }
            if (t != null) Panel.SetZIndex(t, 100);
            if (reTo == reFrom || t == null || !itemsPanel.Children.Contains(t)) return;
            int from = itemsPanel.Children.IndexOf(t), to = itemsPanel.Children.IndexOf(pins[reTo]);
            if (from < 0 || to < 0) return;
            itemsPanel.Children.RemoveAt(from);
            itemsPanel.Children.Insert(to, t);
            List<DockItem> items = new List<DockItem>();
            foreach (UIElement c in itemsPanel.Children)
            {
                FrameworkElement fe = c as FrameworkElement;
                DockItem it = fe == null ? null : fe.DataContext as DockItem;
                if (it != null) items.Add(it);
            }
            try
            {
                // pin yang sedang tidak tampil (mis. "Open only") tetap di posisinya: hanya slot pin yang tampil diisi ulang
                List<string> vis = items.Where(i => i.Pinned).Select(i => i.Lnk).ToList();
                HashSet<string> vs = new HashSet<string>(vis, StringComparer.OrdinalIgnoreCase);
                List<string> merged = new List<string>();
                int k = 0;
                foreach (PinItem p in PinStore.Load())
                    merged.Add(vs.Contains(p.Target) && k < vis.Count ? vis[k++] : p.Target);
                PinStore.Reorder(merged);
            }
            catch { }
            signature = SigOf(items);                             // dock ini sudah sesuai; layar lain ikut di Tick
            Magnify(itemsPanel.IsMouseOver ? Along(Mouse.GetPosition(itemsPanel)) : double.NaN);
        }

        void Activate(DockItem it)
        {
            if (it.Wins.Count == 0)
            {
                if (it.Lnk != null) Launcher.Open(it.Lnk);
                return;
            }
            IntPtr fg = Native.GetForegroundWindow();
            int idx = it.Wins.IndexOf(fg);
            IntPtr target;
            if (idx >= 0)
            {
                // app sudah di depan: minimize (seperti taskbar) atau biarkan, sesuai Dock settings
                if (it.Wins.Count == 1) { if (Prefs.ClickOpen == 1) Native.ShowWindow(fg, 6); return; }
                target = it.Wins[(idx + 1) % it.Wins.Count];
            }
            else target = it.Wins[0];
            if (Native.IsIconic(target)) Native.ShowWindow(target, 9);
            Native.SetForegroundWindow(target);
        }

        // klik tengah ikon app: buka jendela baru / tutup / tidak ada (Dock settings)
        static void MiddleClick(DockItem it)
        {
            int m = Prefs.MiddleClick;
            if (m == 1)
            {
                foreach (IntPtr w in it.Wins) Native.PostMessage(w, 0x10, IntPtr.Zero, IntPtr.Zero);   // WM_CLOSE
                return;
            }
            if (m != 0) return;
            string target = it.Lnk ?? (it.Aumid != null ? "shell:AppsFolder\\" + it.Aumid : it.Exe);
            if (target != null) Launcher.Open(target);
        }

        static void HookMiddleClick(FrameworkElement el, DockItem it)
        {
            el.MouseDown += delegate(object s, MouseButtonEventArgs e) { if (e.ChangedButton == MouseButton.Middle) e.Handled = true; };
            el.MouseUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ChangedButton != MouseButton.Middle) return;
                e.Handled = true;
                MiddleClick(it);
            };
        }

        static DockItem MatchPinByTitle(List<DockItem> list, string title)
        {
            foreach (DockItem p in list)
                if (p.Pinned && !string.IsNullOrEmpty(p.Name) && title.IndexOf(p.Name, StringComparison.OrdinalIgnoreCase) >= 0)
                    return p;
            return null;
        }

        static DockItem MatchPinByDesc(List<DockItem> list, string exe)
        {
            string desc = Native.DescOf(exe);
            if (string.IsNullOrEmpty(desc)) return null;
            foreach (DockItem p in list)
                if (p.Pinned && !string.IsNullOrEmpty(p.Name) &&
                    (string.Equals(p.Name, desc, StringComparison.OrdinalIgnoreCase) || desc.IndexOf(p.Name, StringComparison.OrdinalIgnoreCase) >= 0))
                    return p;
            return null;
        }

        static bool IsFrameHost(string exe)
        {
            return exe != null && exe.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
        }

        readonly List<string> runOrder = new List<string>();

        List<DockItem> BuildItems()
        {
            List<DockItem> pinned = new List<DockItem>();
            Dictionary<string, DockItem> byKey = new Dictionary<string, DockItem>(StringComparer.OrdinalIgnoreCase);

            foreach (PinItem p in PinStore.Load())
            {
                DockItem it = new DockItem();
                it.Lnk = p.Target;
                it.Name = p.Name;
                it.Pinned = true;
                if (p.Target.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
                {
                    string id = p.Target.Substring(17);
                    it.Aumid = id;
                    it.Exe = Native.AppExe(id);
                }
                else if (p.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    it.Exe = ShellUtil.ResolveLnk(p.Target)[0];
                    it.Aumid = Native.LnkAumid(p.Target);
                    // shortcut "advertised" (mis. Office) tidak punya tujuan biasa: cari lewat ID app-nya
                    if ((it.Exe == null || !it.Exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) && it.Aumid != null)
                        it.Exe = Native.AppExe(it.Aumid) ?? it.Exe;
                }
                else if (p.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) it.Exe = p.Target;
                pinned.Add(it);
                if (it.Aumid != null && !byKey.ContainsKey("a:" + it.Aumid)) byKey["a:" + it.Aumid] = it;
                // pin dari Start yang ternyata menjalankan explorer.exe (folder, Control Panel, dsb.) jangan
                // mengambil semua jendela Explorer: cukup dikenali lewat ID app-nya
                bool hostExe = it.Exe != null && p.Target.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase)
                               && (it.Exe.EndsWith("\\explorer.exe", StringComparison.OrdinalIgnoreCase) || IsFrameHost(it.Exe));
                if (it.Exe != null && !hostExe && !byKey.ContainsKey("e:" + it.Exe)) byKey["e:" + it.Exe] = it;
            }

            List<DockItem> running = new List<DockItem>();
            foreach (WinInfo w in Native.Windows(ownPid))
            {
                bool frame = IsFrameHost(w.Exe);
                DockItem it = null;
                if (w.Aumid != null) byKey.TryGetValue("a:" + w.Aumid, out it);
                if (it == null && w.Exe != null && !frame) byKey.TryGetValue("e:" + w.Exe, out it);
                if (it == null && frame) it = MatchPinByTitle(pinned, w.Title);
                if (it == null && w.Exe != null && !frame) it = MatchPinByDesc(pinned, w.Exe);
                if (it == null)
                {
                    string key = w.Aumid != null ? "a:" + w.Aumid : (w.Exe != null && !frame ? "e:" + w.Exe : "t:" + w.Title);
                    it = new DockItem();
                    it.Key = key;
                    it.Aumid = w.Aumid;
                    it.Exe = frame ? null : w.Exe;
                    string nm = w.Aumid != null ? Icons.ShellName("shell:AppsFolder\\" + w.Aumid) : null;
                    if (string.IsNullOrEmpty(nm) && it.Exe != null) nm = Native.DescOf(it.Exe);
                    if (string.IsNullOrEmpty(nm)) nm = w.Title;
                    it.Name = nm;
                    byKey[key] = it;
                    running.Add(it);
                }
                it.Wins.Add(w.H);
                if (it.IconWin == IntPtr.Zero) it.IconWin = w.H;
            }

            // urutan tetap: app yang baru dibuka selalu di kanan, tidak ikut bergeser saat diklik
            foreach (DockItem it in running) if (!runOrder.Contains(it.Key)) runOrder.Add(it.Key);
            runOrder.RemoveAll(k => !running.Any(r => r.Key == k));
            running = running.OrderBy(r => runOrder.IndexOf(r.Key)).ToList();

            List<DockItem> list = pinned.Concat(running).ToList();
            IntPtr fg = Native.GetForegroundWindow();
            foreach (DockItem it in list) it.Active = it.Wins.Contains(fg);
            return list;
        }

        // app yang tampil di dock menurut Dock settings: dari layar mana, lalu pin / app terbuka
        List<DockItem> FilterShown(List<DockItem> list)
        {
            if (Prefs.AppsFrom == 1)
            {
                IntPtr fg = Native.GetForegroundWindow();
                foreach (DockItem it in list)
                {
                    it.Wins.RemoveAll(w => !OnMyScreen(w));
                    it.Active = it.Wins.Contains(fg);
                }
                list = list.Where(i => i.Pinned || i.Wins.Count > 0).ToList();
            }
            int show = Prefs.ShowApps;
            if (show == 1) list = list.Where(i => i.Pinned).ToList();
            else if (show == 2) list = list.Where(i => i.Wins.Count > 0).ToList();
            return list;
        }

        static string SigOf(List<DockItem> list)
        {
            StringBuilder sb = new StringBuilder();
            foreach (DockItem it in list)
                sb.Append(it.Lnk).Append('|').Append(it.Key).Append('|').Append(it.Wins.Count).Append('|').Append(it.Active ? 1 : 0).Append(';');
            return sb.ToString();
        }

        public void UpdateItems()
        {
            List<DockItem> list = BuildItems();
            DockItem act = list.FirstOrDefault(i => i.Active);
            appActive = ScreenHasApp(list);   // layar ini tertutup app? -> notch
            UpdateNotch(list);
            if (act != null)
            {
                string k = act.Key + "|" + act.Lnk;
                if (k != activeKey) { activeKey = k; notchIcon.Source = IconOf(act); }
            }
            if (reOn || reSettling) return;              // ikon pin sedang diurutkan: dock jangan dibangun ulang
            list = FilterShown(list);
            string sig = SigOf(list);
            if (sig == signature) return;
            signature = sig;

            CloseMenus();
            itemsPanel.Children.Clear();
            foreach (DockItem it in list) itemsPanel.Children.Add(MakeItem(it));
            if (preview.Showing)
            {
                DockItem same = list.FirstOrDefault(i => ItemKey(i) == preview.Key);
                if (same == null || same.Wins.Count == 0) preview.HidePreview();
            }
        }

        string notchSig = "";

        bool OnMyScreen(IntPtr w)
        {
            if (hwnd == IntPtr.Zero) return IsPrimary;
            try { return WF.Screen.FromHandle(w).Equals(WF.Screen.FromHandle(hwnd)); } catch { return false; }
        }

        // ada jendela app (tidak diminimize) di layar ini = desktop layar ini tertutup
        bool ScreenHasApp(List<DockItem> list)
        {
            foreach (DockItem it in list)
                foreach (IntPtr w in it.Wins)
                    if (!Native.IsIconic(w) && OnMyScreen(w)) return true;
            return false;
        }

        // notch hanya menampilkan app yang jendelanya ada di layar ini
        void UpdateNotch(List<DockItem> list)
        {
            List<DockItem> mine = list.Where(i => i.Wins.Any(OnMyScreen)).ToList();
            StringBuilder sb = new StringBuilder();
            foreach (DockItem it in mine) sb.Append(ItemKey(it)).Append(it.Active ? "*" : "").Append(';');
            string sig = sb.ToString();
            if (sig == notchSig) return;
            notchSig = sig;
            notchApps.Children.Clear();
            foreach (DockItem it in mine)
            {
                Grid ng = new Grid();
                ng.Margin = Layout.V ? new Thickness(0, 3, 0, 3) : new Thickness(3, 0, 3, 0);
                UI.Tip(ng, it.Name);
                Image im = new Image();
                im.Source = IconOf(it);
                im.Width = 20;
                im.Height = 20;
                RenderOptions.SetBitmapScalingMode(im, BitmapScalingMode.HighQuality);
                ng.Children.Add(im);
                // app di notch bisa langsung diklik tanpa membuka dock
                ng.Background = Brushes.Transparent;
                ng.Cursor = Cursors.Hand;
                ScaleTransform zs = new ScaleTransform(1, 1);
                im.RenderTransformOrigin = new Point(0.5, 0.5);
                im.RenderTransform = zs;
                ng.MouseEnter += delegate { zs.ScaleX = 1.15; zs.ScaleY = 1.15; };
                ng.MouseLeave += delegate { zs.ScaleX = 1; zs.ScaleY = 1; };
                DockItem target = it;
                ng.DataContext = it;
                // hover ikon app di notch = pratinjau jendelanya, seperti di dock penuh (dock tidak terbuka)
                ng.MouseEnter += delegate
                {
                    if (target.Wins.Count == 0) return;
                    pendingItem = target;
                    pendingTile = ng;
                    if (preview.Showing) ShowPreview();
                    else { previewTimer.Stop(); previewTimer.Start(); }
                };
                ng.MouseLeave += delegate { previewTimer.Stop(); };
                ng.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    previewTimer.Stop();
                    preview.HidePreview();
                    Activate(target);
                    EndPeek(true);
                };
                HookMiddleClick(ng, it);
                if (it.Active)
                {
                    Border u = new Border();
                    u.Height = 2.5;
                    u.Width = 10;
                    u.CornerRadius = new CornerRadius(1);
                    u.Background = new SolidColorBrush(Color.FromRgb(0x60, 0xCD, 0xFF));
                    u.VerticalAlignment = VerticalAlignment.Bottom;
                    u.Margin = new Thickness(0, 0, 0, -5);
                    if (Layout.V)
                    {
                        u.Width = 2.5;
                        u.Height = 10;
                        u.VerticalAlignment = VerticalAlignment.Center;
                        u.HorizontalAlignment = Layout.Side == 1 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
                        u.Margin = Layout.Side == 1 ? new Thickness(-5, 0, 0, 0) : new Thickness(0, 0, -5, 0);
                    }
                    ng.Children.Add(u);
                }
                notchApps.Children.Add(ng);
            }
        }

        public void ForceRefresh()
        {
            signature = "";
            UpdateItems();
        }

        // ----- timer -----
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);

        // fullscreen sungguhan (video, game, F11) - bukan jendela yang sekadar di-maximize
        bool IsFullscreenForeground()
        {
            int state;
            if (Native.SHQueryUserNotificationState(out state) == 0 && (state == 3 || state == 4)) return true;
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == hwnd) return false;
            uint pid;
            Native.GetWindowThreadProcessId(fg, out pid);
            if (pid == ownPid) return false;
            StringBuilder cs = new StringBuilder(256);
            Native.GetClassName(fg, cs, 256);
            string cls = cs.ToString();
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd") return false;
            if (IsZoomed(fg)) return false;
            // jendela biasa dengan title bar yang kebetulan seukuran layar (mis. File Explorer Windows 11 yang
            // membuka "tidak maximize" tapi selebar layar) bukan fullscreen: dulu dock & notch ikut hilang.
            // Fullscreen sungguhan (video/F11, game, slideshow) selalu tanpa title bar.
            const int WS_CAPTION = 0x00C00000;
            if ((Native.GetWindowLong(fg, -16) & WS_CAPTION) == WS_CAPTION && cls != "ApplicationFrameWindow") return false;
            RECT r;
            if (!GetWindowRect(fg, out r)) return false;
            WF.Screen fgScreen = WF.Screen.FromHandle(fg);
            if (hwnd != IntPtr.Zero && !fgScreen.Equals(WF.Screen.FromHandle(hwnd))) return false;   // fullscreen di layar lain
            System.Drawing.Rectangle b = fgScreen.Bounds;
            return r.left <= b.Left && r.top <= b.Top && r.right >= b.Right && r.bottom >= b.Bottom;
        }

        void Tick()
        {
            tick++;
            UpdateClock();
            TaskbarCtl.Enforce();

            bool fs = Prefs.HideFullscreen && IsFullscreenForeground();
            if (fs && !hiddenForFullscreen)
            {
                hiddenForFullscreen = true;
                if (OnFullscreen != null) OnFullscreen();
                if (OnFullscreenChanged != null) OnFullscreenChanged(true);
                Hide();
            }
            else if (!fs && hiddenForFullscreen)
            {
                hiddenForFullscreen = false;
                if (OnFullscreenChanged != null) OnFullscreenChanged(false);
                Show();
            }
            if (hiddenForFullscreen) return;
            KeepOnTop();
            UpdateItems();
            if (tick % 2 == 0) UpdateSysMon();
            if (tick % 5 == 0) { UpdateBin(); UpdateStatus(); }
            else if (!compact) UpdateVolume();
        }

        // ----- posisi + AppBar -----
        public void Reposition()
        {
            double w = ActualWidth > 0 ? ActualWidth : Width;
            double h = ActualHeight > 0 ? ActualHeight : Height;
            if (double.IsNaN(w) || double.IsNaN(h)) return;
            // koreksi bila jendela masih berada di monitor dengan skala lain (mis. baru dibuat di layar utama)
            double k = ScreenScale > 0 ? ScreenScale / Scale() : 1;
            Rect S = new Rect(ScreenDip.Left * k, ScreenDip.Top * k, ScreenDip.Width * k, ScreenDip.Height * k);
            // ukuran jendela selalu mengikuti layar
            if (Layout.V && Math.Abs(Height - S.Height) > 0.5) { Height = S.Height; return; }
            if (!Layout.V && Math.Abs(Width - S.Width) > 0.5) { Width = S.Width; return; }
            if (Layout.V)
            {
                Left = Layout.Side == 1 ? S.Left : S.Right - w;
                Top = S.Top;
            }
            else
            {
                Left = S.Left + (S.Width - w) / 2;
                Top = S.Bottom - h;
            }
            UpdateAppBar();
            UpdateRegion();
        }

        double Scale()
        {
            PresentationSource ps = PresentationSource.FromVisual(this);
            return ps != null ? ps.CompositionTarget.TransformToDevice.M11 : 1.0;
        }

        bool taskbarApplied;

        void SetupAppBar()
        {
            if (hwnd == IntPtr.Zero || taskbarApplied) return;
            taskbarApplied = true;
            TaskbarCtl.Apply();
        }

        // mode Fixed: dock didaftarkan sebagai "app bar" seperti taskbar Windows, sehingga Windows mengecilkan
        // area kerja layar ini. Jendela yang di-maximize berhenti tepat di tepi dock dan tidak menimpanya.
        void SetupAppBarNow()
        {
            if (hwnd == IntPtr.Zero || appBarOn) return;
            APPBARDATA d = new APPBARDATA();
            d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
            d.hWnd = hwnd;
            appBarMsg = Native.RegisterWindowMessage("SlideDock.AppBar");
            d.uCallbackMessage = appBarMsg;
            Native.SHAppBarMessage(0, ref d);                     // ABM_NEW
            appBarOn = true;
            lastBarThick = -1;
            UpdateAppBar();
        }

        uint appBarMsg;
        int lastBarThick = -1, lastBarSide = -1;
        RECT lastBarMon;

        void UpdateAppBar()
        {
            if (!appBarOn || hwnd == IntPtr.Zero || fullCard == null || fullCard.ActualWidth <= 0) return;
            MONINFO mi = new MONINFO();
            mi.cbSize = Marshal.SizeOf(typeof(MONINFO));
            if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref mi)) return;
            RECT m = mi.rcMonitor;
            Point a, b;
            try
            {
                a = fullCard.PointToScreen(new Point(0, 0));
                b = fullCard.PointToScreen(new Point(fullCard.ActualWidth, fullCard.ActualHeight));
            }
            catch (InvalidOperationException) { return; }
            // tebal ruang yang dipesan = tepi layar sampai sisi dalam kartu dock (+ celah kecil)
            int gap = (int)Math.Round(6 * Scale());
            int thick = Layout.Side == 1 ? (int)Math.Max(a.X, b.X) + gap - m.left
                      : Layout.Side == 2 ? m.right - ((int)Math.Min(a.X, b.X) - gap)
                      : m.bottom - ((int)Math.Min(a.Y, b.Y) - gap);
            if (thick <= 0) return;
            if (thick == lastBarThick && Layout.Side == lastBarSide && m.left == lastBarMon.left && m.top == lastBarMon.top
                && m.right == lastBarMon.right && m.bottom == lastBarMon.bottom) return;
            lastBarThick = thick;
            lastBarSide = Layout.Side;
            lastBarMon = m;
            APPBARDATA d = new APPBARDATA();
            d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
            d.hWnd = hwnd;
            d.uEdge = Layout.Side == 1 ? 0u : Layout.Side == 2 ? 2u : 3u;   // ABE_LEFT / ABE_RIGHT / ABE_BOTTOM
            d.rc = m;
            Native.SHAppBarMessage(2, ref d);                     // ABM_QUERYPOS: Windows boleh menyesuaikan kotaknya
            if (Layout.Side == 1) d.rc.right = d.rc.left + thick;
            else if (Layout.Side == 2) d.rc.left = d.rc.right - thick;
            else d.rc.top = d.rc.bottom - thick;
            Native.SHAppBarMessage(3, ref d);                     // ABM_SETPOS
        }

        void RemoveAppBar()
        {
            if (!appBarOn) return;
            APPBARDATA d = new APPBARDATA();
            d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
            d.hWnd = hwnd;
            Native.SHAppBarMessage(1, ref d);                     // ABM_REMOVE: area kerja kembali penuh
            appBarOn = false;
        }

        void OnSourceInit(object s, EventArgs e)
        {
            hwnd = new WindowInteropHelper(this).Handle;
            int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
            HwndSource src = HwndSource.FromHwnd(hwnd);
            src.AddHook(WndProc);
            HotkeyOk = IsPrimary && Native.RegisterHotKey(hwnd, 1, Native.MOD_WIN | Native.MOD_ALT | Native.MOD_NOREPEAT, Native.VK_SPACE);
            ApplyBlur();
            topHook = delegate(IntPtr hk, uint ev, IntPtr w, int obj, int child, uint thread, uint time)
            {
                if (obj != 0) return;                                   // OBJID_WINDOW saja
                if (ev != 0x0003 && ev != 0x000B && ev != 0x0017) return; // FOREGROUND, MOVESIZEEND, MINIMIZEEND
                // jendela app baru saja naik ke depan: periksa setelah Windows selesai menata urutannya
                Dispatcher.BeginInvoke(new Action(KeepOnTop), DispatcherPriority.Background);
            };
            topHookHandle = SetWinEventHook(0x0003, 0x0017, IntPtr.Zero, topHook, 0, 0, 0x0002);   // OUTOFCONTEXT | SKIPOWNPROCESS
            Closed += delegate { if (topHookHandle != IntPtr.Zero) UnhookWinEvent(topHookHandle); topHookHandle = IntPtr.Zero; };

            // jendela app yang baru tampil (SHOW) atau baru dibuka dari keadaan tersembunyi Windows 11
            // (UNCLOAKED, mis. File Explorer) dan masuk ke belakang dock: digeser ke atas dock
            showHook = delegate(IntPtr hk, uint ev, IntPtr w, int obj, int child, uint thread, uint time)
            {
                if (obj != 0 || child != 0 || w == IntPtr.Zero) return;
                if (GetAncestor(w, 2) != w) return;                     // GA_ROOT: jendela utama saja
                // tunggu sebentar: app biasanya baru selesai mengatur posisi/ukurannya sesudah tampil
                DispatcherTimer dt = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
                dt.Interval = TimeSpan.FromMilliseconds(250);
                dt.Tick += delegate { dt.Stop(); FitAboveDock(w); };
                dt.Start();
            };
            showHookHandle = SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, showHook, 0, 0, 0x0002);       // EVENT_OBJECT_SHOW
            uncloakHookHandle = SetWinEventHook(0x8018, 0x8018, IntPtr.Zero, showHook, 0, 0, 0x0002);    // EVENT_OBJECT_UNCLOAKED
            Closed += delegate
            {
                if (showHookHandle != IntPtr.Zero) UnhookWinEvent(showHookHandle);
                if (uncloakHookHandle != IntPtr.Zero) UnhookWinEvent(uncloakHookHandle);
                showHookHandle = uncloakHookHandle = IntPtr.Zero;
            };
        }

        // ----- dock selalu di lapisan paling atas -----
        // Dock memakai "selalu di atas" (Topmost), tetapi status itu kadang hilang (Show desktop, ganti
        // desktop virtual, sleep/resume, layar dicolok/dicabut, app lain mengubahnya), atau app lain juga
        // "selalu di atas" dan baru saja diklik. Akibatnya jendela app bisa menutupi dock/notch.
        // Di sini dock dinaikkan lagi bila ada jendela app lain di atasnya yang menimpa bagian dock yang terlihat.
        delegate void WinEventProc(IntPtr hook, uint ev, IntPtr h, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
        WinEventProc topHook;                // disimpan agar tidak dibersihkan GC selama hook terpasang
        IntPtr topHookHandle;
        WinEventProc showHook;
        IntPtr showHookHandle, uncloakHookHandle;

        // ----- jendela baru tidak masuk ke belakang dock -----
        // Mode Floating: dock tidak memesan ruang layar, jadi Windows boleh menaruh jendela sampai dasar
        // layar. Jendela yang baru terbuka tidak maximize dan bagian bawahnya masuk ke belakang dock (mis. File
        // Explorer yang membuka dengan ukuran tersimpan) digeser ke atas dock; bila tidak muat, dikecilkan.
        // Jendela maximize/fullscreen dan jendela yang dipindah sendiri oleh pengguna tidak diubah.
        [StructLayout(LayoutKind.Sequential)] struct MONINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public int dwFlags; }
        [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr mon, ref MONINFO mi);
        [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] static extern int DwmGetWindowRect(IntPtr h, int attr, out RECT r, int size);
        [DllImport("user32.dll", EntryPoint = "SetWindowPos")] static extern bool MoveWin(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

        void FitAboveDock(IntPtr h)
        {
            try
            {
                if (hwnd == IntPtr.Zero || !IsVisible || hiddenForFullscreen || fullCard == null || fullCard.ActualWidth <= 0) return;
                if (Prefs.DockMode == 2) return;                          // Auto-hide: dock tersembunyi, jendela boleh sampai tepi
                if (!IsWindowVisible(h) || Native.IsIconic(h) || IsZoomed(h)) return;
                int cloaked;
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return;
                uint pid;
                Native.GetWindowThreadProcessId(h, out pid);
                if (pid == ownPid) return;
                if (GetWindow(h, 4) != IntPtr.Zero) return;               // GW_OWNER: dialog milik jendela lain dibiarkan
                const int WS_CAPTION = 0x00C00000, WS_THICKFRAME = 0x00040000;
                const int WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
                int st = Native.GetWindowLong(h, -16), ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE);
                if ((st & WS_CAPTION) != WS_CAPTION) return;               // jendela app biasa (punya title bar) saja
                if ((ex & (WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0) return;
                // hanya jendela di layar yang sama dengan dock ini
                IntPtr mon = MonitorFromWindow(h, 2);
                if (mon != MonitorFromWindow(hwnd, 2)) return;
                MONINFO mi = new MONINFO();
                mi.cbSize = Marshal.SizeOf(typeof(MONINFO));
                if (!GetMonitorInfo(mon, ref mi)) return;

                // area dock yang terlihat saat terbuka penuh (notch akan membuka ke ukuran ini)
                Point a = fullCard.PointToScreen(new Point(0, 0));
                Point b = fullCard.PointToScreen(new Point(fullCard.ActualWidth, fullCard.ActualHeight));
                int dl = (int)Math.Min(a.X, b.X), dt = (int)Math.Min(a.Y, b.Y), dr = (int)Math.Max(a.X, b.X), db = (int)Math.Max(a.Y, b.Y);
                int gap = (int)Math.Round(8 * Scale());

                // bingkai yang terlihat (tanpa tepi transparan untuk resize) vs. kotak jendela sebenarnya
                RECT wr, fr;
                if (!GetWindowRect(h, out wr)) return;
                if (DwmGetWindowRect(h, 9, out fr, Marshal.SizeOf(typeof(RECT))) != 0) fr = wr;   // DWMWA_EXTENDED_FRAME_BOUNDS
                if (fr.right <= dl || fr.left >= dr || fr.bottom <= dt || fr.top >= db) return;   // tidak menyentuh dock
                int bl = fr.left - wr.left, bt = fr.top - wr.top, br = wr.right - fr.right, bb = wr.bottom - fr.bottom;
                bool resizable = (st & WS_THICKFRAME) != 0;
                int x = fr.left, y = fr.top, w = fr.right - fr.left, hgt = fr.bottom - fr.top;
                RECT work = mi.rcWork;

                if (Layout.Side == 0)                   // dock bawah: dasar jendela berhenti di atas dock
                {
                    int limit = dt - gap;
                    y = limit - hgt;
                    if (y < work.top) { y = work.top; if (resizable) hgt = limit - work.top; }
                }
                else if (Layout.Side == 1)              // dock kiri: tepi kiri jendela mulai di kanan dock
                {
                    int limit = dr + gap;
                    x = limit;
                    if (x + w > work.right) { if (resizable) w = work.right - limit; else x = Math.Max(work.left, work.right - w); }
                }
                else                                     // dock kanan: tepi kanan jendela berhenti di kiri dock
                {
                    int limit = dl - gap;
                    x = limit - w;
                    if (x < work.left) { x = work.left; if (resizable) w = limit - work.left; }
                }
                if (w < 200 || hgt < 150) return;      // layar terlalu sempit: biarkan seperti semula
                if (x == fr.left && y == fr.top && w == fr.right - fr.left && hgt == fr.bottom - fr.top) return;
                const uint f = 0x0004 | 0x0010 | 0x0200;                  // NOZORDER | NOACTIVATE | NOOWNERZORDER
                MoveWin(h, IntPtr.Zero, x - bl, y - bt, w + bl + br, hgt + bt + bb, f);
            }
            catch (InvalidOperationException) { }
        }

        void KeepOnTop()
        {
            if (hwnd == IntPtr.Zero || !IsVisible || hiddenForFullscreen) return;
            const int WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
            const int WS_POPUP = unchecked((int)0x80000000), WS_CAPTION = 0x00C00000;
            bool lost = (Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) & WS_EX_TOPMOST) == 0;
            List<IntPtr> ownAbove = new List<IntPtr>();       // popup/menu/preview milik SlideDock di atas dock
            bool covered = lost;
            if (!lost)
            {
                FrameworkElement vis = compact ? (FrameworkElement)notch : fullCard;
                if (vis == null || vis.ActualWidth <= 0) return;
                Point a, b;
                try
                {
                    a = vis.PointToScreen(new Point(0, 0));
                    b = vis.PointToScreen(new Point(vis.ActualWidth, vis.ActualHeight));
                }
                catch (InvalidOperationException) { return; }
                int l = (int)Math.Min(a.X, b.X), t = (int)Math.Min(a.Y, b.Y), r = (int)Math.Max(a.X, b.X), btm = (int)Math.Max(a.Y, b.Y);
                StringBuilder cls = new StringBuilder(64);
                // hanya jendela di atas dock (jumlahnya sedikit: sesama "selalu di atas")
                for (IntPtr h = GetWindow(hwnd, 3); h != IntPtr.Zero; h = GetWindow(h, 3))   // GW_HWNDPREV
                {
                    if (!IsWindowVisible(h)) continue;
                    int cloaked;
                    if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) continue;   // desktop virtual lain
                    uint pid;
                    Native.GetWindowThreadProcessId(h, out pid);
                    if (pid == ownPid) { ownAbove.Add(h); continue; }
                    if (covered) continue;                   // sisanya cuma mencari popup SlideDock
                    RECT wr;
                    if (!GetWindowRect(h, out wr) || wr.right <= l || wr.left >= r || wr.bottom <= t || wr.top >= btm) continue;
                    int ex = Native.GetWindowLong(h, Native.GWL_EXSTYLE), st = Native.GetWindowLong(h, -16);
                    // menu, tooltip & overlay kecil app lain tetap boleh tampil di atas dock
                    if ((ex & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0) continue;
                    if ((st & WS_POPUP) != 0 && (st & WS_CAPTION) != WS_CAPTION) continue;
                    cls.Length = 0;
                    Native.GetClassName(h, cls, 64);
                    string c = cls.ToString();
                    if (c == "#32768" || c == "tooltips_class32" || c == "SysShadow") continue;
                    covered = true;
                }
            }
            if (!covered) return;
            const uint f = 0x0001 | 0x0002 | 0x0010 | 0x0200;          // NOSIZE | NOMOVE | NOACTIVATE | NOOWNERZORDER
            Native.SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, f);  // HWND_TOPMOST: paling depan
            // popup SlideDock yang tadi di atas dock dikembalikan ke atasnya, urutannya tetap
            // (yang terdekat dengan dock dinaikkan duluan, yang paling atas terakhir)
            foreach (IntPtr h in ownAbove) Native.SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, f);
        }

        IntPtr WndProc(IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Native.WM_HOTKEY && wParam.ToInt32() == 1)
            {
                handled = true;
                if (OnToggle != null) OnToggle();
            }
            // app bar lain di tepi yang sama berubah (mis. dock lama ditutup saat ganti posisi): hitung ulang ruangnya
            else if (appBarOn && msg == (int)appBarMsg && wParam.ToInt32() == 1)   // ABN_POSCHANGED
            {
                lastBarThick = -1;
                Dispatcher.BeginInvoke(new Action(UpdateAppBar), DispatcherPriority.Background);
            }
            return IntPtr.Zero;
        }

        // dipanggil setelah dock lama ditutup (ganti posisi): ambil alih hotkey Win+Alt+Space
        public void RetryHotkey()
        {
            if (!IsPrimary || HotkeyOk || hwnd == IntPtr.Zero) return;
            HotkeyOk = Native.RegisterHotKey(hwnd, 1, Native.MOD_WIN | Native.MOD_ALT | Native.MOD_NOREPEAT, Native.VK_SPACE);
        }

        protected override void OnClosed(EventArgs e)
        {
            // hentikan semua timer agar dock yang sudah ditutup tidak hidup lagi di latar
            tickTimer.Stop();
            collapseTimer.Stop();
            previewTimer.Stop();
            try { preview.HidePreview(); preview.Close(); } catch { }
            Native.UnregisterHotKey(hwnd, 1);
            base.OnClosed(e);
        }
    }

    // pemuat font OFL tertanam di SlideDock.exe (diekstrak sekali ke %APPDATA%\SlideDock\fonts\)
    static class ClockFonts
    {
        static readonly string[] Files = new string[] { "SpaceGrotesk.ttf", "Doto.ttf", "Fraunces.ttf" };
        static readonly FontFamily[] fams = new FontFamily[3];
        static readonly FontWeight[] weights = new FontWeight[3];
        static readonly bool[] loaded = new bool[3];

        public static void Load(int idx, out FontFamily family, out FontWeight weight)
        {
            if (idx < 0 || idx >= Files.Length) idx = 0;
            if (!loaded[idx])
            {
                loaded[idx] = true;
                fams[idx] = UI.Text;
                weights[idx] = FontWeights.SemiBold;
                try
                {
                    string file = Files[idx];
                    string dir = System.IO.Path.Combine(Store.Dir, "fonts");
                    string path = System.IO.Path.Combine(dir, file);
                    System.Reflection.Assembly asm = System.Reflection.Assembly.GetExecutingAssembly();
                    using (Stream s = asm.GetManifestResourceStream("SlideDock.Fonts." + file))
                    {
                        if (s != null)
                        {
                            Directory.CreateDirectory(dir);
                            if (!File.Exists(path) || new FileInfo(path).Length != s.Length)
                            {
                                using (FileStream fs = File.Create(path)) s.CopyTo(fs);
                            }
                        }
                    }
                    if (File.Exists(path))
                    {
                        foreach (FontFamily fm in Fonts.GetFontFamilies(path))
                        {
                            fams[idx] = fm;
                            foreach (Typeface tf in fm.GetTypefaces()) { weights[idx] = tf.Weight; break; }
                            break;
                        }
                    }
                }
                catch { }
            }
            family = fams[idx];
            weight = weights[idx];
        }
    }

    // ================= widget jam terpisah (squircle & OLED Doto) =================
    class ClockWidget : Window
    {
        public Action<Rect, Rect, double> OnClick;   // (anchorDip, screenDip, screenScale)
        public Action OnChanged;

        const double AnimPad = 8;                    // ruang transparan untuk animasi hover/bounce agar tidak terpotong
        const double Flare = 8;
        const double TopRadius = 10;
        const double FloatRadius = 10;
        static readonly string[] FontNames = new string[] { "Space Grotesk", "Doto", "Fraunces" };
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_NOOWNERZORDER = 0x0200;
        const int WM_WINDOWPOSCHANGING = 0x0046;
        const int WM_DPICHANGED = 0x02E0;

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x, y, cx, cy;
            public uint flags;
        }
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);

        readonly Grid outer = new Grid();
        readonly Grid pillHost = new Grid();
        readonly System.Windows.Shapes.Path bgShape = new System.Windows.Shapes.Path();
        readonly System.Windows.Shapes.Path glossShape = new System.Windows.Shapes.Path();
        readonly System.Windows.Shapes.Path innerStrokeShape = new System.Windows.Shapes.Path();
        readonly System.Windows.Shapes.Path strokeShape = new System.Windows.Shapes.Path();
        readonly StackPanel timeRow = new StackPanel();
        readonly TextBlock hourText = new TextBlock();
        readonly TextBlock colonText = new TextBlock();
        readonly TextBlock minText = new TextBlock();
        readonly TextBlock ampmText = new TextBlock();
        readonly ScaleTransform pillScale = new ScaleTransform(1, 1);
        readonly DispatcherTimer minuteTimer = new DispatcherTimer();

        IntPtr hwnd;
        bool fullscreenHidden;
        bool isDragging, dragMoved, isHover, isPressed;
        DateTime pressAt;
        POINT dragStartCursor, dragStartWin;
        Size lastShapeSize;
        int lastShapePlace = -1;
        bool lastShapeDoto;
        bool colonAnimating;
        EventHandler timeChangedHandler;
        Microsoft.Win32.PowerModeChangedEventHandler powerHandler;
        bool hookedEvents;
        double currentScale = 1;

        bool IsDoto() { return Prefs.ClockFont == 1; }

        public ClockWidget()
        {
            Title = "SlideDock Clock";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);

            pillHost.Cursor = Cursors.Hand;
            pillHost.Background = Brushes.Transparent;
            pillHost.RenderTransform = pillScale;

            Canvas shapeLayer = new Canvas();
            shapeLayer.Children.Add(bgShape);
            glossShape.IsHitTestVisible = false;
            shapeLayer.Children.Add(glossShape);
            innerStrokeShape.IsHitTestVisible = false;
            shapeLayer.Children.Add(innerStrokeShape);
            strokeShape.IsHitTestVisible = false;
            shapeLayer.Children.Add(strokeShape);
            pillHost.Children.Add(shapeLayer);

            timeRow.Orientation = Orientation.Horizontal;
            timeRow.VerticalAlignment = VerticalAlignment.Center;
            timeRow.HorizontalAlignment = HorizontalAlignment.Center;
            timeRow.IsHitTestVisible = false;

            colonText.Text = ":";
            foreach (TextBlock tb in new TextBlock[] { hourText, colonText, minText, ampmText })
            {
                tb.Foreground = UI.Fg;
                tb.VerticalAlignment = VerticalAlignment.Center;
                System.Windows.Documents.Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
            }
            ampmText.Margin = new Thickness(4, 1, 0, 0);
            ampmText.Foreground = UI.Ink(0xCC);
            timeRow.Children.Add(hourText);
            timeRow.Children.Add(colonText);
            timeRow.Children.Add(minText);
            timeRow.Children.Add(ampmText);
            pillHost.Children.Add(timeRow);

            outer.Children.Add(pillHost);
            Content = outer;

            pillHost.SizeChanged += delegate(object s, SizeChangedEventArgs e)
            {
                RebuildShape(e.NewSize, false);
                if (IsVisible && !isDragging && hwnd != IntPtr.Zero && Prefs.ClockPlace == 1)
                    RecenterAfterResize();
            };

            pillHost.MouseEnter += delegate
            {
                isHover = true;
                ApplySurface();
                if (!isPressed) AnimateHover(true);
            };
            pillHost.MouseLeave += delegate
            {
                isHover = false;
                ApplySurface();
                if (!isPressed) AnimateHover(false);
            };

            pillHost.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (hwnd == IntPtr.Zero) return;
                POINT cp; RECT wr;
                if (!GetCursorPos(out cp) || !GetWindowRect(hwnd, out wr)) return;
                isDragging = true;
                dragMoved = false;
                isPressed = true;
                pressAt = DateTime.Now;
                dragStartCursor = cp;
                dragStartWin = new POINT { X = wr.Left, Y = wr.Top };
                AnimatePress(true);
                pillHost.CaptureMouse();
                e.Handled = true;
            };
            pillHost.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (!isDragging || hwnd == IntPtr.Zero) return;
                POINT cp;
                if (!GetCursorPos(out cp)) return;
                int dx = cp.X - dragStartCursor.X;
                int dy = cp.Y - dragStartCursor.Y;
                if (!dragMoved && (Math.Abs(dx) >= 5 || Math.Abs(dy) >= 5))
                {
                    dragMoved = true;
                    isPressed = false;
                    AnimateHover(true);
                }
                if (!dragMoved) return;
                RECT wr;
                if (!GetWindowRect(hwnd, out wr)) return;
                int w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
                int padPx = PadPx();
                int nx, ny;
                if (Prefs.ClockPlace == 1)
                {
                    WF.Screen sc = WF.Screen.FromPoint(new DR.Point(cp.X, cp.Y));
                    DR.Rectangle b = sc.Bounds;
                    int minX = b.Left - padPx;
                    int maxX = Math.Max(minX, b.Right - w + padPx);
                    nx = ClampInt(dragStartWin.X + dx, minX, maxX);
                    ny = b.Top;
                }
                else
                {
                    DR.Rectangle vs = WF.SystemInformation.VirtualScreen;
                    int minX = vs.Left - padPx;
                    int maxX = Math.Max(minX, vs.Right - w + padPx);
                    int minY = vs.Top - padPx;
                    int maxY = Math.Max(minY, vs.Bottom - h + padPx);
                    nx = ClampInt(dragStartWin.X + dx, minX, maxX);
                    ny = ClampInt(dragStartWin.Y + dy, minY, maxY);
                }
                Native.SetWindowPos(hwnd, IntPtr.Zero, nx, ny, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            };
            pillHost.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (!isDragging) return;
                isDragging = false;
                bool wasPressed = isPressed;
                isPressed = false;
                pillHost.ReleaseMouseCapture();
                if (wasPressed) AnimatePress(false);
                else AnimateHover(isHover);
                if (dragMoved)
                {
                    SaveCurrentPos();
                }
                else if (OnClick != null)
                {
                    Rect anchor, scrDip; double scale;
                    GetAnchorInfo(out anchor, out scrDip, out scale);
                    OnClick(anchor, scrDip, scale);
                }
                e.Handled = true;
            };
            pillHost.LostMouseCapture += delegate
            {
                isDragging = false;
                if (isPressed) { isPressed = false; AnimateHover(isHover); }
            };
            pillHost.MouseRightButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                OpenMenu();
                e.Handled = true;
            };

            minuteTimer.Tick += delegate
            {
                UpdateClock();
                ScheduleNextMinute();
            };

            timeChangedHandler = delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (!IsVisible) return;
                    UpdateClock();
                    ScheduleNextMinute();
                }));
            };
            powerHandler = delegate(object s, Microsoft.Win32.PowerModeChangedEventArgs e)
            {
                if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (!IsVisible) return;
                    UpdateClock();
                    ScheduleNextMinute();
                    EnsureOnScreen();
                    ApplyLayer();
                }));
            };

            SourceInitialized += delegate
            {
                hwnd = new WindowInteropHelper(this).Handle;
                int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
                Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW);
                HwndSource src = HwndSource.FromHwnd(hwnd);
                if (src != null) src.AddHook(WndProc);
                if (!hookedEvents)
                {
                    hookedEvents = true;
                    Microsoft.Win32.SystemEvents.TimeChanged += timeChangedHandler;
                    Microsoft.Win32.SystemEvents.PowerModeChanged += powerHandler;
                }
                ApplyLayer();
            };

            ApplyFont();
            ApplyContentLayout();
            ApplyTheme();
            UpdateClock();
        }

        public void ApplyFont()
        {
            int f = Prefs.ClockFont;
            FontFamily fam;
            FontWeight wt;
            ClockFonts.Load(f, out fam, out wt);
            double sz = f == 1 ? 15.5 : f == 2 ? 15.0 : 14.5;
            foreach (TextBlock tb in new TextBlock[] { hourText, colonText, minText })
            {
                tb.FontFamily = fam;
                tb.FontWeight = wt;
                tb.FontSize = sz;
            }
            ampmText.FontFamily = fam;
            ampmText.FontWeight = wt;
            ampmText.FontSize = f == 1 ? 11.0 : 10.5;
            colonText.Margin = f == 1 ? new Thickness(1, 0, 1, 0) : new Thickness(0.5, -1, 0.5, 0);
            SyncColonBlink();
        }

        void SyncColonBlink()
        {
            bool want = IsVisible && IsDoto();
            if (want && !colonAnimating)
            {
                colonAnimating = true;
                DoubleAnimation a = new DoubleAnimation(1.0, 0.25, TimeSpan.FromMilliseconds(900));
                a.AutoReverse = true;
                a.RepeatBehavior = RepeatBehavior.Forever;
                a.EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut };
                colonText.BeginAnimation(UIElement.OpacityProperty, a);
            }
            else if (!want && colonAnimating)
            {
                colonAnimating = false;
                colonText.BeginAnimation(UIElement.OpacityProperty, null);
                colonText.Opacity = 1;
            }
        }

        void AnimateScale(double toX, double toY, int ms, IEasingFunction ease)
        {
            DoubleAnimation ax = new DoubleAnimation(toX, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease };
            DoubleAnimation ay = new DoubleAnimation(toY, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease };
            pillScale.BeginAnimation(ScaleTransform.ScaleXProperty, ax);
            pillScale.BeginAnimation(ScaleTransform.ScaleYProperty, ay);
        }

        void AnimateHover(bool hover)
        {
            CubicEase ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            if (!hover) { AnimateScale(1, 1, 200, ease); return; }
            if (Prefs.ClockPlace == 1) AnimateScale(1.06, 1.12, 180, ease);
            else AnimateScale(1.07, 1.07, 180, ease);
        }

        void AnimatePress(bool down)
        {
            if (down)
            {
                QuadraticEase ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
                if (Prefs.ClockPlace == 1) AnimateScale(0.95, 0.91, 75, ease);
                else AnimateScale(0.93, 0.93, 75, ease);
                return;
            }
            double held = (DateTime.Now - pressAt).TotalMilliseconds;
            double rest = Math.Max(0, 75 - held);
            double tx = !isHover ? 1.0 : (Prefs.ClockPlace == 1 ? 1.06 : 1.07);
            double ty = !isHover ? 1.0 : (Prefs.ClockPlace == 1 ? 1.12 : 1.07);
            double sx = Prefs.ClockPlace == 1 ? 0.95 : 0.93;
            double sy = Prefs.ClockPlace == 1 ? 0.91 : 0.93;
            BackEase bounce = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.55 };
            QuadraticEase holdEase = new QuadraticEase { EasingMode = EasingMode.EaseOut };

            DoubleAnimationUsingKeyFrames ax = new DoubleAnimationUsingKeyFrames();
            DoubleAnimationUsingKeyFrames ay = new DoubleAnimationUsingKeyFrames();
            if (rest > 0)
            {
                ax.KeyFrames.Add(new EasingDoubleKeyFrame(sx, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(rest)), holdEase));
                ay.KeyFrames.Add(new EasingDoubleKeyFrame(sy, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(rest)), holdEase));
            }
            ax.KeyFrames.Add(new EasingDoubleKeyFrame(tx, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(rest + 260)), bounce));
            ay.KeyFrames.Add(new EasingDoubleKeyFrame(ty, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(rest + 260)), bounce));
            pillScale.BeginAnimation(ScaleTransform.ScaleXProperty, ax);
            pillScale.BeginAnimation(ScaleTransform.ScaleYProperty, ay);
        }

        IntPtr WndProc(IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_WINDOWPOSCHANGING && Prefs.ClockLayer == 1 && lParam != IntPtr.Zero)
            {
                WINDOWPOS wp = (WINDOWPOS)Marshal.PtrToStructure(lParam, typeof(WINDOWPOS));
                if ((wp.flags & SWP_NOZORDER) == 0 && wp.hwndInsertAfter != HWND_BOTTOM)
                {
                    wp.hwndInsertAfter = HWND_BOTTOM;
                    Marshal.StructureToPtr(wp, lParam, false);
                }
            }
            else if (msg == WM_DPICHANGED && IsVisible)
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    UpdateScale();
                    RebuildShape(new Size(pillHost.ActualWidth, pillHost.ActualHeight), true);
                }));
            }
            return IntPtr.Zero;
        }

        static int ClampInt(int v, int lo, int hi)
        {
            return v < lo ? lo : v > hi ? hi : v;
        }

        int PadPx()
        {
            return (int)Math.Round(AnimPad * currentScale);
        }

        void UpdateScale()
        {
            PresentationSource ps = PresentationSource.FromVisual(this);
            if (ps != null && ps.CompositionTarget != null)
                currentScale = ps.CompositionTarget.TransformToDevice.M11;
            else
                currentScale = UI.ScaleOf(WF.Screen.PrimaryScreen);
            if (currentScale <= 0) currentScale = 1;
        }

        void ScheduleNextMinute()
        {
            minuteTimer.Stop();
            if (!IsVisible) return;
            DateTime now = DateTime.Now;
            int ms = 60000 - (now.Second * 1000 + now.Millisecond) + 60;
            if (ms < 200) ms = 200;
            minuteTimer.Interval = TimeSpan.FromMilliseconds(ms);
            minuteTimer.Start();
        }

        public void UpdateClock()
        {
            DateTime now = DateTime.Now;
            CultureInfo en = CultureInfo.InvariantCulture;
            string hh = Prefs.Clock12 ? now.ToString("h", en) : now.ToString("HH", en);
            string mm = now.ToString("mm", en);
            if (hourText.Text != hh) hourText.Text = hh;
            if (minText.Text != mm) minText.Text = mm;
            if (Prefs.Clock12)
            {
                string ap = now.ToString("tt", en);
                if (ampmText.Text != ap) ampmText.Text = ap;
                if (ampmText.Visibility != Visibility.Visible) ampmText.Visibility = Visibility.Visible;
            }
            else if (ampmText.Visibility != Visibility.Collapsed)
            {
                ampmText.Visibility = Visibility.Collapsed;
            }
        }

        void ApplyContentLayout()
        {
            bool doto = IsDoto();
            if (Prefs.ClockPlace == 1)
            {
                pillHost.Margin = new Thickness(AnimPad, 0, AnimPad, AnimPad);
                pillHost.RenderTransformOrigin = new Point(0.5, 0.0);
                timeRow.Margin = doto ? new Thickness(14, 4, 14, 5.5) : new Thickness(12 + Flare, 3.5, 12 + Flare, 5.5);
            }
            else
            {
                pillHost.Margin = new Thickness(AnimPad);
                pillHost.RenderTransformOrigin = new Point(0.5, 0.5);
                timeRow.Margin = doto ? new Thickness(13.5, 5.5, 13.5, 6) : new Thickness(13, 5.5, 13, 6);
            }
            RebuildShape(new Size(pillHost.ActualWidth, pillHost.ActualHeight), true);
        }

        // bentuk top-edge menempel bezel atas: sisi atas terbuka (tanpa garis tepi di y=0)
        static Geometry TopFlareGeometry(double W, double H, double r, double f, bool closed)
        {
            if (W < 2 * (f + r) + 2 || H < r + f + 1) return Geometry.Empty;
            Func<double, string> n = delegate(double v) { return v.ToString("0.##", CultureInfo.InvariantCulture); };
            double y0 = closed ? 0 : 0.5;
            double yb = closed ? H : H - 0.5;
            string d = string.Format(
                "M 0,{0} C {1},{0} {2},{3} {2},{4} L {2},{5} C {2},{6} {7},{8} {9},{8} L {10},{8} C {11},{8} {12},{6} {12},{5} L {12},{4} C {12},{3} {13},{0} {14},{0}",
                n(y0),
                n(f * 0.55),
                n(f),
                n(y0 + f * 0.45),
                n(y0 + f),
                n(yb - r),
                n(yb - r * 0.45),
                n(f + r * 0.45),
                n(yb),
                n(f + r),
                n(W - f - r),
                n(W - f - r * 0.45),
                n(W - f),
                n(W - f * 0.55),
                n(W));
            if (closed) d = "F0 " + d + " Z";
            return Geometry.Parse(d);
        }

        // tab OLED khusus Doto di tepi atas: sisi tegak, sudut bawah membulat, atas terbuka
        static Geometry TopTabGeometry(double W, double H, double r, double inset, bool closed)
        {
            double x0 = inset, x1 = W - inset, y0 = 0, y1 = H - inset;
            if (x1 - x0 <= r * 2 + 1 || y1 - y0 <= r + 1) return Geometry.Empty;
            Func<double, string> n = delegate(double v) { return v.ToString("0.##", CultureInfo.InvariantCulture); };
            string d = string.Format(
                "M {0},{1} L {0},{2} Q {0},{3} {4},{3} L {5},{3} Q {6},{3} {6},{2} L {6},{1}",
                n(x0), n(y0), n(y1 - r), n(y1), n(x0 + r), n(x1 - r), n(x1));
            if (closed) d = "F0 " + d + " Z";
            return Geometry.Parse(d);
        }

        void RebuildShape(Size s, bool force)
        {
            int place = Prefs.ClockPlace;
            bool doto = IsDoto();
            if (s.Width <= 0 || s.Height <= 0) return;
            if (!force && lastShapePlace == place && lastShapeDoto == doto && Math.Abs(lastShapeSize.Width - s.Width) < 0.5 && Math.Abs(lastShapeSize.Height - s.Height) < 0.5)
                return;
            lastShapePlace = place;
            lastShapeDoto = doto;
            lastShapeSize = s;
            if (place == 1)
            {
                if (doto)
                {
                    double r = Math.Min(11, s.Height * 0.45);
                    Geometry fillGeo = TopTabGeometry(s.Width, s.Height, r, 0, true);
                    bgShape.Data = fillGeo;
                    glossShape.Data = fillGeo;
                    strokeShape.Data = TopTabGeometry(s.Width, s.Height, Math.Max(4, r - 0.5), 0.5, false);
                    innerStrokeShape.Data = TopTabGeometry(s.Width, s.Height, Math.Max(3, r - 2.5), 2.5, false);
                }
                else
                {
                    double maxR = Math.Max(6, Math.Min(TopRadius, s.Height - Flare - 2));
                    Geometry fillGeo = TopFlareGeometry(s.Width, s.Height, maxR, Flare, true);
                    bgShape.Data = fillGeo;
                    glossShape.Data = fillGeo;
                    strokeShape.Data = TopFlareGeometry(s.Width, s.Height, maxR, Flare, false);
                    innerStrokeShape.Data = Geometry.Empty;
                }
            }
            else
            {
                double r = Math.Min(FloatRadius, Math.Min(s.Height / 2, s.Width / 2));
                Geometry fillGeo = new RectangleGeometry(new Rect(0, 0, s.Width, s.Height), r, r);
                bgShape.Data = fillGeo;
                glossShape.Data = fillGeo;
                strokeShape.Data = new RectangleGeometry(new Rect(0.5, 0.5, Math.Max(0, s.Width - 1), Math.Max(0, s.Height - 1)), Math.Max(0, r - 0.5), Math.Max(0, r - 0.5));
                innerStrokeShape.Data = doto
                    ? (Geometry)new RectangleGeometry(new Rect(2.5, 2.5, Math.Max(0, s.Width - 5), Math.Max(0, s.Height - 5)), Math.Max(0, r - 2.5), Math.Max(0, r - 2.5))
                    : Geometry.Empty;
            }
        }

        void ApplySurface()
        {
            bool light = UI.Light;
            bool glass = UI.Theme == "glass" || light;
            bool doto = IsDoto();
            if (doto)
            {
                if (light)
                {
                    bgShape.Fill = new SolidColorBrush(Color.FromArgb((byte)(isHover ? 0xEE : 0xDC), 0xF4, 0xF4, 0xF7));
                    strokeShape.Stroke = new SolidColorBrush(Color.FromArgb((byte)(isHover ? 0x58 : 0x3A), 0, 0, 0));
                    innerStrokeShape.Stroke = new SolidColorBrush(Color.FromArgb(0x18, 0, 0, 0));
                }
                else
                {
                    byte bgA = glass ? (byte)(isHover ? 0xD2 : 0xB8) : (byte)(isHover ? 0xFF : 0xF8);
                    byte stA = glass ? (byte)(isHover ? 0xB0 : 0x74) : (byte)(isHover ? 0x6A : 0x42);
                    bgShape.Fill = new SolidColorBrush(Color.FromArgb(bgA, 0x0A, 0x0A, 0x0F));
                    strokeShape.Stroke = new SolidColorBrush(Color.FromArgb(stA, 255, 255, 255));
                    innerStrokeShape.Stroke = new SolidColorBrush(Color.FromArgb((byte)(isHover ? 0x26 : 0x1A), 255, 255, 255));
                }
                innerStrokeShape.Fill = null;
                innerStrokeShape.StrokeThickness = 1;
                timeRow.Effect = light ? null : new DropShadowEffect { BlurRadius = 6, ShadowDepth = 0, Color = Colors.White, Opacity = isHover ? 0.48 : 0.32 };
            }
            else
            {
                if (light)
                {
                    bgShape.Fill = new SolidColorBrush(Color.FromArgb((byte)(isHover ? 0xB4 : 0x96), 0xF6, 0xF6, 0xF8));
                    strokeShape.Stroke = new SolidColorBrush(Color.FromArgb((byte)(isHover ? 0x56 : 0x38), 0, 0, 0));
                }
                else
                {
                    byte bgA = glass ? (byte)(isHover ? 0x7A : 0x5C) : (byte)(isHover ? 0xFF : 0xF4);
                    byte stA = glass ? (byte)(isHover ? 0xB8 : 0x80) : (byte)(isHover ? 0x68 : 0x40);
                    bgShape.Fill = new SolidColorBrush(glass ? Color.FromArgb(bgA, 0x14, 0x14, 0x1C) : Color.FromArgb(bgA, 0x1B, 0x1B, 0x21));
                    strokeShape.Stroke = new SolidColorBrush(Color.FromArgb(stA, 255, 255, 255));
                }
                innerStrokeShape.Stroke = null;
                timeRow.Effect = null;
            }
            bgShape.Stroke = null;
            strokeShape.Fill = null;
            strokeShape.StrokeThickness = 1;
            strokeShape.StrokeStartLineCap = PenLineCap.Round;
            strokeShape.StrokeEndLineCap = PenLineCap.Round;

            byte topAlpha = doto
                ? (byte)(light ? (isHover ? 0x68 : 0x48) : (isHover ? 0x28 : 0x16))
                : (byte)(light ? (isHover ? 0x98 : 0x70) : glass ? (isHover ? 0x52 : 0x30) : (isHover ? 0x1E : 0x00));
            LinearGradientBrush g = new LinearGradientBrush();
            g.StartPoint = new Point(0, 0);
            g.EndPoint = new Point(0, 1);
            g.GradientStops.Add(new GradientStop(Color.FromArgb(topAlpha, 255, 255, 255), 0));
            g.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.65));
            glossShape.Fill = g;
        }

        public void ApplyTheme()
        {
            ApplySurface();
        }

        public void ApplyLayer()
        {
            bool top = Prefs.ClockLayer == 0;
            Topmost = top;
            if (hwnd == IntPtr.Zero) return;
            Native.SetWindowPos(hwnd, top ? HWND_TOPMOST : HWND_BOTTOM, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }

        public void ApplyPrefs()
        {
            ApplyFont();
            ApplyContentLayout();
            UpdateClock();
            ApplyTheme();
            SyncVisibility();
            if (IsVisible)
            {
                UpdateLayout();
                ApplyLayer();
                ApplySavedPos();
                ScheduleNextMinute();
                SyncColonBlink();
            }
        }

        public void SyncVisibility()
        {
            bool want = Prefs.ClockOn && !fullscreenHidden;
            if (want)
            {
                if (!IsVisible)
                {
                    ApplyFont();
                    UpdateClock();
                    ApplyContentLayout();
                    ApplyTheme();
                    Show();
                    UpdateLayout();
                    UpdateScale();
                    ApplySavedPos();
                    ApplyLayer();
                    ScheduleNextMinute();
                    SyncColonBlink();
                }
            }
            else
            {
                minuteTimer.Stop();
                if (IsVisible) Hide();
                SyncColonBlink();
            }
        }

        public void SetFullscreenForMonitor(WF.Screen fsScreen, bool active)
        {
            if (!Prefs.ClockOn) { fullscreenHidden = false; return; }
            if (active)
            {
                WF.Screen mine = CurrentScreen();
                if (fsScreen == null || mine.DeviceName == fsScreen.DeviceName)
                {
                    fullscreenHidden = true;
                    SyncVisibility();
                }
            }
            else
            {
                if (fullscreenHidden)
                {
                    fullscreenHidden = false;
                    SyncVisibility();
                }
            }
        }

        public void ResetPosition()
        {
            Prefs.ClockFloatX = int.MinValue;
            Prefs.ClockFloatY = int.MinValue;
            Prefs.ClockTopX = int.MinValue;
            if (IsVisible) ApplySavedPos();
        }

        WF.Screen CurrentScreen()
        {
            if (hwnd != IntPtr.Zero && IsVisible) return WF.Screen.FromHandle(hwnd);
            return WF.Screen.PrimaryScreen;
        }

        void GetPixelSize(out int w, out int h)
        {
            UpdateScale();
            if (hwnd != IntPtr.Zero && IsVisible)
            {
                RECT wr;
                if (GetWindowRect(hwnd, out wr) && wr.Right > wr.Left && wr.Bottom > wr.Top)
                {
                    w = wr.Right - wr.Left;
                    h = wr.Bottom - wr.Top;
                    return;
                }
            }
            double dw = ActualWidth > 0 ? ActualWidth : outer.ActualWidth;
            double dh = ActualHeight > 0 ? ActualHeight : outer.ActualHeight;
            w = Math.Max(60, (int)Math.Round(dw * currentScale));
            h = Math.Max(28, (int)Math.Round(dh * currentScale));
        }

        void ApplySavedPos()
        {
            if (hwnd == IntPtr.Zero) return;
            int w, h;
            GetPixelSize(out w, out h);
            int padPx = PadPx();
            DR.Rectangle pb = WF.Screen.PrimaryScreen.Bounds;
            DR.Rectangle vs = WF.SystemInformation.VirtualScreen;
            int x, y;
            if (Prefs.ClockPlace == 1)
            {
                int savedX = Prefs.ClockTopX;
                if (savedX == int.MinValue)
                {
                    x = pb.Left + (pb.Width - w) / 2;
                    y = pb.Top;
                }
                else
                {
                    WF.Screen sc = WF.Screen.FromPoint(new DR.Point(savedX + w / 2, pb.Top + 10));
                    DR.Rectangle b = sc.Bounds;
                    int minX = b.Left - padPx;
                    int maxX = Math.Max(minX, b.Right - w + padPx);
                    x = ClampInt(savedX, minX, maxX);
                    y = b.Top;
                }
            }
            else
            {
                int sx = Prefs.ClockFloatX, sy = Prefs.ClockFloatY;
                if (sx == int.MinValue || sy == int.MinValue)
                {
                    double ps = UI.ScaleOf(WF.Screen.PrimaryScreen);
                    int rightGap = (int)Math.Round((Layout.Side == 2 ? 72 : 18) * ps);
                    int topGap = (int)Math.Round(14 * ps);
                    x = pb.Right - w + padPx - rightGap;
                    y = pb.Top + topGap - padPx;
                }
                else
                {
                    int minX = vs.Left - padPx;
                    int maxX = Math.Max(minX, vs.Right - w + padPx);
                    int minY = vs.Top - padPx;
                    int maxY = Math.Max(minY, vs.Bottom - h + padPx);
                    x = ClampInt(sx, minX, maxX);
                    y = ClampInt(sy, minY, maxY);
                }
            }
            Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }

        void RecenterAfterResize()
        {
            if (hwnd == IntPtr.Zero || Prefs.ClockPlace != 1) return;
            RECT wr;
            if (!GetWindowRect(hwnd, out wr)) return;
            int w = wr.Right - wr.Left;
            int padPx = PadPx();
            WF.Screen sc = WF.Screen.FromPoint(new DR.Point((wr.Left + wr.Right) / 2, wr.Top + 10));
            DR.Rectangle b = sc.Bounds;
            int minX = b.Left - padPx;
            int maxX = Math.Max(minX, b.Right - w + padPx);
            int x = ClampInt(wr.Left, minX, maxX);
            if (x != wr.Left || wr.Top != b.Top)
                Native.SetWindowPos(hwnd, IntPtr.Zero, x, b.Top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }

        public void EnsureOnScreen()
        {
            if (!IsVisible || hwnd == IntPtr.Zero) return;
            ApplySavedPos();
        }

        void SaveCurrentPos()
        {
            if (hwnd == IntPtr.Zero) return;
            RECT wr;
            if (!GetWindowRect(hwnd, out wr)) return;
            if (Prefs.ClockPlace == 1) Prefs.ClockTopX = wr.Left;
            else { Prefs.ClockFloatX = wr.Left; Prefs.ClockFloatY = wr.Top; }
        }

        void GetAnchorInfo(out Rect anchorDip, out Rect scrDip, out double scale)
        {
            if (hwnd != IntPtr.Zero && pillHost.ActualWidth > 0 && pillHost.ActualHeight > 0)
            {
                try
                {
                    WF.Screen sc = WF.Screen.FromHandle(hwnd);
                    scale = UI.ScaleOf(sc);
                    if (scale <= 0) scale = 1;
                    Point tl = pillHost.PointToScreen(new Point(0, 0));
                    Point br = pillHost.PointToScreen(new Point(pillHost.ActualWidth, pillHost.ActualHeight));
                    anchorDip = new Rect(tl.X / scale, tl.Y / scale, Math.Max(1, (br.X - tl.X) / scale), Math.Max(1, (br.Y - tl.Y) / scale));
                    scrDip = new Rect(sc.Bounds.Left / scale, sc.Bounds.Top / scale, sc.Bounds.Width / scale, sc.Bounds.Height / scale);
                    return;
                }
                catch { }
            }
            WF.Screen p = WF.Screen.PrimaryScreen;
            scale = UI.ScaleOf(p);
            if (scale <= 0) scale = 1;
            scrDip = new Rect(p.Bounds.Left / scale, p.Bounds.Top / scale, p.Bounds.Width / scale, p.Bounds.Height / scale);
            anchorDip = new Rect(Left, Top, ActualWidth, ActualHeight);
        }

        void OpenMenu()
        {
            ContextMenu cm = new ContextMenu();
            MenuItem miFloat = new MenuItem { Header = "Floating", IsCheckable = true, IsChecked = Prefs.ClockPlace == 0 };
            miFloat.Click += delegate { Prefs.ClockPlace = 0; ApplyPrefs(); if (OnChanged != null) OnChanged(); };
            MenuItem miTop = new MenuItem { Header = "Top edge", IsCheckable = true, IsChecked = Prefs.ClockPlace == 1 };
            miTop.Click += delegate { Prefs.ClockPlace = 1; ApplyPrefs(); if (OnChanged != null) OnChanged(); };
            MenuItem miOnTop = new MenuItem { Header = "Always on top", IsCheckable = true, IsChecked = Prefs.ClockLayer == 0 };
            miOnTop.Click += delegate { Prefs.ClockLayer = 0; ApplyLayer(); if (OnChanged != null) OnChanged(); };
            MenuItem miBehind = new MenuItem { Header = "Behind windows", IsCheckable = true, IsChecked = Prefs.ClockLayer == 1 };
            miBehind.Click += delegate { Prefs.ClockLayer = 1; ApplyLayer(); if (OnChanged != null) OnChanged(); };
            MenuItem miFont = new MenuItem { Header = "Font" };
            for (int fi = 0; fi < FontNames.Length; fi++)
            {
                int idx = fi;
                MenuItem fItem = new MenuItem { Header = FontNames[fi], IsCheckable = true, IsChecked = Prefs.ClockFont == idx };
                fItem.Click += delegate { Prefs.ClockFont = idx; ApplyPrefs(); if (OnChanged != null) OnChanged(); };
                miFont.Items.Add(fItem);
            }
            MenuItem miReset = new MenuItem { Header = "Reset position" };
            miReset.Click += delegate { ResetPosition(); };
            MenuItem miHide = new MenuItem { Header = "Hide clock widget" };
            miHide.Click += delegate { Prefs.ClockOn = false; SyncVisibility(); if (OnChanged != null) OnChanged(); };
            cm.Items.Add(miFloat);
            cm.Items.Add(miTop);
            cm.Items.Add(new Separator());
            cm.Items.Add(miOnTop);
            cm.Items.Add(miBehind);
            cm.Items.Add(new Separator());
            cm.Items.Add(miFont);
            cm.Items.Add(miReset);
            cm.Items.Add(miHide);
            cm.PlacementTarget = this;
            cm.IsOpen = true;
        }

        protected override void OnClosed(EventArgs e)
        {
            minuteTimer.Stop();
            colonAnimating = false;
            colonText.BeginAnimation(UIElement.OpacityProperty, null);
            if (hookedEvents)
            {
                hookedEvents = false;
                Microsoft.Win32.SystemEvents.TimeChanged -= timeChangedHandler;
                Microsoft.Win32.SystemEvents.PowerModeChanged -= powerHandler;
            }
            base.OnClosed(e);
        }
    }

    // ================= program =================
    static class Program
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "SlideDock";

        // Mulai bersama Windows lewat Task Scheduler (tugas "SlideDock" saat login), bukan daftar Run:
        // daftar Run dijalankan Windows satu per satu setelah app lain (bisa ~1 menit), tugas login langsung jalan.
        const string TaskName = "SlideDock";
        static bool? autoStartCache;

        static int RunHidden(string exe, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    return p.ExitCode;
                }
            }
            catch { return -1; }
        }

        static bool AutoStartOn()
        {
            if (AppInfo.Packaged) return PackagedStartup.On();
            if (autoStartCache == null) autoStartCache = RunHidden("schtasks.exe", "/Query /TN \"" + TaskName + "\"") == 0 || RunKeyOn();
            return autoStartCache.Value;
        }

        static bool RunKeyOn()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, false))
                    return k != null && k.GetValue(RunName) != null;
            }
            catch { return false; }
        }

        static void SetAutoStart(bool on)
        {
            if (AppInfo.Packaged) { PackagedStartup.Set(on); autoStartCache = null; return; }
            // dua jalur: task saat sign-in (cepat) + daftar Startup Windows sebagai cadangan bila task gagal
            // dibuat/dijalankan di PC lain (izin akun, kebijakan perusahaan, antivirus). Bila keduanya jalan,
            // yang kedua melihat SlideDock sudah berjalan lalu keluar sendiri.
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (k != null)
                    {
                        if (on) k.SetValue(RunName, "\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\" --autostart");
                        else k.DeleteValue(RunName, false);
                    }
                }
            }
            catch { }
            if (!on)
            {
                RunHidden("schtasks.exe", "/Delete /TN \"" + TaskName + "\" /F");
                autoStartCache = null;
                return;
            }
            string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            string user = Environment.UserDomainName + "\\" + Environment.UserName;
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" +
                "<Task version=\"1.4\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
                "<RegistrationInfo><Description>Start SlideDock (dock that replaces the taskbar) at sign-in.</Description></RegistrationInfo>" +
                "<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + System.Security.SecurityElement.Escape(user) + "</UserId></LogonTrigger></Triggers>" +
                "<Principals><Principal id=\"Author\"><UserId>" + System.Security.SecurityElement.Escape(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>" +
                "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
                "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><StartWhenAvailable>true</StartWhenAvailable><AllowStartOnDemand>true</AllowStartOnDemand>" +
                "<Enabled>true</Enabled><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>4</Priority>" +
                "<RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure></Settings>" +
                "<Actions Context=\"Author\"><Exec><Command>" + System.Security.SecurityElement.Escape(exe) + "</Command>" +
                "<WorkingDirectory>" + System.Security.SecurityElement.Escape(System.IO.Path.GetDirectoryName(exe)) + "</WorkingDirectory></Exec></Actions></Task>";
            string f = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "slidedock-task-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                File.WriteAllText(f, xml, Encoding.Unicode);
                int rc = RunHidden("schtasks.exe", "/Create /TN \"" + TaskName + "\" /XML \"" + f + "\" /F");
                Log("autostart task " + (rc == 0 ? "created" : "failed (" + rc + ")"));
            }
            finally { try { File.Delete(f); } catch { } }
            autoStartCache = null;
        }

        // catatan singkat kapan SlideDock mulai/berhenti dan kenapa (untuk melacak masalah saat Windows baru menyala)
        static void Log(string s)
        {
            try
            {
                Directory.CreateDirectory(Store.Dir);
                string f = System.IO.Path.Combine(Store.Dir, "startup.log");
                if (File.Exists(f) && new FileInfo(f).Length > 200000) File.Delete(f);
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + s + Environment.NewLine);
            }
            catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            Log("start (pid " + Process.GetCurrentProcess().Id + (args.Length > 0 ? ", args: " + string.Join(" ", args) : "") + ")");
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { Log("CRASH: " + e.ExceptionObject); };
            bool created;
            using (Mutex m = new Mutex(true, "SlideDock.SingleInstance", out created))
            {
                if (!created)
                {
                    // instance lain masih berjalan (atau baru saja menutup): tunggu sebentar sebelum menyerah
                    bool got = false;
                    try { got = m.WaitOne(Array.IndexOf(args, "--restart") >= 0 ? 15000 : 4000); } catch (AbandonedMutexException) { got = true; }
                    if (!got) { Log("another SlideDock is already running - exit"); return; }
                }
                bool restarting = false;
                Updater.Cleanup();

                Application app = new Application();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                UI.ApplyMenuStyle(app);
                UI.SetTheme(UI.SavedTheme());
                Layout.Load();

                StartWindow start = new StartWindow();
                SearchWindow search = new SearchWindow();
                CalendarPop cal = new CalendarPop();
                TrayPop trayPop = new TrayPop();
                QuickPop quick = new QuickPop();
                SysMonPop sysMon = new SysMonPop();
                ClockWidget clockWidget = new ClockWidget();
                cal.OnNotifications = delegate { WinKeyHook.SendWinCombo(0x4E); };
                double sysScale;
                using (DR.Graphics g = DR.Graphics.FromHwnd(IntPtr.Zero)) sysScale = g.DpiX / 96.0;
                Func<WF.Screen, Rect> dipOf = delegate(WF.Screen sc)
                {
                    double k = UI.ScaleOf(sc);
                    return new Rect(sc.Bounds.Left / k, sc.Bounds.Top / k, sc.Bounds.Width / k, sc.Bounds.Height / k);
                };
                List<DockWindow> docks = new List<DockWindow>();
                foreach (WF.Screen sc in WF.Screen.AllScreens.OrderByDescending(x => x.Primary))
                    docks.Add(new DockWindow(dipOf(sc), sc.Primary) { Device = sc.DeviceName, ScreenScale = UI.ScaleOf(sc) });
                DockWindow dock = docks[0];
                DockWindow cur = dock;
                Action<DockWindow> wire = null;                                   // diisi di bawah
                Action<DockWindow> use = delegate(DockWindow d) { cur = d; Popover.Scr = d.ScreenDip; Popover.TargetScale = d.ScreenScale > 0 ? d.ScreenScale : 1; Popover.SideGap = d.SurfaceExtent; Popover.DockSpan = d.SurfaceRect(); };
                Func<DockWindow> dockAtCursor = delegate
                {
                    WF.Screen sc = WF.Screen.FromPoint(WF.Control.MousePosition);
                    foreach (DockWindow d in docks) if (d.Device == sc.DeviceName) return d;
                    return dock;
                };
                Popover[] pops = new Popover[] { start, search, cal, trayPop, quick, sysMon };

                // tutup popup lain; klik tombol yang sama saat popup terbuka = tutup (tidak dibuka lagi)
                Func<Popover, bool> switchTo = delegate(Popover target)
                {
                    foreach (DockWindow d in docks) d.HidePreview();
                    foreach (Popover p in pops) if (p != target && p.IsOpen) p.HidePanel();
                    if (target.IsOpen) { target.HidePanel(); return false; }
                    return !target.JustHidden;
                };
                Action toggle = delegate { if (switchTo(start)) start.ShowPanel(cur.SurfaceTop); };

                Action hideAll = delegate { foreach (Popover p in pops) p.HidePanel(); };
                wire = delegate(DockWindow d)
                {
                    d.OnToggle = delegate { use(d); toggle(); };
                    d.OnDoubleClick = hideAll;
                    d.OnFullscreen = hideAll;
                    d.OnFullscreenChanged = delegate(bool active)
                    {
                        WF.Screen sc = null;
                        foreach (WF.Screen s0 in WF.Screen.AllScreens) if (s0.DeviceName == d.Device) { sc = s0; break; }
                        clockWidget.SetFullscreenForMonitor(sc, active);
                    };
                    d.OnPopup = delegate { };
                    d.OnSearch = delegate { use(d); if (switchTo(search)) search.ShowPanel(d.SurfaceTop); };
                    d.OnQuick = delegate(string mode)
                    {
                        use(d);
                        Point cx = d.StatusCenter(mode);
                        // popup sudah terbuka untuk ikon lain: ganti isinya di tempat; ikon yang sama = tutup
                        if (quick.IsOpen && quick.Mode != mode) { foreach (DockWindow x in docks) x.HidePreview(); quick.Switch(mode, cx); return; }
                        if (switchTo(quick)) quick.ShowAt(mode, cx, d.SurfaceTop);
                    };
                    d.OnClock = delegate { use(d); if (switchTo(cal)) cal.ShowAt(d.ClockCenter(), d.SurfaceTop); };
                    d.OnSysMon = delegate { use(d); if (switchTo(sysMon)) sysMon.ShowAt(d.SysCenter(), d.SurfaceTop); };
                    d.OnDockMoved = delegate(DockWindow moved) { foreach (DockWindow x in docks) if (x != moved) x.ApplySlide(true); };
                    d.OnTray = delegate { use(d); if (switchTo(trayPop)) trayPop.ShowAt(d.TrayLeft(), d.SurfaceTop); };
                    d.AnyPopupOpen = delegate { if (cur != d) return false; foreach (Popover p in pops) if (p.IsOpen) return true; return false; };
                };
                foreach (DockWindow d in docks) { wire(d); d.Show(); }
                clockWidget.OnClick = delegate(Rect anchor, Rect scrDip, double scale)
                {
                    if (switchTo(cal)) cal.ShowFromAnchor(anchor, scrDip, scale);
                };
                clockWidget.OnChanged = delegate { if (start.IsOpen) start.RefreshSettings(); };
                clockWidget.SyncVisibility();
                WinKeyHook.OnWinTap = delegate { use(dockAtCursor()); toggle(); };
                // tombol Windows tetap membuka Start dock, kecuali saat game fullscreen (Direct3D) / mode presentasi
                WinKeyHook.Enabled = delegate { int st; return Native.SHQueryUserNotificationState(out st) != 0 || (st != 3 && st != 4); };
                WinKeyHook.Install();
                MenuCloser.Install();
                // autostart lama (hanya task) diberi jalur cadangan daftar Startup tanpa perlu diatur ulang
                ThreadPool.QueueUserWorkItem(delegate
                {
                    // ...dan diperbarui bila file .exe dipindah ke folder lain (task/daftar lama menunjuk path lama)
                    try
                    {
                        if (AppInfo.Packaged) return;
                        string want = "\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\" --autostart";
                        string have = null;
                        using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, false))
                            if (k != null) have = k.GetValue(RunName) as string;
                        bool taskOn = RunHidden("schtasks.exe", "/Query /TN \"" + TaskName + "\"") == 0;
                        if ((taskOn || have != null) && !string.Equals(have, want, StringComparison.OrdinalIgnoreCase)) SetAutoStart(true);
                    }
                    catch { }
                });

                // pertama kali dijalankan: langsung mulai bersama Windows (sekali saja, bila dimatikan tetap mati)
                if (Prefs.Get("autostart-init", 0) == 0)
                {
                    Prefs.Set("autostart-init", 1);
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        if (!AutoStartOn()) { SetAutoStart(true); Log("first run: start with Windows turned on"); }
                    });
                }

                // Desktop berubah -> panel & pin ikut berubah
                List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
                Action desktopChanged = delegate
                {
                    PinStore.Prune();
                    foreach (DockWindow d in docks) d.ForceRefresh();
                    start.RefreshIfOpen();
                };
                foreach (string d in Store.DesktopDirs())
                {
                    if (!Directory.Exists(d)) continue;
                    FileSystemWatcher w = new FileSystemWatcher(d);
                    FileSystemEventHandler h = delegate { app.Dispatcher.BeginInvoke(desktopChanged); };
                    w.Created += h;
                    w.Deleted += h;
                    w.Renamed += delegate { app.Dispatcher.BeginInvoke(desktopChanged); };
                    w.EnableRaisingEvents = true;
                    watchers.Add(w);
                }
                PinStore.Prune();
                app.Dispatcher.BeginInvoke(new Action(delegate { search.Prewarm(); }), DispatcherPriority.ApplicationIdle);
                app.Dispatcher.BeginInvoke(new Action(delegate { start.Prewarm(); }), DispatcherPriority.ApplicationIdle);

                WF.NotifyIcon tray = new WF.NotifyIcon();
                try { tray.Icon = DR.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location); }
                catch { tray.Icon = DR.SystemIcons.Application; }
                tray.Text = "SlideDock";
                tray.Visible = true;
                Action<int> changeSide = null;                                   // diisi setelah menu dock dibuat
                Action restartApp = delegate
                {
                    restarting = true;
                    try { Process.Start(System.Reflection.Assembly.GetExecutingAssembly().Location, "--restart"); } catch { restarting = false; return; }
                    tray.Visible = false;
                    tray.Dispose();
                    foreach (DockWindow d in docks) d.Close();
                    app.Shutdown();
                };
                WF.ContextMenuStrip menu = new WF.ContextMenuStrip();
                menu.BackColor = DR.Color.FromArgb(30, 30, 36);
                menu.ForeColor = DR.Color.White;
                menu.Font = new DR.Font("Segoe UI", 9.5f);
                menu.Items.Add("Open Start", null, delegate { use(dock); toggle(); });
                WF.ToolStripMenuItem themeGlass = new WF.ToolStripMenuItem("Theme: Glass 1");
                WF.ToolStripMenuItem themeGlass2 = new WF.ToolStripMenuItem("Theme: Glass 2");
                WF.ToolStripMenuItem themeDark = new WF.ToolStripMenuItem("Theme: Dark");
                Action syncTheme = delegate { themeGlass.Checked = dock.Theme == "glass"; themeGlass2.Checked = dock.Theme == "glass2"; themeDark.Checked = dock.Theme == "dark"; };
                Action<string> setTheme = delegate(string th)
                {
                    foreach (DockWindow d in docks) d.ApplyTheme(th);
                    syncTheme();
                    clockWidget.ApplyTheme();
                    foreach (Popover pp in pops) pp.RefreshSurface();
                };
                themeGlass.Click += delegate { setTheme("glass"); };
                themeGlass2.Click += delegate { setTheme("glass2"); };
                themeDark.Click += delegate { setTheme("dark"); };
                menu.Items.Add(themeGlass);
                menu.Items.Add(themeGlass2);
                menu.Items.Add(themeDark);
                string[] posNames = new string[] { "Bottom", "Left", "Right" };
                for (int pi = 0; pi < 3; pi++)
                {
                    int idx = pi;
                    WF.ToolStripMenuItem pm = new WF.ToolStripMenuItem("Position: " + posNames[pi]);
                    pm.Checked = Layout.Side == idx;
                    pm.Click += delegate { if (Layout.Side == idx) return; changeSide(idx); };
                    menu.Items.Add(pm);
                }
                syncTheme();
                WF.ToolStripMenuItem auto = new WF.ToolStripMenuItem("Start with Windows");
                auto.Checked = AutoStartOn();
                auto.Click += delegate { SetAutoStart(!auto.Checked); auto.Checked = AutoStartOn(); };
                menu.Items.Add(auto);
                menu.Items.Add("Open settings folder", null, delegate { Process.Start("explorer.exe", Store.Dir); });
                Action exitApp = delegate
                {
                    tray.Visible = false;
                    tray.Dispose();
                    WinKeyHook.Uninstall();
                    TaskbarCtl.Restore();
                    try { clockWidget.Close(); } catch { }
                    foreach (DockWindow d in docks) d.Close();
                    app.Shutdown();
                };
                menu.Items.Add("Exit (restore Windows taskbar)", null, delegate { exitApp(); });

                // Uninstall: taskbar Windows kembali seperti semula (tampil, auto-hide sesuai aslinya),
                // tidak lagi mulai bersama Windows, lalu file app & pengaturannya dihapus
                Action uninstallApp = delegate
                {
                    hideAll();
                    string msg = AppInfo.Packaged
                        ? "Uninstall SlideDock?\n\nThe Windows taskbar comes back with its original settings, SlideDock stops starting with Windows and closes.\n\nInstalled apps in Windows Settings then opens so you can finish removing SlideDock."
                        : "Uninstall SlideDock?\n\nThe Windows taskbar comes back with its original settings, SlideDock stops starting with Windows and closes, then SlideDock.exe and its settings (pinned apps, theme, calendar link) are deleted.";
                    if (MessageBox.Show(msg, "Uninstall SlideDock", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                    Log("uninstall: restore taskbar defaults, remove autostart");
                    TaskbarCtl.RestoreDefaults();
                    SetAutoStart(false);
                    if (AppInfo.Packaged) Launcher.Open("ms-settings:appsfeatures");
                    else
                    {
                        // file .exe yang sedang berjalan tidak bisa dihapus: tunggu proses ini selesai, baru hapus
                        Func<string, string> q = delegate(string p) { return "'" + p.Replace("'", "''") + "'"; };
                        string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                        string ps = "Wait-Process -Id " + Process.GetCurrentProcess().Id + " -Timeout 30 -ErrorAction SilentlyContinue; Start-Sleep -Milliseconds 500; " +
                                    "Remove-Item -LiteralPath " + q(exe) + "," + q(exe + ".old") + "," + q(exe + ".new") + " -Force -ErrorAction SilentlyContinue; " +
                                    "Remove-Item -LiteralPath " + q(Store.Dir) + " -Recurse -Force -ErrorAction SilentlyContinue";
                        try
                        {
                            ProcessStartInfo psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + ps + "\"");
                            psi.CreateNoWindow = true;
                            psi.UseShellExecute = false;
                            Process.Start(psi);
                        }
                        catch { }
                    }
                    exitApp();
                };
                menu.Items.Add("Uninstall SlideDock...", null, delegate { uninstallApp(); });
                tray.ContextMenuStrip = menu;

                // menu SlideDock di dock (klik kanan tombol Start / area kosong dock)
                Func<List<KeyValuePair<string, Action>>> dockMenu = delegate
                {
                    Func<bool, string> ck = delegate(bool on) { return on ? "\u2713   " : "      "; };
                    List<KeyValuePair<string, Action>> l = new List<KeyValuePair<string, Action>>();
                    l.Add(new KeyValuePair<string, Action>("Dock settings", delegate { use(dockAtCursor()); foreach (Popover pp in pops) if (pp != start) pp.HidePanel(); start.ShowSettings(cur.SurfaceTop); }));
                    l.Add(new KeyValuePair<string, Action>("Task Manager", delegate { Launcher.Open("taskmgr.exe"); }));
                    l.Add(new KeyValuePair<string, Action>("Windows Settings", delegate { Launcher.Open("ms-settings:"); }));
                    l.Add(new KeyValuePair<string, Action>(null, null));
                    l.Add(new KeyValuePair<string, Action>(ck(dock.Theme == "glass") + "Theme: Glass 1", delegate { setTheme("glass"); }));
                    l.Add(new KeyValuePair<string, Action>(ck(dock.Theme == "glass2") + "Theme: Glass 2", delegate { setTheme("glass2"); }));
                    l.Add(new KeyValuePair<string, Action>(ck(dock.Theme == "dark") + "Theme: Dark", delegate { setTheme("dark"); }));
                    l.Add(new KeyValuePair<string, Action>(null, null));
                    string[] pn = new string[] { "Bottom", "Left", "Right" };
                    for (int i = 0; i < 3; i++)
                    {
                        int idx = i;
                        l.Add(new KeyValuePair<string, Action>(ck(Layout.Side == idx) + "Position: " + pn[i], delegate { if (Layout.Side == idx) return; changeSide(idx); }));
                    }
                    l.Add(new KeyValuePair<string, Action>(null, null));
                    l.Add(new KeyValuePair<string, Action>(ck(AutoStartOn()) + "Start with Windows", delegate { SetAutoStart(!AutoStartOn()); auto.Checked = AutoStartOn(); }));
                    l.Add(new KeyValuePair<string, Action>("Open settings folder", delegate { Process.Start("explorer.exe", Store.Dir); }));
                    l.Add(new KeyValuePair<string, Action>(null, null));
                    l.Add(new KeyValuePair<string, Action>("Exit SlideDock (restore taskbar)", delegate { exitApp(); }));
                    return l;
                };
                foreach (DockWindow d in docks) d.MenuProvider = dockMenu;

                // ----- update: cek otomatis (20 detik setelah mulai, lalu tiap 6 jam), notifikasi Windows sekali per versi -----
                Action installUpdate = null;
                installUpdate = delegate
                {
                    if (Updater.Available == null || Updater.Busy) return;
                    string ver = Updater.Available.Ver.ToString(3);
                    Updater.Install(app.Dispatcher,
                        delegate { Log("updated to " + ver + ", restarting"); restartApp(); },
                        delegate(string err)
                        {
                            Log("update failed: " + err);
                            tray.ShowBalloonTip(8000, "SlideDock update failed", err + " The download page will open instead.", WF.ToolTipIcon.Warning);
                            if (Updater.Available != null) Launcher.Open(Updater.Available.Page);
                        });
                };
                start.OnUpdate = delegate { installUpdate(); };
                tray.BalloonTipClicked += delegate { if (Updater.Available != null && !Updater.Busy) installUpdate(); };
                Updater.Changed = delegate
                {
                    UpdateInfo u = Updater.Available;
                    foreach (DockWindow d in docks) d.SetUpdateDot(u != null);
                    start.RefreshUpdate();
                    if (u == null || Updater.Busy) return;
                    int code = u.Ver.Major * 1000000 + u.Ver.Minor * 1000 + u.Ver.Build;
                    if (Prefs.Get("notified", 0) == code) return;
                    Prefs.Set("notified", code);
                    string tip = u.Notes.Count > 0
                        ? string.Join("\n", u.Notes.Take(3).Select(x => "\u2022 " + (x.Length > 70 ? x.Substring(0, 67) + "..." : x)).ToArray()) + "\nClick to update."
                        : "Click here to update now (you have " + AppInfo.Version + "). You can also update from Start.";
                    if (tip.Length > 250) tip = tip.Substring(0, 247) + "...";
                    tray.ShowBalloonTip(10000, "SlideDock " + u.Ver.ToString(3) + " is available", tip, WF.ToolTipIcon.Info);
                };
                if (Updater.Enabled)
                {
                    DispatcherTimer updTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
                    updTimer.Tick += delegate
                    {
                        updTimer.Interval = TimeSpan.FromHours(6);
                        if (Updater.AutoCheck) Updater.Check(app.Dispatcher, null);
                    };
                    updTimer.Start();
                }

                // ----- kalender: hari libur & Google Calendar (unduh di latar, simpan cache untuk offline) -----
                string calStatus = null;
                CalData.Changed = delegate { cal.DataChanged(); start.RefreshSettings(); };
                cal.OnCalendarSettings = delegate { cal.HidePanel(); use(cur); start.ShowSettings(cur.SurfaceTop); };
                DispatcherTimer calTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                calTimer.Tick += delegate { calTimer.Interval = TimeSpan.FromMinutes(15); CalData.Refresh(app.Dispatcher, false); };
                calTimer.Start();

                Action applyDock = delegate { foreach (DockWindow d in docks) d.ApplyPrefs(); clockWidget.UpdateClock(); };
                // Dock settings di Start: tiap pilihan langsung berlaku
                string[] themeKeys = new string[] { "glass", "glass2", "dark" };
                start.SettingsProvider = delegate
                {
                    List<DockSetting> l = new List<DockSetting>();
                    l.Add(new DockSetting { Section = "Appearance", Label = "Theme", Choices = new string[] { "Glass 1", "Glass 2", "Dark" },
                        Get = delegate { return Math.Max(0, Array.IndexOf(themeKeys, dock.Theme)); },
                        Set = delegate(int i) { setTheme(themeKeys[i]); } });
                    l.Add(new DockSetting { Section = "Appearance", Label = "Position", Choices = new string[] { "Bottom", "Left", "Right" },
                        Get = delegate { return Layout.Side; },
                        Set = delegate(int i)
                        {
                            if (Layout.Side == i) return;
                            changeSide(i);
                            // dock dibuat ulang (semua popup tertutup): buka lagi Dock settings di dock yang baru
                            DispatcherTimer reopen = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                            reopen.Tick += delegate { reopen.Stop(); use(dock); start.ShowSettings(dock.SurfaceTop); };
                            reopen.Start();
                        } });
                    l.Add(new DockSetting { Section = "Appearance", Label = "Dock size", Choices = new string[] { "Auto", "Small", "Medium", "Large" },
                        Get = delegate { return Prefs.DockSize; },
                        Set = delegate(int i) { Prefs.DockSize = i; foreach (DockWindow d in docks) d.ApplySize(); } });
                    l.Add(new DockSetting { Section = "Appearance", Label = "Magnify on hover", Choices = new string[] { "Off", "Subtle", "Strong" },
                        Get = delegate { return Prefs.Magnify; },
                        Set = delegate(int i) { Prefs.Magnify = i; } });
                    l.Add(new DockSetting { Section = "Appearance", Label = "Open app indicator", Choices = new string[] { "Line", "Dot", "None" },
                        Get = delegate { return Prefs.Indicator; },
                        Set = delegate(int i) { Prefs.Indicator = i; applyDock(); } });
                    l.Add(new DockSetting { Section = "Appearance", Label = "Clock", Choices = new string[] { "24-hour", "12-hour" },
                        Get = delegate { return Prefs.Clock12 ? 1 : 0; },
                        Set = delegate(int i) { Prefs.Clock12 = i == 1; applyDock(); } });
                    l.Add(new DockSetting { Section = "Appearance", Label = "Dock clock display", Choices = new string[] { "Time & date", "Time only", "Date only" },
                        Get = delegate { return Prefs.DockClock; },
                        Set = delegate(int i) { Prefs.DockClock = i; applyDock(); } });
                    l.Add(new DockSetting { Section = "Appearance", Label = "Battery percentage on the dock", Toggle = true,
                        Get = delegate { return Prefs.BatteryPct ? 1 : 0; },
                        Set = delegate(int i) { Prefs.BatteryPct = i != 0; applyDock(); } });
                    l.Add(new DockSetting { Section = "Appearance", Label = "Volume & battery panels", Choices = new string[] { "Simple", "Detailed" },
                        Get = delegate { return Prefs.SimplePanels ? 0 : 1; },
                        Set = delegate(int i) { Prefs.SimplePanels = i == 0; } });

                    // ---- perilaku dock ----
                    int mode = Prefs.DockMode;
                    l.Add(new DockSetting { Section = "Dock behavior", Label = "Dock mode", Choices = new string[] { "Floating", "Fixed", "Auto-hide" },
                        Get = delegate { return Prefs.DockMode; },
                        Set = delegate(int i) { Prefs.DockMode = i; applyDock(); } });
                    l.Add(new DockSetting { Section = "Dock behavior", Label =
                        mode == 1 ? "Like the taskbar: the dock always shows and maximized apps stop at its edge." :
                        mode == 2 ? "The dock stays hidden until you move the pointer to the edge of the screen." :
                                    "The dock floats over apps and can shrink to a small notch." });
                    if (mode == 0)
                        l.Add(new DockSetting { Section = "Dock behavior", Label = "Shrink to notch when idle", Toggle = true,
                            Get = delegate { return Prefs.Notch ? 1 : 0; },
                            Set = delegate(int i) { Prefs.Notch = i != 0; } });
                    l.Add(new DockSetting { Section = "Dock behavior", Label = mode == 0 ? "Drag notch & dock along the edge" : "Drag the dock along the edge", Toggle = true,
                        Get = delegate { return Prefs.DockMove ? 1 : 0; },
                        Set = delegate(int i) { Prefs.DockMove = i != 0; foreach (DockWindow d in docks) d.ApplySlide(true); } });
                    l.Add(new DockSetting { Section = "Dock behavior", Label = "Hide the dock in fullscreen apps", Toggle = true,
                        Get = delegate { return Prefs.HideFullscreen ? 1 : 0; },
                        Set = delegate(int i) { Prefs.HideFullscreen = i != 0; } });
                    l.Add(new DockSetting { Section = "Dock behavior", Label = "Start with Windows", Toggle = true,
                        Get = delegate { return AutoStartOn() ? 1 : 0; },
                        Set = delegate(int i) { SetAutoStart(i != 0); auto.Checked = AutoStartOn(); } });

                    // ---- widget jam terpisah (mini pill) ----
                    l.Add(new DockSetting { Section = "Clock widget", Label = "Standalone clock widget", Toggle = true,
                        Get = delegate { return Prefs.ClockOn ? 1 : 0; },
                        Set = delegate(int i) { Prefs.ClockOn = i != 0; clockWidget.ApplyPrefs(); start.RefreshSettings(); } });
                    if (Prefs.ClockOn)
                    {
                        l.Add(new DockSetting { Section = "Clock widget", Label = "Placement", Choices = new string[] { "Floating", "Top edge" },
                            Get = delegate { return Prefs.ClockPlace; },
                            Set = delegate(int i) { Prefs.ClockPlace = i; clockWidget.ApplyPrefs(); } });
                        l.Add(new DockSetting { Section = "Clock widget", Label = "Layer", Choices = new string[] { "Always on top", "Behind windows" },
                            Get = delegate { return Prefs.ClockLayer; },
                            Set = delegate(int i) { Prefs.ClockLayer = i; clockWidget.ApplyLayer(); } });
                        l.Add(new DockSetting { Section = "Clock widget", Label = "Font", Choices = new string[] { "Space Grotesk", "Doto", "Fraunces" },
                            Get = delegate { return Prefs.ClockFont; },
                            Set = delegate(int i) { Prefs.ClockFont = i; clockWidget.ApplyPrefs(); } });
                        l.Add(new DockSetting { Section = "Clock widget", Label = "Drag to move (along the top edge in Top edge mode). Click to open the calendar." });
                        l.Add(new DockSetting { Section = "Clock widget", Label = "Reset clock position",
                            Click = delegate { clockWidget.ResetPosition(); } });
                    }

                    // ---- isi dock ----
                    l.Add(new DockSetting { Section = "Dock contents", Label = "Show apps", Choices = new string[] { "Pinned & open", "Pinned only", "Open only" },
                        Get = delegate { return Prefs.ShowApps; },
                        Set = delegate(int i) { Prefs.ShowApps = i; applyDock(); } });
                    if (WF.Screen.AllScreens.Length > 1)
                        l.Add(new DockSetting { Section = "Dock contents", Label = "Show open apps from", Choices = new string[] { "All screens", "This screen" },
                            Get = delegate { return Prefs.AppsFrom; },
                            Set = delegate(int i) { Prefs.AppsFrom = i; applyDock(); } });
                    string[][] parts = new string[][] {
                        new string[] { "start", "Start button" }, new string[] { "search", "Search" }, new string[] { "bin", "Recycle Bin" },
                        new string[] { "wifi", "Wi-Fi" }, new string[] { "volume", "Volume" }, new string[] { "battery", "Battery" },
                        new string[] { "sys", "System monitor" }, new string[] { "clock", "Clock & calendar" } };
                    foreach (string[] p in parts)
                    {
                        string key = p[0];
                        l.Add(new DockSetting { Section = "Dock contents", Label = "Show " + p[1], Toggle = true,
                            Get = delegate { return Prefs.Shows(key) ? 1 : 0; },
                            Set = delegate(int i) { Prefs.SetShows(key, i != 0); applyDock(); } });
                    }

                    // ---- interaksi ----
                    l.Add(new DockSetting { Section = "Interaction", Label = "Click an open app", Choices = new string[] { "Show", "Show or minimize" },
                        Get = delegate { return Prefs.ClickOpen; },
                        Set = delegate(int i) { Prefs.ClickOpen = i; } });
                    l.Add(new DockSetting { Section = "Interaction", Label = "Middle-click an app", Choices = new string[] { "New window", "Close", "Nothing" },
                        Get = delegate { return Prefs.MiddleClick; },
                        Set = delegate(int i) { Prefs.MiddleClick = i; } });
                    l.Add(new DockSetting { Section = "Interaction", Label = "Window previews on hover", Toggle = true,
                        Get = delegate { return Prefs.Previews ? 1 : 0; },
                        Set = delegate(int i) { Prefs.Previews = i != 0; if (i == 0) foreach (DockWindow d in docks) d.HidePreview(); } });
                    string country = CalData.CountryName;
                    l.Add(new DockSetting { Section = "Calendar", Label = "Public holidays in " + country + " (from your Windows region)", Toggle = true,
                        Get = delegate { return CalData.HolidaysOn ? 1 : 0; },
                        Set = delegate(int i) { CalData.HolidaysOn = i != 0; CalData.Refresh(app.Dispatcher, false); } });
                    if (CalData.HolidaysOn && CalData.LocalLanguage != null)
                        l.Add(new DockSetting { Section = "Calendar", Label = "Holiday names", Choices = new string[] { "Local language", "English" },
                            Get = delegate { return CalData.HolidayLocal ? 0 : 1; },
                            Set = delegate(int i) { CalData.HolidayLocal = i == 0; CalData.Refresh(app.Dispatcher, false); } });
                    l.Add(new DockSetting { Section = "Calendar", Label = "Sundays in red", Toggle = true,
                        Get = delegate { return CalData.RedSundays ? 1 : 0; },
                        Set = delegate(int i) { CalData.RedSundays = i != 0; } });
                    if (CalData.PersonalUrl == null)
                    {
                        l.Add(new DockSetting { Section = "Calendar", Label = "Show your Google Calendar events (read-only)", Input = true,
                            Placeholder = "Paste the \"Secret address in iCal format\"",
                            SetText = delegate(string url)
                            {
                                calStatus = "Checking the link...";
                                start.RefreshSettings();
                                CalData.Connect(url, app.Dispatcher, delegate(string err)
                                {
                                    calStatus = err == null ? null : "Couldn't use that link: " + err;
                                    start.RefreshSettings();
                                });
                            } });
                        if (calStatus != null) l.Add(new DockSetting { Section = "Calendar", Label = calStatus });
                        l.Add(new DockSetting { Section = "Calendar", Label = "Where do I find this link?",
                            Click = delegate { start.HidePanel(); Launcher.Open("https://support.google.com/calendar/answer/37648"); } });
                    }
                    else
                    {
                        string synced = CalData.PersonalSynced == DateTime.MinValue ? "" :
                            "  \u00b7  synced " + (DateTime.Now - CalData.PersonalSynced).TotalMinutes.ToString("0") + " min ago";
                        l.Add(new DockSetting { Section = "Calendar", Label = (CalData.PersonalError != null ? "Google Calendar: last sync failed (" + CalData.PersonalError + "). Try again" : "Google Calendar connected" + synced + ". Sync now"),
                            Click = delegate { CalData.Refresh(app.Dispatcher, true); } });
                        l.Add(new DockSetting { Section = "Calendar", Label = "Disconnect Google Calendar",
                            Click = delegate { calStatus = null; CalData.Disconnect(app.Dispatcher); } });
                    }
                    if (!Updater.Enabled)
                        l.Add(new DockSetting { Section = "Updates", Label = "Version " + AppInfo.Version + "  ·  updates come from Microsoft Store",
                            Click = delegate { Launcher.Open("ms-windows-store://downloadsandupdates"); } });
                    else
                    {
                        UpdateInfo av = Updater.Available;
                        if (av != null)
                        {
                            l.Add(new DockSetting { Section = "Updates", Label = Updater.Busy ? "Downloading " + av.Ver.ToString(3) + "..." : "Install update " + av.Ver.ToString(3) + " (you have " + AppInfo.Version + ")",
                                Click = delegate { installUpdate(); } });
                            if (av.Notes.Count > 0)
                                l.Add(new DockSetting { Section = "Updates", Label = "What's new in " + av.Ver.ToString(3) + ":\n" + string.Join("\n", av.Notes.Select(x => "\u2022  " + x).ToArray()) });
                        }
                        l.Add(new DockSetting { Section = "Updates",
                            Label = Updater.Checking ? "Checking for updates..." :
                                    av == null && Updater.LastCheck > DateTime.MinValue && Updater.LastError == null ? "Version " + AppInfo.Version + "  ·  up to date. Check again" :
                                    Updater.LastError != null ? "Version " + AppInfo.Version + "  ·  couldn't check. Try again" :
                                    "Version " + AppInfo.Version + "  ·  check for updates",
                            Click = delegate { Updater.Check(app.Dispatcher, null); start.RefreshUpdate(); } });
                        l.Add(new DockSetting { Section = "Updates", Label = "Check for updates automatically", Toggle = true,
                            Get = delegate { return Updater.AutoCheck ? 1 : 0; },
                            Set = delegate(int i) { Updater.AutoCheck = i != 0; } });
                        l.Add(new DockSetting { Section = "Updates", Label = "Release notes",
                            Click = delegate { start.HidePanel(); Launcher.Open(AppInfo.ReleasesPage); } });
                    }
                    l.Add(new DockSetting { Section = "More", Label = "Open settings folder",
                        Click = delegate { start.HidePanel(); Process.Start("explorer.exe", Store.Dir); } });
                    l.Add(new DockSetting { Section = "More", Label = "Exit SlideDock (restore taskbar)",
                        Click = delegate { exitApp(); } });
                    l.Add(new DockSetting { Section = "More", Label = "Uninstall SlideDock (restore all Windows taskbar settings)",
                        Click = delegate { start.HidePanel(); uninstallApp(); } });
                    return l;
                };

                // ganti posisi dock tanpa memulai ulang app: dock baru dibuat & tampil dulu, baru dock lama ditutup
                // bangun ulang dock untuk semua layar saat ini (dipakai saat ganti posisi & saat jumlah layar berubah)
                Action rebuildDocks = delegate
                {
                        hideAll();
                        foreach (DockWindow d in docks) d.HidePreview();
                        List<DockWindow> old = new List<DockWindow>(docks);
                        List<DockWindow> fresh = new List<DockWindow>();
                        foreach (WF.Screen sc in WF.Screen.AllScreens.OrderByDescending(x => x.Primary))
                        {
                            DockWindow nd = new DockWindow(dipOf(sc), sc.Primary) { Device = sc.DeviceName, ScreenScale = UI.ScaleOf(sc) };
                            nd.MenuProvider = dockMenu;
                            wire(nd);
                            fresh.Add(nd);
                        }
                        docks.Clear();
                        docks.AddRange(fresh);
                        dock = docks[0];
                        use(dock);
                        foreach (DockWindow d in fresh) d.Show();
                        foreach (DockWindow d in old) { try { d.Close(); } catch { } }
                        dock.RetryHotkey();
                };
                changeSide = delegate(int side)
                {
                    if (Layout.Side == side) return;
                    app.Dispatcher.BeginInvoke(new Action(delegate                 // tunggu menu tertutup dulu
                    {
                        Layout.Save(side);
                        rebuildDocks();
                    }), DispatcherPriority.Background);
                };
                tray.MouseClick += delegate(object s, WF.MouseEventArgs e)
                {
                    if (e.Button == WF.MouseButtons.Left) { use(dock); toggle(); }
                };

                bool sessionEnding = false;
                app.SessionEnding += delegate(object s, SessionEndingCancelEventArgs e)
                {
                    sessionEnding = true;
                    Log("Windows " + (e.ReasonSessionEnding == ReasonSessionEnding.Shutdown ? "shutdown/restart" : "sign out") + ": keep taskbar auto-hide on");
                    TaskbarCtl.KeepHiddenForNextLogin();
                };
                // Windows menutup SlideDock untuk uninstall/update (Restart Manager, mis. hapus versi Store dari
                // Settings): pesan end-session dengan ENDSESSION_CLOSEAPP. Ini bukan shutdown, jadi taskbar
                // dikembalikan penuh; tanpa ini auto-hide tertinggal aktif setelah app dihapus.
                bool closeAppPending = false;
                HwndSourceParameters sessParams = new HwndSourceParameters("SlideDock session");
                sessParams.WindowStyle = 0;               // jendela tersembunyi (bukan message-only: harus ikut menerima pesan ini)
                sessParams.Width = 0;
                sessParams.Height = 0;
                HwndSource sessWnd = new HwndSource(sessParams);
                sessWnd.AddHook(delegate(IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled)
                {
                    bool closeApp = (lp.ToInt64() & 1) != 0;
                    if (msg == 0x11 && closeApp && !TaskbarCtl.Releasing)            // WM_QUERYENDSESSION
                    {
                        closeAppPending = true;
                        Log("Windows is closing SlideDock (app uninstall/update): restore taskbar defaults");
                        TaskbarCtl.RestoreDefaults();
                    }
                    else if (msg == 0x16 && closeAppPending && wp == IntPtr.Zero)    // WM_ENDSESSION dibatalkan: tetap jalan
                    {
                        closeAppPending = false;
                        sessionEnding = false;
                        TaskbarCtl.Releasing = false;
                        TaskbarCtl.HideEnabled = true;
                        TaskbarCtl.Apply();
                    }
                    return IntPtr.Zero;
                });
                app.Exit += delegate
                {
                    WinKeyHook.Uninstall();
                    MenuCloser.Uninstall();
                    if (sessionEnding) { Log("exit (Windows ending session)"); return; }
                    if (!restarting) TaskbarCtl.Restore();
                    Log(restarting ? "exit (restart)" : "exit (taskbar restored)");
                };
                // monitor dipasang/dilepas atau resolusi berubah. Saat Windows baru menyala, sinyal ini datang
                // beberapa kali berturut-turut (monitor kedua belum siap): tunggu 1,5 detik sampai tenang,
                // lalu sesuaikan dock DI DALAM app yang sama (dulu app dimulai ulang -> bisa saling menutup).
                DispatcherTimer displaySettle = new DispatcherTimer(DispatcherPriority.Background, app.Dispatcher);
                displaySettle.Interval = TimeSpan.FromMilliseconds(1500);
                displaySettle.Tick += delegate
                {
                    displaySettle.Stop();
                    WF.Screen[] screens = WF.Screen.AllScreens.OrderByDescending(x => x.Primary).ToArray();
                    bool same = screens.Length == docks.Count;
                    for (int i = 0; same && i < screens.Length; i++) same = screens[i].DeviceName == docks[i].Device;
                    if (same)
                    {
                        for (int i = 0; i < screens.Length; i++)
                        {
                            Rect r = dipOf(screens[i]);
                            docks[i].ScreenDip = r;
                            docks[i].ScreenScale = UI.ScaleOf(screens[i]);
                            if (Layout.V) docks[i].Height = r.Height; else docks[i].Width = r.Width;
                            docks[i].Reposition();
                        }
                        clockWidget.EnsureOnScreen();
                        return;
                    }
                    Log("screens changed: " + docks.Count + " -> " + screens.Length + ", rebuilding docks");
                    rebuildDocks();
                    clockWidget.EnsureOnScreen();
                };
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged += delegate
                {
                    app.Dispatcher.BeginInvoke(new Action(delegate { displaySettle.Stop(); displaySettle.Start(); }));
                };
                AppDomain.CurrentDomain.UnhandledException += delegate { WinKeyHook.Uninstall(); TaskbarCtl.Restore(); };
                Log("running: " + docks.Count + " dock(s), position " + Layout.Side);
                // error di tampilan: catat ke log, app tetap jalan (taskbar tidak "hilang")
                // error yang sama (mis. dari animasi per frame) dicatat paling sering sekali per menit, file maks ~500 KB
                Dictionary<string, DateTime> lastErr = new Dictionary<string, DateTime>();
                app.DispatcherUnhandledException += delegate(object s, DispatcherUnhandledExceptionEventArgs e)
                {
                    e.Handled = true;
                    try
                    {
                        string key = e.Exception.GetType().Name + "|" + e.Exception.Message + "|" + (e.Exception.StackTrace ?? "").Split('\n')[0];
                        DateTime prev;
                        if (lastErr.TryGetValue(key, out prev) && (DateTime.Now - prev).TotalSeconds < 60) return;
                        lastErr[key] = DateTime.Now;
                        string f = System.IO.Path.Combine(Store.Dir, "error.log");
                        if (File.Exists(f) && new FileInfo(f).Length > 500000) File.Delete(f);
                        File.AppendAllText(f, DateTime.Now + "  v" + AppInfo.Version + "  " + e.Exception + Environment.NewLine + Environment.NewLine);
                    }
                    catch { }
                };
                if (!dock.HotkeyOk)
                    tray.ShowBalloonTip(5000, "SlideDock", "Win+Alt+Space is already used by another app.", WF.ToolTipIcon.Warning);
                app.Run();
                GC.KeepAlive(sessWnd);
            }
        }
    }
}

