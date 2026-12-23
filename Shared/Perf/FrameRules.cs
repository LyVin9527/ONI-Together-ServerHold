#nullable enable
using System;

namespace Shared.Perf
{
    /// <summary>The preview of the building another player holds (PlayerBuildingVisualizer), once per frame and player.</summary>
    public static class CursorVisualRules
    {
        /// <summary>
        /// Whether what is shown can stay and only moves. A building has an object of its own, a tile only a sprite: asked for the
        /// object alone, a tile was thrown away and made anew in every frame, and its material and sprite were never freed.
        /// </summary>
        public static bool Keep(string? shownPrefabId, string? prefabId, bool hasBuilding, bool hasTile) =>
            !string.IsNullOrEmpty(prefabId) && string.Equals(shownPrefabId, prefabId, StringComparison.Ordinal) && (hasBuilding || hasTile);
    }

    /// <summary>Client whose cells only come from the host (native mirror): how much time its own physics gets in a frame.</summary>
    public static class NativeFrameRules
    {
        /// <summary>
        /// True: none. <paramref name="inSwapWork"/> are the steps of a live rollback inside one frame; the frames between them
        /// are ordinary ones, in which the other planets must not flow on by themselves either.
        /// </summary>
        public static bool Freeze(bool active, bool inSwapWork, float elapsedSeconds) => active && !inSwapWork && elapsedSeconds > 0f;
    }
}
