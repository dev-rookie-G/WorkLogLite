using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace WorkLogLite
{
    internal sealed partial class WorkDatabase
    {
        public string DataPath { get { return path; } }

        public ExchangeData ReadExchangeSnapshot()
        {
            return ReadExchangeSnapshot(db);
        }

        public string CreateManualBackup()
        {
            return Backups.Create(db, BackupKind.Manual);
        }

        public static void CheckIntegrity(Sqlite database)
        {
            var result = database.Query("PRAGMA integrity_check");
            if (result.Count != 1 || result[0][0] != "ok")
                throw new InvalidDataException("SQLite 完整性检查失败。");
        }

        public ExchangeData ReadBackup(BackupEntry entry)
        {
            string source = Backups.VerifyEntry(entry).Path;
            using (var candidate = new Sqlite(source, true))
            {
                CheckIntegrity(candidate);
                string version = candidate.Query("PRAGMA user_version")[0][0];
                if (version != "1" && version != SchemaVersion.ToString(CultureInfo.InvariantCulture))
                    throw new InvalidDataException("不支持备份数据库版本 " + version + "，当前支持版本 " + SchemaVersion + "。");
                if (candidate.Query("PRAGMA application_id")[0][0] != ApplicationId.ToString(CultureInfo.InvariantCulture))
                    throw new InvalidDataException("该文件不是 WorkLog Lite 数据库。");
                if (candidate.Query("PRAGMA foreign_key_check").Count != 0)
                    throw new InvalidDataException("备份包含无效的数据关联。");
                var result = ReadExchangeSnapshot(candidate);
                result.Validate();
                return result;
            }
        }

        public string RestoreBackup(ExchangeData validated, WorkStore loaded)
        {
            validated.Validate();
            string protection = Backups.Create(db, BackupKind.BeforeRestore);
            // Apply known Schema 1 business rows and portable preferences in one SQLite transaction.
            // The open database file and any journal remain entirely under SQLite's control.
            WriteExchange(null, validated, true, loaded);
            return protection;
        }

        private static ExchangeData ReadExchangeSnapshot(Sqlite db)
        {
            var data = new ExchangeData();
            db.Transaction(delegate
            {
                data.Categories = db.Query("SELECT id,name,created,modified FROM categories ORDER BY id")
                    .Select(r => new ExchangeCategory { Id = Guid.Parse(r[0]), Name = r[1], CreatedAt = r[2], ModifiedAt = r[3] }).ToList();
                data.Tasks = db.Query("SELECT id,name,category_id,due,completed,expanded,created,modified FROM tasks ORDER BY id")
                    .Select(r => new ExchangeTask { Id = Guid.Parse(r[0]), Title = r[1],
                        CategoryId = r[2] == null ? (Guid?)null : Guid.Parse(r[2]), DueDate = r[3], CompletionDate = r[4],
                        IsCompleted = r[4] != null, Expanded = r[5] == "1", CreatedAt = r[6], ModifiedAt = r[7] }).ToList();
                data.Subtasks = db.Query("SELECT id,task_id,name,position,completed,created,modified FROM subtasks ORDER BY task_id,position,id")
                    .Select(r => new ExchangeChild { Id = Guid.Parse(r[0]), TaskId = Guid.Parse(r[1]), Title = r[2],
                        Order = int.Parse(r[3], CultureInfo.InvariantCulture), CompletionDate = r[4], IsCompleted = r[4] != null,
                        CreatedAt = r[5], ModifiedAt = r[6] }).ToList();
                data.Notes = db.Query("SELECT id,task_id,body,recorded,modified FROM notes ORDER BY id")
                    .Select(r => new ExchangeNote { Id = Guid.Parse(r[0]), TaskId = Guid.Parse(r[1]), Text = r[2], CreatedAt = r[3], ModifiedAt = r[4] }).ToList();
                bool legacy = db.Query("PRAGMA user_version")[0][0] == "1";
                data.Reports = db.Query("SELECT id,week_start,body,generated,created,modified FROM " +
                    (legacy ? "report WHERE slot=1" : "reports ORDER BY week_start DESC"))
                    .Select(r => new ExchangeReport { Id = Guid.Parse(r[0]), WeekStart = r[1], Text = r[2],
                        GeneratedText = r[3], CreatedAt = r[4], ModifiedAt = r[5] }).ToList();
                var preferences = db.Query("SELECT key,value FROM settings").ToDictionary(r => r[0], r => r[1]);
                string pin = ReadSetting(preferences, "mini_pinned");
                data.Settings = new ExchangeSettings { LastView = ReadSetting(preferences, "view"),
                    MiniPinned = pin == null ? (bool?)null : pin == "1",
                    MainWindow = ExchangeSettings.ParseBounds(ReadSetting(preferences, "main_bounds")),
                    MiniWindow = ExchangeSettings.ParseBounds(ReadSetting(preferences, "mini_bounds")) };
            }, true);
            return data;
        }

        private static string ReadSetting(Dictionary<string, string> values, string key)
        {
            string value;
            return values.TryGetValue(key, out value) ? value : null;
        }

        public string ApplyExchange(ExchangeData current, ExchangeData result, bool restore, WorkStore loaded)
        {
            result.Validate();
            string backup = Backups.Create(db, BackupKind.BeforeImport);
            WriteExchange(current, result, restore, loaded);
            return backup;
        }

        private void WriteExchange(ExchangeData current, ExchangeData result, bool restore, WorkStore loaded)
        {
            db.Transaction(delegate
            {
                if (restore)
                {
                    db.Query("DELETE FROM tasks");
                    db.Query("DELETE FROM categories");
                    db.Query("DELETE FROM reports");
                    foreach (string key in new[] { "view", "mini_pinned", "main_bounds", "mini_bounds" })
                        db.Query("DELETE FROM settings WHERE key=?", key);
                    if (result.Settings.LastView != null) SaveSetting("view", result.Settings.LastView);
                    if (result.Settings.MiniPinned.HasValue) SaveSetting("mini_pinned", result.Settings.MiniPinned.Value ? "1" : "0");
                    if (result.Settings.MainWindow != null) SaveSetting("main_bounds", string.Join(",", result.Settings.MainWindow));
                    if (result.Settings.MiniWindow != null) SaveSetting("mini_bounds", string.Join(",", result.Settings.MiniWindow));
                }
                var old = restore ? new ExchangeData() : current;
                var names = old.Categories.ToDictionary(c => c.Id, c => c.Name);
                foreach (var category in result.Categories)
                {
                    string name;
                    if (names.TryGetValue(category.Id, out name) && name != category.Name)
                        db.Query("UPDATE categories SET name=? WHERE id=?", Guid.NewGuid().ToString("N"), category.Id);
                }
                WriteRows(old.Categories, result.Categories,
                    c => db.Query("INSERT INTO categories(id,name,created,modified) VALUES(?,?,?,?)", c.Id, c.Name, c.CreatedAt, c.ModifiedAt),
                    c => db.Query("UPDATE categories SET name=?,created=?,modified=? WHERE id=?", c.Name, c.CreatedAt, c.ModifiedAt, c.Id));
                WriteRows(old.Tasks, result.Tasks,
                    t => db.Query("INSERT INTO tasks(id,name,category_id,due,completed,expanded,created,modified) VALUES(?,?,?,?,?,?,?,?)",
                        t.Id, t.Title, t.CategoryId, t.DueDate, t.CompletionDate, t.Expanded ? 1 : 0, t.CreatedAt, t.ModifiedAt),
                    t => db.Query("UPDATE tasks SET name=?,category_id=?,due=?,completed=?,expanded=?,created=?,modified=? WHERE id=?",
                        t.Title, t.CategoryId, t.DueDate, t.CompletionDate, t.Expanded ? 1 : 0, t.CreatedAt, t.ModifiedAt, t.Id));
                WriteRows(old.Subtasks, result.Subtasks,
                    c => db.Query("INSERT INTO subtasks(id,task_id,name,position,completed,created,modified) VALUES(?,?,?,?,?,?,?)",
                        c.Id, c.TaskId, c.Title, c.Order, c.CompletionDate, c.CreatedAt, c.ModifiedAt),
                    c => db.Query("UPDATE subtasks SET task_id=?,name=?,position=?,completed=?,created=?,modified=? WHERE id=?",
                        c.TaskId, c.Title, c.Order, c.CompletionDate, c.CreatedAt, c.ModifiedAt, c.Id));
                WriteRows(old.Notes, result.Notes,
                    n => db.Query("INSERT INTO notes(id,task_id,body,recorded,modified) VALUES(?,?,?,?,?)",
                        n.Id, n.TaskId, n.Text, n.CreatedAt, n.ModifiedAt),
                    n => db.Query("UPDATE notes SET task_id=?,body=?,recorded=?,modified=? WHERE id=?",
                        n.TaskId, n.Text, n.CreatedAt, n.ModifiedAt, n.Id));

                var reportsBefore = old.Reports.ToDictionary(r => r.WeekStart);
                foreach (var report in result.Reports)
                {
                    ExchangeReport previous;
                    if (!reportsBefore.TryGetValue(report.WeekStart, out previous))
                        db.Query("INSERT INTO reports VALUES(?,?,?,?,?,?)", report.WeekStart, report.Id,
                            report.Text, report.GeneratedText, report.CreatedAt, report.ModifiedAt);
                    else if (report.Id != previous.Id || !previous.Same(report))
                        db.Query("UPDATE reports SET id=?,body=?,generated=?,created=?,modified=? WHERE week_start=?",
                            report.Id, report.Text, report.GeneratedText, report.CreatedAt, report.ModifiedAt, report.WeekStart);
                }
                Load(loaded);
            });
        }

        private static void WriteRows<T>(IEnumerable<T> before, IEnumerable<T> after, Action<T> insert, Action<T> update)
            where T : ExchangeRecord
        {
            var old = before.ToDictionary(row => row.Id);
            foreach (var row in after)
            {
                T previous;
                if (!old.TryGetValue(row.Id, out previous)) insert(row);
                else if (!previous.Same(row)) update(row);
            }
        }
    }
}
