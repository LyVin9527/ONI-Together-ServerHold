#nullable enable
using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using Shared.Helpers;
using Shared.ServerMode;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Runtime loader/saver for <c>dedicated_server.json</c> (stored in <see cref="SaveLoader.GetSavePrefix"/>,
    /// which sits inside <c>--run-home</c> on OniMoono) plus dedicated-mode command-line/environment detection.
    /// </summary>
    public static class DedicatedServerConfig
    {
        public const string FileName = "dedicated_server.json";

        private static readonly object SyncLock = new object();
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static DedicatedServerConfigData _current = new DedicatedServerConfigData();
        private static bool _loaded;
        private static string _loadedPath = string.Empty;
        private static bool _newGamePending;
        private static string? _loadedColonyPath;

        private static readonly bool CachedDedicatedCmdArg = DetectCommandLineFlag("--dedicated-server");
        private static readonly string? CachedRunHomeArg = DetectRunHomeCommandLineArg();

        public static DedicatedServerConfigData Current
        {
            get
            {
                EnsureLoadedIfPossible();
                return _current;
            }
        }

        public static string ConfigFilePath => _loadedPath;

        /// <summary>
        /// Why the settings file could not be used (with line and position); empty when it could, or there is none. The defaults
        /// are in force then: another port, no password, any save. A dedicated server does not start with them.
        /// </summary>
        public static string LoadProblem { get; private set; } = string.Empty;

        private static bool _earlyLoadFailed;

        /// <summary>
        /// True when dedicated server mode was requested via engine bridge, CLI flag, or environment variable
        /// (safe to call before Unity/Configuration/SaveLoader initialization).
        /// </summary>
        public static bool HasDedicatedLaunchFlag =>
            CachedDedicatedCmdArg
            || MoonoDedicatedBridge.IsDedicatedEngine
            || MultiplayerPauseHold.ServerOverride
            || string.Equals(Environment.GetEnvironmentVariable("ONI_TOGETHER_DEDICATED"), "1", StringComparison.Ordinal)
            || string.Equals(Environment.GetEnvironmentVariable("ONI_MOONO_DEDICATED"), "1", StringComparison.Ordinal);

        /// <summary>
        /// True when dedicated server mode is enabled via launch flag, engine bridge, env var, or mod config.
        /// </summary>
        public static bool IsDedicatedProcess =>
            HasDedicatedLaunchFlag
            || (Configuration.Instance?.Host?.Server?.DedicatedServer ?? false);

        /// <summary>
        /// The dedicated server's selected save remains authoritative if Klei changes its preference path while loading an
        /// autosave. Listen servers keep using Klei's active path.
        /// </summary>
        public static string? GetActiveSavePath()
        {
            string? gamePath = SaveLoader.GetActiveSaveFilePath();
            if (!IsDedicatedProcess)
                return gamePath;

            return DedicatedSavePathRules.ResolveActivePath(Current.SavePath, gamePath,
                isDedicatedServer: true, newGamePending: _newGamePending, loadedColonyPath: _loadedColonyPath);
        }

        /// <summary>Record an explicitly selected dedicated colony path as an absolute path for future boots.</summary>
        internal static string PinSavePath(string path)
        {
            string fullPath = Path.GetFullPath(path);
            if (!IsDedicatedProcess)
                return fullPath;

            _newGamePending = false;
            _loadedColonyPath = fullPath;
            var cfg = Current;
            if (!string.Equals(cfg.SavePath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                cfg.SavePath = fullPath;
                Save();
            }
            return fullPath;
        }

        /// <summary>Keep the prior selection until a successfully written first save can replace it.</summary>
        internal static void MarkNewGamePending()
        {
            if (!IsDedicatedProcess)
                return;

            _newGamePending = true;
            _loadedColonyPath = null;
        }

        /// <summary>First non-autosave of a newly generated colony establishes its durable dedicated path.</summary>
        internal static void PinFirstSavePath(string? path, bool isAutoSave, string? gameActivePath)
        {
            if (!IsDedicatedProcess || _loadedColonyPath != null)
                return;

            var cfg = Current;
            if (DedicatedSavePathRules.ShouldPinFirstSave(cfg.SavePath, path, gameActivePath,
                isDedicatedServer: true, isAutoSave: isAutoSave, newGamePending: _newGamePending))
                PinSavePath(path!);
        }

        /// <summary>
        /// Early headless audio check usable during mod/FMOD startup before a session is hosted.
        /// Reads any already-existing dedicated_server.json without creating files prematurely.
        /// </summary>
        public static bool IsEarlyHeadlessAudioDisabled
        {
            get
            {
                bool hasEarlyFlag = CachedDedicatedCmdArg
                    || MoonoDedicatedBridge.IsDedicatedEngine
                    || string.Equals(Environment.GetEnvironmentVariable("ONI_TOGETHER_DEDICATED"), "1", StringComparison.Ordinal)
                    || string.Equals(Environment.GetEnvironmentVariable("ONI_MOONO_DEDICATED"), "1", StringComparison.Ordinal);
                if (!hasEarlyFlag)
                    return false;

                TryLoadExistingOnlyEarly();
                return _current.EnableHeadlessPatches;
            }
        }

        /// <summary>
        /// Resolves the dedicated server <c>--run-home</c> root directory
        /// (checking OniMoono's <c>DedicatedServerRuntime.RunHome</c>, <c>ONI_DEDICATED_RUN_HOME</c>,
        /// raw CLI <c>--run-home</c>, then <see cref="Util.RootFolder"/> and <see cref="SaveLoader.GetSavePrefix"/>).
        /// </summary>
        public static string GetRunHomeDirectory()
        {
            string? explicitRunHome = TryGetExplicitRunHome();
            if (!string.IsNullOrWhiteSpace(explicitRunHome))
                return explicitRunHome!;

            string rootFolder = TryGetRootFolder();
            if (!string.IsNullOrWhiteSpace(rootFolder))
                return TrimTrailingSeparators(rootFolder);

            string savePrefix = TryGetSavePrefix();
            if (!string.IsNullOrWhiteSpace(savePrefix))
                return TrimTrailingSeparators(savePrefix);

            return Directory.GetCurrentDirectory();
        }

        private static string? TryGetExplicitRunHome()
        {
            string? bridgeRunHome = MoonoDedicatedBridge.RunHomeDirectory;
            if (!string.IsNullOrWhiteSpace(bridgeRunHome))
            {
                try { return TrimTrailingSeparators(Path.GetFullPath(bridgeRunHome!)); }
                catch { return TrimTrailingSeparators(bridgeRunHome!); }
            }

            string? envRunHome = Environment.GetEnvironmentVariable("ONI_DEDICATED_RUN_HOME");
            if (!string.IsNullOrWhiteSpace(envRunHome))
            {
                try { return TrimTrailingSeparators(Path.GetFullPath(envRunHome!)); }
                catch { return TrimTrailingSeparators(envRunHome!); }
            }

            if (!string.IsNullOrWhiteSpace(CachedRunHomeArg))
            {
                try { return TrimTrailingSeparators(Path.GetFullPath(CachedRunHomeArg!)); }
                catch { return TrimTrailingSeparators(CachedRunHomeArg!); }
            }

            return null;
        }

        /// <summary>
        /// Resolves ONI's <c>save_files/</c> directory (<see cref="SaveLoader.GetSavePrefix"/>,
        /// falling back to <c>&lt;run-home&gt;/save_files</c>).
        /// </summary>
        public static string GetSaveFilesDirectory()
        {
            string savePrefix = TryGetSavePrefix();
            if (!string.IsNullOrWhiteSpace(savePrefix))
                return TrimTrailingSeparators(savePrefix);
            string runHome = GetRunHomeDirectory();
            return string.IsNullOrWhiteSpace(runHome) ? string.Empty : Path.Combine(runHome, "save_files");
        }

        /// <summary>
        /// Resolves the primary directory where <c>dedicated_server.json</c> is loaded/created
        /// (explicit <c>--run-home</c> root when launched with one, else <see cref="SaveLoader.GetSavePrefix"/>).
        /// </summary>
        public static string GetConfigDirectory()
        {
            string? explicitRunHome = TryGetExplicitRunHome();
            if (!string.IsNullOrWhiteSpace(explicitRunHome))
                return explicitRunHome!;

            string savePrefix = TryGetSavePrefix();
            if (!string.IsNullOrWhiteSpace(savePrefix))
                return TrimTrailingSeparators(savePrefix);
            return GetRunHomeDirectory();
        }

        public static DedicatedServerConfigData LoadOrCreate(bool createIfMissing = true)
        {
            lock (SyncLock)
            {
                string dir = GetConfigDirectory();
                if (string.IsNullOrWhiteSpace(dir))
                {
                    _current.Normalize();
                    return _current;
                }

                string path = Path.Combine(dir, FileName);
                // If not in primary dir yet, also check SavePrefix / --run-home fallback when they differ.
                if (!File.Exists(path))
                {
                    string savePrefix = TryGetSavePrefix();
                    if (!string.IsNullOrWhiteSpace(savePrefix) && !string.Equals(savePrefix, dir, StringComparison.OrdinalIgnoreCase))
                    {
                        string altSave = Path.Combine(TrimTrailingSeparators(savePrefix), FileName);
                        if (File.Exists(altSave))
                            path = altSave;
                    }
                }
                if (!File.Exists(path))
                {
                    string runHome = GetRunHomeDirectory();
                    if (!string.IsNullOrWhiteSpace(runHome) && !string.Equals(runHome, dir, StringComparison.OrdinalIgnoreCase))
                    {
                        string alt = Path.Combine(runHome, FileName);
                        if (File.Exists(alt))
                            path = alt;
                    }
                }

                if (_loaded && string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase))
                    return _current;

                // The server starts with this file or not at all, so at the start it has more patience with another program.
                int pauseMs = _loadedPath.Length == 0 && IsDedicatedProcess ? 1000 : 100;
                _loadedPath = path;
                LoadProblem = string.Empty;
                if (File.Exists(path))
                {
                    var state = SettingsFile.Read<DedicatedServerConfigData>(() => File.ReadAllText(path, Utf8NoBom),
                        text => JsonConvert.DeserializeObject<DedicatedServerConfigData>(text),
                        out var parsed, out string problem, () => System.Threading.Thread.Sleep(pauseMs));
                    _current = parsed ?? new DedicatedServerConfigData();
                    _current.Normalize();
                    _loaded = true;
                    if (state == SettingsFileState.Loaded)
                    {
                        DebugConsole.Log($"[DedicatedConfig] Loaded '{path}' (port={_current.Port}, maxPlayers={_current.MaxPlayers}, fps={_current.IdleFrameRate}/{_current.ActiveFrameRate}, hotJoin={_current.HotJoinEnabled}, speedPolicy={_current.SpeedPolicy}).");
                    }
                    else if (state != SettingsFileState.Missing)
                    {
                        LoadProblem = $"'{path}': {problem}";
                        DebugConsole.LogWarning($"[DedicatedConfig] The settings file cannot be used, defaults instead. {LoadProblem}");
                    }
                    return _current;
                }

                _current = new DedicatedServerConfigData();
                _current.Normalize();
                _loaded = true;

                if (createIfMissing && IsDedicatedProcess)
                {
                    SaveLocked();
                    DebugConsole.Log($"[DedicatedConfig] Created default config at '{path}'.");
                }
                return _current;
            }
        }

        public static void Reload()
        {
            lock (SyncLock)
            {
                _loaded = false;
            }
            LoadOrCreate(createIfMissing: IsDedicatedProcess);
            ApplyToRuntimeServices();
        }

        public static void Save()
        {
            lock (SyncLock)
            {
                if (string.IsNullOrWhiteSpace(_loadedPath))
                    _loadedPath = Path.Combine(GetConfigDirectory(), FileName);
                SaveLocked();
            }
        }

        public static void ApplyToModConfiguration()
        {
            var cfg = LoadOrCreate(createIfMissing: IsDedicatedProcess);
            var modCfg = Configuration.Instance;
            if (modCfg != null)
            {
                modCfg.Host ??= new HostSettings();
                modCfg.Host.LanSettings ??= new LanSettings();
                modCfg.Host.Lobby ??= new LobbySettings();
                modCfg.Host.Server ??= new ServerSettings();

                modCfg.Host.LanSettings.Transport = LanTransportType.LiteNetLib;
                modCfg.Host.LanSettings.Port = cfg.Port;
                if (!string.IsNullOrWhiteSpace(cfg.ExternalAddress))
                    modCfg.Host.LanSettings.Ip = cfg.ExternalAddress;
                if (!string.IsNullOrWhiteSpace(cfg.ServerName))
                    modCfg.Host.LanSettings.DisplayName = cfg.ServerName;

                modCfg.Host.MaxLobbySize = cfg.MaxPlayers;
                modCfg.Host.Server.DedicatedServer = true;
                modCfg.Host.Server.TotalServerUploadCapBytesPerSecond = cfg.BandwidthCapBytesPerSecTotal;

                if (!string.IsNullOrEmpty(cfg.Password))
                {
                    modCfg.Host.Lobby.RequirePassword = true;
                    modCfg.Host.Lobby.PasswordHash = PasswordHelper.HashPassword(cfg.Password);
                }
                else
                {
                    modCfg.Host.Lobby.RequirePassword = false;
                    modCfg.Host.Lobby.PasswordHash = string.Empty;
                }
            }

            ApplyToRuntimeServices();
        }

        public static void ApplyToRuntimeServices()
        {
            var cfg = Current;
            GameSpeedSyncer.Governance.Policy = cfg.ResolvedSpeedPolicy;
            GameSpeedSyncer.Governance.LockedSpeed = cfg.LockedSpeed;
        }

        internal static void WriteAllTextAtomic(string path, string content)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, Utf8NoBom);
            try
            {
                if (File.Exists(path))
                {
                    File.Replace(tmp, path, null);
                }
                else
                {
                    File.Move(tmp, path);
                }
            }
            catch
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                    File.Move(tmp, path);
                }
                catch
                {
                    File.WriteAllText(path, content, Utf8NoBom);
                    try { if (File.Exists(tmp)) File.Delete(tmp); }
                    catch { }
                }
            }
        }

        private static void EnsureLoadedIfPossible()
        {
            if (_loaded)
                return;

            string savePrefix = TryGetSavePrefix();
            if (!string.IsNullOrWhiteSpace(savePrefix))
            {
                LoadOrCreate(createIfMissing: IsDedicatedProcess);
                return;
            }

            // SaveLoader.GetSavePrefix() is not initialized yet (early OnLoad):
            // read an existing dedicated_server.json if present, without creating one in the wrong directory.
            TryLoadExistingOnlyEarly();
        }

        private static void TryLoadExistingOnlyEarly()
        {
            if (_loaded || _earlyLoadFailed)
                return;

            lock (SyncLock)
            {
                if (_loaded)
                    return;

                string? candidate = null;
                // P2-4: Match LoadOrCreate / GetConfigDirectory precedence:
                // explicit run-home (MoonoDedicatedBridge.RunHomeDirectory -> ONI_DEDICATED_RUN_HOME -> --run-home) FIRST,
                // then SaveLoader.GetSavePrefix().
                string? explicitRunHome = TryGetExplicitRunHome();
                if (!string.IsNullOrWhiteSpace(explicitRunHome))
                {
                    string pRoot = Path.Combine(explicitRunHome!, FileName);
                    string pSave = Path.Combine(explicitRunHome!, "save_files", FileName);
                    if (File.Exists(pRoot))
                        candidate = pRoot;
                    else if (File.Exists(pSave))
                        candidate = pSave;
                }
                if (candidate == null)
                {
                    string savePrefix = TryGetSavePrefix();
                    if (!string.IsNullOrWhiteSpace(savePrefix))
                    {
                        string p = Path.Combine(TrimTrailingSeparators(savePrefix), FileName);
                        if (File.Exists(p))
                            candidate = p;
                    }
                }
                if (candidate == null)
                    return;

                string found = candidate;
                SettingsFile.Read<DedicatedServerConfigData>(() => File.ReadAllText(found, Utf8NoBom),
                    text => JsonConvert.DeserializeObject<DedicatedServerConfigData>(text), out var parsed, out string problem);
                if (parsed == null) // an empty file too: taken for the defaults here, nobody would look at it again
                {
                    _earlyLoadFailed = true; // before it is logged; LoadOrCreate looks again and says what follows from it
                    DebugConsole.LogWarning($"[DedicatedConfig] '{found}' could not be read early: {problem}");
                    return;
                }
                _current = parsed;
                _current.Normalize();
                _loadedPath = found;
                _loaded = true;
            }
        }

        private static string TryGetRootFolder()
        {
            try
            {
                return Util.RootFolder() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void SaveLocked()
        {
            try
            {
                _current.Normalize();
                if (string.IsNullOrWhiteSpace(_loadedPath))
                    return;
                if (LoadProblem.Length > 0)
                {
                    // Nobody may lose their settings to a wrong comma: the file is kept before the defaults replace it.
                    DebugConsole.LogWarning($"[DedicatedConfig] The settings file that could not be used was kept as '{SettingsFile.SetAside(_loadedPath, System.DateTime.Now)}'.");
                    LoadProblem = string.Empty;
                }
                string json = JsonConvert.SerializeObject(_current, Formatting.Indented);
                WriteAllTextAtomic(_loadedPath, json + "\n");
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedConfig] Failed to save '{_loadedPath}': {ex.Message}");
            }
        }

        private static string TryGetSavePrefix()
        {
            try
            {
                return SaveLoader.GetSavePrefix() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string TrimTrailingSeparators(string path)
        {
            string trimmed = path.Trim();
            while (trimmed.Length > 1 && (trimmed[trimmed.Length - 1] == Path.DirectorySeparatorChar || trimmed[trimmed.Length - 1] == Path.AltDirectorySeparatorChar))
            {
                // Preserve Windows drive roots like "C:\"
                if (trimmed.Length == 3 && trimmed[1] == ':')
                    break;
                trimmed = trimmed.Substring(0, trimmed.Length - 1);
            }
            return trimmed;
        }

        private static bool DetectCommandLineFlag(string flag)
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static string? DetectRunHomeCommandLineArg()
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i];
                    if (string.Equals(a, "--run-home", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        string val = args[i + 1].Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(val))
                            return val;
                    }
                    const string prefix = "--run-home=";
                    if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        string val = a.Substring(prefix.Length).Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(val))
                            return val;
                    }
                }
            }
            catch { }
            return null;
        }
    }
}
