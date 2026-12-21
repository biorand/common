using System;

namespace IntelOrca.Biohazard.BioRand.Routing
{
    public class RouteFinderOptions
    {
        public int? DebugDepthLimit;
        public Action<DeadEndInfo>? DebugDeadendCallback;

        /// <summary>
        /// How strongly to open doors that lead on before doors into side rooms, so that keys are spread
        /// through the map rather than front-loaded. The route finder puts a door's keys in the spots
        /// reachable when it picks that door, so a side room's door picked early gets its keys from the
        /// few spots near the start, even when they could be found much later.
        /// <para>
        /// 0, the default, keeps the route finder exactly as it was: doors are shuffled, then those whose
        /// reusable keys are already placed elsewhere are tried last. Any other value changes the route a
        /// seed gives. It must be zero or a positive finite number.
        /// </para>
        /// <para>
        /// Above 0, each door is weighted by (1 + the empty spots it leads to) raised to this power, and
        /// doors are tried in a weighted random order within the same groups. The spots a door leads to
        /// are the larger of those reachable only through it and those it opens up on its own, counting
        /// locks further on as open once a reachable spot could hold their key. Spots past a no return
        /// edge are not counted. About 1 spreads keys roughly in proportion to the spots in each area;
        /// higher values push them later still.
        /// </para>
        /// <para>
        /// Above 0, a door that also needs a room is tried only after the doors that do not, until that
        /// room is reached, so its keys come from the spots reachable by then. If the route found does not
        /// solve, the route finder falls back to the default order from the same seed, so a seed the
        /// default solves is never lost.
        /// </para>
        /// </summary>
        public double DoorOrderBias;
    }
}
