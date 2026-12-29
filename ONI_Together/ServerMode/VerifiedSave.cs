#nullable enable
using System;
using System.IO;
using ONI_Together.DebugTools;
using Shared.SharedUniverse;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// The mod's own saves of the running colony. SaveLoader.Save empties the target file first and swallows a failed write
    /// (disk full, file in use): it shows a dialog and returns the active save's path. So the colony is written to a
    /// temporary file next to the target, checked, and only then put in the target's place; a failed save leaves the
    /// file that was there before.
    /// </summary>
    internal static class VerifiedSave
    {
        // Neither may start with ".sav": on Windows a "*.sav" search also matches longer extensions that begin like it.
        internal const string TempSuffix = ".tmp";
        internal const string BackupSuffix = ".bak";

        internal static bool Ready => Game.Instance != null && Game.Instance.CanSave()
            && TemplateLoader.activeStamps.Count == 0;

        /// <summary>
        /// True if any Clustercraft is currently mid-Launch or mid-Land (Status already mutated before modules moved
        /// onto/off the pad). Barrier checkpoints must never snapshot a rocket in this half-mutated window.
        /// </summary>
        internal static bool HasMidTransitionRocket()
        {
            var crafts = global::Components.Clustercrafts?.Items;
            if (crafts == null) return false;
            for (int i = 0; i < crafts.Count; i++)
            {
                var c = crafts[i];
                if (c == null) continue;
                bool anyOffGrid = false;
                var mods = c.ModuleInterface?.ClusterModules;
                if (mods != null)
                {
                    for (int m = 0; m < mods.Count; m++)
                    {
                        var mod = mods[m]?.Get();
                        if (mod != null && !Grid.IsValidCell(Grid.PosToCell(mod.gameObject)))
                        {
                            anyOffGrid = true;
                            break;
                        }
                    }
                }
                if (!Shared.Rockets.RocketSaveQuiescenceRules.IsQuiescentForSave((byte)c.Status, anyOffGrid))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Saves the colony to <paramref name="finalPath"/>. The active save path is not touched. With
        /// <paramref name="keepBackup"/> the replaced file stays next to it as "name.sav.bak".
        /// </summary>
        public static bool Write(string finalPath, bool keepBackup, out string error)
        {
            if (!Ready)
            {
                error = "世界正在创建或销毁，请稍后再保存。";
                return false;
            }
            string temp = finalPath + TempSuffix;
            try
            {
                TryDelete(temp);
                string written = SaveLoader.Instance.Save(temp, isAutoSave: false, updateSavePointer: false);
                MoonoDedicatedBridge.WaitAllBackgroundSaves();
                if (!string.Equals(written, temp, StringComparison.Ordinal))
                {
                    error = "写入存档文件失败（磁盘空间不足、没有权限或文件被占用）";
                    return false;
                }
                if (!SaveFileVerifier.VerifySaveFile(temp, out string damage))
                {
                    error = $"写出的存档校验不通过（{damage}）";
                    return false;
                }
                MoveIntoPlace(temp, finalPath, keepBackup);
                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                PointGameAt(temp, finalPath);
                TryDelete(temp);
            }
        }

        /// <summary>Puts a finished file in the target's place in one step; the target is never missing or half written.</summary>
        internal static void MoveIntoPlace(string source, string target, bool keepBackup)
        {
            using (var stream = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.Read))
                stream.Flush(true);
            string? backup = keepBackup ? target + BackupSuffix : null;
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (!File.Exists(target))
                        File.Move(source, target);
                    else
                        File.Replace(source, target, backup);
                    return;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is PlatformNotSupportedException)
                {
                    if (attempt < 2)
                    {
                        System.Threading.Thread.Sleep(50); // a virus scanner or a sync client holds the file for a moment
                        continue;
                    }
                    if (!File.Exists(target))
                        throw;
                    DebugConsole.LogWarning($"[VerifiedSave] Replacing {Path.GetFileName(target)} in one step failed ({ex.Message}); using two renames.");
                }
                break;
            }

            // Some file systems have no atomic replace: move the old file aside, and back when the second rename fails.
            string aside = target + BackupSuffix;
            string previous = aside + "." + Guid.NewGuid().ToString("N");
            bool hadBackup = File.Exists(aside);
            if (hadBackup) File.Move(aside, previous);
            try
            {
                File.Move(target, aside);
                try { File.Move(source, target); }
                catch
                {
                    File.Move(aside, target);
                    throw;
                }
            }
            catch
            {
                if (hadBackup && !File.Exists(aside)) File.Move(previous, aside);
                throw;
            }
            if (!keepBackup) TryDelete(aside);
            if (hadBackup) TryDelete(previous);
        }

        /// <summary>The crash reporter and the colony preview picture (rendered a frame later) follow the final file.</summary>
        private static void PointGameAt(string temp, string finalPath)
        {
            try
            {
                if (KCrashReporter.MOST_RECENT_SAVEFILE == temp)
                    KCrashReporter.MOST_RECENT_SAVEFILE = finalPath;
                var timelapser = Game.Instance != null ? Game.Instance.timelapser : null;
                if (timelapser != null && timelapser.previewSaveGamePath == temp)
                    timelapser.previewSaveGamePath = finalPath;
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[VerifiedSave] Could not hand the final path to the game: {ex.Message}");
            }
        }

        internal static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[VerifiedSave] Could not delete {Path.GetFileName(path)}: {ex.Message}");
            }
        }
    }
}
