using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using IntelOrca.Biohazard.BioRand.Collections;

namespace IntelOrca.Biohazard.BioRand.Routing
{
    public class RouteFinder
    {
        private readonly Random _rng = new Random();
        private readonly int? _seed;
        private readonly RouteFinderOptions _options = new RouteFinderOptions();

        public RouteFinder(int? seed = null, RouteFinderOptions? options = null)
        {
            _seed = seed;
            if (seed != null)
                _rng = new Random(seed.Value);
            if (options != null)
                _options = options;
        }

        public Route Find(Graph input, CancellationToken ct = default)
        {
            var bias = _options.DoorOrderBias;
            if (double.IsNaN(bias) || double.IsInfinity(bias) || bias < 0)
                throw new ArgumentOutOfRangeException(nameof(RouteFinderOptions.DoorOrderBias), bias, "Door order bias must be zero or a positive finite number.");

            var route = Find(input, _options, _rng, ct);
            if (bias == 0 || IsSolved(route))
                return route;

            // The bias only changes the order doors are tried in, but the search makes a limited number of
            // tries at each door, and a one way exit into a dead end can drop doors still to open while
            // the route still counts as complete. Either can lose a route the default order finds, so fall
            // back to the default order from the same seed, and so never lose a seed the default solves.
            var unbiased = new RouteFinderOptions
            {
                DebugDepthLimit = _options.DebugDepthLimit,
                DebugDeadendCallback = _options.DebugDeadendCallback,
            };
            var fallback = Find(input, unbiased, _seed is int seed ? new Random(seed) : new Random(), ct);
            return IsSolved(fallback) ? fallback : route;
        }

        private static bool IsSolved(Route route) => route.AllNodesVisited && route.Solve() == RouteSolverResult.Ok;

        private static Route Find(Graph input, RouteFinderOptions options, Random rng, CancellationToken ct)
        {
            var state = new State(input);
            state = DoSubgraph(options, state, input.Start, rng, false, 0, ct);
            return GetRoute(state);
        }

        private static Route GetRoute(State state)
        {
            return new Route(
                state.Input,
                !state.HasEdgesLeft,
                state.ItemToKey,
                string.Join("\n", state.Log));
        }

        private static State DoSubgraph(RouteFinderOptions options, State state, Node start, Random rng, bool fork, int depth, CancellationToken ct)
        {
            var guaranteedRequirements = GetGuaranteedRequirements(state, start);
            var keys = guaranteedRequirements.Where(x => x.IsKey).Select(x => x.Key!.Value).ToList();
            var rooms = guaranteedRequirements.Where(x => !x.IsKey).Select(x => x.Node!.Value).ToList();
            var next = new List<Edge>();
            var toVisit = new List<Node> { start };

            if (fork)
                state = state.AddLog($"Begin fork {start}");
            else
                state = state.AddLog($"Begin subgraph {start}");
            if (fork)
                state = state.Fork(rooms, keys, next);
            else
                state = state.Clear(rooms, keys, next);
            foreach (var v in toVisit)
                state = state.VisitNode(v);

            return Fulfill(options, state, rng, depth, ct);
        }

        private static State Fulfill(RouteFinderOptions options, State state, Random rng, int depth, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (depth >= options.DebugDepthLimit)
            {
                throw new RouteFinderException("Depth limit reached", state);
            }

            state = Expand(state);

            // Choose to go down one way paths first
            state = FollowOneWayExits(options, state, rng, depth, ct);

            // Choose a door to open
            var bestState = state;
            var edgeToRequiredKeys = SortEdgesWithRequirements(options, rng, state);
            foreach (var required in edgeToRequiredKeys)
            {
                // TODO do something better here
                for (int retries = 0; retries < 10; retries++)
                {
                    var slots = FindAvailableSlots(rng, state, required);
                    if (slots == null)
                        continue;

                    var newState = state;
                    for (var i = 0; i < required.Count; i++)
                    {
                        newState = newState.PlaceKey(slots[i], required[i]);
                    }

                    var finalState = Fulfill(options, newState, rng, depth + 1, ct);
                    if (!ValidateState(finalState))
                        continue;

                    if (!finalState.HasEdgesLeft && finalState.OneWay.Count == 0)
                    {
                        return finalState;
                    }
                    else if (finalState.ItemToKey.Count > bestState.ItemToKey.Count)
                    {
                        bestState = finalState;
                    }
                }
            }

            // If we have left over locked edges, don't bother continuing to next sub graph
            if (state.HasEdgesLeft)
            {
                options.DebugDeadendCallback?.Invoke(CreateDeadEndInfo(state));
                return state;
            }

            return FollowNoReturnExits(options, bestState, rng, depth, ct);
        }

