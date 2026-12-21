#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using IntelOrca.Biohazard.BioRand.Routing;
using Xunit;

namespace IntelOrca.Biohazard.BioRand.Common.Tests
{
    /// <summary>
    /// Measures where the route finder puts keys whose doors are open from the start but whose keys
    /// could just as well be found much later. By default the route finder tends to open such doors
    /// first, so their keys land in the few spots reachable at the start.
    /// </summary>
    public class TestRoutingFrontLoading
    {
        private const int Seeds = 200;

        private readonly ITestOutputHelper _output;

        public TestRoutingFrontLoading(ITestOutputHelper output)
        {
            _output = output;
        }

        /// <summary>
        /// A start room with a few spots, then a hub with four locked side rooms (one spot each) and a
        /// gate (two locked doors in a row) into a large area. A side key can go anywhere but its own
        /// side room, so 7 of the 48 spots it may go in (15%) are reachable before the gate.
        /// </summary>
        private sealed class HubGraph
        {
            private const int StartSpots = 4;
            private const int LateSpots = 40;
            private const int SideRooms = 4;

            public Graph Graph { get; }
            public Key[] SideKeys { get; }
            public HashSet<Node> EarlySpots { get; } = [];
            public HashSet<Node> LateAreaSpots { get; } = [];
            public Node Late { get; }
            public Key RoomKey { get; }
            public Key ExitKey { get; }

            /// <param name="roomRequirement">
            /// Adds a vault off the hub that needs a key and the room LATE.
            /// </param>
            /// <param name="castGate">
            /// The first gate takes a key that only fits the spot in side room 0, as a key made from a
            /// mold would. Side room 0 then leads on, though only one spot is behind it.
            /// </param>
            /// <param name="twoGates">
            /// A second door, with its own key, also leads from the hub straight into the corridor.
            /// </param>
            /// <param name="noReturnExit">
            /// A locked door from the hub leads to a lobby with one spot, and on through a no return edge
            /// to a final area of 40 spots.
            /// </param>
            public HubGraph(bool roomRequirement = false, bool castGate = false, bool twoGates = false, bool noReturnExit = false)
            {
                var b = new GraphBuilder();
                var start = b.Room("START");
                var hub = b.Room("HUB");
                var corridor = b.Room("CORRIDOR");
                var late = b.Room("LATE");
                Late = late;
                var gate1 = castGate ? b.Key("CAST KEY", 2) : b.Key("GATE 1", 1);
                var gate2 = b.Key("GATE 2", 1);
                SideKeys = Enumerable.Range(0, SideRooms).Select(i => b.Key($"SIDE KEY {i}", 1)).ToArray();
                RoomKey = b.Key("ROOM KEY", 1);
                ExitKey = b.Key("EXIT KEY", 1);

                for (var i = 0; i < StartSpots; i++)
                    EarlySpots.Add(b.Item($"START {i}", 1, start));
                b.Door(start, hub);
                for (var i = 0; i < SideRooms; i++)
                {
                    var side = b.Room($"SIDE {i}");
                    b.Door(hub, side, SideKeys[i]);
                    var group = castGate && i == 0 ? 2 : 1;
                    EarlySpots.Add(b.Item($"SIDE {i} SPOT", group, side));
                }
                if (roomRequirement)
                {
                    var vault = b.Room("VAULT");
                    b.Door(hub, vault, RoomKey, late);
                    b.Item("VAULT SPOT", 1, vault);
                }
                b.Door(hub, corridor, gate1);
                if (twoGates)
                {
                    var hall = b.Room("HALL");
                    b.Door(hub, hall, b.Key("GATE 1B", 1));
                    b.Door(hall, corridor);
                }
                if (noReturnExit)
                {
                    var lobby = b.Room("LOBBY");
                    var final = b.Room("FINAL");
                    b.Door(hub, lobby, ExitKey);
                    EarlySpots.Add(b.Item("LOBBY SPOT", 1, lobby));
                    b.NoReturn(lobby, final);
                    for (var i = 0; i < LateSpots; i++)
                        b.Item($"FINAL {i} SPOT", 1, final);
                }
                b.Item("CORRIDOR SPOT", 1, corridor);
                b.Door(corridor, late, gate2);
                for (var i = 0; i < LateSpots; i++)
                {
                    var room = b.Room($"LATE {i}");
                    b.Door(late, room);
                    LateAreaSpots.Add(b.Item($"LATE {i} SPOT", 1, room));
                }
                Graph = b.ToGraph();
            }
        }

