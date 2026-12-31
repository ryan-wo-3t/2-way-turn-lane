using System;
using System.Collections.Generic;

namespace Twtl.Core
{
    // Follow queues from the center or a verified driveway departure.
    // Every member must still be waiting for the same driver on the same movement.
    public sealed class GridlockWatch<T> where T : struct, IEquatable<T>
    {
        public const int MaxVehicles = 32;
        public const int RequiredSamples = 32;
        public const int MergeSamples = 2 * RequiredSamples;

        private struct Wait
        {
            public T Blocker, Lane, Next, DepartureTarget, TurnBlocker;
            public int Samples;
            public bool Merge, Diverted;
        }

        private Dictionary<T, Wait> previous = new();
        private Dictionary<T, Wait> current = new();
        private readonly List<T> chain = new(MaxVehicles);

        public static bool NearTurn(float at, float branch, float length, float front) =>
            at >= 0 && branch >= at && branch < 1 && length > 0 && length < float.PositiveInfinity &&
            front > 0 && front < float.PositiveInfinity && (branch - at) * length <= front + 12f;

        // The junction itself is never storage. The whole vehicle must fit
        // on one side or the other, including the pathfinding lead-in.
        public static bool HasRoom(float at, float branch, float length, float front, float rear, float gap,
            float downstream = 0) =>
            NearTurn(at, branch, length, front) && rear > 0 && gap >= 0 &&
            downstream >= 0 && downstream < float.PositiveInfinity &&
            Math.Max((1f - branch) * length, downstream) >= front + rear + gap + 3f;

        // A stopped lane object's curve interval can shrink to a point.
        // Include the cab and all attached trailers at the merge station.
        public static bool CoversMerge(float offset, float front, float rear, float gap) =>
            front > 0 && rear > 0 && gap >= 0 && offset >= -front - gap && offset <= rear + gap;

        public void BeginSample()
        {
            (previous, current) = (current, previous);
            current.Clear();
        }

        public void Clear()
        {
            previous.Clear();
            current.Clear();
            chain.Clear();
        }

        public int SamplesFor(T vehicle) =>
            current.TryGetValue(vehicle, out var wait) ? wait.Samples : 0;

        // Give one stopped follower a chance to let the driveway out.
        // Both waits must already be established on the receiving lane.
        public bool CanLeaveGap(T departure, T lane)
        {
            return current.TryGetValue(departure, out var root) &&
                root.Samples >= RequiredSamples && root.DepartureTarget.Equals(lane) &&
                !lane.Equals(default) && current.TryGetValue(root.Blocker, out var first) &&
                first.Samples >= RequiredSamples && first.Lane.Equals(lane);
        }

        // A queued turner can also occupy the far side of the only exit.
        // Time that wait separately. Never inherit the upstream wait or
        // issue another request while the same driver is still stopped.
        public bool ReadyDownstream(T upstream, T driver, T blocker, T lane, T next)
        {
            return !driver.Equals(upstream) && !blocker.Equals(default) &&
                Stopped(driver, blocker, lane, next, turnBlocker: upstream) &&
                current[driver].Samples >= RequiredSamples && !current[driver].Diverted;
        }

        // A missing observation (including a moving driver) breaks the chain.
        public bool Stopped(T vehicle, T blocker, T lane, T next, bool merge = false,
            T departureTarget = default, T turnBlocker = default)
        {
            if (vehicle.Equals(blocker) || current.ContainsKey(vehicle)) return false;
            previous.TryGetValue(vehicle, out var wait);
            if (!wait.Lane.Equals(lane) || !wait.Next.Equals(next) ||
                !wait.Blocker.Equals(blocker) || wait.Merge != merge || !wait.DepartureTarget.Equals(departureTarget) ||
                !wait.TurnBlocker.Equals(turnBlocker))
                wait = new Wait { Lane = lane, Next = next, Blocker = blocker, Merge = merge,
                    DepartureTarget = departureTarget, TurnBlocker = turnBlocker };
            wait.Samples = Math.Min(MergeSamples, wait.Samples + 1);
            current.Add(vehicle, wait);
            return true;
        }

        public bool TryResolve(T rootVehicle, Func<T, bool> tryDivert, Func<T, T, bool>? follows = null)
        {
            if (!current.TryGetValue(rootVehicle, out var root) || root.Diverted ||
                root.Samples < RequiredSamples) return false;
            chain.Clear();
            T vehicle = rootVehicle;
            do
            {
                if (chain.Count == MaxVehicles || !current.TryGetValue(vehicle, out var wait) ||
                    wait.Samples < RequiredSamples || wait.Diverted || chain.Contains(vehicle))
                    return root.Samples >= MergeSamples && TryReleaseMerge(root, tryDivert, follows);
                chain.Add(vehicle);
                vehicle = wait.Blocker;
            } while (!vehicle.Equals(rootVehicle));

            // Leave the root on its planned turn. Try its immediate blocker first.
            for (int i = 1; i < chain.Count; i++)
            {
                if (!tryDivert(chain[i])) continue;
                MarkReleased(chain[i]);
                return true;
            }
            return false;
        }

        // A freight queue can end inside a building. Follow stopped drivers
        // forward on the same road, including a van straddling two lanes.
        // Only a driver back in the receiving lane can release this merge.
        private bool TryReleaseMerge(Wait root, Func<T, bool> tryDivert, Func<T, T, bool>? follows)
        {
            if (!current.TryGetValue(root.Blocker, out var start)) return false;
            // Before entry, a driver may simply be yielding to cross traffic.
            // Only follow an open queue if its first blocker is on the planned merge lane.
            if (!root.Merge && (root.DepartureTarget.Equals(default) ||
                !root.DepartureTarget.Equals(start.Lane))) return false;
            T vehicle = root.Blocker;
            for (int i = 1; i < MaxVehicles; i++)
            {
                if (!current.TryGetValue(vehicle, out var wait) || wait.Diverted ||
                    wait.Samples < MergeSamples) return false;
                if (follows != null && current.ContainsKey(wait.Blocker) && follows(vehicle, wait.Blocker))
                {
                    vehicle = wait.Blocker;
                    continue;
                }
                if (!wait.Lane.Equals(start.Lane) || !tryDivert(vehicle)) return false;
                MarkReleased(vehicle);
                return true;
            }
            return false;
        }

        public void MarkReleased(T vehicle)
        {
            var released = current[vehicle];
            released.Diverted = true;
            current[vehicle] = released;
        }
    }
}