        private static List<Key>[] SortEdgesWithRequirements(RouteFinderOptions options, Random rng, State state)
        {
            if (options.DoorOrderBias <= 0)
            {
                var next = Shuffle(rng, state.Next
                    .OrderBy(x => x)
                    .Select(x => GetRequiredKeys(state, x, deferRooms: false))
                    .Where(x => x.Count != 0));
                Array.Sort(next, Compare);
                return next;
            }

            // A door that also needs a room cannot open before that room is reached, so its keys are best
            // placed then, from the larger set of spots reachable by that time. Such doors are still tried
            // last, as their keys can sometimes only be placed now: before a one way fork, say, whose own
            // spots cannot hold them.
            var ready = new List<Edge>();
            var waiting = new List<Edge>();
            foreach (var edge in state.Next.OrderBy(x => x))
                (HasRequiredRooms(state, edge) ? ready : waiting).Add(edge);

            // Doors that lead on are tried first, so a door into a side room tends to get its keys from the
            // larger area found by then. A stable sort keeps the weighted order between doors with as many
            // keys placed.
            var candidates = ready
                .Select(x => (Edge: x, Keys: GetRequiredKeys(state, x, deferRooms: true)))
                .Where(x => x.Keys.Count != 0)
                .ToArray();
            if (candidates.Length > 1)
            {
                var counter = new SpotCounter(state, candidates.Select(x => x.Edge).ToArray());
                candidates = WeightedShuffle(rng, candidates, x => options.DoorOrderBias * Math.Log(1 + counter.GetLeadsOn(x.Edge)))
                    .ToArray();
            }
            return candidates
                .Select(x => x.Keys)
                .OrderBy(CountPlacedKeys)
                .Concat(waiting
                    .Select(x => GetRequiredKeys(state, x, deferRooms: true))
                    .Where(x => x.Count != 0))
                .ToArray();

            int Compare(List<Key> a, List<Key> b)
            {
                var an = CountPlacedKeys(a);
                var bn = CountPlacedKeys(b);
                return an - bn;
            }

            int CountPlacedKeys(List<Key> keys)
            {
                var result = 0;
                foreach (var k in keys)
                {
                    if (k.Kind == KeyKind.Reusuable && state.ItemToKey.GetKeysContainingValue(k).Count != 0)
                    {
                        result++;
                    }
                }
                return result;
            }
        }

        // Measures how much opening a door leads on, in empty spots not yet reached: the larger of the
        // spots reachable only through that door, and the spots it opens up on its own.
        // - Only through it: every other door left open. Many for a door into a large area, a spot or two
        //   for a side room, none for one of several ways in. A key that only fits a spot behind the door
        //   (such as one made there) counts as missing without it, so the door gets the credit for what
        //   that key opens.
        // - On its own: every other door that could be opened now kept shut. This credits each of several
        //   doors into the same large area, where the first measure gives each none.
        // Locks further on count as open once a reached spot holds their key, or is empty and could hold
        // it, however many copies they take: the counts only rank doors. Neither crosses a no return edge,
        // as the area past it is routed on its own once every door here is open, so opening a door into it
        // adds nothing to the spots available now.
        private sealed class SpotCounter
        {
            private readonly State _state;
            private readonly Edge[] _doors;
            private readonly Dictionary<int, Key[]> _slotKeys = [];
            private int? _allOpen;
            private int? _allShut;

            public SpotCounter(State state, Edge[] doors)
            {
                _state = state;
                _doors = doors;
            }

            public int GetLeadsOn(Edge door)
            {
                _allOpen ??= Count(_ => false, null);
                _allShut ??= Count(x => _doors.Any(d => IsSameEdge(x, d)), null);
                var onlyThrough = _allOpen.Value - Count(x => IsSameEdge(x, door), null);
                var onItsOwn = Count(x => !IsSameEdge(x, door) && _doors.Any(d => IsSameEdge(x, d)), door) - _allShut.Value;
                return Math.Max(0, Math.Max(onlyThrough, onItsOwn));
            }

