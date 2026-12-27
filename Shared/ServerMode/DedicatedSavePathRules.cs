#nullable enable
using System;
using System.IO;

namespace Shared.ServerMode
{
    /// <summary>Path selection rules for a dedicated server's active colony save.</summary>
    public static class DedicatedSavePathRules
    {
        /// <summary>A configured dedicated path remains authoritative when Klei's preference points elsewhere.</summary>
        public static string? ResolveActivePath(string? selectedPath, string? gameActivePath, bool isDedicatedServer,
            bool newGamePending = false, string? loadedColonyPath = null)
        {
            if (!isDedicatedServer || newGamePending) return gameActivePath;
            // Reloading settings can select a different colony for the next boot. It cannot switch the running world.
            if (!string.IsNullOrWhiteSpace(loadedColonyPath)) return loadedColonyPath;
            return !string.IsNullOrWhiteSpace(selectedPath) ? selectedPath : gameActivePath;
        }

        /// <summary>A new dedicated colony adopts its first ordinary save; Klei autosaves never replace the pin.</summary>
        public static bool ShouldPinFirstSave(string? selectedPath, string? savedPath, string? gameActivePath,
            bool isDedicatedServer, bool isAutoSave, bool newGamePending = false)
        {
            if (!isDedicatedServer || (!newGamePending && !string.IsNullOrWhiteSpace(selectedPath)) || string.IsNullOrWhiteSpace(savedPath)
                || isAutoSave || string.IsNullOrWhiteSpace(gameActivePath)
                || !string.Equals(savedPath, gameActivePath, StringComparison.OrdinalIgnoreCase))
                return false;

            string normalized = savedPath.Replace('\\', '/');
            string[] segments = normalized.Split('/');
            for (int i = 0; i < segments.Length; i++)
                if (string.Equals(segments[i], "backups", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(segments[i], "oni_together_checkpoints", StringComparison.OrdinalIgnoreCase))
                    return false;

            string name = Path.GetFileName(normalized) ?? string.Empty;
            return !name.StartsWith("cp_", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("oni_isolated_snap_", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("oni_join_snap_", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
        }
    }
}
