using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace WorkLogLite
{
    internal sealed class Subtask
    {
        public Guid Id = Guid.NewGuid();
        public DateTime Created = DateTime.UtcNow;
        public DateTime Modified = DateTime.UtcNow;
        public string Name;
        public DateTime? Completed;
    }

    internal sealed class Note
    {
        public Guid Id = Guid.NewGuid();
        public DateTime Modified = DateTime.UtcNow;
        public DateTime Date;
        public string Text;
    }

    internal sealed class WorkItem
    {
        public Guid Id = Guid.NewGuid();
        public DateTime Created = DateTime.UtcNow;
        public DateTime Modified = DateTime.UtcNow;
        public string Name;
        public string Category;
        public DateTime? Due;
        public DateTime? Completed;
        public bool Expanded;
        public readonly List<Subtask> Children = new List<Subtask>();
        public readonly List<Note> Notes = new List<Note>();

        public void UpdateCompletion()
        {
            if (Children.Count > 0)
                Completed = Children.All(child => child.Completed.HasValue)
                    ? Children.Max(child => child.Completed.Value.Date) : (DateTime?)null;
        }

        public void SetCompletion(bool completed)
        {
            DateTime? date = completed ? DateTime.Today : (DateTime?)null;
            if (Children.Count == 0) Completed = date;
            else
            {
                foreach (Subtask child in Children)
                    child.Completed = completed ? child.Completed ?? date : null;
                UpdateCompletion();
            }
        }
    }

    internal sealed class WorkStore
    {
        public readonly List<WorkItem> Items = new List<WorkItem>();
        private static readonly string[] FullDateFormats =
            { "yyyy.M.d", "yyyy-M-d", "yyyy'/'M'/'d", "yyyy年M月d日", "yyyy年M月d号" };
        private static readonly string[] ShortDateFormats =
            { "yyyy-M.d", "yyyy-M-d", "yyyy-M'/'d", "yyyy-M月d日", "yyyy-M月d号" };

        public static DateTime WeekStart(DateTime day)
        {
            return day.Date.AddDays(-((int)day.DayOfWeek + 6) % 7);
        }

        public static bool TryDue(string value, DateTime today, out DateTime? due)
        {
            due = null;
            today = today.Date;
            value = value.Trim();
            if (value.Length == 0) return true;
            if (value == "今天" || value == "明天" || value == "后天")
            {
                due = today.AddDays(value == "今天" ? 0 : value == "明天" ? 1 : 2);
                return true;
            }
            if (value == "月底" || value == "本月底")
            {
                due = new DateTime(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month));
                return true;
            }

            Match week = Regex.Match(value, @"^(本周|下周|周)([一二三四五六日天])$");
            if (week.Success)
            {
                int weekday = "一二三四五六日天".IndexOf(week.Groups[2].Value);
                DateTime date = WeekStart(today).AddDays(Math.Min(weekday, 6));
                if (week.Groups[1].Value == "下周" || (week.Groups[1].Value == "周" && date < today))
                    date = date.AddDays(7);
                due = date;
                return true;
            }

            DateTime parsed;
            if (DateTime.TryParseExact(value, FullDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            {
                due = parsed;
                return true;
            }

            // Parse the month and day against a leap year before searching for the next occurrence.
            if (!DateTime.TryParseExact("2000-" + value, ShortDateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out parsed)) return false;
            for (int year = today.Year; year <= DateTime.MaxValue.Year; year++)
            {
                if (parsed.Day > DateTime.DaysInMonth(year, parsed.Month)) continue;
                DateTime candidate = new DateTime(year, parsed.Month, parsed.Day);
                if (candidate < today) continue;
                due = candidate;
                return true;
            }
            return false;
        }

        public static WorkItem Parse(string input, DateTime today, out string error)
        {
            error = null;
            string[] parts = input.Split(new[] { '/', '／' }, 3).Select(part => part.Trim()).ToArray();
            string name = parts.Length == 1 ? parts[0] : parts[1];
            if (name.Length == 0)
            {
                error = "请输入工作内容";
                return null;
            }

            DateTime? due = null;
            if (parts.Length == 3 && !TryDue(parts[2], today, out due))
            {
                error = "截止日期无效。示例：明天、下周一、月底、12.31、2026-12-31";
                return null;
            }
            return new WorkItem { Name = name, Category = parts.Length == 1 ? "" : parts[0], Due = due };
        }

        public static string Category(WorkItem item)
        {
            return string.IsNullOrWhiteSpace(item.Category) ? "未分类" : item.Category;
        }

        public static string DateLabel(DateTime? date)
        {
            return date.HasValue ? date.Value.ToString(date.Value.Year == DateTime.Today.Year ? "M月d日" : "yyyy年M月d日") : "无截止日期";
        }

        public static int Group(WorkItem item, DateTime today)
        {
            if (!item.Due.HasValue) return 4;
            int days = (item.Due.Value - today).Days;
            return days < 0 ? 0 : days == 0 ? 1 : days <= 3 ? 2 : 3;
        }

        public static bool InWeek(DateTime? value, DateTime start)
        {
            return value.HasValue && value.Value >= start && value.Value < start.AddDays(7);
        }

        public string Summary(DateTime start, DateTime? asOf = null)
        {
            DateTime cutoff = asOf ?? DateTime.Now;
            var output = new StringBuilder("一、本周工作进展");
            output.AppendLine().AppendLine();
            bool hasProgress = false;
            foreach (var category in Items.GroupBy(Category))
            {
                var lines = new List<string>();
                foreach (WorkItem item in category)
                {
                    bool completed = InWeek(item.Completed, start) && item.Completed.Value.Date <= cutoff.Date;
                    var details = item.Children.Where(child => InWeek(child.Completed, start) && child.Completed.Value.Date <= cutoff.Date)
                        .Select(child => child.Name)
                        .Concat(item.Notes.Where(note => InWeek(note.Date.ToLocalTime(), start) && note.Date.ToLocalTime() <= cutoff).Select(note => note.Text))
                        .ToList();
                    if (!completed && details.Count == 0) continue;
                    lines.Add("  • " + item.Name + (completed ? "（已完成）" : ""));
                    lines.AddRange(details.Select(detail => "      ◦ " + detail));
                }
                if (lines.Count == 0) continue;
                hasProgress = true;
                output.AppendLine(category.Key).AppendLine(string.Join(Environment.NewLine, lines)).AppendLine();
            }
            if (!hasProgress) output.AppendLine("本周暂无工作进展。").AppendLine();
            output.AppendLine("二、下一步工作计划").AppendLine();
            if (start < WeekStart(cutoff))
                output.AppendLine("历史说明：以下按生成时仍未完成的任务列出，无法还原当周的待办状态。");
            var pending = Items.Where(item => !item.Completed.HasValue).OrderBy(item => item.Due ?? DateTime.MaxValue).ToList();
            foreach (WorkItem item in pending)
            {
                output.AppendLine("  • " + item.Name + "（" + Category(item) + " · " + DateLabel(item.Due) + "）");
                foreach (Subtask child in item.Children.Where(child => !child.Completed.HasValue))
                    output.AppendLine("      ◦ " + child.Name);
            }
            if (pending.Count == 0) output.AppendLine("暂无待完成事项。");
            return output.ToString().TrimEnd();
        }

    }
}
