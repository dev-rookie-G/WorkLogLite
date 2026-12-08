using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace WorkLogLite
{
    internal sealed partial class WorkDatabase : IDisposable
    {
        public const int SchemaVersion = 2;
        private const int ApplicationId = 1464618055;
        private readonly Sqlite db;
        private readonly FileStream lease;
        private readonly string path;
        public BackupCatalog Backups { get; private set; }

        public WorkDatabase(string path)
        {
            this.path = path;
            Backups = new BackupCatalog(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            try { lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) { throw new IOException("无法取得数据目录的写入锁，可能已有一个 WorkLog Lite 实例在运行。", ex); }
            try
            {
                bool existing = File.Exists(path);
                db = new Sqlite(path);
                int version = int.Parse(db.Query("PRAGMA user_version")[0][0], CultureInfo.InvariantCulture);
                if (version > SchemaVersion) throw new InvalidDataException("数据库版本 " + version + " 高于当前支持的 " + SchemaVersion + "。");
                if (existing && (version < 1 || db.Query("PRAGMA application_id")[0][0] != ApplicationId.ToString(CultureInfo.InvariantCulture)))
                    throw new InvalidDataException("现有文件不是受支持的 WorkLog Lite 数据库，已保留原文件。");
                db.Query("PRAGMA foreign_keys = ON");
                db.Query("PRAGMA synchronous = FULL");
                if (!existing) Initialize();
                else if (version == 1) Migrate(1, 2, UpgradeReports);
                // Probe write access at startup without changing business data.
                db.Transaction(delegate { db.Query("UPDATE settings SET value=value WHERE key='view'"); });
            }
            catch { Dispose(); throw; }
        }

        private void Initialize()
        {
            db.Transaction(delegate
            {
                db.Query("CREATE TABLE categories(id TEXT PRIMARY KEY NOT NULL, name TEXT NOT NULL UNIQUE, created TEXT NOT NULL, modified TEXT NOT NULL)");
                db.Query("CREATE TABLE tasks(id TEXT PRIMARY KEY NOT NULL, name TEXT NOT NULL, category_id TEXT REFERENCES categories(id) ON DELETE SET NULL, due TEXT, completed TEXT, expanded INTEGER NOT NULL CHECK(expanded IN (0,1)), created TEXT NOT NULL, modified TEXT NOT NULL)");
                db.Query("CREATE INDEX tasks_category ON tasks(category_id)");
                db.Query("CREATE TABLE subtasks(id TEXT PRIMARY KEY NOT NULL, task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE, name TEXT NOT NULL, position INTEGER NOT NULL, completed TEXT, created TEXT NOT NULL, modified TEXT NOT NULL)");
                db.Query("CREATE INDEX subtasks_parent ON subtasks(task_id, position)");
                db.Query("CREATE TABLE notes(id TEXT PRIMARY KEY NOT NULL, task_id TEXT NOT NULL REFERENCES tasks(id) ON DELETE CASCADE, body TEXT NOT NULL, recorded TEXT NOT NULL, modified TEXT NOT NULL)");
                db.Query("CREATE INDEX notes_parent ON notes(task_id, recorded)");
                CreateReports(db);
                db.Query("CREATE TABLE settings(key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL)");
                db.Query("PRAGMA application_id = " + ApplicationId);
                db.Query("PRAGMA user_version = 2");
            });
        }

        private static void CreateReports(Sqlite database)
        {
            database.Query("CREATE TABLE reports(week_start TEXT PRIMARY KEY NOT NULL, id TEXT NOT NULL UNIQUE, body TEXT NOT NULL, generated TEXT NOT NULL, created TEXT NOT NULL, modified TEXT NOT NULL)");
        }

        private static void UpgradeReports(Sqlite database)
        {
            CreateReports(database);
            database.Query("INSERT INTO reports(week_start,id,body,generated,created,modified) SELECT week_start,id,body,generated,created,modified FROM report");
            database.Query("DROP TABLE report");
        }

        internal void Migrate(int current, int target, Action<Sqlite> change)
        {
            if (target != current + 1 || db.Query("PRAGMA user_version")[0][0] != current.ToString(CultureInfo.InvariantCulture))
                throw new InvalidOperationException("数据库迁移版本不连续。");
            Backups.Create(db, BackupKind.BeforeUpgrade);
            db.Transaction(delegate
            {
                change(db);
                db.Query("PRAGMA user_version = " + target.ToString(CultureInfo.InvariantCulture));
            });
        }

        public void Load(WorkStore store)
        {
            Load(db, store);
        }

        public WorkStore ReadTasksForReport()
        {
            var result = new WorkStore();
            using (var reader = new Sqlite(path, true))
                reader.Transaction(() => Load(reader, result), true);
            return result;
        }

        private static void Load(Sqlite db, WorkStore store)
        {
            var items = db.Query("SELECT t.id,t.name,c.name,t.due,t.completed,t.expanded,t.created,t.modified FROM tasks t LEFT JOIN categories c ON c.id=t.category_id ORDER BY t.created,t.id")
                .Select(r => new WorkItem { Id = Guid.Parse(r[0]), Name = r[1], Category = r[2] ?? "", Due = ParseDate(r[3]),
                    Completed = ParseDate(r[4]), Expanded = r[5] == "1", Created = ParseTime(r[6]), Modified = ParseTime(r[7]) }).ToList();
            var parents = items.ToDictionary(item => item.Id);
            foreach (var r in db.Query("SELECT id,task_id,name,completed,created,modified FROM subtasks ORDER BY task_id,position,id"))
                parents[Guid.Parse(r[1])].Children.Add(new Subtask { Id = Guid.Parse(r[0]), Name = r[2],
                    Completed = ParseDate(r[3]), Created = ParseTime(r[4]), Modified = ParseTime(r[5]) });
            foreach (var r in db.Query("SELECT id,task_id,body,recorded,modified FROM notes ORDER BY recorded,id"))
                parents[Guid.Parse(r[1])].Notes.Add(new Note { Id = Guid.Parse(r[0]), Text = r[2], Date = ParseTime(r[3]), Modified = ParseTime(r[4]) });
            store.Items.Clear();
            store.Items.AddRange(items);
        }

        public void SaveTask(WorkItem item, bool present)
        {
            string id = item.Id.ToString("D");
            if (!present) { db.Query("DELETE FROM tasks WHERE id=?", id); return; }
            string now = Time(DateTime.UtcNow);
            db.Transaction(delegate
            {
                string category = EnsureCategory(item.Category, now);
                db.Query("INSERT INTO tasks SELECT ?1,?2,?3,?4,?5,?6,?7,?8 WHERE NOT EXISTS(SELECT 1 FROM tasks WHERE id=?1)", id, item.Name, category, Date(item.Due),
                    Date(item.Completed), item.Expanded ? 1 : 0, Time(item.Created), now);
                db.Query("UPDATE tasks SET name=?,category_id=?,due=?,completed=?,expanded=?,modified=? WHERE id=?",
                    item.Name, category, Date(item.Due), Date(item.Completed), item.Expanded ? 1 : 0, now, id);
                RemoveMissing("subtasks", id, item.Children.Select(c => c.Id));
                for (int i = 0; i < item.Children.Count; i++)
                {
                    Subtask c = item.Children[i];
                    db.Query("INSERT INTO subtasks SELECT ?1,?2,?3,?4,?5,?6,?7 WHERE NOT EXISTS(SELECT 1 FROM subtasks WHERE id=?1)", c.Id, id, c.Name, i, Date(c.Completed), Time(c.Created), now);
                    db.Query("UPDATE subtasks SET name=?1,position=?2,completed=?3,modified=?4 WHERE id=?5 AND (name IS NOT ?1 OR position IS NOT CAST(?2 AS INTEGER) OR completed IS NOT ?3)",
                        c.Name, i, Date(c.Completed), now, c.Id);
                }
                RemoveMissing("notes", id, item.Notes.Select(n => n.Id));
                foreach (Note n in item.Notes)
                {
                    db.Query("INSERT INTO notes SELECT ?1,?2,?3,?4,?5 WHERE NOT EXISTS(SELECT 1 FROM notes WHERE id=?1)", n.Id, id, n.Text, Time(n.Date), now);
                    db.Query("UPDATE notes SET body=?1,modified=?2 WHERE id=?3 AND body IS NOT ?1", n.Text, now, n.Id);
                }
            });
        }

        private void RemoveMissing(string table, string taskId, IEnumerable<Guid> live)
        {
            var ids = new HashSet<Guid>(live);
            foreach (var row in db.Query("SELECT id FROM " + table + " WHERE task_id=?", taskId))
                if (!ids.Contains(Guid.Parse(row[0]))) db.Query("DELETE FROM " + table + " WHERE id=?", row[0]);
        }

        private string EnsureCategory(string name, string now)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            db.Query("INSERT OR IGNORE INTO categories VALUES(?,?,?,?)", Guid.NewGuid(), name, now, now);
            return db.Query("SELECT id FROM categories WHERE name=?", name)[0][0];
        }

        public string[] Categories()
        {
            return db.Query("SELECT name FROM categories ORDER BY name").Select(row => row[0]).ToArray();
        }

        public void ChangeCategory(string current, string next)
        {
            string now = Time(DateTime.UtcNow);
            db.Transaction(delegate
            {
                if (current == null) EnsureCategory(next, now);
                else if (next == null)
                {
                    db.Query("UPDATE tasks SET category_id=NULL,modified=? WHERE category_id=(SELECT id FROM categories WHERE name=?)", now, current);
                    db.Query("DELETE FROM categories WHERE name=?", current);
                }
                else
                {
                    db.Query("UPDATE categories SET name=?,modified=? WHERE name=?", next, now, current);
                    db.Query("UPDATE tasks SET modified=? WHERE category_id=(SELECT id FROM categories WHERE name=?)", now, next);
                }
            });
        }

        public DateTime[] ReportWeeks()
        {
            return db.Query("SELECT week_start FROM reports ORDER BY week_start DESC").Select(r => ParseDate(r[0]).Value).ToArray();
        }

        public string[] LoadReport(DateTime week)
        {
            return db.Query("SELECT body,generated FROM reports WHERE week_start=?", Date(week)).SingleOrDefault();
        }

        public void SaveReport(DateTime week, string body, string generated)
        {
            string now = Time(DateTime.UtcNow);
            db.Transaction(delegate
            {
                bool exists = db.Query("SELECT 1 FROM reports WHERE week_start=?", Date(week)).Count != 0;
                if (exists) db.Query("UPDATE reports SET body=?,generated=?,modified=? WHERE week_start=?", body, generated, now, Date(week));
                else db.Query("INSERT INTO reports VALUES(?,?,?,?,?,?)", Date(week), Guid.NewGuid(), body, generated, now, now);
            });
        }

        public void DeleteReport(DateTime week) { db.Query("DELETE FROM reports WHERE week_start=?", Date(week)); }

        public DateTime NextAutomaticWeek(DateTime today)
        {
            DateTime? saved = ParseDate(Setting("weekly_next"));
            return saved ?? WorkStore.WeekStart(today);
        }

        public bool HasReport(DateTime week)
        {
            return db.Query("SELECT 1 FROM reports WHERE week_start=?", Date(week)).Count != 0;
        }

        public bool CompleteAutomaticWeek(DateTime week, string body)
        {
            bool inserted = false;
            db.Transaction(delegate
            {
                if (!HasReport(week))
                {
                    if (body == null) throw new InvalidOperationException("尚未生成周报正文。");
                    string now = Time(DateTime.UtcNow);
                    db.Query("INSERT INTO reports VALUES(?,?,?,?,?,?)", Date(week), Guid.NewGuid(), body, body, now, now);
                    inserted = true;
                }
                SaveSetting("weekly_next", Date(week.AddDays(7)));
            });
            return inserted;
        }

        public string Setting(string key)
        {
            var row = db.Query("SELECT value FROM settings WHERE key=?", key).SingleOrDefault();
            return row == null ? null : row[0];
        }

        public void SaveSetting(string key, string value)
        {
            db.Query("INSERT OR REPLACE INTO settings VALUES(?,?)", key, value);
        }

        private static string Date(DateTime? value)
        {
            return value.HasValue ? value.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        }

        internal static DateTime? ParseDate(string value)
        {
            return value == null ? (DateTime?)null : DateTime.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        private static string Time(DateTime value) { return value.ToString("o", CultureInfo.InvariantCulture); }
        private static DateTime ParseTime(string value)
        {
            return DateTime.ParseExact(value, "o", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }

        public void Dispose()
        {
            if (db != null) db.Dispose();
            if (lease != null) lease.Dispose();
        }
    }
}
