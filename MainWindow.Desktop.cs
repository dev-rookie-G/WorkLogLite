using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WorkLogLite
{
    internal sealed partial class MainWindow
    {
        private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupValue = "WorkLogLite";
        private NotifyIcon tray;
        private ContextMenuStrip trayMenu;
        private int hotkeyId;
        private int hotkeyModifiers;
        private Keys hotkeyKey;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr window, int id);

        private void InitializeDesktop()
        {
            if (tray != null) return;
            trayMenu = new ContextMenuStrip { Font = regular };
            trayMenu.Items.Add("打开主窗口", null, delegate { OpenDesktopWindow(false); });
            trayMenu.Items.Add("打开迷你窗口", null, delegate { OpenDesktopWindow(true); });
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("退出 WorkLog Lite", null, delegate { ExitFromTray(); });
            tray = new NotifyIcon { Icon = Icon, Text = "WorkLog Lite", ContextMenuStrip = trayMenu, Visible = true };
            tray.DoubleClick += delegate { OpenDesktopWindow(false); };
            int modifiers;
            Keys key;
            if (TryParseHotkey(database.Setting("desktop_hotkey"), out modifiers, out key) && key != Keys.None &&
                !ChangeHotkey(modifiers, key, false))
            {
                status = "已保存的全局快捷键不可用，可在设置中更换";
                UpdateFooter();
            }
        }

        private void AddDesktopMenu()
        {
            var desktop = new ToolStripMenuItem("桌面辅助");
            var close = new ToolStripMenuItem("关闭窗口时保留在托盘") { Checked = session.TrayOnClose };
            close.Click += delegate
            {
                bool next = !session.TrayOnClose;
                if (SaveSetting("tray_on_close", next ? "1" : "0")) session.TrayOnClose = next;
                close.Checked = session.TrayOnClose;
            };
            desktop.DropDownItems.Add(close);
            desktop.DropDownItems.Add("全局快捷键…", null, delegate { EditHotkey(); });
            desktop.DropDownItems.Add("开机启动…", null, delegate { ConfigureStartup(); });
            settings.Items.Add(desktop);
        }

        private void OpenDesktopWindow(bool wantMini)
        {
            if (exchangeBusy || IsDisposed || session.Quitting) return;
            MainWindow current = Visible ? this : otherWindow != null && otherWindow.Visible ? otherWindow : null;
            if (current != null && current.mini != wantMini)
            {
                current.ToggleMini();
                return;
            }
            if (wantMini && otherWindow == null)
            {
                ToggleMini();
                return;
            }
            MainWindow target = wantMini ? otherWindow : this;
            target.ApplyPendingChanges();
            target.Show();
            if (target.WindowState == FormWindowState.Minimized) target.WindowState = FormWindowState.Normal;
            target.Activate();
        }

        private void ExitFromTray()
        {
            if (exchangeBusy) return;
            session.Quitting = true;
            MainWindow target = otherWindow != null && otherWindow.Visible ? otherWindow : this;
            target.Close();
            if (!IsDisposed) session.Quitting = false;
        }

        private void DisposeDesktop()
        {
            if (hotkeyId != 0 && IsHandleCreated) UnregisterHotKey(Handle, hotkeyId);
            hotkeyId = 0;
            if (tray != null)
            {
                tray.Visible = false;
                tray.Dispose();
                tray = null;
            }
            if (trayMenu != null)
            {
                trayMenu.Dispose();
                trayMenu = null;
            }
        }

        internal static bool TryParseHotkey(string text, out int modifiers, out Keys key)
        {
            modifiers = 0;
            key = Keys.None;
            if (string.IsNullOrEmpty(text) || text == "0") return true;
            string[] parts = text.Split(',');
            int numeric;
            if (parts.Length != 2 || !int.TryParse(parts[0], out modifiers) || !int.TryParse(parts[1], out numeric))
                return false;
            key = (Keys)numeric;
            return modifiers > 0 && modifiers <= 15 && ((key >= Keys.A && key <= Keys.Z) || (key >= Keys.F1 && key <= Keys.F12));
        }

        private bool ChangeHotkey(int modifiers, Keys key, bool save)
        {
            if (key == Keys.None)
            {
                if (save && !SaveSetting("desktop_hotkey", "0")) return false;
                if (hotkeyId != 0) UnregisterHotKey(Handle, hotkeyId);
                hotkeyId = 0;
                hotkeyModifiers = 0;
                hotkeyKey = Keys.None;
                return true;
            }
            if (hotkeyId != 0 && hotkeyModifiers == modifiers && hotkeyKey == key) return true;
            int candidate = hotkeyId == 0x31 ? 0x32 : 0x31;
            if (!RegisterHotKey(Handle, candidate, (uint)(modifiers | 0x4000), (uint)key))
            {
                MessageBox.Show(this, "无法注册该全局快捷键。它可能被系统或其他应用占用，请选择其他组合。", Text,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            if (save && !SaveSetting("desktop_hotkey", modifiers.ToString(CultureInfo.InvariantCulture) + "," + (int)key))
            {
                UnregisterHotKey(Handle, candidate);
                return false;
            }
            if (hotkeyId != 0) UnregisterHotKey(Handle, hotkeyId);
            hotkeyId = candidate;
            hotkeyModifiers = modifiers;
            hotkeyKey = key;
            return true;
        }

        private void EditHotkey()
        {
            int modifiers;
            Keys key;
            if (!TryParseHotkey(database.Setting("desktop_hotkey"), out modifiers, out key) || key == Keys.None)
            { key = Keys.W; modifiers = 3; }
            using (var dialog = new Form { Text = "全局快捷键", Font = regular, StartPosition = FormStartPosition.CenterParent,
                ClientSize = new Size(Pixels(335), Pixels(133)), FormBorderStyle = FormBorderStyle.FixedDialog,
                AutoScaleMode = AutoScaleMode.None, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false })
            {
                string[] names = { "Ctrl", "Alt", "Shift", "Win" };
                int[] flags = { 2, 1, 4, 8 };
                var boxes = names.Select((name, i) => new CheckBox { Text = name, Checked = (modifiers & flags[i]) != 0 }).ToArray();
                for (int i = 0; i < boxes.Length; i++) Put(dialog, boxes[i], 14 + i * 68, 11, 65, 25);
                var choices = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
                for (Keys k = Keys.A; k <= Keys.Z; k++) choices.Items.Add(k);
                for (Keys k = Keys.F1; k <= Keys.F12; k++) choices.Items.Add(k);
                choices.SelectedItem = key;
                Put(dialog, choices, 14, 45, 140, 30);
                Put(dialog, ButtonFor("关闭快捷键", delegate
                {
                    if (ChangeHotkey(0, Keys.None, true)) dialog.DialogResult = DialogResult.OK;
                }), 14, 89, 100, 28);
                var save = ButtonFor("保存", delegate
                {
                    int selected = boxes.Select((box, i) => box.Checked ? flags[i] : 0).Sum();
                    if (selected == 0 || choices.SelectedItem == null)
                        MessageBox.Show(dialog, "请选择至少一个修饰键和一个字母或功能键。", Text);
                    else if (ChangeHotkey(selected, (Keys)choices.SelectedItem, true)) dialog.DialogResult = DialogResult.OK;
                }, true);
                Put(dialog, save, 248, 89, 70, 28);
                dialog.AcceptButton = save;
                dialog.ShowDialog(this);
            }
        }

        internal static string StartupCommand(string executable) { return "\"" + executable + "\""; }

        private void ConfigureStartup()
        {
            string expected = StartupCommand(Application.ExecutablePath);
            try
            {
                string existing;
                using (var key = Registry.CurrentUser.OpenSubKey(StartupKey))
                    existing = key == null ? null : key.GetValue(StartupValue) as string;
                bool current = string.Equals(existing, expected, StringComparison.OrdinalIgnoreCase);
                string message = current ? "当前路径已开启开机启动。是否关闭？"
                    : existing == null ? "是否启用当前用户的开机启动？"
                    : "已有启动项指向其他路径，软件可能已移动。\n是：更新为当前路径\n否：移除旧启动项\n取消：保留原设置";
                var choice = MessageBox.Show(this, message, "开机启动",
                    existing != null && !current ? MessageBoxButtons.YesNoCancel : MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                bool remove = (current && choice == DialogResult.Yes) ||
                    (existing != null && !current && choice == DialogResult.No);
                if (!remove && (current || choice != DialogResult.Yes)) return;
                using (var key = Registry.CurrentUser.CreateSubKey(StartupKey))
                {
                    if (key == null) throw new UnauthorizedAccessException("无法写入当前用户启动项。");
                    if (remove) key.DeleteValue(StartupValue, false);
                    else key.SetValue(StartupValue, expected, RegistryValueKind.String);
                }
                status = remove ? "开机启动已关闭" : "当前用户开机启动已启用";
                UpdateFooter();
            }
            catch (Exception error)
            {
                MessageBox.Show(this, "无法修改开机启动。若系统策略限制此操作，可继续使用其他功能。\n" + error.Message,
                    Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
