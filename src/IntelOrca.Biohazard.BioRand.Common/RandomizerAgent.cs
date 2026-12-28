using System;
using System.Net;
using System.Net.Http;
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

        // The server recognises these texts and tells the player something friendlier, so changing
        // one means teaching the server (GenerationFailure in biorand-cloud) the new text first
        private const string GenerateFailedReason = "An internal error occurred generating the randomizer.";
        private const string UploadFailedReason = "An internal error occurred uploading the randomizer.";

        /// <summary>
        /// The most characters of an exception sent to the server, which stores fewer. The type and
        /// message come first, so what is cut is the end of the stack trace.
        /// </summary>
        private const int MaxFailureDetailLength = 16 * 1024;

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
        public string ApiKey { get; }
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

        public RandomizerAgent(string baseUri, string apiKey, int gameId, IRandomizerAgentHandler handler)
            : this(baseUri, apiKey, gameId, handler, new HttpClient())
        {
        }

        internal RandomizerAgent(string baseUri, string apiKey, int gameId, IRandomizerAgentHandler handler, HttpClient httpClient)
        {
            _httpClient = httpClient;
            BaseUri = baseUri;
            ApiKey = apiKey;
            GameId = gameId;
            _handler = handler;

            _httpClient.DefaultRequestHeaders.Add("X-API-KEY", ApiKey);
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
                    if (ex is RandomizerUserException)
                        await TryReportFailureAsync(q.Id, ex.Message);
                    else
                        await TryReportFailureAsync(q.Id, GenerateFailedReason, ex);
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
                await TryReportFailureAsync(q.Id, uploading ? UploadFailedReason : GenerateFailedReason, ex);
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
        /// <param name="reason">What the player is told.</param>
        /// <param name="error">
        /// The internal error behind it, which the server shows to administrators and testers only.
        /// A server that does not know about it ignores it.
        /// </param>
        private async Task TryReportFailureAsync(int randoId, string reason, Exception? error = null)
        {
            try
            {
                await PostAsync<object>("generator/fail", new
                {
                    Id,
                    RandoId = randoId,
                    Reason = reason,
                    Detail = error == null ? null : DescribeError(error)
                });
            }
            catch (Exception ex)
            {
                _handler.LogError(ex, $"Failed to report failure of rando {randoId}");
            }
        }

        private static string DescribeError(Exception error)
        {
            string text;
            try
            {
                text = error.ToString();
            }
            catch
            {
                // An exception that cannot describe itself must not stop the report
                text = error.GetType().ToString();
            }
            return text.Length <= MaxFailureDetailLength ? text : text.Substring(0, MaxFailureDetailLength);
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
                throw new HttpException(response.StatusCode);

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

        private class HttpException(HttpStatusCode code) : Exception($"{code} returned from http request")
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
