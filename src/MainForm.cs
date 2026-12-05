// The main window. Three tabs: screenshots, copied texts, and saved texts (by category).

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using WinTimer = System.Windows.Forms.Timer;

namespace ScreenshotKeeper
{
    enum MsgKind { Info, Ok, Warn, Error }

    sealed class MainForm : Form
    {
        const int TabImages = 0, TabTexts = 1, TabSnippets = 2;
        static readonly string[] TabNames = { "الصور", "النصوص", "المحفوظات" };
        static readonly string[] SearchHints = { "دوّر بالاسم...", "دوّر في الكلام...", "دوّر بالاسم أو الكلام..." };

        readonly Settings settings;
        readonly Library library;
        readonly TextHistory texts;
        readonly SnippetStore snippets;
        readonly MessageWindow msgWin;
        readonly ToolTip tips = new ToolTip();
        readonly Font boldFont = new Font(Ui.BaseFont, FontStyle.Bold);

        // ---- window parts ----
        NotifyIcon tray;
        ToolStripMenuItem trayAuto, trayAutoText;
        readonly Button[] tabButtons = new Button[3];
        readonly Control[] pages = new Control[3];
        Button btnViewer, btnAuto, btnPaste, btnFolder, btnAddSnippet, btnClearTexts;
        TextBox search;
        ToolStripStatusLabel lblMessage, lblInfo;
        WinTimer clipTimer, cleanupTimer, messageTimer, hideTimer;

        // ---- screenshots ----
        ShotListView list;
        ImageList tiles;
        readonly HashSet<string> tileKeys = new HashSet<string>();
        Label emptyLabel;
        ToolStripMenuItem miCopy, miOpen, miRename, miPin, miShow, miDelete;
        ListViewGroup gPinned, gToday, gYesterday, gWeek, gOlder;
        Size tileSize;

        // ---- copied texts ----
        PlainListView textList;
        ColumnHeader textColText;
        ListViewGroup tToday, tYesterday, tWeek, tOlder;
        TextBox textPreview;
        Label textEmpty;
        ToolStripMenuItem tmCopy, tmView, tmSave, tmDelete;
        Button tbCopy, tbView, tbSave, tbDelete;

        // ---- saved texts ----
        ListBox catList;
        PlainListView snipList;
        ColumnHeader snipColText;
        TextBox snipPreview;
        Label snipEmpty;
        ToolStripMenuItem smCopy, smView, smEdit, smDelete;
        Button sbCopy, sbView, sbEdit, sbDelete;

        ArabicViewerForm viewer;
        int currentTab = -1;
        string catFilter;   // null: all categories; "": saved texts without a category
        DateTime ignoreClipboardUntil = DateTime.MinValue;
        int clipRetries;
        bool exiting, released, draggingOut, editing, hotkeyOk, viewerHotkeyOk;
        bool syncing, refreshing, fitting, previewPending;

        public MainForm()
        {
            settings = Settings.Load();
            library = new Library();
            library.Load();
            texts = new TextHistory();
            texts.Load();
            snippets = new SnippetStore();
            snippets.Load();

            Text = Program.Title;
            Font = Ui.BaseFont;
            Icon = Ui.AppIcon(32);
            RightToLeft = RightToLeft.Yes;
            RightToLeftLayout = true;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(Ui.S(1000), Ui.S(700));
            MinimumSize = new Size(Ui.S(640), Ui.S(440));
            KeyPreview = true;
            BackColor = Color.White;

            Control bar = BuildToolbar();
            Panel barLine = new Panel();
            barLine.Dock = DockStyle.Top;
            barLine.Height = 1;
            barLine.BackColor = Ui.Border;
            StatusStrip status = BuildStatusBar();

            pages[TabImages] = BuildImagesPage();
            pages[TabTexts] = BuildTextsPage();
            pages[TabSnippets] = BuildSnippetsPage();
            Panel body = new Panel();
            body.Dock = DockStyle.Fill;
            foreach (Control p in pages)
            {
                p.Dock = DockStyle.Fill;
                p.Visible = false;
                body.Controls.Add(p);
            }

            Controls.Add(body);
            Controls.Add(barLine);
            Controls.Add(bar);
            Controls.Add(status);

            BuildTray();

            // ---- timers ----
            clipTimer = new WinTimer();
            clipTimer.Interval = 300;   // let the other program finish writing to the clipboard
            clipTimer.Tick += OnClipTimer;

            cleanupTimer = new WinTimer();
            cleanupTimer.Interval = 60 * 60 * 1000;
            cleanupTimer.Tick += delegate { int t; RunCleanup(out t); };
            cleanupTimer.Start();

            messageTimer = new WinTimer();
            messageTimer.Interval = 6000;
            messageTimer.Tick += delegate { messageTimer.Stop(); lblMessage.Text = ""; };

            hideTimer = new WinTimer();
            hideTimer.Interval = 450;
            hideTimer.Tick += delegate { hideTimer.Stop(); if (Visible) Hide(); };

            // ---- clipboard watcher + global hotkeys ----
            msgWin = new MessageWindow();
            msgWin.ClipboardChanged += OnClipboardChanged;
            msgWin.HotkeyPressed += OnHotkey;

            Startup.Apply(settings.RunAtStartup);
            RegisterHotkeys(true);
            int removedTexts;
            RunCleanup(out removedTexts);
            SwitchTab(settings.LastTab, false);
        }

        // =====================================================================
        // Building the window
        // =====================================================================

