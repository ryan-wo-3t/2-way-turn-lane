using System;
using System.Collections.Generic;

namespace Twtl.Core
{
    public enum EntryAction { Wait, Replan, ReacquireLane }

    // Track only occupied junction entries with no verified exit. A valid route,
    // even one waiting in a queue, breaks the sequence on the next step.
    public sealed class JunctionEntryWait<T> where T : struct, IEquatable<T>
    {
        public const int ReplanSteps = 64;
        public const int RecoverySteps = 240;

        private struct Wait
        {
            public int Steps;
            public int Stopped;
            public bool Requested;
            public bool Recovered;
        }

        private Dictionary<(T, T), Wait> previous = new();
        private Dictionary<(T, T), Wait> current = new();

        public void BeginStep(Func<T, T, bool>? awaitingRoute = null)
        {
            (previous, current) = (current, previous);
            current.Clear();
            // CS2 empties navigation during a replan. Keep the request history
            // while the vehicle remains on that entry, but restart the stop timer.
            if (awaitingRoute == null) return;
            foreach (var pair in previous)
            {
                var (vehicle, entry) = pair.Key;
                var wait = pair.Value;
                if (!wait.Requested || !awaitingRoute(vehicle, entry)) continue;
                wait.Stopped = 0;
                current.Add(pair.Key, wait);
            }
        }

        public void Clear()
        {
            previous.Clear();
            current.Clear();
        }

        public EntryAction Record(T vehicle, T entry, bool stopped, bool ready, bool wrongWay)
        {
            var key = (vehicle, entry);
            if (current.ContainsKey(key)) return EntryAction.Wait;
            previous.TryGetValue(key, out Wait wait);
            wait.Steps = Math.Min(ReplanSteps, wait.Steps + 1);
            wait.Stopped = stopped ? Math.Min(RecoverySteps, wait.Stopped + 1) : 0;
            var action = EntryAction.Wait;
            if (ready && !wait.Requested && (wrongWay || wait.Steps == ReplanSteps))
            {
                wait.Requested = true;
                wait.Stopped = 0;
                action = EntryAction.Replan;
            }
            else if (ready && wait.Requested && !wait.Recovered && wait.Stopped == RecoverySteps)
            {
                wait.Recovered = true;
                action = EntryAction.ReacquireLane;
            }
            current[key] = wait;
            return action;
        }
    }
}
