using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiveCaptionsTranslator.models;
using LiveCaptionsTranslator.utils;

namespace LiveCaptionsTranslator.apis
{
    /// <summary>
    /// Servicio para obtener listas de modelos desde APIs compatibles (LMStudio, Ollama, etc.)
    /// </summary>
    public static class ModelsApiService
    {
        private static readonly HttpClient client = new HttpClient()
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        /// <summary>
        /// APIs que soportan obtener modelos desde un endpoint.
        /// </summary>
        public static readonly List<string> APIs_WITH_MODELS_ENDPOINT = new()
        {
            "LMStudio",
            "Ollama"
        };

        /// <summary>
        /// Obtiene la URL del endpoint de modelos para una API.
        /// </summary>
        public static string GetModelsEndpoint(string apiName, string baseUrl)
        {
            return apiName switch
            {
                "LMStudio" => TextUtil.NormalizeUrl(baseUrl) + "/models",
                "Ollama" => TextUtil.NormalizeUrl(baseUrl) + "/api/tags",
                _ => null
            };
        }

        /// <summary>
        /// Obtiene la lista de modelos disponibles desde la API.
        /// </summary>
        /// <param name="apiName">Nombre de la API (LMStudio, Ollama, etc.)</param>
        /// <param name="baseUrl">URL base de la API</param>
        /// <returns>Lista de identificadores de modelos para usar en el chat</returns>
        public static async Task<List<ModelInfo>> FetchModelsAsync(string apiName, string baseUrl, CancellationToken token = default)
        {
            string endpoint = GetModelsEndpoint(apiName, baseUrl);
            if (string.IsNullOrEmpty(endpoint))
                return new List<ModelInfo>();

            try
            {
                var response = await client.GetAsync(endpoint, token);
                if (!response.IsSuccessStatusCode)
                    return new List<ModelInfo>();

                string json = await response.Content.ReadAsStringAsync(token);

                return apiName switch
                {
                    "LMStudio" => ParseLMStudioModels(json),
                    "Ollama" => ParseOllamaModels(json),
                    _ => new List<ModelInfo>()
                };
            }
            catch
            {
                return new List<ModelInfo>();
            }
        }

        /// <summary>
        /// Lists text/responses GPT models available to the given OpenAI API key, with suggested models first.
        /// Throws on failure so the caller can show the reason.
        /// </summary>
        public static async Task<List<string>> FetchOpenAIModelsAsync(string apiKey, CancellationToken token = default)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.openai.com/v1/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var response = await client.SendAsync(request, token);
            string json = await response.Content.ReadAsStringAsync(token);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)response.StatusCode}: {(json.Length > 200 ? json[..200] : json)}");

            var rawModels = new List<(string Id, long Created)>();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var dataArray) || dataArray.ValueKind != JsonValueKind.Array)
                return new List<string>(GPTConfig.SuggestedModels);

            string[] excludedTokens =
            [
                "transcribe", "realtime", "live", "audio", "tts", "whisper",
                "image", "embedding", "moderation", "instruct", "search",
                "diarize", "sora", "babbage", "davinci"
            ];

            foreach (var model in dataArray.EnumerateArray())
            {
                string? id = model.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(id))
                    continue;
                if (!id.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (excludedTokens.Any(tok => id.Contains(tok, StringComparison.OrdinalIgnoreCase)))
                    continue;

                long created = model.TryGetProperty("created", out var createdProp) && createdProp.ValueKind == JsonValueKind.Number
                    ? createdProp.GetInt64() : 0;
                rawModels.Add((id, created));
            }

            var idSet = new HashSet<string>(rawModels.Select(m => m.Id), StringComparer.OrdinalIgnoreCase);
            var filtered = rawModels
                .Where(m =>
                {
                    // Skip dated snapshots (e.g. `gpt-6-luna-2026-05-18`) when the base alias exists.
                    var match = Regex.Match(m.Id, @"^(.+)-\d{4}-\d{2}-\d{2}$");
                    return !match.Success || !idSet.Contains(match.Groups[1].Value);
                })
                .OrderByDescending(m => m.Created)
                .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
                .Select(m => m.Id)
                .ToList();

            var ordered = new List<string>();
            foreach (var suggested in GPTConfig.SuggestedModels)
            {
                if (idSet.Contains(suggested))
                    ordered.Add(suggested);
            }
            foreach (var id in filtered)
            {
                if (!ordered.Contains(id, StringComparer.OrdinalIgnoreCase))
                    ordered.Add(id);
            }
            return ordered.Count > 0 ? ordered : new List<string>(GPTConfig.SuggestedModels);
        }

        public class ModelInfo
        {
            public string Id { get; set; }
            public string DisplayName { get; set; }
        }

        private static List<ModelInfo> ParseLMStudioModels(string json)
        {
            var result = new List<ModelInfo>();
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!root.TryGetProperty("models", out var modelsArray))
                    return result;

                foreach (var model in modelsArray.EnumerateArray())
                {
                    string type = model.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
                    if (type != "llm")
                        continue;

                    string key = model.TryGetProperty("key", out var keyProp) ? keyProp.GetString() : null;
                    if (string.IsNullOrEmpty(key))
                        continue;

                    string displayName = model.TryGetProperty("display_name", out var dnProp) ? dnProp.GetString() : key;

                    result.Add(new ModelInfo { Id = key, DisplayName = displayName ?? key });
                }
            }
            catch { }

            return result;
        }

        private static List<ModelInfo> ParseOllamaModels(string json)
        {
            var result = new List<ModelInfo>();
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (!root.TryGetProperty("models", out var modelsArray))
                    return result;

                foreach (var model in modelsArray.EnumerateArray())
                {
                    string name = model.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                    if (string.IsNullOrEmpty(name))
                        continue;

                    result.Add(new ModelInfo { Id = name, DisplayName = name });
                }
            }
            catch { }

            return result;
        }
    }
}