        /// <summary>
        /// The share of side keys placed before the gate, over many seeds. Every route must be complete
        /// and leave no way to get stuck.
        /// </summary>
        private double MeasureEarlySideKeys(HubGraph graph, RouteFinderOptions? options, IEnumerable<Key> keys)
        {
            var early = 0;
            var late = 0;
            var total = 0;
            for (var seed = 0; seed < Seeds; seed++)
            {
                var route = new RouteFinder(seed, options).Find(graph.Graph, TestContext.Current.CancellationToken);
                Assert.True(route.AllNodesVisited, $"Seed {seed} left a door locked");
                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                foreach (var key in keys)
                {
                    var spot = Assert.Single(route.GetItemsContainingKey(key));
                    if (graph.EarlySpots.Contains(spot))
                        early++;
                    if (graph.LateAreaSpots.Contains(spot))
                        late++;
                    total++;
                }
            }
            var result = (double)early / total;
            _output.WriteLine($"bias {options?.DoorOrderBias ?? 0}: side keys before the gate {result:P1}, in the late area {(double)late / total:P1}");
            return result;
        }

        /// <summary>
        /// Without a bias, most side keys are placed before the gate (69%, against 15% of their spots).
        /// A tripwire: the default must not change, as games rely on each seed giving the same route.
        /// </summary>
        [Fact]
        public void SideKeys_Default_MostlyBeforeTheGate()
        {
            var graph = new HubGraph();
            var early = MeasureEarlySideKeys(graph, null, graph.SideKeys);
            Assert.InRange(early, 0.5, 1.0);
        }

        /// <summary>
        /// Measured: 0.5 gives 35%, 1 gives 16% (close to the 15% of spots), 2 gives 8%.
        /// </summary>
        [Theory]
        [InlineData(0.5, 0.45)]
        [InlineData(1.0, 0.25)]
        [InlineData(2.0, 0.15)]
        public void SideKeys_DoorOrderBias_SpreadPastTheGate(double bias, double maxEarly)
        {
            var graph = new HubGraph();
            var early = MeasureEarlySideKeys(graph, new RouteFinderOptions { DoorOrderBias = bias }, graph.SideKeys);
            Assert.InRange(early, 0.0, maxEarly);
        }

        /// <summary>
        /// Side room 0 holds the only spot for the key to the gate, so it must come first. The other side
        /// keys should still spread past the gate: that needs the bias to see that side room 0 leads on
        /// through the key made there, though only one spot is behind its door.
        /// </summary>
        [Fact]
        public void SideKeys_DoorOrderBias_FollowsAKeyMadeBehindADoor()
        {
            var graph = new HubGraph(castGate: true);
            var others = graph.SideKeys.Skip(1).ToArray();
            var before = MeasureEarlySideKeys(graph, null, others);
            var after = MeasureEarlySideKeys(graph, new RouteFinderOptions { DoorOrderBias = 2 }, others);
            Assert.InRange(before, 0.5, 1.0);
            Assert.InRange(after, 0.0, 0.2);
        }

        [Fact]
        public void DoorOrderBias_SameSeedSameRoute()
        {
            var graph = new HubGraph(roomRequirement: true, castGate: true);
            var options = new RouteFinderOptions { DoorOrderBias = 1.5 };
            for (var seed = 0; seed < 20; seed++)
            {
                var a = new RouteFinder(seed, options).Find(graph.Graph, TestContext.Current.CancellationToken);
                var b = new RouteFinder(seed, options).Find(graph.Graph, TestContext.Current.CancellationToken);
                Assert.Equal(a.Log, b.Log);
            }
        }

        /// <summary>
        /// Two doors lead into the large area, so neither is the only way in. Each still has to count for
        /// the area it opens by itself, or the side rooms win and their keys land early.
        /// </summary>
        [Fact]
        public void SideKeys_DoorOrderBias_TwoWaysIntoTheLargeArea()
        {
            var graph = new HubGraph(twoGates: true);
            var before = MeasureEarlySideKeys(graph, null, graph.SideKeys);
            var after = MeasureEarlySideKeys(graph, new RouteFinderOptions { DoorOrderBias = 2 }, graph.SideKeys);
            Assert.InRange(after, 0.0, Math.Min(0.2, before));
        }

        /// <summary>
        /// The door to a no return exit leads to one spot before the exit; the area past the exit is routed
        /// on its own, after every door here, so the bias must not count it and pull the exit key early.
        /// </summary>
        [Fact]
        public void NoReturnExit_DoorOrderBias_DoesNotPullTheExitKeyEarly()
        {
            var graph = new HubGraph(noReturnExit: true);
            var before = MeasureEarlySideKeys(graph, null, [graph.ExitKey]);
            var after = MeasureEarlySideKeys(graph, new RouteFinderOptions { DoorOrderBias = 2 }, [graph.ExitKey]);
            Assert.True(after <= before, $"Exit key before the gate: {after:P1} with the bias, {before:P1} without");
        }

