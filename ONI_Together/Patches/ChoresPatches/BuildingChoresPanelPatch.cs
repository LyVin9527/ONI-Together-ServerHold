using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using Shared.Sync;
using System.Collections.Generic;
using UnityEngine;
using ChoreText = STRINGS.UI.DETAILTABS.BUILDING_CHORES;
using RowText = STRINGS.DUPLICANTS.CHORES.PRECONDITIONS;

namespace ONI_Together.Patches.Chores
{
    internal static class BuildingChoresPanelPatch
    {
        [HarmonyPatch(typeof(BuildingChoresPanel), "RefreshDetails")]
        internal static class Refresh
        {
            private static bool Prefix(BuildingChoresPanel __instance)
            {
                if (!MultiplayerSession.IsClient) return true;
                if (!__instance.isActiveAndEnabled) return false;

                var target = __instance.selectedTarget;
                int id = target == null ? 0 : target.GetExistingNetIdentity()?.NetId ?? 0;
                BuildingErrandsClient.Select(id);
                var view = __instance.gameObject.AddOrGet<BuildingErrandsView>();
                view.Show(__instance, BuildingErrandsClient.Entries);
                return false;
            }
        }

        // DetailTabHeader sets the old target to null on a tab change. TargetPanel also calls
        // OnDeselectTarget on destruction. Closing the whole DetailsScreen may just disable it.
        [HarmonyPatch(typeof(BuildingChoresPanel), nameof(BuildingChoresPanel.OnDeselectTarget))]
        internal static class Deselect
        {
            private static void Prefix() => BuildingErrandsClient.Close();
        }

        [HarmonyPatch(typeof(DetailsScreen), "OnShow", new[] { typeof(bool) })]
        internal static class HideDetails
        {
            private static void Prefix(bool show)
            {
                if (!show) BuildingErrandsClient.Close();
            }
        }

        [HarmonyPatch(typeof(BuildingChoresPanelDupeRow), "OnClick")]
        internal static class Focus
        {
            private static bool Prefix(BuildingChoresPanelDupeRow __instance)
            {
                if (!MultiplayerSession.IsClient) return true;
                var view = __instance.GetComponentInParent<BuildingErrandsView>();
                if (view != null) view.Focus(__instance);
                return false;
            }
        }
    }

    // Scene-owned bindings, not static references to pooled Unity objects. Do not replace the
    // prefab's onClick delegate: the same UI can later be used outside a client session.
    internal sealed class BuildingErrandsView : MonoBehaviour
    {
        private readonly Dictionary<BuildingChoresPanelDupeRow, BuildingErrandRow> _bindings = new();
        private List<BuildingErrand> _shown;
        private bool _initialized;

        private void OnDisable()
        {
            _bindings.Clear();
            _shown = null;
            _initialized = false;
            BuildingErrandsClient.Close();
        }

        internal void Focus(BuildingChoresPanelDupeRow row)
        {
            if (!_bindings.TryGetValue(row, out var data)) return;
            if (data.WorkerId != 0 && NetworkIdentityRegistry.Exists(data.WorkerId) &&
                NetworkIdentityRegistry.TryGetGameObject(data.WorkerId, out var worker))
                GameUtil.FocusCamera(worker.transform.GetPosition() + Vector3.up);
            else if (Grid.IsValidCell(data.FocusCell))
                GameUtil.FocusCamera(data.FocusCell);
        }

