#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Result of reconciling in-transit PodMail shipments across a single-world (or owner-cluster) rollback
    /// from <c>live</c> (T1) back to <c>hist</c> (T0) for <c>targetWorlds</c>.
    ///
    /// Covers all 5 cross-border transit states without blocking rollback or duplicating/losing goods:
    /// - Case A (in BOTH hist &amp; live, FromWorld in target): kept untouched in transit (e.g. receiver planet was offline/paused).
    /// - Case B (in live ONLY, FromWorld in target): sent after T0 and not yet delivered -> cancelled cleanly; target gets items back from hist.
    /// - Case C (in live, ToWorld in target, FromWorld outside): untouched in sender's transit storage -> kept in live PodMailState.
    /// - Case D (in hist ONLY, FromWorld in target): already delivered to receiver after T0 -> NOT restored in PodMailState, and its exact
    ///   historical ItemIds are returned in <see cref="HistTransitItemIdsToStrip"/> so target's Transit storage does not resurrect/duplicate them.
    /// - Case E (in hist ONLY, ToWorld in target): already delivered to target after T0 -> kept absent in live PodMailState (PodMailLedger soft-warns).
    /// </summary>
    public sealed class PodMailRollbackPlan
    {
        public MailSaveData MergedData { get; set; } = new MailSaveData();
        public HashSet<int> HistTransitItemIdsToStrip { get; } = new HashSet<int>();
        public List<int> PreservedOutgoingShipmentIds { get; } = new List<int>();
        public List<int> CancelledOutgoingShipmentIds { get; } = new List<int>();
        public List<int> StrippedDeliveredOutgoingShipmentIds { get; } = new List<int>();

        /// <summary>
        /// True whenever target world's own <c>PodMailbox.Transit</c> storage is involved (Cases A, B, or D).
        /// Callers should prefer cold full-save splice over LiveWorldSwap in that case so Transit storage and
        /// <c>PodMailState</c> restore atomically through Klei's load + <c>PodMailModel.Reconcile</c>.
        /// </summary>
        public bool TouchesSenderTransit =>
            PreservedOutgoingShipmentIds.Count > 0
            || CancelledOutgoingShipmentIds.Count > 0
            || StrippedDeliveredOutgoingShipmentIds.Count > 0;
    }

    public static class PodMailRollbackRules
    {
        public static PodMailRollbackPlan BuildPlan(
            MailSaveData? liveData,
            MailSaveData? histData,
            IEnumerable<int> targetWorldIds)
        {
            var targets = new HashSet<int>(targetWorldIds ?? Enumerable.Empty<int>());
            var liveModel = new PodMailModel();
            liveModel.Restore(liveData);
            var histModel = new PodMailModel();
            histModel.Restore(histData);

            var histById = new Dictionary<int, MailShipment>();
            foreach (var h in histModel.Shipments)
                histById[h.Id] = h;

            var liveIds = new HashSet<int>();
            foreach (var l in liveModel.Shipments)
                liveIds.Add(l.Id);

            var plan = new PodMailRollbackPlan();
            var merged = new MailSaveData
            {
                Version = Math.Max(
                    Math.Max(liveData?.Version ?? 0, histData?.Version ?? 0),
                    MailSaveData.CurrentVersion),
                NextId = Math.Max(liveModel.NextId, histModel.NextId),
            };

            // 1. Decide which live shipments survive the rollback.
            foreach (var s in liveModel.Shipments)
            {
                if (!targets.Contains(s.FromWorld))
                {
                    // Unrelated world OR Case C (incoming to target, still safely inside sender's Transit storage).
                    AppendShipment(merged, s, s.ItemIds);
                    continue;
                }

                if (histById.TryGetValue(s.Id, out var histMatch)
                    && histMatch.FromWorld == s.FromWorld
                    && histMatch.ToWorld == s.ToWorld)
                {
                    // Case A: same shipment was already in transit at T0 and is still in transit at T1.
                    // Use hist's item IDs (which match target's restored Transit storage 1:1) when non-empty.
                    var itemIds = histMatch.ItemIds.Count > 0 ? histMatch.ItemIds : s.ItemIds;
                    AppendShipment(merged, s, itemIds);
                    plan.PreservedOutgoingShipmentIds.Add(s.Id);
                }
                else
                {
                    // Case B: sent from target after T0 and not yet delivered -> cancel cleanly.
                    plan.CancelledOutgoingShipmentIds.Add(s.Id);
                }
            }

            // 2. Case D: shipments that were in target's Transit storage at T0 and have since been delivered before T1.
            // Strip their exact historical KPrefabIDs from target's restored Transit storage so they cannot resurrect as orphans.
            foreach (var h in histModel.Shipments)
            {
                if (!targets.Contains(h.FromWorld))
                    continue;
                if (liveIds.Contains(h.Id))
                    continue;
                plan.StrippedDeliveredOutgoingShipmentIds.Add(h.Id);
                for (int i = 0; i < h.ItemIds.Count; i++)
                {
                    if (h.ItemIds[i] != 0)
                        plan.HistTransitItemIdsToStrip.Add(h.ItemIds[i]);
                }
            }

            plan.MergedData = merged;
            return plan;
        }

        /// <summary>
        /// Pure authorization check for recalling/cancelling an undelivered outgoing shipment via <c>/mail cancel &lt;id&gt;</c>.
        /// Allowed for Host/OP or the owner of <paramref name="shipmentFromWorld"/>.
        /// </summary>
        public static bool CanCancelShipment(bool isHost, string? requesterKey, string? senderWorldOwnerKey, out string reason)
        {
            if (isHost)
            {
                reason = string.Empty;
                return true;
            }
            if (!string.IsNullOrEmpty(requesterKey)
                && !string.IsNullOrEmpty(senderWorldOwnerKey)
                && string.Equals(requesterKey, senderWorldOwnerKey, StringComparison.OrdinalIgnoreCase))
            {
                reason = string.Empty;
                return true;
            }
            reason = "只有寄件星球的主人或房主/管理员可以撤回在途邮包。";
            return false;
        }

        private static void AppendShipment(MailSaveData dst, MailShipment s, List<int> itemIds)
        {
            dst.Ids.Add(s.Id);
            dst.FromWorlds.Add(s.FromWorld);
            dst.ToWorlds.Add(s.ToWorld);
            dst.DispatchedAt.Add(s.DispatchedAt);
            dst.ArriveAt.Add(s.ArriveAt);
            dst.ItemCounts.Add(itemIds.Count);
            dst.ItemIds.AddRange(itemIds);
        }
    }
}
