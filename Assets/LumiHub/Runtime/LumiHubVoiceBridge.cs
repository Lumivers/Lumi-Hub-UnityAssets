using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

public class LumiHubVoiceBridge : MonoBehaviour
{
    private enum VoiceSessionState
    {
        Disconnected,
        Connecting,
        Authenticating,
        Ready,
        Requesting,
        Streaming,
        Playing,
        Interrupted,
        Error
    }

    [Header("Connection")]
    [SerializeField] private string wsUrl = "ws://127.0.0.1:8765";
    [SerializeField] private string accessKey = "";
    [SerializeField] private bool autoConnectOnStart = true;

    [Header("Reliability")]
    [SerializeField] private bool autoReconnectOnDisconnect = true;
    [SerializeField] private float reconnectInitialDelaySeconds = 1.0f;
    [SerializeField] private float reconnectMaxDelaySeconds = 8.0f;
    [SerializeField] private bool interruptBeforeNewRequest = true;
    [SerializeField] private float interruptAckTimeoutSeconds = 2.0f;

    [Header("Auth")]
    [SerializeField] private string username = "unity_smoke";
    [SerializeField] private string password = "unity_smoke_123";
    [SerializeField] private bool autoRegisterIfLoginFails = true;

    [Header("Voice Request")]
    [SerializeField] private string provider = "dashscope";
    [SerializeField] private string voiceId = "";
    [SerializeField] private string dashScopeApiKey = "";
    [SerializeField] private bool useSsml = true;
    [SerializeField] private bool autoStyle = true;
    [SerializeField] private float rate = 1.0f;
    [SerializeField] private float pitch = 1.0f;
    [SerializeField] private int volume = 50;
    [SerializeField] private bool autoBreak = true;
    [SerializeField] private int commaBreakMs = 120;
    [SerializeField] private int sentenceBreakMs = 220;

    [Header("Playback")]
    [SerializeField] private AudioSource outputAudioSource;
    [SerializeField] private bool stopPreviousClipBeforePlay = true;

    [Header("Runtime Status")]
    [SerializeField] private VoiceSessionState sessionState = VoiceSessionState.Disconnected;
    [SerializeField] private string activeTurnIdForDebug = "";
    [SerializeField] private int lastChunkCount;
    [SerializeField] private int lastLatencyMs = -1;
    [SerializeField] private string lastError = "";

    private ClientWebSocket _ws;
    private CancellationTokenSource _cts;
    private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
    private readonly SemaphoreSlim _connectLock = new SemaphoreSlim(1, 1);
    private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();
    private readonly object _interruptLock = new object();

    private bool _connected;
    private bool _authenticated;
    private bool _registerAttempted;
    private bool _manualDisconnect;
    private bool _isReconnecting;

    private string _activeTurnId = "";
    private readonly Dictionary<string, SortedDictionary<int, byte[]>> _turnChunks = new Dictionary<string, SortedDictionary<int, byte[]>>();
    private readonly Dictionary<string, string> _turnFormats = new Dictionary<string, string>();
    private readonly Dictionary<string, long> _turnRequestTimestamps = new Dictionary<string, long>();
    private readonly HashSet<string> _pendingInterruptAckTurns = new HashSet<string>();

    private void Start()
    {
        if (outputAudioSource == null)
        {
            outputAudioSource = GetComponent<AudioSource>();
        }

        if (autoConnectOnStart)
        {
            _ = ConnectAndLoginAsync();
        }
        else
        {
            SetState(VoiceSessionState.Disconnected);
        }
    }

    private void Update()
    {
        while (_mainThreadQueue.TryDequeue(out var action))
        {
            action?.Invoke();
        }
    }

    private async void OnDestroy()
    {
        await DisconnectAsync();
    }

