using System;
using HarmonyLib;
using Klei.CustomSettings;
using ONI_Together.DebugTools;
using ONI_Together.Misc.World;
using ONI_Together.Networking;
using ONI_Together.Networking.Transport.Steamworks;
using ProcGenGame;
using Shared.Profiling;

namespace ONI_Together.Patches.World
{
	[HarmonyPatch]
	public static class SaveLoaderPatch
	{
		/// <summary>What SaveLoader.OnSpawn started with: the save it was asked for (it clears the path on a failure) and the host flag.</summary>
		public struct LoadAttempt
		{
			public string SavePath;
			public bool WillHost;
		}

		// The running SaveLoader.OnSpawn's attempt, for the worldgen fallback it calls inside.
		private static LoadAttempt _attempt;

		[HarmonyPrefix]
		[HarmonyPatch(typeof(SaveLoader), nameof(SaveLoader.OnSpawn))]
		public static void Prefix_OnSpawn(out LoadAttempt __state)
		{
			__state = new LoadAttempt
			{
				SavePath = SaveLoader.GetActiveSaveFilePath(),
				WillHost = MultiplayerSession.ShouldHostAfterLoad,
			};
			_attempt = __state;
			SimCellOccupierPropertyBarrier.BeginLoad(__state.WillHost || ONI_Together.ServerMode.DedicatedServerConfig.IsDedicatedProcess);
		}

		[HarmonyPrefix]
		[HarmonyPatch(typeof(SaveLoader), nameof(SaveLoader.LoadFromWorldGen))]
		public static bool Prefix_LoadFromWorldGen(SaveLoader __instance, ref bool __result)
		{
			using var _ = Profiler.Scope();

			// A save received from the host failed to load. Do not fall back to the
			// leftover WorldGenDataSave.worldgen; it is unrelated/stale, and Klei's
			// fallback NREs because CustomGameSettings.LoadClusters() never ran.
			// Returning false lets SaveLoader.OnSpawn take its normal failure path.
			if (SaveHelper.IsLoadingMultiplayerSave)
			{
				__result = false;
				DebugConsole.LogError("[Multiplayer] Host save failed to load; skipping worldgen fallback.");
				SaveHelper.QueueLoadError(ONI_Together.STRINGS.UI.MP_OVERLAY.CLIENT.SAVE_LOAD_FAILED);
				return false;
			}

			// The same for a host or dedicated server whose save is damaged: it must not open an unrelated leftover map to its
			// players. OnSpawn goes back to the main menu and HostLoadRecovery loads the colony's next usable save.
			// Not saveFileCorrupt: that stays false when the file could not even be opened (in use, read-only, gone). A new
			// game clears the active path before it generates its world (WorldGenScreen), so a path here means a save.
			if (Shared.SharedUniverse.SaveLoadRecoveryRules.ShouldBlockWorldGenFallback(
				saveWasRequested: !string.IsNullOrEmpty(_attempt.SavePath),
				loadFailed: !__instance.loadedFromSave,
				isClientLoad: false,
				willHost: _attempt.WillHost,
				isDedicated: ONI_Together.ServerMode.DedicatedServerConfig.IsDedicatedProcess))
			{
				__result = false;
				DebugConsole.LogError($"[Multiplayer] '{_attempt.SavePath}' failed to load; skipping the worldgen fallback.");
				return false;
			}

			// Defense in depth for non-multiplayer loads: ClusterLayout.levels is only
			// populated by LoadClusters(), and LoadFromWorldGen calls GetCurrentClusterLayout().
			try
			{
				var levels = CustomGameSettingConfigs.ClusterLayout?.GetLevels();
				if (levels == null || levels.Count == 0)
				{
					WorldGen.LoadSettings();
					CustomGameSettings.Instance?.LoadClusters();
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[Multiplayer] Could not pre-load cluster settings: {ex.Message}");
			}

			return true;
		}

		[HarmonyPostfix]
		[HarmonyPatch(typeof(SaveLoader), nameof(SaveLoader.LoadFromWorldGen))]
		public static void Postfix_LoadFromWorldGen(bool __result)
		{
			using var _ = Profiler.Scope();

			if (__result && ONI_Together.ServerMode.DedicatedServerConfig.IsDedicatedProcess)
				ONI_Together.ServerMode.DedicatedServerConfig.MarkNewGamePending();

			if (__result)
				TryCreateLobbyAfterLoad("[Multiplayer] Lobby created after new world gen.");

		}

		[HarmonyPostfix]
		[HarmonyPatch(typeof(SaveLoader), nameof(SaveLoader.OnSpawn))]
		public static void Postfix_OnSpawn(SaveLoader __instance, LoadAttempt __state)
		{
			using var _ = Profiler.Scope();

			bool failed = !string.IsNullOrEmpty(__state.SavePath) && !__instance.loadedFromSave;
			if (!failed)
			{
				ONI_Together.ServerMode.HostLoadRecovery.OnLoaded(__state.SavePath, __state.WillHost);
			}
			else if (!SaveHelper.IsLoadingMultiplayerSave
				&& (__state.WillHost || ONI_Together.ServerMode.DedicatedServerConfig.IsDedicatedProcess))
			{
				ONI_Together.ServerMode.HostLoadRecovery.OnLoadFailed(__state.SavePath, __state.WillHost);
			}

			SaveHelper.ClearMultiplayerSaveLoad();
			ONI_Together.ServerMode.QuickCheckpointService.OnWorldSpawned(loaded: !failed);
		}

        [HarmonyPostfix]
        [HarmonyPatch(typeof(SaveLoader),
					  nameof(SaveLoader.Load),
					  new Type[] { typeof(IReader) })]
        public static void Postfix(IReader reader, ref bool __result)
        {
	        using var _ = Profiler.Scope();

            // __result == true means the save loaded successfully
            if (!__result)
                return;

            OnSaveLoaded();
        }

        private static void OnSaveLoaded()
        {
	        using var _ = Profiler.Scope();

            TryCreateLobbyAfterLoad("[Multiplayer] Lobby created after world load.");
            if (MultiplayerSession.InActiveSession)
            {
				//SpeedControlScreen.Instance?.Unpause(true); // Force pause the game
			}
            //ReadyManager.SendReadyStatusPacket(Networking.States.ClientReadyState.Ready);

        }

        private static void TryCreateLobbyAfterLoad(string logMessage)
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.ShouldHostAfterLoad)
			{
				MultiplayerSession.ShouldHostAfterLoad = false;

				// On Dedicated Server cold boot, hold simulation paused immediately so zero ticks leak
				// on claimed homes during NetworkConfig.StartServer()'s 0.5s startup delay.
				if (ONI_Together.ServerMode.DedicatedServerConfig.IsDedicatedProcess
					&& !ONI_Together.SharedUniverse.WorldTimelineService.IsHotReloadTransition
					&& SpeedControlScreen.Instance != null
					&& !SpeedControlScreen.Instance.IsPaused)
				{
					using (ONI_Together.ServerMode.DedicatedPauseGuard.AuthorizedScope())
						SpeedControlScreen.Instance.Pause(false);
				}

				NetworkConfig.StartServer();
			}
		}
	}
}