        /// <summary>
        /// A one way edge into a dead end drops the doors still to open before it, yet the route counts as
        /// complete: an old fault. Deferring the door that needs a room makes the route finder take the
        /// one way edge first, so the bias must fall back to the default order when its route does not solve.
        /// </summary>
        [Fact]
        public void DoorOrderBias_SolvesEverySeedTheDefaultSolves()
        {
            var b = new GraphBuilder();
            var start = b.Room("START");
            var r = b.Room("R");
            var deadEnd = b.Room("DEAD END");
            var x = b.Room("X");
            var k0 = b.Key("K0", 1);
            var k1 = b.Key("K1", 1);
            b.Item("SLOT 1", 1, start);
            b.Item("SLOT 2", 1, start);
            b.Item("SLOT 3", 1, start);
            b.Door(start, r, k1);
            b.OneWay(r, deadEnd);
            b.Door(start, x, k0, r);
            b.Item("X SPOT", 1, x);
            var graph = b.ToGraph();
            var options = new RouteFinderOptions { DoorOrderBias = 2 };
            var solved = 0;
            for (var seed = 0; seed < 50; seed++)
            {
                if (new RouteFinder(seed).Find(graph, TestContext.Current.CancellationToken).Solve() != RouteSolverResult.Ok)
                    continue;
                solved++;
                Assert.Equal(RouteSolverResult.Ok, new RouteFinder(seed, options).Find(graph, TestContext.Current.CancellationToken).Solve());
            }
            Assert.NotEqual(0, solved);
        }

        /// <summary>
        /// Without a bias, routes are exactly those of the route finder before the option was added, on
        /// graphs with and without doors that need rooms. Hashes recorded from version 1.6.4.
        /// </summary>
        [Fact]
        public void Default_SameRoutesAsBefore()
        {
            var plain = HashLogs(new HubGraph().Graph);
            var rooms = HashLogs(new HubGraph(roomRequirement: true, castGate: true, noReturnExit: true).Graph);
            Assert.Equal("2D7368FBDB70976D3DF256C2B548BF9EB3D4C0044BC5C5E8115765126435E4DD", plain);
            Assert.Equal("884FF49D44B53587CC084E087C22BF32C2B9287398FE6841BE43FF5A3E7E2607", rooms);

            static string HashLogs(Graph graph)
            {
                var logs = Enumerable.Range(0, 50).Select(seed => new RouteFinder(seed).Find(graph, TestContext.Current.CancellationToken).Log);
                var bytes = System.Text.Encoding.UTF8.GetBytes(string.Join("\n", logs));
                return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            }
        }

        /// <summary>
        /// The door back from the fork needs K and the room R, which is only reached inside the fork, and K
        /// only fits a spot at the start. The fork cannot place K, so K has to be placed before R is reached.
        /// Deferring the door must not stop that.
        /// </summary>
        [Fact]
        public void RoomRequirement_KeyOnlyPlaceableBeforeAFork()
        {
            var b = new GraphBuilder();
            var start = b.Room("START");
            var fork = b.Room("FORK");
            var r = b.Room("R");
            var back = b.Room("RETURN HALL");
            var a = b.Key("A", 1);
            var k = b.Key("K", 2);
            var slotK = b.Item("SLOT K", 2, start);
            b.Item("SLOT A", 1, start);
            b.OneWay(start, fork, a, slotK);
            b.Door(fork, r);
            b.Door(r, back);
            b.Door(back, start, k, r);
            var graph = b.ToGraph();
            for (var seed = 0; seed < 20; seed++)
            {
                foreach (var bias in new[] { 0.0, 2.0 })
                {
                    var route = new RouteFinder(seed, new RouteFinderOptions { DoorOrderBias = bias }).Find(graph, TestContext.Current.CancellationToken);
                    Assert.True(route.AllNodesVisited, $"Seed {seed}, bias {bias} left a door locked");
                    Assert.Equal(RouteSolverResult.Ok, route.Solve());
                    Assert.Equal(slotK, Assert.Single(route.GetItemsContainingKey(k)));
                }
            }
        }

        /// <summary>
        /// A coin opens R, and a second coin opens a vault that also needs R. With the bias on, the second
        /// coin is placed once R is reached, not reserved alongside the first.
        /// </summary>
        [Fact]
        public void RoomRequirement_SharedConsumablePlacedOnceRoomReached()
        {
            var b = new GraphBuilder();
            var start = b.Room("START");
            var r = b.Room("R");
            var vault = b.Room("VAULT");
            var coin = b.Key("COIN", 1, KeyKind.Consumable);
            b.Item("SLOT 1", 1, start);
            b.Item("SLOT 2", 1, start);
            b.Item("SLOT 3", 1, r);
            b.Door(start, r, coin);
            b.Door(start, vault, coin, r);
            var graph = b.ToGraph();
            for (var seed = 0; seed < 50; seed++)
            {
                var route = new RouteFinder(seed, new RouteFinderOptions { DoorOrderBias = 1 }).Find(graph, TestContext.Current.CancellationToken);
                Assert.True(route.AllNodesVisited);
                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                var lines = route.Log.Split('\n').Select(x => x.Trim()).ToList();
                var visitR = lines.FindIndex(x => x == $"Visit node: {r}");
                var lastCoin = lines.FindLastIndex(x => x.StartsWith($"Place {coin} at "));
                Assert.True(visitR < lastCoin, $"Seed {seed}: both coins placed before {r} was reached");
            }
        }

