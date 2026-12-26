using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.apis
{
    /*
     * Speech-to-text for PC audio with Deepgram's streaming WebSocket API:
     * - Nova-3 / Nova-2 on wss://api.deepgram.com/v1/listen
     * - Flux (flux-*) on wss://api.deepgram.com/v2/listen
     *
     * PC audio (24 kHz mono linear16 PCM) is streamed directly as binary frames.
     * To avoid paying for idle connection time during long silence, the WebSocket closes cleanly
     * with CloseStream after sustained silence and reopens on demand with a short pre-roll buffer
     * so the first syllable is not clipped.
     */
    public static class DeepgramTranscriber
    {
        public const string LISTEN_V1_URL = "wss://api.deepgram.com/v1/listen";
        public const string LISTEN_V2_URL = "wss://api.deepgram.com/v2/listen";

        private const int CHUNK_MS = 100;
        private const int SAMPLES_PER_CHUNK = LoopbackAudioCapture.SAMPLE_RATE * CHUNK_MS / 1000;
        // Below this peak amplitude a chunk counts as silence (about -56 dBFS).
        private const short SILENCE_PEAK = 50;
        // Keep ~400 ms of recent audio while idle so opening the socket on speech doesn't clip the start.
        private const int PRE_ROLL_CHUNKS = 4;
        // Close the WebSocket after at least this much continuous silence to stop per-second stream billing.
        private const int MIN_IDLE_CLOSE_MS = 8000;
        // Stay comfortably below Deepgram's 500-token keyterm cap and URL length limits.
        private const int MAX_KEYTERMS = 80;
        private const int MAX_KEYTERM_CHARS = 1500;

        private static readonly HttpClient apiClient = new()
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        private static readonly object stateLock = new();
        private static CancellationTokenSource? runCTS = null;
        private static long currentRunId = 0;
        private static int balanceAutoSyncAttempted = 0;

        public static event Action? StatusChanged;

        public static bool IsRunning => runCTS != null;
        public static string Status { get; private set; } = "Stopped";

        private static string sessionStatus = "Stopped";
        private static string? captureStatus = null;

        public static void Start()
        {
            lock (stateLock)
            {
                if (runCTS != null)
                    return;
                long runId = Interlocked.Increment(ref currentRunId);
                runCTS = new CancellationTokenSource();
                var token = runCTS.Token;
                captureStatus = null;
                Task.Run(() => RunAsync(runId, token));
            }
            StatusChanged?.Invoke();
        }

        public static void Restart()
        {
            if (!IsRunning)
                return;
            Stop();
            Start();
        }

        public static void Stop()
        {
            CancellationTokenSource? ctsToCancel;
            lock (stateLock)
            {
                if (runCTS == null)
                    return;
                Interlocked.Increment(ref currentRunId);
                ctsToCancel = runCTS;
                runCTS = null;
                captureStatus = null;
            }
            try { ctsToCancel.Cancel(); }
            catch (ObjectDisposedException) { }
            SetStatus("Stopped");
        }

        public static (string? key, string error) ResolveApiKey()
        {
            string raw = Translator.Setting?.Transcription.DeepgramApiKey ?? "";
            string key = new string(raw.Where(c => c > ' ' && c <= '~').ToArray());
            if (key.Length == 0)
                return (null, "No Deepgram API key. Set it in API Setting → Speech Recognition.");

            bool isPrintableAscii = raw.All(c => c <= '~' || char.IsWhiteSpace(c) ||
                                                 c is '\u200B' or '\u200C' or '\u200D' or '\uFEFF');
            if (!isPrintableAscii)
                return (null, "The Deepgram API key contains non-English characters (typed with the Korean keyboard?). " +
                              "Paste the key again in API Setting → Speech Recognition.");

            return (key, "");
        }

        /// <summary>
        /// Queries Deepgram's REST API for the current project's remaining USD credit balance.
        /// Requires an API key with project/billing read scope (e.g. Member / Admin / billing:read).
        /// </summary>
        public static async Task<double> FetchBalanceAsync(CancellationToken token = default)
        {
            var (apiKey, keyError) = ResolveApiKey();
            if (apiKey == null)
                throw new InvalidOperationException(keyError);

            using var projReq = new HttpRequestMessage(HttpMethod.Get, "https://api.deepgram.com/v1/projects");
            projReq.Headers.TryAddWithoutValidation("Authorization", $"Token {apiKey}");
            using var projResp = await apiClient.SendAsync(projReq, token);
            string projBody = await projResp.Content.ReadAsStringAsync(token);
            if (!projResp.IsSuccessStatusCode)
            {
                if (projResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new InvalidOperationException(
                        $"API key does not have project/billing read permission (HTTP {(int)projResp.StatusCode}). " +
                        "Enter your remaining balance manually or use a key with billing:read scope.");
                throw new HttpRequestException($"HTTP {(int)projResp.StatusCode}: {(projBody.Length > 200 ? projBody[..200] : projBody)}");
            }

            string? projectId = null;
            using (var projDoc = JsonDocument.Parse(projBody))
            {
                if (projDoc.RootElement.TryGetProperty("projects", out var projects) &&
                    projects.ValueKind == JsonValueKind.Array && projects.GetArrayLength() > 0 &&
                    projects[0].TryGetProperty("project_id", out var pid))
                {
                    projectId = pid.GetString();
                }
            }
            if (string.IsNullOrWhiteSpace(projectId))
                throw new InvalidOperationException("No Deepgram project was found for this API key.");

            using var balReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.deepgram.com/v1/projects/{projectId}/balances");
            balReq.Headers.TryAddWithoutValidation("Authorization", $"Token {apiKey}");
            using var balResp = await apiClient.SendAsync(balReq, token);
            string balBody = await balResp.Content.ReadAsStringAsync(token);
            if (!balResp.IsSuccessStatusCode)
            {
                if (balResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new InvalidOperationException(
                        $"API key does not have billing:read permission (HTTP {(int)balResp.StatusCode}). " +
                        "Enter your remaining balance manually.");
                throw new HttpRequestException($"HTTP {(int)balResp.StatusCode}: {(balBody.Length > 200 ? balBody[..200] : balBody)}");
            }

            double totalUsd = 0;
            using (var balDoc = JsonDocument.Parse(balBody))
            {
                if (balDoc.RootElement.TryGetProperty("balances", out var balances) &&
                    balances.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in balances.EnumerateArray())
                    {
                        string units = item.TryGetProperty("units", out var u) && u.ValueKind == JsonValueKind.String
                            ? u.GetString() ?? "usd"
                            : "usd";
                        if (!units.Equals("usd", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (item.TryGetProperty("amount", out var amt) && amt.ValueKind == JsonValueKind.Number)
                            totalUsd += amt.GetDouble();
                    }
                }
            }
            return totalUsd;
        }

        private static void TryAutoSyncBalanceOnce()
        {
            if (UsageTracker.DeepgramStartingBalance > 0)
                return;
            if (Interlocked.CompareExchange(ref balanceAutoSyncAttempted, 1, 0) != 0)
                return;
            _ = Task.Run(async () =>
            {
                try
                {
                    double balance = await FetchBalanceAsync();
                    if (balance > 0 && UsageTracker.DeepgramStartingBalance <= 0)
                        UsageTracker.ResetDeepgram(balance);
                }
                catch (Exception) { }
            });
        }

        private static void SetStatus(string status, long? runId = null)
        {
            if (runId.HasValue && runId.Value != Interlocked.Read(ref currentRunId))
                return;
            sessionStatus = status;
            UpdateStatus();
        }

        private static void SetCaptureStatus(string? status, long? runId = null)
        {
            if (runId.HasValue && runId.Value != Interlocked.Read(ref currentRunId))
                return;
            captureStatus = status;
            UpdateStatus();
        }

        private static void UpdateStatus()
        {
            Status = captureStatus == null ? sessionStatus : $"{sessionStatus} · {captureStatus}";
            StatusChanged?.Invoke();
        }

        private static async Task RunAsync(long runId, CancellationToken token)
        {
            var captureLock = new object();
            IPcmAudioSource? capture = null;
            var audioQueue = new ConcurrentQueue<short[]>();
            int captureRestarting = 0;

            void TryStartCapture()
            {
                capture = StartCapture(runId, audioQueue, ex =>
                {
                    if (token.IsCancellationRequested || runId != Interlocked.Read(ref currentRunId))
                        return;
                    if (Interlocked.CompareExchange(ref captureRestarting, 1, 0) != 0)
                        return;
                    Task.Run(async () =>
                    {
                        try
                        {
                            SetCaptureStatus("Reconnecting audio...", runId);
                            while (!token.IsCancellationRequested && runId == Interlocked.Read(ref currentRunId))
                            {
                                await Task.Delay(1500, token);
                                try
                                {
                                    lock (captureLock)
                                    {
                                        if (token.IsCancellationRequested || runId != Interlocked.Read(ref currentRunId))
                                            return;
                                        StopCapture(capture);
                                        capture = null;
                                        TryStartCapture();
                                    }
                                    return;
                                }
                                catch (Exception restartEx)
                                {
                                    SetCaptureStatus($"Audio reconnect failed: {restartEx.Message}", runId);
                                }
                            }
                        }
                        catch (OperationCanceledException) { }
                        finally
                        {
                            Interlocked.Exchange(ref captureRestarting, 0);
                        }
                    });
                });
            }

            try
            {
                lock (captureLock)
                    TryStartCapture();
            }
            catch (Exception ex)
            {
                SetStatus($"[ERROR] Cannot capture PC audio: {ex.Message}", runId);
                Translator.ShowNotice($"[ERROR] Cannot capture PC audio: {ex.Message}");
                lock (stateLock)
                {
                    if (runCTS?.Token == token)
                    {
                        runCTS.Dispose();
                        runCTS = null;
                    }
                }
                return;
            }

            int failures = 0;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var (apiKey, keyError) = ResolveApiKey();
                    if (apiKey == null)
                    {
                        SetStatus($"[ERROR] {keyError}", runId);
                        Translator.ShowNotice($"[ERROR] {keyError}");
                        await Task.Delay(TimeSpan.FromSeconds(5), token);
                        continue;
                    }

                    // Wait for sound before opening a billed WebSocket stream, keeping a short pre-roll buffer.
                    SetStatus("Listening (idle)", runId);
                    var preRoll = await WaitForAudioAsync(audioQueue, token);
                    if (token.IsCancellationRequested)
                        break;

                    var result = await RunSessionAsync(runId, apiKey, audioQueue, preRoll, token);
                    if (token.IsCancellationRequested)
                        break;

                    if (result.ClosedForIdle)
                    {
                        failures = 0;
                        continue;
                    }

                    if (result.IsFatal)
                    {
                        SetStatus($"[ERROR] {result.Message}", runId);
                        Translator.ShowNotice($"[ERROR] Deepgram stopped: {result.Message}");
                        break;
                    }

                    failures = result.WasConnected ? 0 : failures + 1;
                    var delay = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(failures, 5))));
                    SetStatus($"Reconnecting in {delay.TotalSeconds:0}s... ({result.Message})", runId);
                    await Task.Delay(delay, token);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                lock (captureLock)
                {
                    StopCapture(capture);
                    capture = null;
                }
                lock (stateLock)
                {
                    if (runCTS?.Token == token)
                    {
                        runCTS.Dispose();
                        runCTS = null;
                    }
                }
                StatusChanged?.Invoke();
            }
        }

        private static IPcmAudioSource StartCapture(long runId, ConcurrentQueue<short[]> audioQueue,
            Action<Exception?> onLoopbackStopped)
        {
            string appName = Translator.Setting.Transcription.AudioApp;
            IPcmAudioSource capture;
            if (string.IsNullOrWhiteSpace(appName))
            {
                SetCaptureStatus(null, runId);
                var loopback = new LoopbackAudioCapture();
                loopback.Stopped += onLoopbackStopped;
                capture = loopback;
            }
            else
            {
                var appCapture = new ProcessLoopbackCapture(appName);
                appCapture.StatusChanged += status => SetCaptureStatus(status, runId);
                capture = appCapture;
            }
            capture.SamplesAvailable += samples => audioQueue.Enqueue(samples);
            capture.Start();
            return capture;
        }

        private static void StopCapture(IPcmAudioSource? current)
        {
            if (current == null)
                return;
            try
            {
                current.Stop();
                current.Dispose();
            }
            catch (Exception) { }
        }

        private static async Task<List<short>> WaitForAudioAsync(ConcurrentQueue<short[]> audioQueue,
            CancellationToken token)
        {
            var ring = new Queue<short[]>();
            var pending = new List<short>(SAMPLES_PER_CHUNK * 2);

            while (!token.IsCancellationRequested)
            {
                await Task.Delay(CHUNK_MS, token);
                pending.Clear();
                while (audioQueue.TryDequeue(out var samples))
                    pending.AddRange(samples);

                if (pending.Count == 0)
                    continue;

                bool isSilent = IsSilent(pending);
                if (!isSilent)
                {
                    var preRoll = new List<short>(PRE_ROLL_CHUNKS * SAMPLES_PER_CHUNK + pending.Count);
                    foreach (var chunk in ring)
                        preRoll.AddRange(chunk);
                    preRoll.AddRange(pending);
                    return preRoll;
                }

                ring.Enqueue(pending.ToArray());
                while (ring.Count > PRE_ROLL_CHUNKS)
                    ring.Dequeue();
            }
            return [];
        }

        private static bool IsSilent(List<short> samples)
        {
            foreach (var sample in samples)
            {
                if (sample > SILENCE_PEAK || sample < -SILENCE_PEAK)
                    return false;
            }
            return true;
        }

        private record SessionResult(bool IsFatal, bool WasConnected, string Message, bool ClosedForIdle = false);

        private sealed class SessionState : IDisposable
        {
            public readonly SemaphoreSlim SendLock = new(1, 1);
            public string Model = TranscriptionSetting.MODEL_DEEPGRAM_NOVA3;
            public bool IsFlux;
            public bool IsMultilingual;
            public DateTime LastSoundTime = DateTime.UtcNow;
            public DateTime UtteranceStartTime = DateTime.MinValue;
            public DateTime FinalizeSentTime = DateTime.MinValue;
            public readonly StringBuilder FinalizedUtterance = new();
            public string? DetectedLanguage = null;
            public string? FatalError = null;
            public bool ClosedForIdle = false;

            public void Dispose() => SendLock.Dispose();
        }

        private static async Task<SessionResult> RunSessionAsync(long runId, string apiKey,
            ConcurrentQueue<short[]> audioQueue, List<short> preRoll, CancellationToken token)
        {
            var settings = Translator.Setting.Transcription;
            string model = string.IsNullOrWhiteSpace(settings.DeepgramModel)
                ? TranscriptionSetting.MODEL_DEEPGRAM_NOVA3
                : settings.DeepgramModel.Trim();
            bool isFlux = model.StartsWith("flux-", StringComparison.OrdinalIgnoreCase);
            var languages = settings.GetLanguageList();
            bool isMultilingual = isFlux
                ? model.Contains("multi", StringComparison.OrdinalIgnoreCase)
                : languages.Count != 1 || languages[0].Equals("multi", StringComparison.OrdinalIgnoreCase);
            string url = BuildListenUrl(settings, model, isFlux);

            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Authorization", $"Token {apiKey}");
            ws.Options.CollectHttpResponseDetails = true;

            SetStatus("Connecting...", runId);
            try
            {
                using var connectCTS = CancellationTokenSource.CreateLinkedTokenSource(token);
                connectCTS.CancelAfter(TimeSpan.FromSeconds(15));
                await ws.ConnectAsync(new Uri(url), connectCTS.Token);
            }
            catch (Exception ex) when (ex is WebSocketException || ex is OperationCanceledException && !token.IsCancellationRequested)
            {
                if (ws.HttpStatusCode == HttpStatusCode.Unauthorized)
                    return new SessionResult(true, false, "The Deepgram API key was rejected (401).");
                if (ws.HttpStatusCode == HttpStatusCode.PaymentRequired)
                    return new SessionResult(true, false, "Deepgram credit is exhausted (402). Check console.deepgram.com.");
                if (ws.HttpStatusCode == HttpStatusCode.Forbidden)
                    return new SessionResult(true, false, "Deepgram access denied (403). Check your API key permissions.");
                if (ws.HttpStatusCode == HttpStatusCode.BadRequest)
                    return new SessionResult(true, false, $"Invalid Deepgram setting for model '{model}' (400). Check language/model.");
                string code = ws.HttpStatusCode != 0 ? $"HTTP {(int)ws.HttpStatusCode}" : ex.Message;
                return new SessionResult(false, false, $"Connection failed: {code}");
            }

            TryAutoSyncBalanceOnce();

            using var state = new SessionState
            {
                Model = model,
                IsFlux = isFlux,
                IsMultilingual = isMultilingual
            };
            SetStatus($"Listening (Deepgram {model})", runId);

            using var sessionCTS = CancellationTokenSource.CreateLinkedTokenSource(token);
            var sendTask = SendLoopAsync(ws, state, audioQueue, preRoll, sessionCTS, sessionCTS.Token);
            string closeReason;
            try
            {
                closeReason = await ReceiveLoopAsync(ws, state, sessionCTS.Token);
            }
            catch (Exception ex) when (ex is WebSocketException || ex is IOException)
            {
                closeReason = $"Connection lost: {ex.Message}";
            }
            finally
            {
                sessionCTS.Cancel();
                try { await sendTask; } catch (Exception) { }
                lock (state)
                    FlushFinalizedUtterance(state);
            }

            if (ws.State == WebSocketState.Open)
            {
                try
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                }
                catch (Exception) { }
            }

            if (state.ClosedForIdle)
                return new SessionResult(false, true, "Idle", ClosedForIdle: true);
            if (state.FatalError != null)
                return new SessionResult(true, true, state.FatalError);
            return new SessionResult(false, true, closeReason);
        }

        private static string BuildListenUrl(TranscriptionSetting settings, string model, bool isFlux)
        {
            var query = new List<string>
            {
                $"model={Uri.EscapeDataString(model)}",
                "encoding=linear16",
                $"sample_rate={LoopbackAudioCapture.SAMPLE_RATE}"
            };

            var languages = settings.GetLanguageList();
            int silenceMs = Math.Clamp(settings.SilenceDurationMs, 200, 3000);

            if (isFlux)
            {
                int eotTimeoutMs = Math.Clamp(Math.Max(500, silenceMs * 2), 500, 60000);
                query.Add($"eot_timeout_ms={eotTimeoutMs}");
                if (languages.Count == 1 && !languages[0].Equals("multi", StringComparison.OrdinalIgnoreCase))
                    query.Add($"language_hint={Uri.EscapeDataString(languages[0])}");
                AppendKeywords(query, "keyterm", settings.GetKeywordList());
                return $"{LISTEN_V2_URL}?{string.Join('&', query)}";
            }

            int utteranceEndMs = Math.Clamp(Math.Max(1000, silenceMs + 500), 1000, 5000);
            query.Add("channels=1");
            query.Add("interim_results=true");
            query.Add("smart_format=true");
            query.Add("punctuate=true");
            query.Add($"endpointing={silenceMs}");
            query.Add($"utterance_end_ms={utteranceEndMs}");

            if (languages.Count == 1)
                query.Add($"language={Uri.EscapeDataString(languages[0])}");
            else
                query.Add("language=multi");

            string keywordParam = model.StartsWith("nova-2", StringComparison.OrdinalIgnoreCase)
                ? "keywords"
                : "keyterm";
            AppendKeywords(query, keywordParam, settings.GetKeywordList());

            return $"{LISTEN_V1_URL}?{string.Join('&', query)}";
        }

        private static void AppendKeywords(List<string> query, string paramName, List<string> keywords)
        {
            int count = 0;
            int totalChars = 0;
            foreach (var keyword in keywords)
            {
                string trimmed = keyword.Trim();
                if (trimmed.Length == 0)
                    continue;
                if (count >= MAX_KEYTERMS || totalChars + trimmed.Length > MAX_KEYTERM_CHARS)
                    break;
                query.Add($"{paramName}={Uri.EscapeDataString(trimmed)}");
                count++;
                totalChars += trimmed.Length;
            }
        }

        private static async Task SendLoopAsync(ClientWebSocket ws, SessionState state,
            ConcurrentQueue<short[]> audioQueue, List<short> preRoll,
            CancellationTokenSource sessionCTS, CancellationToken token)
        {
            var pending = new List<short>(SAMPLES_PER_CHUNK * 4);
            double unreportedSeconds = 0;
            try
            {
                if (preRoll.Count > 0)
                {
                    pending.AddRange(preRoll);
                    await SendAudioAsync(ws, state.SendLock, pending, token);
                    unreportedSeconds += (double)pending.Count / LoopbackAudioCapture.SAMPLE_RATE;
                    pending.Clear();
                }

                var lastTick = DateTime.UtcNow;
                while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    await Task.Delay(CHUNK_MS, token);
                    var now = DateTime.UtcNow;

                    bool hasAudio = false;
                    while (audioQueue.TryDequeue(out var samples))
                    {
                        pending.AddRange(samples);
                        hasAudio = true;
                    }
                    // Loopback delivers nothing while nothing plays; send silent PCM so Deepgram VAD can end the turn.
                    if (!hasAudio)
                    {
                        int gap = (int)Math.Clamp((now - lastTick).TotalMilliseconds, 0, 500) * LoopbackAudioCapture.SAMPLE_RATE / 1000;
                        if (gap > 0)
                            pending.AddRange(new short[gap]);
                    }
                    lastTick = now;

                    if (pending.Count > 0)
                    {
                        if (!IsSilent(pending))
                            state.LastSoundTime = now;
                        await SendAudioAsync(ws, state.SendLock, pending, token);
                        unreportedSeconds += (double)pending.Count / LoopbackAudioCapture.SAMPLE_RATE;
                        pending.Clear();

                        if (unreportedSeconds >= 2.0)
                        {
                            UsageTracker.AddDeepgramTranscription(state.Model, state.IsMultilingual, unreportedSeconds);
                            unreportedSeconds = 0;
                        }
                    }

                    // Cut very long continuous monologues so subtitles don't lag too far behind.
                    int maxTurn = Translator.Setting.Transcription.MaxTurnSeconds;
                    bool shouldForceEnd = false;
                    lock (state)
                    {
                        if (maxTurn > 0 && state.UtteranceStartTime != DateTime.MinValue &&
                            now - state.UtteranceStartTime >= TimeSpan.FromSeconds(maxTurn) &&
                            now - state.FinalizeSentTime >= TimeSpan.FromSeconds(2))
                        {
                            state.FinalizeSentTime = now;
                            shouldForceEnd = true;
                        }
                    }
                    if (shouldForceEnd)
                    {
                        string controlType = state.IsFlux ? "ForceEndTurn" : "Finalize";
                        await SendTextAsync(ws, state.SendLock, $"{{\"type\":\"{controlType}\"}}", token);
                    }

                    // Close cleanly after sustained silence to stop per-second billing; reopens automatically on sound.
                    int silenceMs = Math.Clamp(Translator.Setting.Transcription.SilenceDurationMs, 200, 3000);
                    var idleClose = TimeSpan.FromMilliseconds(Math.Max(MIN_IDLE_CLOSE_MS, silenceMs + 3500));
                    if (now - state.LastSoundTime >= idleClose)
                    {
                        state.ClosedForIdle = true;
                        await SendTextAsync(ws, state.SendLock, "{\"type\":\"CloseStream\"}", token);
                        // Ensure ReceiveLoopAsync finishes promptly even if the network drops right after CloseStream.
                        sessionCTS.CancelAfter(TimeSpan.FromSeconds(3));
                        return;
                    }
                }
            }
            finally
            {
                if (unreportedSeconds > 0)
                    UsageTracker.AddDeepgramTranscription(state.Model, state.IsMultilingual, unreportedSeconds);
            }
        }

        private static async Task<string> ReceiveLoopAsync(ClientWebSocket ws, SessionState state, CancellationToken token)
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();

            while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, token);
                if (result.MessageType == WebSocketMessageType.Close)
                    return $"Server closed the session ({ws.CloseStatusDescription ?? ws.CloseStatus?.ToString()})";

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                    continue;

                string json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                try
                {
                    lock (state)
                    {
                        if (state.IsFlux)
                            HandleV2Event(json, state);
                        else
                            HandleV1Event(json, state);
                    }
                }
                catch (JsonException) { }

                if (state.FatalError != null)
                    return state.FatalError;
            }
            return "Session ended";
        }

        private static void HandleV1Event(string json, SessionState state)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? type = root.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;

            switch (type)
            {
                case "Results":
                    HandleV1Results(root, state);
                    break;

                case "UtteranceEnd":
                    FlushFinalizedUtterance(state);
                    break;

                case "Error":
                    HandleErrorEvent(root, state);
                    break;
            }
        }

        private static void HandleV1Results(JsonElement root, SessionState state)
        {
            if (!root.TryGetProperty("channel", out var channel) || channel.ValueKind != JsonValueKind.Object ||
                !channel.TryGetProperty("alternatives", out var alternatives) ||
                alternatives.ValueKind != JsonValueKind.Array || alternatives.GetArrayLength() == 0)
                return;

            var alt = alternatives[0];
            string transcript = alt.TryGetProperty("transcript", out var tProp)
                ? (tProp.GetString() ?? "").Trim()
                : "";
            bool isFinal = root.TryGetProperty("is_final", out var finalProp) && finalProp.ValueKind == JsonValueKind.True;
            bool speechFinal = root.TryGetProperty("speech_final", out var speechProp) && speechProp.ValueKind == JsonValueKind.True;
            bool fromFinalize = root.TryGetProperty("from_finalize", out var fromFinProp) && fromFinProp.ValueKind == JsonValueKind.True;

            string? chunkLang = ExtractDetectedLanguage(alt);
            if (transcript.Length > 0 && state.UtteranceStartTime == DateTime.MinValue)
                state.UtteranceStartTime = DateTime.UtcNow;

            if (isFinal)
            {
                if (transcript.Length > 0)
                {
                    AppendSegment(state.FinalizedUtterance, transcript);
                    MergeDetectedLanguage(state, chunkLang);
                }

                if (speechFinal || fromFinalize)
                    FlushFinalizedUtterance(state);
                else if (state.FinalizedUtterance.Length > 0)
                    Translator.ShowPartialTranscript(state.FinalizedUtterance.ToString());
            }
            else if (transcript.Length > 0)
            {
                string preview = state.FinalizedUtterance.Length == 0
                    ? transcript
                    : JoinSegments(state.FinalizedUtterance.ToString(), transcript);
                Translator.ShowPartialTranscript(preview);
            }
        }

        private static void HandleV2Event(string json, SessionState state)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string? type = root.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;

            switch (type)
            {
                case "TurnInfo":
                    string? evt = root.TryGetProperty("event", out var evtProp) ? evtProp.GetString() : null;
                    string transcript = root.TryGetProperty("transcript", out var tProp)
                        ? (tProp.GetString() ?? "").Trim()
                        : "";
                    string? lang = ExtractDetectedLanguage(root);

                    if (evt == "EndOfTurn")
                    {
                        state.UtteranceStartTime = DateTime.MinValue;
                        state.FinalizeSentTime = DateTime.MinValue;
                        if (transcript.Length > 0)
                            Translator.SubmitTranscript(transcript, lang);
                    }
                    else if (evt is "StartOfTurn" or "Update" or "EagerEndOfTurn")
                    {
                        if (transcript.Length > 0)
                        {
                            if (state.UtteranceStartTime == DateTime.MinValue)
                                state.UtteranceStartTime = DateTime.UtcNow;
                            Translator.ShowPartialTranscript(transcript);
                        }
                    }
                    break;

                case "Error":
                case "FatalError":
                    HandleErrorEvent(root, state);
                    break;
            }
        }

        private static void HandleErrorEvent(JsonElement root, SessionState state)
        {
            string message =
                (root.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null) ??
                (root.TryGetProperty("err_msg", out var em) && em.ValueKind == JsonValueKind.String ? em.GetString() : null) ??
                (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null) ??
                "Deepgram error";
            string? code = root.TryGetProperty("err_code", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString()
                : null;

            if (code is "INVALID_AUTH" or "INSUFFICIENT_PERMISSIONS" or "BAD_REQUEST")
                state.FatalError = $"{code}: {message}";
            else
                Translator.ShowNotice($"[WARNING] Deepgram: {message}");
        }

        private static string? ExtractDetectedLanguage(JsonElement element)
        {
            if (element.TryGetProperty("languages", out var langs) && langs.ValueKind == JsonValueKind.Array)
            {
                int count = langs.GetArrayLength();
                if (count == 1 && langs[0].ValueKind == JsonValueKind.String)
                    return langs[0].GetString();
                if (count > 1)
                    return "mixed";
            }
            if (element.TryGetProperty("language", out var lang) && lang.ValueKind == JsonValueKind.String)
                return lang.GetString();
            return null;
        }

        private static void MergeDetectedLanguage(SessionState state, string? chunkLang)
        {
            if (string.IsNullOrWhiteSpace(chunkLang))
                return;
            if (state.DetectedLanguage == null)
                state.DetectedLanguage = chunkLang;
            else if (!state.DetectedLanguage.Equals(chunkLang, StringComparison.OrdinalIgnoreCase))
                state.DetectedLanguage = "mixed";
        }

        private static void FlushFinalizedUtterance(SessionState state)
        {
            string text = state.FinalizedUtterance.ToString().Trim();
            string? lang = state.DetectedLanguage;
            state.FinalizedUtterance.Clear();
            state.DetectedLanguage = null;
            state.UtteranceStartTime = DateTime.MinValue;
            state.FinalizeSentTime = DateTime.MinValue;

            if (text.Length > 0)
                Translator.SubmitTranscript(text, lang);
        }

        private static void AppendSegment(StringBuilder target, string segment)
        {
            if (target.Length > 0 && NeedsSpaceBetween(target[^1], segment[0]))
                target.Append(' ');
            target.Append(segment);
        }

        private static string JoinSegments(string left, string right)
        {
            if (left.Length == 0)
                return right;
            if (right.Length == 0)
                return left;
            return NeedsSpaceBetween(left[^1], right[0]) ? $"{left} {right}" : $"{left}{right}";
        }

        private static bool NeedsSpaceBetween(char prev, char next)
        {
            if (char.IsWhiteSpace(prev) || char.IsWhiteSpace(next))
                return false;
            if (TextUtil.isCJChar(prev) || TextUtil.isCJChar(next))
                return false;
            return true;
        }

        private static async Task SendAudioAsync(ClientWebSocket ws, SemaphoreSlim sendLock,
            List<short> samples, CancellationToken token)
        {
            var bytes = new byte[samples.Count * 2];
            Buffer.BlockCopy(samples.ToArray(), 0, bytes, 0, bytes.Length);
            await sendLock.WaitAsync(token);
            try
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Binary, true, token);
            }
            finally
            {
                sendLock.Release();
            }
        }

        private static async Task SendTextAsync(ClientWebSocket ws, SemaphoreSlim sendLock,
            string json, CancellationToken token)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            await sendLock.WaitAsync(token);
            try
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, token);
            }
            finally
            {
                sendLock.Release();
            }
        }
    }
}
