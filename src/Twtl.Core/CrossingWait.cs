using System;
using System.Collections.Generic;

namespace Twtl.Core
{
    // Only count a continuous wait by the same ordered pair on the same route.
    // Swap the sparse tables each simulation step so a missed step cancels it.
    public sealed class CrossingWait<T> where T : struct, IEquatable<T>
    {
        private Dictionary<(T, T, T), int> previous = new Dictionary<(T, T, T), int>();
        private Dictionary<(T, T, T), int> current = new Dictionary<(T, T, T), int>();
        public const int MinimumSteps = 120;

        public void BeginStep()
        {
            var scratch = previous;
            previous = current;
            current = scratch;
            current.Clear();
        }

        public void Clear()
        {
            previous.Clear();
            current.Clear();
        }

        // A pending native path request can temporarily prevent a new one.
        // Retry only if the same pair remains stopped on the next step.
        public void Retry(T approaching, T crossing, T entry)
        {
            var key = (approaching, crossing, entry);
            if (current.TryGetValue(key, out int steps) && steps == MinimumSteps)
                current[key] = MinimumSteps - 1;
        }

        public bool Record(T approaching, T crossing, T entry, float approachSpeed, float crossingSpeed)
        {
            if (approaching.Equals(crossing) ||
                !(approachSpeed >= 0 && approachSpeed < .15f && crossingSpeed >= 0 && crossingSpeed < .15f))
                return false;
            var key = (approaching, crossing, entry);
            if (current.ContainsKey(key)) return false;
            previous.TryGetValue(key, out int steps);
            current[key] = Math.Min(steps + 1, MinimumSteps);
            return steps + 1 == MinimumSteps;
        }
    }
}
