using System;
using System.Collections.Generic;
using Renci.SshNet.Sftp;

namespace Explorer
{
    public class FileEntryComparer : IComparer<FileEntry>
    {
        private readonly int col;
        private readonly bool ascending;

        public FileEntryComparer(int column, bool ascending)
        {
            col = column;
            this.ascending = ascending;
        }

        public int Compare(FileEntry a, FileEntry b)
        {
            if (a == null || b == null) return 0;

            if (a.IsParent) return b.IsParent ? 0 : -1;
            if (b.IsParent) return 1;

            // папки завжди зверху, незалежно від напрямку сортування
            if (a.IsDirectory != b.IsDirectory)
                return a.IsDirectory ? -1 : 1;

            int r = col switch
            {
                1 => string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase),
                2 => a.Size.CompareTo(b.Size),
                3 => a.Modified.CompareTo(b.Modified),
                4 => string.Compare(a.Perms, b.Perms, StringComparison.Ordinal),
                5 => string.Compare(a.Owner, b.Owner, StringComparison.OrdinalIgnoreCase),
                _ => UiHelpers.NaturalCompare(a.Name, b.Name)
            };

            if (r == 0 && col != 0)
                r = UiHelpers.NaturalCompare(a.Name, b.Name);

            return ascending ? r : -r;
        }
    }
}