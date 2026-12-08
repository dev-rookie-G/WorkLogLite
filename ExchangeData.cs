using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;

namespace WorkLogLite
{
    [DataContract]
    internal class ExchangeRecord
    {
        [DataMember(IsRequired=true)] public Guid Id;
        [DataMember(IsRequired=true)] public string CreatedAt;
        [DataMember(IsRequired=true)] public string ModifiedAt;

        public virtual bool Same(ExchangeRecord other)
        {
            return CreatedAt == other.CreatedAt;
        }
    }

    [DataContract]
    internal sealed class ExchangeCategory : ExchangeRecord
    {
        [DataMember(IsRequired=true)] public string Name;
        public override bool Same(ExchangeRecord other) { return base.Same(other) && Name == ((ExchangeCategory)other).Name; }
    }

    [DataContract]
    internal sealed class ExchangeTask : ExchangeRecord
    {
        [DataMember(IsRequired=true)] public string Title;
        [DataMember(IsRequired=true)] public Guid? CategoryId;
        [DataMember(IsRequired=true)] public string DueDate;
        [DataMember(IsRequired=true)] public bool IsCompleted;
        [DataMember(IsRequired=true)] public string CompletionDate;
        [DataMember(IsRequired=true)] public bool Expanded;

        public override bool Same(ExchangeRecord other)
        {
            var b = (ExchangeTask)other;
            return base.Same(other) && Title == b.Title && CategoryId == b.CategoryId &&
                DueDate == b.DueDate && IsCompleted == b.IsCompleted && CompletionDate == b.CompletionDate && Expanded == b.Expanded;
        }
    }

    [DataContract]
    internal sealed class ExchangeChild : ExchangeRecord
    {
        [DataMember(IsRequired=true)] public Guid TaskId;
        [DataMember(IsRequired=true)] public string Title;
        [DataMember(IsRequired=true)] public int Order;
        [DataMember(IsRequired=true)] public bool IsCompleted;
        [DataMember(IsRequired=true)] public string CompletionDate;

        public override bool Same(ExchangeRecord other)
        {
            var b = (ExchangeChild)other;
            return base.Same(other) && TaskId == b.TaskId && Title == b.Title && Order == b.Order &&
                IsCompleted == b.IsCompleted && CompletionDate == b.CompletionDate;
        }
    }

    [DataContract]
    internal sealed class ExchangeNote : ExchangeRecord
    {
        [DataMember(IsRequired=true)] public Guid TaskId;
        [DataMember(IsRequired=true)] public string Text;
        public override bool Same(ExchangeRecord other)
        {
            return base.Same(other) && TaskId == ((ExchangeNote)other).TaskId && Text == ((ExchangeNote)other).Text;
        }
    }

    [DataContract]
    internal sealed class ExchangeReport : ExchangeRecord
    {
        [DataMember(IsRequired=true)] public string WeekStart;
        [DataMember(IsRequired=true)] public string Text;
        [DataMember(IsRequired=true)] public string GeneratedText;
        public override bool Same(ExchangeRecord other)
        {
            var b = (ExchangeReport)other;
            return base.Same(other) && WeekStart == b.WeekStart && Text == b.Text && GeneratedText == b.GeneratedText;
        }
    }

    [DataContract]
    internal sealed class ExchangeSettings
    {
        [DataMember(IsRequired=true)] public string LastView;
        [DataMember(IsRequired=true)] public bool? MiniPinned;
        [DataMember(IsRequired=true)] public int[] MainWindow;
        [DataMember(IsRequired=true)] public int[] MiniWindow;