    public async Task ConnectAndLoginAsync()
    {
        await _connectLock.WaitAsync();
        try
        {
            _manualDisconnect = false;

            if (_ws != null && _ws.State == WebSocketState.Open)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            _ws = new ClientWebSocket();
            SetState(VoiceSessionState.Connecting);

            try
            {
                await _ws.ConnectAsync(new Uri(wsUrl), _cts.Token);
                _connected = true;
                _authenticated = false;
                lastError = "";
                LogInfo("WebSocket connected.");

                await SendConnectAsync();
                _ = ReceiveLoopAsync();
            }
            catch (Exception ex)
            {
                RecordError($"Connect failed: {ex.Message}");
                _ = HandleUnexpectedDisconnectAsync("connect failed", ex);
            }
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public Task DisconnectAsync()
    {
        return DisconnectInternalAsync(true);
    }

    private async Task DisconnectInternalAsync(bool manual)
    {
        _manualDisconnect = manual;

        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // ignored
        }

        if (_ws != null)
        {
            try
            {
                if (_ws.State == WebSocketState.Open || _ws.State == WebSocketState.CloseReceived)
                {
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                }
            }
            catch
            {
                // ignored
            }

            _ws.Dispose();
            _ws = null;
        }

        _connected = false;
        _authenticated = false;
        _registerAttempted = false;
        SetState(VoiceSessionState.Disconnected);
    }

    public async Task SpeakAsync(string text, string customSsml = "")
    {
        if (!_connected)
        {
            await ConnectAndLoginAsync();
        }

        if (!_authenticated)
        {
            LogWarning("Not authenticated yet; speak request skipped.");
            return;
        }

        if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(customSsml))
        {
            LogWarning("SpeakAsync ignored because both text and customSsml are empty.");
            return;
        }

        if (interruptBeforeNewRequest && !string.IsNullOrWhiteSpace(_activeTurnId))
        {
            LogInfo($"Interrupt previous turn before new request. turn_id={_activeTurnId}");
            await InterruptAsync();
        }

        var turnId = NewShortId();
        _activeTurnId = turnId;
        activeTurnIdForDebug = turnId;
        lastChunkCount = 0;
        lastLatencyMs = -1;
        _turnRequestTimestamps[turnId] = CurrentTimestampMs();
        SetState(VoiceSessionState.Requesting);

        var req = new VoiceTtsRequestMessage
        {
            message_id = NewShortId(),
            type = "VOICE_TTS_REQUEST",
            source = "client",
            target = "host",
            timestamp = CurrentTimestampMs(),
            payload = new VoiceTtsRequestPayload
            {
                text = text,
                turn_id = turnId,
                provider = provider,
                voice_id = voiceId,
                use_ssml = useSsml,
                auto_style = autoStyle,
                ssml = customSsml,
                style_plan = new StylePlanPayload
                {
                    rate = rate,
                    pitch = pitch,
                    volume = volume,
                    auto_break = autoBreak,
                    comma_break_ms = commaBreakMs,
                    sentence_break_ms = sentenceBreakMs,
                }
            }
        };

        await SendJsonAsync(JsonUtility.ToJson(req));
        LogInfo($"VOICE_TTS_REQUEST sent. turn_id={turnId}");
    }

    public async Task InterruptAsync()
    {
        if (!_connected || string.IsNullOrWhiteSpace(_activeTurnId))
        {
            return;
        }

        var turnId = _activeTurnId;

        var req = new VoiceInterruptMessage
        {
            message_id = NewShortId(),
            type = "VOICE_INTERRUPT",
            source = "client",
            target = "host",
            timestamp = CurrentTimestampMs(),
            payload = new VoiceInterruptPayload
            {
                turn_id = turnId
            }
        };

        await SendJsonAsync(JsonUtility.ToJson(req));

        lock (_interruptLock)
        {
            _pendingInterruptAckTurns.Add(turnId);
        }
        _ = WatchInterruptAckTimeoutAsync(turnId);

        // Local immediate interruption for best responsiveness.
        StopAndClearActiveAudio(turnId);
        SetState(VoiceSessionState.Interrupted);
        LogInfo($"VOICE_INTERRUPT sent. turn_id={turnId}");
    }

    public void SpeakSample()
    {
        _ = SpeakAsync("你好，这是一条来自 Unity 的语音测试。");
    }

