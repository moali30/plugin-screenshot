// Small windows: settings, add / edit a saved text, and a one-line question.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace ScreenshotKeeper
{
    // ------------------------------------------------------------------------
    // Settings
    // ------------------------------------------------------------------------
    sealed class SettingsForm : Form
    {
        static readonly int[] RetentionDays = { 0, 7, 14, 30, 60, 90 };
        static readonly string[] RetentionLabels =
            { "أبداً", "بعد أسبوع", "بعد أسبوعين", "بعد شهر", "بعد شهرين", "بعد 3 شهور" };

        readonly CheckBox chkAuto, chkAutoText, chkHide, chkStartup;
        readonly ComboBox cboRetention;
        readonly HotkeyPicker openKey, viewerKey;

        public SettingsForm(Settings s)
        {
            DialogLook.Apply(this, "الإعدادات");
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(Ui.S(18));

            FlowLayoutPanel root = DialogLook.Column();

            root.Controls.Add(DialogLook.Header("الحفظ التلقائي"));
            chkAuto = DialogLook.Check("احفظ أي اسكرين شوت تلقائياً أول ما تاخدها", s.AutoCapture);
            chkAutoText = DialogLook.Check("احفظ أي نص بتنسخه تلقائياً", s.AutoCaptureText);
            root.Controls.Add(chkAuto);
            root.Controls.Add(chkAutoText);
            root.Controls.Add(DialogLook.Note("الباسوردات اللي بتنسخها من برامج زي KeePass مش بتتحفظ."));

            FlowLayoutPanel rowRetention = DialogLook.Row();
            rowRetention.Margin = new Padding(0, Ui.S(10), 0, 0);
            rowRetention.Controls.Add(DialogLook.Label("امسح الصور والنصوص القديمة:"));
            cboRetention = new ComboBox();
            cboRetention.DropDownStyle = ComboBoxStyle.DropDownList;
            cboRetention.Width = Ui.S(150);
            cboRetention.Items.AddRange(RetentionLabels);
            int ri = Array.IndexOf(RetentionDays, s.RetentionDays);
            cboRetention.SelectedIndex = ri >= 0 ? ri : 3;
            rowRetention.Controls.Add(cboRetention);
            root.Controls.Add(rowRetention);
            root.Controls.Add(DialogLook.Note("الصور المثبتة والنصوص اللي في المحفوظات عمرها ما بتتمسح لوحدها."));

            root.Controls.Add(DialogLook.Header("الاختصارات"));
            openKey = new HotkeyPicker(s.HotkeyMods, s.HotkeyKey);
            viewerKey = new HotkeyPicker(s.ViewerHotkeyMods, s.ViewerHotkeyKey);
            root.Controls.Add(DialogLook.LabeledRow("فتح الأداة:", openKey));
            root.Controls.Add(DialogLook.LabeledRow("عرض العربي مظبوط:", viewerKey));
            root.Controls.Add(DialogLook.Note("انسخ كلام من كلود ودوس اختصار \"عرض العربي\" عشان يظهر مظبوط من اليمين."));

            root.Controls.Add(DialogLook.Header("عام"));
            chkHide = DialogLook.Check("اخفي النافذة بعد ما أنسخ حاجة (عشان تلصقها على طول)", s.HideAfterCopy);
            chkStartup = DialogLook.Check("شغّل الأداة لوحدها مع الويندوز", s.RunAtStartup);
            root.Controls.Add(chkHide);
            root.Controls.Add(chkStartup);

            Button ok, cancel;
            root.Controls.Add(DialogLook.Buttons(this, out ok, out cancel));
            ok.Click += OnOk;
            Controls.Add(root);
        }

        void OnOk(object sender, EventArgs e)
        {
            string err = openKey.Problem() ?? viewerKey.Problem();
            if (err == null && openKey.Mods == viewerKey.Mods && openKey.Key == viewerKey.Key)
                err = "اختار اختصارين مختلفين: واحد لفتح الأداة وواحد لعرض العربي.";
            if (err != null)
            {
                Ui.Warn(this, err);
                return;
            }
            DialogResult = DialogResult.OK;
        }

        public void ApplyTo(Settings s)
        {
            s.AutoCapture = chkAuto.Checked;
            s.AutoCaptureText = chkAutoText.Checked;
            s.HideAfterCopy = chkHide.Checked;
            s.RunAtStartup = chkStartup.Checked;
            s.RetentionDays = RetentionDays[Math.Max(0, cboRetention.SelectedIndex)];
            s.HotkeyMods = openKey.Mods;
            s.HotkeyKey = openKey.Key;
            s.ViewerHotkeyMods = viewerKey.Mods;
            s.ViewerHotkeyKey = viewerKey.Key;
        }
    }

    /// <summary>Ctrl / Alt / Shift / Win check boxes + a key.</summary>
    sealed class HotkeyPicker : FlowLayoutPanel
    {
        readonly CheckBox ctrl, alt, shift, win;
        readonly ComboBox key;
        readonly List<Keys> choices = new List<Keys>();

        public HotkeyPicker(int mods, Keys current)
        {
            FlowDirection = FlowDirection.LeftToRight;
            RightToLeft = RightToLeft.No;   // key combos read left-to-right: Ctrl + Alt + S
            WrapContents = false;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = Padding.Empty;

            ctrl = Box("Ctrl", (mods & Native.MOD_CONTROL) != 0);
            alt = Box("Alt", (mods & Native.MOD_ALT) != 0);
            shift = Box("Shift", (mods & Native.MOD_SHIFT) != 0);
            win = Box("Win", (mods & Native.MOD_WIN) != 0);

            key = new ComboBox();
            key.DropDownStyle = ComboBoxStyle.DropDownList;
            key.Width = Ui.S(70);
            for (Keys k = Keys.A; k <= Keys.Z; k++) choices.Add(k);
            for (Keys k = Keys.D0; k <= Keys.D9; k++) choices.Add(k);
            for (Keys k = Keys.F1; k <= Keys.F12; k++) choices.Add(k);
            foreach (Keys k in choices) key.Items.Add(Ui.KeyName(k));
            int ki = choices.IndexOf(current);
            key.SelectedIndex = ki >= 0 ? ki : 0;

            Label plus = new Label();
            plus.Text = "+";
            plus.AutoSize = true;
            plus.Margin = new Padding(0, Ui.S(6), Ui.S(6), 0);

            Controls.Add(ctrl);
            Controls.Add(alt);
            Controls.Add(shift);
            Controls.Add(win);
            Controls.Add(plus);
            Controls.Add(key);
        }

        static CheckBox Box(string text, bool value)
        {
            CheckBox c = new CheckBox();
            c.Text = text;
            c.Checked = value;
            c.AutoSize = true;
            c.Margin = new Padding(0, Ui.S(4), Ui.S(8), 0);
            return c;
        }

        public int Mods
        {
            get
            {
                int m = 0;
                if (ctrl.Checked) m |= Native.MOD_CONTROL;
                if (alt.Checked) m |= Native.MOD_ALT;
                if (shift.Checked) m |= Native.MOD_SHIFT;
                if (win.Checked) m |= Native.MOD_WIN;
                return m;
            }
        }

        public Keys Key { get { return choices[Math.Max(0, key.SelectedIndex)]; } }

        /// <summary>Why this combination can't be used, or null if it is fine.</summary>
        public string Problem()
        {
            bool fKey = Key >= Keys.F1 && Key <= Keys.F12;
            if (Mods == 0 && !fKey)
                return "لازم تختار Ctrl أو Alt (أو الاتنين) مع الحرف،\nعشان الاختصار ميبوظش الكتابة العادية.";
            return null;
        }
    }

    // ------------------------------------------------------------------------
    // Add / edit a saved text
    // ------------------------------------------------------------------------
    sealed class SnippetEditorForm : Form
    {
        readonly TextBox txtName, txtBody;
        readonly ComboBox cboCategory;

        public SnippetEditorForm(string title, IEnumerable<string> categories, string category, string name, string text)
        {
            DialogLook.Apply(this, title);
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimizeBox = false;
            MaximizeBox = true;
            Size = new Size(Ui.S(620), Ui.S(540));
            MinimumSize = new Size(Ui.S(440), Ui.S(380));

            TableLayoutPanel t = new TableLayoutPanel();
            t.Dock = DockStyle.Fill;
            t.Padding = new Padding(Ui.S(16));
            t.ColumnCount = 2;
            t.RowCount = 4;
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            txtName = new TextBox();
            txtName.Dock = DockStyle.Fill;
            txtName.Text = name ?? "";
            txtName.Margin = new Padding(0, Ui.S(3), 0, Ui.S(8));

            cboCategory = new ComboBox();
            cboCategory.DropDownStyle = ComboBoxStyle.DropDown;
            cboCategory.Dock = DockStyle.Fill;
            cboCategory.Items.AddRange(categories.Cast<object>().ToArray());
            cboCategory.Text = category ?? "";
            cboCategory.Margin = new Padding(0, Ui.S(3), 0, Ui.S(8));

            txtBody = new TextBox();
            txtBody.Multiline = true;
            txtBody.AcceptsReturn = true;
            txtBody.AcceptsTab = false;
            txtBody.ScrollBars = ScrollBars.Vertical;
            txtBody.WordWrap = true;
            txtBody.Dock = DockStyle.Fill;
            txtBody.Text = (text ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
            txtBody.RightToLeft = TextUtil.HasArabic(text) || string.IsNullOrEmpty(text) ? RightToLeft.Yes : RightToLeft.No;
            txtBody.Margin = new Padding(0, Ui.S(3), 0, 0);
            Ui.EnableSelectAll(txtBody);

            t.Controls.Add(DialogLook.Label("الاسم:"), 0, 0);
            t.Controls.Add(txtName, 1, 0);
            t.Controls.Add(DialogLook.Label("الفئة:"), 0, 1);
            t.Controls.Add(cboCategory, 1, 1);
            t.Controls.Add(DialogLook.Label("النص:"), 0, 2);
            t.Controls.Add(txtBody, 1, 2);

            Button ok, cancel;
            FlowLayoutPanel buttons = DialogLook.Buttons(this, out ok, out cancel);
            buttons.Margin = new Padding(0, Ui.S(12), 0, 0);
            t.Controls.Add(buttons, 0, 3);
            t.SetColumnSpan(buttons, 2);
            ok.Click += OnOk;
            AcceptButton = null;   // Enter makes a new line in the text box

            Controls.Add(t);
            Shown += delegate
            {
                if (txtName.Text.Length == 0) txtName.Focus();
                else if (cboCategory.Text.Length == 0) cboCategory.Focus();
                else txtBody.Focus();
            };
        }

        public string ItemName { get { return txtName.Text.Trim(); } }
        public string Category { get { return cboCategory.Text.Trim(); } }
        public string Body { get { return txtBody.Text; } }

        void OnOk(object sender, EventArgs e)
        {
            if (txtBody.Text.Trim().Length == 0)
            {
                Ui.Warn(this, "اكتب أو الصق النص اللي عايز تحفظه.");
                txtBody.Focus();
                return;
            }
            DialogResult = DialogResult.OK;
        }
    }

    // ------------------------------------------------------------------------
    // Ask for one line of text (e.g. a new category name)
    // ------------------------------------------------------------------------
    sealed class InputForm : Form
    {
        readonly TextBox box;

        public InputForm(string title, string prompt, string value)
        {
            DialogLook.Apply(this, title);
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(Ui.S(18));

            FlowLayoutPanel root = DialogLook.Column();
            root.Controls.Add(DialogLook.Label(prompt));
            box = new TextBox();
            box.Width = Ui.S(320);
            box.Text = value ?? "";
            box.Margin = new Padding(0, Ui.S(6), 0, 0);
            root.Controls.Add(box);
            Button ok, cancel;
            root.Controls.Add(DialogLook.Buttons(this, out ok, out cancel));
            ok.Click += delegate { DialogResult = DialogResult.OK; };
            Controls.Add(root);
        }

        public string Value { get { return box.Text.Trim(); } }
    }

    /// <summary>Shared look of the small windows.</summary>
    static class DialogLook
    {
        public static void Apply(Form f, string title)
        {
            f.Text = title;
            f.Font = Ui.BaseFont;
            f.Icon = Ui.AppIcon(32);
            f.RightToLeft = RightToLeft.Yes;
            f.RightToLeftLayout = true;
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.MaximizeBox = false;
            f.MinimizeBox = false;
            f.ShowInTaskbar = false;
            f.StartPosition = FormStartPosition.CenterParent;
        }

        public static FlowLayoutPanel Column()
        {
            FlowLayoutPanel p = new FlowLayoutPanel();
            p.FlowDirection = FlowDirection.TopDown;
            p.WrapContents = false;
            p.AutoSize = true;
            p.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            return p;
        }

        public static FlowLayoutPanel Row()
        {
            FlowLayoutPanel p = new FlowLayoutPanel();
            p.FlowDirection = FlowDirection.LeftToRight;   // mirrored automatically in RTL
            p.WrapContents = false;
            p.AutoSize = true;
            p.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            p.Margin = Padding.Empty;
            return p;
        }

        public static FlowLayoutPanel LabeledRow(string label, Control c)
        {
            FlowLayoutPanel row = Row();
            row.Margin = new Padding(0, Ui.S(4), 0, Ui.S(2));
            System.Windows.Forms.Label l = Label(label);
            l.MinimumSize = new Size(Ui.S(150), 0);
            row.Controls.Add(l);
            row.Controls.Add(c);
            return row;
        }

        public static System.Windows.Forms.Label Header(string text)
        {
            System.Windows.Forms.Label l = Label(text);
            l.Font = new Font(Ui.BaseFont, FontStyle.Bold);
            l.ForeColor = Ui.Accent;
            l.Margin = new Padding(0, Ui.S(16), 0, Ui.S(4));
            return l;
        }

        public static CheckBox Check(string text, bool value)
        {
            CheckBox c = new CheckBox();
            c.Text = text;
            c.Checked = value;
            c.AutoSize = true;
            c.Margin = new Padding(0, Ui.S(3), 0, Ui.S(3));
            return c;
        }

        public static System.Windows.Forms.Label Label(string text)
        {
            System.Windows.Forms.Label l = new System.Windows.Forms.Label();
            l.Text = text;
            l.AutoSize = true;
            l.Margin = new Padding(0, Ui.S(6), Ui.S(8), 0);
            return l;
        }

        public static System.Windows.Forms.Label Note(string text)
        {
            System.Windows.Forms.Label l = Label(text);
            l.ForeColor = Color.DimGray;
            l.Margin = new Padding(0, Ui.S(2), 0, 0);
            return l;
        }

        public static FlowLayoutPanel Buttons(Form f, out Button ok, out Button cancel)
        {
            FlowLayoutPanel row = Row();
            row.Margin = new Padding(0, Ui.S(20), 0, 0);
            ok = new Button();
            ok.Text = "حفظ";
            ok.AutoSize = true;
            ok.MinimumSize = new Size(Ui.S(96), 0);
            cancel = new Button();
            cancel.Text = "إلغاء";
            cancel.AutoSize = true;
            cancel.MinimumSize = new Size(Ui.S(96), 0);
            cancel.DialogResult = DialogResult.Cancel;
            row.Controls.Add(ok);
            row.Controls.Add(cancel);
            f.AcceptButton = ok;
            f.CancelButton = cancel;
            return row;
        }
    }
}
