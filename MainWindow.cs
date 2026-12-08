using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WorkLogLite
{
    internal sealed partial class MainWindow : Form
    {
        private static readonly Color Canvas = Color.FromArgb(243, 245, 248);
        private static readonly Color Ink = Color.FromArgb(35, 48, 65);
        private static readonly Color Muted = Color.FromArgb(71, 85, 103);
        private static readonly Color Blue = Color.FromArgb(53, 91, 143);
        private static readonly Color BlueWash = Color.FromArgb(227, 236, 248);
        private static readonly Color Green = Color.FromArgb(51, 127, 96);
        private static readonly Color Red = Color.FromArgb(170, 63, 66);
        private static readonly Color Orange = Color.FromArgb(157, 87, 37);
        private static readonly Color Line = Color.FromArgb(228, 233, 240);
        private static readonly Color White = Color.White;
        private static readonly string[] Groups = { "已逾期", "今天", "即将到期", "后续事项", "暂无截止日期" };
        private static readonly Color[] GroupColors = { Red, Blue, Orange, Muted, Muted };

        private readonly WorkStore store;
        private readonly WorkDatabase database;
        private readonly Timer reportSave = new Timer { Interval = 350 };
        private readonly WindowSession session;
        private MainWindow otherWindow;
        private readonly Dictionary<Guid, TaskCard> cards = new Dictionary<Guid, TaskCard>();
        private readonly Dictionary<Guid, WorkItem> dirty = new Dictionary<Guid, WorkItem>();
        private readonly Dictionary<int, Control> groupHeaders = new Dictionary<int, Control>();
        private Label emptyList;
        private Control lastFocus;
        private TextBox lastEditor;
        private Point hiddenScroll;
        private Font regular;
        private Font small;
        private Font bold;
        private Font title;
        private Font struck;
        private Font reportFont;
        private int layoutDpi = 96;
        private readonly TableLayoutPanel rows = new TableLayoutPanel();
        private readonly Panel header = new BufferedPanel();
        private readonly Panel footer = new BufferedPanel();
        private Panel body;
        private TextBox quick;
        private Label preview;
        private Label counts;
        private Label feedback;
        private Button pin;
        private Button undoButton;
        private TextBox report;
        private ContextMenuStrip settings;
        private string reportText;
        private string generatedReport;
        private DateTime? reportWeek;
        private string savedReportText;
        private bool refreshingReport;
        private bool storageFailed;
        private bool exchangeBusy;
        private string draft = "";
        private string status { get { return session.Status; } set { session.Status = value; } }
        private string view = "待完成";
        private readonly Dictionary<string, Button> viewTabs = new Dictionary<string, Button>();
        private readonly bool mini;
        private bool miniCompletedExpanded;
        private Action undo
        {
            get { return session.Undo; }
            set
            {
                session.Undo = value;
                if (value == null) session.UndoItem = null;
            }
        }

        private sealed class WindowSession
        {
            public string Status = "";
            public Action Undo;
            public WorkItem UndoItem;
            public bool MiniPinned = true;
            public bool TrayOnClose;
            public bool Quitting;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr parameter, string text);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr handle);

        public MainWindow(WorkStore store, WorkDatabase database) : this(store, database, new WindowSession(), false) { }

        private MainWindow(WorkStore store, WorkDatabase database, WindowSession session, bool mini)
        {
            this.store = store;
            this.database = database;
            this.session = session;
            this.mini = mini;
            Text = "WorkLog Lite";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            BackColor = Canvas;
            ForeColor = Ink;
            ClientSize = new Size(784, 676);
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.None;
            rows.Dock = DockStyle.Fill;
            rows.ColumnCount = 1;
            rows.RowCount = 3;
            rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            rows.RowStyles.Add(new RowStyle(SizeType.Absolute));
            rows.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            rows.RowStyles.Add(new RowStyle(SizeType.Absolute));
            rows.Margin = Padding.Empty;
            header.Dock = footer.Dock = DockStyle.Fill;
            header.Margin = footer.Margin = Padding.Empty;
            rows.Controls.Add(header, 0, 0);
            rows.Controls.Add(footer, 0, 2);
            Controls.Add(rows);
            reportSave.Tick += delegate { FlushReport(); };
            if (!mini)
            {
                LoadBackupPreferences();
                session.TrayOnClose = database.Setting("tray_on_close") == "1";
                session.MiniPinned = database.Setting("mini_pinned") != "0";
                string lastView = database.Setting("view");
                if (new[] { "待完成", "已完成", "本周总结" }.Contains(lastView)) view = lastView;
            }
        }

        protected override void OnLoad(EventArgs e)
        {
            layoutDpi = WindowDpi();
            UpdateMinimumSize();
            Rectangle area = Screen.FromControl(this).WorkingArea;
            Size chrome = Size - ClientSize;
            ClientSize = new Size(Math.Min(Pixels(mini ? 344 : 784), area.Width - chrome.Width),
                Math.Min(Pixels(mini ? 461 : 676), area.Height - chrome.Height));
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
            RestoreWindowBounds();
            RebuildAtDpi();
            base.OnLoad(e);
        }

        protected override void OnDpiChanged(DpiChangedEventArgs e)
        {
            base.OnDpiChanged(e);
            e.Cancel = true;
            ApplyDpi(e.DeviceDpiNew, e.SuggestedRectangle);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0312 && hotkeyId != 0 && message.WParam.ToInt64() == hotkeyId)
            {
                OpenDesktopWindow(false);
                return;
            }
            if (message.Msg != 0x02E0 || message.LParam == IntPtr.Zero)
            {
                base.WndProc(ref message);
                return;
            }
            // The native notification also covers launches without the WinForms config.
            int dpi = (int)(message.WParam.ToInt64() & 0xffff);
            IntPtr suggested = message.LParam;
            var bounds = Rectangle.FromLTRB(Marshal.ReadInt32(suggested), Marshal.ReadInt32(suggested, 4),
                Marshal.ReadInt32(suggested, 8), Marshal.ReadInt32(suggested, 12));
            base.WndProc(ref message);
            if (layoutDpi != dpi) ApplyDpi(dpi, bounds);
        }

        private void ApplyDpi(int dpi, Rectangle bounds)
        {
            if (dpi <= 0 || layoutDpi == dpi) return;
            int previousDpi = layoutDpi;
            layoutDpi = dpi;
            UpdateMinimumSize();
            Bounds = bounds;
            if (regular != null) RebuildAtDpi(previousDpi);
        }

        private int WindowDpi()
        {
            try
            {
                uint dpi = GetDpiForWindow(Handle);
                if (dpi > 0) return (int)dpi;
            }
            catch (EntryPointNotFoundException) { }
            return DeviceDpi;
        }

        private int Pixels(int units) { return (int)Math.Round(units * layoutDpi / 96.0); }
        private int Units(int pixels) { return (int)Math.Round(pixels * 96.0 / layoutDpi); }

        private void UpdateMinimumSize()
        {
            MinimumSize = new Size(Pixels(mini ? 300 : 540), Pixels(mini ? 330 : 410));
        }

        private Font UiFont(int size, FontStyle style = FontStyle.Regular, string family = "Microsoft YaHei UI")
        {
            return new Font(family, size * layoutDpi / 96f, style, GraphicsUnit.Pixel);
        }

        private Font[] CurrentFonts()
        {
            return new[] { regular, small, bold, title, struck, reportFont };
        }

        private void RebuildAtDpi(int previousDpi = 96)
        {
            Font[] old = CurrentFonts();
            bool focusQuick = quick != null && quick.Focused;
            int quickSelection = focusQuick ? quick.SelectionStart : 0;
            Point scroll = body == null ? Point.Empty : body.AutoScrollPosition;
            int reportSelection = report == null || report.IsDisposed ? 0 : report.SelectionStart;
            bool focusReport = report != null && !report.IsDisposed && report.Focused;
            Panel editingCard = body == null ? null : body.Controls.OfType<Panel>()
                .FirstOrDefault(card => card.Tag is WorkItem && card.ContainsFocus);
            TextBox childInput = editingCard == null ? null : ChildInput(editingCard);
            string childDraft = childInput != null && childInput.Focused ? childInput.Text : null;
            object editingItem = editingCard == null ? null : editingCard.Tag;
            regular = UiFont(13);
            small = UiFont(12);
            bold = UiFont(14, FontStyle.Bold);
            title = UiFont(21, FontStyle.Bold, "Segoe UI");
            struck = UiFont(13, FontStyle.Strikeout);
            reportFont = UiFont(15);
            if (trayMenu != null) trayMenu.Font = regular;
            Font = regular;
            Clear(footer);
            rows.RowStyles[2].Height = Pixels(32);
            BuildHeader();
            RebuildBody();
            body.AutoScrollPosition = new Point(0, (int)Math.Round(-scroll.Y * (double)layoutDpi / previousDpi));
            if (focusQuick && quick != null) { quick.Focus(); quick.SelectionStart = quickSelection; }
            if (focusReport && report != null) { report.Focus(); report.SelectionStart = reportSelection; }
            if (childDraft != null)
            {
                Panel updated = body.Controls.OfType<Panel>().FirstOrDefault(card => card.Tag == editingItem);
                TextBox input = updated == null ? null : ChildInput(updated);
                if (input != null) { input.Text = childDraft; input.Focus(); input.SelectionStart = input.TextLength; }
            }
            foreach (Font font in old) if (font != null) font.Dispose();
        }

        private Label LabelFor(string text, Font font, Color color)
        {
            return new Label
            {
                Text = text, Font = font, ForeColor = color, AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false, Margin = Padding.Empty
            };
        }

        private Button ButtonFor(string text, Action click, bool selected = false)
        {
            var button = new Button
            {
                Text = text, Font = small, Cursor = Cursors.Hand, FlatStyle = FlatStyle.Flat,
                ForeColor = selected ? Blue : Muted, BackColor = selected ? BlueWash : Canvas,
                UseVisualStyleBackColor = false, UseMnemonic = false
            };
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = BlueWash;
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(211, 225, 244);
            button.SizeChanged += delegate { RoundCorners(button, Pixels(5)); };
            if (click != null) button.Click += delegate { click(); };
            return button;
        }

        private void Put(Control parent, Control child, int x, int y, int width, int height,
            AnchorStyles anchor = AnchorStyles.Top | AnchorStyles.Left)
        {
            child.SetBounds(Pixels(x), Pixels(y), Math.Max(1, Pixels(width)), Math.Max(1, Pixels(height)));
            child.Anchor = anchor;
            parent.Controls.Add(child);
        }

        private static void Clear(Control parent)
        {
            while (parent.Controls.Count > 0) parent.Controls[0].Dispose();
        }

        private void BuildHeader()
        {
            header.SuspendLayout();
            Clear(header);
            viewTabs.Clear();
            if (settings != null) settings.Dispose();
            int width = Units(ClientSize.Width);
            int pad = mini ? 13 : 27;
            int headerHeight = mini ? 100 : 167;
            rows.RowStyles[0].Height = Pixels(headerHeight);
            header.Size = new Size(ClientSize.Width, Pixels(headerHeight));
            var right = AnchorStyles.Top | AnchorStyles.Right;
            var fill = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            if (mini)
            {
                Put(header, LabelFor("待完成", bold, Ink), pad, 8, 100, 25);
                pin = ButtonFor(PinText(), TogglePin, TopMost);
                Put(header, pin, width - 150, 8, 52, 25, right);
                Put(header, ButtonFor("恢复主窗口", ToggleMini), width - 93, 8, 80, 25, right);
            }
            else
            {
                var mark = new RoundedPanel(Pixels(6)) { BackColor = Blue };
                Put(header, mark, pad, 15, 25, 25);
                var tick = LabelFor("✓", bold, White);
                tick.TextAlign = ContentAlignment.MiddleCenter;
                Put(mark, tick, 0, 0, 25, 25);
                Put(header, LabelFor("WorkLog Lite", title, Ink), pad + 34, 11, 185, 32);
                pin = ButtonFor(PinText(), TogglePin, TopMost);
                Put(header, pin, width - pad - 176, 14, 52, 27, right);
                Put(header, ButtonFor("迷你窗口", ToggleMini), width - pad - 120, 14, 65, 27, right);
                var configuration = ButtonFor("设置", null);
                settings = new ContextMenuStrip { Font = regular };
                var option = new ToolStripMenuItem("迷你窗口默认置顶") { Checked = session.MiniPinned, CheckOnClick = true };
                option.Click += delegate
                {
                    bool desired = !session.MiniPinned;
                    if (SaveSetting("mini_pinned", desired ? "1" : "0"))
                    {
                        session.MiniPinned = desired;
                        if (otherWindow != null) otherWindow.TopMost = desired;
                    }
                    option.Checked = session.MiniPinned;
                };
                option.CheckOnClick = false;
                settings.Items.Add(option);
                settings.Items.Add("管理分类", null, delegate { ManageCategories(); });
                settings.Items.Add(new ToolStripSeparator());
                settings.Items.Add("导出全部数据…", null, async delegate { await ExportAllData(); });
                settings.Items.Add("导入历史数据…", null, async delegate { await ImportHistory(); });
                AddBackupMenu();
                AddDesktopMenu();
                settings.Items.Add("版本与数据位置", null, delegate
                {
                    MessageBox.Show(this, "WorkLog Lite " + ExchangePackage.SoftwareVersion + "\n\n数据位置\n" +
                        database.DataPath, "版本与数据位置", MessageBoxButtons.OK, MessageBoxIcon.Information);
                });
                configuration.Click += delegate
                {
                    settings.Show(configuration, new Point(0, configuration.Height), ToolStripDropDownDirection.BelowLeft);
                };
                Put(header, configuration, width - pad - 50, 14, 50, 27, right);

                counts = LabelFor("", small, Muted);
                Put(header, counts, pad, 44, width - 2 * pad, 20, fill);
                string[] tabs = { "待完成", "已完成", "本周总结" };
                int x = pad;
                foreach (string tab in tabs)
                {
                    string selected = tab;
                    int tabWidth = tab == "本周总结" ? 86 : 72;
                    var button = ButtonFor(tab, delegate { SwitchView(selected); }, tab == view);
                    viewTabs.Add(tab, button);
                    Put(header, button, x, 133, tabWidth, 27);
                    x += tabWidth + 7;
                }
            }

            int fieldWidth = width - 2 * pad;
            quick = InlineInput(header, pad, mini ? 37 : 68, fieldWidth, mini ? 32 : 35,
                White, "快速新增工作", "分类 / 工作内容 / 截止日期", draft);
            preview = LabelFor("", small, Muted);
            Put(header, preview, pad + 2, mini ? 71 : 105, fieldWidth - 4, 22, fill);
            quick.TextChanged += delegate { draft = quick.Text; UpdatePreview(); };
            quick.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                AddQuick();
            };
            UpdatePreview();
            header.ResumeLayout();
            UpdateCounts();
        }

        private TextBox InlineInput(Control parent, int x, int y, int width, int height,
            Color background, string name, string cue, string value = "")
        {
            var field = new RoundedPanel(Pixels(7)) { BackColor = background };
            var fill = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Put(parent, field, x, y, width, height, fill);
            var input = new TextBox { BorderStyle = BorderStyle.None, Text = value, ForeColor = Ink,
                BackColor = background, AccessibleName = name, Name = name, Font = regular };
            input.Enter += delegate { lastEditor = input; };
            Put(field, input, 10, 0, width - 20, height, fill);
            input.Top = Math.Max(0, (field.ClientSize.Height - input.Height) / 2);
            SendMessage(input.Handle, 0x1501, new IntPtr(1), cue);
            return input;
        }

        private void UpdatePreview()
        {
            string error;
            WorkItem item = WorkStore.Parse(quick.Text, DateTime.Today, out error);
            preview.ForeColor = Muted;
            preview.Text = string.IsNullOrWhiteSpace(quick.Text)
                ? (mini ? "输入后按回车添加" : "例如  日常工作 / 整理例会纪要 / 下周一    ·    回车添加")
                : item == null ? error : WorkStore.Category(item) + "  ·  " + item.Name + "  ·  " + WorkStore.DateLabel(item.Due);
        }

        private void AddQuick()
        {
            string error;
            WorkItem item = WorkStore.Parse(quick.Text, DateTime.Today, out error);
            if (item == null) { preview.Text = error; return; }
            store.Items.Add(item);
            if (!PersistItem(item)) return;
            quick.Clear();
            status = "已添加工作";
            if (!mini && view == "已完成") SwitchView("待完成");
            UpdateItem(item, true, false);
        }

        private void UpdateCounts()
        {
            if (mini) return;
            DateTime today = DateTime.Today;
            int pending = store.Items.Count(item => !item.Completed.HasValue);
            int overdue = store.Items.Count(item => !item.Completed.HasValue && item.Due < today);
            int completed = store.Items.Count(item => WorkStore.InWeek(item.Completed, WorkStore.WeekStart(today)));
            counts.Text = today.ToString("M月d日 dddd", System.Globalization.CultureInfo.GetCultureInfo("zh-CN")) +
                "     ·     待完成 " + pending + "     逾期 " + overdue + "     本周完成 " + completed;
        }

        private string PinText() { return TopMost ? "已置顶" : "置顶"; }

        private void TogglePin()
        {
            if (mini && !SaveSetting("mini_pinned", TopMost ? "0" : "1")) return;
            TopMost = !TopMost;
            if (mini) session.MiniPinned = TopMost;
            pin.Text = PinText();
            pin.BackColor = TopMost ? BlueWash : Canvas;
            pin.ForeColor = TopMost ? Blue : Muted;
        }

        private void ToggleMini()
        {
            if (!FlushReport()) return;
            if (otherWindow == null)
            {
                otherWindow = new MainWindow(store, database, session, true) { otherWindow = this, TopMost = session.MiniPinned };
            }
            var target = otherWindow;
            lastFocus = lastEditor != null && lastEditor.CanFocus ? lastEditor : FindFocused(this);
            hiddenScroll = body.AutoScrollPosition;
            target.draft = draft;
            if (target.quick != null && target.quick.Text != target.draft) target.quick.Text = target.draft;
            target.ApplyPendingChanges();
            if (target.mini && target.pin != null)
            {
                target.pin.Text = target.PinText();
                target.pin.BackColor = target.TopMost ? BlueWash : Canvas;
            }
            target.Show();
            target.Activate();
            if (target.lastFocus != null && !target.lastFocus.IsDisposed && target.lastFocus.CanFocus)
                target.lastFocus.Focus();
            target.RestoreScroll(target.hiddenScroll);
            Hide();
        }

        private static Control FindFocused(ContainerControl container)
        {
            Control current = container.ActiveControl;
            while (current is ContainerControl && ((ContainerControl)current).ActiveControl != null)
                current = ((ContainerControl)current).ActiveControl;
            return current;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (otherWindow != null)
            {
                var target = otherWindow;
                otherWindow = null;
                target.otherWindow = null;
                target.Close();
            }
            base.OnFormClosed(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (exchangeBusy) { e.Cancel = true; return; }
            if (!storageFailed)
            {
                if (!FlushReport()) { e.Cancel = true; return; }
                SaveWindowBounds();
            }
            if (!storageFailed && !session.Quitting && session.TrayOnClose && e.CloseReason == CloseReason.UserClosing &&
                (mini ? otherWindow != null && otherWindow.tray != null : tray != null))
            {
                e.Cancel = true;
                Hide();
                return;
            }
            session.Quitting = true;
            base.OnFormClosing(e);
        }

        protected override void OnResizeEnd(EventArgs e)
        {
            base.OnResizeEnd(e);
            if (body != null && !storageFailed && !exchangeBusy) SaveWindowBounds();
        }

        private void SaveWindowBounds()
        {
            if (body == null) return;
            Rectangle size = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            SaveSetting(mini ? "mini_bounds" : "main_bounds",
                string.Join(",", new[] { size.X, size.Y, Units(size.Width), Units(size.Height),
                    WindowState == FormWindowState.Maximized ? 1 : 0 }));
        }

        private void RestoreWindowBounds()
        {
            string value = database.Setting(mini ? "mini_bounds" : "main_bounds");
            if (value == null) return;
            string[] parts = value.Split(',');
            var numbers = new int[5];
            if (parts.Length != numbers.Length) return;
            for (int i = 0; i < parts.Length; i++) if (!int.TryParse(parts[i], out numbers[i])) return;
            if (numbers[2] < 1 || numbers[2] > 10000 || numbers[3] < 1 || numbers[3] > 10000) return;
            var bounds = new Rectangle(numbers[0], numbers[1], Pixels(numbers[2]), Pixels(numbers[3]));
            Rectangle screen = Screen.FromRectangle(bounds).WorkingArea;
            if (!screen.IntersectsWith(bounds)) return;
            bounds.Width = Math.Min(bounds.Width, screen.Width);
            bounds.Height = Math.Min(bounds.Height, screen.Height);
            bounds.X = Math.Max(screen.Left, Math.Min(bounds.X, screen.Right - bounds.Width));
            bounds.Y = Math.Max(screen.Top, Math.Min(bounds.Y, screen.Bottom - bounds.Height));
            Bounds = bounds;
            if (numbers[4] == 1) WindowState = FormWindowState.Maximized;
        }

        private void SwitchView(string selected)
        {
            if (view == selected) return;
            if (!FlushReport()) return;
            if (!SaveSetting("view", selected)) return;
            if (selected == "本周总结") reportWeek = null;
            SetViewTabSelected(viewTabs[view], false);
            view = selected;
            SetViewTabSelected(viewTabs[view], true);
            RebuildBody();
        }

        private static void SetViewTabSelected(Button button, bool selected)
        {
            button.BackColor = selected ? BlueWash : Canvas;
            button.ForeColor = selected ? Blue : Muted;
        }

        private void RebuildBody()
        {
            rows.SuspendLayout();
            if (body != null) body.Dispose();
            cards.Clear();
            groupHeaders.Clear();
            dirty.Clear();
            emptyList = null;
            report = null;
            body = new BufferedPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, AutoScroll = true };
            rows.Controls.Add(body, 0, 1);
            rows.ResumeLayout(true);
            if (!mini && view == "本周总结") BuildReport();
            else BuildList();
            UpdateCounts();
            UpdateFooter();
        }

        private void UpdateFooter()
        {
            int pad = mini ? 13 : 27;
            if (feedback == null || feedback.IsDisposed)
            {
                feedback = LabelFor("", small, Muted);
                Put(footer, feedback, pad, 1, Units(footer.Width) - 2 * pad - 64, 29,
                    AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right);
                undoButton = ButtonFor("撤销", UndoCompletion, true);
                Put(footer, undoButton, Units(footer.Width) - pad - 65, 2, 65, 26, AnchorStyles.Top | AnchorStyles.Right);
            }
            feedback.Text = status;
            undoButton.Visible = undo != null;
        }

        private void UndoCompletion()
        {
            if (undo == null) return;
            WorkItem item = session.UndoItem;
            bool wasCompleted = item.Completed.HasValue;
            undo();
            undo = null;
            status = "已撤销";
            if (!PersistItem(item)) return;
            if (!mini && view == "已完成" && wasCompleted && !item.Completed.HasValue) SwitchView("待完成");
            UpdateItem(item, true, false);
        }

        private void BuildList()
        {
            body.SuspendLayout();
            try
            {
                foreach (WorkItem item in store.Items)
                    if (ShouldShow(item)) CreateCard(item);
                LayoutList();
            }
            finally { body.ResumeLayout(true); }
        }

        private bool ShouldShow(WorkItem item)
        {
            if (!mini) return view == "已完成" ? item.Completed.HasValue : !item.Completed.HasValue;
            return !item.Completed.HasValue || miniCompletedExpanded;
        }

        private void CreateCard(WorkItem item)
        {
            var card = new TaskCard(this, item);
            cards.Add(item.Id, card);
            body.Controls.Add(card);
            card.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        }

        private bool SyncCard(WorkItem item)
        {
            TaskCard card;
            bool visible = store.Items.Contains(item) && ShouldShow(item);
            if (!cards.TryGetValue(item.Id, out card))
            {
                if (!visible) return false;
                CreateCard(item);
                return true;
            }
            if (!visible)
            {
                cards.Remove(item.Id);
                card.Dispose();
                return true;
            }
            int height = card.Height;
            card.Sync();
            return height != card.Height;
        }

        private void UpdateItem(WorkItem item, bool reorder = false, bool save = true)
        {
            if (save && !PersistItem(item)) return;
            ApplyItems(new[] { item }, reorder);
            if (otherWindow != null) otherWindow.dirty[item.Id] = item;
        }

        private bool PersistItem(WorkItem item)
        {
            try { database.SaveTask(item, store.Items.Contains(item)); return true; }
            catch (Exception error)
            {
                undo = null;
                status = "保存失败";
                ShowStorageError(error);
                try { database.Load(store); }
                catch (Exception unreadable)
                {
                    storageFailed = true;
                    if (otherWindow != null) otherWindow.storageFailed = true;
                    ShowStorageError(unreadable);
                    Application.Exit();
                    return false;
                }
                RebuildBody();
                if (otherWindow != null && otherWindow.body != null) otherWindow.RebuildBody();
                return false;
            }
        }

        private bool SaveSetting(string key, string value)
        {
            try { database.SaveSetting(key, value); return true; }
            catch (Exception error) { ShowStorageError(error); return false; }
        }

        private void ShowStorageError(Exception error)
        {
            MessageBox.Show(this, "无法保存或读取本地数据。\n" + error.Message, Text,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void ApplyPendingChanges()
        {
            if (body == null) return;
            ApplyItems(dirty.Values, dirty.Count > 0);
            dirty.Clear();
        }

        private void ApplyItems(IEnumerable<WorkItem> changed, bool reorder)
        {
            if (mini || view != "本周总结")
            {
                Point scroll = body.AutoScrollPosition;
                body.SuspendLayout();
                try
                {
                    foreach (WorkItem item in changed) reorder |= SyncCard(item);
                    if (reorder) LayoutList();
                }
                finally { body.ResumeLayout(true); }
                if (reorder) RestoreScroll(scroll);
            }
            UpdateCounts();
            UpdateFooter();
        }

        private void RestoreScroll(Point scroll)
        {
            if (body.AutoScrollPosition != scroll)
                body.AutoScrollPosition = new Point(-scroll.X, -scroll.Y);
        }

        private void LayoutList()
        {
            int pad = mini ? 13 : 27;
            int y = 0;
            DateTime today = DateTime.Today;
            var used = new HashSet<int>();
            var orderedCards = store.Items.Where(item => cards.ContainsKey(item.Id)).Select(item => cards[item.Id]);
            var pending = orderedCards.Where(card => !card.Item.Completed.HasValue)
                .OrderBy(card => card.Item.Due ?? DateTime.MaxValue);
            foreach (var group in pending.GroupBy(card => WorkStore.Group(card.Item, today)))
            {
                int key = group.Key;
                used.Add(key);
                Control heading;
                if (!groupHeaders.TryGetValue(key, out heading))
                {
                    var groupPanel = new BufferedPanel();
                    Put(body, groupPanel, pad, 0, 195, 23);
                    Put(groupPanel, new RoundedPanel(Pixels(3)) { BackColor = GroupColors[key] }, 3, 8, 6, 6);
                    Put(groupPanel, LabelFor("", small, GroupColors[key]), 16, 0, 178, 22);
                    groupHeaders.Add(key, heading = groupPanel);
                }
                heading.Controls[1].Text = Groups[key] + "  " + group.Count();
                heading.Top = y + body.AutoScrollPosition.Y;
                y += Pixels(23);
                foreach (TaskCard card in group) PlaceCard(card, ref y);
            }

            bool noItems = mini ? !pending.Any() : cards.Count == 0;
            if (noItems && emptyList == null)
            {
                emptyList = LabelFor("暂无" + (mini ? "待完成" : view) + "工作", regular, Muted);
                Put(body, emptyList, pad, 0, 220, 32);
            }
            if (emptyList != null)
            {
                emptyList.Visible = noItems;
                if (noItems)
                {
                    emptyList.Top = y + body.AutoScrollPosition.Y;
                    y += Pixels(35);
                }
            }

            int completedCount = mini ? store.Items.Count(item => item.Completed.HasValue) : 0;
            if (completedCount > 0)
            {
                const int key = 5;
                used.Add(key);
                Control heading;
                if (!groupHeaders.TryGetValue(key, out heading))
                {
                    heading = ButtonFor("", ToggleCompletedGroup);
                    Put(body, heading, pad, 0, 96, 25);
                    groupHeaders.Add(key, heading);
                }
                heading.Text = "已完成  " + completedCount + (miniCompletedExpanded ? "  ⌃" : "  ⌄");
                heading.BackColor = miniCompletedExpanded ? BlueWash : Canvas;
                heading.Top = y + body.AutoScrollPosition.Y;
                y += Pixels(29);
            }
            foreach (TaskCard card in orderedCards.Where(card => card.Item.Completed.HasValue)
                .OrderByDescending(card => card.Item.Completed))
                PlaceCard(card, ref y);

            foreach (int key in groupHeaders.Keys.Where(key => !used.Contains(key)).ToArray())
            {
                groupHeaders[key].Dispose();
                groupHeaders.Remove(key);
            }
            body.AutoScrollMinSize = new Size(0, y);
        }

        private void PlaceCard(TaskCard card, ref int y)
        {
            int pad = Pixels(mini ? 13 : 27);
            card.SetBounds(pad, y + body.AutoScrollPosition.Y, Math.Max(1, body.ClientSize.Width - 2 * pad), card.Height);
            y += card.Height + Pixels(5);
        }

        private void ToggleCompletedGroup()
        {
            miniCompletedExpanded = !miniCompletedExpanded;
            ApplyItems(store.Items.Where(item => item.Completed.HasValue), true);
        }

        private sealed class TaskCard : RoundedPanel
        {
            private readonly MainWindow window;
            public readonly WorkItem Item;
            private readonly CheckBox checkbox;
            private readonly Label name;
            private readonly Label category;
            private readonly Label due;
            private readonly Label derivedDate;
            private readonly Button completionDate;
            private readonly Button expand;
            private readonly int baseHeight;
            private readonly Dictionary<Guid, ChildRow> childRows = new Dictionary<Guid, ChildRow>();
            private Panel details;
            private ProgressLine progress;
            private TextBox add;
            private bool syncing;
            private static readonly AnchorStyles Fill = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            private static readonly AnchorStyles AlignRight = AnchorStyles.Top | AnchorStyles.Right;

            public TaskCard(MainWindow window, WorkItem item) : base(window.Pixels(8))
            {
                this.window = window;
                Item = item;
                Tag = item;
                BackColor = White;
                baseHeight = window.mini ? 49 : 53;
                Width = window.body.ClientSize.Width - 2 * window.Pixels(window.mini ? 13 : 27);
                checkbox = Check(false, "");
                checkbox.CheckedChanged += delegate { if (!syncing) window.SetComplete(Item, checkbox.Checked); };
                window.Put(this, checkbox, 12, 9, 21, 21);
                name = window.LabelFor("", window.bold, Ink);
                window.Put(this, name, 37, 4, window.Units(Width) - 103, 26, Fill);
                category = window.LabelFor("", window.small, Muted);
                window.Put(this, category, 37, 27, 1, 19, Fill);
                due = window.LabelFor("", window.small, Muted);
                due.TextAlign = ContentAlignment.MiddleRight;
                window.Put(this, due, window.Units(Width) - 109, 27, 94, 19, AlignRight);
                int completionX = window.Units(Width) - 213;
                derivedDate = window.LabelFor("", window.small, Muted);
                window.Put(this, derivedDate, completionX, 26, 98, 21, AlignRight);
                completionDate = window.CompletionButton(() => Item.Completed, date => window.ChangeCompletionDate(Item, null, date));
                window.Put(this, completionDate, completionX, 26, 98, 21, AlignRight);
                expand = window.ButtonFor("", delegate
                {
                    Item.Expanded = !Item.Expanded;
                    window.UpdateItem(Item);
                });
                window.Put(this, expand, window.Units(Width) - 65, 5, 54, 22, AlignRight);

                var menu = new ContextMenuStrip { Font = window.regular };
                menu.Items.Add("编辑工作", null, delegate { window.EditItem(Item); });
                menu.Items.Add("补充工作记录", null, delegate { window.EditNotes(Item); });
                menu.Items.Add("修改补充记录", null, delegate { window.EditExistingNote(Item); });
                menu.Items.Add("删除工作", null, delegate
                {
                    if (MessageBox.Show(window, "删除「" + Item.Name + "」？", window.Text, MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question) != DialogResult.Yes) return;
                    int index = window.store.Items.IndexOf(Item);
                    window.store.Items.RemoveAt(index);
                    window.RememberChange(Item, "已删除工作", delegate { window.store.Items.Insert(index, Item); });
                    window.UpdateItem(Item, true);
                });
                ContextMenuStrip = name.ContextMenuStrip = category.ContextMenuStrip = due.ContextMenuStrip = menu;
                Disposed += delegate { menu.Dispose(); };
                Sync();
            }

            public void Sync()
            {
                syncing = true;
                SuspendLayout();
                try
                {
                    bool completed = Item.Completed.HasValue;
                    checkbox.Checked = completed;
                    checkbox.AccessibleName = Item.Name + "完成状态";
                    name.Text = Item.Name;
                    category.Text = WorkStore.Category(Item);
                    category.Width = Math.Max(1, Width - window.Pixels(147 + (completed ? 98 : 0)));
                    int group = WorkStore.Group(Item, DateTime.Today);
                    due.ForeColor = completed ? Muted : GroupColors[group];
                    due.Text = (group == 1 && !completed ? "今天 · " : "") + WorkStore.DateLabel(Item.Due);

                    bool editable = completed && Item.Children.Count == 0;
                    completionDate.Visible = editable;
                    derivedDate.Visible = completed && !editable;
                    if (completed)
                    {
                        string text = "完成 " + CompletionLabel(Item.Completed.Value);
                        derivedDate.Text = text;
                        SetCompletionText(completionDate, text, Item.Name, Item.Completed.Value);
                    }

                    int done = Item.Children.Count(child => child.Completed.HasValue);
                    expand.Text = (Item.Children.Count == 0 ? "" : done + "/" + Item.Children.Count + "  ") +
                        (Item.Expanded ? "⌃" : "⌄");
                    expand.AccessibleName = Item.Expanded ? "折叠子任务" : "展开子任务";
                    expand.ForeColor = Item.Expanded ? Blue : Muted;
                    expand.BackColor = Item.Expanded ? BlueWash : White;
                    if (Item.Expanded || details != null) SyncChildren(done);
                    Height = window.Pixels(baseHeight + (Item.Expanded ? 45 + Item.Children.Count * 24 : 0));
                    if (details != null) details.Visible = Item.Expanded;
                }
                finally
                {
                    ResumeLayout(true);
                    syncing = false;
                }
            }

            private void SyncChildren(int done)
            {
                if (details == null)
                {
                    details = new BufferedPanel { BackColor = White };
                    window.Put(this, details, 0, baseHeight, window.Units(Width), 1, Fill);
                    progress = new ProgressLine() { BackColor = White };
                    window.Put(details, progress, 37, 0, window.Units(Width) - 53, 4, Fill);
                    add = window.InlineInput(details, 37, 9, window.Units(Width) - 53, 27,
                        Canvas, "添加子任务", "＋ 添加子任务，按回车");
                    add.KeyDown += delegate(object sender, KeyEventArgs e)
                    {
                        if (e.KeyCode != Keys.Enter) return;
                        e.SuppressKeyPress = true;
                        if (string.IsNullOrWhiteSpace(add.Text)) return;
                        Item.Children.Add(new Subtask { Name = add.Text.Trim() });
                        add.Clear();
                        Item.UpdateCompletion();
                        window.undo = null;
                        window.status = "已添加子任务";
                        window.UpdateItem(Item);
                    };
                }
                details.SuspendLayout();
                try
                {
                    var live = new HashSet<Guid>(Item.Children.Select(child => child.Id));
                    foreach (Guid id in childRows.Keys.Where(id => !live.Contains(id)).ToArray())
                    {
                        childRows[id].Dispose();
                        childRows.Remove(id);
                    }
                    int y = 8;
                    foreach (Subtask child in Item.Children)
                    {
                        ChildRow row;
                        if (!childRows.TryGetValue(child.Id, out row))
                        {
                            row = new ChildRow(this, child);
                            childRows.Add(child.Id, row);
                            window.Put(details, row, 0, y, window.Units(details.Width), 24, Fill);
                        }
                        row.Top = window.Pixels(y);
                        row.Sync();
                        y += 24;
                    }
                    add.Parent.Top = window.Pixels(y + 1);
                    details.Height = window.Pixels(y + 37);
                    progress.SetProgress(done, Item.Children.Count);
                }
                finally { details.ResumeLayout(true); }
            }

            private sealed class ChildRow : BufferedPanel
            {
                private readonly TaskCard card;
                private readonly Subtask child;
                private readonly CheckBox check;
                private readonly Label label;
                private readonly Button date;
                private bool syncing;
                private DateTime? displayedDate;

                public ChildRow(TaskCard card, Subtask child)
                {
                    this.card = card;
                    this.child = child;
                    var window = card.window;
                    int width = window.Units(card.details.Width);
                    Width = card.details.Width;
                    check = Check(false, "");
                    check.CheckedChanged += delegate { if (!syncing) window.SetChild(card.Item, child, check.Checked); };
                    window.Put(this, check, 37, 2, 21, 21);
                    label = window.LabelFor("", window.regular, Ink);
                    window.Put(this, label, 60, 0, width - 152, 23, Fill);
                    date = window.CompletionButton(() => child.Completed, value => window.ChangeCompletionDate(card.Item, child, value));
                    window.Put(this, date, width - 92, 0, 76, 23, AlignRight);
                    var menu = new ContextMenuStrip { Font = window.regular };
                    menu.Items.Add("编辑子任务", null, delegate
                    {
                        string[] edit = window.EditFields("编辑子任务", new[] { "名称" }, new[] { child.Name });
                        if (edit != null) { child.Name = edit[0]; window.UpdateItem(card.Item); }
                    });
                    menu.Items.Add("删除子任务", null, delegate
                    {
                        int index = card.Item.Children.IndexOf(child);
                        DateTime? previous = card.Item.Completed;
                        card.Item.Children.RemoveAt(index);
                        card.Item.UpdateCompletion();
                        window.RememberChange(card.Item, previous == null && card.Item.Completed != null
                            ? "已完成 · " + card.Item.Name : "已删除子任务",
                            delegate { card.Item.Children.Insert(index, child); card.Item.Completed = previous; });
                        window.UpdateItem(card.Item);
                    });
                    label.ContextMenuStrip = check.ContextMenuStrip = menu;
                    Disposed += delegate { menu.Dispose(); };
                }

                public void Sync()
                {
                    if (label.Text == child.Name && displayedDate == child.Completed) return;
                    syncing = true;
                    check.Checked = child.Completed.HasValue;
                    check.AccessibleName = child.Name + "完成状态";
                    label.Text = child.Name;
                    label.Font = check.Checked ? card.window.struck : card.window.regular;
                    label.ForeColor = check.Checked ? Color.FromArgb(101, 116, 133) : Ink;
                    date.Visible = check.Checked;
                    if (child.Completed.HasValue)
                        SetCompletionText(date, CompletionLabel(child.Completed.Value), child.Name, child.Completed.Value);
                    displayedDate = child.Completed;
                    syncing = false;
                }
            }
        }

        private static CheckBox Check(bool value, string name)
        {
            return new CheckBox
            {
                Checked = value, AccessibleName = name, Cursor = Cursors.Hand, BackColor = White,
                FlatStyle = FlatStyle.System
            };
        }

        private static TextBox ChildInput(Control card)
        {
            return card.Controls.Find("添加子任务", true).FirstOrDefault() as TextBox;
        }

        private static string CompletionLabel(DateTime date)
        {
            return date.ToString("MM'月'dd'日'", System.Globalization.CultureInfo.InvariantCulture);
        }

        private Button CompletionButton(Func<DateTime?> current, Action<DateTime> change)
        {
            var button = ButtonFor("", null);
            button.BackColor = White;
            button.TextAlign = ContentAlignment.MiddleRight;
            button.Click += delegate
            {
                DateTime? value = current();
                if (value.HasValue) PickCompletionDate(button, value.Value, change);
            };
            return button;
        }

        private static void SetCompletionText(Button button, string text, string name, DateTime date)
        {
            button.Text = text;
            button.AccessibleName = name + " 完成日期 " + CompletionLabel(date) + "，点击修改";
        }

        private void PickCompletionDate(Control anchor, DateTime current, Action<DateTime> change)
        {
            var calendar = new MonthCalendar
            {
                Font = regular, MaxSelectionCount = 1, MaxDate = DateTime.Today, ShowToday = false,
                AccessibleName = "选择完成日期"
            };
            calendar.SetDate(current > calendar.MaxDate ? calendar.MaxDate : current);
            var host = new ToolStripControlHost(calendar) { Margin = Padding.Empty };
            var popup = new ToolStripDropDown { Padding = new Padding(Pixels(4)) };
            popup.Items.Add(host);
            bool committing = false;
            Action<DateTime> commit = delegate(DateTime date)
            {
                if (committing) return;
                committing = true;
                BeginInvoke(new Action(delegate
                {
                    if (!popup.IsDisposed) popup.Close();
                    change(date.Date);
                }));
            };
            calendar.DateSelected += delegate(object sender, DateRangeEventArgs e) { commit(e.Start); };
            calendar.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode != Keys.Enter && e.KeyCode != Keys.Escape) return;
                e.SuppressKeyPress = true;
                if (e.KeyCode == Keys.Enter) commit(calendar.SelectionStart);
                else popup.Close();
            };
            popup.Closed += delegate { BeginInvoke(new Action(popup.Dispose)); };
            popup.Show(anchor, new Point(0, anchor.Height), ToolStripDropDownDirection.BelowLeft);
            calendar.Focus();
        }

        private void ChangeCompletionDate(WorkItem item, Subtask child, DateTime date)
        {
            DateTime? previous = child == null ? item.Completed : child.Completed;
            if (!previous.HasValue || date > DateTime.Today || date == previous.Value.Date) return;
            DateTime? previousParent = item.Completed;
            if (child == null) item.Completed = date;
            else
            {
                child.Completed = date;
                item.UpdateCompletion();
            }
            RememberChange(item, "已修改完成日期", delegate
            {
                if (child != null) child.Completed = previous;
                item.Completed = previousParent;
            });
            UpdateItem(item, child == null || previousParent != item.Completed);
        }

        private void RememberChange(WorkItem item, string message, Action restore)
        {
            session.UndoItem = item;
            undo = restore;
            status = message;
        }

        private void SetChild(WorkItem item, Subtask child, bool completed)
        {
            DateTime? previous = child.Completed;
            DateTime? previousParent = item.Completed;
            child.Completed = completed ? DateTime.Today : (DateTime?)null;
            item.UpdateCompletion();
            string message = previousParent == null && item.Completed != null ? "已完成 · " + item.Name
                : previousParent != null && item.Completed == null ? "已移回待完成"
                : completed ? "已完成子任务" : "已取消子任务完成";
            RememberChange(item, message, delegate { child.Completed = previous; item.Completed = previousParent; });
            UpdateItem(item, previousParent != item.Completed);
        }

        private void SetComplete(WorkItem item, bool completed)
        {
            DateTime? previous = item.Completed;
            var previousChildren = item.Children.Select(child => child.Completed).ToArray();
            item.SetCompletion(completed);
            RememberChange(item, completed ? "已完成 · " + item.Name : "已移回待完成", delegate
            {
                item.Completed = previous;
                for (int i = 0; i < item.Children.Count; i++) item.Children[i].Completed = previousChildren[i];
            });
            UpdateItem(item, previous != item.Completed);
        }

        private void EditItem(WorkItem item)
        {
            string[] values = EditFields("编辑工作", new[] { "名称", "分类", "截止日期（可留空）" },
                new[] { item.Name, item.Category, item.Due.HasValue ? item.Due.Value.ToString("yyyy-MM-dd") : "" }, true);
            if (values == null) return;
            DateTime? due;
            WorkStore.TryDue(values[2], DateTime.Today, out due);
            item.Name = values[0];
            item.Category = values[1];
            item.Due = due;
            UpdateItem(item, true);
        }

        private void EditNotes(WorkItem item)
        {
            string history = string.Join(Environment.NewLine, item.Notes.Select(note =>
                note.Date.ToString("M月d日") + "  " + note.Text));
            string[] values = EditFields("补充工作记录", new[] { "新记录" }, new[] { "" }, false, history);
            if (values == null) return;
            item.Notes.Add(new Note { Date = DateTime.Now, Text = values[0] });
            status = "已保存补充记录";
            UpdateItem(item);
        }

        private void EditExistingNote(WorkItem item)
        {
            if (item.Notes.Count == 0)
            {
                MessageBox.Show(this, "暂无补充记录。", Text);
                return;
            }
            var notes = item.Notes.ToArray();
            int index = PickEntry("选择补充记录", notes.Select(note =>
                note.Date.ToString("yyyy-MM-dd HH:mm") + "  " + note.Text).ToArray());
            if (index < 0) return;
            string[] values = EditFields("修改补充记录", new[] { "记录内容" }, new[] { notes[index].Text });
            if (values == null) return;
            notes[index].Text = values[0];
            status = "已保存补充记录";
            UpdateItem(item);
        }

        private int PickEntry(string heading, string[] entries)
        {
            using (var dialog = new Form { Text = heading, Font = regular, StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(Pixels(360), Pixels(240)), MinimizeBox = false, MaximizeBox = false,
                FormBorderStyle = FormBorderStyle.FixedDialog, ShowInTaskbar = false, AutoScaleMode = AutoScaleMode.None })
            {
                var list = new ListBox { HorizontalScrollbar = true };
                list.Items.AddRange(entries);
                if (entries.Length > 0) list.SelectedIndex = 0;
                Put(dialog, list, 14, 14, 332, 175);
                var ok = ButtonFor("继续", delegate { if (list.SelectedIndex >= 0) dialog.DialogResult = DialogResult.OK; }, true);
                Put(dialog, ok, 272, 196, 74, 28);
                dialog.AcceptButton = ok;
                return dialog.ShowDialog(this) == DialogResult.OK ? list.SelectedIndex : -1;
            }
        }

        private void ManageCategories()
        {
            try
            {
                string[] categories = database.Categories();
                int index = PickEntry("管理分类", new[] { "＋ 新增分类" }.Concat(categories).ToArray());
                if (index < 0) return;
                string current = index == 0 ? null : categories[index - 1];
                string next;
                if (current == null)
                {
                    var values = EditFields("新增分类", new[] { "名称" }, new[] { "" });
                    if (values == null) return;
                    next = values[0];
                }
                else
                {
                    int action = PickEntry(current, new[] { "重命名分类", "删除分类，将关联任务设为未分类" });
                    if (action < 0) return;
                    next = null;
                    if (action == 0)
                    {
                        var values = EditFields("重命名分类", new[] { "名称" }, new[] { current });
                        if (values == null || values[0] == current) return;
                        next = values[0];
                    }
                    else if (MessageBox.Show(this, "删除分类「" + current + "」？关联任务会保留。", Text,
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                }
                if (next != null && categories.Contains(next))
                {
                    MessageBox.Show(this, "此分类已经存在。", Text);
                    return;
                }
                database.ChangeCategory(current, next);
                var changed = store.Items.Where(item => current != null && item.Category == current).ToArray();
                foreach (WorkItem item in changed)
                {
                    item.Category = next ?? "";
                    if (otherWindow != null) otherWindow.dirty[item.Id] = item;
                }
                status = "已更新分类";
                ApplyItems(changed, false);
            }
            catch (Exception error) { ShowStorageError(error); }
        }

        private string[] EditFields(string heading, string[] labels, string[] values, bool validateDate = false,
            string history = null)
        {
            using (var dialog = new Form
            {
                Text = heading, Font = regular, ForeColor = Ink, BackColor = Canvas, Icon = Icon,
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent, AutoScaleMode = AutoScaleMode.None
            })
            {
                int y = 12;
                if (!string.IsNullOrEmpty(history))
                {
                    var previous = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                        Text = history, BackColor = White, AccessibleName = "已有记录" };
                    Put(dialog, previous, 16, y, 328, 72);
                    y += 79;
                }
                var inputs = new TextBox[labels.Length];
                for (int i = 0; i < labels.Length; i++)
                {
                    Put(dialog, LabelFor(labels[i], small, Muted), 16, y, 328, 21);
                    inputs[i] = new TextBox { Text = values[i], AccessibleName = labels[i] };
                    Put(dialog, inputs[i], 16, y + 23, 328, 24);
                    y += 53;
                }
                var error = LabelFor("", small, Muted);
                Put(dialog, error, 16, y, 328, 24);
                y += 25;
                var save = ButtonFor("保存", delegate
                {
                    DateTime? due;
                    if (string.IsNullOrWhiteSpace(inputs[0].Text)) error.Text = "请输入" + labels[0];
                    else if (validateDate && !WorkStore.TryDue(inputs[2].Text, DateTime.Today, out due))
                        error.Text = "日期示例：明天、下周一、2026-12-18";
                    else dialog.DialogResult = DialogResult.OK;
                }, true);
                var cancel = ButtonFor("取消", delegate { dialog.DialogResult = DialogResult.Cancel; });
                Put(dialog, cancel, 193, y, 70, 28);
                Put(dialog, save, 274, y, 70, 28);
                dialog.ClientSize = new Size(Pixels(360), Pixels(y + 42));
                dialog.AcceptButton = save;
                dialog.CancelButton = cancel;
                dialog.ActiveControl = inputs[0];
                return dialog.ShowDialog(this) == DialogResult.OK ? inputs.Select(input => input.Text.Trim()).ToArray() : null;
            }
        }

        private async Task ExportAllData()
        {
            if (exchangeBusy) return;
            using (var dialog = new SaveFileDialog { Filter = "WorkLog Lite 数据包 (*.zip)|*.zip", DefaultExt = "zip",
                FileName = "WorkLogLite_数据备份_" + DateTime.Now.ToString("yyyyMMdd_HHmmss",
                    System.Globalization.CultureInfo.InvariantCulture) + ".zip" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK || !FlushReport()) return;
                string path = dialog.FileName;
                SetExchangeBusy(true);
                try
                {
                    await Task.Run(delegate { ExchangePackage.Write(path, database.ReadExchangeSnapshot()); });
                    status = "已导出全部数据";
                    UpdateFooter();
                    MessageBox.Show(this, "数据已导出到\n" + path, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception error)
                {
                    MessageBox.Show(this, "导出失败。\n" + error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally { SetExchangeBusy(false); }
            }
        }

        private async Task ImportHistory()
        {
            if (exchangeBusy) return;
            using (var dialog = new OpenFileDialog { Filter = "WorkLog Lite 数据包 (*.zip)|*.zip",
                CheckFileExists = true, Multiselect = false })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK || !FlushReport()) return;
                SetExchangeBusy(true);
                bool applied = false;
                try
                {
                    string path = dialog.FileName;
                    var incoming = await Task.Run(() => ExchangePackage.Read(path));
                    var mode = MessageBox.Show(this, incoming.Summary() +
                        "\n\n是：合并导入（默认）\n否：完整恢复（替换当前业务数据）\n取消：返回",
                        "选择导入方式", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
                    if (mode == DialogResult.Cancel) return;
                    bool restore = mode == DialogResult.No;
                    var current = await Task.Run(() => database.ReadExchangeSnapshot());
                    ExchangeImport plan = null;
                    if (restore)
                    {
                        if (MessageBox.Show(this, "完整恢复将替换当前业务数据。程序会先备份现有数据库。确认继续？",
                            "确认完整恢复", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                            return;
                    }
                    else
                    {
                        plan = await Task.Run(() => ExchangeImport.Merge(current, incoming, false));
                        if (plan.Conflicts > 0)
                        {
                            string examples = string.Join(Environment.NewLine, plan.Examples.Select(x => x.Length > 90 ? x.Substring(0, 90) + "…" : x));
                            var choice = MessageBox.Show(this, "发现 " + plan.Conflicts + " 项冲突。\n" + examples +
                                "\n\n是：采用可替换的导入版本\n否：保留当前版本（默认）\n取消：不导入",
                                "处理导入冲突", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                            if (choice == DialogResult.Cancel) return;
                            if (choice == DialogResult.Yes) plan = await Task.Run(() => ExchangeImport.Merge(current, incoming, true));
                        }
                    }
                    var loaded = new WorkStore();
                    ExchangeData result = restore ? incoming : plan.Data;
                    string backup = await Task.Run(() => database.ApplyExchange(current, result, restore, loaded));
                    applied = true;
                    ApplyReloadedData(loaded, result, restore, "数据导入完成");
                    MessageBox.Show(this, (restore ? "已完整恢复。" + incoming.Summary() + "，失败 0" : plan.Summary()) +
                        "\n\n导入前备份\n" + backup, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception error)
                {
                    MessageBox.Show(this, (applied ? "导入已提交，请重启以刷新显示。" : "导入未完成，当前业务数据未修改。") +
                        "\n" + error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally { SetExchangeBusy(false); }
            }
        }

        private void SetExchangeBusy(bool busy)
        {
            exchangeBusy = busy;
            UseWaitCursor = busy;
            Enabled = !busy;
        }

        private void ReloadExchangeView(ExchangeData data, bool restore)
        {
            if (!mini)
            {
                reportWeek = null;
                if (restore)
                {
                    view = data.Settings.LastView ?? "待完成";
                    session.MiniPinned = data.Settings.MiniPinned ?? true;
                }
            }
            else if (restore) TopMost = session.MiniPinned;
            if (body == null) return;
            if (restore) RestoreWindowBounds();
            BuildHeader();
            RebuildBody();
        }

        private void SetReportEditorText(string value)
        {
            if (report == null || report.IsDisposed) return;
            refreshingReport = true;
            report.Text = value;
            refreshingReport = false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { reportSave.Dispose(); weeklyTimer.Dispose(); DisposeDesktop(); }
            base.Dispose(disposing);
            if (!disposing) return;
            if (settings != null) settings.Dispose();
            foreach (Font font in CurrentFonts()) if (font != null) font.Dispose();
        }

        private class BufferedPanel : Panel
        {
            public BufferedPanel() { DoubleBuffered = true; }
        }

        private class RoundedPanel : BufferedPanel
        {
            private readonly int radius;

            public RoundedPanel(int radius)
            {
                this.radius = radius;
            }

            protected override void OnSizeChanged(EventArgs e)
            {
                base.OnSizeChanged(e);
                RoundCorners(this, radius);
            }
        }

        private static void RoundCorners(Control control, int radius)
        {
            int arc = radius * 2;
            int width = control.Width;
            int height = control.Height;
            if (arc == 0 || width < arc || height < arc) return;
            using (var path = new GraphicsPath())
            {
                path.AddArc(0, 0, arc, arc, 180, 90);
                path.AddArc(width - arc, 0, arc, arc, 270, 90);
                path.AddArc(width - arc, height - arc, arc, arc, 0, 90);
                path.AddArc(0, height - arc, arc, arc, 90, 90);
                path.CloseFigure();
                control.Region = new Region(path);
            }
        }

        private sealed class ProgressLine : Control
        {
            private int done;
            private int total;

            public ProgressLine()
            {
                DoubleBuffered = true;
                ResizeRedraw = true;
            }

            public void SetProgress(int done, int total)
            {
                if (this.done == done && this.total == total) return;
                this.done = done;
                this.total = total;
                AccessibleName = "子任务进度 " + done + "/" + total;
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                using (var track = new SolidBrush(Line))
                    e.Graphics.FillRectangle(track, ClientRectangle);
                if (total == 0) return;
                using (var fill = new SolidBrush(Green))
                    e.Graphics.FillRectangle(fill, 0, 0, Width * done / total, Height);
            }
        }
    }
}
