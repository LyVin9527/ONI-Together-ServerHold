#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    /// <summary>A rocket interior in flight and who owns the planet at each end of its trip (null: nobody, or no planet there).</summary>
    public readonly struct FlyingInterior
    {
        public readonly int WorldId;
        public readonly string? FromOwner;
        public readonly string? ToOwner;

        public FlyingInterior(int worldId, string? fromOwner, string? toOwner)
        {
            WorldId = worldId;
            FromOwner = string.IsNullOrEmpty(fromOwner) ? null : fromOwner;
            ToOwner = string.IsNullOrEmpty(toOwner) ? null : toOwner;
        }

        public bool HasOwner => FromOwner != null || ToOwner != null;
    }

    /// <summary>
    /// A docked rocket interior stands still with the planet it is on. In flight it is on no planet, so it is tied to the
    /// owners of the planet it left and the one it flies to: otherwise the crew of an offline player keeps breathing and
    /// eating while the rocket waits above a frozen planet it may not land on.
    /// </summary>
    public static class FlyingInteriorRules
    {
        /// <summary>
        /// The interiors that are frozen together with the planets of a player who just left: every rocket on its way to
        /// one of them, and every rocket that came from one unless it flies to another player who is still here (it can land there).
        /// </summary>
        public static List<int> FreezeWith(string? leaver, IEnumerable<FlyingInterior>? flying, Func<string, bool> isOnline)
        {
            var result = new List<int>();
            if (string.IsNullOrEmpty(leaver) || flying == null)
                return result;
            foreach (var interior in flying)
            {
                bool bound = Same(interior.ToOwner, leaver);
                bool left = Same(interior.FromOwner, leaver) && (interior.ToOwner == null || !isOnline(interior.ToOwner));
                if (bound || left)
                    result.Add(interior.WorldId);
            }
            return result;
        }

        /// <summary>
        /// The player who owns a flying rocket interior: the owner of the planet it launched from,
        /// or the owner of its destination planet when launched from an unclaimed asteroid.
        /// </summary>
        public static string? OwnerOf(FlyingInterior interior) => interior.FromOwner ?? interior.ToOwner;

        /// <summary>
        /// The flying rocket interiors that pause together when <paramref name="owner"/> manually pauses their planet.
        /// </summary>
        public static List<int> PauseWith(string? owner, IEnumerable<FlyingInterior>? flying)
        {
            var result = new List<int>();
            if (string.IsNullOrEmpty(owner) || flying == null)
                return result;
            foreach (var interior in flying)
            {
                if (Same(OwnerOf(interior), owner))
                    result.Add(interior.WorldId);
            }
            return result;
        }

        /// <summary>
        /// The interiors that run again when a planet of this player does. One between planets nobody owns is always among them:
        /// it was given another destination, or a planet was given up, while it was frozen, and no owner would wake it any more.
        /// </summary>
        public static List<int> ResumeWith(string? owner, IEnumerable<FlyingInterior>? flying)
        {
            var result = new List<int>();
            if (string.IsNullOrEmpty(owner) || flying == null)
                return result;
            foreach (var interior in flying)
            {
                if (!interior.HasOwner || Same(interior.FromOwner, owner) || Same(interior.ToOwner, owner))
                    result.Add(interior.WorldId);
            }
            return result;
        }

        private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);
    }
}
