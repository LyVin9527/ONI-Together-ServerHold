#nullable enable

namespace Shared.SharedUniverse
{
    /// <summary>
    /// A host and a client can run different updates of the game (Steam updates the player, nobody the server). The handshake does
    /// not know the build, but the save the client gets does.
    /// </summary>
    public static class GameBuildNotice
    {
        /// <summary>What the client is told; null when the builds are the same or one of them is unknown (0).</summary>
        public static string? Compare(int hostBuild, int clientBuild)
        {
            if (hostBuild <= 0 || clientBuild <= 0 || hostBuild == clientBuild)
                return null;
            return $"主机的游戏版本是 {hostBuild}，你的是 {clientBuild}。可以继续玩，但两边的行为可能有细微差别；请尽快让主机和所有玩家更新到同一个版本。";
        }
    }
}
