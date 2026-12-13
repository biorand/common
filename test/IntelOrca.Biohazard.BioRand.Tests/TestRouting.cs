using System;
using System.ComponentModel;
using System.Linq;
using IntelOrca.Biohazard.BioRand.Routing;
using Xunit;

namespace IntelOrca.Biohazard.BioRand.Common.Tests
{
    public class TestRouting
    {
        private const int Retries = 100;

        private readonly ITestOutputHelper _output;

        public TestRouting(ITestOutputHelper output)
        {
            _output = output;
        }

        /// <summary>
        /// Tests an OR gate, i.e. two entrances to a room.
        /// </summary>
        [Fact]
        public void AltWaysInSameRoom()
        {
            var builder = new DependencyGraphBuilder();
            var room0 = builder.AndGate("ROOM 0");
            var room1 = builder.AndGate("ROOM 1", room0);
            var room2 = builder.AndGate("ROOM 2", room0);
            var room3 = builder.OrGate("ROOM 3", room1, room2);
            var route = builder.GenerateRoute();
            Assert.True(route.AllNodesVisited);
        }

        /// <summary>
        /// A simple 3 room map with items and keys.
        /// </summary>
        [Fact]
        public void Basic()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.ReusuableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(1, "KEY 1");

                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0.A", room0);
                var item0b = builder.Item(1, "ITEM 0.B", room0);

                var room1 = builder.AndGate("ROOM 1", room0, key0);
                var item1a = builder.Item(1, "ITEM 1.A", room1);

                var room2 = builder.AndGate("ROOM 2", room1, key1);
                var route = builder.GenerateRoute(i);

