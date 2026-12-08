using System;
using System.Collections.Generic;
using System.Linq;

namespace WorkLogLite
{
    internal sealed class ExchangeImport
    {
        public ExchangeData Data;
        public int Added;
        public int Skipped;
        public int Conflicts;
        public int Adopted;
        public readonly List<string> Examples = new List<string>();

        public string Summary()
        {
            return "新增 " + Added + "，跳过相同 " + Skipped + "，冲突 " + Conflicts +
                "（采用导入 " + Adopted + "，保留当前 " + (Conflicts - Adopted) + "），失败 0";
        }

        private void Conflict(string label, bool adopted)
        {
            Conflicts++;
            if (adopted) Adopted++;
            if (Examples.Count < 8) Examples.Add(label);
        }

        public static ExchangeImport Merge(ExchangeData current, ExchangeData incoming, bool preferIncoming)
        {
            var plan = new ExchangeImport { Data = new ExchangeData { Settings = current.Settings } };
            var categories = current.Categories.ToDictionary(c => c.Id);
            var names = current.Categories.ToDictionary(c => c.Name, StringComparer.Ordinal);
            var aliases = new Dictionary<Guid, Guid>();
            foreach (ExchangeCategory category in incoming.Categories)
            {
                ExchangeCategory local;
                ExchangeCategory sameName;
                if (categories.TryGetValue(category.Id, out local))
                {
                    if (local.Same(category)) plan.Skipped++;
                    else
                    {
                        bool renameAvailable = !names.TryGetValue(category.Name, out sameName) || sameName.Id == local.Id;
                        bool adopt = preferIncoming && renameAvailable;
                        plan.Conflict("分类 · " + category.Name + (renameAvailable ? "" : "（保留当前分类名称以避免重名）"), adopt);
                        if (adopt)
                        {
                            names.Remove(local.Name);
                            names.Add(category.Name, category);
                            categories[category.Id] = category;
                        }
                    }
                }
                else if (names.TryGetValue(category.Name, out sameName))
                {
                    // The existing name owns the local identity. Importing a duplicate name would split its tasks.
                    aliases.Add(category.Id, sameName.Id);
                    plan.Conflict("分类 · " + category.Name + "（同名，导入任务沿用当前分类 ID）", false);
                }
                else
                {
                    categories.Add(category.Id, category);
                    names.Add(category.Name, category);
                    plan.Added++;
                }
            }
            plan.Data.Categories = categories.Values.ToList();
            plan.Data.Tasks = plan.MergeRecords(current.Tasks, incoming.Tasks.Select(t => CopyTask(t, aliases)),
                preferIncoming, t => "任务 · " + t.Title);
            plan.Data.Subtasks = plan.MergeRecords(current.Subtasks, incoming.Subtasks, preferIncoming, c => "子任务 · " + c.Title);
            plan.Data.Notes = plan.MergeRecords(current.Notes, incoming.Notes, preferIncoming, n => "补充记录 · " + n.Id);
            var weeks = current.Reports.ToDictionary(r => r.WeekStart);
            var ids = current.Reports.ToDictionary(r => r.Id, r => r.WeekStart);
            foreach (var report in incoming.Reports)
            {
                ExchangeReport existing;
                string otherWeek;
                if (ids.TryGetValue(report.Id, out otherWeek) && otherWeek != report.WeekStart)
                {
                    plan.Conflict("周报 · " + report.WeekStart + "（同一 ID 已属于另一周期）", false);
                }
                else if (!weeks.TryGetValue(report.WeekStart, out existing))
                {
                    weeks.Add(report.WeekStart, report);
                    ids[report.Id] = report.WeekStart;
                    plan.Added++;
                }
                else if (existing.Id == report.Id && existing.Same(report))
                    plan.Skipped++;
                else
                {
                    plan.Conflict("周报 · " + report.WeekStart, preferIncoming);
                    if (preferIncoming)
                    {
                        weeks[report.WeekStart] = report;
                        // Reserve the replaced ID for this merge so write order cannot violate UNIQUE.
                        ids[report.Id] = report.WeekStart;
                    }
                }
            }
            plan.Data.Reports = weeks.Values.OrderByDescending(r => r.WeekStart).ToList();

            plan.Normalize();
            plan.Data.Validate();
            return plan;
        }

        private List<T> MergeRecords<T>(IEnumerable<T> current, IEnumerable<T> incoming, bool preferIncoming,
            Func<T, string> label) where T : ExchangeRecord
        {
            var map = current.ToDictionary(r => r.Id);
            foreach (T row in incoming)
            {
                T old;
                if (!map.TryGetValue(row.Id, out old)) { map.Add(row.Id, row); Added++; }
                else if (old.Same(row)) Skipped++;
                else
                {
                    Conflict(label(row), preferIncoming);
                    if (preferIncoming) map[row.Id] = row;
                }
            }
            return map.Values.ToList();
        }

        private static ExchangeTask CopyTask(ExchangeTask task, Dictionary<Guid, Guid> aliases)
        {
            Guid mapped;
            return new ExchangeTask { Id = task.Id, Title = task.Title,
                CategoryId = task.CategoryId.HasValue && aliases.TryGetValue(task.CategoryId.Value, out mapped)
                    ? mapped : task.CategoryId, DueDate = task.DueDate, CompletionDate = task.CompletionDate,
                Expanded = task.Expanded, IsCompleted = task.IsCompleted, CreatedAt = task.CreatedAt, ModifiedAt = task.ModifiedAt };
        }

        private void Normalize()
        {
            var children = Data.Subtasks.ToLookup(c => c.TaskId);
            var order = new List<ExchangeChild>();
            var noAliases = new Dictionary<Guid, Guid>();
            Data.Tasks = Data.Tasks.Select(task =>
            {
                ExchangeChild[] group = children[task.Id].OrderBy(c => c.Order).ThenBy(c => c.Id).ToArray();
                if (group.Length == 0) return task;
                var result = CopyTask(task, noAliases);
                result.IsCompleted = group.All(c => c.IsCompleted);
                result.CompletionDate = result.IsCompleted
                    ? group.Select(c => c.CompletionDate).OrderBy(v => v, StringComparer.Ordinal).Last() : null;
                // Preserve valid imported positions. Resolve collisions deterministically.
                bool collisions = group.Select(c => c.Order).Distinct().Count() != group.Length;
                for (int i = 0; i < group.Length; i++)
                {
                    var c = group[i];
                    order.Add(!collisions || i == c.Order ? c : new ExchangeChild { Id = c.Id, TaskId = c.TaskId,
                        Title = c.Title, Order = i, IsCompleted = c.IsCompleted, CompletionDate = c.CompletionDate,
                        CreatedAt = c.CreatedAt, ModifiedAt = c.ModifiedAt });
                }
                return result;
            }).ToList();
            Data.Subtasks = order;
        }
    }
}
