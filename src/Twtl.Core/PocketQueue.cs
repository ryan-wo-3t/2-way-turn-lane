namespace Twtl.Core
{
    public static class PocketQueue
    {
        // Stations are in metres along the center curve. A positive gap means
        // the leader's rear has passed the merge in the direction of the turn.
        public static float Gap(bool atStart, float merge, float rear) =>
            atStart ? merge - rear : rear - merge;

        public static float SpeedLimit(bool sameExit, float gap, float connectorLength,
            float remaining, float front, float rear, float clearance, float braking, float cap)
        {
            if (!sameExit || !(gap > front + clearance && rear >= 0 && connectorLength > 0 &&
                remaining >= 0 && remaining <= connectorLength &&
                gap + connectorLength >= front + rear + clearance)) return 0;
            return DrivewayRoute.YieldSpeed(cap, gap + remaining, front, clearance, braking);
        }
    }
}