        internal void Show(BuildingChoresPanel panel, List<BuildingErrand> entries)
        {
            if (_initialized && _shown == entries) return;
            _bindings.Clear();
            panel.activeChoreEntries = panel.activeDupeEntries = 0;
            if (entries != null)
            {
                var parent = panel.choreGroup.GetReference<RectTransform>("EntriesContainer");
                foreach (var entry in entries)
                {
                    var type = Db.Get().ChoreTypes.TryGet(entry.TypeId);
                    if (type == null) continue;
                    // Reuse U60's header pool and local group names, icons and tooltips.
                    var header = panel.GetChoreEntry(entry.Label, type, parent);
                    var rows = header.GetReference<RectTransform>("DupeContainer");
                    foreach (var data in entry.Rows)
                        ShowRow(panel, rows, data);
                }
            }

            for (int i = panel.activeDupeEntries; i < panel.dupeEntries.Count; i++)
                panel.dupeEntries[i].gameObject.SetActive(false);
            for (int i = panel.activeChoreEntries; i < panel.choreEntries.Count; i++)
                panel.choreEntries[i].gameObject.SetActive(false);
            panel.activeChoreEntries = panel.activeDupeEntries = 0;
            _shown = entries;
            _initialized = true;
        }

        private void ShowRow(BuildingChoresPanel panel, RectTransform parent, BuildingErrandRow data)
        {
            int index = panel.activeDupeEntries++;
            BuildingChoresPanelDupeRow row;
            if (index == panel.dupeEntries.Count)
            {
                row = Util.KInstantiateUI<BuildingChoresPanelDupeRow>(panel.dupePrefab.gameObject, parent.gameObject);
                panel.dupeEntries.Add(row);
            }
            else
            {
                row = panel.dupeEntries[index];
                row.transform.SetParent(parent);
                row.transform.SetAsLastSibling();
            }
            _bindings[row] = data;
            if (data.Rank == int.MaxValue)
                row.label.text = RowText.FAILURE_ROW.Replace("{Duplicant}", data.Name).Replace("{Reason}", data.Reason);
            else
            {
                string rank = data.Current ? RowText.CURRENT_ERRAND.text : string.Format(RowText.RANK_FORMAT.text, data.Rank);
                row.label.text = RowText.SUCCESS_ROW.Replace("{Duplicant}", data.Name).Replace("{Rank}", rank);
            }
            row.icon.sprite = JobsTableScreen.priorityInfo[data.Priority].sprite;
            row.toolTip.toolTip = Tooltip(data);
            row.gameObject.SetActive(true);
        }

        private static string Tooltip(BuildingErrandRow data)
        {
            if (data.Rank == int.MaxValue)
                return ChoreText.DUPE_TOOLTIP_FAILED.Replace("{Name}", data.Name).Replace("{Errand}", data.Errand)
                    .Replace("{FailedPrecondition}", data.Reason);

            var type = Db.Get().ChoreTypes.TryGet(data.ContextType);
            string groups = type == null ? "" : GameUtil.ChoreGroupsForChoreType(type) ?? "";
            string best = global::STRINGS.UI.UISIDESCREENS.MINIONTODOSIDESCREEN.TOOLTIP_NA.text;
            if (type != null && data.BestGroup >= 0 && data.BestGroup < type.groups.Length)
                best = type.groups[data.BestGroup].Name;
            float typePriority = data.TypePriority / 10000f;
            float total = data.Personal * 10f + data.BuildingPriority + typePriority;
            string description = data.Current ? ChoreText.DUPE_TOOLTIP_DESC_ACTIVE.text : ChoreText.DUPE_TOOLTIP_DESC_INACTIVE.text;
            return ChoreText.DUPE_TOOLTIP_SUCCEEDED.Replace("{Description}", description)
                .Replace("{Name}", data.Name).Replace("{Errand}", data.Errand).Replace("{Rank}", data.Rank.ToString())
                .Replace("{Groups}", groups).Replace("{BestGroup}", best)
                .Replace("{PersonalPriority}", JobsTableScreen.priorityInfo[data.Personal].name.text)
                .Replace("{PersonalPriorityValue}", (data.Personal * 10).ToString())
                .Replace("{Building}", data.Building).Replace("{BuildingPriority}", data.BuildingPriority.ToString())
                .Replace("{TypePriority}", typePriority.ToString()).Replace("{TotalPriority}", total.ToString());
        }
    }
}