            private int Count(Func<Edge, bool> isShut, Edge? forced)
            {
                var graph = _state.Input;
                var reached = new HashSet<Node>(_state.Visited);
                reached.UnionWith(_state.Guaranteed);
                var keys = new HashSet<Key>(_state.Keys);
                var queue = new Queue<Node>();
                var waiting = new List<(Edge Edge, Node To)>();
                var count = 0;
                foreach (var node in _state.Visited)
                    Reach(node, isNew: false);

                while (true)
                {
                    while (queue.Count != 0)
                    {
                        var node = queue.Dequeue();
                        foreach (var e in graph.GetApplicableEdgesFrom(node))
                        {
                            if (e.Kind == EdgeKind.NoReturn)
                                continue;
                            if (isShut(e))
                                continue;
                            var other = e.Inverse(node);
                            if (reached.Contains(other))
                                continue;
                            if (CanPass(e))
                                Reach(other, isNew: true);
                            else
                                waiting.Add((e, other));
                        }
                    }

                    // Keys and rooms found since an edge was set aside may now let it through.
                    var opened = false;
                    for (var i = waiting.Count - 1; i >= 0; i--)
                    {
                        var (e, to) = waiting[i];
                        if (reached.Contains(to))
                        {
                            waiting.RemoveAt(i);
                        }
                        else if (CanPass(e))
                        {
                            waiting.RemoveAt(i);
                            Reach(to, isNew: true);
                            opened = true;
                        }
                    }
                    if (!opened)
                        break;
                }
                return count;

                // The door opened on its own passes as its keys would be placed for it.
                bool CanPass(Edge e) =>
                    (forced is Edge f && IsSameEdge(e, f)) ||
                    (e.RequiredNodes.All(reached.Contains) && e.RequiredKeys.All(keys.Contains));

                void Reach(Node node, bool isNew)
                {
                    reached.Add(node);
                    queue.Enqueue(node);
                    if (!node.IsItem)
                        return;
                    if (_state.ItemToKey.TryGetValue(node, out var placed))
                    {
                        keys.Add(placed);
                        return;
                    }
                    if (isNew)
                        count++;
                    keys.UnionWith(GetSlotKeys(node.Group));
                }
            }

            // Parallel edges between the same rooms are told apart by their requirements.
            private static bool IsSameEdge(Edge a, Edge b) =>
                a.Source == b.Source && a.Destination == b.Destination && a.Kind == b.Kind && a.Requires == b.Requires;

            // A reusable key has one copy, so once placed no empty spot can hold it.
            private Key[] GetSlotKeys(int group)
            {
                if (!_slotKeys.TryGetValue(group, out var result))
                {
                    result = _state.Input.Keys
                        .Where(x => (group & x.Group) == x.Group)
                        .Where(x => x.Kind != KeyKind.Reusuable || _state.ItemToKey.GetKeysContainingValue(x).Count == 0)
                        .ToArray();
                    _slotKeys[group] = result;
                }
                return result;
            }
        }

        // A random order in which each item comes earlier the greater its weight, given as a logarithm so
        // that large weights do not overflow (Efraimidis-Spirakis, ranks compared as logarithms).
        private static IEnumerable<T> WeightedShuffle<T>(Random rng, IEnumerable<T> items, Func<T, double> logWeight)
        {
            return items
                .Select(x => (Item: x, Rank: Math.Log(-Math.Log(1 - rng.NextDouble())) - logWeight(x)))
                .ToArray()
                .OrderBy(x => x.Rank)
                .Select(x => x.Item);
        }

        private static State Expand(State state)
        {
            while (true)
            {
                var (newState, satisfied) = TakeNextNodes(state);
                if (satisfied.Length == 0)
                    break;

                foreach (var e in satisfied)
                {
                    if (newState.Visited.Contains(e.Source))
                    {
                        if (newState.Visited.Contains(e.Destination) || newState.IsBehind(e.Destination))
                            continue;

                        if (e.Kind == EdgeKind.OneWay || e.Kind == EdgeKind.NoReturn)
                        {
                            newState = newState.AddOneWay(e);
                        }
                        else
                        {
                            newState = newState.VisitNode(e.Destination);
                        }
                    }
                    else if (!newState.IsBehind(e.Source))
                    {
                        newState = newState.VisitNode(e.Source);
                    }
                }
                state = newState;
            }
            return state;
        }

        private static List<Key> GetRequiredKeys(State state, Edge edge, bool deferRooms)
        {
            var required = GetMissingKeys(state, state.Keys, edge);
            var newKeys = state.Keys.AddRange(required);
            foreach (var n in state.Next.OrderBy(x => x))
            {
                if (n.Equals(edge))
                    continue;

                // A door whose rooms are not reached yet cannot open now, so it cannot take the keys.
                if (deferRooms && !HasRequiredRooms(state, n))
                    continue;

                var missingKeys = GetMissingKeys(state, newKeys, n);
                if (missingKeys.Count == 0)
                {
                    missingKeys = GetMissingKeys(state, state.Keys, n);
                    foreach (var k in missingKeys)
                    {
                        if (k.Kind == KeyKind.Consumable)
                        {
                            required.Add(k);
                        }
                    }
                }
            }

            return [.. required];
        }

