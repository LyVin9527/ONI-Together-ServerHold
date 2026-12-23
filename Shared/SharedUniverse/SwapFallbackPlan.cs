#nullable enable
using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    public enum SwapFallbackStep
    {
        /// <summary>A reload was accepted: it replaces the broken world.</summary>
        Done,
        /// <summary>Load the save spliced from the checkpoint and the state before the rollback (what the player asked for).</summary>
        LoadSplice,
        /// <summary>Load the save made right before the rollback (nothing rolled back, nothing lost).</summary>
        LoadPreReload,
        /// <summary>Nothing can be loaded: keep the world paused and unsaved and tell the players.</summary>
        HoldAndAlert,
    }

    /// <summary>
    /// What the host does after an in-place rollback failed with the planet already taken apart. That world must neither run
    /// on nor be saved, so every way out is tried in turn; each step is offered once.
    /// </summary>
    public static class SwapFallbackPlan
    {
        /// <param name="spliceOk">A spliced save exists and was not tried yet.</param>
        /// <param name="reloadAccepted">The last step's reload has started.</param>
        /// <param name="preReloadExists">The save from right before the rollback exists and was not tried yet.</param>
        public static SwapFallbackStep Next(bool spliceOk, bool reloadAccepted, bool preReloadExists)
        {
            if (reloadAccepted)
                return SwapFallbackStep.Done;
            if (spliceOk)
                return SwapFallbackStep.LoadSplice;
            return preReloadExists ? SwapFallbackStep.LoadPreReload : SwapFallbackStep.HoldAndAlert;
        }
    }

    /// <summary>
    /// "Do the same again to confirm": a request with consequences the player may not expect is refused once with an
    /// explanation; the same request within the window goes through. Needs no extra packet or dialog.
    /// </summary>
    public sealed class RepeatConfirmation
    {
        public const double DefaultWindowSeconds = 60.0;
        /// <summary>Nobody has read the explanation yet: the web panel sent its request again after a timeout.</summary>
        public const double MinReadSeconds = 2.0;

        private readonly Dictionary<string, double> _askedAt = new Dictionary<string, double>();
        private readonly double _window;

        public RepeatConfirmation(double windowSeconds = DefaultWindowSeconds)
        {
            _window = windowSeconds;
        }

        /// <summary>True: <paramref name="request"/> was explained within the window, go ahead (once). False: explain it now.</summary>
        public bool Confirm(string request, double nowSeconds)
        {
            if (_askedAt.TryGetValue(request, out double askedAt) && nowSeconds - askedAt >= MinReadSeconds && nowSeconds - askedAt <= _window)
            {
                _askedAt.Remove(request);
                return true;
            }
            _askedAt[request] = nowSeconds;
            return false;
        }

        public void Clear() => _askedAt.Clear();
    }
}