        Control BuildToolbar()
        {
            FlowLayoutPanel tabsGroup = MakeBarGroup();
            for (int i = 0; i < 3; i++)
            {
                int index = i;
                Button b = MakeButton(TabNames[i]);
                b.Padding = new Padding(Ui.S(14), Ui.S(3), Ui.S(14), Ui.S(3));
                b.Margin = new Padding(Ui.S(6), 0, 0, 0);
                b.Click += delegate { SwitchTab(index, true); };
                tabButtons[i] = b;
                tabsGroup.Controls.Add(b);
            }
            tips.SetToolTip(tabButtons[TabImages], "الاسكرين شوت والصور اللي اتحفظت (Ctrl+1)");
            tips.SetToolTip(tabButtons[TabTexts], "كل الكلام اللي نسخته (Ctrl+2)");
            tips.SetToolTip(tabButtons[TabSnippets], "النصوص اللي حفظتها بأسماء وفئات (Ctrl+3)");

            btnViewer = MakeButton("عرض العربي مظبوط");
            btnViewer.ForeColor = Ui.Accent;
            btnViewer.Click += delegate { ShowViewerFromClipboard(); };

            Button btnSettings = MakeButton("الإعدادات");
            btnSettings.Click += delegate { OpenSettings(); };
            tips.SetToolTip(btnSettings, "الاختصارات، الحفظ التلقائي، المسح التلقائي، التشغيل مع الويندوز");

            FlowLayoutPanel topEnd = MakeBarGroup();
            topEnd.Controls.Add(btnViewer);
            topEnd.Controls.Add(btnSettings);

            Label lblSearch = new Label();
            lblSearch.Text = "بحث:";
            lblSearch.AutoSize = true;
            lblSearch.Margin = new Padding(Ui.S(4), Ui.S(6), 0, 0);

            search = new TextBox();
            search.Width = Ui.S(230);
            search.Margin = new Padding(0, Ui.S(3), 0, 0);
            search.TextChanged += delegate { if (!syncing) RefreshCurrent(); };
            search.HandleCreated += delegate { UpdateSearchHint(); };

            btnPaste = MakeButton("لصق صورة");
            btnPaste.Click += delegate { PasteFromClipboard(); };
            tips.SetToolTip(btnPaste, "احفظ الصورة اللي في الحافظة دلوقتي (Ctrl+V)");

            btnFolder = MakeButton("فتح الفولدر");
            btnFolder.Click += delegate { OpenFolder(); };
            tips.SetToolTip(btnFolder, "افتح الفولدر اللي فيه الصور");

            btnAddSnippet = MakeButton("إضافة نص جديد");
            btnAddSnippet.Click += delegate { NewSnippet(""); };
            tips.SetToolTip(btnAddSnippet, "احفظ نص جديد باسم وفئة (Ctrl+N)");

            btnClearTexts = MakeButton("مسح كل النصوص");
            btnClearTexts.Click += delegate { ClearTextHistory(); };
            tips.SetToolTip(btnClearTexts, "امسح كل الكلام اللي اتنسخ (المحفوظات مش هتتمسح)");

            btnAuto = MakeButton("");
            btnAuto.Click += delegate { ToggleAutoForTab(); };

            FlowLayoutPanel bottomStart = MakeBarGroup();
            bottomStart.Dock = DockStyle.Fill;
            bottomStart.Margin = new Padding(0, Ui.S(8), 0, 0);
            bottomStart.Controls.Add(lblSearch);
            bottomStart.Controls.Add(search);
            bottomStart.Controls.Add(btnPaste);
            bottomStart.Controls.Add(btnFolder);
            bottomStart.Controls.Add(btnAddSnippet);

            FlowLayoutPanel bottomEnd = MakeBarGroup();
            bottomEnd.Margin = new Padding(0, Ui.S(8), 0, 0);
            bottomEnd.Controls.Add(btnClearTexts);
            bottomEnd.Controls.Add(btnAuto);

            TableLayoutPanel bar = new TableLayoutPanel();
            bar.Dock = DockStyle.Top;
            bar.AutoSize = true;
            bar.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            bar.BackColor = Ui.ToolbarBack;
            bar.Padding = new Padding(Ui.S(10), Ui.S(8), Ui.S(10), Ui.S(8));
            bar.ColumnCount = 2;
            bar.RowCount = 2;
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            bar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            bar.Controls.Add(tabsGroup, 0, 0);
            bar.Controls.Add(topEnd, 1, 0);
            bar.Controls.Add(bottomStart, 0, 1);
            bar.Controls.Add(bottomEnd, 1, 1);
            return bar;
        }

        StatusStrip BuildStatusBar()
        {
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
            return status;
        }

        Control BuildImagesPage()
        {
            tileSize = Ui.TileSize();
            tiles = new ImageList();
            tiles.ColorDepth = ColorDepth.Depth32Bit;
            tiles.ImageSize = tileSize;

            // Not mirrored on purpose: mirroring would flip the screenshots themselves.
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

            emptyLabel = MakeEmptyLabel();
            emptyLabel.AllowDrop = true;
            emptyLabel.DragEnter += OnDragOver;
            emptyLabel.DragOver += OnDragOver;
            emptyLabel.DragDrop += OnDragDrop;

            ContextMenuStrip menu = MakeMenu();
            miCopy = MakeMenuItem(menu, "نسخ", "Enter", delegate { CopySelected(); });
            miCopy.Font = new Font(miCopy.Font, FontStyle.Bold);
            miOpen = MakeMenuItem(menu, "فتح الصورة", "", delegate { OpenSelected(); });
            miRename = MakeMenuItem(menu, "تسمية", "F2", delegate { BeginRename(); });
            miPin = MakeMenuItem(menu, "تثبيت فوق", "", delegate { TogglePinSelected(); });
            miShow = MakeMenuItem(menu, "إظهار في الفولدر", "", delegate { ShowSelectedInFolder(); });
            menu.Items.Add(new ToolStripSeparator());
            miDelete = MakeMenuItem(menu, "مسح", "Delete", delegate { DeleteSelected(); });
            menu.Opening += OnItemMenuOpening;
            list.ContextMenuStrip = menu;

            Panel page = new Panel();
            page.Controls.Add(list);
            page.Controls.Add(emptyLabel);
            return page;
        }

        Control BuildTextsPage()
        {
            textList = MakeDetailsList();
            textColText = textList.Columns.Add("النص", Ui.S(600));
            textList.Columns.Add("الوقت", Ui.S(150));

            tToday = new ListViewGroup("today", "النهاردة");
            tYesterday = new ListViewGroup("yesterday", "امبارح");
            tWeek = new ListViewGroup("week", "آخر أسبوع");
            tOlder = new ListViewGroup("older", "أقدم");
            textList.Groups.AddRange(new ListViewGroup[] { tToday, tYesterday, tWeek, tOlder });

            textList.SelectedIndexChanged += delegate { SchedulePreview(); };
            textList.ItemActivate += delegate { CopySelectedText(); };
            textList.KeyDown += OnTextListKeyDown;
            textList.ItemDrag += delegate { DragTextOut(textList, SelectedTexts().Select(t => t.Text)); };
            textList.Resize += delegate { FitColumns(textList, textColText); };

            ContextMenuStrip menu = MakeMenu();
            tmCopy = MakeMenuItem(menu, "نسخ", "Enter", delegate { CopySelectedText(); });
            tmCopy.Font = new Font(tmCopy.Font, FontStyle.Bold);
            tmView = MakeMenuItem(menu, "اعرضه مظبوط", "", delegate { ViewSelectedText(); });
            tmSave = MakeMenuItem(menu, "احفظه في المحفوظات...", "", delegate { SaveSelectedTextAsSnippet(); });
            menu.Items.Add(new ToolStripSeparator());
            tmDelete = MakeMenuItem(menu, "مسح", "Delete", delegate { DeleteSelectedTexts(); });
            menu.Opening += OnTextMenuOpening;
            textList.ContextMenuStrip = menu;

            textEmpty = MakeEmptyLabel();

            tbCopy = MakeButton("نسخ");
            tbCopy.Font = boldFont;
            tbCopy.Click += delegate { CopySelectedText(); };
            tbView = MakeButton("اعرضه مظبوط");
            tbView.Click += delegate { ViewSelectedText(); };
            tips.SetToolTip(tbView, "اعرض الكلام ده بالعربي مظبوط من اليمين، وانسخه منسّق أو نص عادي");
            tbSave = MakeButton("احفظه في المحفوظات");
            tbSave.Click += delegate { SaveSelectedTextAsSnippet(); };
            tips.SetToolTip(tbSave, "احفظ الكلام ده باسم وفئة عشان ميتمسحش ويبقى سهل تلاقيه");
            tbDelete = MakeButton("مسح");
            tbDelete.Click += delegate { DeleteSelectedTexts(); };

            Panel pane = MakePreviewPane(out textPreview, tbCopy, tbView, tbSave, tbDelete);
            return MakeListPage(textList, textEmpty, pane);
        }

