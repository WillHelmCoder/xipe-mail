using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace eMail.Web.Services;

public class ApiClient
{
    private readonly HttpClient _http;
    private readonly AuthenticationStateProvider _authProvider;

    public ApiClient(HttpClient http, AuthenticationStateProvider authProvider)
    {
        _http = http;
        _authProvider = authProvider;
    }

    public async Task<T?> GetAsync<T>(string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/{path}");
        await AddAuth(request);
        var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>();
    }

    public async Task PostAsync(string path, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/{path}");
        if (body != null)
            request.Content = JsonContent.Create(body);
        await AddAuth(request);
        var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    public async Task<T?> PostAsync<T>(string path, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/{path}");
        if (body != null)
            request.Content = JsonContent.Create(body);
        await AddAuth(request);
        var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>();
    }

    public async Task PostFormAsync(string path, MultipartFormDataContent formData)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/{path}");
        request.Content = formData;
        await AddAuth(request);
        var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    private async Task AddAuth(HttpRequestMessage request)
    {
        var state = await _authProvider.GetAuthenticationStateAsync();
        var user = state.User;
        if (user.Identity?.IsAuthenticated == true)
        {
            var userId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            var email = user.FindFirst(ClaimTypes.Email)?.Value;
            var role = user.FindFirst(ClaimTypes.Role)?.Value;
            if (userId != null) request.Headers.Add("X-User-Id", userId);
            if (email != null) request.Headers.Add("X-User-Email", email);
            if (role != null) request.Headers.Add("X-User-Role", role);
        }
    }
}
