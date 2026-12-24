using Shared.Sync;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
    // One reader per watched target. Walk each consumer's snapshot once, not once per displayed chore.
    internal sealed class BuildingErrandReader
    {
        private readonly List<BuildingErrand> _entries = new();
        private readonly Dictionary<Chore, BuildingErrand> _byChore = new();
        private readonly List<FetchChore> _fetches = new();
        private readonly List<Chore.Precondition.Context> _failed = new();
        private readonly HashSet<Chore> _matched = new();

        internal byte[] Read(GameObject target)
        {
            try
            {
                var provider = GlobalChoreProvider.Instance;
                int world = target.GetMyParentWorldId();
                if (provider.choreWorldMap.TryGetValue(world, out var chores))
                    Collect(chores, target);
                if (provider.fetchMap.TryGetValue(world, out var fetches))
                    Collect(fetches, target);

                if (_entries.Count > 0)
                {
                    foreach (var dupe in global::Components.LiveMinionIdentities.Items)
                        if (dupe != null) AddWorker(dupe.gameObject);
                    foreach (var robot in global::Components.LiveRobotsIdentities.Items)
                        if (robot != null) AddWorker(robot.gameObject);
                    foreach (var entry in _entries) entry.Rows.Sort();
                }
                return BuildingErrands.Encode(_entries);
            }
            finally
            {
                _entries.Clear();
                _byChore.Clear();
                _fetches.Clear();
                _failed.Clear();
                _matched.Clear();
            }
        }

        private void Collect<T>(List<T> chores, GameObject target) where T : Chore
        {
            for (int i = 0; i < chores.Count && _entries.Count < BuildingErrands.MaxChores; i++)
            {
                Chore chore = chores[i];
                if (chore == null || chore.isNull || chore.gameObject != target ||
                    chore.choreType == null || _byChore.ContainsKey(chore)) continue;
                var entry = new BuildingErrand
                {
                    TypeId = chore.choreType.Id,
                    Label = GameUtil.GetChoreName(chore, null)
                };
                _entries.Add(entry);
                _byChore.Add(chore, entry);
                if (chore is FetchChore fetch) _fetches.Add(fetch);
            }
        }

        private void AddWorker(GameObject worker)
        {
            if (worker == null || !worker.TryGetComponent<ChoreConsumer>(out var consumer)) return;
            var snapshot = consumer.GetLastPreconditionSnapshot();
            if (snapshot == null) return;
            _matched.Clear();
            int rank = 0;
            // Vanilla appends succeeded to sorted failed, then visits the combined list backwards.
            Scan(consumer, snapshot.succeededContexts, ref rank);
            if (_matched.Count == _entries.Count || snapshot.failedContexts.Count == 0) return;
            var failed = snapshot.failedContexts;
            if (snapshot.doFailedContextsNeedSorting)
            {
                // Do not mutate the simulation's snapshot or its dirty bit for a remote UI.
                _failed.Clear();
                _failed.AddRange(failed);
                _failed.Sort();
                failed = _failed;
            }
            Scan(consumer, failed, ref rank);
        }

        private void Scan(ChoreConsumer consumer, List<Chore.Precondition.Context> contexts, ref int successes)
        {
            for (int i = contexts.Count - 1; i >= 0 && _matched.Count < _entries.Count; i--)
            {
                var context = contexts[i];
                var chore = context.chore;
                if (chore == null || (chore.driver != null && chore.driver != consumer.choreDriver)) continue;
                // Stale contexts can outlive the target or its precondition list.
                if (context.consumerState == null || (context.failedPreconditionId >= 0 &&
                    context.failedPreconditionId >= chore.GetPreconditions().Count)) continue;
                int rank = BuildingErrands.Rank(ref successes, context.IsPotentialSuccess());
                if (_byChore.ContainsKey(chore)) Match(chore, consumer, context, rank);
                if (chore is FetchAreaChore area && area.smi != null)
                    foreach (var fetch in _fetches)
                        if (!_matched.Contains(fetch) && area.smi.SameDestination(fetch))
                            Match(fetch, consumer, context, rank);
            }
        }

        private void Match(Chore listed, ChoreConsumer consumer, Chore.Precondition.Context context, int rank)
        {
            var chore = context.chore;
            if (chore.target == null || chore.isNull || chore.choreType == null || chore.gameObject == null ||
                (rank == int.MaxValue && context.failedPreconditionId < 0) || !_matched.Add(listed)) return;
            var worker = consumer.gameObject;
            int id = worker.GetExistingNetIdentity()?.NetId ?? 0;
            var row = new BuildingErrandRow
            {
                WorkerId = id,
                FocusCell = id == 0 ? Grid.PosToCell(worker) : -1,
                Name = consumer.GetProperName(),
                InstanceId = consumer.GetInstanceID(),
                Priority = consumer.GetPersonalPriority(listed.choreType),
                Rank = rank,
                Current = chore.driver == consumer.choreDriver,
                Errand = GameUtil.GetChoreName(chore, context.data)
            };
            if (rank == int.MaxValue)
            {
                var condition = chore.GetPreconditions()[context.failedPreconditionId].condition;
                row.Reason = BuildingErrands.FormatReason(condition.description,
                    chore.driver != null ? chore.driver.GetProperName() : "", chore.gameObject.GetProperName());
            }
            else
            {
                row.ContextType = chore.choreType.Id;
                row.Building = chore.gameObject.GetProperName();
                row.Personal = consumer.GetPersonalPriority(chore.choreType);
                row.BuildingPriority = chore.masterPriority.priority_value;
                row.TypePriority = context.priority;
                var groups = chore.choreType.groups;
                for (int i = 0; i < groups.Length; i++)
                    if (row.BestGroup < 0 || consumer.GetPersonalPriority(groups[i]) > consumer.GetPersonalPriority(groups[row.BestGroup]))
                        row.BestGroup = i;
            }
            _byChore[listed].Rows.Add(row);
        }
    }
}
