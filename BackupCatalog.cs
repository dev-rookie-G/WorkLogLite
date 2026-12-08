using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WorkLogLite
{
    internal enum BackupKind { Daily, Manual, BeforeImport, BeforeRestore, BeforeUpgrade }

    internal sealed class BackupEntry
    {
        public string Path;
        public BackupKind Kind;
        public DateTime Time;
        public DateTime? Day;
        public long Bytes;

        public string TypeLabel
        {
            get
            {
                switch (Kind)
                {
                    case BackupKind.Daily: return "每日自动";
                    case BackupKind.Manual: return "手动";
                    case BackupKind.BeforeImport: return "导入前";
                    case BackupKind.BeforeRestore: return "恢复前";
                    default: return "升级前";
                }
            }
        }
    }

    internal sealed class BackupCatalog
    {
        private static readonly Regex DailyName = new Regex(@"^daily-([0-9]{8})\.sqlite3$");
        private static readonly Regex TaggedName = new Regex(@"^(manual|before-import|before-restore|before-upgrade)-([0-9]{8}-[0-9]{6})-[a-f0-9]{32}\.sqlite3$");
        private static readonly Regex LegacyUpgrade = new Regex(@"^worklog\.sqlite3\.before-v[0-9]+-[a-f0-9]{32}\.bak$");
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private readonly string databasePath;
        private readonly string dataDirectory;
        private readonly object gate = new object();
        public readonly string DirectoryPath;

        public BackupCatalog(string databasePath)
        {
            this.databasePath = Path.GetFullPath(databasePath);
            dataDirectory = Path.GetDirectoryName(this.databasePath);
            DirectoryPath = Path.Combine(Path.GetDirectoryName(dataDirectory), "backups");
        }

        public string EnsureDirectory()
        {
            var directory = Directory.CreateDirectory(DirectoryPath);
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("备份目录是重解析点，未写入：" + DirectoryPath);
            return DirectoryPath;
        }

        public DateTime? RunDaily(DateTime today, int keep)
        {
            if (!ValidRetention(keep)) throw new ArgumentOutOfRangeException("keep");
            lock (gate)
            {
                EnsureDirectory();
                DateTime? last = LastSuccess();
                if (last.HasValue && last.Value.Date == today.Date) return last;
                string daily = Path.Combine(DirectoryPath, "daily-" + today.ToString("yyyyMMdd", Invariant) + ".sqlite3");
                if (File.Exists(daily))
                {
                    using (var existing = new Sqlite(daily, true)) WorkDatabase.CheckIntegrity(existing);
                }
                else
                {
                    // Use an independent source connection so the UI can continue using its own connection.
                    using (var source = new Sqlite(databasePath, true)) Publish(source, daily);
                }
                DateTime completed = today.Date.Add(DateTime.Now.TimeOfDay);
                SaveMarker(completed);

                var expired = List().Where(entry => entry.Kind == BackupKind.Daily && entry.Day <= today.Date)
                    .OrderByDescending(entry => entry.Day).Skip(keep);
                foreach (var entry in expired) Delete(entry);
                return completed;
            }
        }

        public DateTime? LastSuccess()
        {
            string marker = Path.Combine(DirectoryPath, "daily.last");
            if (!File.Exists(marker)) return null;
            var info = new FileInfo(marker);
            if (info.Length > 100 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            DateTime parsed;
            return DateTime.TryParseExact(File.ReadAllText(marker), "o", Invariant, DateTimeStyles.RoundtripKind, out parsed)
                ? parsed : (DateTime?)null;
        }

        public static bool ValidRetention(int value) { return value == 7 || value == 15 || value == 30; }

        public string Create(Sqlite source, BackupKind kind)
        {
            string prefix;
            switch (kind)
            {
                case BackupKind.Manual: prefix = "manual"; break;
                case BackupKind.BeforeImport: prefix = "before-import"; break;
                case BackupKind.BeforeRestore: prefix = "before-restore"; break;
                case BackupKind.BeforeUpgrade: prefix = "before-upgrade"; break;
                default: throw new ArgumentOutOfRangeException("kind");
            }
            lock (gate)
            {
                EnsureDirectory();
                string name = prefix + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", Invariant) +
                    "-" + Guid.NewGuid().ToString("N") + ".sqlite3";
                string destination = Path.Combine(DirectoryPath, name);
                Publish(source, destination);
                return destination;
            }
        }

        private static void Publish(Sqlite source, string destination)
        {
            string pending = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                source.Backup(pending);
                using (var check = new Sqlite(pending, true)) WorkDatabase.CheckIntegrity(check);
                File.Move(pending, destination);
            }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }

        private void SaveMarker(DateTime completed)
        {
            string marker = Path.Combine(DirectoryPath, "daily.last");
            string pending = marker + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(pending, FileMode.CreateNew))
                {
                    byte[] value = Encoding.UTF8.GetBytes(completed.ToString("o", Invariant));
                    file.Write(value, 0, value.Length);
                    file.Flush(true);
                }
                if (File.Exists(marker)) File.Replace(pending, marker, null);
                else File.Move(pending, marker);
            }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }

        public BackupEntry[] List()
        {
            lock (gate)
            {
                return Scan(DirectoryPath, 0).Concat(Scan(Path.Combine(dataDirectory, "backups"), 1))
                    .Concat(Scan(dataDirectory, 2)).OrderByDescending(entry => entry.Time).ToArray();
            }
        }

        private static IEnumerable<BackupEntry> Scan(string path, int legacy)
        {
            var directory = new DirectoryInfo(path);
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) yield break;
            foreach (FileInfo file in directory.EnumerateFiles())
            {
                BackupEntry entry = Describe(file, legacy);
                if (entry != null) yield return entry;
            }
        }

        private static BackupEntry Describe(FileInfo file, int legacy)
        {
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            Match daily = DailyName.Match(file.Name);
            Match tagged = TaggedName.Match(file.Name);
            DateTime time;
            if (legacy == 0 && daily.Success && DateTime.TryParseExact(daily.Groups[1].Value, "yyyyMMdd",
                Invariant, DateTimeStyles.None, out time))
                return new BackupEntry { Path = file.FullName, Kind = BackupKind.Daily, Day = time,
                    Time = time.Date.Add(file.LastWriteTime.TimeOfDay), Bytes = file.Length };
            if (legacy <= 1 && tagged.Success && DateTime.TryParseExact(tagged.Groups[2].Value, "yyyyMMdd-HHmmss",
                Invariant, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time))
            {
                string type = tagged.Groups[1].Value;
                if (legacy == 1 && type != "before-import") return null;
                BackupKind kind = type == "manual" ? BackupKind.Manual : type == "before-import" ? BackupKind.BeforeImport
                    : type == "before-restore" ? BackupKind.BeforeRestore : BackupKind.BeforeUpgrade;
                return new BackupEntry { Path = file.FullName, Kind = kind, Time = time.ToLocalTime(), Bytes = file.Length };
            }
            if (legacy == 2 && LegacyUpgrade.IsMatch(file.Name))
                return new BackupEntry { Path = file.FullName, Kind = BackupKind.BeforeUpgrade,
                    Time = file.LastWriteTime, Bytes = file.Length };
            return null;
        }

        public BackupEntry VerifyEntry(BackupEntry entry)
        {
            string parent = Path.GetDirectoryName(Path.GetFullPath(entry.Path));
            int legacy = string.Equals(parent, DirectoryPath, StringComparison.OrdinalIgnoreCase) ? 0 :
                string.Equals(parent, Path.Combine(dataDirectory, "backups"), StringComparison.OrdinalIgnoreCase) ? 1 :
                string.Equals(parent, dataDirectory, StringComparison.OrdinalIgnoreCase) ? 2 : -1;
            if (legacy < 0) throw new IOException("备份文件不在受管理的目录内。");
            var directory = new DirectoryInfo(parent);
            var current = directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0
                ? Describe(new FileInfo(entry.Path), legacy) : null;
            if (current == null || current.Kind != entry.Kind)
                throw new IOException("备份文件已不存在或不是受支持的备份。");
            return current;
        }

        public void Delete(BackupEntry entry)
        {
            lock (gate) File.Delete(VerifyEntry(entry).Path);
        }
    }
}
