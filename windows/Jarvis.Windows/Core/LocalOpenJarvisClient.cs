using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Jarvis.Windows.Core;

/// <summary>
/// Text-only bridge to a user-started OpenJarvis server on this Windows PC.
/// It NEVER starts a process, accepts arbitrary URLs, loads skills, sends
/// screenshots, or falls back to Cloudflare/other cloud services.
/// Start OpenJarvis with: jarvis serve --host 127.0.0.1 --port 8000 --agent simple
/// </summary>
public sealed class LocalOpenJarvisClient : IDisposable {
    public const string Endpoint="http://127.0.0.1:8000";
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public LocalOpenJarvisClient() {
        _http=new HttpClient(new HttpClientHandler {
            AllowAutoRedirect=false,
            UseProxy=false
        }) {Timeout=TimeSpan.FromSeconds(90)};
        _ownsClient=true;
    }
    // For isolated tests. URLs remain fixed and cannot be redirected by callers.
    public LocalOpenJarvisClient(HttpClient http) {
        _http=http??throw new ArgumentNullException(nameof(http));
    }

    private static Uri Url(string route)=>new(Endpoint+route,UriKind.Absolute);

    private static async Task<JsonDocument> ReadJsonAsync(
            HttpResponseMessage response,CancellationToken token) {
        if(!response.IsSuccessStatusCode)
            throw new InvalidOperationException(response.StatusCode switch {
                HttpStatusCode.ServiceUnavailable =>
                    "OpenJarvis запущено, але локальна модель недоступна.",
                _=>"OpenJarvis повернув HTTP "+(int)response.StatusCode
            });
        await using var stream=await response.Content.ReadAsStreamAsync(token);
        return await JsonDocument.ParseAsync(stream,new JsonDocumentOptions {
            MaxDepth=24
        },token);
    }

    public async Task<string> ProbeModelAsync(CancellationToken token=default) {
        try {
            using var health=await _http.GetAsync(Url("/health"),token);
            using var state=await ReadJsonAsync(health,token);
            if(!state.RootElement.TryGetProperty("status",out var status) ||
               status.GetString()!="ok")
                throw new InvalidOperationException("OpenJarvis не готовий до запитів.");
            using var response=await _http.GetAsync(Url("/v1/models"),token);
            using var models=await ReadJsonAsync(response,token);
            if(!models.RootElement.TryGetProperty("data",out var list) ||
               list.ValueKind!=JsonValueKind.Array)
                throw new InvalidDataException("OpenJarvis не повернув список моделей.");
            foreach(var item in list.EnumerateArray()) {
                if(!item.TryGetProperty("id",out var id) ||
                   id.ValueKind!=JsonValueKind.String)continue;
                var candidate=id.GetString()??"";
                if(candidate.Length is >0 and <=128 &&
                   !candidate.Any(char.IsControl))return candidate;
            }
            throw new InvalidOperationException(
                "На ПК немає доступної локальної моделі OpenJarvis.");
        } catch(HttpRequestException error) {
            throw new InvalidOperationException(
                "Локальний OpenJarvis недоступний на 127.0.0.1:8000. "+
                "Запусти jarvis serve --host 127.0.0.1 --port 8000 --agent simple.",
                error);
        }
    }

    public async Task<string> AskAsync(string question,
            CancellationToken token=default) {
        if(string.IsNullOrWhiteSpace(question) || question.Length>4000)
            throw new ArgumentException("Текст для локального ШІ має містити 1–4000 символів.");
        var model=await ProbeModelAsync(token);
        var payload=JsonSerializer.Serialize(new {
            model,
            messages=new [] {
                new {role="system",content=
                    "Ти — локальний текстовий помічник JARVIS. Відповідай українською. "+
                    "Не стверджуй, що виконав команди на ПК, телефоні або годиннику."},
                new {role="user",content=question}
            },
            stream=false,
            max_tokens=700,
            temperature=0.4,
            tools=Array.Empty<object>()
        });
        using var request=new HttpRequestMessage(HttpMethod.Post,
            Url("/v1/chat/completions"));
        request.Content=new StringContent(payload,Encoding.UTF8,"application/json");
        using var response=await _http.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead,token);
        using var result=await ReadJsonAsync(response,token);
        if(!result.RootElement.TryGetProperty("choices",out var choices) ||
            choices.ValueKind!=JsonValueKind.Array ||
            choices.GetArrayLength()==0)
            throw new InvalidDataException("OpenJarvis повернув порожню відповідь.");
        var first=choices[0];
        if(!first.TryGetProperty("message",out var message))
            throw new InvalidDataException("OpenJarvis не повернув message.");
        if(message.TryGetProperty("tool_calls",out var calls) &&
           calls.ValueKind==JsonValueKind.Array && calls.GetArrayLength()>0)
            throw new InvalidOperationException(
                "OpenJarvis запросив інструменти. Для текстового режиму "+
                "вимкни агента з інструментами (--agent simple).");
        if(!message.TryGetProperty("content",out var content) ||
           content.ValueKind!=JsonValueKind.String)
            throw new InvalidDataException("OpenJarvis не повернув текст.");
        var answer=content.GetString()??"";
        if(string.IsNullOrWhiteSpace(answer)||answer.Length>12000)
            throw new InvalidDataException("OpenJarvis повернув порожню або завелику відповідь.");
        return answer;
    }

    public void Dispose() {
        if(_ownsClient)_http.Dispose();
    }
}
