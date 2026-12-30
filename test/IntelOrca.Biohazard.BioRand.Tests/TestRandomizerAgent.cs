#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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
        }

        [Fact]
        public async Task InternalExceptionReportsGenericMessage()
        {
            var server = new FakeGeneratorServer();
            await server.RunAgentAsync(new Handler { Exception = new InvalidOperationException("secret detail") });

            var fail = Assert.Single(server.Bodies("generator/fail"));
            Assert.Equal("An internal error occured generating the randomizer.", fail.GetProperty("reason").GetString());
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

        [Fact]
        public async Task EveryRequestSendsClientCredentials()
        {
            var server = new FakeGeneratorServer();
            await server.RunAgentAsync(new Handler());

            Assert.Equal(1, server.Count("generator/asset"));
            Assert.Equal(1, server.Count("generator/end"));
            Assert.All(server.Headers, headers =>
            {
                // base64 of "client:s\u00e9cret:1" as UTF-8
                Assert.Equal("Basic Y2xpZW50OnPDqWNyZXQ6MQ==", Assert.Single(headers.GetValues("Authorization")));
                Assert.False(headers.Contains("X-API-KEY"));
            });
        }

        [Theory]
        [InlineData(null, "secret", "clientId")]
        [InlineData("", "secret", "clientId")]
        [InlineData("cli:ent", "secret", "clientId")]
        [InlineData("client", null, "clientSecret")]
        [InlineData("client", "", "clientSecret")]
        public void InvalidCredentialsAreRejected(string? clientId, string? clientSecret, string paramName)
        {
            var ex = Assert.Throws<ArgumentException>(() =>
                new RandomizerAgent("https://example.test", clientId!, clientSecret!, 1, new Handler()));
            Assert.Equal(paramName, ex.ParamName);
        }

        [Fact]
        public void ClientIdIsPublic()
        {
            using var agent = new RandomizerAgent("https://example.test", "client", "secret", 1, new Handler());
            Assert.Equal("client", agent.ClientId);
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized, null, "The client ID or secret was not accepted (401 Unauthorized).")]
        [InlineData(HttpStatusCode.Forbidden, null, "The app has no generator permission for this game (403 Forbidden).")]
        [InlineData(HttpStatusCode.Forbidden, "Not for\r\n\u001b[31m RE4R.", "The app has no generator permission for this game (403 Forbidden). Server response: Not for [31m RE4R.")]
        [InlineData(HttpStatusCode.InternalServerError, "detail", "InternalServerError returned from http request")]
        public async Task RefusedRegistrationIsExplainedAndRetried(HttpStatusCode status, string? body, string expected)
        {
            var server = new FakeGeneratorServer { RefuseRegistration = () => Text(status, body) };
            var handler = new Handler();
            await server.RunAgentAsync(handler);

            Assert.Equal(2, server.Count("generator/register"));
            Assert.All(handler.Exceptions, ex => Assert.Equal(expected, ex.Message));
            Assert.All(handler.Exceptions, ex => Assert.DoesNotContain(FakeGeneratorServer.ClientSecret, ex.ToString()));
        }

        [Fact]
        public async Task LongRefusalTextIsCut()
        {
            using var response = Text(HttpStatusCode.Forbidden, new string('x', 5000));
            var message = await HttpRefusal.GetMessageAsync(response);

            Assert.EndsWith("Server response: " + new string('x', HttpRefusal.MaxServerTextLength) + "...", message);
        }

        [Fact]
        public async Task HtmlRefusalIsNotIncluded()
        {
            using var response = new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("<html></html>", Encoding.UTF8, "text/html")
            };
            var message = await HttpRefusal.GetMessageAsync(response);

            Assert.Equal("The app has no generator permission for this game (403 Forbidden).", message);
        }

        [Fact]
        public async Task RefusedAssetUploadIsExplained()
        {
            var server = new FakeGeneratorServer();
            server.Responses["generator/asset"] = HttpStatusCode.Unauthorized;
            var handler = new Handler();
            await server.RunAgentAsync(handler);

            Assert.Contains(handler.Exceptions, ex => ex.Message == "The client ID or secret was not accepted (401 Unauthorized).");
        }

        private static HttpResponseMessage Text(HttpStatusCode status, string? body) => new(status)
        {
            Content = body == null ? null : new StringContent(body, Encoding.UTF8, "text/plain")
        };

        private sealed class FakeGeneratorServer
        {
            public const string ClientSecret = "s\u00e9cret:1";

            private readonly ConcurrentQueue<(string Path, string Body)> _requests = new();
            private readonly CancellationTokenSource _stop = new();
            private int _queueServed;
            private int _registrations;

            public Dictionary<string, HttpStatusCode> Responses { get; } = [];
            public string? FailHeartbeatWithStatus { get; set; }

            /// <summary>Refuses every registration, and stops the agent on its second attempt.</summary>
            public Func<HttpResponseMessage>? RefuseRegistration { get; init; }

            public ConcurrentQueue<HttpRequestHeaders> Headers { get; } = new();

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
                using var agent = new RandomizerAgent("https://example.test", "client", ClientSecret, 1, handler, httpClient)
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

                Assert.True(_stop.IsCancellationRequested, "The agent did not reach the expected outcome.");
            }

            private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request)
            {
                var path = request.RequestUri!.AbsolutePath.TrimStart('/');
                var body = request.Content is StringContent ? await request.Content.ReadAsStringAsync() : "";
                _requests.Enqueue((path, body));
                Headers.Enqueue(request.Headers);

                if (path == "generator/register" && RefuseRegistration != null)
                {
                    if (Interlocked.Increment(ref _registrations) == 2)
                        _stop.Cancel();
                    return RefuseRegistration();
                }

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
            public ConcurrentBag<Exception> Exceptions { get; } = [];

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
                Exceptions.Add(ex);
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