        Control BuildSnippetsPage()
        {
            snipList = MakeDetailsList();
            snipList.ShowGroups = false;
            snipList.Columns.Add("الاسم", Ui.S(220));
            snipColText = snipList.Columns.Add("النص", Ui.S(400));
            snipList.Columns.Add("الفئة", Ui.S(140));

            snipList.SelectedIndexChanged += delegate { SchedulePreview(); };
            snipList.ItemActivate += delegate { CopySelectedSnippet(); };
            snipList.KeyDown += OnSnipListKeyDown;
            snipList.ItemDrag += delegate { DragTextOut(snipList, SelectedSnippets().Select(s => s.Text)); };
            snipList.Resize += delegate { FitColumns(snipList, snipColText); };

            ContextMenuStrip menu = MakeMenu();
            smCopy = MakeMenuItem(menu, "نسخ", "Enter", delegate { CopySelectedSnippet(); });
            smCopy.Font = new Font(smCopy.Font, FontStyle.Bold);
            smView = MakeMenuItem(menu, "اعرضه مظبوط", "", delegate { ViewSelectedSnippet(); });
            smEdit = MakeMenuItem(menu, "تعديل", "F2", delegate { EditSelectedSnippet(); });
            menu.Items.Add(new ToolStripSeparator());
            smDelete = MakeMenuItem(menu, "مسح", "Delete", delegate { DeleteSelectedSnippets(); });
            menu.Opening += OnSnipMenuOpening;
            snipList.ContextMenuStrip = menu;

            snipEmpty = MakeEmptyLabel();

            sbCopy = MakeButton("نسخ");
            sbCopy.Font = boldFont;
            sbCopy.Click += delegate { CopySelectedSnippet(); };
            sbView = MakeButton("اعرضه مظبوط");
            sbView.Click += delegate { ViewSelectedSnippet(); };
            sbEdit = MakeButton("تعديل");
            sbEdit.Click += delegate { EditSelectedSnippet(); };
            sbDelete = MakeButton("مسح");
            sbDelete.Click += delegate { DeleteSelectedSnippets(); };

            Panel pane = MakePreviewPane(out snipPreview, sbCopy, sbView, sbEdit, sbDelete);
            Control listPage = MakeListPage(snipList, snipEmpty, pane);

            // ---- categories ----
            catList = new ListBox();
            catList.Dock = DockStyle.Fill;
            catList.BorderStyle = BorderStyle.None;
            catList.IntegralHeight = false;
            catList.BackColor = Ui.ToolbarBack;
            catList.DrawMode = DrawMode.OwnerDrawFixed;
            catList.ItemHeight = Ui.S(32);
            catList.DrawItem += OnDrawCategory;
            catList.SelectedIndexChanged += OnCategoryChanged;
            catList.MouseDown += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Right) return;
                int i = catList.IndexFromPoint(e.Location);
                if (i >= 0) catList.SelectedIndex = i;
            };

            ContextMenuStrip catMenu = MakeMenu();
            MakeMenuItem(catMenu, "تغيير اسم الفئة...", "", delegate { RenameCategory(); });
            MakeMenuItem(catMenu, "مسح الفئة (النصوص بتفضل)", "", delegate { DeleteCategory(); });
            catMenu.Opening += delegate(object sender, CancelEventArgs e)
            {
                CatEntry c = catList.SelectedItem as CatEntry;
                if (c == null || string.IsNullOrEmpty(c.Value)) e.Cancel = true;
            };
            catList.ContextMenuStrip = catMenu;

            Label catHeader = new Label();
            catHeader.Text = "الفئات";
            catHeader.Dock = DockStyle.Top;
            catHeader.AutoSize = false;
            catHeader.Height = Ui.S(36);
            catHeader.Padding = new Padding(Ui.S(12), 0, Ui.S(12), 0);
            catHeader.TextAlign = ContentAlignment.MiddleLeft;
            catHeader.Font = boldFont;
            catHeader.ForeColor = Color.DimGray;

            Label catHint = new Label();
            catHint.Text = "الفئة بتتعمل لوحدها لما تكتب اسمها وانت بتحفظ نص.\nكليك يمين على أي فئة عشان تغيّر اسمها.";
            catHint.Dock = DockStyle.Bottom;
            catHint.AutoSize = false;
            catHint.Height = Ui.S(84);
            catHint.Padding = new Padding(Ui.S(12), Ui.S(6), Ui.S(12), Ui.S(6));
            catHint.ForeColor = Color.DimGray;

            Panel catPane = new Panel();
            catPane.Dock = DockStyle.Fill;
            catPane.Margin = Padding.Empty;
            catPane.BackColor = Ui.ToolbarBack;
            catPane.Controls.Add(catList);
            catPane.Controls.Add(catHeader);
            catPane.Controls.Add(catHint);

            Panel line = new Panel();
            line.Dock = DockStyle.Fill;
            line.Margin = Padding.Empty;
            line.BackColor = Ui.Border;

            listPage.Dock = DockStyle.Fill;
            listPage.Margin = Padding.Empty;

