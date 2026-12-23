#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.Commands
{
    /// <summary>
    /// One player's commands on the host. A command is applied in one frame and judged in the next, and the ones behind it wait
    /// for that. Settings only change a value, so a run of them shares the two frames: "select all" in a storage filter is a
    /// command per tag, and one at a time they held everything the player did next back for seconds.
    /// </summary>
    public sealed class PacedCommandQueue<TCommand, TApplied>
    {
        public const int MaxSettingsPerFrame = 32;

        private readonly Queue<TCommand> _waiting = new Queue<TCommand>();
        private readonly List<TApplied> _judging = new List<TApplied>();
        private int _appliedFrame;

        /// <summary>Not applied yet, in the player's order.</summary>
        public IEnumerable<TCommand> Waiting => _waiting;
        /// <summary>Applied and to be judged in a later frame.</summary>
        public IReadOnlyList<TApplied> Judging => _judging;
        public int Count => _waiting.Count + _judging.Count;

        public void Enqueue(TCommand command) => _waiting.Enqueue(command);

        public void Tick(int frame, Func<TCommand, PlayerCommandKind> kindOf, Func<TCommand, TApplied> apply, Action<TApplied> judge)
        {
            if (_judging.Count > 0)
            {
                if (_appliedFrame >= frame)
                    return;
                JudgeApplied(judge);
            }
            _appliedFrame = frame;
            for (int left = NextBatch(kindOf); left > 0; left--)
                _judging.Add(apply(_waiting.Dequeue()));
        }

        /// <summary>
        /// Judges what is applied by now; outside of <see cref="Tick"/> when the player is gone, because the others still have to
        /// be told. One by one: when judging one fails, the others keep their turn.
        /// </summary>
        public void JudgeApplied(Action<TApplied> judge)
        {
            while (_judging.Count > 0)
            {
                var applied = _judging[0];
                _judging.RemoveAt(0);
                judge(applied);
            }
        }

        /// <summary>One command, or the settings that come before the next command of another kind.</summary>
        private int NextBatch(Func<TCommand, PlayerCommandKind> kindOf)
        {
            int settings = 0;
            foreach (var command in _waiting)
            {
                if (kindOf(command) != PlayerCommandKind.Setting)
                    return settings == 0 ? 1 : settings;
                if (++settings == MaxSettingsPerFrame)
                    break;
            }
            return settings;
        }
    }
}
