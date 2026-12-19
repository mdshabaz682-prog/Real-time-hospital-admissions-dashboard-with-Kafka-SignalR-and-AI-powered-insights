using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace HospitalDashboard.E2E.Tests;

public sealed class ApiClient
{
    private readonly HttpClient _http;
    private ApiClient(HttpClient http) => _http = http;

    // Logs in with E2E_USER / E2E_PASSWORD against E2E_BASE_URL (defaults match the local Docker stack).
    public static async Task<ApiClient> LoginAsync()
    {
        var baseUrl = Environment.GetEnvironmentVariable("E2E_BASE_URL") ?? "http://localhost:5181";
        var user = Environment.GetEnvironmentVariable("E2E_USER") ?? "shabaaz.md";
        var password = Environment.GetEnvironmentVariable("E2E_PASSWORD")
            ?? throw new InvalidOperationException("Set E2E_PASSWORD to the password of E2E_USER.");

        var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
        var res = await http.PostAsJsonAsync("/api/auth/login", new { username = user, password });
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return new ApiClient(http);
    }

    public async Task<JsonElement> GetAsync(string path)
    {
        var res = await _http.GetAsync(path);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    public Task<HttpResponseMessage> PostAsync(string path, object? body = null) =>
        _http.PostAsJsonAsync(path, body ?? new { });
}