        private static List<Key> GetMissingKeys(State state, ImmutableMultiSet<Key> keys, Edge edge)
        {
            var requiredKeys = edge.RequiredKeys
                .GroupBy(x => x)
                .ToArray();

            var required = new List<Key>();
            foreach (var g in requiredKeys)
            {
                var have = keys.GetCount(g.Key);
                var need = g.Key.Kind == KeyKind.Removable
                    ? GetRemovableKeyCount(state, g.Key, edge)
                    : g.Count();
                need -= have;
                for (var i = 0; i < need; i++)
                {
                    required.Add(g.Key);
                }
            }

            return required;
        }

        private static Node[]? FindAvailableSlots(Random rng, State state, List<Key> keys)
        {
            if (state.SpareItems.Count < keys.Count)
                return null;

            var available = Shuffle(rng, state.SpareItems.OrderBy(x => x)).ToList();
            var result = new Node[keys.Count];
            for (var i = 0; i < keys.Count; i++)
            {
                var found = false;
                for (var j = 0; j < available.Count; j++)
                {
                    var itemGroup = available[j].Group;
                    var keyGroup = keys[i].Group;
                    if ((itemGroup & keyGroup) == keyGroup)
                    {
                        result[i] = available[j];
                        available.RemoveAt(j);
                        found = true;
                        break;
                    }
                }
                if (!found)
                    return null;
            }
            return result;
        }

        private static State FollowOneWayExits(RouteFinderOptions options, State state, Random rng, int depth, CancellationToken ct)
        {
            var subGraphs = Shuffle(rng, state.OneWay
                .Where(x => x.Kind == EdgeKind.OneWay)
                .OrderBy(x => x));
            if (subGraphs.Length > 0)
            {
                var e = subGraphs[0];
                state = state.RemoveOneWay(e);
                state = DoSubgraph(options, state, e.Destination, rng, true, depth, ct);
            }
            return state;
        }

        private static State FollowNoReturnExits(RouteFinderOptions options, State state, Random rng, int depth, CancellationToken ct)
        {
            var subGraphs = Shuffle(rng, state.OneWay
                .Where(x => x.Kind == EdgeKind.NoReturn)
                .OrderBy(x => x));
            foreach (var e in subGraphs)
            {
                state = state.RemoveOneWay(e);
                // Crossing a no return edge a second time means the graph led back before it, and the
                // area past it has already been routed.
                if (state.Crossed.Contains(e))
                    continue;
                state = state.Cross(e);
                state = DoSubgraph(options, state, e.Destination, rng, false, depth, ct);
            }
            return state;
        }

        private static (State, Edge[]) TakeNextNodes(State state)
        {
            var result = new List<Edge>();
            while (true)
            {
                var next = state.Next.OrderBy(x => x).ToArray();
                var index = Array.FindIndex(next, x => IsSatisfied(state, x));
                if (index == -1)
                    break;

                var edge = next[index];
                result.Add(edge);

                // Remove any keys from inventory if they are consumable
                var consumableKeys = edge.RequiredKeys
                    .Where(x => x.Kind == KeyKind.Consumable)
                    .ToArray();
                state = state.UseKey(edge, consumableKeys);
            }
            return (state, result.ToArray());
        }

        /// <summary>
        /// Key the minimum number of occurances this given removal key requires
        /// to access the target node.
        /// </summary>
        /// <param name="state"></param>
        /// <param name="key"></param>
        /// <param name="edge"></param>
        /// <returns></returns>
        private static int GetRemovableKeyCount(State state, Key key, Edge edge)
        {
            return Internal(edge.Destination, [], 0);

            int Internal(Node input, HashSet<Node> visited, int count)
            {
                if (!visited.Add(input))
                    return -1;

                if (input == state.Input.Start)
                    return count;

                var edges = state.Input.GetApplicableEdgesTo(input);
                var min = (int?)null;
                foreach (var e in edges)
                {
                    var other = e.Inverse(input);
                    var newCount = count + e.RequiredKeys.Count(x => x == key);
                    var r = Internal(other, visited, newCount);
                    if (r != -1)
                    {
                        min = min is int m ? Math.Min(m, r) : r;
                    }
                }
                return min ?? -1;
            }
        }

