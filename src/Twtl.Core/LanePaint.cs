using System;
using System.Collections.Generic;

namespace Twtl.Core
{
    // Positions run from the center curve's start to its end. Side is
    // positive to the right of that curve, regardless of driving direction.
    public enum PaintKind { Solid, Dash, TurnArrow }
    public readonly struct LanePaint
    {
        public readonly PaintKind Kind;
        public readonly float From, To;
        public readonly int Side;
        public readonly bool Yellow;

        // Only replace longitudinal dividers at a shared lane boundary.
        // Stop bars, outer edge lines and paint on adjoining roads stay put.
        public static bool IsDivider(float width, float distance, float along, float alignment) =>
            (width == 3 || width == 4) && along > 0 && along < 1 &&
            Math.Abs(distance - width * .5f) <= .55f && Math.Abs(alignment) >= .96f;

        public static bool IsThroughArrow(bool leftHand, bool startExclusive, bool endExclusive,
            float width, float alignment, float offset, float station, float length, float approach)
        {
            bool start = alignment < 0;
            float distance = start ? station : length - station;
            return Math.Abs(alignment) >= .9f && (start ? startExclusive : endExclusive) &&
                distance >= 0 && distance <= approach &&
                offset * (leftHand == start ? 1 : -1) > width * .5f;
        }

        public float LineOffset(float width)
        {
            if (Kind == PaintKind.TurnArrow) throw new InvalidOperationException("Arrows have no boundary offset.");
            if (width != 3 && width != 4) throw new ArgumentOutOfRangeException(nameof(width));
            return Side * (width * .5f - (Kind == PaintKind.Dash ? .46f : 0));
        }

        // The junction connector meets the center at 60% of the approach.
        // Keep the white boundary on the storage section and leave an open
        // entrance alongside the hatched taper (B.C. Figure 7.32).
        public float StorageLength => Math.Min(To - From, Math.Max(12f, (To - From) * .6f));

        public float TaperOffset(float width, float progress)
        {
            if (Kind != PaintKind.Solid || Yellow) throw new InvalidOperationException();
            if (!(progress >= 0 && progress <= 1)) throw new ArgumentOutOfRangeException(nameof(progress));
            float blend = progress * progress * (3f - 2f * progress);
            return -LineOffset(width) + Side * (.36f + (width - .36f) * blend);
        }

        private LanePaint(PaintKind kind, float from, float to, int side, bool yellow)
        {
            Kind = kind;
            From = from;
            To = to;
            Side = side;
            Yellow = yellow;
        }

        public static IEnumerable<LanePaint> Plan(float length, float approach,
            bool startTurn, bool endTurn, bool leftHand)
        {
            if (!(length > 0 && length <= 10000 && approach > 0 && approach < float.PositiveInfinity))
                yield break;
            int forwardTurn = leftHand ? 1 : -1;
            float pocket = Math.Min(approach, startTurn && endTurn ? length / 2 : length);
            float first = startTurn ? pocket : 0, last = endTurn ? length - pocket : length;
            for (int side = -1; side <= 1; side += 2)
            {
                if (startTurn)
                    yield return new LanePaint(PaintKind.Solid, 0, first, side, side == -forwardTurn);
                if (endTurn)
                    yield return new LanePaint(PaintKind.Solid, last, length, side, side == forwardTurn);
                if (last <= first) continue;
                yield return new LanePaint(PaintKind.Solid, first, last, side, true);
                // Center the 3 m dashes and 6 m gaps inside the shared part.
                int count = (int)((last - first + 6) / 9);
                float from = (first + last - (9 * count - 6)) / 2;
                for (int i = 0; i < count; i++, from += 9)
                    yield return new LanePaint(PaintKind.Dash, from, from + 3, side, true);
            }

            // A dedicated pocket has one arrow facing the intersection.
            if (pocket >= 7)
            {
                float nose = Math.Min(6, pocket - 6);
                if (startTurn) yield return Arrow(nose + 5, nose, -forwardTurn);
                if (endTurn) yield return Arrow(length - nose - 5, length - nose, forwardTurn);
            }
            // B.C. Figure 7.32 measures the 2 m gap between the heads.
            if (last - first < 14) yield break;
            int pairs = Math.Max(1, (int)Math.Ceiling((last - first) / 100));
            for (int i = 0; i < pairs; i++)
            {
                float middle = first + (last - first) * (i + .5f) / pairs;
                yield return Arrow(middle - 6, middle - 1, forwardTurn);
                yield return Arrow(middle + 6, middle + 1, -forwardTurn);
            }
        }

        private static LanePaint Arrow(float from, float to, int side) =>
            new LanePaint(PaintKind.TurnArrow, from, to, side, false);
    }
}
