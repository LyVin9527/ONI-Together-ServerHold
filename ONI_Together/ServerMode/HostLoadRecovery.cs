#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.SharedUniverse;
using Shared.ServerMode;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// The save a host or dedicated server was loading is damaged (audit S7-15). The game would start a new colony from a
    /// leftover world-generation file and the mod would host that unrelated map. Instead the load fails back to the main
    /// menu (SaveLoaderPatch), and from there the colony's newest other save is loaded: the backup next to the active save,
    /// a checkpoint, an autosave or another save of the colony. Nothing is overwritten: the damaged file stays, and once
    /// the replacement runs a copy of it is kept as "name.sav.corrupt-time" and the colony saves to its own path again.
    /// </summary>
    internal static class HostLoadRecovery
    {
        private const int MaxAttempts = 3;
        private const string CorruptSuffix = ".corrupt-";

        private static readonly List<string> _failed = new List<string>();
        private static string? _retried;      // a file that looks whole and gets a second try before an older one is taken
        private static string? _colonyPath;   // the path the colony is saved under (where the first damaged file is)
        private static string? _nextLoad;     // chosen replacement, loaded from the main menu
        private static bool _nextHosts;
        private static string? _recovering;   // the replacement being loaded right now
        private static string? _notice;

        /// <summary>
        /// The active save path the running load must end with; null: whatever the game sets. The game points the active path
        /// of an autosave at save_files/(colony)/(name) of its header, and a replacement save has its own file name.
        /// </summary>
        internal static string? ExpectedActivePath;

        /// <summary>SaveLoader.OnSpawn finished without the save it was asked for (not a client's load of the host's save).</summary>
        internal static void OnLoadFailed(string? path, bool willHost)
        {
            ExpectedActivePath = null;
            MultiplayerSession.ShouldHostAfterLoad = false;
            if (string.IsNullOrEmpty(path))
                return;
            string colonyPath = _recovering != null && _colonyPath != null ? _colonyPath : path!;
            _recovering = null;
            bool whole = SaveFileVerifier.VerifySaveFile(path, out string damage);
            DebugConsole.LogError($"[LoadRecovery] '{path}' could not be loaded ({(whole ? "the file itself looks whole" : damage)}); not starting a new world from leftover files.");
            if (whole && _retried == null)
            {
                // The game opens a save for reading and writing: another program holding it for a moment is enough to fail.
                _retried = path;
                _nextLoad = path;
                _nextHosts = willHost;
                return;
            }

            string? next = PickReplacement(colonyPath, path!);
            if (next == null)
            {
                Reset();
                DebugConsole.LogError("[LoadRecovery] No other usable save of this colony found; staying in the main menu.");
                if (!DedicatedServerConfig.IsDedicatedProcess)
                    SaveHelper.QueueLoadError($"存档「{Path.GetFileName(colonyPath)}」无法载入，也没有找到这个殖民地的其他可用存档。原文件没有改动。");
                return;
            }
            _nextLoad = next;
            _nextHosts = willHost;
        }

        /// <summary>
        /// Before a load: the file is damaged. Picks the replacement to load instead (the caller loads it at once), or null.
        /// </summary>
        internal static string? ReplaceBeforeLoad(string path, string damage)
        {
            DebugConsole.LogError($"[LoadRecovery] '{path}' is damaged ({damage}); looking for the colony's newest usable save.");
            string? next = PickReplacement(path, path);
            if (next == null)
            {
                Reset();
                return null;
            }
            BeginReplacementLoad(next);
            return next;
        }

        /// <summary>Main menu, after the failed load: starts the chosen replacement.</summary>
        internal static void ResumeFromMainMenu()
        {
            string? next = _nextLoad;
            _nextLoad = null;
            if (next != null && !DedicatedServerBootstrap.IsShuttingDown)
                CoroutineRunner.RunOne(LoadReplacementRoutine(next));
        }

        private static IEnumerator LoadReplacementRoutine(string path)
        {
            // Like the automatic boot: the menu settles before the scene changes again.
            yield return new WaitForSecondsRealtime(1.5f);
            if (DedicatedServerBootstrap.IsShuttingDown || NewUniverseFlow.Running || !Utils.IsInMenu())
                yield break;
            if (_colonyPath != null)
                BeginReplacementLoad(path);
            else
                DebugConsole.Log($"[LoadRecovery] Loading '{path}' once more.");
            MultiplayerSession.ShouldHostAfterLoad = _nextHosts;
            KCrashReporter.MOST_RECENT_SAVEFILE = path;
            SaveLoader.SetActiveSaveFilePath(path);
            App.LoadScene("backend");
        }

        private static void BeginReplacementLoad(string path)
        {
            _recovering = path;
            ExpectedActivePath = _colonyPath;
            DebugConsole.LogWarning($"[LoadRecovery] Loading '{path}' instead of '{_colonyPath}'.");
        }

        /// <summary>SaveLoader.OnSpawn finished with a world: the active path is put right and a recovery is wrapped up.</summary>
        internal static void OnLoaded(string? requested, bool willHost)
        {
            string? active = SaveLoader.GetActiveSaveFilePath();
            string? expected = ExpectedActivePath;
            ExpectedActivePath = null;
            DedicatedBackupScheduler.NeedsInitialSave = false;
            if (SaveHelper.IsLoadingMultiplayerSave || string.IsNullOrEmpty(requested))
            {
                Reset();
                return;
            }
            var gi = SaveLoader.Instance.GameInfo;
            var location = Resolve(expected ?? requested!, gi);
            if (willHost || DedicatedServerConfig.IsDedicatedProcess || location.FromSubFolder || expected != null)
                expected = location.MainSavePath;
            if (location.IsBackup)
                DebugConsole.LogWarning($"[SavePath] Loaded backup directly; saves will update '{location.MainSavePath}'.");
            if (location.FromSubFolder && File.Exists(location.MainSavePath))
            {
                try
                {
                    string stamp = System.DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", System.Globalization.CultureInfo.InvariantCulture);
                    File.Copy(location.MainSavePath, location.MainSavePath + ".before-restore-" + stamp);
                }
                catch (Exception ex)
                {
                    DebugConsole.LogWarning($"[SavePath] Cannot retain pre-restore copy: {ex.Message}");
                }
            }
            string? wanted = SaveLoadRecoveryRules.ActivePathAfterLoad(expected, active);
            if (DedicatedServerConfig.IsDedicatedProcess && !string.IsNullOrWhiteSpace(wanted))
            {
                wanted = DedicatedServerConfig.PinSavePath(wanted!);
                DedicatedBackupScheduler.NeedsInitialSave = !string.Equals(Path.GetFullPath(requested!), wanted, StringComparison.OrdinalIgnoreCase);
            }
            DebugConsole.Log($"[SavePath] requested={requested} isAutoSave={gi.isAutoSave} game={active} active={wanted}");
            if (wanted != active)
            {
                DebugConsole.Log($"[LoadRecovery] Active save path set back from '{active}' to '{wanted}'.");
                SaveLoader.SetActiveSaveFilePath(wanted);
            }

            if (_recovering != null && _colonyPath != null)
            {
                string kept = KeepDamagedCopy(_colonyPath);
                _notice = $"存档「{Path.GetFileName(_colonyPath)}」无法载入，已自动改载 {Path.GetFileName(_recovering)}（写于 {WriteTimeText(_recovering)}）。"
                    + (kept.Length > 0 ? $"原文件另存为 {kept}。" : string.Empty);
                DebugConsole.LogWarning($"[LoadRecovery] {_notice}");
            }
            Reset();
        }

        /// <summary>
        /// Host in a running session: tells everyone once that an older save was loaded; a dedicated server when the first
        /// player is there to read it.
        /// </summary>
        internal static void PostNoticeIfDue()
        {
            string? notice = _notice;
            if (notice == null || (DedicatedServerConfig.IsDedicatedProcess && MultiplayerSession.ReadyRemotePlayerCount == 0))
                return;
            _notice = null;
            DedicatedCommandHandler.BroadcastSystemNotice(notice);
        }

        private static void Reset()
        {
            _failed.Clear();
            _retried = null;
            _colonyPath = null;
            _nextLoad = null;
            _recovering = null;
        }

        /// <summary>The newest whole save of the same colony that did not fail yet; null after too many attempts.</summary>
        private static string? PickReplacement(string colonyPath, string failedPath)
        {
            try
            {
                if (_failed.Count >= MaxAttempts)
                {
                    DebugConsole.LogError($"[LoadRecovery] {_failed.Count} saves in a row could not be loaded; giving up.");
                    return null;
                }
                _failed.Add(Path.GetFullPath(failedPath));

                var gi = Header(colonyPath);
                var location = Resolve(colonyPath, gi);
                string folder = location.ColonyDir;
                _colonyPath = location.MainSavePath;
                if (gi.colonyGuid == Guid.Empty) gi = Header(_colonyPath + VerifiedSave.BackupSuffix);

                // A colony folder is named after its save; elsewhere (one folder for many colonies) only the colony id counts.
                bool ownFolder = string.Equals(Path.GetFileName(folder), Path.GetFileNameWithoutExtension(_colonyPath), StringComparison.OrdinalIgnoreCase);
                string colonyId = ReadColonyId(colonyPath);
                if (colonyId.Length == 0)
                    colonyId = ReadColonyId(_colonyPath + VerifiedSave.BackupSuffix);

                foreach (var candidate in SaveLoadRecoveryRules.OrderCandidates(ListCandidates(folder, _colonyPath, gi), colonyId, ownFolder, _failed))
                {
                    if (SaveFileVerifier.VerifySaveFile(candidate.Path, out string damage))
                        return candidate.Path;
                    DebugConsole.LogWarning($"[LoadRecovery] Skipping '{candidate.Path}': {damage}");
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[LoadRecovery] Looking for another save failed: {ex}");
            }
            return null;
        }

        private static List<SaveCandidate> ListCandidates(string folder, string colonyPath, SaveGame.GameInfo gi)
        {
            var result = new List<SaveCandidate>();
            Add(result, colonyPath + VerifiedSave.BackupSuffix);
            AddFolder(result, folder);
            AddFolder(result, Path.Combine(folder, Shared.Perf.HostSavePolicy.KleiAutoSaveFolder));
            string primary = Path.Combine(folder, QuickCheckpointRules.SubFolderName);
            AddFolder(result, primary);
            foreach (var file in LegacyCheckpoints(primary, gi))
                if (!File.Exists(Path.Combine(primary, Path.GetFileName(file)))) Add(result, file);
            return result;
        }

        private static void AddFolder(List<SaveCandidate> result, string folder)
        {
            if (!Directory.Exists(folder))
                return;
            foreach (string file in Directory.GetFiles(folder, "*.sav"))
                if (file.EndsWith(".sav", StringComparison.OrdinalIgnoreCase)
                    && !Path.GetFileName(file).StartsWith(SingleWorldRollbackService.SplicedFilePrefix, StringComparison.OrdinalIgnoreCase))
                    Add(result, file);
        }

        private static void Add(List<SaveCandidate> result, string file)
        {
            if (!File.Exists(file))
                return;
            result.Add(new SaveCandidate
            {
                Path = Path.GetFullPath(file),
                WriteTimeUtcTicks = File.GetLastWriteTimeUtc(file).Ticks,
                ColonyId = ReadColonyId(file),
            });
        }

        private static string ReadColonyId(string file)
        {
            try
            {
                if (!File.Exists(file))
                    return string.Empty;
                var info = SaveGame.GetFileInfo(file);
                return info != null ? SaveGame.GetSaveUniqueID(info.second) ?? string.Empty : string.Empty;
            }
            catch
            {
                return string.Empty; // a damaged header
            }
        }

        private static SaveGame.GameInfo Header(string path)
        {
            try { return File.Exists(path) ? SaveGame.GetFileInfo(path)?.second ?? default : default; }
            catch { return default; }
        }

        private static string[] SaveRoots() => new[]
        {
            DedicatedServerConfig.GetSaveFilesDirectory(),
            Path.Combine(DedicatedServerConfig.GetRunHomeDirectory(), "save_files")
        };

        internal static ColonySaveLocation Resolve(string path, SaveGame.GameInfo gi) =>
            ColonySavePathRules.Resolve(Path.GetFullPath(path), gi.originalSaveName, gi.baseName, SaveRoots());

        // Never infer identity from a folder name. Legacy files are read sources only.
        internal static IEnumerable<string> LegacyCheckpoints(string primary, SaveGame.GameInfo gi)
        {
            if (gi.colonyGuid == Guid.Empty) yield break;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primary };
            var dirs = new List<string> { primary };
            string? folder = Path.GetDirectoryName(primary);
            if (!string.IsNullOrEmpty(folder))
                dirs.Add(Path.Combine(folder!, Shared.Perf.HostSavePolicy.KleiAutoSaveFolder, QuickCheckpointRules.SubFolderName));
            foreach (string root in SaveRoots())
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                dirs.Add(Path.Combine(root, Shared.Perf.HostSavePolicy.KleiAutoSaveFolder, QuickCheckpointRules.SubFolderName));
                string name = Path.GetFileName(gi.baseName ?? "");
                if (name.Length > 0 && name != "." && name != "..")
                {
                    dirs.Add(Path.Combine(root, name, QuickCheckpointRules.SubFolderName));
                    dirs.Add(Path.Combine(root, name, Shared.Perf.HostSavePolicy.KleiAutoSaveFolder, QuickCheckpointRules.SubFolderName));
                }
            }
            foreach (string start in dirs)
            {
                string dir = start;
                for (int nesting = 0; nesting < 32 && Directory.Exists(dir); nesting++, dir = Path.Combine(dir, QuickCheckpointRules.SubFolderName))
                {
                    if (!seen.Add(dir)) continue;
                    string[] files;
                    try { files = Directory.GetFiles(dir, "cp_*.sav"); }
                    catch (Exception ex)
                    {
                        DebugConsole.LogWarning($"[QuickSL] Cannot read legacy directory '{dir}': {ex.Message}");
                        break;
                    }
                    foreach (string file in files)
                        if (file.EndsWith(".sav", StringComparison.OrdinalIgnoreCase) && Header(file).colonyGuid == gi.colonyGuid)
                            yield return file;
                }
            }
        }

        private static string KeepDamagedCopy(string path)
        {
            try
            {
                if (!File.Exists(path) || !_failed.Contains(Path.GetFullPath(path)))
                    return string.Empty;
                string copy = path + CorruptSuffix + System.DateTime.Now.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
                File.Copy(path, copy, overwrite: true);
                return Path.GetFileName(copy);
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[LoadRecovery] Could not keep a copy of '{path}': {ex.Message}");
                return string.Empty;
            }
        }

        private static string WriteTimeText(string path)
        {
            try { return File.GetLastWriteTime(path).ToString("MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture); }
            catch { return "?"; }
        }
    }
}