        // What the player must have done to reach the root: each room some edge requires, and each reusable
        // key, without which the root cannot be reached. Testing one at a time keeps the answer independent of
        // node order and cycles, and a way in that needs something only reachable past the root never counts.
        private static HashSet<Requirement> GetGuaranteedRequirements(State state, Node root)
        {
            var graph = state.Input;
            var result = new HashSet<Requirement>();
            if (root == graph.Start)
                return result;

            var reach = new Reach(state, root);
            var touched = reach.Walk(null, null);
            if (touched == null)
                return result;

            // Anything the open walk reached the root without touching can be done without.
            var rooms = graph.Edges
                .SelectMany(x => x.RequiredNodes)
                .Where(x => x != root && touched.Value.Rooms.Contains(x))
                .Distinct();
            foreach (var room in rooms)
            {
                if (reach.Walk(room, null) == null)
                    result.Add(new Requirement(room));
            }
            foreach (var key in touched.Value.Keys.Where(x => x.Kind == KeyKind.Reusuable))
            {
                if (reach.Walk(null, key) == null)
                    result.Add(new Requirement(key));
            }
            return result;
        }

        // Walks from the start towards a target, never entering one room, or never picking up one key.
        // Everything else is assumed to go the player's way, so a requirement is only claimed when it truly
        // cannot be avoided: a slot with no key yet can hold any key that fits its group and could still go
        // there, consumable keys never run out, and an unlocked two-way door can be walked back through.
        private sealed class Reach
        {
            private readonly State _state;
            private readonly Node _target;
            private readonly HashSet<Key> _usedKeys;
            private readonly Dictionary<Node, Key[]> _slotKeys = [];

            public Reach(State state, Node target)
            {
                _state = state;
                _target = target;
                _usedKeys = [.. state.Input.Edges.SelectMany(x => x.RequiredKeys)];
            }

            // The rooms and keys touched on the way to the target, or null if it cannot be reached.
            public (HashSet<Node> Rooms, HashSet<Key> Keys)? Walk(Node? withoutRoom, Key? withoutKey)
            {
                var graph = _state.Input;
                var visited = new HashSet<Node>();
                var keys = new HashSet<Key>();
                var queue = new Queue<Node>();
                var retry = new Stack<(Edge Edge, Node To)>();
                // A shut edge waits on one requirement it is missing, and is retried once that is met.
                var waitingOnRoom = new Dictionary<Node, List<(Edge, Node)>>();
                var waitingOnKey = new Dictionary<Key, List<(Edge, Node)>>();
                if (IsAvoided(graph.Start))
                    return null;

                Visit(graph.Start);
                while (!visited.Contains(_target))
                {
                    if (retry.Count != 0)
                    {
                        var (edge, to) = retry.Pop();
                        Follow(edge, to);
                    }
                    else if (queue.Count != 0)
                    {
                        var node = queue.Dequeue();
                        foreach (var edge in graph.GetEdgesFrom(node))
                            Follow(edge, edge.Destination);
                        foreach (var edge in graph.GetEdgesTo(node))
                        {
                            if (edge.Kind == EdgeKind.TwoWay || edge.Kind == EdgeKind.UnlockTwoWay)
                                Follow(edge, edge.Source);
                        }
                    }
                    else
                    {
                        return null;
                    }
                }
                return (visited, keys);

                void Follow(Edge edge, Node to)
                {
                    if (visited.Contains(to) || IsAvoided(to))
                        return;

                    // An unlock two way door only opens from its source side.
                    if (edge.Kind == EdgeKind.UnlockTwoWay && !visited.Contains(edge.Source))
                    {
                        Wait(waitingOnRoom, edge.Source, edge, to);
                        return;
                    }
                    foreach (var r in edge.Requires)
                    {
                        if (r.IsKey)
                        {
                            var key = r.Key!.Value;
                            if (!keys.Contains(key))
                            {
                                Wait(waitingOnKey, key, edge, to);
                                return;
                            }
                        }
                        else
                        {
                            var room = r.Node!.Value;
                            if (!visited.Contains(room))
                            {
                                Wait(waitingOnRoom, room, edge, to);
                                return;
                            }
                        }
                    }
                    Visit(to);
                }

                // Picking up an item always takes the key placed in it, so withholding a key means avoiding
                // every item that holds it.
                bool IsAvoided(Node node) =>
                    node == withoutRoom ||
                    (withoutKey != null && _state.ItemToKey.TryGetValue(node, out var placed) && placed == withoutKey);

                void Visit(Node node)
                {
                    if (!visited.Add(node))
                        return;

                    queue.Enqueue(node);
                    Release(waitingOnRoom, node);
                    if (!node.IsItem)
                        return;

                    if (_state.ItemToKey.TryGetValue(node, out var placed))
                    {
                        AddKey(placed);
                        return;
                    }
                    foreach (var key in GetSlotKeys(node))
                    {
                        if (key != withoutKey)
                            AddKey(key);
                    }
                }

                void AddKey(Key key)
                {
                    if (keys.Add(key))
                        Release(waitingOnKey, key);
                }

                void Release<T>(Dictionary<T, List<(Edge, Node)>> waiting, T met) where T : notnull
                {
                    if (!waiting.TryGetValue(met, out var edges))
                        return;
                    waiting.Remove(met);
                    foreach (var e in edges)
                        retry.Push(e);
                }
            }