        public static int[] ParseBounds(string value)
        {
            if (value == null) return null;
            string[] parts = value.Split(',');
            var result = new int[5];
            if (parts.Length != result.Length) return null;
            for (int i = 0; i < parts.Length; i++)
                if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out result[i])) return null;
            return ValidBounds(result) ? result : null;
        }

        public static bool ValidBounds(int[] value)
        {
            return value == null || (value.Length == 5 && value[0] >= -100000 && value[0] <= 100000 &&
                value[1] >= -100000 && value[1] <= 100000 && value[2] > 0 && value[2] <= 10000 &&
                value[3] > 0 && value[3] <= 10000 && (value[4] == 0 || value[4] == 1));
        }
    }

    [DataContract]
    internal class ExchangeDataCore
    {
        [DataMember(IsRequired=true)] public List<ExchangeCategory> Categories = new List<ExchangeCategory>();
        [DataMember(IsRequired=true)] public List<ExchangeTask> Tasks = new List<ExchangeTask>();
        [DataMember(IsRequired=true)] public List<ExchangeChild> Subtasks = new List<ExchangeChild>();
        [DataMember(IsRequired=true)] public List<ExchangeNote> Notes = new List<ExchangeNote>();
        [DataMember(IsRequired=true)] public ExchangeSettings Settings = new ExchangeSettings();
    }

    [DataContract]
    internal sealed class ExchangeDataV1 : ExchangeDataCore
    {
        [DataMember(IsRequired=true)] public ExchangeReport CurrentReport = null;

        public ExchangeData Upgrade()
        {
            var result = new ExchangeData { Categories = Categories, Tasks = Tasks, Subtasks = Subtasks,
                Notes = Notes, Settings = Settings };
            if (CurrentReport != null) result.Reports.Add(CurrentReport);
            return result;
        }
    }

    [DataContract]
    internal sealed class ExchangeData : ExchangeDataCore
    {
        [DataMember(IsRequired=true)] public List<ExchangeReport> Reports = new List<ExchangeReport>();

        public string Summary()
        {
            return "分类 " + Categories.Count + "，任务 " + Tasks.Count + "，子任务 " + Subtasks.Count +
                "，补充记录 " + Notes.Count + "，周报 " + Reports.Count;
        }

        public void Validate()
        {
            Require(Categories != null && Tasks != null && Subtasks != null && Notes != null && Reports != null && Settings != null, "缺少数据集合或设置。");
            var ids = new HashSet<Guid>();
            IEnumerable<ExchangeRecord> records = Categories.Cast<ExchangeRecord>().Concat(Tasks).Concat(Subtasks).Concat(Notes);
            records = records.Concat(Reports);
            foreach (var record in records)
            {
                Require(record != null && record.Id != Guid.Empty && ids.Add(record.Id), "记录 ID 缺失或重复。");
                Timestamp(record.CreatedAt);
                Timestamp(record.ModifiedAt);
            }
            foreach (var c in Categories) ValidateText(c.Name, true);
            Require(Categories.Select(c => c.Name).Distinct(StringComparer.Ordinal).Count() == Categories.Count, "分类名称重复。");
            var categories = new HashSet<Guid>(Categories.Select(c => c.Id));
            var tasks = new HashSet<Guid>(Tasks.Select(t => t.Id));
            var children = Subtasks.ToLookup(c => c.TaskId);
            foreach (var task in Tasks)
            {
                ValidateText(task.Title, true);
                Require(!task.CategoryId.HasValue || categories.Contains(task.CategoryId.Value), "任务关联的分类不存在。");
                if (task.DueDate != null) CalendarDate(task.DueDate);
                ValidateCompletion(task.IsCompleted, task.CompletionDate);
                var list = children[task.Id].ToArray();
                if (list.Length > 0)
                {
                    bool complete = list.All(c => c.IsCompleted);
                    Require(task.IsCompleted == complete && (!complete || task.CompletionDate ==
                        list.Select(c => c.CompletionDate).OrderBy(v => v, StringComparer.Ordinal).Last()),
                        "主任务的完成日期与子任务不一致。");
                }
                var order = new HashSet<int>();
                foreach (var child in list)
                    Require(child.Order >= 0 && order.Add(child.Order), "同一主任务的子任务排序无效或重复。");
            }
            foreach (var c in Subtasks)
            {
                Require(tasks.Contains(c.TaskId), "子任务关联的主任务不存在。");
                ValidateText(c.Title, true);
                ValidateCompletion(c.IsCompleted, c.CompletionDate);
            }
            foreach (var n in Notes)
            {
                Require(tasks.Contains(n.TaskId), "补充记录关联的主任务不存在。");
                ValidateText(n.Text, true);
            }
            var weeks = new HashSet<string>(StringComparer.Ordinal);
            foreach (var report in Reports)
            {
                Require(CalendarDate(report.WeekStart).DayOfWeek == DayOfWeek.Monday && weeks.Add(report.WeekStart),
                    "周报统计周期必须唯一且从周一开始。");
                ValidateText(report.Text, false);
                ValidateText(report.GeneratedText, false);
            }
            Require(Settings.LastView == null || new[] { "待完成", "已完成", "本周总结" }.Contains(Settings.LastView),
                "上次视图无效。");
            Require(ExchangeSettings.ValidBounds(Settings.MainWindow) && ExchangeSettings.ValidBounds(Settings.MiniWindow),
                "窗口位置或尺寸无效。");
        }

        private static void ValidateText(string value, bool nonEmpty)
        {
            Require(value != null && (!nonEmpty || !string.IsNullOrWhiteSpace(value)) && value.IndexOf('\0') < 0,
                "业务文字缺失或包含非法字符。");
        }

        private static void ValidateCompletion(bool completed, string date)
        {
            Require(completed == (date != null), "完成状态与实际完成日期不一致。");
            if (date != null) Require(CalendarDate(date) <= DateTime.Today, "实际完成日期不能晚于今天。");
        }

        private static DateTime CalendarDate(string value)
        {
            DateTime result;
            Require(DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out result),
                "业务日期格式无效。");
            return result;
        }

        internal static void Timestamp(string value)
        {
            DateTimeOffset result;
            Require(value != null && (value.EndsWith("Z", StringComparison.Ordinal) ||
                (value.Length >= 6 && (value[value.Length - 6] == '+' || value[value.Length - 6] == '-'))) &&
                DateTimeOffset.TryParseExact(value.Replace("Z", "+00:00"), "yyyy-MM-dd'T'HH:mm:ss.fffffffzzz",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out result), "记录时间格式无效。");
        }

        internal static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException(message);
        }
    }
}
