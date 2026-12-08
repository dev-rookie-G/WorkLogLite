using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WorkLogLite
{
    internal sealed partial class MainWindow
    {
        private bool reportStored;
        private ComboBox reportPeriods;
        private readonly Timer weeklyTimer = new Timer { Interval = 60000 };
        private bool generatingAutomatically;

        private void BuildReport()
        {
            if (!reportWeek.HasValue) ReadReport(WorkStore.WeekStart(DateTime.Today));
            const int pad = 27;
            int width = Units(body.ClientSize.Width);
            var right = AnchorStyles.Top | AnchorStyles.Right;
            var fill = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            reportPeriods = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Font = regular, AccessibleName = "周报统计周期" };
            Put(body, reportPeriods, pad, 7, width - 2 * pad - 259, 30, fill);
            RefreshPeriods();
            reportPeriods.SelectionChangeCommitted += delegate
            {
                var choice = reportPeriods.SelectedItem as ReportPeriod;
                if (choice == null) return;
                if (FlushReport())
                {
                    ReadReport(choice.Start);
                    SetReportEditorText(reportText);
                }
                else RefreshPeriods();
            };
            Put(body, ButtonFor("生成", GenerateReport, true), width - pad - 254, 4, 46, 29, right);
            Put(body, ButtonFor("保存", delegate { if (PersistReport(true)) { status = "周报已保存"; UpdateFooter(); } }),
                width - pad - 202, 4, 46, 29, right);
            Put(body, ButtonFor("复制", delegate
            {
                try
                {
                    if (!string.IsNullOrEmpty(reportText)) Clipboard.SetText(reportText);
                    status = string.IsNullOrEmpty(reportText) ? "正文为空" : "已复制周报";
                }
                catch (ExternalException) { status = "剪贴板正忙，请重试"; }
                UpdateFooter();
            }), width - pad - 150, 4, 46, 29, right);
            Put(body, ButtonFor("导出 TXT", async delegate { await ExportReport(); }),
                width - pad - 100, 4, 58, 29, right);
            Put(body, ButtonFor("删除", DeleteReport), width - pad - 41, 4, 41, 29, right);

            var sheet = new RoundedPanel(Pixels(8)) { BackColor = White };
            Put(body, sheet, pad, 46, width - 2 * pad, Units(body.ClientSize.Height) - 52, fill | AnchorStyles.Bottom);
            report = new TextBox
            {
                Multiline = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
                BackColor = White, ForeColor = Ink, Font = reportFont, Text = reportText, AccessibleName = "周报正文"
            };
            Put(sheet, report, 19, 16, Units(sheet.Width) - 38, Units(sheet.Height) - 31, fill | AnchorStyles.Bottom);
            report.TextChanged += delegate
            {
                if (refreshingReport) return;
                reportText = report.Text;
                reportSave.Stop();
                reportSave.Start();
            };
            report.Enter += delegate { lastEditor = report; };
        }

        private sealed class ReportPeriod
        {
            public DateTime Start;
            public override string ToString() { return Start.ToString("yyyy.MM.dd") + " - " + Start.AddDays(6).ToString("yyyy.MM.dd"); }
        }

        private void RefreshPeriods()
        {
            if (reportPeriods == null || reportPeriods.IsDisposed) return;
            DateTime current = WorkStore.WeekStart(DateTime.Today);
            var weeks = database.ReportWeeks().Concat(new[] { current, reportWeek.Value }).Distinct().OrderByDescending(week => week);
            reportPeriods.BeginUpdate();
            try
            {
                reportPeriods.Items.Clear();
                foreach (DateTime week in weeks)
                {
                    int index = reportPeriods.Items.Add(new ReportPeriod { Start = week });
                    if (reportWeek == week) reportPeriods.SelectedIndex = index;
                }
            }
            finally { reportPeriods.EndUpdate(); }
        }

        private void ReadReport(DateTime start)
        {
            var saved = database.LoadReport(start);
            reportWeek = start;
            reportStored = saved != null;
            savedReportText = reportText = saved == null ? store.Summary(start) : saved[0];
            generatedReport = saved == null ? reportText : saved[1];
        }

        private async void GenerateReport()
        {
            if (exchangeBusy || !FlushReport()) return;
            DateTime? chosen = PickReportWeek();
            if (!chosen.HasValue) return;
            DateTime week = chosen.Value;
            if (database.HasReport(week) && MessageBox.Show(this, "重新生成将替换此周期已保存的正文。继续？", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            SetExchangeBusy(true);
            string generated;
            try
            {
                generated = await Task.Run(() => database.ReadTasksForReport().Summary(week));
                database.SaveReport(week, generated, generated);
            }
            catch (Exception error) { ShowStorageError(error); return; }
            finally { SetExchangeBusy(false); }
            reportWeek = week;
            reportStored = true;
            savedReportText = generatedReport = reportText = generated;
            SetReportEditorText(generated);
            RefreshPeriods();
            status = "周报已生成";
            UpdateFooter();
        }

        private DateTime? PickReportWeek()
        {
            using (var dialog = new Form { Text = "选择周报周期", Font = regular, StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(Pixels(315), Pixels(132)), FormBorderStyle = FormBorderStyle.FixedDialog,
                AutoScaleMode = AutoScaleMode.None, ShowInTaskbar = false, MinimizeBox = false, MaximizeBox = false })
            {
                var picker = new DateTimePicker { Format = DateTimePickerFormat.Short, MaxDate = DateTime.Today };
                picker.Value = reportWeek.Value <= DateTime.Today ? reportWeek.Value : DateTime.Today;
                var label = LabelFor("", small, Muted);
                Action preview = () => label.Text = new ReportPeriod { Start = WorkStore.WeekStart(picker.Value) }.ToString();
                picker.ValueChanged += delegate { preview(); };
                preview();
                Put(dialog, LabelFor("选择该周任意一天", small, Ink), 14, 9, 280, 24);
                Put(dialog, picker, 14, 34, 160, 25);
                Put(dialog, label, 14, 64, 280, 24);
                var generate = ButtonFor("生成", () => dialog.DialogResult = DialogResult.OK, true);
                Put(dialog, generate, 227, 91, 72, 28);
                dialog.AcceptButton = generate;
                return dialog.ShowDialog(this) == DialogResult.OK ? WorkStore.WeekStart(picker.Value) : (DateTime?)null;
            }
        }

        private void StartWeeklySchedule()
        {
            weeklyTimer.Tick += async delegate { await RunWeeklySchedule(); };
            weeklyTimer.Start();
            BeginInvoke(new Action(async delegate { await RunWeeklySchedule(); }));
        }

        internal static bool WeekIsDue(DateTime week, DateTime today) { return week.AddDays(4) <= today.Date; }

        private async Task RunWeeklySchedule()
        {
            if (generatingAutomatically || exchangeBusy || IsDisposed || storageFailed) return;
            generatingAutomatically = true;
            DateTime now = DateTime.Now;
            try
            {
                DateTime week = database.NextAutomaticWeek(now);
                if (database.Setting("weekly_next") == null) database.SaveSetting("weekly_next", week.ToString("yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture));
                while (!IsDisposed && !exchangeBusy && WeekIsDue(week, now))
                {
                    if (reportWeek == week && savedReportText != reportText) break;
                    string generated = null;
                    if (!database.HasReport(week))
                    {
                        DateTime period = week;
                        generated = await Task.Run(() => database.ReadTasksForReport().Summary(period, now));
                    }
                    if (IsDisposed || exchangeBusy || (reportWeek == week && savedReportText != reportText)) return;
                    if (database.CompleteAutomaticWeek(week, generated) && reportPeriods != null && !reportPeriods.IsDisposed)
                    {
                        if (reportWeek == week && !reportStored)
                        {
                            ReadReport(week);
                            SetReportEditorText(reportText);
                        }
                        RefreshPeriods();
                    }
                    week = week.AddDays(7);
                }
            }
            catch (Exception error)
            {
                if (!IsDisposed)
                {
                    status = "自动周报待重试 · " + error.Message;
                    UpdateFooter();
                }
            }
            finally { generatingAutomatically = false; }
        }

        private bool FlushReport() { return PersistReport(false); }

        private bool PersistReport(bool explicitSave)
        {
            reportSave.Stop();
            if (!reportWeek.HasValue || (savedReportText == reportText && (!explicitSave || reportStored))) return true;
            try
            {
                database.SaveReport(reportWeek.Value, reportText, generatedReport);
                reportStored = true;
                savedReportText = reportText;
                return true;
            }
            catch (Exception error)
            {
                ShowStorageError(error);
                return false;
            }
        }

        private async Task ExportReport()
        {
            var week = new ReportPeriod { Start = reportWeek.Value };
            using (var dialog = new SaveFileDialog { Filter = "文本文件 (*.txt)|*.txt", DefaultExt = "txt",
                FileName = "周报 " + week + ".txt" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                string path = dialog.FileName;
                string content = reportText;
                try
                {
                    await Task.Run(() => File.WriteAllText(path, content, new UTF8Encoding(false)));
                    if (!IsDisposed) { status = "周报已导出"; UpdateFooter(); }
                }
                catch (Exception error) { if (!IsDisposed) ShowStorageError(error); }
            }
        }

        private void DeleteReport()
        {
            if (!reportStored && savedReportText == reportText) return;
            if (MessageBox.Show(this, "确认删除此周期的周报及未保存编辑？", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            try { database.DeleteReport(reportWeek.Value); }
            catch (Exception error) { ShowStorageError(error); return; }
            reportSave.Stop();
            ReadReport(WorkStore.WeekStart(DateTime.Today));
            SetReportEditorText(reportText);
            RefreshPeriods();
            status = "周报已删除";
            UpdateFooter();
        }
    }
}