            private static void Wait<T>(Dictionary<T, List<(Edge, Node)>> waiting, T missing, Edge edge, Node to) where T : notnull
            {
                if (!waiting.TryGetValue(missing, out var edges))
                {
                    edges = [];
                    waiting[missing] = edges;
                }
                edges.Add((edge, to));
            }

            // A reusable key has one copy, so once placed no empty slot can hold it.
            private Key[] GetSlotKeys(Node item)
            {
                if (!_slotKeys.TryGetValue(item, out var result))
                {
                    result = _usedKeys
                        .Where(x => (item.Group & x.Group) == x.Group)
                        .Where(x => x.Kind != KeyKind.Reusuable || _state.ItemToKey.GetKeysContainingValue(x).Count == 0)
                        .ToArray();
                    _slotKeys[item] = result;
                }
                return result;
            }
        }

        private static ChecklistItem GetChecklistItem(State state, Edge edge)
        {
            var haveList = new List<Key>();
            var missingList = new List<Key>();
            var requiredKeys = edge.RequiredKeys
                .GroupBy(x => x)
                .ToArray();

            foreach (var edges in requiredKeys)
            {
                var key = edges.Key;
                var need = edges.Count();
                var have = state.Keys.GetCount(key);

                if (key.Kind == KeyKind.Removable)
                {
                    need = GetRemovableKeyCount(state, key, edge);
                }

                var missing = Math.Max(0, need - have);
                for (var i = 0; i < missing; i++)
                    missingList.Add(key);

                var progress = Math.Min(have, need);
                for (var i = 0; i < progress; i++)
                    haveList.Add(key);
            }

            return new ChecklistItem(edge, [.. haveList], [.. missingList]);
        }

        private static bool ValidateState(State state)
        {
            var flags = RouteSolver.Default.Solve(GetRoute(state));
            return (flags & RouteSolverResult.PotentialSoftlock) == 0;
        }

        private static DeadEndInfo CreateDeadEndInfo(State state)
        {
            var stuckEdges = new List<DeadEndInfo.StuckEdge>();
            var keyNeeds = new Dictionary<Key, (int edgeCount, int totalCopies)>();

            foreach (var edge in state.Next)
            {
                var checklistItem = GetChecklistItem(state, edge);
                var missingKeys = checklistItem.Need.ToArray();
                stuckEdges.Add(new DeadEndInfo.StuckEdge(edge, missingKeys));

                foreach (var g in missingKeys.GroupBy(k => k))
                {
                    if (keyNeeds.TryGetValue(g.Key, out var existing))
                    {
                        keyNeeds[g.Key] = (existing.edgeCount + 1, existing.totalCopies + g.Count());
                    }
                    else
                    {
                        keyNeeds[g.Key] = (1, g.Count());
                    }
                }
            }

            var allItems = state.Input.Nodes.Where(n => n.Kind == NodeKind.Item).ToArray();
            var keyShortages = new List<DeadEndInfo.KeyShortage>();
            foreach (var kvp in keyNeeds)
            {
                var key = kvp.Key;
                var edgeCount = kvp.Value.edgeCount;
                var totalCopies = kvp.Value.totalCopies;
                // Reusable keys only need 1 placement to serve all edges
                var copiesNeeded = key.Kind == KeyKind.Reusuable ? 1 : totalCopies;
                var compatibleItemCount = allItems.Count(item => (item.Group & key.Group) == key.Group);
                var spareCompatibleItemCount = state.SpareItems.Count(item => (item.Group & key.Group) == key.Group);
                keyShortages.Add(new DeadEndInfo.KeyShortage(key, edgeCount, copiesNeeded, compatibleItemCount, spareCompatibleItemCount));
            }

            return new DeadEndInfo(
                state.Visited.Count,
                state.SpareItems.Count,
                state.ItemToKey.Count,
                stuckEdges,
                keyShortages);
        }

