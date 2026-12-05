// Window that shows copied Arabic text (e.g. from Claude) properly: right-to-left,
// with headings, bold, lists and tables - and copies it back in the right shape.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using WinFormsTimer = System.Windows.Forms.Timer;

namespace ScreenshotKeeper
{
    sealed class ArabicViewerForm : Form
    {
        readonly Settings settings;
        readonly Action<string> saveAsSnippet;
        readonly Action beforeCopy;
        readonly Label lblStatus;
        readonly WebBrowser web;        // null if the browser control is not available
        readonly TextBox fallback;      // used instead of the browser control in that case
        readonly WinFormsTimer statusTimer;
        string currentText = "";

        public bool AllowClose;

        public ArabicViewerForm(Settings settings, Action<string> saveAsSnippet, Action beforeCopy)
        {
            this.settings = settings;
            this.saveAsSnippet = saveAsSnippet;
            this.beforeCopy = beforeCopy;

            Text = "عرض الكلام العربي مظبوط";
            Font = Ui.BaseFont;
            Icon = Ui.AppIcon(32);
            RightToLeft = RightToLeft.Yes;
            RightToLeftLayout = true;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(Ui.S(960), Ui.S(720));
            MinimumSize = new Size(Ui.S(520), Ui.S(360));
            BackColor = Color.White;
            KeyPreview = true;

            // ---- buttons ----
            ToolTip tips = new ToolTip();
            Button btnRich = MakeButton("نسخ منسّق (Word - Docs - إيميل)", true);
            btnRich.Click += delegate { CopyFormatted(); };
            tips.SetToolTip(btnRich, "بينسخ الكلام بالعناوين والبولد والنقط والاتجاه الصح، الصقه في Word أو Google Docs أو الإيميل");

            Button btnPlain = MakeButton("نسخ نص عادي (واتساب - تليجرام)", true);
            btnPlain.Click += delegate { CopyPlain(); };
            tips.SetToolTip(btnPlain, "بينسخ الكلام من غير رموز ** و ## ومظبوط من اليمين، الصقه في واتساب أو تليجرام أو ماسنجر");

            Button btnSave = MakeButton("حفظ في المحفوظات", false);
            btnSave.Click += delegate { if (currentText.Length > 0) saveAsSnippet(currentText); };
            tips.SetToolTip(btnSave, "احفظ الكلام ده باسم وفئة عشان ترجعله بعدين");

            Button btnPaste = MakeButton("عرض المنسوخ", false);
            btnPaste.Click += delegate { ShowClipboard(); };
            tips.SetToolTip(btnPaste, "اعرض آخر كلام نسخته (Ctrl+V)");

            Button btnBigger = MakeButton("A+", false);
            btnBigger.Click += delegate { ChangeZoom(10); };
            tips.SetToolTip(btnBigger, "كبّر الخط");
            Button btnSmaller = MakeButton("A−", false);
            btnSmaller.Click += delegate { ChangeZoom(-10); };
            tips.SetToolTip(btnSmaller, "صغّر الخط");

            FlowLayoutPanel start = MakeGroup();
            start.Dock = DockStyle.Fill;
            start.Controls.Add(btnRich);
            start.Controls.Add(btnPlain);
            start.Controls.Add(btnSave);
            FlowLayoutPanel end = MakeGroup();
            end.Controls.Add(btnPaste);
            end.Controls.Add(btnBigger);
            end.Controls.Add(btnSmaller);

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
            bar.Controls.Add(start, 0, 0);
            bar.Controls.Add(end, 1, 0);

            Panel line = new Panel();
            line.Dock = DockStyle.Top;
            line.Height = 1;
            line.BackColor = Ui.Border;

            lblStatus = new Label();
            lblStatus.Dock = DockStyle.Bottom;
            lblStatus.AutoSize = false;
            lblStatus.Height = Ui.S(30);
            lblStatus.Padding = new Padding(Ui.S(10), 0, Ui.S(10), 0);
            lblStatus.TextAlign = ContentAlignment.MiddleLeft;
            lblStatus.BackColor = Ui.ToolbarBack;
            lblStatus.ForeColor = Color.DimGray;

            // ---- the text itself ----
            Control body;
            try
            {
                EnableModernBrowser();
                web = new WebBrowser();
                web.Dock = DockStyle.Fill;
                web.AllowWebBrowserDrop = false;
                web.ScriptErrorsSuppressed = true;
                web.IsWebBrowserContextMenuEnabled = true;
                web.WebBrowserShortcutsEnabled = true;
                web.Navigating += OnNavigating;
                body = web;
            }
            catch (Exception ex)
            {
                Util.Log(ex);
                web = null;
                fallback = new TextBox();
                fallback.Multiline = true;
                fallback.ReadOnly = true;
                fallback.ScrollBars = ScrollBars.Vertical;
                fallback.BorderStyle = BorderStyle.None;
                fallback.BackColor = Color.White;
                fallback.Font = Ui.BigFont;
                fallback.Dock = DockStyle.Fill;
                Ui.EnableSelectAll(fallback);
                body = fallback;
            }

            Controls.Add(body);
            Controls.Add(line);
            Controls.Add(bar);
            Controls.Add(lblStatus);

            statusTimer = new WinFormsTimer();
            statusTimer.Interval = 6000;
            statusTimer.Tick += delegate { statusTimer.Stop(); ShowHint(); };
        }

