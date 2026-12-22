using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using PeterHan.PLib.Options;
using Shared.SharedUniverse;
using Steamworks;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// The local player's persistent key, sent in the handshake.
	/// <list type="bullet">
	/// <item>Steam transport: <c>steam:&lt;SteamID64&gt;</c>.</item>
	/// <item>LAN/custom transports: a GUID created once and stored as <c>player_key.txt</c> next to the mod's shared
	/// <c>config.json</c> (<c>mods/config/&lt;staticID&gt;/</c>, survives mod updates). Not the SteamID: two instances
	/// on one machine/account (local test harness) must stay distinct, and the harness's Klei-root redirect gives each
	/// instance its own config folder.</item>
	/// <item><c>ONI_TOGETHER_PLAYER_KEY</c> overrides both (runtime tests).</item>
	/// </list>
	/// </summary>
	public static class LocalPlayerKey
	{
		public const string EnvOverride = "ONI_TOGETHER_PLAYER_KEY";
		public const string FileName = "player_key.txt";
		public const string LegacyStaticId = "ONI_Together";

		private static string _guidKey;
		private static bool _warnedEnv;

		public static string Get()
		{
			string env = System.Environment.GetEnvironmentVariable(EnvOverride);
			if (!string.IsNullOrWhiteSpace(env))
			{
				if (PlayerKey.TryNormalize(env, out string envKey) && PlayerKey.IsPersistent(envKey))
					return envKey;
				if (!_warnedEnv)
				{
					_warnedEnv = true;
					DebugConsole.LogWarning($"[SharedUniverse] Ignoring malformed {EnvOverride}='{env}' (expected guid:<32 hex> or steam:<id>).");
				}
			}

			if (NetworkConfig.IsSteamConfig())
			{
				try
				{
					ulong steamId = SteamUser.GetSteamID().m_SteamID;
					if (steamId != 0)
						return PlayerKey.FromSteamId(steamId);
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[SharedUniverse] SteamID unavailable, using the GUID key: {ex.Message}");
				}
			}

			return GetOrCreateGuidKey();
		}

		public static string KeyFilePath()
		{
			string configFile = POptions.GetConfigFilePath(typeof(Configuration));
			return Path.Combine(Path.GetDirectoryName(configFile) ?? string.Empty, FileName);
		}

		private static string GetOrCreateGuidKey()
		{
			if (_guidKey != null)
				return _guidKey;

			string path = null;
			try
			{
				path = KeyFilePath();
				if (File.Exists(path))
				{
					if (PlayerKey.TryNormalize(File.ReadAllText(path), out string stored)
						&& stored.StartsWith(PlayerKey.GuidScheme, System.StringComparison.Ordinal))
					{
						_guidKey = stored;
						DebugConsole.Log($"[SharedUniverse] Loaded player key {PlayerKey.Abbreviate(stored)} from {path}");
						return _guidKey;
					}

					DebugConsole.LogWarning($"[SharedUniverse] {path} does not hold a guid key; creating a new one.");
					File.Delete(path);
				}

				string migrated = TryMigrateLegacyGuidKey(path);
				if (migrated != null)
				{
					_guidKey = migrated;
					return _guidKey;
				}

				string created = PlayerKey.NewGuidKey();
				string dir = Path.GetDirectoryName(path);
				if (!string.IsNullOrEmpty(dir))
					Directory.CreateDirectory(dir);
				string tmp = path + ".tmp";
				File.WriteAllText(tmp, created + "\n");
				File.Move(tmp, path);
				_guidKey = created;
				DebugConsole.Log($"[SharedUniverse] Created player key {PlayerKey.Abbreviate(created)} at {path}");
			}
			catch (System.Exception ex)
			{
				_guidKey = PlayerKey.NewGuidKey();
				DebugConsole.LogWarning($"[SharedUniverse] Could not persist the player key ({path ?? "no path"}): {ex.Message}. Using {PlayerKey.Abbreviate(_guidKey)} for this run only.");
			}

			return _guidKey;
		}

		private static string TryMigrateLegacyGuidKey(string targetPath)
		{
			try
			{
				string configDir = Path.GetDirectoryName(targetPath);
				string parentDir = string.IsNullOrEmpty(configDir) ? null : Path.GetDirectoryName(configDir);
				if (string.IsNullOrEmpty(parentDir))
					return null;

				string legacyPath = Path.Combine(parentDir, LegacyStaticId, FileName);
				if (string.Equals(legacyPath, targetPath, System.StringComparison.OrdinalIgnoreCase) || !File.Exists(legacyPath))
					return null;

				if (!PlayerKey.TryNormalize(File.ReadAllText(legacyPath), out string stored)
					|| !stored.StartsWith(PlayerKey.GuidScheme, System.StringComparison.Ordinal))
				{
					DebugConsole.LogWarning($"[SharedUniverse] Legacy key file {legacyPath} does not hold a guid key; skipping migration.");
					return null;
				}

				string dir = Path.GetDirectoryName(targetPath);
				if (!string.IsNullOrEmpty(dir))
					Directory.CreateDirectory(dir);
				string tmp = targetPath + ".tmp";
				File.WriteAllText(tmp, stored + "\n");
				File.Move(tmp, targetPath);
				DebugConsole.Log($"[SharedUniverse] Migrated legacy player key {PlayerKey.Abbreviate(stored)} from {legacyPath} to {targetPath}");
				return stored;
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[SharedUniverse] Could not migrate legacy player key to {targetPath}: {ex.Message}");
				return null;
			}
		}
	}
}
