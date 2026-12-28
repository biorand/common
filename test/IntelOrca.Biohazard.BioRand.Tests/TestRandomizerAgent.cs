#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace IntelOrca.Biohazard.BioRand.Common.Tests
{
    /// <summary>
    /// Runs the agent against a fake generator API and checks that a rando it has begun always
    /// ends with either generator/end or generator/fail, never left for the server to time out.
    /// </summary>
    public class TestRandomizerAgent
    {
        private const int RandoId = 42;

        [Fact]
        public async Task SuccessfulRandoIsFinishedNotFailed()
        {
            var server = new FakeGeneratorServer();
            await server.RunAgentAsync(new Handler());

            Assert.Equal(1, server.Count("generator/end"));
            Assert.Equal(0, server.Count("generator/fail"));
        }

        [Fact]
        public async Task RejectedAssetUploadReportsFailure()
        {
            var server = new FakeGeneratorServer();
            server.Responses["generator/asset"] = HttpStatusCode.RequestEntityTooLarge;
            var handler = new Handler();
            await server.RunAgentAsync(handler);

            var fail = Assert.Single(server.Bodies("generator/fail"));
            Assert.Equal(RandoId, fail.GetProperty("randoId").GetInt32());
            Assert.Equal("An internal error occurred uploading the randomizer.", fail.GetProperty("reason").GetString());
            Assert.Contains("RequestEntityTooLarge", fail.GetProperty("detail").GetString());
            Assert.Equal(0, server.Count("generator/end"));
            Assert.Contains("Failed to upload rando", handler.Errors);
        }

        [Fact]
        public async Task RejectedEndReportsFailure()
        {
            var server = new FakeGeneratorServer();
            server.Responses["generator/end"] = HttpStatusCode.InternalServerError;
            await server.RunAgentAsync(new Handler());

            var fail = Assert.Single(server.Bodies("generator/fail"));
            Assert.Equal("An internal error occurred uploading the randomizer.", fail.GetProperty("reason").GetString());
        }

        [Fact]
        public async Task FailedStatusUpdateBeforeUploadReportsFailure()
        {
            var server = new FakeGeneratorServer();
            server.FailHeartbeatWithStatus = "Uploading";
            await server.RunAgentAsync(new Handler());

            Assert.Single(server.Bodies("generator/fail"));
            Assert.Equal(0, server.Count("generator/asset"));
        }

        [Fact]
        public async Task UserExceptionReportsItsMessage()
        {
            var server = new FakeGeneratorServer();
            await server.RunAgentAsync(new Handler { Exception = new RandomizerUserException("Too many enemies.") });

            var fail = Assert.Single(server.Bodies("generator/fail"));
            Assert.Equal("Too many enemies.", fail.GetProperty("reason").GetString());
            Assert.Equal(JsonValueKind.Null, fail.GetProperty("detail").ValueKind);
        }

        [Fact]
        public async Task InternalExceptionReportsGenericMessageAndDetail()
        {
            var server = new FakeGeneratorServer();
            await server.RunAgentAsync(new Handler
            {
                Exception = new InvalidOperationException("Duplicate GUID", new ArgumentException("Inner problem"))
            });

            var fail = Assert.Single(server.Bodies("generator/fail"));
            Assert.Equal("An internal error occurred generating the randomizer.", fail.GetProperty("reason").GetString());
            var detail = fail.GetProperty("detail").GetString()!;
            Assert.StartsWith("System.InvalidOperationException: Duplicate GUID", detail);
            Assert.Contains("System.ArgumentException: Inner problem", detail);
        }

        [Fact]
        public async Task LongExceptionIsCutKeepingItsStart()
        {
            var server = new FakeGeneratorServer();
            await server.RunAgentAsync(new Handler { Exception = new InvalidOperationException("Start" + new string('x', 1_000_000)) });

            var fail = Assert.Single(server.Bodies("generator/fail"));
            var detail = fail.GetProperty("detail").GetString()!;
            Assert.StartsWith("System.InvalidOperationException: Start", detail);
            Assert.Equal(16 * 1024, detail.Length);
        }

        [Fact]
        public async Task ExceptionThatCannotDescribeItselfIsStillReported()
        {
            var server = new FakeGeneratorServer();
            await server.RunAgentAsync(new Handler { Exception = new UndescribableException() });

            var fail = Assert.Single(server.Bodies("generator/fail"));
            Assert.Contains(nameof(UndescribableException), fail.GetProperty("detail").GetString());
        }

        [Fact]
        public async Task RefusedFailureReportIsOnlyLogged()
        {
            var server = new FakeGeneratorServer();
            server.Responses["generator/asset"] = HttpStatusCode.RequestEntityTooLarge;
            server.Responses["generator/fail"] = HttpStatusCode.Gone;
            var handler = new Handler();
            await server.RunAgentAsync(handler);

            Assert.Equal(1, server.Count("generator/fail"));
            Assert.Contains($"Failed to report failure of rando {RandoId}", handler.Errors);
            Assert.DoesNotContain("Failed to get randomizer queue", handler.Errors);
        }

        [Fact]
        public async Task ThrowingLoggerStillReportsGenerationFailure()
        {
            var server = new FakeGeneratorServer();
            await server.RunAgentAsync(new Handler { Exception = new InvalidOperationException(), ThrowOnError = true });

            Assert.NotEmpty(server.Bodies("generator/fail"));
        }

        [Fact]
        public async Task ThrowingLoggerStillReportsUploadFailure()
        {
            var server = new FakeGeneratorServer();
            server.Responses["generator/asset"] = HttpStatusCode.RequestEntityTooLarge;
            await server.RunAgentAsync(new Handler { ThrowOnError = true });

            Assert.Equal("An internal error occurred uploading the randomizer.", server.Bodies("generator/fail")[0].GetProperty("reason").GetString());
        }

        private sealed class UndescribableException : Exception
        {
            public override string ToString() => throw new InvalidOperationException();
        }

        private sealed class FakeGeneratorServer
        {
            private readonly ConcurrentQueue<(string Path, string Body)> _requests = new();
            private readonly CancellationTokenSource _stop = new();
            private int _queueServed;

            public Dictionary<string, HttpStatusCode> Responses { get; } = [];
            public string? FailHeartbeatWithStatus { get; set; }

            public int Count(string path) => _requests.Count(r => r.Path == path);

            public JsonElement[] Bodies(string path) => _requests
                .Where(r => r.Path == path)
                .Select(r => JsonDocument.Parse(r.Body).RootElement)
                .ToArray();

            public async Task RunAgentAsync(Handler handler)
            {
                var testCt = TestContext.Current.CancellationToken;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(testCt, _stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));

                using var httpClient = new HttpClient(new CallbackHttpMessageHandler(HandleAsync));
                using var agent = new RandomizerAgent("https://example.test", "key", 1, handler, httpClient)
                {
                    PollTime = TimeSpan.FromMilliseconds(10),
                    RestartTime = TimeSpan.FromMilliseconds(10)
                };
                try
                {
                    await agent.RunAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                }

                Assert.True(_stop.IsCancellationRequested, "The agent neither finished nor failed the rando.");
            }

            private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request)
            {
                var path = request.RequestUri!.AbsolutePath.TrimStart('/');
                var body = request.Content is StringContent ? await request.Content.ReadAsStringAsync() : "";
                _requests.Enqueue((path, body));

                if (path == "generator/register")
                    return Json("{\"id\":\"" + Guid.NewGuid() + "\"}");

                if (path == "generator/queue")
                {
                    return Interlocked.Exchange(ref _queueServed, 1) == 0
                        ? Json("[{\"id\":" + RandoId + ",\"gameId\":1,\"seed\":1234,\"config\":\"{}\"}]")
                        : Json("[]");
                }

                if (path == "generator/heartbeat" &&
                    FailHeartbeatWithStatus != null &&
                    body.Contains("\"" + FailHeartbeatWithStatus + "\""))
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                }

                // The rando has reached an outcome either way: stop the agent
                if (path is "generator/fail" || (path is "generator/end" && !Responses.ContainsKey(path)))
                    _stop.Cancel();

                return new HttpResponseMessage(Responses.TryGetValue(path, out var status) ? status : HttpStatusCode.OK);
            }

            private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }

        private sealed class Handler : IRandomizerAgentHandler
        {
            public Exception? Exception { get; init; }
            public ConcurrentBag<string> Errors { get; } = [];

            public RandomizerConfigurationDefinition ConfigurationDefinition => new();
            public RandomizerConfiguration DefaultConfiguration => new();
            public string BuildVersion => "test";

            public Task<bool> CanGenerateAsync(RandomizerAgent.QueueResponseItem queueItem) => Task.FromResult(true);

            public Task<RandomizerOutput> GenerateAsync(RandomizerAgent.QueueResponseItem queueItem, RandomizerInput input)
            {
                if (Exception != null)
                    throw Exception;

                return Task.FromResult(new RandomizerOutput(
                    [new RandomizerOutputAsset("1-patch", "Patch", "Patch", "patch.zip", new byte[16])],
                    "instructions"));
            }

            public bool ThrowOnError { get; init; }

            public void LogError(Exception ex, string message)
            {
                Errors.Add(message);
                if (ThrowOnError)
                    throw new InvalidOperationException("Logger failed");
            }
            public void LogInfo(string message) { }
        }

        private sealed class CallbackHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> onSend) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return onSend(request);
            }
        }
    }
}
