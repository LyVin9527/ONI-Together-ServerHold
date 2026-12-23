using ONI_Together.DebugTools;
using ONI_Together.Networking.OxySync.Components;
using Shared.SharedUniverse;

namespace ONI_Together.Misc
{
	/// <summary>
	/// Constants of the game that runs. Written in the code by name they are those of the game the mod was built with: the
	/// compiler copies a constant into the mod, and a game update moves on without it (the action behind NumActions became the
	/// one of another key, and the web panel showed the build of the build host libraries).
	/// </summary>
	internal static class GameBuild
	{
		public static readonly Action NumActions = (Action)System.Enum.Parse(typeof(Action), "NumActions");

		/// <summary>The game's build number (KleiVersion); 0 when it cannot be read.</summary>
		public static readonly int ChangeList = ReadChangeList();

		private static string _notice;
		private static string _shown;

		private static int ReadChangeList()
		{
			try
			{
				return System.Convert.ToInt32(typeof(KleiVersion).GetField("ChangeList").GetRawConstantValue());
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[GameBuild] Reading the game's build number failed: {ex.Message}");
				return 0;
			}
		}

		/// <summary>Client: the save the host sent was written by this build.</summary>
		public static void NoteHostBuild(uint hostBuild)
		{
			_notice = GameBuildNotice.Compare((int)hostBuild, ChangeList);
			if (_notice != null)
				DebugConsole.LogWarning($"[GameBuild] The host runs game build {hostBuild}, this client {ChangeList}.");
		}

		/// <summary>Client: the world is loaded and the chat is there. Told once, not after every reload.</summary>
		public static void ShowNotice()
		{
			if (_notice != null && _notice != _shown)
				OxySyncChat.AddSystemMessage(_notice);
			_shown = _notice;
			_notice = null;
		}
	}
}
