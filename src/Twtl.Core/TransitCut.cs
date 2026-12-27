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

        public static Interval Plan(double laneLength, TwtlOptions options)
        {
            Numbers.Positive(laneLength, nameof(laneLength));
            if (options == null) throw new ArgumentNullException(nameof(options));
            double openEnd = Math.Min(laneLength * 0.35, options.IntendedDistance * 0.9);
            return new Interval(openEnd, laneLength - openEnd);
        }
    }
}
