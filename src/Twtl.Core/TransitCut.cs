using System;
using System.Collections.Generic;

namespace Twtl.Core
{
    /// <summary>
    /// A conservative middle span for a disposable native graph experiment.
    /// It prevents one continuous traversal of a center edge while retaining
    /// short end approaches. It does not authorize or classify any vehicle.
    /// </summary>
    public static class TransitCut
    {
        // A saved lane retains its blockage bytes even when the transient
        // ownership marker is gone. Check the actual trip in either direction.
        public static bool IsSpanOpen(float from, float to, byte first, byte last)
        {
            if (!(from >= 0 && from <= 1 && to >= 0 && to <= 1) || from == to) return false;
            return first > last || Math.Max(from, to) < first / 255f ||
                Math.Min(from, to) > last / 255f;
        }

        // A lane can run opposite to its owning edge. Only its outer ends
        // correspond to junctions, never the seam between two pieces.
        public static int JunctionEnd(float start, float end, bool atStart)
        {
            float delta = atStart ? start : end;
            return delta == 0f ? 0 : delta == 1f ? 1 : -1;
        }

        // Native blockage bytes are inclusive. Round away from both entry
        // positions to keep the complete movement to the junction available.
        public static bool TryJunctionCut(double length, double entryDistance,
            bool start, bool end, IReadOnlyList<Interval> driveways, out byte first, out byte last)
        {
            first = byte.MaxValue;
            last = 0;
            if ((!start && !end) || !(entryDistance > 0) ||
                !(length > entryDistance + 2) || double.IsInfinity(length)) return false;
            int margin = (int)Math.Ceiling(255 * ((entryDistance + 2) / length));
            int low = start ? margin : 0;
            int high = end ? 255 - margin : 255;
            // One native blockage per lane. Pick the largest unused span,
            // leaving every driveway's complete center movement accessible.
            int best = 0;
            int bestStart = 0;
            for (int i = 0; i <= driveways.Count; i++)
            {
                int right = high;
                if (i < driveways.Count)
                {
                    var turn = driveways[i];
                    if (turn.Min < 0 || turn.Max > length ||
                        (i > 0 && turn.Min < driveways[i - 1].Min)) return false;
                    right = Math.Min(right, (int)Math.Floor(255 * ((turn.Min - 2) / length)));
                }
                if (right - low > best)
                {
                    best = right - low;
                    bestStart = low;
                }
                if (i < driveways.Count)
                    low = Math.Max(low, (int)Math.Ceiling(255 * ((driveways[i].Max + 2) / length)));
            }
            if (best == 0) return false;
            first = (byte)bestStart;
            last = (byte)(bestStart + best);
            return true;
        }

        public static bool HeadsToJunction(bool atStart, float from, float to) =>
            from > 0 && from < 1 && (atStart ? to >= 0 && to < from : to <= 1 && to > from);

        // A junction can only receive a turn from the center. A bidirectional
        // connector would also admit the reverse movement into the pocket.
        public static bool AllowsJunctionExit(bool fromCenter, bool intoCenter,
            bool bidirectional, bool permittedTurn) =>
            fromCenter && !intoCenter && !bidirectional && permittedTurn;

        // Two turns may land in different lanes of the same receiving road.
        // Never substitute a different branch of a multi-leg intersection.
        public static bool SameTurnDestination(bool exact, int incoming, int original, int replacement) =>
            original != incoming && (exact || (original > 0 && original == replacement));

        // A route from an older save can survive the path graph refresh.
        // Check the direction of the upcoming step before the car commits.
        public static bool EntersFromJunction(float from, float to) =>
            (from == 0f && to > 0f && to <= 1f) || (from == 1f && to >= 0f && to < 1f);

        public static Interval Plan(double laneLength, TwtlOptions options)
        {
            Numbers.Positive(laneLength, nameof(laneLength));
            if (options == null) throw new ArgumentNullException(nameof(options));
            double openEnd = Math.Min(laneLength * 0.35, options.IntendedDistance * 0.9);
            return new Interval(openEnd, laneLength - openEnd);
        }
    }
}
