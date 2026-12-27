#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace Shared.ServerMode
{
    public sealed class ColonySaveLocation
    {
        public string ColonyDir { get; }
        public string MainSavePath { get; }
        public string CheckpointDir => Path.Combine(ColonyDir, QuickCheckpointRules.SubFolderName);
        public bool FromSubFolder { get; }
        public bool IsBackup { get; }

        internal ColonySaveLocation(string dir, string path, bool restored, bool backup = false)
        {
            ColonyDir = dir;
            MainSavePath = path;
            FromSubFolder = restored;
            IsBackup = backup;
        }
    }

    public static class ColonySavePathRules
    {
        private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        private static string Normalize(string path) => path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);

        private static string Leaf(string? name)
        {
            string value = Path.GetFileName(Normalize(name ?? string.Empty)).Trim();
            return value == "." || value == ".." || value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? "" : value;
        }

        // A checkpoint may itself have been loaded as a colony on an older build.
        private static string? CheckpointParent(string? dir)
        {
            string? parent = null;
            while (!string.IsNullOrEmpty(dir))
            {
                string? next = Path.GetDirectoryName(dir);
                if (Same(Path.GetFileName(dir), QuickCheckpointRules.SubFolderName)) parent = next;
                dir = next;
            }
            return parent;
        }

        public static bool IsInCheckpointDir(string path) => CheckpointParent(Path.GetDirectoryName(Normalize(path))) != null;

        public static ColonySaveLocation Resolve(string requestedPath, string? originalSaveName, string? baseName,
            IReadOnlyList<string> sharedRoots)
        {
            string path = Normalize(requestedPath);
            string dir = Path.GetDirectoryName(path) ?? "";
            string? parent = CheckpointParent(dir);
            if (parent != null)
                dir = parent;
            // A previous build could also have created checkpoints under auto_save itself.
            if (Same(Path.GetFileName(dir), "auto_save"))
            {
                dir = Path.GetDirectoryName(dir) ?? "";
                foreach (string root in sharedRoots)
                {
                    if (!Same(dir, Normalize(root).TrimEnd(Path.DirectorySeparatorChar))) continue;
                    string colony = Leaf(baseName);
                    if (colony.Length == 0) throw new InvalidDataException("Shared autosave has no colony name.");
                    dir = Path.Combine(dir, colony);
                    break;
                }
            }
            else if (parent == null)
                return new ColonySaveLocation(dir, path, false, Same(Path.GetFileName(Path.GetDirectoryName(dir)), "backups"));

            string name = Leaf(originalSaveName);
            if (name.EndsWith(".sav", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
            name = Regex.Replace(name, @" Cycle [0-9]+$", "", RegexOptions.IgnoreCase).Trim();
            if (name.Length == 0 || name.StartsWith("cp_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("~", StringComparison.Ordinal))
                name = Path.GetFileName(dir);
            return new ColonySaveLocation(dir, Path.Combine(dir, name + ".sav"), true);
        }
    }
}
