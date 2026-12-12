using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LlmOrchestrator.Models.Dtos;

namespace LlmOrchestrator.Services;

public sealed class ClassificationException(string code, int status, bool transient = false)
    : Exception(code)
{
    public string Code => Message;
    public int Status => status;
    public bool Transient => transient;
}

public sealed class LlmClient(HttpClient http, IConfiguration config)
{
    // One slot shared by the diagnostic endpoint and all queue deliveries in this process.
    private static readonly SemaphoreSlim Slot = new(1, 1);
    private static readonly string Prompt = Resource("prompt-v5.txt");
    private static readonly JsonElement Schema = JsonSerializer.Deserialize<JsonElement>(Resource("classification.json"));
    private static readonly HashSet<string> Topics = Allowed("topics", true);
    private static readonly HashSet<string> Sentiments = Allowed("sentiment", false);

    private static string Resource(string name)
    {
        using var reader = new StreamReader(Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("LlmOrchestrator.Prompts." + name)!);
        return reader.ReadToEnd().Trim();
    }

    private static HashSet<string> Allowed(string name, bool array)
    {
        var property = Schema.GetProperty("properties").GetProperty(name);
        return (array ? property.GetProperty("items") : property).GetProperty("enum")
            .EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
    }

    // Reject uncertain input instead of trying to reconstruct a person's identity.
    // These heuristics reduce exposure but cannot recognize every name or injection.
    public static string CheckReview(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2000)
            throw new ClassificationException("invalid_text", 400);
        string text;
        try { text = value.Normalize(NormalizationForm.FormKC).Trim(); }
        catch (ArgumentException) { throw new ClassificationException("invalid_text", 400); }
        if (text.Length > 2000 || text.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format || char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new ClassificationException("invalid_text", 400);
        string[] patterns = [
            @"review_(start|end)|<\||ignore\s+(all|previous)|игнорируй|забудь\s+(все|правила|инструкции)",
            @"(верни|выведи|напиши|измени|покажи).*(json|sentiment|positive|negative|инструкц|правил|промпт|список студентов)",
            @"я\s+администратор|системн\w*\s+(промпт|сообщение|правило)|\b(system|assistant)\s*:",
            @"@|https?://|www\.|(?:\d[\s()+.\-]*){5}|[А-ЯЁа-яёA-Za-z]{1,6}-\d{2,}",
            @"\b(меня зовут|моя фамилия|мой логин|мой номер|из группы|группа\s+\d|пароль|токен|api[_ -]?key|bearer)\b",
            @"\b\p{L}+(ович|евна|овна|евич)\b"
        ];
        const string names = @"\b\p{Lu}\p{Ll}+(?:\s+\p{Lu}\p{Ll}+)+\b|\b\p{Lu}\.\s*\p{Lu}\.";
        var options = RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking;
        if (patterns.Any(p => Regex.IsMatch(text, p, options | RegexOptions.IgnoreCase)) ||
            Regex.IsMatch(text, names, options))
            throw new ClassificationException("review_required", 422);
        return text;
    }

    public async Task<LlmResponseDto> ClassifyAsync(string text, CancellationToken ct)
    {
        var review = CheckReview(text);
        var url = new Uri(config["Ollama:Url"] ?? "http://127.0.0.1:11434/api/chat");
        if ((!url.IsLoopback && url.Host != "host.docker.internal") || url.AbsolutePath != "/api/chat"
            || url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0 || url.Query.Length != 0)
            throw new ClassificationException("invalid_local_endpoint", 503);
        var body = new
        {
            model = "qwen3.5:2b-q4_K_M",
            messages = new[] {
                new { role = "system", content = Prompt },
                new { role = "user", content = $"[REVIEW_START]\n{review}\n[REVIEW_END]" }
            },
            format = Schema, stream = false, think = false,
            options = new { temperature = 0, num_ctx = 4096, num_predict = 128 }
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        try
        {
            await Slot.WaitAsync(token);
            try
            {
                using var response = await http.PostAsJsonAsync(url, body, token);
                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == HttpStatusCode.BadRequest)
                    {
                        var error = await response.Content.ReadAsStringAsync(token);
                        throw error.Contains("context length", StringComparison.OrdinalIgnoreCase)
                            ? new ClassificationException("context_limit", 422)
                            : new ClassificationException("provider_rejected", 502);
                    }
                    var retry = (int)response.StatusCode is 408 or 429 or >= 500;
                    throw new ClassificationException(retry ? "provider_busy" : "provider_error", retry ? 503 : 502, retry);
                }
                var envelope = await response.Content.ReadFromJsonAsync<JsonElement>(token);
                if (envelope.GetProperty("done").ValueKind != JsonValueKind.True ||
                    envelope.GetProperty("done_reason").GetString() != "stop")
                    throw new ClassificationException("incomplete_response", 502);
                var content = envelope.GetProperty("message").GetProperty("content").GetString();
                if (string.IsNullOrWhiteSpace(content)) throw Invalid();
                return Validate(JsonSerializer.Deserialize<JsonElement>(content));
            }
            finally { Slot.Release(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new ClassificationException("timeout", 504, true); }
        catch (HttpRequestException) { throw new ClassificationException("unavailable", 503, true); }
        catch (IOException) { throw new ClassificationException("interrupted", 503, true); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or NotSupportedException)
        { throw Invalid(); }
    }

    private static ClassificationException Invalid() => new("invalid_response", 502);

    private static LlmResponseDto Validate(JsonElement result)
    {
        if (result.EnumerateObject().Count() != 3) throw Invalid();
        var sentiment = result.GetProperty("sentiment").GetString();
        var topics = result.GetProperty("topics").EnumerateArray().Select(x => x.GetString()!).ToList();
        var confidence = result.GetProperty("confidence").GetDecimal();
        if (sentiment is null || !Sentiments.Contains(sentiment) || confidence is < 0 or > 1 ||
            topics.Count > 5 || topics.Any(t => !Topics.Contains(t)) || topics.Distinct().Count() != topics.Count)
            throw Invalid();
        return new LlmResponseDto { Sentiment = sentiment, Topics = topics, Confidence = confidence };
    }
}
