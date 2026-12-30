using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AccessRelayStudio.Core;
using AccessRelayStudio.Diagnostics;

namespace AccessRelayStudio.Desktop;

/// <summary>Unified LLM provider manager implementing IStudioLlmService and handling app.llm.* commands.</summary>
internal sealed class StudioLlmManager : IStudioLlmService, IDisposable
{
    private readonly AiProviderStore _providers;
    private readonly SecretStore _secrets;
    private readonly InstalledAudioModels _models;
    private readonly HttpClient _http;
    private readonly LocalLlmRuntime _localRuntime;
    private readonly Func<IReadOnlyList<IAiProviderPlugin>> _aiProviders;
    private bool _disposed;

    internal StudioLlmManager(
        string preferencesDirectory,
        InstalledAudioModels models,
        HttpClient? http = null,
        Func<IReadOnlyList<IAiProviderPlugin>>? aiProviders = null)
    {
        _providers = new AiProviderStore(preferencesDirectory);
        _secrets = new SecretStore(preferencesDirectory);
        _models = models;
        _http = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, UseCookies = false })
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        _localRuntime = new LocalLlmRuntime(models, _http);
        _aiProviders = aiProviders ?? (() => []);
    }

    private IAiProviderPlugin? FindPlugin(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return _aiProviders().FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));
    }

    internal IAiProviderPlugin? GetActivePluginProvider()
    {
        var settings = _providers.Load();
        var plugins = _aiProviders();
        string effectiveActiveId = settings.Providers.Any(p => p.Id == settings.ActiveProviderId)
            || plugins.Any(p => p.Id == settings.ActiveProviderId)
            ? settings.ActiveProviderId
            : settings.Providers[0].Id;
        return plugins.FirstOrDefault(p => string.Equals(p.Id, effectiveActiveId, StringComparison.Ordinal));
    }

    private static PcHardware ReadHardware()
    {
        var reading = SystemPerformanceMonitor.ReadOnce();
        long free = 0;
        try { free = new DriveInfo(Path.GetPathRoot(AppContext.BaseDirectory)!).AvailableFreeSpace; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new(reading.GpuName, (long)(reading.VramTotalBytes ?? 0), (long)(reading.VramUsedBytes ?? 0),
            (long)(reading.MemoryTotalBytes ?? 0), Environment.ProcessorCount, free,
            File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll")));
    }

    public async Task<LlmServiceState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        var settings = _providers.Load();
        var plugins = _aiProviders();
        string effectiveActiveId = settings.Providers.Any(p => p.Id == settings.ActiveProviderId)
            || plugins.Any(p => p.Id == settings.ActiveProviderId)
            ? settings.ActiveProviderId
            : settings.Providers[0].Id;

        var pc = ReadHardware();
        var installed = _models.Read().Where(m => AudioModelCatalog.IsLanguageModel(m.Family)).ToArray();
        var localModels = installed.Select(model =>
        {
            var fit = ModelHardware.Rate(AudioModelCatalog.Family(model.Family)!, model.TotalBytes, _models.HasLlmEngine, installed: true, pc);
            return new LlmLocalModelInfo(model.Id, model.Name, model.TotalBytes, fit.Level, fit.Reason, _localRuntime.LoadedModelId == model.Id);
        }).ToArray();

        var statuses = settings.Providers.Select(entry =>
        {
            bool hasKey = _secrets.HasSecret(entry.Id);
            string hint = hasKey ? _secrets.GetHint(entry.Id) : "";
            bool available = entry.Kind switch
            {
                AiProviderKind.LocalGguf => installed.Length > 0,
                AiProviderKind.OpenAiCompatible => entry.BaseUrl.Length > 0,
                _ => hasKey
            };
            string? status = entry.Kind switch
            {
                AiProviderKind.LocalGguf when installed.Length == 0 => "Install a language model from Marketplace → Language models.",
                AiProviderKind.LocalGguf when entry.LocalModelId.Length > 0 && installed.All(m => m.Id != entry.LocalModelId) => "Selected local model is no longer installed.",
                AiProviderKind.LocalGguf when _localRuntime.IsRunning => $"Loaded: {_localRuntime.LoadedModelName}",
                AiProviderKind.LocalGguf => "Stopped — click Start to load into memory.",
                AiProviderKind.OpenAiCompatible when entry.BaseUrl.Length == 0 => "Enter an endpoint URL.",
                AiProviderKind.OpenAi or AiProviderKind.Anthropic or AiProviderKind.Gemini when !hasKey => "API key required.",
                _ => "Ready"
            };
            return new LlmProviderStatus(
                entry.Id, entry.Name, entry.Kind, entry.BaseUrl, entry.Model, entry.LocalModelId,
                entry.ContextLength, entry.GpuLayers, entry.IdleUnloadMinutes,
                hasKey, hint, entry.Id == effectiveActiveId, available, status);
        }).ToList();

        foreach (var plugin in plugins)
        {
            AiProviderPluginStatus pStatus;
            try { pStatus = await plugin.GetStatusAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception error)
            {
                pStatus = new(plugin.DefaultModel, plugin.DefaultContextLength, false, error.Message);
            }
            statuses.Add(new LlmProviderStatus(
                plugin.Id, plugin.Name, AiProviderKind.Plugin, "", pStatus.Model, "",
                pStatus.ContextLength > 0 ? pStatus.ContextLength : plugin.DefaultContextLength,
                0, 0, false, "", plugin.Id == effectiveActiveId, pStatus.Available, pStatus.StatusMessage));
        }

        var activeProvider = settings.Providers.FirstOrDefault(p => p.Id == effectiveActiveId);
        string? vramWarning = null;
        if (activeProvider is { Kind: AiProviderKind.LocalGguf } && installed.Length > 0)
        {
            var selectedModel = installed.FirstOrDefault(m => m.Id == activeProvider.LocalModelId) ?? installed[0];
            vramWarning = _localRuntime.LastVramWarning ?? ModelHardware.CheckAvailableGpuVramWarning(selectedModel.TotalBytes, pc);
        }

        return new LlmServiceState(
            effectiveActiveId,
            statuses,
            localModels,
            _models.HasLlmEngine,
            _localRuntime.LoadedModelId,
            _localRuntime.LoadedModelName,
            _localRuntime.ServerState,
            _localRuntime.LastError,
            vramWarning);
    }

    internal async Task<object?> InvokeAsync(string action, JsonElement args, CancellationToken cancellationToken = default)
    {
        switch (action)
        {
            case "load":
                return await GetStateAsync(cancellationToken).ConfigureAwait(false);
            case "saveProvider":
            {
                var entry = new AiProviderEntry(
                    args.Text("id"),
                    args.Text("name"),
                    args.EnumValue<AiProviderKind>("kind"),
                    args.Text("baseUrl"),
                    args.Text("model"),
                    args.Text("localModelId"),
                    args.Number("contextLength", 8192),
                    args.Number("gpuLayers", -1),
                    args.Number("idleUnloadMinutes", 10));
                _providers.Upsert(entry, args.Flag("makeActive"));
                if (args.TryGetProperty("apiKey", out var keyProp) && keyProp.ValueKind == JsonValueKind.String)
                {
                    string key = keyProp.GetString()!;
                    if (key.Trim().Length > 0) _secrets.SetSecret(entry.Id, key);
                }
                return await GetStateAsync(cancellationToken).ConfigureAwait(false);
            }
            case "deleteProvider":
            {
                string id = args.Text("id");
                _providers.Remove(id);
                _secrets.RemoveSecret(id);
                return await GetStateAsync(cancellationToken).ConfigureAwait(false);
            }
            case "setActive":
                _providers.SetActive(args.Text("id"), _aiProviders().Select(p => p.Id).ToArray());
                return await GetStateAsync(cancellationToken).ConfigureAwait(false);
            case "providerAction":
            {
                string pluginId = args.Text("id");
                string subAction = args.Text("action");
                var plugin = FindPlugin(pluginId)
                    ?? throw new InvalidDataException($"AI provider add-on '{pluginId}' is not installed.");
                JsonElement payload = args.TryGetProperty("payload", out var p) ? p : default;
                return await plugin.InvokeAsync(subAction, payload, cancellationToken).ConfigureAwait(false);
            }
            case "setApiKey":
                _secrets.SetSecret(args.Text("id"), args.Text("apiKey"));
                return await GetStateAsync(cancellationToken).ConfigureAwait(false);
            case "clearApiKey":
                _secrets.RemoveSecret(args.Text("id"));
                return await GetStateAsync(cancellationToken).ConfigureAwait(false);
            case "testConnection":
                return await TestConnectionAsync(args.Text("id"), cancellationToken).ConfigureAwait(false);
            case "listModels":
                return new { models = await ListModelsAsync(args.Text("id"), cancellationToken).ConfigureAwait(false) };
            case "loadLocal":
                await LoadLocalModelAsync(args.Text("id"), cancellationToken).ConfigureAwait(false);
                return await GetStateAsync(cancellationToken).ConfigureAwait(false);
            case "unloadLocal":
                await UnloadLocalModelAsync(cancellationToken).ConfigureAwait(false);
                return await GetStateAsync(cancellationToken).ConfigureAwait(false);
            default:
                throw new InvalidDataException("Unknown AI provider action.");
        }
    }

    internal async Task LoadLocalModelAsync(string? providerId = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var entry = RequireProvider(providerId);
        if (entry.Kind != AiProviderKind.LocalGguf)
            throw new InvalidOperationException("Only local GGUF providers can be loaded into memory.");
        var localModel = RequireLocalModel(entry);
        await _localRuntime.EnsureRunningAsync(
            localModel, entry.ContextLength, entry.GpuLayers, entry.IdleUnloadMinutes,
            ReadHardware(), null, cancellationToken).ConfigureAwait(false);
    }

    public async Task UnloadLocalModelAsync(CancellationToken cancellationToken = default)
    {
        await _localRuntime.UnloadAsync().ConfigureAwait(false);
    }

    internal async Task UnloadIfLoadedAsync(string modelId)
    {
        if (_localRuntime.LoadedModelId == modelId)
            await _localRuntime.UnloadAsync().ConfigureAwait(false);
    }

    private AiProviderEntry RequireProvider(string? providerId)
    {
        var settings = _providers.Load();
        string targetId = string.IsNullOrWhiteSpace(providerId) ? settings.ActiveProviderId : providerId;
        return settings.Providers.FirstOrDefault(p => p.Id == targetId)
            ?? throw new InvalidDataException("Choose a configured AI provider.");
    }

    private InstalledAudioModel RequireLocalModel(AiProviderEntry entry, string? overrideId = null)
    {
        var installed = _models.Read().Where(m => AudioModelCatalog.IsLanguageModel(m.Family)).ToArray();
        if (installed.Length == 0)
            throw new InvalidOperationException("No local language model is installed. Download one from Marketplace → Language models.");
        string wanted = !string.IsNullOrWhiteSpace(overrideId) ? overrideId : entry.LocalModelId;
        if (wanted.Length > 0)
        {
            var match = installed.FirstOrDefault(m => m.Id == wanted);
            if (match is not null) return match;
        }
        return installed[0];
    }

    public async Task<LlmConnectionTestResult> TestConnectionAsync(string providerId, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            if (FindPlugin(providerId) is { } plugin)
                return await plugin.TestConnectionAsync(cancellationToken).ConfigureAwait(false);
            var entry = RequireProvider(providerId);
            var models = await ListModelsAsync(entry.Id, cancellationToken).ConfigureAwait(false);
            sw.Stop();
            string msg = models.Count > 0
                ? $"Connected ({models.Count} {(models.Count == 1 ? "model" : "models")} available)."
                : "Connected.";
            return new LlmConnectionTestResult(true, msg, sw.ElapsedMilliseconds, models);
        }
        catch (Exception error)
        {
            sw.Stop();
            return new LlmConnectionTestResult(false, error.Message, sw.ElapsedMilliseconds);
        }
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(string providerId, CancellationToken cancellationToken = default)
    {
        if (FindPlugin(providerId) is { } plugin)
            return await plugin.ListModelsAsync(cancellationToken).ConfigureAwait(false);
        var entry = RequireProvider(providerId);
        if (entry.Kind == AiProviderKind.LocalGguf)
            return _models.Read().Where(m => AudioModelCatalog.IsLanguageModel(m.Family)).Select(m => m.Id).ToArray();

        string? apiKey = _secrets.GetSecret(entry.Id);
        if (entry.Kind is AiProviderKind.OpenAi or AiProviderKind.Anthropic or AiProviderKind.Gemini && string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException($"Add an API key for {entry.Name} in Settings → AI providers.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));

        if (entry.Kind == AiProviderKind.Anthropic)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, entry.BaseUrl.TrimEnd('/') + "/v1/models");
            req.Headers.Add("x-api-key", apiKey);
            req.Headers.Add("anthropic-version", "2023-06-01");
            using var res = await SendCheckedAsync(req, timeout.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                return data.EnumerateArray().Select(item => item.TryGetProperty("id", out var id) ? id.GetString() : null).OfType<string>().Order().ToArray();
            return [];
        }

        if (entry.Kind == AiProviderKind.Gemini)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, entry.BaseUrl.TrimEnd('/') + "/v1beta/models");
            req.Headers.Add("x-goog-api-key", apiKey);
            using var res = await SendCheckedAsync(req, timeout.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("models", out var list) && list.ValueKind == JsonValueKind.Array)
                return list.EnumerateArray()
                    .Select(item => item.TryGetProperty("name", out var name) ? name.GetString() : null)
                    .OfType<string>()
                    .Select(n => n.StartsWith("models/", StringComparison.Ordinal) ? n[7..] : n)
                    .Order().ToArray();
            return [];
        }

        // OpenAI / OpenAI-compatible
        string modelsUrl = entry.BaseUrl.TrimEnd('/');
        if (!modelsUrl.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            modelsUrl += "/models";
        using var openReq = new HttpRequestMessage(HttpMethod.Get, modelsUrl);
        if (!string.IsNullOrWhiteSpace(apiKey))
            openReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var openRes = await SendCheckedAsync(openReq, timeout.Token).ConfigureAwait(false);
        using var openDoc = JsonDocument.Parse(await openRes.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
        if (openDoc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
            return arr.EnumerateArray().Select(item => item.TryGetProperty("id", out var id) ? id.GetString() : null).OfType<string>().Order().ToArray();
        return [];
    }

    public async IAsyncEnumerable<LlmStreamChunk> StreamChatAsync(
        LlmChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string requestedId = string.IsNullOrWhiteSpace(request.ProviderId)
            ? _providers.Load().ActiveProviderId
            : request.ProviderId;
        if (FindPlugin(requestedId) is { } plugin)
        {
            await foreach (var chunk in plugin.StreamChatAsync(request, cancellationToken).ConfigureAwait(false))
                yield return chunk;
            yield break;
        }
        var entry = RequireProvider(request.ProviderId);
        if (entry.Kind == AiProviderKind.LocalGguf)
        {
            var localModel = RequireLocalModel(entry, request.ModelOverride);
            var (baseUrl, localKey, startupWarning) = await _localRuntime.EnsureRunningAsync(
                localModel, entry.ContextLength, entry.GpuLayers, entry.IdleUnloadMinutes,
                ReadHardware(), null, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(startupWarning))
                yield return new LlmStreamChunk("warning", Text: startupWarning);
            using var lease = _localRuntime.EnterRequest();
            await foreach (var chunk in StreamOpenAiAsync(baseUrl + "/v1/chat/completions", localKey, localModel.Id, request, cancellationToken).ConfigureAwait(false))
                yield return chunk;
            yield break;
        }

        string? apiKey = _secrets.GetSecret(entry.Id);
        string model = !string.IsNullOrWhiteSpace(request.ModelOverride) ? request.ModelOverride : entry.Model;
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException($"Choose a model for {entry.Name} in Settings → AI providers.");
        if (entry.Kind is AiProviderKind.OpenAi or AiProviderKind.Anthropic or AiProviderKind.Gemini && string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException($"Add an API key for {entry.Name} in Settings → AI providers.");

        if (entry.Kind == AiProviderKind.Anthropic)
        {
            await foreach (var chunk in StreamAnthropicAsync(entry.BaseUrl.TrimEnd('/') + "/v1/messages", apiKey!, model, request, cancellationToken).ConfigureAwait(false))
                yield return chunk;
            yield break;
        }
        if (entry.Kind == AiProviderKind.Gemini)
        {
            string url = $"{entry.BaseUrl.TrimEnd('/')}/v1beta/models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse";
            await foreach (var chunk in StreamGeminiAsync(url, apiKey!, request, cancellationToken).ConfigureAwait(false))
                yield return chunk;
            yield break;
        }

        string endpoint = entry.BaseUrl.TrimEnd('/') + "/chat/completions";
        await foreach (var chunk in StreamOpenAiAsync(endpoint, apiKey, model, request, cancellationToken).ConfigureAwait(false))
            yield return chunk;
    }

    private async IAsyncEnumerable<LlmStreamChunk> StreamOpenAiAsync(
        string url,
        string? apiKey,
        string model,
        LlmChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var messages = new JsonArray();
        foreach (var msg in request.Messages)
        {
            var obj = new JsonObject { ["role"] = msg.Role, ["content"] = msg.Content };
            if (msg.Role == "tool" && !string.IsNullOrEmpty(msg.ToolCallId)) obj["tool_call_id"] = msg.ToolCallId;
            if (!string.IsNullOrEmpty(msg.Name)) obj["name"] = msg.Name;
            if (msg.ToolCalls is { Count: > 0 } calls)
            {
                var arr = new JsonArray();
                foreach (var call in calls)
                {
                    arr.Add(new JsonObject
                    {
                        ["id"] = call.Id,
                        ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.ArgumentsJson }
                    });
                }
                obj["tool_calls"] = arr;
            }
            messages.Add(obj);
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = messages,
            ["stream"] = true
        };
        if (request.Temperature is { } temp) body["temperature"] = temp;
        if (request.MaxTokens is { } max) body["max_tokens"] = max;
        if (request.Tools is { Count: > 0 } tools)
        {
            var arr = new JsonArray();
            foreach (var tool in tools)
            {
                arr.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = JsonNode.Parse(tool.Parameters.GetRawText())
                    }
                });
            }
            body["tools"] = arr;
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var res = await SendCheckedAsync(req, cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        await using var stream = await res.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var partialCalls = new Dictionary<int, (string Id, string Name, StringBuilder Args)>();
        string? finishReason = null;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string payload = line[5..].Trim();
            if (payload.Length == 0) continue;
            if (payload == "[DONE]") break;

            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
            {
                int pt = usageEl.TryGetProperty("prompt_tokens", out var p) ? p.GetInt32() : 0;
                int ct = usageEl.TryGetProperty("completion_tokens", out var c) ? c.GetInt32() : 0;
                int tt = usageEl.TryGetProperty("total_tokens", out var t) ? t.GetInt32() : pt + ct;
                yield return new LlmStreamChunk("usage", Usage: new LlmUsage(pt, ct, tt));
            }
            if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) continue;
            var choice = choices[0];
            if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                finishReason = fr.GetString();
            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object) continue;
            if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            {
                string text = content.GetString()!;
                if (text.Length > 0) yield return new LlmStreamChunk("text", Text: text);
            }
            if (delta.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in tcs.EnumerateArray())
                {
                    int index = tc.TryGetProperty("index", out var idx) ? idx.GetInt32() : 0;
                    if (!partialCalls.TryGetValue(index, out var slot))
                        slot = ("call_" + index, "", new StringBuilder());
                    if (tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && idEl.GetString() is { Length: > 0 } idVal)
                        slot.Id = idVal;
                    if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                    {
                        if (fn.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                            slot.Name += nEl.GetString();
                        if (fn.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.String)
                            slot.Args.Append(aEl.GetString());
                    }
                    partialCalls[index] = slot;
                }
            }
        }

        foreach (var (_, slot) in partialCalls.OrderBy(kv => kv.Key))
        {
            string argsJson = slot.Args.Length == 0 ? "{}" : slot.Args.ToString();
            yield return new LlmStreamChunk("tool_call", ToolCall: new LlmToolCall(slot.Id, slot.Name, argsJson));
        }
        yield return new LlmStreamChunk("done", FinishReason: finishReason ?? "stop");
    }

    private async IAsyncEnumerable<LlmStreamChunk> StreamAnthropicAsync(
        string url,
        string apiKey,
        string model,
        LlmChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var systemParts = new List<string>();
        var messages = new JsonArray();
        foreach (var msg in request.Messages)
        {
            if (msg.Role == "system") { systemParts.Add(msg.Content); continue; }
            if (msg.Role == "tool")
            {
                messages.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "tool_result",
                            ["tool_use_id"] = msg.ToolCallId ?? "call_0",
                            ["content"] = msg.Content
                        }
                    }
                });
                continue;
            }
            if (msg.Role == "assistant" && msg.ToolCalls is { Count: > 0 } calls)
            {
                var content = new JsonArray();
                if (!string.IsNullOrEmpty(msg.Content))
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = msg.Content });
                foreach (var call in calls)
                {
                    content.Add(new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = call.Id,
                        ["name"] = call.Name,
                        ["input"] = JsonNode.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson)
                    });
                }
                messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = content });
                continue;
            }
            messages.Add(new JsonObject { ["role"] = msg.Role, ["content"] = msg.Content });
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = request.MaxTokens ?? 4096,
            ["stream"] = true,
            ["messages"] = messages
        };
        if (systemParts.Count > 0) body["system"] = string.Join("\n\n", systemParts);
        if (request.Temperature is { } temp) body["temperature"] = temp;
        if (request.Tools is { Count: > 0 } tools)
        {
            var arr = new JsonArray();
            foreach (var tool in tools)
            {
                arr.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["input_schema"] = JsonNode.Parse(tool.Parameters.GetRawText())
                });
            }
            body["tools"] = arr;
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");

        using var res = await SendCheckedAsync(req, cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        await using var stream = await res.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? currentToolId = null, currentToolName = null;
        StringBuilder? currentToolArgs = null;
        int promptTokens = 0, completionTokens = 0;

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string payload = line[5..].Trim();
            if (payload.Length == 0) continue;

            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";
            switch (type)
            {
                case "message_start" when root.TryGetProperty("message", out var m) && m.TryGetProperty("usage", out var u):
                    promptTokens = u.TryGetProperty("input_tokens", out var inp) ? inp.GetInt32() : 0;
                    break;
                case "content_block_start" when root.TryGetProperty("content_block", out var cb)
                    && cb.TryGetProperty("type", out var cbt) && cbt.GetString() == "tool_use":
                    currentToolId = cb.TryGetProperty("id", out var idEl) ? idEl.GetString() : "tool_" + Guid.NewGuid().ToString("N")[..8];
                    currentToolName = cb.TryGetProperty("name", out var nEl) ? nEl.GetString() : "";
                    currentToolArgs = new StringBuilder();
                    break;
                case "content_block_delta" when root.TryGetProperty("delta", out var d):
                {
                    string dt = d.TryGetProperty("type", out var dtEl) ? dtEl.GetString() ?? "" : "";
                    if (dt == "text_delta" && d.TryGetProperty("text", out var txt) && txt.GetString() is { Length: > 0 } s)
                        yield return new LlmStreamChunk("text", Text: s);
                    else if (dt == "input_json_delta" && currentToolArgs is not null && d.TryGetProperty("partial_json", out var pj))
                        currentToolArgs.Append(pj.GetString());
                    break;
                }
                case "content_block_stop" when currentToolArgs is not null:
                {
                    string argsJson = currentToolArgs.Length == 0 ? "{}" : currentToolArgs.ToString();
                    yield return new LlmStreamChunk("tool_call", ToolCall: new LlmToolCall(currentToolId ?? "call_0", currentToolName ?? "", argsJson));
                    currentToolId = currentToolName = null;
                    currentToolArgs = null;
                    break;
                }
                case "message_delta" when root.TryGetProperty("usage", out var mu):
                    completionTokens = mu.TryGetProperty("output_tokens", out var outp) ? outp.GetInt32() : completionTokens;
                    break;
            }
        }
        if (promptTokens > 0 || completionTokens > 0)
            yield return new LlmStreamChunk("usage", Usage: new LlmUsage(promptTokens, completionTokens, promptTokens + completionTokens));
        yield return new LlmStreamChunk("done", FinishReason: "stop");
    }

    private async IAsyncEnumerable<LlmStreamChunk> StreamGeminiAsync(
        string url,
        string apiKey,
        LlmChatRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var systemParts = new List<string>();
        var contents = new JsonArray();
        foreach (var msg in request.Messages)
        {
            if (msg.Role == "system") { systemParts.Add(msg.Content); continue; }
            if (msg.Role == "tool")
            {
                JsonNode? responseObj;
                try { responseObj = JsonNode.Parse(msg.Content); }
                catch (JsonException) { responseObj = new JsonObject { ["output"] = msg.Content }; }
                contents.Add(new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["functionResponse"] = new JsonObject
                            {
                                ["name"] = msg.Name ?? msg.ToolCallId ?? "tool",
                                ["response"] = responseObj is JsonObject jo ? jo : new JsonObject { ["result"] = responseObj }
                            }
                        }
                    }
                });
                continue;
            }
            var parts = new JsonArray();
            if (!string.IsNullOrEmpty(msg.Content))
                parts.Add(new JsonObject { ["text"] = msg.Content });
            if (msg.ToolCalls is { Count: > 0 } calls)
            {
                foreach (var call in calls)
                {
                    parts.Add(new JsonObject
                    {
                        ["functionCall"] = new JsonObject
                        {
                            ["name"] = call.Name,
                            ["args"] = JsonNode.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson)
                        }
                    });
                }
            }
            contents.Add(new JsonObject
            {
                ["role"] = msg.Role == "assistant" ? "model" : "user",
                ["parts"] = parts
            });
        }

        var body = new JsonObject { ["contents"] = contents };
        if (systemParts.Count > 0)
            body["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray { new JsonObject { ["text"] = string.Join("\n\n", systemParts) } } };
        if (request.Temperature is { } temp || request.MaxTokens is not null)
        {
            var gen = new JsonObject();
            if (request.Temperature is { } tVal) gen["temperature"] = tVal;
            if (request.MaxTokens is { } max) gen["maxOutputTokens"] = max;
            body["generationConfig"] = gen;
        }
        if (request.Tools is { Count: > 0 } tools)
        {
            var decls = new JsonArray();
            foreach (var tool in tools)
            {
                decls.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = JsonNode.Parse(tool.Parameters.GetRawText())
                });
            }
            body["tools"] = new JsonArray { new JsonObject { ["functionDeclarations"] = decls } };
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-goog-api-key", apiKey);

        using var res = await SendCheckedAsync(req, cancellationToken, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        await using var stream = await res.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        int callCounter = 0;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string payload = line[5..].Trim();
            if (payload.Length == 0) continue;

            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0)
            {
                var cand = candidates[0];
                if (cand.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts))
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        if (part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String && txt.GetString() is { Length: > 0 } s)
                            yield return new LlmStreamChunk("text", Text: s);
                        if (part.TryGetProperty("functionCall", out var fc) && fc.ValueKind == JsonValueKind.Object)
                        {
                            string name = fc.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                            string argsJson = fc.TryGetProperty("args", out var aEl) ? aEl.GetRawText() : "{}";
                            yield return new LlmStreamChunk("tool_call", ToolCall: new LlmToolCall($"gemini_{callCounter++}", name, argsJson));
                        }
                    }
                }
            }
            if (root.TryGetProperty("usageMetadata", out var um) && um.ValueKind == JsonValueKind.Object)
            {
                int pt = um.TryGetProperty("promptTokenCount", out var p) ? p.GetInt32() : 0;
                int ct = um.TryGetProperty("candidatesTokenCount", out var c) ? c.GetInt32() : 0;
                int tt = um.TryGetProperty("totalTokenCount", out var t) ? t.GetInt32() : pt + ct;
                yield return new LlmStreamChunk("usage", Usage: new LlmUsage(pt, ct, tt));
            }
        }
        yield return new LlmStreamChunk("done", FinishReason: "stop");
    }

    private async Task<HttpResponseMessage> SendCheckedAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        var response = await _http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;
        string body = "";
        try { body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception) { }
        response.Dispose();
        string snippet = body.Length > 300 ? body[..300] : body;
        throw new HttpRequestException($"Provider returned HTTP {(int)response.StatusCode}. {snippet}".Trim(), null, response.StatusCode);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _localRuntime.Dispose();
        _http.Dispose();
    }
}
