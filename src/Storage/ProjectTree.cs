using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Windows.UI.Xaml;

namespace JohnnyboardPdf
{
    internal sealed class ProjectTree
    {
        private readonly Dictionary<string, WorkspaceProject> folders;
        private readonly ILookup<string, WorkspaceProject> children;
        internal ProjectTree(IEnumerable<WorkspaceProject> entries)
        {
            var items = entries.ToArray();
            folders = items.Where(p => p.IsFolder).ToDictionary(p => p.Id);
            children = items.OrderByDescending(p => p.IsFolder)
                .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToLookup(p => p.ParentId);
        }

        internal static void Validate(IEnumerable<WorkspaceProject> entries)
        {
            var items = entries.ToArray();
            var tree = new ProjectTree(items);
            foreach (var item in items)
                tree.Ancestors(item.ParentId).Count();
        }

        internal IEnumerable<WorkspaceProject> Ancestors(string id)
        {
            var seen = new HashSet<string>();
            while (!string.IsNullOrEmpty(id))
            {
                if (!seen.Add(id) || !folders.TryGetValue(id, out var parent))
                    throw new InvalidDataException("文件夹层级无效。");
                yield return parent;
                id = parent.ParentId;
            }
        }

        internal string PathOf(string id) =>
            string.Join(" / ", Ancestors(id).Reverse().Select(item => item.Name));

        internal IEnumerable<WorkspaceProject> Rows(ISet<string> collapsed, string root = "")
        {
            var stack = new Stack<(WorkspaceProject, int)>();
            foreach (var item in children[root].Reverse()) stack.Push((item, 0));
            while (stack.Count > 0)
            {
                var (project, depth) = stack.Pop();
                var row = project.Row();
                row.Indent = new Thickness(Math.Min(84, depth * 14), 0, 0, 0);
                if (row.IsFolder)
                {
                    row.Collapsed = collapsed.Contains(row.Id);
                    row.Match = "文件夹 · " + children[row.Id].Count() + " 项";
                    if (!row.Collapsed)
                        foreach (var item in children[row.Id].Reverse()) stack.Push((item, depth + 1));
                }
                yield return row;
            }
        }
    }
}
