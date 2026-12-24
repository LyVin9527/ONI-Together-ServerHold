using Shared.Profiling;
using Shared.Sync;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Networking
{
	internal enum RemoteProgressKind
	{
		WorkablePercent = 0,
		ComplexFabricatorOrder = 1
	}

	internal static class RemoteProgressRegistry
	{
		private static readonly Dictionary<RemoteProgressKey, List<(Workable Target, RemoteProgressSample Sample)>> _states = new();

		private static bool IsGloballyPaused()
		{
			return Time.timeScale <= 0.0001f || (SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused);
		}

		public static void SetProgress(int netId, RemoteProgressKind kind, float percentComplete, bool showProgressBar, float workTimeRemaining, float workTimeTotal, Workable target = null)
		{
			using var _ = Profiler.Scope();

			var key = new RemoteProgressKey(netId, (int)kind);

			if (!_states.TryGetValue(key, out var entries))
				_states[key] = entries = new();
			int index = Find(entries, target);
			var sample = RemoteProgressInterpolator.RecordSample(
				index >= 0, index < 0 ? default : entries[index].Sample, Time.time,
				percentComplete, showProgressBar, workTimeRemaining, workTimeTotal);
			if (index < 0)
				entries.Add((target, sample));
			else
				entries[index] = (target, sample);
		}

		// One building can have several independent workable bars. A null target is the fabricator order.
		private static int Find(List<(Workable Target, RemoteProgressSample Sample)> entries, Workable target)
		{
			for (int i = 0; i < entries.Count; i++)
				if (ReferenceEquals(entries[i].Target, target)) return i;
			return -1;
		}

		private static bool TryGetState(int netId, RemoteProgressKind kind, out RemoteProgressSample state, bool isTargetWorldPaused, Workable target)
		{
			using var _ = Profiler.Scope();

			var key = new RemoteProgressKey(netId, (int)kind);

			state = default;
			if (!_states.TryGetValue(key, out var entries)) return false;
			int index = Find(entries, target);
			if (index < 0) return false;
			state = entries[index].Sample;
			if (!RemoteProgressInterpolator.IsExpired(in state, Time.time, IsGloballyPaused(), isTargetWorldPaused))
				return true;

			entries.RemoveAt(index);
			if (entries.Count == 0) _states.Remove(key);
			HideTarget(netId, kind, target);
			state = default;
			return false;
		}

		public static bool TryGetPercent(int netId, RemoteProgressKind kind, out float percentComplete, bool isTargetWorldPaused = false, Workable target = null)
		{
			using var _ = Profiler.Scope();

			bool globalPaused = IsGloballyPaused();
			if (TryGetState(netId, kind, out var state, isTargetWorldPaused, target))
			{
				percentComplete = RemoteProgressInterpolator.EvaluatePercent(in state, Time.time, globalPaused, isTargetWorldPaused);
				return true;
			}

			percentComplete = 0f;
			return false;
		}

		public static void ClearWorkable(int netId, Workable target)
		{
			var key = new RemoteProgressKey(netId, (int)RemoteProgressKind.WorkablePercent);
			if (!_states.TryGetValue(key, out var entries)) return;
			int index = Find(entries, target);
			if (index >= 0) entries.RemoveAt(index);
			if (entries.Count == 0) _states.Remove(key);
		}

		public static void Clear(int netId, RemoteProgressKind? kind = null, bool hideTarget = true)
		{
			using var _ = Profiler.Scope();

			if (kind.HasValue)
			{
				ClearEntry(netId, kind.Value, hideTarget);
				return;
			}

			ClearEntry(netId, RemoteProgressKind.WorkablePercent, hideTarget);
			ClearEntry(netId, RemoteProgressKind.ComplexFabricatorOrder, hideTarget);
		}

		public static void ClearAll()
		{
			using var _ = Profiler.Scope();

			_states.Clear();
		}

		private static void ClearEntry(int netId, RemoteProgressKind kind, bool hideTarget)
		{
			using var _ = Profiler.Scope();

			var key = new RemoteProgressKey(netId, (int)kind);

			if (!_states.TryGetValue(key, out var entries)) return;
			_states.Remove(key);
			if (hideTarget)
				foreach (var entry in entries)
					HideTarget(netId, kind, entry.Target);
		}

		private static void HideTarget(int netId, RemoteProgressKind kind, Workable target)
		{
			if (kind == RemoteProgressKind.WorkablePercent)
			{
				if (target != null && !target.IsNullOrDestroyed())
					target.ShowProgressBar(false);
			}
			else if (NetworkIdentityRegistry.TryGetComponent<ComplexFabricator>(netId, out var fabricator)
				&& fabricator != null && !fabricator.IsNullOrDestroyed())
				fabricator.ShowProgressBar(false);
		}
	}
}