    [ContextMenu("LumiHub/Connect And Login")]
    private void ConnectAndLoginFromInspector()
    {
        _ = ConnectAndLoginAsync();
    }

    [ContextMenu("LumiHub/Speak Sample")]
    private void SpeakSampleFromInspector()
    {
        SpeakSample();
    }

    [ContextMenu("LumiHub/Interrupt")]
    private void InterruptFromInspector()
    {
        _ = InterruptAsync();
    }

    [ContextMenu("LumiHub/Push Voice Config")]
    private void PushVoiceConfigFromInspector()
    {
        _ = PushVoiceConfigAsync();
    }

    private async Task SendConnectAsync()
    {
        var msg = new ConnectMessage
        {
            message_id = NewShortId(),
            type = "CONNECT",
            source = "client",
            target = "host",
            timestamp = CurrentTimestampMs(),
            payload = new ConnectPayload
            {
                client = "unity",
                access_key = accessKey
            }
        };

        await SendJsonAsync(JsonUtility.ToJson(msg));
    }

    private async Task SendLoginAsync()
    {
        var msg = new AuthMessage
        {
            message_id = NewShortId(),
            type = "AUTH_LOGIN",
            source = "client",
            target = "host",
            timestamp = CurrentTimestampMs(),
            payload = new AuthPayload
            {
                username = username,
                password = password
            }
        };

        await SendJsonAsync(JsonUtility.ToJson(msg));
    }

    private async Task SendRegisterAsync()
    {
        var msg = new AuthMessage
        {
            message_id = NewShortId(),
            type = "AUTH_REGISTER",
            source = "client",
            target = "host",
            timestamp = CurrentTimestampMs(),
            payload = new AuthPayload
            {
                username = username,
                password = password
            }
        };

        await SendJsonAsync(JsonUtility.ToJson(msg));
    }

    public async Task RequestVoiceConfigAsync()
    {
        if (!_connected || !_authenticated)
        {
            LogWarning("RequestVoiceConfigAsync skipped because auth is not ready.");
            return;
        }

        var msg = new VoiceConfigGetMessage
        {
            message_id = NewShortId(),
            type = "VOICE_CONFIG_GET",
            source = "client",
            target = "host",
            timestamp = CurrentTimestampMs(),
            payload = new EmptyPayload()
        };

        await SendJsonAsync(JsonUtility.ToJson(msg));
    }

    public async Task PushVoiceConfigAsync(bool clearApiKey = false)
    {
        if (!_connected || !_authenticated)
        {
            LogWarning("PushVoiceConfigAsync skipped because auth is not ready.");
            return;
        }

        if (!clearApiKey && string.IsNullOrWhiteSpace(voiceId) && string.IsNullOrWhiteSpace(dashScopeApiKey))
        {
            LogWarning("PushVoiceConfigAsync skipped because both voiceId and dashScopeApiKey are empty.");
            return;
        }

        var msg = new VoiceConfigSetMessage
        {
            message_id = NewShortId(),
            type = "VOICE_CONFIG_SET",
            source = "client",
            target = "host",
            timestamp = CurrentTimestampMs(),
            payload = new VoiceConfigSetPayload
            {
                config = new VoiceConfigPayload
                {
                    provider = provider,
                    voice_id = voiceId,
                    api_key = dashScopeApiKey,
                    clear_api_key = clearApiKey,
                }
            }
        };

        await SendJsonAsync(JsonUtility.ToJson(msg));
    }

    private async Task SendJsonAsync(string json)
    {
        if (_ws == null || _ws.State != WebSocketState.Open)
        {
            LogWarning("Send skipped because websocket is not open.");
            return;
        }

        await _sendLock.WaitAsync();
        try
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _cts.Token);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[8192];

        try
        {
            while (_ws != null && _ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        LogWarning("WebSocket closed by server.");
                        _ = HandleUnexpectedDisconnectAsync("server closed connection", null);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                var json = Encoding.UTF8.GetString(ms.ToArray());
                HandleIncomingJson(json);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal during shutdown.
        }
        catch (Exception ex)
        {
            _ = HandleUnexpectedDisconnectAsync("receive loop failed", ex);
        }
    }