        /// <summary>
        /// The four coin slots also fit the gate key, so a route fails when every retry puts the gate key
        /// in one. The bias changes how the retries fall, so it must not lose a seed the default completes.
        /// </summary>
        [Fact]
        public void DoorOrderBias_CompletesEverySeedTheDefaultDoes()
        {
            var b = new GraphBuilder();
            var start = b.Room("START");
            var gate = b.Room("GATE");
            var end = b.Room("END");
            var side = b.Room("SIDE");
            var gateKey = b.Key("GATE KEY", 1);
            var coin = b.Key("COIN", 2, KeyKind.Consumable);
            var sideKey = b.Key("SIDE KEY", 4);
            for (var i = 0; i < 4; i++)
                b.Item($"COIN SLOT {i}", 3, start);
            b.Item("GATE SLOT", 1, start);
            b.Door(start, gate, gateKey);
            b.Door(gate, end, coin, coin, coin, coin);
            b.Door(start, side, sideKey);
            b.Item("SIDE KEY SLOT", 4, end);
            b.Item("SIDE SLOT", 1, side);
            for (var i = 0; i < 5; i++)
                b.Item($"LATE SLOT {i}", 1, end);
            var graph = b.ToGraph();
            var options = new RouteFinderOptions { DoorOrderBias = 3 };
            var lost = Enumerable.Range(0, 40)
                .Where(seed => new RouteFinder(seed).Find(graph, TestContext.Current.CancellationToken).AllNodesVisited)
                .Where(seed => !new RouteFinder(seed, options).Find(graph, TestContext.Current.CancellationToken).AllNodesVisited)
                .ToArray();
            Assert.True(lost.Length == 0, $"Seeds the default completes but the bias does not: {string.Join(", ", lost)}");
        }

        [Theory]
        [InlineData(-1.0)]
        [InlineData(double.NaN)]
        [InlineData(double.PositiveInfinity)]
        public void DoorOrderBias_RejectsInvalidValues(double bias)
        {
            var graph = new HubGraph().Graph;
            Assert.Throws<ArgumentOutOfRangeException>(() => new RouteFinder(0, new RouteFinderOptions { DoorOrderBias = bias }).Find(graph, TestContext.Current.CancellationToken));
        }

        [Fact]
        public void DoorOrderBias_LargeValuesStillOrderByWeight()
        {
            var graph = new HubGraph();
            var early = MeasureEarlySideKeys(graph, new RouteFinderOptions { DoorOrderBias = 2000 }, graph.SideKeys);
            Assert.InRange(early, 0.0, 0.15);
        }

        /// <summary>
        /// With the bias on, a door that needs a key and a room only gets its key once that room is reached,
        /// rather than from the spots reachable before.
        /// </summary>
        [Fact]
        public void RoomRequirement_KeyPlacedOnlyOnceRoomReached()
        {
            var graph = new HubGraph(roomRequirement: true);
            var placedEarly = new List<int>();
            var late = 0;
            for (var seed = 0; seed < Seeds; seed++)
            {
                var route = new RouteFinder(seed, new RouteFinderOptions { DoorOrderBias = 1 }).Find(graph.Graph, TestContext.Current.CancellationToken);
                Assert.True(route.AllNodesVisited);
                Assert.Equal(RouteSolverResult.Ok, route.Solve());

                var lines = route.Log.Split('\n').Select(x => x.Trim()).ToList();
                var visitLate = lines.FindIndex(x => x == $"Visit node: {graph.Late}");
                var placeKey = lines.FindIndex(x => x.StartsWith($"Place {graph.RoomKey} at "));
                Assert.True(visitLate != -1 && placeKey != -1);
                if (placeKey < visitLate)
                    placedEarly.Add(seed);
                if (graph.LateAreaSpots.Contains(Assert.Single(route.GetItemsContainingKey(graph.RoomKey))))
                    late++;
            }
            _output.WriteLine($"room key placed before the room was reached: {placedEarly.Count}/{Seeds}, in the late area: {(double)late / Seeds:P1}");
            Assert.True(placedEarly.Count == 0, $"{graph.RoomKey} placed before {graph.Late} was reached, seeds: {string.Join(", ", placedEarly)}");
        }
    }
}