                AssertKeyOnce(route, key0, item0a, item0b);
                AssertKeyOnce(route, key1, item0a, item0b, item1a);
                Assert.Equal((RouteSolverResult)0, route.Solve());
            }
        }

        /// <summary>
        /// A door that can only be opened from one side.
        /// </summary>
        [Fact]
        public void BlockedDoor()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key0 = builder.Key("KEY 0", 1);
                var key1 = builder.Key("KEY 1", 1);
                var room0 = builder.Room("ROOM 0");
                var room1 = builder.Room("ROOM 1");
                var room2 = builder.Room("ROOM 2");
                var room3 = builder.Room("ROOM 3");
                var item1 = builder.Item("ITEM 1", 1, room1);
                var item2 = builder.Item("ITEM 2", 1, room2);
                builder.BlockedDoor(room0, room1, key0);
                builder.BlockedDoor(room1, room2);
                builder.Door(room1, room3, key1);
                builder.Door(room2, room0);
                var route = builder.GenerateRoute(i);
                AssertKeyOnce(route, key0, item2);
                AssertKeyOnce(route, key1, item1);
                Assert.Equal(RouteSolverResult.Ok, route.Solve());
            }
        }

        [Fact]
        public void KeyBehindKey()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.ReusuableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(1, "KEY 1");
                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0.A", room0);
                var item0b = builder.Item(1, "ITEM 0.B", room0);
                var item0c = builder.Item(1, "ITEM 0.C", room0, key0);
                var room1 = builder.AndGate("ROOM 1", room0, key0, key1);

                var route = builder.GenerateRoute(i);

                AssertKeyOnce(route, key0, item0a, item0b);
                AssertKeyOnce(route, key1, item0a, item0b, item0c);
                Assert.True(route.AllNodesVisited);
            }
        }

        /// <summary>
        /// An edge case where the keys must be placed in a certain order,
        /// otherwise we run out of accessible item nodes for all the keys.
        /// </summary>
        [Fact]
        public void KeyOrderMatters()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.ReusuableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(1, "KEY 1");
                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0.A", room0);
                var item0b = builder.Item(1, "ITEM 0.B", room0, key0);
                var room1 = builder.AndGate("ROOM 1", room0, key0, key1);

                var route = builder.GenerateRoute(i);

                AssertKeyOnce(route, key0, item0a);
                AssertKeyOnce(route, key1, item0b);
                Assert.True(route.AllNodesVisited);
            }
        }

        /// <summary>
        /// Test that when we fulfill a key, we don't add its edges to the next list.
        /// This prevents cases where we place keys prematurely before we require them.
        /// </summary>
        [Fact]
        public void NoKey()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.ReusuableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(1, "KEY 1");
                var key2 = builder.ReusuableKey(1, "KEY 2");
                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0.A", room0);
                var item0b = builder.Item(1, "ITEM 0.B", room0);
                var room1 = builder.AndGate("ROOM 1", room0, key0);
                var room2 = builder.AndGate("ROOM 2", room1, key1);
                var room3 = builder.AndGate("ROOM 3", room2, key0, key2);
                var route = builder.GenerateRoute(i);

                Assert.False(route.AllNodesVisited);
            }
        }

        /// <summary>
        /// Tests a map with two segments where a key must be placed in both
        /// segments to prevent softlock if player does not collect key in first segment.
        /// </summary>
        [Fact]
        public void EnsureKeyPlacedAgain()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.ReusuableKey(1, "KEY 0");
                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0.A", room0);
                var room1 = builder.AndGate("ROOM 1", room0, key0);
                var room2 = builder.NoReturn("ROOM 2", room0);
                var item2a = builder.Item(1, "ITEM 2.A", room2);
                var room3 = builder.AndGate("ROOM 3", room2, key0);

                var route = builder.GenerateRoute(i);

                AssertItem(route, item0a, key0);
                AssertItem(route, item2a, key0);
                Assert.True(route.AllNodesVisited);
            }
        }

        /// <summary>
        /// Tests a map with two segments where a key only needs to be placed
        /// once as the key is required to get to the second segment.
        /// </summary>
        [Fact]
        public void EnsureKeyNotPlacedAgain()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.ReusuableKey(1, "KEY 0");
                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0.A", room0);
                var room1 = builder.NoReturn("ROOM 1", room0, key0);
                var item1a = builder.Item(1, "ITEM 1.A", room1);
                var room2 = builder.AndGate("ROOM 2", room1, key0);

                var route = builder.GenerateRoute(i);

                AssertItem(route, item0a, key0);
                AssertItemNotFulfilled(route, item1a);
                Assert.True(route.AllNodesVisited);
            }
        }

        /// <summary>
        /// Tests a map with two segments where a key to get another key
        /// only needs to be placed once.
        /// </summary>
        [Fact]
        public void EnsureNestedKeysNotPlacedAgain()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();
                var key0 = builder.ReusuableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(1, "KEY 1");
                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0.A", room0);
                var room1 = builder.AndGate("ROOM 1", room0);
                var item1a = builder.Item(1, "ITEM 1.A", room1, key0);
                var room2 = builder.NoReturn("ROOM 2", room1, key1);
                var room2a = builder.Item(1, "ITEM 2.A", room2);
                var room2b = builder.Item(1, "ITEM 2.B", room2);
                var room3 = builder.AndGate("ROOM 3", room2, key0);
                var room4 = builder.AndGate("ROOM 4", room3, key1);

                var route = builder.GenerateRoute(i);

                AssertKeyOnce(route, key0, item0a);
                AssertKeyOnce(route, key1, item1a);
                Assert.True(route.AllNodesVisited);
            }
        }

        /// <summary>
        /// Tests a map with two segments where k1 needs to be placed
        /// again because there are two paths leading to k0.
        /// </summary>
        [Fact]
        public void EnsureSemiNestedKeys()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();
                var key0 = builder.ReusuableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(1, "KEY 1");
                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0.A", room0);
                var room1 = builder.AndGate("ROOM 1", room0, key1);
                var item1a = builder.Item(1, "ITEM 1.A", room1);
                var room2 = builder.OrGate("ROOM 2", room0, room1);
                var room3 = builder.NoReturn("ROOM 3", room2, key0);
                var room3a = builder.Item(1, "ITEM 3.A", room3);
                var room3b = builder.Item(1, "ITEM 3.B", room3);
                var room4 = builder.AndGate("ROOM 5", room3, key0, key1);

                var route = builder.GenerateRoute(i);

                AssertKeyOnce(route, key0, item0a, item1a);
                AssertKeyQuantity(route, key1, 2);
                AssertItem(route, room3a, key1, null);
                AssertItem(route, room3b, key1, null);
                Assert.True(route.AllNodesVisited);
            }
        }

        /// <summary>
        /// Tests a map with two segments where k1 needs to be placed
        /// again because there are two paths leading to k0.
        /// </summary>
        [Fact]
        public void EnsureKeyToRequiredNodeNotPlacedAgain()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();
                var key0 = builder.ReusuableKey(1, "KEY 0");
                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0.A", room0);
                var room1 = builder.AndGate("ROOM 1", room0);
                var room2 = builder.AndGate("ROOM 2", room1, key0);
                var room3 = builder.NoReturn("ROOM 3", room1, room2);
                var item3a = builder.Item(1, "ITEM 3.A", room3);
                var room4 = builder.AndGate("ROOM 4", room3, key0);

                var route = builder.GenerateRoute(i);

                AssertKeyOnce(route, key0, item0a);
                Assert.True(route.AllNodesVisited);
            }
        }

        /// <summary>
        /// Tests a simple map with a one way edge.
        /// </summary>
        [Fact]
        public void BasicOneWay()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var room0 = builder.Room("ROOM 0");
                var room1 = builder.Room("ROOM 1");
                var room2 = builder.Room("ROOM 2");
                builder.Door(room0, room1);
                builder.Door(room1, room2);
                builder.OneWay(room0, room2);

                var route = builder.GenerateRoute(i);
                Assert.True(route.AllNodesVisited);
            }
        }

        /// <summary>
        /// Tests a map with a mini segment which can go back to main segment.
        /// </summary>
        [Fact]
        public void MiniSegment()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key0 = builder.Key("KEY 0", 1);
                var key1 = builder.Key("KEY 1", 1);

                var room1 = builder.Room("ROOM 1");
                var room2 = builder.Room("ROOM 2");
                var room3 = builder.Room("ROOM 3");
                var room4 = builder.Room("ROOM 4");
                var room5 = builder.Room("ROOM 5");
                var room6 = builder.Room("ROOM 6");

                var item2 = builder.Item("Item 2", 1, room2);
                var item3 = builder.Item("Item 3", 1, room3);

                builder.Door(room1, room2);
                builder.Door(room2, room5);
                builder.Door(room3, room4, key1);
                builder.Door(room3, room6, key0);
                builder.BlockedDoor(room4, room5);
                builder.OneWay(room1, room3);

                var route = builder.GenerateRoute(i);

                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, key0, item2);
                AssertKeyOnce(route, key1, item3);
            }
        }

        /// <summary>
        /// Tests a map with a two segments which you can go between.
        /// </summary>
        [Fact(Skip = "Failing")]
        public void CircularSegments()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.ReusuableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(2, "KEY 1");

                var room0 = builder.AndGate("ROOM 0");
                var room1 = builder.OneWay("ROOM 1", room0);
                var room2 = builder.AndGate("ROOM 2", room1);
                var room3 = builder.AndGate("ROOM 3", room0);
                var room4 = builder.AndGate("ROOM 4", room2);
                var room5 = builder.OrGate("ROOM 5", room3, builder.OneWay(null, room4));
                var room6 = builder.AndGate("ROOM 6", room2, key1);
                var room7 = builder.AndGate("ROOM 7", room3, key0);
                var item2 = builder.Item(1, "Item 2", room2);
                var item3 = builder.Item(2, "Item 3", room3);

                var route = builder.GenerateRoute(i);

                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, key0, item2);
                AssertKeyOnce(route, key1, item3);
            }
        }

        /// <summary>
        /// Tests a map with a mini segment which you do once then never
        /// return to.
        /// </summary>
        [Fact]
        public void SingleTimeMiniSegment()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key0 = builder.Key("KEY 0", 1);
                var key1 = builder.Key("KEY 1", 1);

                var room0 = builder.Room("ROOM 0");
                var room1 = builder.Room("ROOM 1");
                var room2 = builder.Room("ROOM 2");
                var room3 = builder.Room("ROOM 3");
                var room4 = builder.Room("ROOM 4");
                var room5 = builder.Room("ROOM 5");

                var item0 = builder.Item("ITEM 0", 1, room0);
                var item2 = builder.Item("ITEM 2", 1, room2);
                var item3 = builder.Item("ITEM 3", 1, room3, key1);

                builder.Door(room0, room1);
                builder.Door(room1, room4);
                builder.Door(room4, room5, key0);
                builder.OneWay(room1, room2);
                builder.Door(room2, room3);
                builder.NoReturn(room3, room4);

                var route = builder.GenerateRoute(i);

                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, key0, item0);
                AssertKeyOnce(route, key1, item2);
            }
        }

        /// <summary>
        /// Tests a one way edge into a segment whose way back needs a room only reached through a door in
        /// that segment. The fork must not take the room as already visited, whatever order the rooms were
        /// created in, or the key for that door can be skipped or placed behind it.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OneWay_LoopBackNeedingARoomPastTheFork(bool forkRoomsFirst)
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key0 = builder.Key("KEY 0", 1);

                var room0 = builder.Room("ROOM 0");
                Node room1, room2, room3;
                if (forkRoomsFirst)
                {
                    room2 = builder.Room("ROOM 2");
                    room3 = builder.Room("ROOM 3");
                    room1 = builder.Room("ROOM 1");
                }
                else
                {
                    room1 = builder.Room("ROOM 1");
                    room2 = builder.Room("ROOM 2");
                    room3 = builder.Room("ROOM 3");
                }
                var room4 = builder.Room("ROOM 4");
                var room5 = builder.Room("ROOM 5");

                var item0 = builder.Item("ITEM 0", 1, room0);
                var item4 = builder.Item("ITEM 4", 1, room4);
                var item5 = builder.Item("ITEM 5", 1, room0, room5);

                builder.Door(room0, room1);
                builder.OneWay(room1, room2);
                builder.Door(room2, room3, room5);
                builder.Door(room3, room1);
                builder.Door(room2, room4);
                builder.Door(room4, room5, key0);

                var route = builder.GenerateRoute(i);

                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                AssertKeyOnce(route, key0, item4);
            }
        }

        /// <summary>
        /// Tests a one way edge with a second way in that needs a room only reachable after the fork. That way
        /// in cannot be taken first, so the room the first way needs is still guaranteed in the fork.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OneWay_SecondWayInOnlyOpenAfterTheFork(bool forkRoomFirst)
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key0 = builder.Key("KEY 0", 1);

                var room0 = builder.Room("ROOM 0");
                var room1 = forkRoomFirst ? builder.Room("ROOM 1") : default;
                var room2 = builder.Room("ROOM 2");
                var room3 = builder.Room("ROOM 3");
                var room4 = builder.Room("ROOM 4");
                var room5 = builder.Room("ROOM 5");
                if (!forkRoomFirst)
                    room1 = builder.Room("ROOM 1");
                var room6 = builder.Room("ROOM 6");

                var item5 = builder.Item("ITEM 5", 1, room5);

                builder.Door(room0, room2);
                builder.Door(room2, room4);
                builder.OneWay(room2, room1, room4);
                builder.Door(room2, room3, room5);
                builder.OneWay(room3, room1);
                builder.BlockedDoor(room1, room5, room4);
                builder.Door(room5, room3);
                builder.BlockedDoor(room5, room6, key0);

                var route = builder.GenerateRoute(i);

                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                AssertKeyOnce(route, key0, item5);
            }
        }

        /// <summary>
        /// Tests a fork room with two ways in that both guarantee a room, without both naming it: one way
        /// requires it, the other passes through it ("mixed"), or the two require different rooms that each
        /// require it ("transitive"). In "keyGated" the second way in needs a key whose only slot is past the
        /// fork, so the first way in, which requires the room, is the only way to arrive first.
        /// </summary>
        [Theory]
        [InlineData("mixed")]
        [InlineData("transitive")]
        [InlineData("keyGated")]
        public void OneWay_RoomGuaranteedByEveryWayIn(string variant)
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key0 = builder.Key("KEY 0", 1);

                var roomS = builder.Room("S");
                var roomR = builder.Room("R");
                var roomF = builder.Room("F");
                var roomP = builder.Room("P");
                var roomQ = builder.Room("Q");
                var roomG = builder.Room("G");
                var roomX = builder.Room("X");
                var item = builder.Item("ITEM", 1, roomG);

                builder.Door(roomS, roomR);
                if (variant == "keyGated")
                {
                    builder.BlockedDoor(roomS, roomP);
                    builder.BlockedDoor(roomP, roomQ, key0);
                }
                else
                {
                    builder.BlockedDoor(roomR, roomP);
                    builder.BlockedDoor(roomP, roomQ);
                }
                if (variant == "transitive")
                {
                    var roomA = builder.Room("A");
                    var roomZ = builder.Room("Z");
                    builder.Door(roomS, roomA, roomR);
                    builder.Door(roomS, roomZ, roomR);
                    builder.OneWay(roomP, roomF, roomA);
                    builder.OneWay(roomQ, roomF, roomZ);
                }
                else
                {
                    builder.OneWay(roomP, roomF, roomR);
                    builder.OneWay(roomQ, roomF);
                }
                builder.BlockedDoor(roomF, roomG, roomR);
                builder.BlockedDoor(roomG, roomX, key0);
                builder.BlockedDoor(roomX, roomP);

                var route = builder.GenerateRoute(i);

                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                AssertKeyOnce(route, key0, item);
            }
        }

        /// <summary>
        /// Tests a fork that must walk back into a room it has already passed through, R, to get home.
        /// The only slot for the key is past the fork, and the door back to R needs that key.
        /// </summary>
        [Fact]
        public void OneWay_ReturnThroughARoomPassedBeforeTheFork()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key = builder.Key("K", 1);

                var roomS = builder.Room("S");
                var roomR = builder.Room("R");
                var roomP = builder.Room("P");
                var roomF = builder.Room("F");
                var roomX = builder.Room("X");
                var item = builder.Item("I", 1, roomF);

                builder.Door(roomS, roomR);
                builder.Door(roomR, roomP);
                builder.OneWay(roomP, roomF);
                builder.BlockedDoor(roomF, roomR, key);
                builder.Door(roomS, roomX, roomR, key);

                var route = builder.GenerateRoute(i);

                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, key, item);
            }
        }

        /// <summary>
        /// Tests a no return edge that requires an item holding a reusable key. The key is picked up with
        /// the item, so it must be carried past the no return edge.
        /// </summary>
        [Fact]
        public void NoReturn_RequiredItemCarriesItsKey()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key = builder.Key("K", 1);

                var roomS = builder.Room("S");
                var roomT = builder.Room("T");
                var roomF = builder.Room("F");
                var roomZ = builder.Room("Z");
                var item = builder.Item("I", 1, roomS);

                builder.Door(roomS, roomT, key);
                builder.NoReturn(roomS, roomF, item);
                builder.BlockedDoor(roomF, roomZ, key);

                var route = builder.GenerateRoute(i);

                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, key, item);
            }
        }

        /// <summary>
        /// Tests a fork whose only key is placed behind a room, R. Another empty slot could hold the key,
        /// but the key has only one copy and it is already placed, so the fork can count on R.
        /// </summary>
        [Fact]
        public void OneWay_PlacedKeyHasNoSecondCopy()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var keyK = builder.Key("K", 1);
                var keyG = builder.Key("G", 2);

                var roomS = builder.Room("S");
                var roomR = builder.Room("R");
                var roomF = builder.Room("F");
                var roomZ = builder.Room("Z");
                var itemI = builder.Item("I", 1, roomS, roomR);
                var itemI2 = builder.Item("I2", 1, roomS, keyG);
                var itemI3 = builder.Item("I3", 2, roomS);

                builder.Door(roomS, roomR);
                builder.OneWay(roomS, roomF, keyK);
                builder.BlockedDoor(roomF, roomZ, roomR);
                builder.BlockedDoor(roomZ, roomS);

                var route = builder.GenerateRoute(i);

                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, keyK, itemI);
                AssertKeyOnce(route, keyG, itemI3);
            }
        }

        /// <summary>
        /// Tests a fork whose way in and way on both require the start room.
        /// </summary>
        [Fact]
        public void OneWay_ForkRequiresTheStartRoom()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var roomS = builder.Room("S");
                var roomF = builder.Room("F");
                var roomZ = builder.Room("Z");

                builder.OneWay(roomS, roomF, roomS);
                builder.Door(roomF, roomZ, roomS);

                var route = builder.GenerateRoute(i);

                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                Assert.True(route.AllNodesVisited);
            }
        }

        /// <summary>
        /// Tests forks that require the start room, where losing that guarantee makes the
        /// second fork place a key the first fork already placed.
        /// </summary>
        [Fact]
        public void OneWay_StartRoomGuaranteeKeepsKeyPlacedOnce()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key = builder.Key("K");

                var roomS = builder.Room("S");
                var roomA = builder.Room("A");
                var roomDirect = builder.Room("Direct");
                var roomKeyed = builder.Room("Keyed");
                var itemLocked = builder.Item("Locked", roomDirect, key);
                builder.Item("Before", roomA);
                builder.Item("After", roomDirect);

                builder.OneWay(roomS, roomA, roomS);
                builder.OneWay(roomA, roomDirect, roomS);
                builder.OneWay(roomA, roomKeyed, key);
                builder.OneWay(roomKeyed, roomDirect);
                builder.BlockedDoor(roomDirect, roomS, itemLocked);

                var route = builder.GenerateRoute(i);

                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                Assert.True(route.AllNodesVisited);
                AssertKeyQuantity(route, key, 1);
            }
        }

        /// <summary>
        /// Tests a fork with a door back to a room before it that needs an item the fork cannot count on.
        /// That door is not work left to do, so the no return exit is still followed.
        /// </summary>
        [Fact]
        public void NoReturn_ExitPastAReturnDoorThatStaysShut()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key = builder.Key("K");

                var roomS = builder.Room("S");
                var roomA = builder.Room("A");
                var roomF = builder.Room("F");
                var roomExit = builder.Room("Exit");
                var itemI = builder.Item("I", roomA);
                var itemSlot = builder.Item("Slot", roomF);

                builder.Door(roomS, roomA);
                builder.OneWay(roomS, roomF, roomA);
                builder.BlockedDoor(roomF, roomA, itemI);
                builder.NoReturn(roomF, roomExit, key);

                var route = builder.GenerateRoute(i);

                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, key, itemSlot);
            }
        }

        /// <summary>
        /// Tests no return edges that lead round in a cycle to the start room. Once past them, the start room
        /// is behind the player and is not explored again.
        /// </summary>
        [Fact]
        public void NoReturn_CycleBackToTheStartRoom()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key = builder.Key("K", 1);

                var room0 = builder.Room("R0");
                var room1 = builder.Room("R1");
                var room2 = builder.Room("R2");
                var item0 = builder.Item("I0", 3, room2, room0);
                var item1 = builder.Item("I1", 3, room2);

                builder.Door(room0, room2);
                builder.NoReturn(room1, room0);
                builder.NoReturn(room2, room1, item0, key);

                var route = builder.GenerateRoute(i);

                Assert.Equal(RouteSolverResult.Ok, route.Solve());
                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, key, item0, item1);
            }
        }

        /// <summary>
        /// Graphs found by fuzzing against main, mostly with no return edges that lead back into rooms
        /// already passed. The first three route on main; the last two do not, but must still finish.
        /// </summary>
        [Theory]
        [InlineData("Fuzz8734", true)]
        [InlineData("Fuzz10594", true)]
        [InlineData("Fuzz10620", true)]
        [InlineData("Fuzz2268", false)]
        [InlineData("Fuzz19538", false)]
        public void NoReturn_FuzzedGraphs(string name, bool routes)
        {
            for (var i = 0; i < Retries; i++)
            {
                var route = CreateFuzzedGraph(name).GenerateRoute(i);
                if (routes)
                {
                    Assert.Equal(RouteSolverResult.Ok, route.Solve());
                    Assert.True(route.AllNodesVisited);
                }
            }
        }

        private static GraphBuilder CreateFuzzedGraph(string name)
        {
            var b = new GraphBuilder();
            switch (name)
            {
                case "Fuzz8734":
                {
                    var r0 = b.Room("R0");
                    var r1 = b.Room("R1");
                    var r2 = b.Room("R2");
                    var r3 = b.Room("R3");
                    var r4 = b.Room("R4");
                    var k0 = b.Key("K0", 1);
                    var k1 = b.Key("K1", 1);
                    var i0 = b.Item("I0", 1, r1, r4);
                    b.Item("I1", 3, r1);
                    b.Item("I2", 2, r2);
                    b.Item("I3", 1, r0);
                    b.Item("I4", 2, r1);
                    b.Door(r1, r3);
                    b.Door(r1, r4, k0);
                    b.OneWay(r1, r0, k1, k0);
                    b.Door(r2, r0);
                    b.NoReturn(r4, r0, i0);
                    b.OneWay(r2, r1, r0, k1);
                    break;
                }
                case "Fuzz10594":
                {
                    var r0 = b.Room("R0");
                    var r1 = b.Room("R1");
                    var r2 = b.Room("R2");
                    var r3 = b.Room("R3");
                    var k0 = b.Key("K0", 1);
                    b.Item("I0", 2, r2);
                    b.Item("I1", 3, r2);
                    b.Item("I2", 2, r1);
                    b.Item("I3", 1, r1);
                    b.Item("I4", 2, r1);
                    var i5 = b.Item("I5", 3, r1);
                    b.BlockedDoor(r0, r3);
                    b.Door(r3, r2);
                    b.OneWay(r3, r1, r2, k0);
                    b.NoReturn(r1, r2, k0);
                    b.BlockedDoor(r1, r0, r1, i5);
                    break;
                }
                case "Fuzz10620":
                {
                    var r0 = b.Room("R0");
                    var r1 = b.Room("R1");
                    var r2 = b.Room("R2");
                    var r3 = b.Room("R3");
                    var r4 = b.Room("R4");
                    var r5 = b.Room("R5");
                    var r6 = b.Room("R6");
                    var k0 = b.Key("K0", 2);
                    b.Key("K1", 1);
                    b.Key("K2", 1);
                    var i0 = b.Item("I0", 3, r2);
                    b.BlockedDoor(r2, r4, r3);
                    b.Door(r0, r3, r2);
                    b.OneWay(r5, r0);
                    b.NoReturn(r4, r6, r5, r1);
                    b.Door(r6, r0, k0, i0);
                    b.Door(r2, r0);
                    b.OneWay(r3, r5, k0, r0);
                    break;
                }
                case "Fuzz2268":
                {
                    var r0 = b.Room("R0");
                    var r1 = b.Room("R1");
                    var r2 = b.Room("R2");
                    var r3 = b.Room("R3");
                    var r4 = b.Room("R4");
                    var k0 = b.Key("K0", 1);
                    var i0 = b.Item("I0", 1, r2);
                    b.Door(r2, r3);
                    b.OneWay(r3, r1, k0);
                    b.Door(r0, r2);
                    b.NoReturn(r1, r2);
                    b.NoReturn(r4, r3, i0);
                    b.OneWay(r1, r4);
                    b.OneWay(r3, r0, i0, r4);
                    break;
                }
                case "Fuzz19538":
                {
                    var r0 = b.Room("R0");
                    var r1 = b.Room("R1");
                    var r2 = b.Room("R2");
                    var r3 = b.Room("R3");
                    var r4 = b.Room("R4");
                    var r5 = b.Room("R5");
                    var r6 = b.Room("R6");
                    b.Key("K0", 1);
                    var k1 = b.Key("K1", 2);
                    var i0 = b.Item("I0", 2, r0);
                    var i1 = b.Item("I1", 2, r6);
                    b.Item("I2", 1, r0);
                    b.Item("I3", 3, r6, i1);
                    b.Door(r5, r1, i0);
                    b.Door(r0, r4);
                    b.NoReturn(r1, r6, r3, k1);
                    b.OneWay(r4, r3, k1);
                    b.Door(r0, r6, i0);
                    b.OneWay(r1, r2, k1);
                    b.Door(r5, r3);
                    b.OneWay(r2, r4);
                    break;
                }
            }
            return b;
        }

        /// <summary>
        /// Tests a one way edge, where a key might be placed again,
        /// due to a door requiring it in new area.
        /// </summary>
        [Fact]
        public void OneWay_KeyNotPlacedTwice()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key0 = builder.Key("KEY 0", 1);
                var key1 = builder.Key("KEY 1", 1);
                var key2 = builder.Key("KEY 2", 1);

                var room0 = builder.Room("ROOM 0");
                var room1 = builder.Room("ROOM 1");
                var room2 = builder.Room("ROOM 2");
                var room3 = builder.Room("ROOM 3");
                var room4 = builder.Room("ROOM 4");
                var room5 = builder.Room("ROOM 5");

                var item0 = builder.Item("ITEM 0", 1, room0);
                var item1 = builder.Item("ITEM 1", 1, room1);
                var item2 = builder.Item("ITEM 2", 1, room2);
                var item4 = builder.Item("ITEM 4", 1, room4);

                builder.Door(room0, room1);
                builder.OneWay(room1, room2, key1);
                builder.Door(room1, room5, key0);
                builder.Door(room2, room4);
                builder.BlockedDoor(room4, room1, key2);
                builder.Door(room2, room3, key0);

                var route = builder.GenerateRoute(i);

                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, key0, item0, item1, item2, item4);
            }
        }

        [Fact]
        public void SingleUseKey_DoorAfterDoor()
        {
            var builder = new DependencyGraphBuilder();

            var key0 = builder.ConsumableKey(1, "KEY 0");
            var room0 = builder.AndGate("ROOM 0");
            var item0 = builder.Item(1, "ITEM 0", room0);
            var room1 = builder.AndGate("ROOM 1", room0, key0);
            var item1 = builder.Item(1, "ITEM 1", room1);
            var room2 = builder.AndGate("ROOM 2", room1, key0);

            var route = builder.GenerateRoute();

            AssertItem(route, item0, key0);
            AssertItem(route, item1, key0);
            Assert.True(route.AllNodesVisited);
        }

        [Fact]
        public void SingleUseKey_TwoDoors()
        {
            var builder = new DependencyGraphBuilder();

            var key0 = builder.ConsumableKey(1, "KEY 0");
            var room0 = builder.AndGate("ROOM 0");
            var item0 = builder.Item(1, "ITEM 0", room0);
            var item1 = builder.Item(1, "ITEM 1", room0);
            var room1 = builder.AndGate("ROOM 1", room0, key0);
            var room2 = builder.AndGate("ROOM 2", room0, key0);

            var route = builder.GenerateRoute();

            AssertItem(route, item0, key0);
            AssertItem(route, item1, key0);
            Assert.True(route.AllNodesVisited);
        }

        [Fact]
        public void SingleUseKey_TwoDoors_NoPossibleSoftlock()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.ConsumableKey(1, "KEY 0");
                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0A", room0);
                var item0b = builder.Item(1, "ITEM 0B", room0);
                var room1 = builder.AndGate("ROOM 1", room0, key0);
                var item1 = builder.Item(1, "ITEM 1", room1);
                var room2 = builder.AndGate("ROOM 2", room0, key0);

                var route = builder.GenerateRoute(i);

                AssertItem(route, item0a, key0);
                AssertItem(route, item0b, key0);
                AssertItemNotFulfilled(route, item1);
                Assert.True(route.AllNodesVisited);
            }
        }

        [Fact]
        public void SingleUseKey_RouteOrderMatters()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.ConsumableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(1, "KEY 1");
                var room0 = builder.AndGate("ROOM 0");
                var item0 = builder.Item(1, "ITEM 0", room0);
                var room1 = builder.AndGate("ROOM 1", room0, key1);
                var room2 = builder.AndGate("ROOM 2", room1, key0);
                var room3 = builder.AndGate("ROOM 3", room0, key0);
                var item3a = builder.Item(1, "ITEM 3.A", room3);
                var item3b = builder.Item(1, "ITEM 3.B", room3);

                var route = builder.GenerateRoute(i);

                AssertItem(route, item0, key0);
                AssertKeyOnce(route, key1, item3a, item3b);
                AssertKeyQuantity(route, key0, 2);
                Assert.True(route.AllNodesVisited);
            }
        }

        [Fact]
        public void SingleUseKey_RouteOrderMatters_Flexible()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.ConsumableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(1, "KEY 1");
                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0.A", room0);
                var item0b = builder.Item(1, "ITEM 0.B", room0);
                var room1 = builder.AndGate("ROOM 1", room0, key1);
                var room2 = builder.AndGate("ROOM 2", room1, key0);
                var room3 = builder.AndGate("ROOM 3", room0, key0);
                var item3a = builder.Item(1, "ITEM 3.A", room3);
                var item3b = builder.Item(1, "ITEM 3.B", room3);

                var route = builder.GenerateRoute(i);

                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, key1, item0a, item0b, item3a, item3b);
            }
        }

        [Fact]
        public void SingleUseKey_TwoOneWayDoors()
        {
            var builder = new DependencyGraphBuilder();

            var key0 = builder.ConsumableKey(1, "KEY 0");
            var room0 = builder.AndGate("ROOM 0");
            var item0 = builder.Item(1, "ITEM 0", room0);
            var item1 = builder.Item(1, "ITEM 1", room0);
            var room1 = builder.OneWay("ROOM 1", room0, key0);
            var room2 = builder.OneWay("ROOM 2", room0, key0);

            var route = builder.GenerateRoute();

            AssertItem(route, item0, key0);
            AssertItem(route, item1, key0);
            Assert.True(route.AllNodesVisited);
        }

        [Fact]
        public void SingleUseKey_TwoKeyDoor()
        {
            var builder = new DependencyGraphBuilder();

            var key0 = builder.ConsumableKey(1, "KEY 0");
            var key1 = builder.ReusuableKey(2, "KEY 1");
            var room0 = builder.AndGate("ROOM 0");
            var item0 = builder.Item(1, "ITEM 0", room0);
            var room1 = builder.AndGate("ROOM 1", room0, key0);
            var item1a = builder.Item(1, "ITEM 1A", room1);
            var item1b = builder.Item(2, "ITEM 1B", room1);
            var room2 = builder.AndGate("ROOM 2", room0, key0, key1);
            var route = builder.GenerateRoute();

            AssertItem(route, item0, key0);
            AssertItem(route, item1a, key0);
            AssertItem(route, item1b, key1);
            Assert.True(route.AllNodesVisited);
        }

        [Fact]
        public void SingleUseKey_KeyOrderMatters()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.ConsumableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(1, "KEY 1");
                var key2 = builder.ReusuableKey(1, "KEY 2");
                var room0 = builder.AndGate("ROOM 0");
                var item0a = builder.Item(1, "ITEM 0.A", room0);
                var item0b = builder.Item(1, "ITEM 0.B", room0);
                var room1 = builder.AndGate("ROOM 1", room0, key0);
                var item1a = builder.Item(1, "ITEM 1.A", room1);
                var room2 = builder.AndGate("ROOM 2", room0, key1);
                var item2a = builder.Item(1, "ITEM 2.A", room2);
                var room3 = builder.AndGate("ROOM 3", room2, key2);
                var room4 = builder.AndGate("ROOM 4", room3, key0);

                var route = builder.GenerateRoute(i);

                Assert.True(route.AllNodesVisited);
            }
        }

        [Fact]
        [Description("An edge case which failed due to over backtracking as route " +
            "validation was being called before all keys were placed after expanding.")]
        public void SingleUseKey_ValidationEdgeCase()
        {
            var builder = new DependencyGraphBuilder();

            var key0 = builder.ConsumableKey(1, "KEY 0");
            var key1 = builder.ReusuableKey(1, "KEY 1");
            var room0 = builder.AndGate("ROOM 0");
            var item0 = builder.Item(1, "ITEM 0", room0);
            var item1 = builder.Item(1, "ITEM 1", room0);
            var item2 = builder.Item(1, "ITEM 2", room0);
            var room1 = builder.AndGate("ROOM 1", room0, key0);
            var room2 = builder.AndGate("ROOM 2", room0, key1);
            var room3 = builder.AndGate("ROOM 3", room2, key0);

            var graph = builder.Build();
            var route = graph.GenerateRoute(0, new RouteFinderOptions()
            {
                DebugDeadendCallback = g =>
                {
                    Assert.Fail("No deadend should have been reached");
                }
            });

            AssertItem(route, item0, key0, key1);
            AssertItem(route, item1, key0, key1);
            AssertItem(route, item2, key0, key1);
            Assert.True(route.AllNodesVisited);
        }

        [Fact]
        public void Key2xRequired()
        {
            var builder = new DependencyGraphBuilder();

            var key0 = builder.ReusuableKey(1, "KEY 0");
            var room0 = builder.AndGate("ROOM 0");
            var item0a = builder.Item(1, "ITEM 0.A", room0);
            var item0b = builder.Item(1, "ITEM 0.B", room0);
            var room1 = builder.AndGate("ROOM 1", room0, key0, key0);

            var route = builder.GenerateRoute();

            AssertItem(route, item0a, key0);
            AssertItem(route, item0b, key0);
            Assert.True(route.AllNodesVisited);
        }

        [Fact]
        public void TwoRoutes()
        {
            var builder = new GraphBuilder();

            var keyTop = builder.Key("KEY TOP", 1);
            var keyBottom = builder.Key("KEY BOTTOM", 1);
            var keyEnd = builder.Key("KEY END", 1);

            var roomStart = builder.Room("ROOM START");
            var roomTop1 = builder.Room("ROOM TOP 1");
            var roomTop2 = builder.Room("ROOM TOP 2");
            var roomBottom1 = builder.Room("ROOM BOTTOM 1");
            var roomBottom2 = builder.Room("ROOM BOTTOM 2");
            var roomMerge = builder.Room("ROOM MERGE");
            var roomEnd = builder.Room("ROOM END");

            var itemTop1 = builder.Item("ITEM TOP 1", 1, roomTop1);
            var itemBottom1 = builder.Item("ITEM BOTTOM 1", 1, roomBottom1);
            var itemMerge = builder.Item("ITEM MERGE", 1, roomMerge);

            builder.NoReturn(roomStart, roomTop1);
            builder.NoReturn(roomStart, roomBottom1);
            builder.BlockedDoor(roomTop1, roomTop2, keyTop);
            builder.Door(roomTop2, roomMerge);
            builder.BlockedDoor(roomBottom1, roomBottom2, keyBottom);
            builder.Door(roomBottom2, roomMerge);
            builder.Door(roomMerge, roomEnd, keyEnd);

            var route = builder.GenerateRoute();

            AssertItem(route, itemTop1, keyTop);
            AssertItem(route, itemBottom1, keyBottom);
            AssertItem(route, itemMerge, keyEnd);
            Assert.True(route.AllNodesVisited);
        }

        [Fact]
        public void Removable_SingleKeyRequired()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.RemovableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(1, "KEY 1");

                var room0 = builder.AndGate("ROOM 0");
                var item0 = builder.Item(1, "ITEM 0", room0);
                var room1 = builder.AndGate("ROOM 1", room0, key0);
                var item1 = builder.Item(1, "ITEM 1", room1);
                var room2 = builder.AndGate("ROOM 2", room0, key0);
                var item2 = builder.Item(1, "ITEM 1", room2);
                var room3 = builder.AndGate("ROOM 2", room2, key1);

                var route = builder.GenerateRoute(i);

                AssertKeyOnce(route, key0, item0);
                AssertKeyOnce(route, key1, item1, item2);
                Assert.True(route.AllNodesVisited);
            }
        }

        [Fact]
        public void Removable_MultipleKeysRequired()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.RemovableKey(1, "KEY 0");

                var room0 = builder.AndGate("ROOM 0");
                var item0 = builder.Item(1, "ITEM 0", room0);
                var room1 = builder.AndGate("ROOM 1", room0, key0);
                var item1 = builder.Item(1, "ITEM 1", room1);
                var room2 = builder.AndGate("ROOM 2", room1, key0);
                var item2 = builder.Item(1, "ITEM 2", room2);
                var room3 = builder.AndGate("ROOM 3", room2, key0);

                var route = builder.GenerateRoute(i);

                Assert.True(route.AllNodesVisited);
                AssertItem(route, item0, key0);
                AssertKeyQuantity(route, key0, 3);
            }
        }

        [Fact]
        public void Removable_MultipleKeysRequiredOnce()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key0 = builder.RemovableKey(1, "KEY 0");
                var key1 = builder.ReusuableKey(1, "KEY 0");

                var room0 = builder.AndGate("ROOM 0");
                var item0 = builder.Item(1, "ITEM 0", room0);
                var room1 = builder.AndGate("ROOM 1", room0, key0);
                var item1 = builder.Item(1, "ITEM 1", room1);
                var room2 = builder.AndGate("ROOM 2", room0, key0);
                var item2 = builder.Item(1, "ITEM 2", room2);
                var room3 = builder.AndGate("ROOM 3", room1, key0);
                var room4 = builder.AndGate("ROOM 4", room2, key0);
                var room5 = builder.AndGate("ROOM 5", room4, key1);

                var route = builder.GenerateRoute(i);

                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, key1, item1, item2);
                AssertItem(route, item0, key0);
                AssertItem(route, item1, key0, key1);
                AssertItem(route, item2, key0, key1);
                AssertKeyQuantity(route, key0, 2);
            }
        }

        /// <summary>
        /// Tests that keys only get placed in items with a group mask that
        /// fits the key's mask.
        /// </summary>
        [Fact]
        public void KeysRestrictedToZones()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();

                var key1 = builder.ReusuableKey(1, "KEY 1");
                var key2 = builder.ReusuableKey(2, "KEY 2");
                var key3 = builder.ReusuableKey(3, "KEY 3");

                var room0 = builder.AndGate("ROOM 0");
                var room1 = builder.AndGate("ROOM 3", room0, key1);
                var room2 = builder.AndGate("ROOM 4", room0, key2);
                var room3 = builder.AndGate("ROOM 5", room0, key3);
                var room4 = builder.OrGate("ROOM 6", room1, room2, room3);

                var item1 = builder.Item(1, "ITEM 1", room0);
                var item2 = builder.Item(2, "ITEM 2", room0);
                var item3 = builder.Item(3, "ITEM 3", room0);
                var item7 = builder.Item(7, "ITEM 7", room0);

                var route = builder.GenerateRoute(i);

                Assert.True(route.AllNodesVisited);
                AssertKeyOnce(route, key1, item1, item3, item7);
                AssertKeyOnce(route, key2, item2, item3, item7);
                AssertKeyOnce(route, key3, item3, item7);
            }
        }

        [Fact]
        public void RequiresNonExistantRoom()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();
                var room0 = builder.AndGate("ROOM 0");
                var room1 = builder.AndGate("ROOM 1");
                var room2 = builder.AndGate("ROOM 2", room0, room1);

                var route = builder.GenerateRoute(i);
                Assert.False(route.AllNodesVisited);
            }
        }

        [Fact]
        public void RequiresRoomPreviousSegment()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new DependencyGraphBuilder();
                var room0 = builder.AndGate("ROOM 0");
                var room1 = builder.AndGate("ROOM 1", room0);
                var room2 = builder.NoReturn("ROOM 2", room0, room1);
                var room3 = builder.AndGate("ROOM 3", room2, room1);

                var route = builder.GenerateRoute(i);
                Assert.True(route.AllNodesVisited);
            }
        }

        /// <summary>
        /// Tests that the solver correctly handles TwoWay edges where a room
        /// is the destination (not source). The solver must discover these
        /// reverse-traversable edges, otherwise it misses rooms, items, and
        /// keys causing false softlock detection for consumable keys.
        /// </summary>
        [Fact]
        public void SolverHandlesReversedTwoWayEdges()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var key0 = builder.Key("K0", 1, KeyKind.Consumable);

                var roomA = builder.Room("ROOM A");
                var roomB = builder.Room("ROOM B");
                var roomC = builder.Room("ROOM C");
                var roomD = builder.Room("ROOM D");
                var roomE = builder.Room("ROOM E");

                var item1 = builder.Item("ITEM 1", 1, roomA);
                var item2 = builder.Item("ITEM 2", 1, roomC);

                builder.Door(roomA, roomB);           // A->B TwoWay
                builder.Door(roomC, roomB);           // C->B TwoWay (B is dest, reversed)
                builder.Door(roomB, roomD, key0);     // B->D requires K0
                builder.Door(roomA, roomE, key0);     // A->E requires K0

                var route = builder.GenerateRoute(i);
                Assert.True(route.AllNodesVisited);
                Assert.Equal(RouteSolverResult.Ok, route.Solve());
            }
        }

        /// <summary>
        /// Tests that the solver does not falsely report a softlock when
        /// consumable keys are discovered sequentially behind locked doors.
        /// E.g. opening door A reveals keys needed for door B.
        /// </summary>
        [Fact]
        public void SolverHandlesSequentialConsumableKeys()
        {
            for (var i = 0; i < Retries; i++)
            {
                var builder = new GraphBuilder();
                var coin = builder.Key("COIN", 1, KeyKind.Consumable);

                var lobby = builder.Room("LOBBY");
                var item0 = builder.Item("ITEM 0", 1, lobby);
                var item1 = builder.Item("ITEM 1", 1, lobby);

                // Door A needs 1 coin; behind it are 2 more coins
                var roomA = builder.Room("ROOM A");
                var itemA1 = builder.Item("ITEM A1", 1, roomA);
                var itemA2 = builder.Item("ITEM A2", 1, roomA);
                builder.Door(lobby, roomA, coin);

                // Door B needs 2 coins; behind it is the goal
                var roomB = builder.Room("ROOM B");
                builder.Door(lobby, roomB, coin, coin);

                var route = builder.GenerateRoute(i);
                Assert.True(route.AllNodesVisited);
                Assert.Equal(RouteSolverResult.Ok, route.Solve());
            }
        }

        private static void AssertItemNotFulfilled(Route route, Node item)
        {
            var actual = route.GetItemContents(item);
            Assert.True(actual == null,
                string.Format("Expected {0} to be unfulfilled but was {1}",
                    item,
                    actual));
        }

        private static void AssertItem(Route route, Node item, params Key?[] expected)
        {
            var actual = route.GetItemContents(item);
            Assert.True(Array.IndexOf(expected, actual) != -1,
                string.Format("Expected {0} to be {{{1}}} but was {2}",
                    item,
                    string.Join(", ", expected),
                    actual?.ToString() ?? "(null)"));
        }

        private static void AssertKeyOnce(Route route, Key key, params Node[] expected)
        {
            var items = route.Graph.Nodes
                .Where(x => x.Kind == NodeKind.Item)
                .Where(x => route.GetItemContents(x) is Key k && k == key)
                .ToArray();

            if (items.Length == 0)
            {
                Assert.True(items.Length == expected.Length,
                    string.Format("Expected {0} to be at {{{1}}} but was not placed",
                        key,
                        string.Join(", ", expected)));
            }
            else
            {
                foreach (var item in items)
                {
                    Assert.True(Array.IndexOf(expected, item) != -1,
                        string.Format("Expected {0} to be at {{{1}}} but was at {2}",
                            key,
                            string.Join(", ", expected),
                            item));
                }
            }
            Assert.True(items.Length == 1, "Expected key to only be placed once");
        }

        private static void AssertKeyQuantity(Route route, Key key, int expectedCount)
        {
            var actualCount = route.GetItemsContainingKey(key).Count;
            Assert.Equal(expectedCount, actualCount);
        }
    }
}