    private void HandleIncomingJson(string json)
    {
        var probe = JsonUtility.FromJson<TypeProbeMessage>(json);
        if (probe == null || string.IsNullOrWhiteSpace(probe.type))
        {
            return;
        }

        switch (probe.type)
        {
            case "CONNECT":
                {
                SetState(VoiceSessionState.Authenticating);
                    _ = SendLoginAsync();
                    break;
                }
            case "AUTH_RESPONSE":
                {
                    var auth = JsonUtility.FromJson<AuthResponseMessage>(json);
                    var status = auth?.payload?.status ?? "";
                    if (string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
                    {
                        _authenticated = true;
                        _registerAttempted = false;
                        SetState(VoiceSessionState.Ready);
                        LogInfo("AUTH_RESPONSE success.");
                        if (!string.IsNullOrWhiteSpace(dashScopeApiKey) || !string.IsNullOrWhiteSpace(voiceId))
                        {
                            _ = PushVoiceConfigAsync();
                        }
                        else
                        {
                            _ = RequestVoiceConfigAsync();
                        }
                    }
                    else
                    {
                        var message = auth?.payload?.message ?? "";
                        if (autoRegisterIfLoginFails && !_registerAttempted)
                        {
                            _registerAttempted = true;
                            _ = SendRegisterAsync();
                            LogWarning($"AUTH_LOGIN failed ({message}), trying AUTH_REGISTER.");
                        }
                        else
                        {
                            RecordError($"AUTH failed: {message}");
                        }
                    }
                    break;
                }
            case "VOICE_CONFIG_RESPONSE":
                {
                    var cfg = JsonUtility.FromJson<VoiceConfigResponseMessage>(json);
                    var status = cfg?.payload?.status ?? "";
                    if (!string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
                    {
                        LogWarning($"VOICE_CONFIG_RESPONSE failed: {cfg?.payload?.message}");
                        break;
                    }

                    var remoteCfg = cfg?.payload?.config;
                    if (remoteCfg != null)
                    {
                        if (string.IsNullOrWhiteSpace(voiceId) && !string.IsNullOrWhiteSpace(remoteCfg.voice_id))
                        {
                            voiceId = remoteCfg.voice_id;
                        }
                        LogInfo($"VOICE_CONFIG_RESPONSE source={remoteCfg.api_key_source}, configured={remoteCfg.api_key_configured}, voice={remoteCfg.voice_id}");
                    }
                    break;
                }
            case "VOICE_CONFIG_SET_RESPONSE":
                {
                    var cfg = JsonUtility.FromJson<VoiceConfigResponseMessage>(json);
                    LogInfo($"VOICE_CONFIG_SET_RESPONSE status={cfg?.payload?.status}, source={cfg?.payload?.config?.api_key_source}, configured={cfg?.payload?.config?.api_key_configured}");
                    break;
                }
            case "TTS_STREAM_START":
                {
                    var msg = JsonUtility.FromJson<TtsStartMessage>(json);
                    var turnId = msg?.payload?.turn_id;
                    if (!string.IsNullOrWhiteSpace(turnId))
                    {
                        _turnChunks[turnId] = new SortedDictionary<int, byte[]>();
                        _turnFormats[turnId] = msg.payload.format ?? "mp3";
                        if (_turnRequestTimestamps.TryGetValue(turnId, out var ts))
                        {
                            lastLatencyMs = (int)Mathf.Clamp(CurrentTimestampMs() - ts, 0, int.MaxValue);
                        }
                        SetState(VoiceSessionState.Streaming);
                    }
                    break;
                }
            case "TTS_STREAM_CHUNK":
                {
                    var msg = JsonUtility.FromJson<TtsChunkMessage>(json);
                    var p = msg?.payload;
                    if (p == null || string.IsNullOrWhiteSpace(p.turn_id))
                    {
                        return;
                    }
                    if (!_turnChunks.TryGetValue(p.turn_id, out var chunks))
                    {
                        chunks = new SortedDictionary<int, byte[]>();
                        _turnChunks[p.turn_id] = chunks;
                    }
                    try
                    {
                        var data = Convert.FromBase64String(p.audio_base64 ?? "");
                        chunks[p.seq] = data;
                        lastChunkCount = chunks.Count;
                    }
                    catch (Exception ex)
                    {
                        RecordError($"Failed decoding chunk: {ex.Message}");
                    }
                    break;
                }
            case "VOICE_INTERRUPT_ACK":
                {
                    var ack = JsonUtility.FromJson<InterruptAckMessage>(json);
                    var turnId = ack?.payload?.turn_id ?? "";
                    lock (_interruptLock)
                    {
                        _pendingInterruptAckTurns.Remove(turnId);
                    }
                    LogInfo($"VOICE_INTERRUPT_ACK status={ack?.payload?.status}, turn_id={turnId}");
                    break;
                }
            case "TTS_STREAM_END":
                {
                    var msg = JsonUtility.FromJson<TtsEndMessage>(json);
                    var p = msg?.payload;
                    if (p == null || string.IsNullOrWhiteSpace(p.turn_id))
                    {
                        return;
                    }

                    if (!string.Equals(p.status, "success", StringComparison.OrdinalIgnoreCase))
                    {
                        LogWarning($"TTS end status={p.status}, detail={p.detail}");
                        StopAndClearActiveAudio(p.turn_id);
                        SetState(VoiceSessionState.Error);
                        return;
                    }

                    if (!_turnChunks.TryGetValue(p.turn_id, out var chunks) || chunks.Count == 0)
                    {
                        LogWarning("TTS ended with no chunks.");
                        StopAndClearActiveAudio(p.turn_id);
                        SetState(VoiceSessionState.Error);
                        return;
                    }

                    var format = _turnFormats.TryGetValue(p.turn_id, out var f) ? f : "mp3";
                    _mainThreadQueue.Enqueue(() => StartCoroutine(PlayTurnChunksCoroutine(p.turn_id, chunks, format)));
                    break;
                }
            case "ERROR_ALERT":
                {
                    var err = JsonUtility.FromJson<ErrorAlertMessage>(json);
                RecordError($"ERROR_ALERT: {err?.payload?.error_code} {err?.payload?.detail}");
                    break;
                }
        }
    }

    private System.Collections.IEnumerator PlayTurnChunksCoroutine(string turnId, SortedDictionary<int, byte[]> chunks, string format)
    {
        byte[] allBytes;
        using (var ms = new MemoryStream())
        {
            foreach (var kv in chunks)
            {
                ms.Write(kv.Value, 0, kv.Value.Length);
            }
            allBytes = ms.ToArray();
        }

        var ext = (format ?? "mp3").Trim().ToLowerInvariant();
        if (ext != "wav" && ext != "ogg" && ext != "mp3")
        {
            ext = "mp3";
        }

        var path = Path.Combine(Application.temporaryCachePath, $"lumi_tts_{turnId}.{ext}");
        File.WriteAllBytes(path, allBytes);

        var audioType = AudioType.MPEG;
        if (ext == "wav") audioType = AudioType.WAV;
        else if (ext == "ogg") audioType = AudioType.OGGVORBIS;

        using var req = UnityWebRequestMultimedia.GetAudioClip("file://" + path, audioType);
        yield return req.SendWebRequest();

        if (req.result != UnityWebRequest.Result.Success)
        {
            RecordError($"Audio load failed: {req.error}");
            StopAndClearActiveAudio(turnId);
            yield break;
        }

        var clip = DownloadHandlerAudioClip.GetContent(req);
        if (clip == null)
        {
            RecordError("Audio clip is null after loading.");
            StopAndClearActiveAudio(turnId);
            yield break;
        }

        if (outputAudioSource == null)
        {
            LogWarning("No AudioSource assigned; cannot play clip.");
            StopAndClearActiveAudio(turnId);
            yield break;
        }

        if (stopPreviousClipBeforePlay)
        {
            outputAudioSource.Stop();
        }

        outputAudioSource.clip = clip;
        outputAudioSource.Play();
        SetState(VoiceSessionState.Playing);

        while (outputAudioSource != null && outputAudioSource.isPlaying && string.Equals(_activeTurnId, turnId, StringComparison.Ordinal))
        {
            yield return null;
        }

        StopAndClearActiveAudio(turnId, clearActiveTurnIfMatch: true, stopPlayback: false);
        if (sessionState != VoiceSessionState.Error && sessionState != VoiceSessionState.Disconnected)
        {
            SetState(VoiceSessionState.Ready);
        }
    }

    private void StopAndClearActiveAudio(string turnId, bool clearActiveTurnIfMatch = true, bool stopPlayback = true)
    {
        if (clearActiveTurnIfMatch && string.Equals(_activeTurnId, turnId, StringComparison.Ordinal))
        {
            _activeTurnId = "";
            activeTurnIdForDebug = "";
        }

        _turnChunks.Remove(turnId);
        _turnFormats.Remove(turnId);
        _turnRequestTimestamps.Remove(turnId);

        if (stopPlayback && outputAudioSource != null && outputAudioSource.isPlaying)
        {
            outputAudioSource.Stop();
        }
    }

    private async Task WatchInterruptAckTimeoutAsync(string turnId)
    {
        var timeout = Mathf.Max(0.2f, interruptAckTimeoutSeconds);
        await Task.Delay(TimeSpan.FromSeconds(timeout));

        bool timeoutReached;
        lock (_interruptLock)
        {
            timeoutReached = _pendingInterruptAckTurns.Remove(turnId);
        }

        if (timeoutReached)
        {
            LogWarning($"VOICE_INTERRUPT_ACK timeout. turn_id={turnId}");
        }
    }

    private async Task HandleUnexpectedDisconnectAsync(string reason, Exception ex)
    {
        if (ex != null)
        {
            RecordError($"{reason}: {ex.Message}");
        }
        else
        {
            LogWarning(reason);
        }

        await DisconnectInternalAsync(false);

        if (autoReconnectOnDisconnect && !_manualDisconnect)
        {
            _ = ReconnectLoopAsync();
        }
    }

    private async Task ReconnectLoopAsync()
    {
        if (_isReconnecting || _manualDisconnect)
        {
            return;
        }

        _isReconnecting = true;
        try
        {
            var delay = Mathf.Max(0.2f, reconnectInitialDelaySeconds);
            var maxDelay = Mathf.Max(delay, reconnectMaxDelaySeconds);

            while (!_manualDisconnect)
            {
                LogInfo($"Try reconnect in {delay:0.0}s ...");
                await Task.Delay(TimeSpan.FromSeconds(delay));

                await ConnectAndLoginAsync();

                if (_ws != null && _ws.State == WebSocketState.Open)
                {
                    LogInfo("Reconnect succeeded.");
                    return;
                }

                delay = Mathf.Min(maxDelay, delay * 2f);
            }
        }
        finally
        {
            _isReconnecting = false;
        }
    }

    private void SetState(VoiceSessionState state)
    {
        sessionState = state;
    }

    private void RecordError(string message)
    {
        lastError = message;
        SetState(VoiceSessionState.Error);
        LogError(message);
    }

    private static string NewShortId()
    {
        return Guid.NewGuid().ToString("N").Substring(0, 8);
    }

    private static long CurrentTimestampMs()
    {
        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    private static void LogInfo(string message)
    {
        Debug.Log($"[LumiHubVoiceBridge] {message}");
    }

    private static void LogWarning(string message)
    {
        Debug.LogWarning($"[LumiHubVoiceBridge] {message}");
    }

    private static void LogError(string message)
    {
        Debug.LogError($"[LumiHubVoiceBridge] {message}");
    }

    [Serializable]
    private class TypeProbeMessage
    {
        public string type;
    }

    [Serializable]
    private class ConnectMessage
    {
        public string message_id;
        public string type;
        public string source;
        public string target;
        public long timestamp;
        public ConnectPayload payload;
    }

    [Serializable]
    private class ConnectPayload
    {
        public string client;
        public string access_key;
    }

    [Serializable]
    private class AuthMessage
    {
        public string message_id;
        public string type;
        public string source;
        public string target;
        public long timestamp;
        public AuthPayload payload;
    }

    [Serializable]
    private class AuthPayload
    {
        public string username;
        public string password;
    }

    [Serializable]
    private class AuthResponseMessage
    {
        public string type;
        public AuthResponsePayload payload;
    }

    [Serializable]
    private class AuthResponsePayload
    {
        public string status;
        public string message;
        public string token;
    }

    [Serializable]
    private class EmptyPayload
    {
    }

    [Serializable]
    private class VoiceConfigGetMessage
    {
        public string message_id;
        public string type;
        public string source;
        public string target;
        public long timestamp;
        public EmptyPayload payload;
    }

    [Serializable]
    private class VoiceConfigSetMessage
    {
        public string message_id;
        public string type;
        public string source;
        public string target;
        public long timestamp;
        public VoiceConfigSetPayload payload;
    }

    [Serializable]
    private class VoiceConfigSetPayload
    {
        public VoiceConfigPayload config;
    }

    [Serializable]
    private class VoiceConfigPayload
    {
        public string provider;
        public string voice_id;
        public string api_key;
        public bool clear_api_key;
    }

    [Serializable]
    private class VoiceConfigResponseMessage
    {
        public string type;
        public VoiceConfigResponsePayload payload;
    }

    [Serializable]
    private class VoiceConfigResponsePayload
    {
        public string status;
        public string message;
        public VoiceConfigStatus config;
    }

    [Serializable]
    private class VoiceConfigStatus
    {
        public string provider;
        public string voice_id;
        public bool api_key_configured;
        public string api_key_source;
        public string api_key_masked;
    }

    [Serializable]
    private class VoiceTtsRequestMessage
    {
        public string message_id;
        public string type;
        public string source;
        public string target;
        public long timestamp;
        public VoiceTtsRequestPayload payload;
    }

    [Serializable]
    private class VoiceTtsRequestPayload
    {
        public string text;
        public string turn_id;
        public string provider;
        public string voice_id;
        public bool use_ssml;
        public bool auto_style;
        public string ssml;
        public StylePlanPayload style_plan;
    }

    [Serializable]
    private class StylePlanPayload
    {
        public float rate;
        public float pitch;
        public int volume;
        public bool auto_break;
        public int comma_break_ms;
        public int sentence_break_ms;
    }

    [Serializable]
    private class VoiceInterruptMessage
    {
        public string message_id;
        public string type;
        public string source;
        public string target;
        public long timestamp;
        public VoiceInterruptPayload payload;
    }

    [Serializable]
    private class VoiceInterruptPayload
    {
        public string turn_id;
    }

    [Serializable]
    private class TtsStartMessage
    {
        public string type;
        public TtsStartPayload payload;
    }

    [Serializable]
    private class TtsStartPayload
    {
        public string turn_id;
        public string provider;
        public string format;
        public int sample_rate;
        public string status;
    }

    [Serializable]
    private class TtsChunkMessage
    {
        public string type;
        public TtsChunkPayload payload;
    }

    [Serializable]
    private class TtsChunkPayload
    {
        public string turn_id;
        public int seq;
        public string audio_base64;
        public string format;
        public int sample_rate;
    }

    [Serializable]
    private class TtsEndMessage
    {
        public string type;
        public TtsEndPayload payload;
    }

    [Serializable]
    private class TtsEndPayload
    {
        public string turn_id;
        public string status;
        public string detail;
        public int seq_count;
    }

    [Serializable]
    private class InterruptAckMessage
    {
        public string type;
        public InterruptAckPayload payload;
    }

    [Serializable]
    private class InterruptAckPayload
    {
        public string turn_id;
        public string status;
    }

    [Serializable]
    private class ErrorAlertMessage
    {
        public string type;
        public ErrorAlertPayload payload;
    }

    [Serializable]
    private class ErrorAlertPayload
    {
        public string error_code;
        public string detail;
    }
}
