using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WorkLogLite
{
    internal sealed partial class MainWindow
    {
        private bool dailyBackupEnabled = true;
        private int dailyBackupRetention = 7;
        private DateTime? recentDailyBackup;

        private void LoadBackupPreferences()
        {
            dailyBackupEnabled = database.Setting("daily_backup") != "0";
            int value;
            if (int.TryParse(database.Setting("daily_retention"), out value) && BackupCatalog.ValidRetention(value))
                dailyBackupRetention = value;
        }

        protected override async void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (mini) return;
            InitializeDesktop();
            StartWeeklySchedule();
            string warning = null;
            try
            {
                bool enabled = dailyBackupEnabled;
                int retention = dailyBackupRetention;
                recentDailyBackup = await Task.Run(() => enabled
                    ? database.Backups.RunDaily(DateTime.Today, retention) : database.Backups.LastSuccess());
            }
            catch (Exception error)
            {
                warning = error.Message;
            }
            if (warning != null)
            {
                try { recentDailyBackup = await Task.Run(() => database.Backups.LastSuccess()); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (!IsDisposed && warning != null)
                MessageBox.Show(this, "每日备份未完整完成。可继续正常使用，若本日尚未备份成功，下次启动会重试。\n" + warning,
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private void AddBackupMenu()
        {
            settings.Items.Add("手动备份", null, async delegate { await ManualBackup(); });
            settings.Items.Add("备份恢复…", null, async delegate { await ManageBackups(); });
            var automatic = new ToolStripMenuItem("开启每日自动备份");
            automatic.Click += delegate
            {
                bool next = !dailyBackupEnabled;
                if (SaveSetting("daily_backup", next ? "1" : "0")) dailyBackupEnabled = next;
                automatic.Checked = dailyBackupEnabled;
            };
            settings.Items.Add(automatic);
            var retention = new ToolStripMenuItem("每日备份保留数量");
            foreach (int value in new[] { 7, 15, 30 })
            {
                int selected = value;
                var option = new ToolStripMenuItem(value + " 份") { Tag = value };
                option.Click += delegate
                {
                    if (SaveSetting("daily_retention", selected.ToString(CultureInfo.InvariantCulture)))
                        dailyBackupRetention = selected;
                };
                retention.DropDownItems.Add(option);
            }
            settings.Items.Add(retention);
            var recent = new ToolStripMenuItem { Enabled = false };
            settings.Items.Add(recent);
            settings.Opening += delegate
            {
                automatic.Checked = dailyBackupEnabled;
                foreach (ToolStripMenuItem option in retention.DropDownItems)
                    option.Checked = (int)option.Tag == dailyBackupRetention;
                recent.Text = recentDailyBackup.HasValue ? "最近自动备份：" + recentDailyBackup.Value.ToString("yyyy-MM-dd HH:mm")
                    : "最近自动备份：暂无";
            };
        }

        private async Task ManualBackup()
        {
            if (exchangeBusy || !FlushReport()) return;
            SetExchangeBusy(true);
            try
            {
                string path = await Task.Run(() => database.CreateManualBackup());
                status = "手动备份已完成";
                UpdateFooter();
                if (MessageBox.Show(this, "备份已保存。是否打开所在目录？\n" + path, Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    OpenBackupDirectory(Path.GetDirectoryName(path));
            }
            catch (Exception error) { ShowBackupError("手动备份失败", error); }
            finally { SetExchangeBusy(false); }
        }

        private async Task ManageBackups()
        {
            if (exchangeBusy) return;
            SetExchangeBusy(true);
            bool restored = false;
            try
            {
                var entries = await Task.Run(() => database.Backups.List());
                BackupEntry entry = ShowBackupList(entries);
                if (entry == null || !FlushReport()) return;
                ExchangeData snapshot = await Task.Run(() => database.ReadBackup(entry));
                if (MessageBox.Show(this, "恢复将替换当前业务数据及可迁移设置。\n" + snapshot.Summary() +
                    "\n程序会先备份当前数据库。确认恢复？", "确认备份恢复", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                var loaded = new WorkStore();
                string protection = await Task.Run(() => database.RestoreBackup(snapshot, loaded));
                restored = true;
                ApplyReloadedData(loaded, snapshot, true, "备份恢复完成");
                MessageBox.Show(this, "恢复成功。\n恢复前保护备份\n" + protection, Text,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception error)
            {
                ShowBackupError(restored ? "恢复已提交，请重启以刷新界面" : "未完成备份恢复，现有业务数据未替换", error);
            }
            finally { SetExchangeBusy(false); }
        }

        private BackupEntry ShowBackupList(BackupEntry[] entries)
        {
            using (var dialog = new Form { Text = "备份恢复", Font = regular, BackColor = Canvas, Icon = Icon,
                StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, AutoScaleMode = AutoScaleMode.None,
                ClientSize = new Size(Pixels(500), Pixels(310)) })
            {
                var list = new ListView { View = View.Details, MultiSelect = false, FullRowSelect = true,
                    HideSelection = false, AccessibleName = "已有备份" };
                list.Columns.Add("备份时间", Pixels(200));
                list.Columns.Add("类型", Pixels(120));
                list.Columns.Add("大小", Pixels(105), HorizontalAlignment.Right);
                foreach (BackupEntry entry in entries)
                {
                    var row = new ListViewItem(entry.Time.ToString("yyyy-MM-dd HH:mm:ss")) { Tag = entry };
                    row.SubItems.Add(entry.TypeLabel);
                    row.SubItems.Add((entry.Bytes / 1024.0).ToString("0.0") + " KiB");
                    list.Items.Add(row);
                }
                Put(dialog, list, 15, 14, 470, 240);
                BackupEntry selected = null;
                Func<ListViewItem> selection = () => list.SelectedItems.Count == 0 ? null : list.SelectedItems[0];
                var open = ButtonFor("打开所在目录", delegate
                {
                    try
                    {
                        var row = selection();
                        OpenBackupDirectory(row == null ? database.Backups.EnsureDirectory() :
                            Path.GetDirectoryName(database.Backups.VerifyEntry((BackupEntry)row.Tag).Path));
                    }
                    catch (Exception error) { ShowBackupError("无法打开备份目录", error, dialog); }
                });
                Button delete = ButtonFor("删除…", null);
                var restore = ButtonFor("恢复…", delegate
                {
                    var row = selection();
                    if (row == null) return;
                    selected = (BackupEntry)row.Tag;
                    dialog.DialogResult = DialogResult.OK;
                }, true);
                delete.Click += async delegate
                {
                    var row = selection();
                    if (row == null || MessageBox.Show(dialog,
                        "确认删除这份备份文件？\n" + Path.GetFileName(((BackupEntry)row.Tag).Path), "删除备份",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                    dialog.Enabled = false;
                    try
                    {
                        await Task.Run(() => database.Backups.Delete((BackupEntry)row.Tag));
                        if (!dialog.IsDisposed) list.Items.Remove(row);
                    }
                    catch (Exception error) { if (!dialog.IsDisposed) ShowBackupError("删除备份失败", error, dialog); }
                    finally { if (!dialog.IsDisposed) dialog.Enabled = true; }
                };
                delete.Enabled = restore.Enabled = false;
                list.SelectedIndexChanged += delegate { delete.Enabled = restore.Enabled = selection() != null; };
                Put(dialog, open, 15, 266, 105, 28);
                Put(dialog, delete, 321, 266, 70, 28);
                Put(dialog, restore, 409, 266, 76, 28);
                return dialog.ShowDialog(this) == DialogResult.OK ? selected : null;
            }
        }

        private void ApplyReloadedData(WorkStore loaded, ExchangeData result, bool restore, string message)
        {
            store.Items.Clear();
            store.Items.AddRange(loaded.Items);
            undo = null;
            status = message;
            ReloadExchangeView(result, restore);
            if (otherWindow != null) otherWindow.ReloadExchangeView(result, restore);
        }

        private static void OpenBackupDirectory(string directory)
        {
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }

        private void ShowBackupError(string message, Exception error, IWin32Window owner = null)
        {
            MessageBox.Show(owner ?? this, message + "。\n" + error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
