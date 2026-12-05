// ScreenshotKeeper - خزنة الاسكرين شوت
//
// أداة بسيطة بتحفظ أي اسكرين شوت أو كلام بتنسخه، وتخليك ترجع تنسخه تاني بكليك واحدة،
// وبتعرض الكلام العربي اللي بيطلع ملخبط (من كلود مثلاً) مظبوط من اليمين.
//
// WinForms app written in C# 5 on purpose, so it compiles with the csc.exe that ships
// inside every Windows (.NET Framework 4.x) - no SDK, no downloads. See install.bat.
//
//   ScreenshotKeeper.cs   entry point, data (screenshots, settings), clipboard, Windows helpers
//   MainForm.cs           the main window: screenshots / copied texts / saved texts
//   Texts.cs              copied-text history and saved texts (with categories)
//   ArabicFormatter.cs    Markdown -> right-to-left HTML and clean plain text
//   ArabicViewerForm.cs   the "show Arabic properly" window
//   Dialogs.cs            settings, saved-text editor, small input box

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using WinTimer = System.Windows.Forms.Timer;

[assembly: AssemblyTitle("ScreenshotKeeper")]
[assembly: AssemblyProduct("ScreenshotKeeper")]
[assembly: AssemblyDescription("Keeps your screenshots and copied texts so you can copy them again later")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

namespace ScreenshotKeeper
{
    // ------------------------------------------------------------------------
    // Entry point
    // ------------------------------------------------------------------------
    static class Program
    {
        public const string AppId = "ScreenshotKeeper";
        public const string Title = "خزنة الاسكرين شوت";

        const string MutexName = "Local\\ScreenshotKeeper.Instance";
        const string ShowEventName = "Local\\ScreenshotKeeper.Show";

        [STAThread]
        static int Main(string[] args)
        {
            if (HasArg(args, "--uninstall"))
            {
                Installer.Uninstall();
                return 0;
            }

            bool createdNew;
            Mutex mutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew)
            {
                // Already running (usually hidden next to the clock): ask it to show its window.
                Native.AllowAnyForeground();
                try
                {
                    using (EventWaitHandle ev = EventWaitHandle.OpenExisting(ShowEventName))
                        ev.Set();
                }
                catch (Exception) { }
                mutex.Close();
                return 0;
            }

            try
            {
                Native.TrySetDpiAware();
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                {
                    Util.Log(e.Exception);
                    Ui.Error(null, "حصل خطأ غير متوقع:\n" + e.Exception.Message +
                                   "\n\nالتفاصيل اتسجلت في:\n" + Paths.ErrorLog);
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
                {
                    Util.Log(e.ExceptionObject as Exception);
                };

                Paths.Ensure();
                if (HasArg(args, "--install"))
                    Installer.Install();

                bool startHidden = HasArg(args, "--hidden");
                using (EventWaitHandle showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName))
                using (TrayApp app = new TrayApp(startHidden, showEvent))
                {
                    Application.Run(app);
                }
            }
            finally
            {
                mutex.ReleaseMutex();
                mutex.Close();
            }
            return 0;
        }

        static bool HasArg(string[] args, string name)
        {
            foreach (string a in args)
                if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    /// <summary>Runs the app from the tray; the main window is only shown on demand.</summary>
    sealed class TrayApp : ApplicationContext
    {
        readonly MainForm form;
        readonly RegisteredWaitHandle showWait;

        public TrayApp(bool startHidden, EventWaitHandle showEvent)
        {
            form = new MainForm();
            SynchronizationContext ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

            // A second copy of the app (desktop icon, start menu) signals this event.
            showWait = ThreadPool.RegisterWaitForSingleObject(showEvent,
                delegate { ui.Post(delegate { form.ShowFromTray(); }, null); },
                null, Timeout.Infinite, false);

            if (!startHidden)
                form.ShowFromTray();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                showWait.Unregister(null);
                form.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------------
    // Data: screenshots and settings
    // ------------------------------------------------------------------------
    sealed class Shot
    {
        public string Id = "";
        public DateTime Created;
        public bool Pinned;
        public string Hash = "";
        public string Name = "";

        public string ImagePath { get { return Path.Combine(Paths.Images, Id + ".png"); } }
        public string ThumbPath { get { return Path.Combine(Paths.Thumbs, Id + ".png"); } }

        public string DisplayName
        {
            get { return Name.Length > 0 ? Name : Ui.FormatShort(Created); }
        }

        public string Tooltip
        {
            get
            {
                string head = Name.Length > 0 ? Name + "\n" : "";
                return head + Ui.FormatLong(Created) + (Pinned ? "  (مثبتة)" : "") +
                       "\nكليك = نسخ   •   كليك يمين = خيارات تانية";
            }
        }

        public bool Matches(string q)
        {
            return Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   DisplayName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    sealed class Library
    {
        const int ThumbMaxW = 440, ThumbMaxH = 300;
        readonly List<Shot> items = new List<Shot>();

        public List<Shot> Items { get { return items; } }

        public void Load()
        {
            items.Clear();
            HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(Paths.LibraryFile))
                {
                    foreach (string line in File.ReadAllLines(Paths.LibraryFile, Encoding.UTF8))
                    {
                        if (line.Length == 0 || line[0] == '#') continue;
                        string[] p = line.Split('\t');
                        long ticks;
                        if (p.Length < 5 || !long.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks))
                            continue;
                        Shot s = new Shot();
                        s.Id = p[0];
                        s.Created = new DateTime(ticks, DateTimeKind.Local);
                        s.Pinned = p[2] == "1";
                        s.Hash = p[3];
                        s.Name = CleanName(p[4]);
                        if (!IsSafeId(s.Id) || known.Contains(s.Id) || !File.Exists(s.ImagePath)) continue;
                        known.Add(s.Id);
                        items.Add(s);
                    }
                }
            }
            catch (Exception ex)
            {
                Util.Log(ex);
            }

            // Pick up PNGs that are in the folder but not in the list (e.g. copied in by hand).
            bool adopted = false;
            try
            {
                foreach (string f in Directory.GetFiles(Paths.Images, "*.png"))
                {
                    string id = Path.GetFileNameWithoutExtension(f);
                    if (!IsSafeId(id) || known.Contains(id)) continue;
                    Shot s = new Shot();
                    s.Id = id;
                    s.Created = File.GetLastWriteTime(f);
                    known.Add(id);
                    items.Add(s);
                    adopted = true;
                }
            }
            catch (Exception ex)
            {
                Util.Log(ex);
            }
            if (adopted) Save();
        }

        public void Save()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("# ScreenshotKeeper library v1: id, created ticks, pinned, pixel hash, name\r\n");
            foreach (Shot s in items)
            {
                sb.Append(s.Id).Append('\t')
                  .Append(s.Created.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\t')
                  .Append(s.Pinned ? "1" : "0").Append('\t')
                  .Append(s.Hash).Append('\t')
                  .Append(CleanName(s.Name)).Append("\r\n");
            }
            Util.WriteAllTextAtomic(Paths.LibraryFile, sb.ToString());
        }

        /// <summary>Saves a new screenshot. If the same picture is already saved, returns that one.</summary>
        public Shot Add(Bitmap bmp, string name, out bool duplicate)
        {
            string hash = ImageUtil.PixelHash(bmp);
            Shot existing = items.FirstOrDefault(x => x.Hash == hash);
            if (existing != null)
            {
                duplicate = true;
                return existing;
            }
            duplicate = false;

            Paths.Ensure();
            DateTime now = DateTime.Now;
            Shot s = new Shot();
            s.Id = NewId(now);
            s.Created = now;
            s.Hash = hash;
            s.Name = CleanName(name);

            bmp.Save(s.ImagePath, ImageFormat.Png);
            try
            {
                using (Bitmap thumb = ImageUtil.MakeThumb(bmp, ThumbMaxW, ThumbMaxH))
                    thumb.Save(s.ThumbPath, ImageFormat.Png);
            }
            catch (Exception ex)
            {
                Util.Log(ex);   // thumbnail gets rebuilt later
            }

            items.Add(s);
            Save();
            return s;
        }

        public void Remove(Shot s)
        {
            items.Remove(s);
            Util.TryDelete(s.ImagePath);
            Util.TryDelete(s.ThumbPath);
        }

        public List<Shot> RemoveOlderThan(DateTime cutoff)
        {
            List<Shot> old = items.Where(s => !s.Pinned && s.Created < cutoff).ToList();
            foreach (Shot s in old) Remove(s);
            if (old.Count > 0) Save();
            return old;
        }

        public static Bitmap LoadThumb(Shot s)
        {
            if (File.Exists(s.ThumbPath))
            {
                try { return ImageUtil.LoadBitmap(s.ThumbPath); }
                catch (Exception) { Util.TryDelete(s.ThumbPath); }
            }
            using (Bitmap full = ImageUtil.LoadBitmap(s.ImagePath))
            {
                Bitmap thumb = ImageUtil.MakeThumb(full, ThumbMaxW, ThumbMaxH);
                try { thumb.Save(s.ThumbPath, ImageFormat.Png); }
                catch (Exception ex) { Util.Log(ex); }
                return thumb;
            }
        }

        public static string CleanName(string name)
        {
            if (name == null) return "";
            StringBuilder sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(char.IsControl(c) ? ' ' : c);
            string r = sb.ToString().Trim();
            return r.Length > 120 ? r.Substring(0, 120) : r;
        }

        static bool IsSafeId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > 80) return false;
            foreach (char c in id)
                if (!(c < 128 && (char.IsLetterOrDigit(c) || c == '-' || c == '_'))) return false;
            return true;
        }

        string NewId(DateTime t)
        {
            string baseId = t.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            string id = baseId;
            int n = 2;
            while (File.Exists(Path.Combine(Paths.Images, id + ".png")) || items.Any(x => x.Id == id))
                id = baseId + "_" + (n++).ToString(CultureInfo.InvariantCulture);
            return id;
        }
    }

    sealed class Settings
    {
        public bool AutoCapture = true;        // screenshots
        public bool AutoCaptureText = true;    // copied text
        public bool HideAfterCopy = true;
        public bool RunAtStartup = true;
        public int RetentionDays = 30;
        public int HotkeyMods = Native.MOD_CONTROL | Native.MOD_ALT;
        public Keys HotkeyKey = Keys.S;
        public int ViewerHotkeyMods = Native.MOD_CONTROL | Native.MOD_ALT;
        public Keys ViewerHotkeyKey = Keys.A;
        public int ViewerZoom = 100;           // percent, on top of the screen scaling
        public int LastTab;
        public bool TrayHintShown;

        public string HotkeyText { get { return Ui.FormatHotkey(HotkeyMods, HotkeyKey); } }
        public string ViewerHotkeyText { get { return Ui.FormatHotkey(ViewerHotkeyMods, ViewerHotkeyKey); } }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (!File.Exists(Paths.SettingsFile)) return s;
                foreach (string raw in File.ReadAllLines(Paths.SettingsFile, Encoding.UTF8))
                {
                    int eq = raw.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = raw.Substring(0, eq).Trim();
                    string v = raw.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "AutoCapture": s.AutoCapture = v == "1"; break;
                        case "AutoCaptureText": s.AutoCaptureText = v == "1"; break;
                        case "HideAfterCopy": s.HideAfterCopy = v == "1"; break;
                        case "RunAtStartup": s.RunAtStartup = v == "1"; break;
                        case "RetentionDays": s.RetentionDays = Math.Max(0, ParseInt(v, s.RetentionDays)); break;
                        case "HotkeyMods": s.HotkeyMods = ParseInt(v, s.HotkeyMods) & 0xF; break;
                        case "HotkeyKey": s.HotkeyKey = (Keys)ParseInt(v, (int)s.HotkeyKey); break;
                        case "ViewerHotkeyMods": s.ViewerHotkeyMods = ParseInt(v, s.ViewerHotkeyMods) & 0xF; break;
                        case "ViewerHotkeyKey": s.ViewerHotkeyKey = (Keys)ParseInt(v, (int)s.ViewerHotkeyKey); break;
                        case "ViewerZoom": s.ViewerZoom = Math.Max(50, Math.Min(300, ParseInt(v, s.ViewerZoom))); break;
                        case "LastTab": s.LastTab = Math.Max(0, Math.Min(2, ParseInt(v, 0))); break;
                        case "TrayHintShown": s.TrayHintShown = v == "1"; break;
                    }
                }
            }
            catch (Exception ex)
            {
                Util.Log(ex);
            }
            return s;
        }

        public void Save()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("AutoCapture=").Append(AutoCapture ? 1 : 0).Append("\r\n");
            sb.Append("AutoCaptureText=").Append(AutoCaptureText ? 1 : 0).Append("\r\n");
            sb.Append("HideAfterCopy=").Append(HideAfterCopy ? 1 : 0).Append("\r\n");
            sb.Append("RunAtStartup=").Append(RunAtStartup ? 1 : 0).Append("\r\n");
            sb.Append("RetentionDays=").Append(RetentionDays).Append("\r\n");
            sb.Append("HotkeyMods=").Append(HotkeyMods).Append("\r\n");
            sb.Append("HotkeyKey=").Append((int)HotkeyKey).Append("\r\n");
            sb.Append("ViewerHotkeyMods=").Append(ViewerHotkeyMods).Append("\r\n");
            sb.Append("ViewerHotkeyKey=").Append((int)ViewerHotkeyKey).Append("\r\n");
            sb.Append("ViewerZoom=").Append(ViewerZoom).Append("\r\n");
            sb.Append("LastTab=").Append(LastTab).Append("\r\n");
            sb.Append("TrayHintShown=").Append(TrayHintShown ? 1 : 0).Append("\r\n");
            try { Util.WriteAllTextAtomic(Paths.SettingsFile, sb.ToString()); }
            catch (Exception ex) { Util.Log(ex); }
        }

        static int ParseInt(string v, int fallback)
        {
            int r;
            return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out r) ? r : fallback;
        }
    }

    static class Paths
    {
        public static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenshotKeeper");
        public static readonly string Images = Path.Combine(Root, "images");
        public static readonly string Thumbs = Path.Combine(Root, "thumbs");
        public static readonly string LibraryFile = Path.Combine(Root, "library.txt");
        public static readonly string SettingsFile = Path.Combine(Root, "settings.txt");
        public static readonly string TextsFile = Path.Combine(Root, "texts.txt");
        public static readonly string SnippetsFile = Path.Combine(Root, "snippets.txt");
        public static readonly string ErrorLog = Path.Combine(Root, "error.log");

        public static void Ensure()
        {
            Directory.CreateDirectory(Images);
            Directory.CreateDirectory(Thumbs);
        }
    }

    // ------------------------------------------------------------------------
    // Clipboard & images
    // ------------------------------------------------------------------------
    static class ClipboardHelper
    {
        static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff" };

        public static bool IsImageFile(string path)
        {
            string ext = Path.GetExtension(path ?? "").ToLowerInvariant();
            return ImageExtensions.Contains(ext) && File.Exists(path);
        }

        public static bool HasImage(IDataObject d)
        {
            return d != null && (d.GetDataPresent("PNG") || d.GetDataPresent(DataFormats.Bitmap) ||
                                 d.GetDataPresent(DataFormats.Dib));
        }

        public static bool HasImageFiles(IDataObject d)
        {
            if (d == null || !d.GetDataPresent(DataFormats.FileDrop)) return false;
            string[] files = d.GetData(DataFormats.FileDrop) as string[];
            return files != null && files.Any(IsImageFile);
        }

        public static bool SafeHasImageOrFiles()
        {
            try { return Clipboard.ContainsImage() || Clipboard.ContainsFileDropList() || HasImage(Clipboard.GetDataObject()); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// For automatic saving we only want real screenshots: a picture with nothing else.
        /// Excel, Word and friends also put a picture on the clipboard when you copy text or
        /// cells - those come together with text, so we skip them. Clipboard managers and
        /// password managers can also ask to be ignored.
        /// </summary>
        public static bool LooksLikeScreenshot(IDataObject d)
        {
            if (d == null || IsPrivate(d)) return false;
            if (d.GetDataPresent(DataFormats.UnicodeText, false) || d.GetDataPresent(DataFormats.Text, false) ||
                d.GetDataPresent(DataFormats.Rtf) || d.GetDataPresent(DataFormats.CommaSeparatedValue) ||
                d.GetDataPresent(DataFormats.FileDrop))
                return false;
            return HasImage(d);
        }

        /// <summary>
        /// Password managers and similar apps mark what they copy so clipboard tools leave it alone.
        /// </summary>
        public static bool IsPrivate(IDataObject d)
        {
            if (d == null) return false;
            if (d.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") ||
                d.GetDataPresent("Clipboard Viewer Ignore"))
                return true;
            try
            {
                if (d.GetDataPresent("CanIncludeInClipboardHistory"))
                {
                    object o = d.GetData("CanIncludeInClipboardHistory");
                    Stream st = o as Stream;
                    if (st != null && st.Length >= 4)
                    {
                        byte[] b = new byte[4];
                        st.Position = 0;
                        st.Read(b, 0, 4);
                        if (BitConverter.ToInt32(b, 0) == 0) return true;
                    }
                }
            }
            catch (Exception) { }
            return false;
        }

        /// <summary>The copied text, or null if there is no (usable) text on the clipboard.</summary>
        public static string ReadText(IDataObject d)
        {
            if (d == null) return null;
            string t = null;
            try
            {
                if (d.GetDataPresent(DataFormats.UnicodeText, false))
                    t = d.GetData(DataFormats.UnicodeText, false) as string;
                if (t == null && d.GetDataPresent(DataFormats.Text, true))
                    t = d.GetData(DataFormats.Text, true) as string;
            }
            catch (Exception)
            {
                return null;
            }
            if (t == null) return null;
            int nul = t.IndexOf('\0');
            if (nul >= 0) t = t.Substring(0, nul);
            return t.Trim().Length == 0 ? null : t;
        }

        public static Bitmap ReadImage(IDataObject d)
        {
            if (d == null) return null;
            Bitmap bmp = null;
            if (d.GetDataPresent("PNG"))
                bmp = FromStreamData(d.GetData("PNG"));
            if (bmp == null && d.GetDataPresent(DataFormats.Bitmap))
            {
                Image img = d.GetData(DataFormats.Bitmap, true) as Image;
                if (img != null)
                {
                    using (img) bmp = ImageUtil.ToArgb(img);
                }
            }
            return bmp;
        }

        static Bitmap FromStreamData(object o)
        {
            Stream s = o as Stream;
            byte[] bytes = o as byte[];
            if (s == null && bytes != null) s = new MemoryStream(bytes);
            if (s == null) return null;
            try
            {
                using (Image img = Image.FromStream(s))
                    return ImageUtil.ToArgb(img);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    static class ImageUtil
    {
        /// <summary>A copy of the image as a plain 32-bit bitmap (not tied to any file or stream).</summary>
        public static Bitmap ToArgb(Image img)
        {
            Bitmap b = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(img, new Rectangle(0, 0, img.Width, img.Height),
                            0, 0, img.Width, img.Height, GraphicsUnit.Pixel);
            }
            return b;
        }

        /// <summary>Loads an image file without keeping the file locked.</summary>
        public static Bitmap LoadBitmap(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            using (MemoryStream ms = new MemoryStream(bytes))
            using (Image img = Image.FromStream(ms))
                return ToArgb(img);
        }

        /// <summary>Fingerprint of the pixels, used to avoid saving the same picture twice.</summary>
        public static string PixelHash(Bitmap bmp)
        {
            Rectangle r = new Rectangle(0, 0, bmp.Width, bmp.Height);
            BitmapData bd = bmp.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = bmp.Width * 4;
                byte[] row = new byte[rowBytes];
                using (SHA1 sha = SHA1.Create())
                {
                    for (int y = 0; y < bmp.Height; y++)
                    {
                        Marshal.Copy(new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride), row, 0, rowBytes);
                        sha.TransformBlock(row, 0, rowBytes, null, 0);
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    StringBuilder sb = new StringBuilder();
                    sb.Append(bmp.Width).Append('x').Append(bmp.Height).Append('-');
                    foreach (byte b in sha.Hash) sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }
            finally
            {
                bmp.UnlockBits(bd);
            }
        }

        public static Bitmap MakeThumb(Image src, int maxW, int maxH)
        {
            Rectangle r = Fit(src.Size, new Rectangle(0, 0, maxW, maxH));
            Bitmap b = new Bitmap(Math.Max(1, r.Width), Math.Max(1, r.Height), PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.DrawImage(src, new Rectangle(0, 0, b.Width, b.Height));
            }
            return b;
        }

        /// <summary>The picture shown in the list: thumbnail centered with a thin frame and shadow.</summary>
        public static Bitmap MakeTile(Shot s, Size size)
        {
            Bitmap tile = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(tile))
            {
                g.Clear(Color.Transparent);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                Rectangle area = new Rectangle(2, 2, size.Width - 5, size.Height - 5);

                Bitmap thumb = null;
                try { thumb = Library.LoadThumb(s); }
                catch (Exception ex) { Util.Log(ex); }

                if (thumb == null)
                {
                    using (Brush bg = new SolidBrush(Color.FromArgb(240, 240, 240)))
                        g.FillRectangle(bg, area);
                    TextRenderer.DrawText(g, "?", Ui.BigFont, area, Color.Gray,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                    return tile;
                }

                using (thumb)
                {
                    Rectangle r = Fit(thumb.Size, area);
                    using (Brush shadow = new SolidBrush(Color.FromArgb(40, 0, 0, 0)))
                        g.FillRectangle(shadow, r.X + 2, r.Y + 2, r.Width, r.Height);
                    using (Brush white = new SolidBrush(Color.White))
                        g.FillRectangle(white, r);
                    g.DrawImage(thumb, r);
                    using (Pen p = new Pen(Color.FromArgb(200, 200, 205)))
                        g.DrawRectangle(p, r.X, r.Y, r.Width - 1, r.Height - 1);
                }
            }
            return tile;
        }

        /// <summary>Largest rectangle with the image's proportions inside <paramref name="box"/> (never enlarged).</summary>
        public static Rectangle Fit(Size img, Rectangle box)
        {
            if (img.Width <= 0 || img.Height <= 0) return box;
            double scale = Math.Min(1.0, Math.Min((double)box.Width / img.Width, (double)box.Height / img.Height));
            int w = Math.Max(1, (int)Math.Round(img.Width * scale));
            int h = Math.Max(1, (int)Math.Round(img.Height * scale));
            return new Rectangle(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h);
        }
    }

    // ------------------------------------------------------------------------
    // Windows integration
    // ------------------------------------------------------------------------

    /// <summary>Hidden window that receives "clipboard changed" and global hotkey messages.</summary>
    sealed class MessageWindow : NativeWindow, IDisposable
    {
        public const int HotkeyOpen = 1;      // show / hide the main window
        public const int HotkeyViewer = 2;    // show the copied Arabic text properly

        const int WM_CLIPBOARDUPDATE = 0x031D;
        const int WM_HOTKEY = 0x0312;
        const int HotkeyIdBase = 0x5340;

        readonly HashSet<int> registered = new HashSet<int>();
        bool listening, disposed;

        public event EventHandler ClipboardChanged;
        public event Action<int> HotkeyPressed;

        public MessageWindow()
        {
            CreateParams cp = new CreateParams();
            cp.Caption = "ScreenshotKeeper.MessageWindow";
            CreateHandle(cp);
            listening = Native.AddClipboardListener(Handle);
        }

        public bool SetHotkey(int which, int mods, Keys key)
        {
            ClearHotkey(which);
            bool ok = Native.RegisterHotkey(Handle, HotkeyIdBase + which, mods, key);
            if (ok) registered.Add(which);
            return ok;
        }

        public void ClearHotkey(int which)
        {
            if (!registered.Remove(which)) return;
            Native.UnregisterHotkey(Handle, HotkeyIdBase + which);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CLIPBOARDUPDATE)
            {
                EventHandler h = ClipboardChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
            else if (m.Msg == WM_HOTKEY)
            {
                int which = (int)(m.WParam.ToInt64() - HotkeyIdBase);
                Action<int> h = HotkeyPressed;
                if (h != null && registered.Contains(which)) h(which);
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            foreach (int which in registered.ToList())
                ClearHotkey(which);
            if (listening) Native.RemoveClipboardListener(Handle);
            DestroyHandle();
        }
    }

    static class Startup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public static void Apply(bool enabled)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (k == null) return;
                    if (enabled)
                        k.SetValue(Program.AppId, "\"" + Application.ExecutablePath + "\" --hidden");
                    else if (k.GetValue(Program.AppId) != null)
                        k.DeleteValue(Program.AppId, false);
                }
            }
            catch (Exception ex)
            {
                Util.Log(ex);
            }
        }
    }

    static class Installer
    {
        static string ShortcutName { get { return Program.Title + ".lnk"; } }

        static string DesktopShortcut
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutName); }
        }

        static string StartMenuShortcut
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), ShortcutName); }
        }

        public static void Install()
        {
            CreateShortcut(DesktopShortcut);
            CreateShortcut(StartMenuShortcut);
        }

        public static void Uninstall()
        {
            Startup.Apply(false);
            Util.TryDelete(DesktopShortcut);
            Util.TryDelete(StartMenuShortcut);
            ArabicViewerForm.RemoveBrowserSettings();
        }

        static void CreateShortcut(string lnkPath)
        {
            object shell = null, lnk = null;
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                shell = Activator.CreateInstance(shellType);
                lnk = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                Type t = lnk.GetType();
                string exe = Application.ExecutablePath;
                t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { exe });
                t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { Path.GetDirectoryName(exe) });
                t.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { "احفظ الاسكرين شوت وارجع انسخها تاني" });
                t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { exe + ",0" });
                t.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
            }
            catch (Exception ex)
            {
                Util.Log(ex);
            }
            finally
            {
                if (lnk != null && Marshal.IsComObject(lnk)) Marshal.FinalReleaseComObject(lnk);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }
    }

    static class Native
    {
        public const int MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8;
        const int MOD_NOREPEAT = 0x4000;
        const int EM_SETCUEBANNER = 0x1501;
        const int LVM_SETICONSPACING = 0x1000 + 53;

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(int dwProcessId);
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        static bool IsWindows { get { return Environment.OSVersion.Platform == PlatformID.Win32NT; } }

        public static void TrySetDpiAware()
        {
            if (!IsWindows) return;
            try { SetProcessDPIAware(); } catch (Exception) { }
        }

        public static void AllowAnyForeground()
        {
            if (!IsWindows) return;
            try { AllowSetForegroundWindow(-1); } catch (Exception) { }
        }

        public static void BringToFront(IntPtr hwnd)
        {
            if (!IsWindows) return;
            try { SetForegroundWindow(hwnd); } catch (Exception) { }
        }

        public static bool IsForeground(IntPtr hwnd)
        {
            if (!IsWindows) return false;
            try { return GetForegroundWindow() == hwnd; } catch (Exception) { return false; }
        }

        public static bool AddClipboardListener(IntPtr hwnd)
        {
            if (!IsWindows) return false;
            try { return AddClipboardFormatListener(hwnd); } catch (Exception) { return false; }
        }

        public static void RemoveClipboardListener(IntPtr hwnd)
        {
            if (!IsWindows) return;
            try { RemoveClipboardFormatListener(hwnd); } catch (Exception) { }
        }

        public static bool RegisterHotkey(IntPtr hwnd, int id, int mods, Keys key)
        {
            if (!IsWindows) return false;
            try { return RegisterHotKey(hwnd, id, (uint)(mods | MOD_NOREPEAT), (uint)key); }
            catch (Exception) { return false; }
        }

        public static void UnregisterHotkey(IntPtr hwnd, int id)
        {
            if (!IsWindows) return;
            try { UnregisterHotKey(hwnd, id); } catch (Exception) { }
        }

        public static void SetCueBanner(TextBox tb, string text)
        {
            if (!IsWindows) return;
            try { SendMessage(tb.Handle, EM_SETCUEBANNER, (IntPtr)1, text); } catch (Exception) { }
        }

        public static void SetIconSpacing(ListView lv, int cx, int cy)
        {
            if (!IsWindows) return;
            try { SendMessage(lv.Handle, LVM_SETICONSPACING, IntPtr.Zero, (IntPtr)((cy << 16) | (cx & 0xFFFF))); }
            catch (Exception) { }
        }
    }

    // ------------------------------------------------------------------------
    // Small helpers
    // ------------------------------------------------------------------------
    static class Ui
    {
        public static readonly float Scale = ComputeScale();
        public static readonly Font BaseFont = new Font("Segoe UI", 10f);
        public static readonly Font BigFont = new Font("Segoe UI", 12f);
        public static readonly Color ToolbarBack = Color.FromArgb(246, 247, 249);
        public static readonly Color Border = Color.FromArgb(218, 220, 226);
        public static readonly Color OkColor = Color.FromArgb(22, 128, 61);
        public static readonly Color WarnColor = Color.FromArgb(180, 83, 9);
        public static readonly Color ErrorColor = Color.FromArgb(185, 28, 28);
        public static readonly Color Accent = Color.FromArgb(37, 99, 235);
        public static readonly Color AccentSoft = Color.FromArgb(232, 240, 254);
        static readonly CultureInfo Culture = MakeCulture();

        public static int S(int px)
        {
            return (int)Math.Round(px * Scale);
        }

        static float ComputeScale()
        {
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                    return Math.Max(1f, g.DpiX / 96f);
            }
            catch (Exception)
            {
                return 1f;
            }
        }

        /// <summary>Size of each picture in the list (Windows limits these to 256px).</summary>
        public static Size TileSize()
        {
            float s = Math.Min(Scale, 256f / 220f);
            return new Size((int)(220 * s), (int)(146 * s));
        }

        static CultureInfo MakeCulture()
        {
            try { return CultureInfo.GetCultureInfo("ar-EG"); }
            catch (Exception) { return CultureInfo.InvariantCulture; }
        }

        public static string FormatShort(DateTime t)
        {
            return t.ToString("dd/MM  h:mm tt", Culture);
        }

        public static string FormatLong(DateTime t)
        {
            return t.ToString("dddd d MMMM yyyy  -  h:mm tt", Culture);
        }

        /// <summary>Arabic counting: zero / one / two / 3-10 / 11+.</summary>
        public static string Count(int n, string zero, string one, string two, string few, string many)
        {
            if (n == 0) return zero;
            if (n == 1) return one;
            if (n == 2) return two;
            if (n <= 10) return n + " " + few;
            return n + " " + many;
        }

        public static string CountText(int n)
        {
            return Count(n, "مفيش صور", "صورة واحدة", "صورتين", "صور", "صورة");
        }

        public static string TextCount(int n)
        {
            return Count(n, "مفيش نصوص", "نص واحد", "نصين", "نصوص", "نص");
        }

        public static string KeyName(Keys k)
        {
            if (k >= Keys.D0 && k <= Keys.D9) return ((int)(k - Keys.D0)).ToString(CultureInfo.InvariantCulture);
            return k.ToString();
        }

        public static string FormatHotkey(int mods, Keys key)
        {
            List<string> parts = new List<string>();
            if ((mods & Native.MOD_CONTROL) != 0) parts.Add("Ctrl");
            if ((mods & Native.MOD_ALT) != 0) parts.Add("Alt");
            if ((mods & Native.MOD_SHIFT) != 0) parts.Add("Shift");
            if ((mods & Native.MOD_WIN) != 0) parts.Add("Win");
            parts.Add(KeyName(key));
            return string.Join("+", parts);
        }

        /// <summary>Multi-line text boxes in .NET Framework ignore Ctrl+A; make it select everything.</summary>
        public static void EnableSelectAll(TextBox tb)
        {
            tb.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Control && e.KeyCode == Keys.A)
                {
                    tb.SelectAll();
                    e.SuppressKeyPress = true;
                }
            };
        }

        /// <summary>Keeps a left-to-right snippet (like "Ctrl+Alt+S") in order inside Arabic text.</summary>
        public static string Ltr(string s)
        {
            return "‪" + s + "‬";
        }

        public static Icon AppIcon(int size)
        {
            try
            {
                using (Stream st = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                {
                    if (st != null) return new Icon(st, new Size(size, size));
                }
            }
            catch (Exception) { }
            return (Icon)SystemIcons.Application.Clone();
        }

        const MessageBoxOptions Rtl = MessageBoxOptions.RtlReading | MessageBoxOptions.RightAlign;

        public static bool Ask(IWin32Window owner, string text)
        {
            return MessageBox.Show(owner, text, Program.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                                   MessageBoxDefaultButton.Button2, Rtl) == DialogResult.Yes;
        }

        public static void Warn(IWin32Window owner, string text)
        {
            MessageBox.Show(owner, text, Program.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning,
                            MessageBoxDefaultButton.Button1, Rtl);
        }

        public static void Error(IWin32Window owner, string text)
        {
            MessageBox.Show(owner, text, Program.Title, MessageBoxButtons.OK, MessageBoxIcon.Error,
                            MessageBoxDefaultButton.Button1, Rtl);
        }
    }

    static class Util
    {
        public static void WriteAllTextAtomic(string path, string text)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(path))
                File.Replace(tmp, path, null);
            else
                File.Move(tmp, path);
        }

        public static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { Log(ex); }
        }

        public static void Open(string path)
        {
            try { Process.Start(path); }
            catch (Exception ex) { Log(ex); }
        }

        public static void ShowInExplorer(string path)
        {
            try { Process.Start("explorer.exe", "/select,\"" + path + "\""); }
            catch (Exception ex) { Log(ex); }
        }

        public static void Log(Exception ex)
        {
            if (ex == null) return;
            try
            {
                Directory.CreateDirectory(Paths.Root);
                FileInfo fi = new FileInfo(Paths.ErrorLog);
                if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
                File.AppendAllText(Paths.ErrorLog,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + ex + "\r\n\r\n",
                    Encoding.UTF8);
            }
            catch (Exception) { }
        }
    }
}
