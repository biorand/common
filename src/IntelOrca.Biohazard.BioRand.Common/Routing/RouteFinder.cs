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
        private readonly RouteFinderOptions _options = new RouteFinderOptions();

        public RouteFinder(int? seed = null, RouteFinderOptions? options = null)
        {
            if (seed != null)
                _rng = new Random(seed.Value);
            if (options != null)
                _options = options;
        }

        public Route Find(Graph input, CancellationToken ct = default)
        {
            var state = new State(input);
            state = DoSubgraph(_options, state, input.Start, _rng, false, 0, ct);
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
            var edgeToRequiredKeys = SortEdgesWithRequirements(rng, state);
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

        private static List<Key>[] SortEdgesWithRequirements(Random rng, State state)
        {
            var next = Shuffle(rng, state.Next
                .OrderBy(x => x)
                .Select(x => GetRequiredKeys(state, x))
                .Where(x => x.Count != 0));
            Array.Sort(next, Compare);
            return next;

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

        private static List<Key> GetRequiredKeys(State state, Edge edge)
        {
            var required = GetMissingKeys(state, state.Keys, edge);
            var newKeys = state.Keys.AddRange(required);
            foreach (var n in state.Next.OrderBy(x => x))
            {
                if (n.Equals(edge))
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
