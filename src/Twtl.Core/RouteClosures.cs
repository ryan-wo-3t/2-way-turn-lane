using System;
using System.Collections.Generic;

namespace Twtl.Core
{
    // Native turns close as a group. Each removed connector has its own
    // exemption for a vehicle already using it or changing onto it.
    public sealed class RouteClosures<T> where T : struct, IEquatable<T>
    {
        private readonly HashSet<T> closedTurns = new HashSet<T>();
        private readonly HashSet<T> removed = new HashSet<T>();

        public bool IsEmpty => closedTurns.Count == 0 && removed.Count == 0;
        public void CloseTurn(T lane) => closedTurns.Add(lane);
        public void RemoveConnector(T lane) => removed.Add(lane);
        public void Clear()
        {
            closedTurns.Clear();
            removed.Clear();
        }

        public bool FinishingClosedTurn(T current, T changing) =>
            closedTurns.Contains(current) || closedTurns.Contains(changing);

        public bool RequiresNewRoute(T upcoming, T current, T changing, bool finishingClosedTurn) =>
            (!finishingClosedTurn && closedTurns.Contains(upcoming)) ||
            (removed.Contains(upcoming) && !upcoming.Equals(current) && !upcoming.Equals(changing));
    }
}