        private sealed class ChecklistItem
        {
            public Edge Edge { get; }
            public ImmutableArray<Key> Have { get; }
            public ImmutableArray<Key> Need { get; }

            public ChecklistItem(Edge edge, ImmutableArray<Key> have, ImmutableArray<Key> need)
            {
                Edge = edge;
                Have = have;
                Need = need;
            }

            public override string ToString() => string.Format("{0} Have = {{{1}}} Need = {{{2}}}",
                Edge, string.Join(", ", Have), string.Join(", ", Need));
        }

        private static T[] Shuffle<T>(Random rng, IEnumerable<T> items)
        {
            var result = items.ToArray();
            for (var i = 0; i < result.Length; i++)
            {
                var j = rng.Next(0, i + 1);
                var tmp = result[i];
                result[i] = result[j];
                result[j] = tmp;
            }
            return result;
        }

        private static bool IsSatisfied(State state, Edge edge)
        {
            var checklistItem = GetChecklistItem(state, edge);
            if (checklistItem.Need.Length > 0)
                return false;

            return HasRequiredRooms(state, edge);
        }

        private static bool HasRequiredRooms(State state, Edge edge)
        {
            return edge.RequiredNodes.All(x => state.Visited.Contains(x) || state.Guaranteed.Contains(x));
        }

        private sealed class State
        {
            public Graph Input { get; }
            public State? Parent { get; private set; }
            public ImmutableHashSet<Edge> Next { get; private set; } = [];
            public ImmutableHashSet<Edge> OneWay { get; private set; } = [];
            public ImmutableHashSet<Node> SpareItems { get; private set; } = [];
            public ImmutableHashSet<Node> Visited { get; private set; } = [];
            // Rooms the player must have been through before this subgraph began. They count towards
            // edge requirements but are not visited here, so a way back into one is still followed.
            public ImmutableHashSet<Node> Guaranteed { get; private set; } = [];
            public ImmutableHashSet<Edge> Crossed { get; private set; } = [];
            public ImmutableMultiSet<Key> Keys { get; private set; } = ImmutableMultiSet<Key>.Empty;
            public ImmutableOneToManyDictionary<Node, Key> ItemToKey { get; private set; } = ImmutableOneToManyDictionary<Node, Key>.Empty;
            public ImmutableList<string> Log { get; private set; } = [];

            public State(Graph input)
            {
                Input = input;
            }

            private State(State state)
            {
                Parent = state.Parent;
                Input = state.Input;
                Next = state.Next;
                OneWay = state.OneWay;
                SpareItems = state.SpareItems;
                Visited = state.Visited;
                Guaranteed = state.Guaranteed;
                Crossed = state.Crossed;
                Keys = state.Keys;
                ItemToKey = state.ItemToKey;
                Log = state.Log;
            }

            public State Clear(IEnumerable<Node> guaranteed, IEnumerable<Key> keys, IEnumerable<Edge> next)
            {
                var result = new State(this)
                {
                    Visited = [],
                    Guaranteed = ImmutableHashSet<Node>.Empty.Union(guaranteed),
                    Keys = ImmutableMultiSet<Key>.Empty.AddRange(keys),
                    Next = ImmutableHashSet<Edge>.Empty.Union(next),
                    OneWay = [],
                    SpareItems = []
                };
                return result;
            }

            public State Fork(IEnumerable<Node> guaranteed, IEnumerable<Key> keys, IEnumerable<Edge> next)
            {
                var result = new State(this)
                {
                    Parent = this,
                    Visited = [],
                    Guaranteed = ImmutableHashSet<Node>.Empty.Union(guaranteed),
                    Keys = ImmutableMultiSet<Key>.Empty.AddRange(keys),
                    Next = ImmutableHashSet<Edge>.Empty.Union(next),
                    OneWay = [],
                    SpareItems = []
                };
                return result;
            }

            public State Cross(Edge edge)
            {
                var result = new State(this);
                result.Crossed = Crossed.Add(edge);
                return result;
            }

            public State RemoveOneWay(Edge edge)
            {
                var result = new State(this);
                result.OneWay = OneWay.Remove(edge);
                return result;
            }

            public State AddOneWay(Edge edge)
            {
                var result = new State(this);
                result.OneWay = OneWay.Add(edge);
                return result;
            }