        static Button MakeButton(string text, bool primary)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = primary ? Ui.Accent : Ui.Border;
            b.BackColor = primary ? Ui.Accent : Color.White;
            b.ForeColor = primary ? Color.White : SystemColors.ControlText;
            b.UseVisualStyleBackColor = false;
            b.Cursor = Cursors.Hand;
            b.Padding = new Padding(Ui.S(8), Ui.S(2), Ui.S(8), Ui.S(2));
            b.Margin = new Padding(Ui.S(8), 0, 0, 0);
            return b;
        }

        static FlowLayoutPanel MakeGroup()
        {
            FlowLayoutPanel p = new FlowLayoutPanel();
            p.FlowDirection = FlowDirection.LeftToRight;
            p.WrapContents = false;
            p.AutoSize = true;
            p.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            p.Margin = Padding.Empty;
            return p;
        }

        /// <summary>
        /// The browser control is the old Internet Explorer engine. Ask for its newest mode and
        /// for scaling with the screen's size settings (otherwise text is tiny on big screens).
        /// </summary>
        static void EnableModernBrowser()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            try
            {
                string exe = System.IO.Path.GetFileName(Application.ExecutablePath);
                const string root = @"Software\Microsoft\Internet Explorer\Main\FeatureControl\";
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(root + "FEATURE_BROWSER_EMULATION"))
                    if (k != null) k.SetValue(exe, 11001, RegistryValueKind.DWord);
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(root + "FEATURE_96DPI_PIXEL"))
                    if (k != null) k.SetValue(exe, 1, RegistryValueKind.DWord);
            }
            catch (Exception ex)
            {
                Util.Log(ex);
            }
        }

        /// <summary>Undoes <see cref="EnableModernBrowser"/> (used by the uninstaller).</summary>
        public static void RemoveBrowserSettings()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            try
            {
                string exe = System.IO.Path.GetFileName(Application.ExecutablePath);
                const string root = @"Software\Microsoft\Internet Explorer\Main\FeatureControl\";
                foreach (string feature in new[] { "FEATURE_BROWSER_EMULATION", "FEATURE_96DPI_PIXEL" })
                {
                    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(root + feature, true))
                        if (k != null) k.DeleteValue(exe, false);
                }
            }
            catch (Exception ex)
            {
                Util.Log(ex);
            }
        }

        // ---------------- showing ----------------

        public void ShowClipboard()
        {
            string text = null;
            try { text = ClipboardHelper.ReadText(Clipboard.GetDataObject()); }
            catch (Exception ex) { Util.Log(ex); }

            if (text == null)
            {
                currentText = "";
                BringUp();
                SetPage(ArabicFormatter.MessagePage(
                    "مفيش كلام منسوخ",
                    "انسخ الكلام اللي عايز تقراه (Ctrl+C)،\nوبعدين دوس " + settings.ViewerHotkeyText + " أو زرار \"عرض المنسوخ\".",
                    settings.ViewerZoom), "");
                return;
            }
            ShowText(text);
        }

        public void ShowText(string text)
        {
            currentText = text ?? "";
            BringUp();   // show the window first, then load the page into it
            Render();
            ShowHint();
        }

        void Render()
        {
            if (currentText.Length == 0) return;
            SetPage(ArabicFormatter.ToViewerPage(currentText, settings.ViewerZoom),
                    ArabicFormatter.ToPlainText(currentText));
        }

        void SetPage(string html, string plain)
        {
            if (web != null)
            {
                web.DocumentText = html;
            }
            else
            {
                fallback.Text = plain.Replace("\r\n", "\n").Replace("\n", "\r\n");
                fallback.RightToLeft = TextUtil.HasArabic(plain) ? RightToLeft.Yes : RightToLeft.No;
            }
        }

        void BringUp()
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            Native.BringToFront(Handle);
        }

        void ShowHint()
        {
            lblStatus.ForeColor = Color.DimGray;
            lblStatus.Text = currentText.Length == 0 ? "" :
                "انسخ أي كلام ودوس " + Ui.Ltr(settings.ViewerHotkeyText) + " عشان يظهر هنا مظبوط";
        }

        void ShowStatus(string text, Color color)
        {
            lblStatus.ForeColor = color;
            lblStatus.Text = text;
            statusTimer.Stop();
            statusTimer.Start();
        }

        void ChangeZoom(int delta)
        {
            settings.ViewerZoom = Math.Max(50, Math.Min(300, settings.ViewerZoom + delta));
            settings.Save();
            Render();
            ShowStatus("حجم الخط: " + settings.ViewerZoom + "%", Color.DimGray);
        }

        // ---------------- copying ----------------

        void CopyFormatted()
        {
            if (currentText.Length == 0) return;
            DataObject data = new DataObject();
            data.SetData(DataFormats.Html, ArabicFormatter.ToClipboardHtml(currentText));
            data.SetData(DataFormats.UnicodeText, ArabicFormatter.ToPlainText(currentText));
            if (PutOnClipboard(data))
                ShowStatus("✓ اتنسخ منسّق - الصقه في Word أو Google Docs أو الإيميل", Ui.OkColor);
        }

        void CopyPlain()
        {
            if (currentText.Length == 0) return;
            DataObject data = new DataObject();
            data.SetData(DataFormats.UnicodeText, ArabicFormatter.ToPlainText(currentText));
            if (PutOnClipboard(data))
                ShowStatus("✓ اتنسخ - الصقه في واتساب أو تليجرام أو ماسنجر", Ui.OkColor);
        }

        bool PutOnClipboard(DataObject data)
        {
            try
            {
                beforeCopy();
                Clipboard.SetDataObject(data, true, 10, 100);
                return true;
            }
            catch (Exception ex)
            {
                Util.Log(ex);
                ShowStatus("معرفتش أنسخ: " + ex.Message, Ui.ErrorColor);
                return false;
            }
        }

        // ---------------- misc ----------------

        void OnNavigating(object sender, WebBrowserNavigatingEventArgs e)
        {
            string url = e.Url == null ? "" : e.Url.ToString();
            if (url.Length == 0 || url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return;
            e.Cancel = true;   // links open in the normal browser, never inside this window
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                try { Process.Start(url); }
                catch (Exception ex) { Util.Log(ex); }
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { Hide(); return true; }
            if (keyData == (Keys.Control | Keys.V)) { ShowClipboard(); return true; }
            if (keyData == (Keys.Control | Keys.Oemplus) || keyData == (Keys.Control | Keys.Add)) { ChangeZoom(10); return true; }
            if (keyData == (Keys.Control | Keys.OemMinus) || keyData == (Keys.Control | Keys.Subtract)) { ChangeZoom(-10); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!AllowClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }
    }
}
