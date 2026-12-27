using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.Networking;
using Shared.Sync;

namespace ONI_Together.Patches.World
{
    /// <summary>Do not let native AddLiquid pick an unchecked neighbour of a door closing this frame.</summary>
    internal static class SimLiquidTargetGuard
    {
        private static readonly SimLiquidTargetRules Targets = new SimLiquidTargetRules(
            cell => Grid.IsValidCell(cell) ? (int)Grid.WorldIdx[cell] : -1,
            cell => Grid.Element[cell] == null || Grid.Element[cell].IsSolid,
            cell => (Grid.Properties[cell] & SimLiquidTargetRules.LiquidImpermeable) != 0,
            (cell, element) => Grid.Element[cell].id == SimHashes.Vacuum || Grid.Element[cell].idx == element);

        // Callback-bearing messages must still go through the original native operation.
        // Callback handles are level-local and must never be replayed into a new scene.
        private static readonly Queue<(int Cell, ushort Element, float Temperature, float Mass, byte Disease,
            int Count, bool Vertical, int Callback, bool Emission)> Deferred = new();

        internal static void ResetOnLevelLoad()
        {
            Targets.Clear();
            Deferred.Clear();
        }

        private static bool IsLiquid(ushort element) =>
            element < ElementLoader.elements.Count && ElementLoader.elements[element].IsLiquid;

        [HarmonyPatch(typeof(FallingWater), "AddToSim")]
        private static class FallingWater_AddToSim_Patch
        {
            private static bool Prefix(FallingWater __instance, ref int cell, int particleIdx)
            {
                if (!MultiplayerSession.IsHostInSession || !IsLiquid(__instance.particleProperties[particleIdx].elementIdx))
                    return true;

                var particle = __instance.physics[particleIdx];
                int resolved = Targets.ResolveBlockedLiquidCell(cell, Grid.WidthInCells);
                if (resolved >= 0 && Grid.WorldIdx[resolved] == particle.worldIdx)
                {
                    cell = resolved;
                    return true;
                }

                // UpdateParticles already integrated velocity and position. Keep the particle
                // at the impact, not below the obstacle or over the world boundary next tick.
                int impact = Grid.IsValidCell(cell) && Grid.WorldIdx[cell] == particle.worldIdx
                    ? cell : cell - Grid.WidthInCells;
                if (Grid.IsValidCell(impact) && Grid.WorldIdx[impact] == particle.worldIdx)
                {
                    particle.position = Grid.CellToPosCCC(impact, Grid.SceneLayer.TileMain);
                    particle.velocity = default;
                    __instance.physics[particleIdx] = particle;
                }
                return false;
            }
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.ModifyCell))]
        private static class ModifyCell_Patch
        {
            [HarmonyPriority(Priority.Last)]
            private static bool Prefix(ref int gameCell, ushort elementIdx, float temperature, float mass,
                byte disease_idx, int disease_count, SimMessages.ReplaceType replace_type,
                bool do_vertical_solid_displacement, int callbackIdx)
            {
                if (!MultiplayerSession.IsHostInSession || !Grid.IsValidCell(gameCell)) return true;
                if (replace_type != SimMessages.ReplaceType.None)
                {
                    Targets.Replace(gameCell, ElementLoader.elements[elementIdx].IsSolid, mass);
                    return true;
                }
                return Route(ref gameCell, elementIdx, temperature, mass, disease_idx, disease_count,
                    do_vertical_solid_displacement, callbackIdx, false);
            }
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.EmitMass))]
        private static class EmitMass_Patch
        {
            [HarmonyPriority(Priority.Last)]
            private static bool Prefix(ref int gameCell, ushort element_idx, float mass, float temperature,
                byte disease_idx, int disease_count, int callbackIdx) =>
                !MultiplayerSession.IsHostInSession || !Grid.IsValidCell(gameCell)
                || Route(ref gameCell, element_idx, temperature, mass, disease_idx, disease_count, false, callbackIdx, true);
        }

        private static bool Route(ref int cell, ushort element, float temperature, float mass, byte disease,
            int count, bool vertical, int callback, bool emission)
        {
            if (!(mass > 0f) || !IsLiquid(element)) return true;
            int target = Targets.ResolveAddition(cell, Grid.WidthInCells, element);
            if (target < 0)
            {
                // No caller to refund: hand the entire addition to the game's existing
                // saved particle lists. AddParticle would randomly split and offset it.
                var water = FallingWater.instance;
                if (callback == -1 && water != null)
                {
                    water.physics.Add(new FallingWater.ParticlePhysics(
                        Grid.CellToPosCCC(cell, Grid.SceneLayer.TileMain), default, 0, element, Grid.WorldIdx[cell]));
                    water.particleProperties.Add(new FallingWater.ParticleProperties(
                        element, mass, temperature, disease, count, false));
                    return false;
                }
                Deferred.Enqueue((cell, element, temperature, mass, disease, count, vertical, callback, emission));
                return false;
            }
            cell = target;
            return true;
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.Dig))]
        private static class Dig_Patch
        {
            private static void Prefix(int gameCell, bool backwall)
            {
                if (MultiplayerSession.IsHostInSession && !backwall) Targets.Dig(gameCell);
            }
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.SetCellProperties))]
        private static class SetCellProperties_Patch
        {
            [HarmonyPriority(Priority.First)]
            private static void Prefix(int gameCell, byte properties)
            {
                if (MultiplayerSession.IsHostInSession && Grid.IsValidCell(gameCell))
                    Targets.ChangeProperties(gameCell, properties, true);
            }
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.ClearCellProperties))]
        private static class ClearCellProperties_Patch
        {
            private static void Prefix(int gameCell, byte properties)
            {
                if (MultiplayerSession.IsHostInSession) Targets.ChangeProperties(gameCell, properties, false);
            }
        }

        [HarmonyPatch(typeof(Game), "UnsafeSim200ms")]
        private static class AfterSim_Patch
        {
            private static void Postfix(float dt)
            {
                if (!MultiplayerSession.IsHostInSession) return;
                Targets.AfterFrame();
                if (dt <= 0f) return;
                // One attempt per step. A still-blocked prefix appends to the tail.
                for (int left = Deferred.Count; left > 0; left--)
                {
                    var m = Deferred.Dequeue();
                    if (m.Emission)
                        SimMessages.EmitMass(m.Cell, m.Element, m.Mass, m.Temperature, m.Disease, m.Count, m.Callback);
                    else
                        SimMessages.ModifyCell(m.Cell, m.Element, m.Temperature, m.Mass, m.Disease, m.Count,
                            SimMessages.ReplaceType.None, m.Vertical, m.Callback);
                }
            }
        }
    }
}