            private State Join(State joinParent)
            {
                var result = new State(this);
                var curr = this;
                var depth = Depth;
                do
                {
                    curr = curr.Parent;
                    if (curr == null)
                        throw new ArgumentException("Parent to join with not found", nameof(joinParent));

                    result.Visited = result.Visited.Union(curr.Visited);
                    result.Guaranteed = result.Guaranteed.Union(curr.Guaranteed);
                    result.Crossed = result.Crossed.Union(curr.Crossed);
                    result.Keys = result.Keys.AddRange(curr.Keys);
                    result.Next = result.Next.Union(curr.Next);
                    result.OneWay = result.OneWay.Union(curr.OneWay);
                    result.SpareItems = result.SpareItems.Union(curr.SpareItems);
                    result.Log = result.Log.Add(TransformLogMessage(depth, "Join back to parent"));

                    foreach (var si in result.SpareItems)
                    {
                        if (result.ItemToKey.TryGetValue(si, out var k))
                        {
                            throw new Exception();
                        }
                    }

                    depth--;
                } while (curr != joinParent);
                result.Parent = joinParent.Parent;
                return result;
            }

            public State VisitNode(Node node)
            {
                // Can we join
                {
                    var parent = Parent;
                    while (parent != null)
                    {
                        if (parent.Visited.Contains(node))
                        {
                            return Join(parent);
                        }
                        parent = parent.Parent;
                    }
                }

                var result = new State(this);
                result.Visited = Visited.Add(node);
                if (node.Kind == NodeKind.Item)
                {
                    if (ItemToKey.TryGetValue(node, out var key))
                    {
                        result.Keys = Keys.Add(key);
                    }
                    else
                    {
                        result.SpareItems = SpareItems.Add(node);
                    }
                }

                var edges = Input.GetApplicableEdgesFrom(node)
                    .Where(x => !result.IsEdgeVisited(x))
                    .ToArray();

                result.Next = Next.Union(edges);
                result.Log = Log.Add(TransformLogMessage($"Visit node: {node}"));
                return result;
            }

            // Whether any edge is left to open. A door back into a room passed before this subgraph began
            // is not: that room was dealt with where it was visited. Nor is one into a room already reached
            // another way, unless it needs a key, since every lock gets its key placed.
            public bool HasEdgesLeft => Next.Any(x => !IsFinished(x));

            private bool IsFinished(Edge edge)
            {
                var far = Visited.Contains(edge.Source) ? edge.Destination : edge.Source;
                if (Visited.Contains(far))
                    return !edge.RequiredKeys.Any();
                return Guaranteed.Contains(far);
            }

            private bool IsEdgeVisited(Edge edge)
            {
                return (Visited.Contains(edge.Source) || IsBehind(edge.Source)) &&
                    (Visited.Contains(edge.Destination) || IsBehind(edge.Destination));
            }

            // A guaranteed room that no enclosing subgraph has visited was passed before a no return edge.
            // It is behind the player, so it is not explored again. One an enclosing subgraph has visited
            // is still walked into, to join back to it.
            public bool IsBehind(Node node)
            {
                if (!Guaranteed.Contains(node) || Visited.Contains(node))
                    return false;
                for (var parent = Parent; parent != null; parent = parent.Parent)
                {
                    if (parent.Visited.Contains(node))
                        return false;
                }
                return true;
            }

            public State PlaceKey(Node item, Key key)
            {
                var result = new State(this);
                result.SpareItems = SpareItems.Remove(item);
                result.ItemToKey = ItemToKey.Add(item, key);
                result.Keys = Keys.Add(key);
                result.Log = Log.Add(TransformLogMessage($"Place {key} at {item}"));
                return result;
            }

            public State UseKey(Edge unlock, params Key[] keys)
            {
                var result = new State(this);
                result.Next = Next.Remove(unlock);
                result.Keys = Keys.RemoveMany(keys);
                return result;
            }

            public State AddLog(string message)
            {
                var state = new State(this);
                state.Log = Log.Add(TransformLogMessage(message));
                return state;
            }

            private string TransformLogMessage(string message) => TransformLogMessage(Depth, message);

            private string TransformLogMessage(int depth, string message)
            {
                return new string(' ', depth * 2) + message;
            }

            public int Depth
            {
                get
                {
                    var depth = 0;
                    var p = Parent;
                    while (p != null)
                    {
                        depth++;
                        p = p.Parent;
                    }
                    return depth;
                }
            }

            public string ToMermaid(bool useLabels = false, bool includeItems = true)
            {
                var visited = new HashSet<Node>();
                var s = this;
                while (s != null)
                {
                    visited.UnionWith(s.Visited);
                    s = s.Parent;
                }
                return Input.ToMermaid(useLabels, includeItems, Visited);
            }
        }
    }
}