            // A table, because it puts the first column on the right in a right-to-left window.
            TableLayoutPanel t = new TableLayoutPanel();
            t.Margin = Padding.Empty;
            t.Padding = Padding.Empty;
            t.ColumnCount = 3;
            t.RowCount = 1;
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Ui.S(220)));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 1));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            t.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            t.Controls.Add(catPane, 0, 0);
            t.Controls.Add(line, 1, 0);
            t.Controls.Add(listPage, 2, 0);
            return t;
        }

        void BuildTray()
        {
            ContextMenuStrip trayMenu = MakeMenu();
            ToolStripMenuItem trayOpen = MakeMenuItem(trayMenu, "فتح", "", delegate { ShowFromTray(); });
            trayOpen.Font = new Font(trayOpen.Font, FontStyle.Bold);
            MakeMenuItem(trayMenu, "عرض العربي مظبوط", "", delegate { ShowViewerFromClipboard(); });
            trayMenu.Items.Add(new ToolStripSeparator());
            trayAuto = MakeMenuItem(trayMenu, "احفظ الاسكرين شوت تلقائياً", "", null);
            trayAuto.CheckOnClick = true;
            trayAuto.CheckedChanged += delegate { SetAuto(true, trayAuto.Checked); };
            trayAutoText = MakeMenuItem(trayMenu, "احفظ النصوص تلقائياً", "", null);
            trayAutoText.CheckOnClick = true;
            trayAutoText.CheckedChanged += delegate { SetAuto(false, trayAutoText.Checked); };
            MakeMenuItem(trayMenu, "الإعدادات...", "", delegate { OpenSettings(); });
            MakeMenuItem(trayMenu, "فتح فولدر الصور", "", delegate { OpenFolder(); });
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
        }

        // ---- small builders ----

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

        static ContextMenuStrip MakeMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.RightToLeft = RightToLeft.Yes;
            return menu;
        }

        static ToolStripMenuItem MakeMenuItem(ContextMenuStrip menu, string text, string keys, Action onClick)
        {
            ToolStripMenuItem mi = new ToolStripMenuItem(text);
            if (keys.Length > 0) mi.ShortcutKeyDisplayString = keys;
            if (onClick != null) mi.Click += delegate { onClick(); };
            menu.Items.Add(mi);
            return mi;
        }

        static Label MakeEmptyLabel()
        {
            Label l = new Label();
            l.Dock = DockStyle.Fill;
            l.TextAlign = ContentAlignment.MiddleCenter;
            l.ForeColor = Color.DimGray;
            l.Font = Ui.BigFont;
            l.BackColor = Color.White;
            l.Visible = false;
            return l;
        }

        static PlainListView MakeDetailsList()
        {
            PlainListView lv = new PlainListView();
            lv.Dock = DockStyle.Fill;
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lv.MultiSelect = true;
            lv.HideSelection = false;
            lv.BorderStyle = BorderStyle.None;
            lv.BackColor = Color.White;
            lv.ShowGroups = true;
            lv.RightToLeftLayout = true;   // columns start from the right
            return lv;
        }

        Panel MakePreviewPane(out TextBox box, params Button[] buttons)
        {
            Panel pane = new Panel();
            pane.Dock = DockStyle.Bottom;
            pane.Height = Ui.S(230);
            pane.BackColor = Ui.ToolbarBack;
            pane.Padding = new Padding(Ui.S(10), Ui.S(8), Ui.S(10), Ui.S(8));

            box = new TextBox();
            box.Multiline = true;
            box.ReadOnly = true;
            box.WordWrap = true;
            box.ScrollBars = ScrollBars.Vertical;
            box.BackColor = Color.White;
            box.BorderStyle = BorderStyle.FixedSingle;
            box.Dock = DockStyle.Fill;
            Ui.EnableSelectAll(box);

            FlowLayoutPanel row = MakeBarGroup();
            row.Dock = DockStyle.Bottom;
            row.Padding = new Padding(0, Ui.S(8), 0, 0);
            foreach (Button b in buttons) row.Controls.Add(b);
            Label hint = new Label();
            hint.Text = "دبل كليك أو Enter بينسخ على طول";
            hint.AutoSize = true;
            hint.ForeColor = Color.DimGray;
            hint.Margin = new Padding(Ui.S(16), Ui.S(6), 0, 0);
            row.Controls.Add(hint);

            pane.Controls.Add(box);
            pane.Controls.Add(row);
            return pane;
        }

        static Control MakeListPage(Control listView, Label empty, Panel previewPane)
        {
            Panel holder = new Panel();
            holder.Dock = DockStyle.Fill;
            holder.Controls.Add(listView);
            holder.Controls.Add(empty);

            Splitter splitter = new Splitter();
            splitter.Dock = DockStyle.Bottom;
            splitter.Height = Math.Max(3, Ui.S(4));
            splitter.BackColor = Ui.Border;
            splitter.MinSize = Ui.S(110);
            splitter.MinExtra = Ui.S(120);

            Panel page = new Panel();
            page.Controls.Add(holder);
            page.Controls.Add(splitter);
            page.Controls.Add(previewPane);
            return page;
        }

        // =====================================================================
        // Tabs, window show / hide, keyboard
        // =====================================================================

        void SwitchTab(int tab, bool focusList)
        {
            if (tab < 0 || tab > 2) tab = TabImages;
            if (tab != currentTab && search.Text.Length > 0)
            {
                syncing = true;
                try { search.Clear(); }
                finally { syncing = false; }
            }
            currentTab = tab;

            for (int i = 0; i < 3; i++)
            {
                bool active = i == tab;
                Button b = tabButtons[i];
                b.BackColor = active ? Ui.AccentSoft : Color.White;
                b.ForeColor = active ? Ui.Accent : SystemColors.ControlText;
                b.FlatAppearance.BorderColor = active ? Ui.Accent : Ui.Border;
                b.Font = active ? boldFont : Ui.BaseFont;
            }
            pages[tab].Visible = true;
            for (int i = 0; i < 3; i++)
                if (i != tab) pages[i].Visible = false;

            btnPaste.Visible = tab == TabImages;
            btnFolder.Visible = tab == TabImages;
            btnAddSnippet.Visible = tab == TabSnippets;
            btnClearTexts.Visible = tab == TabTexts;
            btnAuto.Visible = tab != TabSnippets;
            UpdateSearchHint();
            SyncAuto();

            if (settings.LastTab != tab)
            {
                settings.LastTab = tab;
                settings.Save();
            }
            if (Visible) RefreshCurrent();
            else UpdateInfo();
            if (focusList) FocusCurrentList();
        }

        void UpdateSearchHint()
        {
            if (currentTab < 0) return;
            if (search.IsHandleCreated) Native.SetCueBanner(search, SearchHints[currentTab]);
            tips.SetToolTip(search, SearchHints[currentTab].TrimEnd('.') + " (Ctrl+F)");
        }

        ListView CurrentList()
        {
            if (currentTab == TabTexts) return textList;
            if (currentTab == TabSnippets) return snipList;
            return list;
        }

        void FocusCurrentList()
        {
            ListView lv = CurrentList();
            if (!lv.Visible) return;
            lv.Focus();
            if (lv.SelectedItems.Count > 0 || lv.Items.Count == 0) return;

            // Pre-select the newest item, so Enter copies it right away.
            ListViewItem first = currentTab == TabImages
                ? lv.Items.Cast<ListViewItem>().OrderByDescending(i => ((Shot)i.Tag).Created).First()
                : lv.Items[0];
            first.Selected = true;
            first.Focused = true;
            first.EnsureVisible();
        }

        public void ShowFromTray()
        {
            if (exiting) return;
            hideTimer.Stop();
            RefreshCurrent();
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            Native.BringToFront(Handle);
            FocusCurrentList();
        }

        void ToggleWindow()
        {
            if (Visible && WindowState != FormWindowState.Minimized && Native.IsForeground(Handle))
                Hide();
            else
                ShowFromTray();
        }

        void OnHotkey(int which)
        {
            if (which == MessageWindow.HotkeyViewer) ShowViewerFromClipboard();
            else ToggleWindow();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                // The X button only hides the window; the app keeps saving in the background.
                e.Cancel = true;
                Hide();
                if (!settings.TrayHintShown)
                {
                    settings.TrayHintShown = true;
                    settings.Save();
                    tray.ShowBalloonTip(8000, Program.Title,
                        "الأداة لسه شغالة هنا جنب الساعة وبتحفظ الاسكرين شوت والنصوص.\n" +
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
            if (viewer != null && !viewer.IsDisposed)
            {
                viewer.AllowClose = true;
                viewer.Close();
                viewer.Dispose();
            }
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
                if (!search.Focused)
                {
                    if (currentTab == TabImages) PasteFromClipboard();
                    else if (currentTab == TabTexts) PasteTextFromClipboard();
                    else NewSnippetFromClipboard();
                    return true;
                }
                if (currentTab == TabImages && ClipboardHelper.SafeHasImageOrFiles())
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
            else if (keyData == (Keys.Control | Keys.D1) || keyData == (Keys.Control | Keys.NumPad1))
            {
                SwitchTab(TabImages, true);
                return true;
            }
            else if (keyData == (Keys.Control | Keys.D2) || keyData == (Keys.Control | Keys.NumPad2))
            {
                SwitchTab(TabTexts, true);
                return true;
            }
            else if (keyData == (Keys.Control | Keys.D3) || keyData == (Keys.Control | Keys.NumPad3))
            {
                SwitchTab(TabSnippets, true);
                return true;
            }
            else if (keyData == (Keys.Control | Keys.N))
            {
                NewSnippet("");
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

        // =====================================================================
        // Status bar, counts, messages
        // =====================================================================

        void RefreshCurrent()
        {
            if (currentTab == TabTexts) RefreshTexts();
            else if (currentTab == TabSnippets) RefreshSnippets();
            else RefreshImages();
        }

        void UpdateInfo()
        {
            int[] counts = { library.Items.Count, texts.Items.Count, snippets.Items.Count };
            for (int i = 0; i < 3; i++)
                tabButtons[i].Text = TabNames[i] + "  (" + counts[i] + ")";

            lblInfo.Text = string.Format("فتح الأداة: {0}{1}   •   عرض العربي مظبوط: {2}{3}",
                Ui.Ltr(settings.HotkeyText), hotkeyOk ? "" : " (مش شغال)",
                Ui.Ltr(settings.ViewerHotkeyText), viewerHotkeyOk ? "" : " (مش شغال)");
            tips.SetToolTip(btnViewer,
                "انسخ أي كلام عربي ملخبط (من كلود مثلاً) ودوس هنا أو " + Ui.Ltr(settings.ViewerHotkeyText) +
                "\nهيظهر مظبوط من اليمين، وتقدر تنسخه منسّق لـ Word أو نص عادي لواتساب");

            string tip = Program.Title + " - " + Ui.CountText(counts[0]) + "، " + Ui.TextCount(counts[1]);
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

        /// <summary>English text keeps its own order inside the right-to-left lists.</summary>
        static string DisplayLine(string s)
        {
            return TextUtil.HasArabic(s) ? s : Ui.Ltr(s);
        }

        static ListViewGroup DateGroup(DateTime created, ListViewGroup today, ListViewGroup yesterday,
                                       ListViewGroup week, ListViewGroup older)
        {
            DateTime d = created.Date, now = DateTime.Today;
            if (d >= now) return today;
            if (d >= now.AddDays(-1)) return yesterday;
            if (d >= now.AddDays(-7)) return week;
            return older;
        }

        static void SelectTag(ListView lv, object tag)
        {
            if (tag == null) return;
            foreach (ListViewItem it in lv.Items)
            {
                bool match = it.Tag == tag;
                it.Selected = match;
                if (match)
                {
                    it.Focused = true;
                    it.EnsureVisible();
                }
            }
        }

        static void SelectAll(ListView lv)
        {
            lv.BeginUpdate();
            try
            {
                foreach (ListViewItem it in lv.Items) it.Selected = true;
            }
            finally
            {
                lv.EndUpdate();
            }
        }

        void FitColumns(ListView lv, ColumnHeader fill)
        {
            if (fitting) return;
            fitting = true;
            try
            {
                int others = 0;
                foreach (ColumnHeader c in lv.Columns)
                    if (c != fill) others += c.Width;
                int w = lv.ClientSize.Width - others - 2;
                if (w >= Ui.S(120) && fill.Width != w) fill.Width = w;
            }
            finally
            {
                fitting = false;
            }
        }

        // ---- the text preview under the lists ----

        void SchedulePreview()
        {
            if (refreshing) return;
            if (!IsHandleCreated) { UpdatePreviews(); return; }
            if (previewPending) return;
            previewPending = true;
            BeginInvoke(new MethodInvoker(delegate
            {
                previewPending = false;
                UpdatePreviews();
            }));
        }

        void UpdatePreviews()
        {
            List<TextItem> t = SelectedTexts();
            SetPreview(textPreview, t.Count > 0 ? t[0].Text : "");
            tbCopy.Enabled = t.Count > 0;
            tbView.Enabled = tbSave.Enabled = t.Count == 1;
            tbDelete.Enabled = t.Count > 0;

            List<Snippet> s = SelectedSnippets();
            SetPreview(snipPreview, s.Count > 0 ? s[0].Text : "");
            sbCopy.Enabled = s.Count > 0;
            sbView.Enabled = sbEdit.Enabled = s.Count == 1;
            sbDelete.Enabled = s.Count > 0;
        }

        static void SetPreview(TextBox box, string text)
        {
            string t = (text ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
            if (t.Length > 100000) t = t.Substring(0, 100000) + "\r\n…";
            RightToLeft dir = t.Length == 0 || TextUtil.HasArabic(t) ? RightToLeft.Yes : RightToLeft.No;
            if (box.RightToLeft != dir) box.RightToLeft = dir;
            if (box.Text != t)
            {
                box.Text = t;
                box.SelectionStart = 0;
                box.SelectionLength = 0;
            }
        }

        // =====================================================================
        // Tab 1: screenshots
        // =====================================================================

        void RefreshImages()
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
                emptyLabel.Text = library.Items.Count == 0 ? ImagesEmptyText() : "مفيش صور بالاسم ده.";
            emptyLabel.Visible = empty;
            list.Visible = !empty;
            UpdateInfo();
        }

        string ImagesEmptyText()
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
            return DateGroup(s.Created, gToday, gYesterday, gWeek, gOlder);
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
            else if (e.KeyCode == Keys.C && e.Control) { CopySelected(); e.Handled = true; }
            else if (e.KeyCode == Keys.A && e.Control) { SelectAll(list); e.Handled = true; }
        }

        void OnItemMenuOpening(object sender, CancelEventArgs e)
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

            bool showing = Visible && currentTab == TabImages;
            if (duplicate)
            {
                if (fromUser)
                {
                    ShowMessage("الصورة دي محفوظة عندك قبل كده.", MsgKind.Info);
                    if (showing) { RefreshImages(); SelectTag(list, s); }
                }
                return s;
            }

            if (showing) { RefreshImages(); SelectTag(list, s); }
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
            if (currentTab != TabImages) SwitchTab(TabImages, false);
            RefreshImages();
            SelectTag(list, last);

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
            RefreshImages();
            ShowMessage(sel.Count == 1 ? "اتمسحت" : "اتمسح " + Ui.CountText(sel.Count), MsgKind.Info);
        }

        void TogglePinSelected()
        {
            List<Shot> sel = SelectedShots();
            if (sel.Count == 0) return;
            bool pin = !sel.All(s => s.Pinned);
            foreach (Shot s in sel) s.Pinned = pin;
            library.Save();
            RefreshImages();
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

        // ---- drag & drop ----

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

        void DragTextOut(ListView lv, IEnumerable<string> items)
        {
            List<string> all = items.ToList();
            if (all.Count == 0) return;
            DataObject data = new DataObject();
            data.SetData(DataFormats.UnicodeText, true, NormalizeNewLines(string.Join("\n\n", all)));
            draggingOut = true;
            try { lv.DoDragDrop(data, DragDropEffects.Copy); }
            finally { draggingOut = false; }
        }

        // =====================================================================
        // Tab 2: copied texts
        // =====================================================================

        void RefreshTexts()
        {
            string q = search.Text.Trim();
            HashSet<long> selected = new HashSet<long>(SelectedTexts().Select(t => t.Id));

            IEnumerable<TextItem> items = texts.Items;
            if (q.Length > 0) items = items.Where(t => t.Text.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
            List<TextItem> ordered = items.OrderByDescending(t => t.Created).ToList();

            refreshing = true;
            textList.BeginUpdate();
            try
            {
                textList.Items.Clear();
                ListViewItem[] rows = new ListViewItem[ordered.Count];
                for (int i = 0; i < rows.Length; i++)
                {
                    TextItem t = ordered[i];
                    ListViewItem it = new ListViewItem(DisplayLine(t.Preview));
                    it.SubItems.Add(Ui.FormatShort(t.Created));
                    it.Tag = t;
                    it.Group = DateGroup(t.Created, tToday, tYesterday, tWeek, tOlder);
                    rows[i] = it;
                }
                textList.Items.AddRange(rows);
                if (selected.Count > 0)
                {
                    foreach (ListViewItem it in textList.Items)
                        if (selected.Contains(((TextItem)it.Tag).Id)) it.Selected = true;
                }
            }
            finally
            {
                textList.EndUpdate();
                refreshing = false;
            }

            bool empty = ordered.Count == 0;
            if (empty)
                textEmpty.Text = texts.Items.Count == 0 ? TextsEmptyText() : "مفيش نصوص فيها الكلام ده.";
            textEmpty.Visible = empty;
            textList.Visible = !empty;
            FitColumns(textList, textColText);
            UpdatePreviews();
            UpdateInfo();
        }

        string TextsEmptyText()
        {
            string first = settings.AutoCaptureText
                ? "أي كلام تنسخه (Ctrl+C) من أي مكان هيتحفظ هنا لوحده."
                : "الحفظ التلقائي للنصوص متوقف. شغّله من الزرار اللي فوق،\nأو انسخ أي كلام واضغط Ctrl+V هنا.";
            return "لسه مفيش نصوص هنا.\n\n" + first +
                   "\n\nبعد كده: دبل كليك على أي نص يتنسخ تاني.\n" +
                   "ولو الكلام العربي ملخبط: اختاره ودوس \"اعرضه مظبوط\".";
        }

        List<TextItem> SelectedTexts()
        {
            return textList.SelectedItems.Cast<ListViewItem>().Select(i => (TextItem)i.Tag).ToList();
        }

        void OnTextListKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete) { DeleteSelectedTexts(); e.Handled = true; }
            else if (e.KeyCode == Keys.C && e.Control) { CopySelectedText(); e.Handled = true; }
            else if (e.KeyCode == Keys.A && e.Control) { SelectAll(textList); e.Handled = true; }
        }

        void OnTextMenuOpening(object sender, CancelEventArgs e)
        {
            List<TextItem> sel = SelectedTexts();
            if (sel.Count == 0) { e.Cancel = true; return; }
            bool one = sel.Count == 1;
            tmCopy.Text = one ? "نسخ" : "نسخ الـ " + Ui.TextCount(sel.Count) + " مع بعض";
            tmView.Enabled = one;
            tmSave.Enabled = one;
            tmDelete.Text = one ? "مسح" : "مسح " + Ui.TextCount(sel.Count);
        }

        void CopySelectedText()
        {
            List<TextItem> sel = SelectedTexts();
            if (sel.Count == 0) return;
            CopyText(string.Join("\n\n", sel.Select(t => t.Text)));
        }

        void ViewSelectedText()
        {
            List<TextItem> sel = SelectedTexts();
            if (sel.Count > 0) GetViewer().ShowText(sel[0].Text);
        }

        void SaveSelectedTextAsSnippet()
        {
            List<TextItem> sel = SelectedTexts();
            if (sel.Count > 0) AddSnippetFromText(sel[0].Text, this);
        }

        void DeleteSelectedTexts()
        {
            List<TextItem> sel = SelectedTexts();
            if (sel.Count == 0) return;
            string q = sel.Count == 1 ? "تمسح النص ده؟" : "تمسح " + Ui.TextCount(sel.Count) + "؟";
            if (!Ui.Ask(this, q)) return;
            texts.Remove(sel);
            RefreshTexts();
            ShowMessage(sel.Count == 1 ? "اتمسح" : "اتمسح " + Ui.TextCount(sel.Count), MsgKind.Info);
        }

        void ClearTextHistory()
        {
            int n = texts.Items.Count;
            if (n == 0) return;
            if (!Ui.Ask(this, "تمسح كل الكلام اللي اتنسخ (" + Ui.TextCount(n) + ")؟\nالنصوص اللي في المحفوظات مش هتتمسح."))
                return;
            texts.Remove(texts.Items);
            RefreshTexts();
            ShowMessage("اتمسح سجل النصوص", MsgKind.Info);
        }

        void PasteTextFromClipboard()
        {
            string text;
            try
            {
                text = ClipboardHelper.ReadText(Clipboard.GetDataObject());
            }
            catch (ExternalException)
            {
                ShowMessage("الحافظة مشغولة دلوقتي، جرّب تاني.", MsgKind.Warn);
                return;
            }
            if (text == null)
            {
                ShowMessage("مفيش كلام في الحافظة. انسخ أي نص الأول (Ctrl+C).", MsgKind.Warn);
                return;
            }
            AddCopiedText(text, true);
        }

        void AddCopiedText(string text, bool fromUser)
        {
            if (text.Length > TextHistory.MaxLength)
            {
                if (fromUser) ShowMessage("النص ده كبير أوي ومش هيتحفظ.", MsgKind.Warn);
                return;
            }
            bool isNew;
            TextItem t = texts.Add(text, out isNew);
            if (Visible && currentTab == TabTexts)
            {
                RefreshTexts();
                if (fromUser) SelectTag(textList, t);
            }
            else
            {
                UpdateInfo();
            }
            if (fromUser)
                ShowMessage(isNew ? "✓ اتحفظ النص" : "النص ده كان محفوظ، طلّعته فوق", isNew ? MsgKind.Ok : MsgKind.Info);
        }

        static string NormalizeNewLines(string s)
        {
            return s.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
        }

        void CopyText(string text)
        {
            try
            {
                DataObject data = new DataObject();
                data.SetData(DataFormats.UnicodeText, true, NormalizeNewLines(text));
                ignoreClipboardUntil = DateTime.UtcNow.AddSeconds(2);
                Clipboard.SetDataObject(data, true, 10, 100);
                ShowMessage("✓ اتنسخ - روح اعمل Ctrl+V في المكان اللي عايزه", MsgKind.Ok);
                if (settings.HideAfterCopy) hideTimer.Start();
            }
            catch (Exception ex)
            {
                Util.Log(ex);
                ShowMessage("معرفتش أنسخ: " + ex.Message, MsgKind.Error);
            }
        }

        // =====================================================================
        // Tab 3: saved texts
        // =====================================================================

        sealed class CatEntry
        {
            public readonly string Label;
            public readonly string Value;   // null: all; "": without a category

            public CatEntry(string label, string value)
            {
                Label = label;
                Value = value;
            }

            public override string ToString() { return Label; }
        }

        static bool SameCategory(string a, string b)
        {
            if (a == null || b == null) return a == null && b == null;
            return string.Equals(a, b, StringComparison.CurrentCultureIgnoreCase);
        }

        void RefreshSnippets()
        {
            RefreshCategories();

            string q = search.Text.Trim();
            HashSet<long> selected = new HashSet<long>(SelectedSnippets().Select(s => s.Id));
            IEnumerable<Snippet> items = snippets.Items;
            if (catFilter != null) items = items.Where(s => SameCategory(s.Category, catFilter));
            if (q.Length > 0) items = items.Where(s => s.Matches(q));
            StringComparer cmp = StringComparer.CurrentCultureIgnoreCase;
            List<Snippet> ordered = items
                .OrderBy(s => s.Category.Length == 0 ? 1 : 0)
                .ThenBy(s => s.Category, cmp)
                .ThenBy(s => s.Title, cmp)
                .ToList();

            refreshing = true;
            snipList.BeginUpdate();
            try
            {
                snipList.Items.Clear();
                foreach (Snippet s in ordered)
                {
                    ListViewItem it = new ListViewItem(DisplayLine(s.Title));
                    it.SubItems.Add(DisplayLine(TextUtil.OneLine(s.Text, 200)));
                    it.SubItems.Add(s.Category.Length > 0 ? DisplayLine(s.Category) : "—");
                    it.Tag = s;
                    snipList.Items.Add(it);
                    if (selected.Contains(s.Id)) it.Selected = true;
                }
            }
            finally
            {
                snipList.EndUpdate();
                refreshing = false;
            }

            bool empty = ordered.Count == 0;
            if (empty)
            {
                if (snippets.Items.Count == 0) snipEmpty.Text = SnippetsEmptyText();
                else if (q.Length > 0) snipEmpty.Text = "مفيش نصوص محفوظة فيها الكلام ده.";
                else snipEmpty.Text = "مفيش نصوص في الفئة دي.";
            }
            snipEmpty.Visible = empty;
            snipList.Visible = !empty;
            FitColumns(snipList, snipColText);
            UpdatePreviews();
            UpdateInfo();
        }

        static string SnippetsEmptyText()
        {
            return "لسه مفيش نصوص محفوظة.\n\n" +
                   "احفظ هنا النصوص اللي بتستخدمها كتير باسم وفئة\n" +
                   "(مثلاً: ردود جاهزة، برومبتات، بيانات بتكتبها كل شوية).\n\n" +
                   "دوس \"إضافة نص جديد\" فوق،\n" +
                   "أو من تبويب النصوص: كليك يمين على أي نص > احفظه في المحفوظات.";
        }

        void RefreshCategories()
        {
            List<string> cats = snippets.Categories;
            List<CatEntry> entries = new List<CatEntry>();
            entries.Add(new CatEntry("كل الفئات  (" + snippets.Items.Count + ")", null));
            foreach (string c in cats)
            {
                string name = c;
                int n = snippets.Items.Count(s => SameCategory(s.Category, name));
                entries.Add(new CatEntry(c + "  (" + n + ")", c));
            }
            int none = snippets.Items.Count(s => s.Category.Length == 0);
            if (none > 0 && cats.Count > 0) entries.Add(new CatEntry("بدون فئة  (" + none + ")", ""));

            int index = entries.FindIndex(x => SameCategory(x.Value, catFilter));
            if (index < 0)
            {
                index = 0;
                catFilter = null;
            }

            syncing = true;
            catList.BeginUpdate();
            try
            {
                catList.Items.Clear();
                foreach (CatEntry e in entries) catList.Items.Add(e);
                catList.SelectedIndex = index;
            }
            finally
            {
                catList.EndUpdate();
                syncing = false;
            }
        }

        void OnCategoryChanged(object sender, EventArgs e)
        {
            if (syncing) return;
            CatEntry c = catList.SelectedItem as CatEntry;
            catFilter = c == null ? null : c.Value;
            RefreshSnippets();
        }

        void OnDrawCategory(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= catList.Items.Count) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            using (SolidBrush back = new SolidBrush(selected ? Ui.AccentSoft : Ui.ToolbarBack))
                e.Graphics.FillRectangle(back, e.Bounds);
            if (selected)
            {
                using (SolidBrush bar = new SolidBrush(Ui.Accent))
                    e.Graphics.FillRectangle(bar, e.Bounds.Right - Ui.S(3), e.Bounds.Top, Ui.S(3), e.Bounds.Height);
            }
            CatEntry c = (CatEntry)catList.Items[e.Index];
            Rectangle r = Rectangle.Inflate(e.Bounds, -Ui.S(12), 0);
            TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                                    TextFormatFlags.EndEllipsis | TextFormatFlags.Right |
                                    TextFormatFlags.RightToLeft | TextFormatFlags.NoPrefix;
            Color fore = selected ? Ui.Accent : (c.Value != null && c.Value.Length == 0 ? Color.DimGray : SystemColors.ControlText);
            TextRenderer.DrawText(e.Graphics, c.Label, selected ? boldFont : catList.Font, r, fore, flags);
        }

        List<Snippet> SelectedSnippets()
        {
            return snipList.SelectedItems.Cast<ListViewItem>().Select(i => (Snippet)i.Tag).ToList();
        }

        void OnSnipListKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Delete) { DeleteSelectedSnippets(); e.Handled = true; }
            else if (e.KeyCode == Keys.F2) { EditSelectedSnippet(); e.Handled = true; }
            else if (e.KeyCode == Keys.C && e.Control) { CopySelectedSnippet(); e.Handled = true; }
            else if (e.KeyCode == Keys.A && e.Control) { SelectAll(snipList); e.Handled = true; }
        }

        void OnSnipMenuOpening(object sender, CancelEventArgs e)
        {
            List<Snippet> sel = SelectedSnippets();
            if (sel.Count == 0) { e.Cancel = true; return; }
            bool one = sel.Count == 1;
            smCopy.Text = one ? "نسخ" : "نسخ الـ " + Ui.TextCount(sel.Count) + " مع بعض";
            smView.Enabled = one;
            smEdit.Enabled = one;
            smDelete.Text = one ? "مسح" : "مسح " + Ui.TextCount(sel.Count);
        }

        void CopySelectedSnippet()
        {
            List<Snippet> sel = SelectedSnippets();
            if (sel.Count == 0) return;
            CopyText(string.Join("\n\n", sel.Select(s => s.Text)));
        }

        void ViewSelectedSnippet()
        {
            List<Snippet> sel = SelectedSnippets();
            if (sel.Count > 0) GetViewer().ShowText(sel[0].Text);
        }

        void EditSelectedSnippet()
        {
            List<Snippet> sel = SelectedSnippets();
            if (sel.Count != 1) return;
            if (EditSnippet(this, sel[0], null) != null)
                ShowMessage("✓ اتحفظ التعديل", MsgKind.Ok);
        }

        void DeleteSelectedSnippets()
        {
            List<Snippet> sel = SelectedSnippets();
            if (sel.Count == 0) return;
            string q = sel.Count == 1
                ? "تمسح \"" + sel[0].Title + "\" من المحفوظات؟"
                : "تمسح " + Ui.TextCount(sel.Count) + " من المحفوظات؟";
            if (!Ui.Ask(this, q)) return;
            snippets.Remove(sel);
            RefreshSnippets();
            ShowMessage(sel.Count == 1 ? "اتمسح" : "اتمسح " + Ui.TextCount(sel.Count), MsgKind.Info);
        }

        void NewSnippet(string text)
        {
            if (currentTab != TabSnippets) SwitchTab(TabSnippets, false);
            if (!Visible) ShowFromTray();
            Snippet s = EditSnippet(this, null, text);
            if (s != null) ShowMessage(SavedMessage(s), MsgKind.Ok);
        }

        void NewSnippetFromClipboard()
        {
            string text = null;
            try { text = ClipboardHelper.ReadText(Clipboard.GetDataObject()); }
            catch (ExternalException) { }
            NewSnippet(text ?? "");
        }

        void AddSnippetFromText(string text, IWin32Window owner)
        {
            Snippet s = EditSnippet(owner, null, text);
            if (s != null) ShowMessage(SavedMessage(s), MsgKind.Ok);
        }

        static string SavedMessage(Snippet s)
        {
            return s.Category.Length > 0
                ? "✓ اتحفظ في المحفوظات - فئة \"" + s.Category + "\""
                : "✓ اتحفظ في المحفوظات";
        }

        /// <summary>Opens the editor for a new saved text (existing == null) or an existing one.</summary>
        Snippet EditSnippet(IWin32Window owner, Snippet existing, string text)
        {
            string category = existing != null ? existing.Category
                            : (!string.IsNullOrEmpty(catFilter) ? catFilter : "");
            string title = existing != null ? "تعديل نص محفوظ" : "حفظ نص في المحفوظات";
            using (SnippetEditorForm f = new SnippetEditorForm(title, snippets.Categories, category,
                       existing != null ? existing.Name : "", existing != null ? existing.Text : text))
            {
                if (f.ShowDialog(owner) != DialogResult.OK) return null;

                string cat = snippets.CanonicalCategory(f.Category);
                Snippet s;
                if (existing != null)
                {
                    snippets.Update(existing, cat, f.ItemName, f.Body);
                    s = existing;
                }
                else
                {
                    s = snippets.Add(cat, f.ItemName, f.Body);
                }

                // Make sure the saved text is visible in the list.
                if (catFilter != null && !SameCategory(catFilter, s.Category)) catFilter = s.Category;
                if (Visible && currentTab == TabSnippets)
                {
                    RefreshSnippets();
                    SelectTag(snipList, s);
                }
                else
                {
                    UpdateInfo();
                }
                return s;
            }
        }

        void RenameCategory()
        {
            CatEntry c = catList.SelectedItem as CatEntry;
            if (c == null || string.IsNullOrEmpty(c.Value)) return;
            using (InputForm f = new InputForm("تغيير اسم الفئة", "الاسم الجديد للفئة \"" + c.Value + "\":", c.Value))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                string name = SnippetStore.CleanLabel(f.Value);
                if (name.Length == 0)
                {
                    Ui.Warn(this, "اكتب اسم للفئة.");
                    return;
                }
                // Renaming to the name of another category merges the two.
                string other = snippets.Categories.FirstOrDefault(x => !SameCategory(x, c.Value) && SameCategory(x, name));
                string target = other ?? name;
                snippets.RenameCategory(c.Value, target);
                catFilter = target;
                RefreshSnippets();
                ShowMessage(other != null ? "✓ الفئتين اتدمجوا في \"" + target + "\"" : "✓ اتغير اسم الفئة", MsgKind.Ok);
            }
        }

        void DeleteCategory()
        {
            CatEntry c = catList.SelectedItem as CatEntry;
            if (c == null || string.IsNullOrEmpty(c.Value)) return;
            if (!Ui.Ask(this, "تمسح الفئة \"" + c.Value + "\"؟\nالنصوص اللي فيها هتفضل محفوظة، بس من غير فئة."))
                return;
            snippets.ClearCategory(c.Value);
            catFilter = null;
            RefreshSnippets();
            ShowMessage("اتمسحت الفئة", MsgKind.Info);
        }

        // =====================================================================
        // The Arabic viewer
        // =====================================================================

        ArabicViewerForm GetViewer()
        {
            if (viewer == null || viewer.IsDisposed)
            {
                viewer = new ArabicViewerForm(settings,
                    delegate(string t) { AddSnippetFromText(t, viewer); },
                    delegate { ignoreClipboardUntil = DateTime.UtcNow.AddSeconds(2); });
            }
            return viewer;
        }

        void ShowViewerFromClipboard()
        {
            GetViewer().ShowClipboard();
        }

        // =====================================================================
        // Settings, auto-save switches, hotkeys, cleanup
        // =====================================================================

        void SyncAuto()
        {
            syncing = true;
            try
            {
                trayAuto.Checked = settings.AutoCapture;
                trayAutoText.Checked = settings.AutoCaptureText;
                bool onTexts = currentTab == TabTexts;
                bool on = onTexts ? settings.AutoCaptureText : settings.AutoCapture;
                btnAuto.Text = (onTexts ? "حفظ النصوص تلقائياً: " : "حفظ الصور تلقائياً: ") + (on ? "شغال" : "متوقف");
                btnAuto.ForeColor = on ? Ui.OkColor : Ui.WarnColor;
                tips.SetToolTip(btnAuto, onTexts
                    ? "لما يكون شغال، أي كلام تنسخه بيتحفظ هنا لوحده. دوس عشان توقفه أو تشغله."
                    : "لما يكون شغال، أي اسكرين شوت تاخدها بتتحفظ هنا لوحدها. دوس عشان توقفه أو تشغله.");
            }
            finally
            {
                syncing = false;
            }
        }

        void SetAuto(bool images, bool on)
        {
            if (syncing) return;
            if (images) settings.AutoCapture = on;
            else settings.AutoCaptureText = on;
            settings.Save();
            SyncAuto();
            if (Visible) RefreshCurrent();   // the empty-list hint depends on it
            ShowMessage((images ? "حفظ الصور التلقائي " : "حفظ النصوص التلقائي ") + (on ? "اشتغل" : "اتوقف"),
                        on ? MsgKind.Ok : MsgKind.Warn);
        }

        void ToggleAutoForTab()
        {
            if (currentTab == TabTexts) SetAuto(false, !settings.AutoCaptureText);
            else SetAuto(true, !settings.AutoCapture);
        }

        void RegisterHotkeys(bool atStartup)
        {
            // Clear both first, so the two can swap keys.
            msgWin.ClearHotkey(MessageWindow.HotkeyOpen);
            msgWin.ClearHotkey(MessageWindow.HotkeyViewer);
            hotkeyOk = msgWin.SetHotkey(MessageWindow.HotkeyOpen, settings.HotkeyMods, settings.HotkeyKey);
            viewerHotkeyOk = msgWin.SetHotkey(MessageWindow.HotkeyViewer, settings.ViewerHotkeyMods, settings.ViewerHotkeyKey);
            UpdateInfo();

            List<string> bad = new List<string>();
            if (!hotkeyOk) bad.Add(Ui.Ltr(settings.HotkeyText));
            if (!viewerHotkeyOk) bad.Add(Ui.Ltr(settings.ViewerHotkeyText));
            if (bad.Count == 0) return;
            string text = bad.Count == 1
                ? "الاختصار " + bad[0] + " مستخدم في برنامج تاني. غيّره من الإعدادات."
                : "الاختصارين " + bad[0] + " و " + bad[1] + " مستخدمين في برنامج تاني. غيّرهم من الإعدادات.";
            if (atStartup) tray.ShowBalloonTip(8000, Program.Title, text, ToolTipIcon.Warning);
            else Ui.Warn(this, text);
        }

        void OpenSettings()
        {
            ShowFromTray();
            using (SettingsForm f = new SettingsForm(settings))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                f.ApplyTo(settings);
                settings.Save();

                SyncAuto();
                Startup.Apply(settings.RunAtStartup);
                RegisterHotkeys(false);
                int removedTexts;
                int removed = RunCleanup(out removedTexts);
                RefreshCurrent();

                List<string> parts = new List<string>();
                if (removed > 0) parts.Add(Ui.CountText(removed));
                if (removedTexts > 0) parts.Add(Ui.TextCount(removedTexts));
                ShowMessage(parts.Count > 0
                    ? "✓ اتحفظت الإعدادات، واتمسح القديم: " + string.Join(" و", parts)
                    : "✓ اتحفظت الإعدادات", MsgKind.Ok);
            }
        }

        /// <summary>Deletes old screenshots and copied texts. Returns how many screenshots went.</summary>
        int RunCleanup(out int removedTexts)
        {
            removedTexts = 0;
            if (settings.RetentionDays <= 0) return 0;
            DateTime cutoff = DateTime.Now.AddDays(-settings.RetentionDays);
            List<Shot> removed = library.RemoveOlderThan(cutoff);
            foreach (Shot s in removed) RemoveTile(s.Id);
            removedTexts = texts.RemoveOlderThan(cutoff);
            if (removed.Count > 0 || removedTexts > 0)
            {
                if (Visible) RefreshCurrent();
                else UpdateInfo();
            }
            return removed.Count;
        }

        // =====================================================================
        // Clipboard watching
        // =====================================================================

        void OnClipboardChanged(object sender, EventArgs e)
        {
            if (!settings.AutoCapture && !settings.AutoCaptureText) return;
            if (DateTime.UtcNow < ignoreClipboardUntil) return;
            clipRetries = 0;
            clipTimer.Stop();
            clipTimer.Start();
        }

        void OnClipTimer(object sender, EventArgs e)
        {
            clipTimer.Stop();
            Bitmap bmp = null;
            string text = null;
            try
            {
                IDataObject data = Clipboard.GetDataObject();
                if (data == null || ClipboardHelper.IsPrivate(data)) return;   // e.g. a password manager
                if (settings.AutoCapture && ClipboardHelper.LooksLikeScreenshot(data))
                    bmp = ClipboardHelper.ReadImage(data);
                else if (settings.AutoCaptureText)
                    text = ClipboardHelper.ReadText(data);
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

            if (bmp != null)
            {
                using (bmp) AddBitmap(bmp, "", false);
            }
            else if (text != null)
            {
                AddCopiedText(text, false);
            }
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

    /// <summary>ListView with flicker-free drawing.</summary>
    sealed class PlainListView : ListView
    {
        public PlainListView()
        {
            DoubleBuffered = true;
        }
    }
}
