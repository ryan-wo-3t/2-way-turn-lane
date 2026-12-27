using System;

namespace Twtl.Core
{
    public static class DrivewayRoute
    {
        public static float PropertyJoin(bool departing) => departing ? .25f : .75f;

        // A generated property piece spans its own full [0,1] interval.
        // Only substitute it for a complete, as-yet-untraversed native turn.
        public static bool CanReplaceSide(float start, float end, bool departing,
            float roadStart, float roadEnd, float roadJoin, float centerStart,
            float centerEnd, float length, double limit)
        {
            if (start != 0f || end != 1f) return false;
            float split = PropertyJoin(departing);
            return departing
                ? CanJoin(start, end, split, centerStart, centerEnd, length, limit, roadStart, roadEnd, roadJoin)
                : CanJoin(roadStart, roadEnd, roadJoin, centerStart, centerEnd, length, limit, start, end, split);
        }

        // The public segment may be split once between the start of the
        // maneuver and the driveway. A consumed step is never replaceable.
        public static bool TryWindow(int cursor, int length, int access, bool departing, bool split,
            out int first, out int last)
        {
            int distance = split ? 2 : 1;
            first = departing ? access : access - distance;
            last = departing ? access + distance : access;
            return cursor >= 0 && access >= cursor && access < length &&
                first >= cursor && last > first && last < length;
        }

        // Test the signed offset relative to the directed street lane, even
        // when the car is coming out of the building. The property's side
        // relative to that direction is the same for arrivals and departures.
        public static bool CrossesCenter(float roadOffset, float propertyOffset, bool leftHand) =>
            leftHand ? roadOffset > .5f && propertyOffset < -2f :
                roadOffset < -.5f && propertyOffset > 2f;

        // Signed distances in the direction of travel. Place the bend a
        // little before the driveway on arrival, after it on departure.
        public static bool TrySpan(float length, float projection, int direction, bool departing,
            float transition, out float enter, out float leave)
        {
            enter = leave = 0;
            if (!(length >= 25 && length < float.PositiveInfinity) || (direction != 1 && direction != -1) ||
                !(projection >= -17 && projection <= length + 17) || !(transition >= 12)) return false;
            int toward = departing ? -direction : direction;
            float available = toward > 0 ? projection : length - projection;
            float bend = Math.Min(length - 2, available - 3);
            float run = Math.Min(Math.Min(15, transition * .5f), bend - 8);
            if (run < 6 || available - bend >= 19) return false;
            float near = toward > 0 ? bend : length - bend;
            float far = near - toward * run;
            enter = (departing ? near : far) / length;
            leave = (departing ? far : near) / length;
            return true;
        }

        // The game's navigation queue holds twelve steps. Leave late lane
        // changes to native navigation instead of inserting a last-second target.
        public static bool CanRequestInside(int count, float start, float end, float laneLength,
            bool fixedLane, bool alreadyRequested, float speed = 0f) =>
            count >= 2 && count < 12 && !fixedLane && !alreadyRequested &&
            start >= 0 && start < end && end <= 1 && laneLength < float.PositiveInfinity &&
            speed >= 0 && (end - start) * laneLength >= Math.Max(12f, 1.5f * speed);

        // While waiting, approach the limit only as fast as the available
        // distance permits. Leave room for the nose, the standstill gap and
        // a quarter second of travel before braking. Never raise a game cap.
        public static float YieldSpeed(float nativeCap, float distance, float front,
            float clearance, float braking)
        {
            if (!(nativeCap > 0f && nativeCap < float.PositiveInfinity &&
                  distance > 0f && distance < float.PositiveInfinity &&
                  front > 0f && clearance >= 0f && braking > 0f && braking < float.PositiveInfinity))
                return 0f;
            double room = distance - front - clearance;
            if (room <= .1) return 0f;
            double a = Math.Min(2.5, braking);
            double delay = .25 * a;
            double speed = Math.Sqrt(delay * delay + 2 * a * room) - delay;
            return Math.Min(nativeCap, (float)speed);
        }

        public static bool MergeGap(float rear, float front, float speed, float clearance,
            float reaction)
        {
            if (!(rear <= front && speed >= 0 && clearance >= 0 && reaction >= 0)) return false;
            // Include the entering vehicle's body and an extra second for
            // the lateral movement. Lane objects can be trucks or trailers.
            float margin = 10 + clearance;
            return rear > margin || front < -(margin + speed * (reaction + 1));
        }

        // The ordinary approach is one-way. The shared lane can run either way.
        public static bool CanJoin(float sourceStart, float sourceEnd, float entry,
            float centerStart, float centerEnd, float centerLength, double limit,
            float accessStart, float accessEnd, float join)
        {
            double travel = Math.Abs(centerEnd - centerStart) * centerLength;
            return sourceStart >= 0 && sourceStart < entry && entry < sourceEnd && sourceEnd <= 1 &&
                centerStart >= 0 && centerStart <= 1 && centerEnd >= 0 && centerEnd <= 1 &&
                travel > 0 && travel <= limit &&
                accessStart >= 0 && accessStart < join && join < accessEnd && accessEnd <= 1;
        }

        public static float DistanceToEntry(float position, float entry, float length) =>
            position >= 0 && position <= entry && entry <= 1 && length > 0
                ? (entry - position) * length : float.PositiveInfinity;
    }
}
