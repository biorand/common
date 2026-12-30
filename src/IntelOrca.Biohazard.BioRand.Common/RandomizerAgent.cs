using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using IntelOrca.Biohazard.BioRand.Extensions;

namespace IntelOrca.Biohazard.BioRand
{
    public class RandomizerAgent : IDisposable
    {
        private const string StatusIdle = "Idle";
        private const string StatusGenerating = "Generating";
        private const string StatusUploading = "Uploading";

        private const string GenerateFailedReason = "An internal error occured generating the randomizer.";
        private const string UploadFailedReason = "An internal error occurred uploading the randomizer.";

        private static readonly JsonSerializerOptions _options;

        private readonly HttpClient _httpClient;
        private readonly GeneratorAssetUploadHelper _assetUploadHelper;
        private readonly IRandomizerAgentHandler _handler;
        private readonly SemaphoreSlim _semaphore = new SemaphoreSlim(1);
        private DateTime _lastHeartbeatTime;
        private bool _shownWaitingMessage;
        private CancellationTokenSource _runCts = new();
        private Task _runTask = Task.CompletedTask;

        public string BaseUri { get; }
        public string ClientId { get; }
        public int GameId { get; }
        public Guid Id { get; private set; }
        public string Status { get; private set; } = StatusIdle;

        public TimeSpan HeartbeatTime { get; set; } = TimeSpan.FromSeconds(5);
        public TimeSpan PollTime { get; set; } = TimeSpan.FromSeconds(5);
        public TimeSpan RestartTime { get; set; } = TimeSpan.FromSeconds(5);

        static RandomizerAgent()
        {
            _options = new JsonSerializerOptions()
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };
            _options.Converters.Add(new UnixDateTimeConverter());
        }

        /// <param name="baseUri">The address of the BioRand API.</param>
        /// <param name="clientId">The client ID of the app the agent runs as.</param>
        /// <param name="clientSecret">A client secret of the app.</param>
        /// <param name="gameId">The game to generate randomizers for.</param>
        /// <param name="handler">Generates the randomizers.</param>
        /// <exception cref="ArgumentException">The client ID or secret is missing or not valid.</exception>
        public RandomizerAgent(string baseUri, string clientId, string clientSecret, int gameId, IRandomizerAgentHandler handler)
            : this(baseUri, clientId, clientSecret, gameId, handler, new HttpClient())
        {
        }

