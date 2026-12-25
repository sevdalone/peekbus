using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Peekbus.Features.Ai;

internal sealed class CloudCall(HttpClient http, AiProvider provider, Uri address, string key, string service)
{
    private const int MostTries = 3;
    private const string ClaudeVersion = "2026-10-21";
    private const string ClaudeFallback = "server-side-fallback-2026-07-01";
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(20);

    public string Service => service;

    public async Task<StreamReader> Stream(string path, JsonNode body, CancellationToken cancel)
    {
        var text = body.ToJsonString();
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage answer;
            try
            {
                answer = await http.SendAsync(Request(HttpMethod.Post, path, text), HttpCompletionOption.ResponseHeadersRead, cancel);
            }
            catch (HttpRequestException)
            {
                throw new AiException($"Can’t reach {service}. Check your network, then ask again.");
            }
            if (answer.IsSuccessStatusCode) return new StreamReader(new LimitedStream(await answer.Content.ReadAsStreamAsync(cancel), LimitedStream.MostInAnswer));
            var pause = answer.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(attempt);
            if (attempt < MostTries && pause <= LongestPause && (answer.StatusCode == HttpStatusCode.TooManyRequests || (int)answer.StatusCode >= 500))
            {
                answer.Dispose();
                await Task.Delay(pause, cancel);
                continue;
            }
            using (answer) throw await Explain(answer, cancel);
        }
    }

    public async Task<JsonElement> List(string path, CancellationToken cancel)
    {
        using var answer = await http.SendAsync(Request(HttpMethod.Get, path), cancel);
        answer.EnsureSuccessStatusCode();
        using var list = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(cancel));
        return list.RootElement.GetProperty("data").Clone();
    }

    public async Task Check(string path, CancellationToken cancel)
    {
        try
        {
            using var answer = await http.SendAsync(Request(HttpMethod.Get, path), cancel);
            if (await IsKeyRefused(answer, cancel)) throw new AiException($"{service} didn’t accept this key. Check it, then save it again.");
        }
        catch (HttpRequestException)
        {
            throw new AiException($"Can’t reach {service}. Check the address and your network, then save again.");
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path, string? body = null)
    {
        var request = new HttpRequestMessage(method, new Uri(address, path));
        if (provider == AiProvider.Claude)
        {
            request.Headers.Add("x-api-key", key);
            request.Headers.Add("anthropic-version", ClaudeVersion);
            if (body is not null) request.Headers.Add("anthropic-beta", ClaudeFallback);
        }
        else if (provider == AiProvider.AzureOpenAi) request.Headers.Add("api-key", key);
        else if (key.Length > 0) request.Headers.Add("Authorization", $"Bearer {key}");
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    private async Task<AiException> Explain(HttpResponseMessage answer, CancellationToken cancel)
    {
        if (await IsKeyRefused(answer, cancel)) return new AiException($"{service} didn’t accept the API key. Forget it under Model settings, then add a new one.");
        if (answer.StatusCode == HttpStatusCode.TooManyRequests) return new AiException($"{service}’s rate limit or spending limit is reached. Wait a minute, then ask again, or check your account there.");
        if ((int)answer.StatusCode >= 500) return new AiException($"{service} is having trouble answering. Wait a minute, then ask again.");
        var problem = await Problem(answer, cancel);
        return new AiException($"{service} refused the question: {(problem.Length > 0 ? problem : $"error {(int)answer.StatusCode}")}");
    }

    private static async Task<bool> IsKeyRefused(HttpResponseMessage answer, CancellationToken cancel) =>
        answer.StatusCode == HttpStatusCode.Unauthorized
        || (answer.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden && (await Problem(answer, cancel)).Contains("API key not valid", StringComparison.OrdinalIgnoreCase));

    private static async Task<string> Problem(HttpResponseMessage answer, CancellationToken cancel)
    {
        try
        {
            var body = JsonNode.Parse(await answer.Content.ReadAsStringAsync(cancel));
            if (body is JsonArray { Count: > 0 } several) body = several[0];
            var text = Message(body?["error"]) is { Length: > 0 } inner ? inner : Message(body);
            return text.Length > 300 ? text[..300] : text;
        }
        catch (JsonException)
        {
            return "";
        }
    }

    internal static string Message(JsonNode? error) => error switch
    {
        JsonObject described => described["message"] is JsonValue message && message.TryGetValue<string>(out var text) ? text : "",
        JsonValue plain when plain.TryGetValue<string>(out var text) => text,
        _ => "",
    };
}
