using System;
using System.IO;
using System.Windows.Forms;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.7.2")]
[assembly: System.Reflection.AssemblyVersion("4.0.2.0")]
[assembly: System.Reflection.AssemblyFileVersion("4.0.2.0")]

namespace WorkLogLite
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            string path = Path.Combine(directory, "data", "worklog.sqlite3");
            try
            {
                string temporary = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (Path.GetFullPath(directory).StartsWith(temporary, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("程序位于 Windows 临时目录。请完整解压到长期保留的文件夹，再启动软件。");
                using (var database = new WorkDatabase(path))
                {
                    var store = new WorkStore();
                    database.Load(store);
                    Application.Run(new MainWindow(store, database));
                }
            }
            catch (Exception error)
            {
                MessageBox.Show("无法打开 WorkLog Lite 数据库。\n" + path + "\n\n" + error.Message +
                    "\n\n如需离线恢复，请先关闭所有实例并保留原 data 目录，然后按《使用说明》的步骤操作。",
                    "WorkLog Lite", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