        internal RandomizerAgent(string baseUri, string clientId, string clientSecret, int gameId, IRandomizerAgentHandler handler, HttpClient httpClient)
        {
            if (string.IsNullOrEmpty(clientId))
                throw new ArgumentException("A client ID is required.", nameof(clientId));
            if (clientId.IndexOf(':') != -1)
                throw new ArgumentException("A client ID can not contain a colon.", nameof(clientId));
            if (string.IsNullOrEmpty(clientSecret))
                throw new ArgumentException("A client secret is required.", nameof(clientSecret));

            _httpClient = httpClient;
            BaseUri = baseUri;
            ClientId = clientId;
            GameId = gameId;
            _handler = handler;

            // A default header, so that the asset uploads which share the client send it too
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}")));
            _assetUploadHelper = new GeneratorAssetUploadHelper(_httpClient, baseUri, _options);
        }

        public void Dispose() => DisposeAsync().AsTask().Wait();

        public async ValueTask DisposeAsync()
        {
            if (_runTask != null && !_runTask.IsCompleted)
            {
                _runCts.Cancel();
                try
                {
                    await _runTask;
                }
                catch
                {
                }
            }
        }

        public async Task RunAsync(CancellationToken ct = default)
        {
            if (_runTask != null && !_runTask.IsCompleted)
            {
                throw new Exception("Already running");
            }

            _runCts = new CancellationTokenSource();
            _runTask = RunInternalAsync(CancellationTokenSource.CreateLinkedTokenSource(ct, _runCts.Token).Token);
            await _runTask;
        }

        private async Task RunInternalAsync(CancellationToken ct = default)
        {
            while (!ct.IsCancellationRequested)
            {
                if (await RegisterAsync())
                {
                    try
                    {
                        var localCts = new CancellationTokenSource();
                        var linked = CancellationTokenSource.CreateLinkedTokenSource(localCts.Token, ct);
                        var a = RunStatusLoopAsync(linked.Token);
                        var b = RunProcessLoopAsync(linked.Token);
                        try
                        {
                            await Task.WhenAny(a, b);
                        }
                        finally
                        {
                            localCts.Cancel();
                            await Task.WhenAll(a, b);
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        await UnregisterAsync();
                    }
                }
                await Task.Delay(RestartTime, ct);
            }
        }

        private async Task<bool> RegisterAsync()
        {
            _handler.LogInfo($"Registering agent at {BaseUri}...");
            try
            {
                var response = await PostAsync<RegisterResponse>("generator/register", new
                {
                    GameId,
                    _handler.ConfigurationDefinition,
                    _handler.DefaultConfiguration,
                });
                Id = response.Id;
                _handler.LogInfo($"Registered as agent {Id}");
                return true;
            }
            catch (Exception ex)
            {
                _handler.LogError(ex, "Failed to register agent");
                return false;
            }
        }

        private async Task UnregisterAsync()
        {
            _handler.LogInfo($"Unregistering agent...");
            try
            {
                await PostAsync<object>("generator/unregister", new { Id });
                _handler.LogInfo($"Unregistered agent {Id}");
            }
            catch (Exception ex)
            {
                _handler.LogError(ex, "Failed to unregister agent");
            }
        }

        private async Task RunStatusLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await _semaphore.WaitAsync();
                try
                {
                    var timeSinceLastHeartbeat = DateTime.UtcNow - _lastHeartbeatTime;
                    if (timeSinceLastHeartbeat >= HeartbeatTime)
                    {
                        await SendStatusAsync();
                    }
                }
                finally
                {
                    _semaphore.Release();
                }
                await Task.Delay(HeartbeatTime, ct);
            }
        }

        private async Task RunProcessLoopAsync(CancellationToken ct)
        {
            _shownWaitingMessage = false;
            while (!ct.IsCancellationRequested)
            {
                if (!await ProcessNextRandomizer(ct))
                {
                    await Task.Delay(PollTime, ct);
                }
            }
        }

        private async Task SendStatusAsync()
        {
            try
            {
                await PutAsync<object>("generator/heartbeat", new
                {
                    Id,
                    Status
                });
                _lastHeartbeatTime = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                _handler.LogError(ex, "Failed to send heartbeat");
                throw;
            }
        }

        private async Task SetStatusAsync(string status)
        {
            await _semaphore.WaitAsync();
            try
            {
                Status = status;
                await SendStatusAsync();
            }
            finally
            {
                _semaphore.Release();
            }
        }

        private async Task<bool> ProcessNextRandomizer(CancellationToken ct)
        {
            try
            {
                if (ct.IsCancellationRequested)
                    return false;

                if (!_shownWaitingMessage)
                {
                    _shownWaitingMessage = true;
                    _handler.LogInfo($"Waiting for next rando to generate...");
                }
                var queue = await GetAsync<QueueResponseItem[]>("generator/queue");
                foreach (var q in queue)
                {
                    if (ct.IsCancellationRequested)
                        return false;
                    if (q.GameId != GameId)
                        continue;

                    if (await _handler.CanGenerateAsync(q))
                    {
                        if (ct.IsCancellationRequested)
                            return false;

                        try
                        {
                            _handler.LogInfo($"Generating rando {q.Id}...");
                            _shownWaitingMessage = false;
                            await PostAsync<object>("generator/begin", new
                            {
                                Id,
                                RandoId = q.Id,
                                Version = _handler.BuildVersion
                            });
                        }
                        catch (Exception ex)
                        {
                            _handler.LogError(ex, "Failed to begin generating randomizer");
                            continue;
                        }
                        await GenerateRandomizer(q);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                _handler.LogError(ex, "Failed to get randomizer queue");
            }
            return false;
        }

        private async Task GenerateRandomizer(QueueResponseItem q)
        {
            // The rando is assigned to this agent from generator/begin onwards, so every way out of
            // here must either finish it (generator/end) or fail it (generator/fail). Otherwise it
            // sits in "Processing" until the server times it out, which looks like a hang to the user.
            var uploading = false;
            try
            {
                var randomizerInput = new RandomizerInput()
                {
                    UserName = q.UserName,
                    ProfileName = q.ProfileName,
                    ProfileAuthor = q.ProfileUserName,
                    ProfileDescription = q.ProfileDescription,
                    Seed = q.Seed,
                    Configuration = RandomizerConfiguration.FromJson(q.Config!)
                };

                await SetStatusAsync(StatusGenerating);
                RandomizerOutput output;
                try
                {
                    output = await _handler.GenerateAsync(q, randomizerInput);
                }
                catch (Exception ex)
                {
                    // Report before logging, so a logger that throws cannot stop the report
                    await TryReportFailureAsync(q.Id, ex is RandomizerUserException ue ? ue.Message : GenerateFailedReason);
                    _handler.LogError(ex, "Failed to generate randomizer");
                    return;
                }

                uploading = true;
                await SetStatusAsync(StatusUploading);
                _handler.LogInfo($"Uploading rando {q.Id}...");
                foreach (var asset in output.Assets)
                {
                    await _assetUploadHelper.UploadAsync(Id, q.Id, asset);
                }
                await PostAsync<object>("generator/end", new
                {
                    Id,
                    RandoId = q.Id,
                    output.Instructions,
                    output.RequiredUserTags
                });
                _handler.LogInfo($"Uploaded rando {q.Id}");
            }
            catch (Exception ex)
            {
                await TryReportFailureAsync(q.Id, uploading ? UploadFailedReason : GenerateFailedReason);
                _handler.LogError(ex, uploading ? "Failed to upload rando" : "Failed to generate randomizer");
            }
            finally
            {
                await SetStatusAsync(StatusIdle);
            }
        }

        /// <summary>
        /// Tells the server the rando failed so the user sees an error straight away. This is best
        /// effort: if the server has already given up on the rando (e.g. it timed out) it refuses,
        /// and that is only logged.
        /// </summary>
        private async Task TryReportFailureAsync(int randoId, string reason)
        {
            try
            {
                await PostAsync<object>("generator/fail", new
                {
                    Id,
                    RandoId = randoId,
                    Reason = reason
                });
            }
            catch (Exception ex)
            {
                _handler.LogError(ex, $"Failed to report failure of rando {randoId}");
            }
        }

        private Task<T> GetAsync<T>(string path) where T : class => SendAsync<T>(HttpMethod.Get, path)!;
        private Task<T> PostAsync<T>(string path, object data) where T : class => SendAsync<T>(HttpMethod.Post, path, data);
        private Task<T> PutAsync<T>(string path, object data) where T : class => SendAsync<T>(HttpMethod.Put, path, data);

        private async Task<T> SendAsync<T>(HttpMethod method, string path, object? data = null) where T : class
        {
            var url = GetUri(path);
            var request = new HttpRequestMessage(method, url);
            if (data != null)
            {
                var json = JsonSerializer.Serialize(data, _options);
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }
            var response = await _httpClient.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                var refusal = await HttpRefusal.GetMessageAsync(response);
                throw new HttpException(refusal ?? $"{response.StatusCode} returned from http request");
            }

            var responseContent = await response.Content.ReadAsStringAsync();
            if (responseContent.Length == 0)
                return null!;

            return JsonSerializer.Deserialize<T>(responseContent, _options)!;
        }

        private string GetUri(string path)
        {
            return $"{BaseUri}/{path}";
        }

        private class RegisterResponse
        {
            public Guid Id { get; set; }
        }

        public class QueueResponseItem
        {
            public int Id { get; set; }
            public int GameId { get; set; }
            public DateTime Created { get; set; }
            public string[] UserTags { get; set; } = [];
            public int UserId { get; set; }
            public int Seed { get; set; }
            public int ConfigId { get; set; }
            public int Status { get; set; }
            public int UserRole { get; set; }
            public string? UserName { get; set; }
            public int ProfileId { get; set; }
            public string? ProfileName { get; set; }
            public string? ProfileDescription { get; set; }
            public int ProfileUserId { get; set; }
            public string? ProfileUserName { get; set; }
            public string? Config { get; set; }
        }

        private class HttpException(string message) : Exception(message)
        {
        }

        private class UnixDateTimeConverter : JsonConverter<DateTime>
        {
            public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                return reader.GetInt64().ToDateTime();
            }

            public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
            {
                writer.WriteNumberValue(value.ToUnixTimeSeconds());
            }
        }
    }
}
