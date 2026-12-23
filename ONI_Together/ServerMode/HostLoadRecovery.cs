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
        internal static void OnLoaded()
        {
            string? active = SaveLoader.GetActiveSaveFilePath();
            string? wanted = SaveLoadRecoveryRules.ActivePathAfterLoad(ExpectedActivePath, active);
            ExpectedActivePath = null;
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

                string folder = Path.GetDirectoryName(Path.GetFullPath(colonyPath)) ?? string.Empty;
                string folderName = Path.GetFileName(folder);
                bool inSubFolder = string.Equals(folderName, Shared.Perf.HostSavePolicy.KleiAutoSaveFolder, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(folderName, QuickCheckpointRules.SubFolderName, StringComparison.OrdinalIgnoreCase);
                if (inSubFolder)
                    folder = Path.GetDirectoryName(folder) ?? folder;
                _colonyPath = inSubFolder ? MainPathOf(folder, colonyPath) : Path.GetFullPath(colonyPath);

                // A colony folder is named after its save; elsewhere (one folder for many colonies) only the colony id counts.
                bool ownFolder = string.Equals(Path.GetFileName(folder), Path.GetFileNameWithoutExtension(_colonyPath), StringComparison.OrdinalIgnoreCase);
                string colonyId = ReadColonyId(colonyPath);
                if (colonyId.Length == 0)
                    colonyId = ReadColonyId(_colonyPath + VerifiedSave.BackupSuffix);

                foreach (var candidate in SaveLoadRecoveryRules.OrderCandidates(ListCandidates(folder, _colonyPath), colonyId, ownFolder, _failed))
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

        private static List<SaveCandidate> ListCandidates(string folder, string colonyPath)
        {
            var result = new List<SaveCandidate>();
            Add(result, colonyPath + VerifiedSave.BackupSuffix);
            AddFolder(result, folder);
            AddFolder(result, Path.Combine(folder, Shared.Perf.HostSavePolicy.KleiAutoSaveFolder));
            AddFolder(result, Path.Combine(folder, QuickCheckpointRules.SubFolderName));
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

        /// <summary>The colony's own path for an autosave or checkpoint: its header names the file, else the folder does.</summary>
        private static string MainPathOf(string colonyFolder, string subFolderSave)
        {
            string name = string.Empty;
            try
            {
                var info = SaveGame.GetFileInfo(subFolderSave);
                if (info != null)
                    name = Path.GetFileNameWithoutExtension((info.second.originalSaveName ?? string.Empty).Replace('\\', '/'));
            }
            catch { }
            if (string.IsNullOrEmpty(name))
                name = Path.GetFileName(colonyFolder);
            return Path.Combine(colonyFolder, name + ".sav");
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
