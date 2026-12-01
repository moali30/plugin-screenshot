// ScreenshotKeeper - خزنة الاسكرين شوت
//
// أداة بسيطة بتحفظ أي اسكرين شوت بتاخدها، وتخليك ترجع تنسخها تاني بكليك واحدة.
//
// Single-file WinForms app. It is written in C# 5 on purpose, so it compiles with
// the csc.exe that ships inside every Windows (.NET Framework 4.x) - no SDK, no
// downloads. See install.bat.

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
[assembly: AssemblyDescription("Keeps your screenshots so you can copy them again later")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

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
    // Main window
    // ------------------------------------------------------------------------
    enum MsgKind { Info, Ok, Warn, Error }

    sealed class MainForm : Form
    {
        readonly Settings settings;
        readonly Library library;
        readonly MessageWindow msgWin;
        readonly NotifyIcon tray;
        readonly ToolStripMenuItem trayAuto;
        readonly Button btnAuto;
        readonly TextBox search;
        readonly ToolStripStatusLabel lblMessage, lblInfo;
        readonly ShotListView list;
        readonly ImageList tiles;
        readonly HashSet<string> tileKeys = new HashSet<string>();
        readonly Label emptyLabel;
        readonly ContextMenuStrip itemMenu;
        readonly ToolStripMenuItem miCopy, miOpen, miRename, miPin, miShow, miDelete;
        readonly WinTimer clipTimer, cleanupTimer, messageTimer, hideTimer;
        readonly ListViewGroup gPinned, gToday, gYesterday, gWeek, gOlder;
        readonly Size tileSize;

        DateTime ignoreClipboardUntil = DateTime.MinValue;
        int clipRetries;
        bool exiting, released, draggingOut, editing, hotkeyOk, syncingAuto;

        public MainForm()
        {
            settings = Settings.Load();
            library = new Library();
            library.Load();

            Text = Program.Title;
            Font = Ui.BaseFont;
            Icon = Ui.AppIcon(32);
            RightToLeft = RightToLeft.Yes;
            RightToLeftLayout = true;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(Ui.S(980), Ui.S(680));
            MinimumSize = new Size(Ui.S(560), Ui.S(380));
            KeyPreview = true;
            BackColor = Color.White;

            // ---- toolbar ----
            ToolTip tips = new ToolTip();

            search = new TextBox();
            search.Width = Ui.S(230);
            search.Margin = new Padding(0, Ui.S(3), 0, 0);
            search.TextChanged += delegate { RefreshList(); };
            search.HandleCreated += delegate { Native.SetCueBanner(search, "دوّر بالاسم..."); };
            tips.SetToolTip(search, "دوّر على صورة باسمها (Ctrl+F)");

            Button btnPaste = MakeButton("لصق صورة");
            btnPaste.Click += delegate { PasteFromClipboard(); };
            tips.SetToolTip(btnPaste, "احفظ الصورة اللي في الحافظة دلوقتي (Ctrl+V)");

            btnAuto = MakeButton("الحفظ التلقائي: شغال");
            btnAuto.Click += delegate { SetAutoCapture(!settings.AutoCapture); };
            tips.SetToolTip(btnAuto, "لما يكون شغال، أي اسكرين شوت تاخدها بتتحفظ هنا لوحدها. دوس عشان توقفه أو تشغله.");

            Button btnFolder = MakeButton("فتح الفولدر");
            btnFolder.Click += delegate { OpenFolder(); };
            tips.SetToolTip(btnFolder, "افتح الفولدر اللي فيه الصور");

            Button btnSettings = MakeButton("الإعدادات");
            btnSettings.Click += delegate { OpenSettings(); };
            tips.SetToolTip(btnSettings, "الاختصار، المسح التلقائي، التشغيل مع الويندوز");

            Label lblSearch = new Label();
            lblSearch.Text = "بحث:";
            lblSearch.AutoSize = true;
            lblSearch.Margin = new Padding(Ui.S(4), Ui.S(6), 0, 0);

            FlowLayoutPanel startGroup = MakeBarGroup();
            startGroup.Dock = DockStyle.Fill;
            startGroup.Controls.Add(lblSearch);
            startGroup.Controls.Add(search);
            startGroup.Controls.Add(btnPaste);
            startGroup.Controls.Add(btnAuto);

            FlowLayoutPanel endGroup = MakeBarGroup();
            endGroup.Controls.Add(btnFolder);
            endGroup.Controls.Add(btnSettings);

            TableLayoutPanel bar = new TableLayoutPanel();
            bar.Dock = DockStyle.Top;
            bar.AutoSize = true;
            bar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            bar.BackColor = Ui.ToolbarBack;
            bar.Padding = new Padding(Ui.S(10), Ui.S(8), Ui.S(10), Ui.S(8));
            bar.ColumnCount = 2;
            bar.RowCount = 1;
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.Controls.Add(startGroup, 0, 0);
            bar.Controls.Add(endGroup, 1, 0);

            Panel barLine = new Panel();
            barLine.Dock = DockStyle.Top;
            barLine.Height = 1;
            barLine.BackColor = Ui.Border;

            // ---- status bar ----
            StatusStrip status = new StatusStrip();
            status.SizingGrip = false;
            status.BackColor = Ui.ToolbarBack;
            lblMessage = new ToolStripStatusLabel();
            lblMessage.Spring = true;
            lblMessage.TextAlign = ContentAlignment.MiddleLeft;
            lblInfo = new ToolStripStatusLabel();
            lblInfo.ForeColor = Color.DimGray;
            status.Items.Add(lblMessage);
            status.Items.Add(lblInfo);

            // ---- list of screenshots ----
            tileSize = Ui.TileSize();
            tiles = new ImageList();
            tiles.ColorDepth = ColorDepth.Depth32Bit;
            tiles.ImageSize = tileSize;

            list = new ShotListView(new Size(tileSize.Width + Ui.S(26), tileSize.Height + Ui.S(50)));
            list.Dock = DockStyle.Fill;
            list.View = View.LargeIcon;
            list.LargeImageList = tiles;
            list.MultiSelect = true;
            list.HideSelection = false;
            list.ShowItemToolTips = true;
            list.LabelWrap = true;
            list.BorderStyle = BorderStyle.None;
            list.BackColor = Color.White;
            list.AllowDrop = true;
            list.ShowGroups = true;

            gPinned = new ListViewGroup("pinned", "مثبتة");
            gToday = new ListViewGroup("today", "النهاردة");
            gYesterday = new ListViewGroup("yesterday", "امبارح");
            gWeek = new ListViewGroup("week", "آخر أسبوع");
            gOlder = new ListViewGroup("older", "أقدم");
            list.Groups.AddRange(new ListViewGroup[] { gPinned, gToday, gYesterday, gWeek, gOlder });

            list.MouseClick += OnListMouseClick;
            list.KeyDown += OnListKeyDown;
            list.AfterLabelEdit += OnAfterLabelEdit;
            list.ItemDrag += OnItemDrag;
            list.DragEnter += OnDragOver;
            list.DragOver += OnDragOver;
            list.DragDrop += OnDragDrop;

            emptyLabel = new Label();
            emptyLabel.Dock = DockStyle.Fill;
            emptyLabel.TextAlign = ContentAlignment.MiddleCenter;
            emptyLabel.ForeColor = Color.DimGray;
            emptyLabel.Font = Ui.BigFont;
            emptyLabel.BackColor = Color.White;
            emptyLabel.AllowDrop = true;
            emptyLabel.Visible = false;
            emptyLabel.DragEnter += OnDragOver;
            emptyLabel.DragOver += OnDragOver;
            emptyLabel.DragDrop += OnDragDrop;

            Panel body = new Panel();
            body.Dock = DockStyle.Fill;
            body.Controls.Add(list);
            body.Controls.Add(emptyLabel);

            // ---- right-click menu on a screenshot ----
            itemMenu = new ContextMenuStrip();
            itemMenu.RightToLeft = RightToLeft.Yes;
            miCopy = MakeMenuItem(itemMenu, "نسخ", "Enter", delegate { CopySelected(); });
            miCopy.Font = new Font(miCopy.Font, FontStyle.Bold);
            miOpen = MakeMenuItem(itemMenu, "فتح الصورة", "", delegate { OpenSelected(); });
            miRename = MakeMenuItem(itemMenu, "تسمية", "F2", delegate { BeginRename(); });
            miPin = MakeMenuItem(itemMenu, "تثبيت فوق", "", delegate { TogglePinSelected(); });
            miShow = MakeMenuItem(itemMenu, "إظهار في الفولدر", "", delegate { ShowSelectedInFolder(); });
            itemMenu.Items.Add(new ToolStripSeparator());
            miDelete = MakeMenuItem(itemMenu, "مسح", "Delete", delegate { DeleteSelected(); });
            itemMenu.Opening += OnItemMenuOpening;
            list.ContextMenuStrip = itemMenu;

            Controls.Add(body);
            Controls.Add(barLine);
            Controls.Add(bar);
            Controls.Add(status);

            // ---- tray icon (next to the clock) ----
            ContextMenuStrip trayMenu = new ContextMenuStrip();
            trayMenu.RightToLeft = RightToLeft.Yes;
            ToolStripMenuItem trayOpen = MakeMenuItem(trayMenu, "فتح", "", delegate { ShowFromTray(); });
            trayOpen.Font = new Font(trayOpen.Font, FontStyle.Bold);
            trayAuto = MakeMenuItem(trayMenu, "احفظ الاسكرين شوت تلقائياً", "", null);
            trayAuto.CheckOnClick = true;
            trayAuto.CheckedChanged += delegate { SetAutoCapture(trayAuto.Checked); };
            MakeMenuItem(trayMenu, "الإعدادات...", "", delegate { OpenSettings(); });
            MakeMenuItem(trayMenu, "فتح الفولدر", "", delegate { OpenFolder(); });
            trayMenu.Items.Add(new ToolStripSeparator());
            MakeMenuItem(trayMenu, "خروج", "", delegate { ExitApp(); });

            tray = new NotifyIcon();
            tray.Icon = Ui.AppIcon(SystemInformation.SmallIconSize.Width);
            tray.Text = Program.Title;
            tray.ContextMenuStrip = trayMenu;
            tray.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) ToggleWindow();
            };
            tray.BalloonTipClicked += delegate { ShowFromTray(); };
            tray.Visible = true;

            // ---- timers ----
            clipTimer = new WinTimer();
            clipTimer.Interval = 300;   // let the screenshot tool finish writing to the clipboard
            clipTimer.Tick += OnClipTimer;

            cleanupTimer = new WinTimer();
            cleanupTimer.Interval = 60 * 60 * 1000;
            cleanupTimer.Tick += delegate { RunCleanup(); };
            cleanupTimer.Start();

            messageTimer = new WinTimer();
            messageTimer.Interval = 6000;
            messageTimer.Tick += delegate { messageTimer.Stop(); lblMessage.Text = ""; };

            hideTimer = new WinTimer();
            hideTimer.Interval = 450;
            hideTimer.Tick += delegate { hideTimer.Stop(); if (Visible) Hide(); };

            // ---- clipboard watcher + global hotkey ----
            msgWin = new MessageWindow();
            msgWin.ClipboardChanged += OnClipboardChanged;
            msgWin.HotkeyPressed += delegate { ToggleWindow(); };

            SetAutoCapture(settings.AutoCapture);
            Startup.Apply(settings.RunAtStartup);
            hotkeyOk = msgWin.SetHotkey(settings.HotkeyMods, settings.HotkeyKey);
            if (!hotkeyOk)
            {
                tray.ShowBalloonTip(8000, Program.Title,
                    "الاختصار " + settings.HotkeyText + " مستخدم في برنامج تاني. غيّره من الإعدادات.",
                    ToolTipIcon.Warning);
            }
            RunCleanup();
            UpdateInfo();
        }

        static Button MakeButton(string text)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Ui.Border;
            b.BackColor = Color.White;
            b.UseVisualStyleBackColor = false;
            b.Cursor = Cursors.Hand;
            b.Padding = new Padding(Ui.S(8), Ui.S(2), Ui.S(8), Ui.S(2));
            b.Margin = new Padding(Ui.S(8), 0, 0, 0);
            return b;
        }

        static FlowLayoutPanel MakeBarGroup()
        {
            FlowLayoutPanel p = new FlowLayoutPanel();
            p.FlowDirection = FlowDirection.LeftToRight;   // mirrored automatically in RTL
            p.WrapContents = false;
            p.AutoSize = true;
            p.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            p.Margin = Padding.Empty;
            return p;
        }

        static ToolStripMenuItem MakeMenuItem(ContextMenuStrip menu, string text, string keys, Action onClick)
        {
            ToolStripMenuItem mi = new ToolStripMenuItem(text);
            if (keys.Length > 0) mi.ShortcutKeyDisplayString = keys;
            if (onClick != null) mi.Click += delegate { onClick(); };
            menu.Items.Add(mi);
            return mi;
        }

        // ---------------- window show / hide ----------------

        public void ShowFromTray()
        {
            if (exiting) return;
            hideTimer.Stop();
            RefreshList();
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            Native.BringToFront(Handle);

            if (list.Visible)
            {
                list.Focus();
                if (list.SelectedItems.Count == 0 && list.Items.Count > 0)
                {
                    // Pre-select the newest screenshot, so Enter copies it right away.
                    ListViewItem newest = list.Items.Cast<ListViewItem>()
                        .OrderByDescending(i => ((Shot)i.Tag).Created).First();
                    newest.Selected = true;
                    newest.Focused = true;
                    newest.EnsureVisible();
                }
            }
        }

        void ToggleWindow()
        {
            if (Visible && WindowState != FormWindowState.Minimized && Native.IsForeground(Handle))
                Hide();
            else
                ShowFromTray();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                // The X button only hides the window; the app keeps saving screenshots.
                e.Cancel = true;
                Hide();
                if (!settings.TrayHintShown)
                {
                    settings.TrayHintShown = true;
                    settings.Save();
                    tray.ShowBalloonTip(8000, Program.Title,
                        "الأداة لسه شغالة هنا جنب الساعة وبتحفظ الاسكرين شوت.\n" +
                        "افتحها بـ " + settings.HotkeyText + " أو بالأيقونة. للخروج: كليك يمين على الأيقونة > خروج.",
                        ToolTipIcon.Info);
                }
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            base.OnFormClosed(e);
            ReleaseResources();
            if (!exiting)
            {
                exiting = true;
                Application.ExitThread();
            }
        }

        public void ExitApp()
        {
            exiting = true;
            ReleaseResources();
            Application.ExitThread();
        }

        void ReleaseResources()
        {
            if (released) return;
            released = true;
            clipTimer.Stop();
            cleanupTimer.Stop();
            hideTimer.Stop();
            messageTimer.Stop();
            tray.Visible = false;
            tray.Dispose();
            msgWin.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) ReleaseResources();
            base.Dispose(disposing);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (editing)
                return base.ProcessCmdKey(ref msg, keyData);

            if (keyData == (Keys.Control | Keys.V))
            {
                bool searchHasFocus = search.Focused;
                if (!searchHasFocus || ClipboardHelper.SafeHasImageOrFiles())
                {
                    PasteFromClipboard();
                    return true;
                }
            }
            else if (keyData == (Keys.Control | Keys.F))
            {
                search.Focus();
                search.SelectAll();
                return true;
            }
            else if (keyData == Keys.Escape)
            {
                if (search.Focused && search.Text.Length > 0)
                    search.Clear();
                else
                    Hide();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        // ---------------- list ----------------

        void RefreshList()
        {
            string q = search.Text.Trim();
            HashSet<string> selected = new HashSet<string>(SelectedShots().Select(s => s.Id));

            IEnumerable<Shot> shots = library.Items;
            if (q.Length > 0) shots = shots.Where(s => s.Matches(q));
            List<Shot> ordered = shots
                .OrderByDescending(s => s.Pinned)
                .ThenByDescending(s => s.Created)
                .ToList();

            Cursor old = Cursor.Current;
            Cursor.Current = Cursors.WaitCursor;
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (Shot s in ordered)
                {
                    EnsureTile(s);
                    ListViewItem it = new ListViewItem(s.DisplayName, s.Id);
                    it.Tag = s;
                    it.Group = GroupFor(s);
                    it.ToolTipText = s.Tooltip;
                    list.Items.Add(it);
                    if (selected.Contains(s.Id)) it.Selected = true;
                }
            }
            finally
            {
                list.EndUpdate();
                Cursor.Current = old;
            }

            bool empty = ordered.Count == 0;
            if (empty)
                emptyLabel.Text = library.Items.Count == 0 ? EmptyText() : "مفيش صور بالاسم ده.";
            emptyLabel.Visible = empty;
            list.Visible = !empty;
            UpdateInfo();
        }

        string EmptyText()
        {
            string first = settings.AutoCapture
                ? "خد اسكرين شوت (Win+Shift+S أو زرار PrtScn) وهتلاقيها اتحفظت هنا لوحدها."
                : "انسخ أي صورة واضغط Ctrl+V هنا عشان تتحفظ.";
            return "لسه مفيش صور هنا.\n\n" + first +
                   "\nوممكن كمان تسحب صور وترميها هنا.\n\n" +
                   "بعد كده: دوس على أي صورة تتنسخ، وروح الصقها مكان ما تحب.";
        }

        ListViewGroup GroupFor(Shot s)
        {
            if (s.Pinned) return gPinned;
            DateTime d = s.Created.Date, today = DateTime.Today;
            if (d >= today) return gToday;
            if (d >= today.AddDays(-1)) return gYesterday;
            if (d >= today.AddDays(-7)) return gWeek;
            return gOlder;
        }

        void EnsureTile(Shot s)
        {
            if (tileKeys.Contains(s.Id)) return;
            tiles.Images.Add(s.Id, ImageUtil.MakeTile(s, tileSize));
            tileKeys.Add(s.Id);
        }

        void RemoveTile(string id)
        {
            if (!tileKeys.Remove(id)) return;
            tiles.Images.RemoveByKey(id);
        }

        List<Shot> SelectedShots()
        {
            return list.SelectedItems.Cast<ListViewItem>().Select(i => (Shot)i.Tag).ToList();
        }

        void SelectShot(Shot s)
        {
            if (s == null) return;
            foreach (ListViewItem it in list.Items)
            {
                bool match = it.Tag == s;
                it.Selected = match;
                if (match)
                {
                    it.Focused = true;
                    it.EnsureVisible();
                }
            }
        }

        void UpdateInfo()
        {
            int n = library.Items.Count;
            lblInfo.Text = string.Format("{0}   •   اختصار الفتح: {1}{2}   •   الحفظ التلقائي: {3}",
                Ui.CountText(n), Ui.Ltr(settings.HotkeyText), hotkeyOk ? "" : " (مش شغال)",
                settings.AutoCapture ? "شغال" : "متوقف");
            string tip = Program.Title + " - " + Ui.CountText(n);
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        void ShowMessage(string text, MsgKind kind)
        {
            lblMessage.Text = text;
            switch (kind)
            {
                case MsgKind.Ok: lblMessage.ForeColor = Ui.OkColor; break;
                case MsgKind.Warn: lblMessage.ForeColor = Ui.WarnColor; break;
                case MsgKind.Error: lblMessage.ForeColor = Ui.ErrorColor; break;
                default: lblMessage.ForeColor = SystemColors.ControlText; break;
            }
            messageTimer.Stop();
            messageTimer.Start();
        }

        // ---------------- mouse & keyboard on the list ----------------

        void OnListMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if ((Control.ModifierKeys & (Keys.Control | Keys.Shift)) != 0) return; // multi-select
            ListViewItem it = list.GetItemAt(e.X, e.Y);
            if (it != null) CopyShot((Shot)it.Tag);
        }

        void OnListKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter) { CopySelected(); e.Handled = true; }
            else if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; }
            else if (e.KeyCode == Keys.F2) { BeginRename(); e.Handled = true; }
            else if (e.KeyCode == Keys.A && e.Control)
            {
                foreach (ListViewItem it in list.Items) it.Selected = true;
                e.Handled = true;
            }
        }

        void OnItemMenuOpening(object sender, System.ComponentModel.CancelEventArgs e)
        {
            List<Shot> sel = SelectedShots();
            if (sel.Count == 0) { e.Cancel = true; return; }
            bool one = sel.Count == 1;
            miCopy.Enabled = one;
            miOpen.Enabled = one;
            miRename.Enabled = one;
            miShow.Enabled = one;
            miPin.Text = sel.All(s => s.Pinned) ? "إلغاء التثبيت" : "تثبيت فوق";
            miDelete.Text = one ? "مسح" : "مسح " + Ui.CountText(sel.Count);
        }

        // ---------------- actions ----------------

        void CopySelected()
        {
            List<Shot> sel = SelectedShots();
            if (sel.Count > 0) CopyShot(sel[0]);
        }

        void CopyShot(Shot s)
        {
            try
            {
                byte[] png = File.ReadAllBytes(s.ImagePath);
                using (MemoryStream ms = new MemoryStream(png))
                using (Image img = Image.FromStream(ms))
                using (Bitmap bmp = new Bitmap(img))
                {
                    DataObject data = new DataObject();
                    data.SetData(DataFormats.Bitmap, true, bmp);
                    data.SetData("PNG", false, new MemoryStream(png));
                    // Don't re-save the image we are putting on the clipboard ourselves.
                    ignoreClipboardUntil = DateTime.UtcNow.AddSeconds(2);
                    Clipboard.SetDataObject(data, true, 10, 100);
                }
                ShowMessage("✓ اتنسخت - روح اعمل Ctrl+V في المكان اللي عايزه", MsgKind.Ok);
                if (settings.HideAfterCopy) hideTimer.Start();
            }
            catch (Exception ex)
            {
                Util.Log(ex);
                ShowMessage("معرفتش أنسخ الصورة: " + ex.Message, MsgKind.Error);
            }
        }

        void PasteFromClipboard()
        {
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    List<string> files = Clipboard.GetFileDropList().Cast<string>()
                        .Where(ClipboardHelper.IsImageFile).ToList();
                    if (files.Count > 0) { ImportFiles(files); return; }
                }
                Bitmap bmp = ClipboardHelper.ReadImage(Clipboard.GetDataObject());
                if (bmp == null)
                {
                    ShowMessage("مفيش صورة في الحافظة. خد اسكرين شوت الأول وبعدين الصقها هنا.", MsgKind.Warn);
                    return;
                }
                using (bmp) AddBitmap(bmp, "", true);
            }
            catch (ExternalException)
            {
                ShowMessage("الحافظة مشغولة دلوقتي، جرّب تاني.", MsgKind.Warn);
            }
        }

        Shot AddBitmap(Bitmap bmp, string name, bool fromUser)
        {
            bool duplicate;
            Shot s;
            try
            {
                s = library.Add(bmp, name, out duplicate);
            }
            catch (Exception ex)
            {
                Util.Log(ex);
                ShowMessage("حصلت مشكلة وأنا بحفظ الصورة: " + ex.Message, MsgKind.Error);
                return null;
            }

            if (duplicate)
            {
                if (fromUser)
                {
                    ShowMessage("الصورة دي محفوظة عندك قبل كده.", MsgKind.Info);
                    if (Visible) { RefreshList(); SelectShot(s); }
                }
                return s;
            }

            if (Visible) { RefreshList(); SelectShot(s); }
            else UpdateInfo();
            ShowMessage("✓ اتحفظت صورة جديدة", MsgKind.Ok);
            return s;
        }

        void ImportFiles(IEnumerable<string> files)
        {
            int added = 0, dup = 0, failed = 0;
            Shot last = null;
            foreach (string f in files)
            {
                if (!ClipboardHelper.IsImageFile(f)) continue;
                try
                {
                    using (Bitmap bmp = ImageUtil.LoadBitmap(f))
                    {
                        bool d;
                        last = library.Add(bmp, Path.GetFileNameWithoutExtension(f), out d);
                        if (d) dup++; else added++;
                    }
                }
                catch (Exception ex)
                {
                    Util.Log(ex);
                    failed++;
                }
            }
            RefreshList();
            SelectShot(last);

            List<string> parts = new List<string>();
            if (added > 0) parts.Add("✓ اتحفظ " + Ui.CountText(added));
            if (dup > 0) parts.Add(Ui.CountText(dup) + " كانت محفوظة قبل كده");
            if (failed > 0) parts.Add(Ui.CountText(failed) + " معرفتش أفتحها");
            if (parts.Count == 0) parts.Add("مفيش صور في الملفات دي");
            ShowMessage(string.Join("  •  ", parts), failed > 0 ? MsgKind.Warn : MsgKind.Ok);
        }

        void DeleteSelected()
        {
            List<Shot> sel = SelectedShots();
            if (sel.Count == 0) return;
            string q = sel.Count == 1 ? "تمسح الصورة دي؟" : "تمسح " + Ui.CountText(sel.Count) + "؟";
            if (sel.Any(s => s.Pinned)) q += "\n(فيهم صور مثبتة)";
            if (!Ui.Ask(this, q)) return;

            foreach (Shot s in sel)
            {
                library.Remove(s);
                RemoveTile(s.Id);
            }
            library.Save();
            RefreshList();
            ShowMessage(sel.Count == 1 ? "اتمسحت" : "اتمسح " + Ui.CountText(sel.Count), MsgKind.Info);
        }

        void TogglePinSelected()
        {
            List<Shot> sel = SelectedShots();
            if (sel.Count == 0) return;
            bool pin = !sel.All(s => s.Pinned);
            foreach (Shot s in sel) s.Pinned = pin;
            library.Save();
            RefreshList();
            ShowMessage(pin ? "اتثبتت فوق، ومش هتتمسح لوحدها" : "اتلغى التثبيت", MsgKind.Info);
        }

        void BeginRename()
        {
            if (list.SelectedItems.Count != 1) return;
            ListViewItem it = list.SelectedItems[0];
            Shot s = (Shot)it.Tag;
            editing = true;
            list.LabelEdit = true;
            it.Text = s.Name;   // start from the real name (empty for unnamed screenshots)
            it.BeginEdit();
        }

        void OnAfterLabelEdit(object sender, LabelEditEventArgs e)
        {
            ListViewItem it = list.Items[e.Item];
            Shot s = (Shot)it.Tag;
            e.CancelEdit = true;   // we set the text ourselves below
            if (e.Label != null)
            {
                s.Name = Library.CleanName(e.Label);
                library.Save();
                ShowMessage(s.Name.Length > 0 ? "✓ اتسمت \"" + s.Name + "\"" : "اتشال الاسم", MsgKind.Ok);
            }
            list.LabelEdit = false;
            editing = false;
            BeginInvoke(new MethodInvoker(delegate
            {
                it.Text = s.DisplayName;
                it.ToolTipText = s.Tooltip;
            }));
        }

        void OpenSelected()
        {
            List<Shot> sel = SelectedShots();
            if (sel.Count == 1) Util.Open(sel[0].ImagePath);
        }

        void ShowSelectedInFolder()
        {
            List<Shot> sel = SelectedShots();
            if (sel.Count == 1) Util.ShowInExplorer(sel[0].ImagePath);
        }

        void OpenFolder()
        {
            Util.Open(Paths.Images);
        }

        void SetAutoCapture(bool on)
        {
            if (syncingAuto) return;
            syncingAuto = true;
            try
            {
                if (settings.AutoCapture != on)
                {
                    settings.AutoCapture = on;
                    settings.Save();
                }
                btnAuto.Text = on ? "الحفظ التلقائي: شغال" : "الحفظ التلقائي: متوقف";
                btnAuto.ForeColor = on ? Ui.OkColor : Ui.WarnColor;
                trayAuto.Checked = on;
                UpdateInfo();
            }
            finally
            {
                syncingAuto = false;
            }
        }

        void OpenSettings()
        {
            ShowFromTray();
            using (SettingsForm f = new SettingsForm(settings))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                f.ApplyTo(settings);
                settings.Save();

                SetAutoCapture(settings.AutoCapture);
                Startup.Apply(settings.RunAtStartup);
                hotkeyOk = msgWin.SetHotkey(settings.HotkeyMods, settings.HotkeyKey);
                if (!hotkeyOk)
                    Ui.Warn(this, "الاختصار " + settings.HotkeyText + " مستخدم في برنامج تاني.\nاختار اختصار غيره من الإعدادات.");
                int removed = RunCleanup();
                RefreshList();
                ShowMessage(removed > 0 ? "✓ اتحفظت الإعدادات، واتمسح " + Ui.CountText(removed) + " قديمة"
                                        : "✓ اتحفظت الإعدادات", MsgKind.Ok);
            }
        }

        int RunCleanup()
        {
            if (settings.RetentionDays <= 0) return 0;
            List<Shot> removed = library.RemoveOlderThan(DateTime.Now.AddDays(-settings.RetentionDays));
            foreach (Shot s in removed) RemoveTile(s.Id);
            if (removed.Count > 0)
            {
                if (Visible) RefreshList();
                else UpdateInfo();
            }
            return removed.Count;
        }

        // ---------------- clipboard watching ----------------

        void OnClipboardChanged(object sender, EventArgs e)
        {
            if (!settings.AutoCapture) return;
            if (DateTime.UtcNow < ignoreClipboardUntil) return;
            clipRetries = 0;
            clipTimer.Stop();
            clipTimer.Start();
        }

        void OnClipTimer(object sender, EventArgs e)
        {
            clipTimer.Stop();
            Bitmap bmp;
            try
            {
                IDataObject data = Clipboard.GetDataObject();
                if (!ClipboardHelper.LooksLikeScreenshot(data)) return;
                bmp = ClipboardHelper.ReadImage(data);
            }
            catch (ExternalException)
            {
                // Another program is holding the clipboard; try again shortly.
                if (++clipRetries <= 5) clipTimer.Start();
                return;
            }
            catch (Exception ex)
            {
                Util.Log(ex);
                return;
            }
            if (bmp == null) return;
            using (bmp) AddBitmap(bmp, "", false);
        }

        // ---------------- drag & drop ----------------

        void OnItemDrag(object sender, ItemDragEventArgs e)
        {
            // Drag screenshots out of the window straight into a chat, an e-mail, a folder...
            string[] paths = SelectedShots().Select(s => s.ImagePath).Where(File.Exists).ToArray();
            if (paths.Length == 0) return;
            DataObject data = new DataObject();
            data.SetData(DataFormats.FileDrop, paths);
            draggingOut = true;
            try { list.DoDragDrop(data, DragDropEffects.Copy); }
            finally { draggingOut = false; }
        }

        void OnDragOver(object sender, DragEventArgs e)
        {
            bool ok = !draggingOut && (ClipboardHelper.HasImageFiles(e.Data) || ClipboardHelper.HasImage(e.Data));
            e.Effect = ok ? DragDropEffects.Copy : DragDropEffects.None;
        }

        void OnDragDrop(object sender, DragEventArgs e)
        {
            if (draggingOut) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Any(ClipboardHelper.IsImageFile))
            {
                ImportFiles(files);
                return;
            }
            Bitmap bmp = ClipboardHelper.ReadImage(e.Data);
            if (bmp != null)
                using (bmp) AddBitmap(bmp, "", true);
        }
    }

    /// <summary>ListView with flicker-free drawing and roomy icon spacing.</summary>
    sealed class ShotListView : ListView
    {
        readonly Size spacing;

        public ShotListView(Size spacing)
        {
            this.spacing = spacing;
            DoubleBuffered = true;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.SetIconSpacing(this, spacing.Width, spacing.Height);
        }
    }

    // ------------------------------------------------------------------------
    // Settings window
    // ------------------------------------------------------------------------
    sealed class SettingsForm : Form
    {
        static readonly int[] RetentionDays = { 0, 7, 14, 30, 60, 90 };
        static readonly string[] RetentionLabels =
            { "أبداً", "بعد أسبوع", "بعد أسبوعين", "بعد شهر", "بعد شهرين", "بعد 3 شهور" };

        readonly CheckBox chkAuto, chkHide, chkStartup, chkCtrl, chkAlt, chkShift, chkWin;
        readonly ComboBox cboRetention, cboKey;
        readonly List<Keys> keyChoices = new List<Keys>();

        public SettingsForm(Settings s)
        {
            Text = "الإعدادات";
            Font = Ui.BaseFont;
            Icon = Ui.AppIcon(32);
            RightToLeft = RightToLeft.Yes;
            RightToLeftLayout = true;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(Ui.S(18));

            FlowLayoutPanel root = new FlowLayoutPanel();
            root.FlowDirection = FlowDirection.TopDown;
            root.WrapContents = false;
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;

            chkAuto = MakeCheck("احفظ أي اسكرين شوت تلقائياً أول ما تاخدها", s.AutoCapture);
            chkHide = MakeCheck("اخفي النافذة بعد ما أنسخ صورة (عشان تلصقها على طول)", s.HideAfterCopy);
            chkStartup = MakeCheck("شغّل الأداة لوحدها مع الويندوز", s.RunAtStartup);
            root.Controls.Add(chkAuto);
            root.Controls.Add(chkHide);
            root.Controls.Add(chkStartup);

            // retention
            FlowLayoutPanel rowRetention = MakeRow();
            rowRetention.Margin = new Padding(0, Ui.S(14), 0, 0);
            rowRetention.Controls.Add(MakeLabel("امسح الصور القديمة:"));
            cboRetention = new ComboBox();
            cboRetention.DropDownStyle = ComboBoxStyle.DropDownList;
            cboRetention.Width = Ui.S(150);
            cboRetention.Items.AddRange(RetentionLabels);
            int ri = Array.IndexOf(RetentionDays, s.RetentionDays);
            cboRetention.SelectedIndex = ri >= 0 ? ri : 3;
            rowRetention.Controls.Add(cboRetention);
            root.Controls.Add(rowRetention);
            root.Controls.Add(MakeNote("الصور المثبتة عمرها ما بتتمسح لوحدها."));

            // hotkey
            FlowLayoutPanel rowHotkey = MakeRow();
            rowHotkey.Margin = new Padding(0, Ui.S(14), 0, 0);
            rowHotkey.Controls.Add(MakeLabel("اختصار فتح الأداة:"));
            FlowLayoutPanel combo = MakeRow();
            combo.RightToLeft = RightToLeft.No;   // key combos read left-to-right: Ctrl + Alt + S
            chkCtrl = MakeCheck("Ctrl", (s.HotkeyMods & Native.MOD_CONTROL) != 0);
            chkAlt = MakeCheck("Alt", (s.HotkeyMods & Native.MOD_ALT) != 0);
            chkShift = MakeCheck("Shift", (s.HotkeyMods & Native.MOD_SHIFT) != 0);
            chkWin = MakeCheck("Win", (s.HotkeyMods & Native.MOD_WIN) != 0);
            cboKey = new ComboBox();
            cboKey.DropDownStyle = ComboBoxStyle.DropDownList;
            cboKey.Width = Ui.S(70);
            for (Keys k = Keys.A; k <= Keys.Z; k++) keyChoices.Add(k);
            for (Keys k = Keys.D0; k <= Keys.D9; k++) keyChoices.Add(k);
            for (Keys k = Keys.F1; k <= Keys.F12; k++) keyChoices.Add(k);
            foreach (Keys k in keyChoices) cboKey.Items.Add(Ui.KeyName(k));
            int ki = keyChoices.IndexOf(s.HotkeyKey);
            cboKey.SelectedIndex = ki >= 0 ? ki : keyChoices.IndexOf(Keys.S);
            foreach (CheckBox c in new[] { chkCtrl, chkAlt, chkShift, chkWin })
            {
                c.Margin = new Padding(0, Ui.S(4), Ui.S(8), 0);
                combo.Controls.Add(c);
            }
            combo.Controls.Add(MakeLabel("+"));
            combo.Controls.Add(cboKey);
            rowHotkey.Controls.Add(combo);
            root.Controls.Add(rowHotkey);

            // buttons
            FlowLayoutPanel rowButtons = MakeRow();
            rowButtons.Margin = new Padding(0, Ui.S(22), 0, 0);
            Button ok = new Button();
            ok.Text = "حفظ";
            ok.AutoSize = true;
            ok.MinimumSize = new Size(Ui.S(96), 0);
            ok.Click += OnOk;
            Button cancel = new Button();
            cancel.Text = "إلغاء";
            cancel.AutoSize = true;
            cancel.MinimumSize = new Size(Ui.S(96), 0);
            cancel.DialogResult = DialogResult.Cancel;
            rowButtons.Controls.Add(ok);
            rowButtons.Controls.Add(cancel);
            root.Controls.Add(rowButtons);

            AcceptButton = ok;
            CancelButton = cancel;
            Controls.Add(root);
        }

        int SelectedMods()
        {
            int m = 0;
            if (chkCtrl.Checked) m |= Native.MOD_CONTROL;
            if (chkAlt.Checked) m |= Native.MOD_ALT;
            if (chkShift.Checked) m |= Native.MOD_SHIFT;
            if (chkWin.Checked) m |= Native.MOD_WIN;
            return m;
        }

        Keys SelectedKey()
        {
            return keyChoices[Math.Max(0, cboKey.SelectedIndex)];
        }

        void OnOk(object sender, EventArgs e)
        {
            Keys k = SelectedKey();
            bool isFunctionKey = k >= Keys.F1 && k <= Keys.F12;
            if (SelectedMods() == 0 && !isFunctionKey)
            {
                Ui.Warn(this, "لازم تختار Ctrl أو Alt (أو الاتنين) مع الحرف،\nعشان الاختصار ميبوظش الكتابة العادية.");
                return;
            }
            DialogResult = DialogResult.OK;
        }

        public void ApplyTo(Settings s)
        {
            s.AutoCapture = chkAuto.Checked;
            s.HideAfterCopy = chkHide.Checked;
            s.RunAtStartup = chkStartup.Checked;
            s.RetentionDays = RetentionDays[Math.Max(0, cboRetention.SelectedIndex)];
            s.HotkeyMods = SelectedMods();
            s.HotkeyKey = SelectedKey();
        }

        static CheckBox MakeCheck(string text, bool value)
        {
            CheckBox c = new CheckBox();
            c.Text = text;
            c.Checked = value;
            c.AutoSize = true;
            c.Margin = new Padding(0, Ui.S(4), 0, Ui.S(4));
            return c;
        }

        static Label MakeLabel(string text)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.Margin = new Padding(0, Ui.S(6), Ui.S(8), 0);
            return l;
        }

        static Label MakeNote(string text)
        {
            Label l = MakeLabel(text);
            l.ForeColor = Color.DimGray;
            l.Margin = new Padding(0, Ui.S(2), 0, 0);
            return l;
        }

        static FlowLayoutPanel MakeRow()
        {
            FlowLayoutPanel p = new FlowLayoutPanel();
            p.FlowDirection = FlowDirection.LeftToRight;  // mirrored automatically in RTL
            p.WrapContents = false;
            p.AutoSize = true;
            p.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            p.Margin = Padding.Empty;
            return p;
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
        public bool AutoCapture = true;
        public bool HideAfterCopy = true;
        public bool RunAtStartup = true;
        public int RetentionDays = 30;
        public int HotkeyMods = Native.MOD_CONTROL | Native.MOD_ALT;
        public Keys HotkeyKey = Keys.S;
        public bool TrayHintShown;

        public string HotkeyText { get { return Ui.FormatHotkey(HotkeyMods, HotkeyKey); } }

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
                        case "HideAfterCopy": s.HideAfterCopy = v == "1"; break;
                        case "RunAtStartup": s.RunAtStartup = v == "1"; break;
                        case "RetentionDays": s.RetentionDays = Math.Max(0, ParseInt(v, s.RetentionDays)); break;
                        case "HotkeyMods": s.HotkeyMods = ParseInt(v, s.HotkeyMods) & 0xF; break;
                        case "HotkeyKey": s.HotkeyKey = (Keys)ParseInt(v, (int)s.HotkeyKey); break;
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
            sb.Append("HideAfterCopy=").Append(HideAfterCopy ? 1 : 0).Append("\r\n");
            sb.Append("RunAtStartup=").Append(RunAtStartup ? 1 : 0).Append("\r\n");
            sb.Append("RetentionDays=").Append(RetentionDays).Append("\r\n");
            sb.Append("HotkeyMods=").Append(HotkeyMods).Append("\r\n");
            sb.Append("HotkeyKey=").Append((int)HotkeyKey).Append("\r\n");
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
            if (d == null) return false;
            if (d.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing")) return false;
            if (d.GetDataPresent(DataFormats.UnicodeText, false) || d.GetDataPresent(DataFormats.Text, false) ||
                d.GetDataPresent(DataFormats.Rtf) || d.GetDataPresent(DataFormats.CommaSeparatedValue) ||
                d.GetDataPresent(DataFormats.FileDrop))
                return false;
            return HasImage(d);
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
        const int WM_CLIPBOARDUPDATE = 0x031D;
        const int WM_HOTKEY = 0x0312;
        const int HotkeyId = 0x5348;

        bool listening, hotkeyRegistered, disposed;

        public event EventHandler ClipboardChanged;
        public event EventHandler HotkeyPressed;

        public MessageWindow()
        {
            CreateParams cp = new CreateParams();
            cp.Caption = "ScreenshotKeeper.MessageWindow";
            CreateHandle(cp);
            listening = Native.AddClipboardListener(Handle);
        }

        public bool SetHotkey(int mods, Keys key)
        {
            ClearHotkey();
            hotkeyRegistered = Native.RegisterHotkey(Handle, HotkeyId, mods, key);
            return hotkeyRegistered;
        }

        void ClearHotkey()
        {
            if (!hotkeyRegistered) return;
            Native.UnregisterHotkey(Handle, HotkeyId);
            hotkeyRegistered = false;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_CLIPBOARDUPDATE)
            {
                EventHandler h = ClipboardChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
            else if (m.Msg == WM_HOTKEY && m.WParam.ToInt64() == HotkeyId)
            {
                EventHandler h = HotkeyPressed;
                if (h != null) h(this, EventArgs.Empty);
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            ClearHotkey();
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

        public static string CountText(int n)
        {
            if (n == 0) return "مفيش صور";
            if (n == 1) return "صورة واحدة";
            if (n == 2) return "صورتين";
            if (n <= 10) return n + " صور";
            return n + " صورة";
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
