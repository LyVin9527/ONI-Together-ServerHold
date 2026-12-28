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

        public readonly string? OriginOwner;

        public FlyingInterior(int worldId, string? fromOwner, string? toOwner, string? originOwner = null)
        {
            WorldId = worldId;
            OriginOwner = string.IsNullOrEmpty(originOwner) ? null : originOwner;
            FromOwner = string.IsNullOrEmpty(fromOwner) ? null : fromOwner;
            ToOwner = string.IsNullOrEmpty(toOwner) ? null : toOwner;
        }

        public bool HasOwner => FlyingInteriorRules.OwnerOf(this) != null;
    }

    public static class FlyingInteriorRules
    {
        // U60 appends each new departure planet once. Never sort or dereference the pad Ref.
        public static int Origin(IEnumerable<int>? launchWorlds, int fallback = -1)
        {
            if (launchWorlds != null)
                foreach (int world in launchWorlds) return world;
            return fallback;
        }

        /// <summary>
        /// RocketClusterDestinationSelector.m_prevDestination defaults to AxialI(0,0) (the start world w0 hex!)
        /// before a rocket has ever launched. Only treat PreviousDestination as a real departure hex if the
        /// rocket has launched at least once (preferredLaunchPad non-empty, previous pad ref present, or non-zero hex).
        /// </summary>
        public static bool HasValidPreviousDestination(int launchWorldCount, bool hasPreviousPad, int prevDestR, int prevDestQ) =>
            launchWorldCount > 0 || hasPreviousPad || prevDestR != 0 || prevDestQ != 0;

        /// <summary>
        /// User Decision B5: unmanned (RoboPilotModule) crafts in space follow their owner's pause/freeze/resume.
        /// If the craft's origin planet is owned, bind directly to that planet; otherwise (launched from or released
        /// secondary/unclaimed asteroid while returning to an owned world) fall back to the resolved owner's home world.
        /// </summary>
        public static int ResolveUnmannedCraftPauseWorld(
            int originWorldId,
            string? originOwner,
            string? rocketOwner,
            int ownerHomeWorldId)
        {
            if (originWorldId >= 0 && !string.IsNullOrEmpty(originOwner))
                return originWorldId;
            if (!string.IsNullOrEmpty(rocketOwner) && ownerHomeWorldId >= 0)
                return ownerHomeWorldId;
            return originWorldId;
        }

        /// <summary>
        /// Validates release permission, wakes/resumes associated paused flying interiors BEFORE removing the secondary
        /// claim (so RocketOwner still resolves the releasing owner), and then removes the claim.
        /// </summary>
        public static bool ExecuteSecondaryRelease(
            SecondaryWorldClaims claims,
            string? requesterRawKey,
            int worldId,
            bool isHost,
            Func<IEnumerable<FlyingInterior>>? collectFlying,
            Action<int>? resumeInterior,
            out string? previousOwner,
            out List<int> resumedInteriors)
        {
            resumedInteriors = new List<int>();
            if (!claims.CanRelease(requesterRawKey, worldId, isHost, out previousOwner))
                return false;
            if (collectFlying != null && !string.IsNullOrEmpty(previousOwner))
            {
                resumedInteriors = ResumeWith(previousOwner, collectFlying());
                if (resumeInterior != null)
                {
                    for (int i = 0; i < resumedInteriors.Count; i++)
                        resumeInterior(resumedInteriors[i]);
                }
            }
            return claims.Release(requesterRawKey, worldId, isHost, out previousOwner);
        }

        public static List<int> FreezeWith(string? leaver, IEnumerable<FlyingInterior>? flying) => PauseWith(leaver, flying);

        public static string? OwnerOf(FlyingInterior interior) => interior.OriginOwner ?? interior.FromOwner ?? interior.ToOwner;

        /// <summary>Every rocket simulation tick is held while its interior world is frozen.</summary>
        public static bool ShouldRunRocketSimulation(bool interiorWorldPaused) => !interiorWorldPaused;

        /// <summary>Moves a Unity-time flight stamp past time spent frozen so the rocket resumes at the same visual phase.</summary>
        public static float ShiftFlightTimestamp(float timestamp, double pausedSeconds)
        {
            if (double.IsNaN(pausedSeconds) || double.IsInfinity(pausedSeconds) || pausedSeconds <= 0.0)
                return timestamp;

            double shifted = timestamp + pausedSeconds;
            if (shifted > float.MaxValue)
                return float.MaxValue;
            if (shifted < -float.MaxValue)
                return -float.MaxValue;
            return (float)shifted;
        }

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

        public static List<int> ResumeWith(string? owner, IEnumerable<FlyingInterior>? flying) => PauseWith(owner, flying);

        private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);
    }
}
