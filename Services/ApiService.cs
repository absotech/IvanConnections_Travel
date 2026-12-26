using IvanConnections_Travel.Models;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IvanConnections_Travel.Services;
public record ApiResponse<T>(T? Data, bool IsNotModified = false);

public class ApiService
{
    private readonly HttpClient _httpClient;
    private readonly JsonSerializerOptions _jsonSerializerOptions;
    private readonly Dictionary<string, string> _etags = [];
    private const string BaseUrl = "https://server.ivanconnections.com/ivanconnectionstravel/api";
    private const string DistanceApiBaseUrl = "https://api.ivanconnections.com/ictravel/distance.php";

    public ApiService()
    {
        // A shorter timeout keeps requests stuck on sockets that went stale during sleep from hanging for 100s.
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
#if DEBUG
        _httpClient.DefaultRequestHeaders.Add("Accept", "*/*");
#endif
        _jsonSerializerOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };
    }
    /// <summary>
    /// Fetches the estimated travel duration in seconds between two points.
    /// </summary>
    /// <returns>The duration in seconds, or null if an error occurs.</returns>
    public async Task<int?> GetTravelDurationAsync(double originLat, double originLng, double destLat, double destLng)
    {
        var url = $"{DistanceApiBaseUrl}?" +
                  $"origins={originLat},{originLng}" +
                  $"&destinations={destLat},{destLng}" +
                  $"&departure_time=now" +
                  $"&mode=transit" +
                  $"&traffic_model=best_guess";

        try
        {
            var apiResponse = await _httpClient.GetFromJsonAsync<DistanceApiResponse>(url, _jsonSerializerOptions);

            var element = apiResponse?.Rows.FirstOrDefault()?.Elements.FirstOrDefault();
            if (apiResponse?.Status == "OK" && element?.Status == "OK")
            {
                return element.Duration.Value;
            }

            Debug.WriteLine($"[ApiService] Distance API returned non-OK status: {apiResponse?.Status}");
            return null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Error fetching travel duration: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Fetches the list of vehicles from the API. Handles caching via ETags.
    /// </summary>
    /// <param name="route">Optional route name to filter the vehicles.</param>
    /// <returns>An ApiResponse containing the list of vehicles or indicating the data was not modified.</returns>
    public async Task<ApiResponse<List<Vehicle>>> GetVehiclesAsync(string? route = null, bool forced = false)
    {
        var apiUrl = string.IsNullOrEmpty(route)
            ? $"{BaseUrl}/Vehicles/valid"
            : $"{BaseUrl}/Vehicles/valid/byroute/{Uri.EscapeDataString(route)}";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            if (_etags.TryGetValue(apiUrl, out var etag) && !forced)
            {
                request.Headers.Add("If-None-Match", etag);
            }

            using var response = await _httpClient.SendAsync(request);

            if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
            {
                Debug.WriteLine($"[ApiService] Vehicles not modified for URL: {apiUrl}");
                return new ApiResponse<List<Vehicle>>(null, IsNotModified: true);
            }

            if (!response.IsSuccessStatusCode)
            {
                Debug.WriteLine($"[ApiService] API error: {response.StatusCode} for {apiUrl}");
                return new ApiResponse<List<Vehicle>>(null);
            }

            if (response.Headers.TryGetValues("ETag", out var etagHeaderValues))
            {
                _etags[apiUrl] = etagHeaderValues.First();
            }

            var json = await response.Content.ReadAsStringAsync();
            var vehicles = JsonSerializer.Deserialize<List<Vehicle>>(json, _jsonSerializerOptions);

            return new ApiResponse<List<Vehicle>>(vehicles ?? new List<Vehicle>());
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Exception in GetVehiclesAsync: {ex.Message}");
            return new ApiResponse<List<Vehicle>>(null);
        }
    }

    /// <summary>
    /// Fetches the list of all stops from the API.
    /// </summary>
    /// <returns>A list of stops, or an empty list if an error occurs.</returns>
    public async Task<List<Stop>> GetStopsAsync()
    {
        var stopsUrl = $"{BaseUrl}/Stops";
        try
        {
            var stops = await _httpClient.GetFromJsonAsync<List<Stop>>(stopsUrl, _jsonSerializerOptions);
            return stops ?? new List<Stop>();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Error fetching stops: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Fetches arrival times for a specific stop.
    /// </summary>
    /// <param name="stopId">The ID of the stop.</param>
    /// <returns>A list of arrivals, or an empty list if an error occurs.</returns>
    public async Task<List<StopArrival>> GetArrivalsForStopAsync(int stopId, string? deviceId = null)
    {
        try
        {
            var url = $"{BaseUrl}/Stops/{stopId}/arrivals?deviceId={deviceId}";
            var arrivals = await _httpClient.GetFromJsonAsync<List<StopArrival>>(url, _jsonSerializerOptions);
            return arrivals ?? [];
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Error fetching arrivals: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Fetches shapes for a specific route.
    /// </summary>
    /// <param name="routeId">The ID of the route.</param>
    /// <returns>A list of shapes, or an empty list if an error occurs.</returns>
    public async Task<List<Shape>> GetShapesAsync(int routeId, string? deviceId = null)
    {
        try
        {
            var url = $"{BaseUrl}/Shapes?routeId={routeId}&deviceId={deviceId}";
            var shapes = await _httpClient.GetFromJsonAsync<List<Shape>>(url, _jsonSerializerOptions);
            return shapes ?? [];
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Error fetching shapes: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Logs in or registers a user by device ID. Creates the user if not found.
    /// Supports ETags for performance.
    /// </summary>
    /// <param name="deviceId">The unique device identifier.</param>
    /// <returns>The user object, and a boolean indicating if it was modified.</returns>
    public async Task<(Models.AppUserDto? User, bool WasModified)> LoginAsync(string deviceId)
    {
        try
        {
            const string url = $"{BaseUrl}/Users";
            var payload = new { deviceId };

            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Content = JsonContent.Create(payload, options: _jsonSerializerOptions);

            if (_etags.TryGetValue(url, out var etag))
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            using var response = await _httpClient.SendAsync(request);

            if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
            {
                return (null, false);
            }

            if (!response.IsSuccessStatusCode)
            {
                Debug.WriteLine($"[ApiService] Login error: {response.StatusCode}");
                return (null, false);
            }

            if (response.Headers.TryGetValues("ETag", out var etagHeaderValues))
            {
                _etags[url] = etagHeaderValues.First();
            }

            var user = await response.Content.ReadFromJsonAsync<Models.AppUserDto>(_jsonSerializerOptions);
            return (user, true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Exception in LoginAsync: {ex.Message}");
            return (null, false);
        }
    }

    /// <summary>
    /// Fetches the list of all routes from the API.
    /// </summary>
    public async Task<List<Models.Route>> GetRoutesAsync(int? agencyId = 1)
    {
        try
        {
            var url = agencyId.HasValue
                ? $"{BaseUrl}/Routes/metropolitan/{agencyId}"
                : $"{BaseUrl}/Routes";
            var routes = await _httpClient.GetFromJsonAsync<List<Models.Route>>(url, _jsonSerializerOptions);
            return routes ?? [];
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Error fetching routes: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Fetches scheduled trips for a given routeId or tripId.
    /// </summary>
    public async Task<List<Models.ScheduledTrip>> GetSchedulesAsync(string? routeId = null, string? tripId = null, int? agencyId = null)
    {
        try
        {
            var query = new List<string>();
            if (agencyId.HasValue) query.Add($"agencyId={agencyId}");
            if (!string.IsNullOrEmpty(routeId)) query.Add($"routeId={Uri.EscapeDataString(routeId)}");
            if (!string.IsNullOrEmpty(tripId)) query.Add($"tripId={Uri.EscapeDataString(tripId)}");
            var url = $"{BaseUrl}/Schedules?{string.Join("&", query)}";
            var schedules = await _httpClient.GetFromJsonAsync<List<Models.ScheduledTrip>>(url, _jsonSerializerOptions);
            return schedules ?? [];
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Error fetching schedules: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Fetches chat message history for a specific vehicle.
    /// </summary>
    public async Task<List<ChatMessage>> GetMessageHistoryAsync(string vehicleId)
    {
        try
        {
            var url = $"{BaseUrl}/Message/history/{Uri.EscapeDataString(vehicleId)}";
            var messages = await _httpClient.GetFromJsonAsync<List<ChatMessage>>(url, _jsonSerializerOptions);
            return messages ?? [];
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Error fetching message history: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Fetches all available badges.
    /// </summary>
    public async Task<List<BadgeDto>> GetAllBadgesAsync()
    {
        try
        {
            var url = $"{BaseUrl}/Badges";
            var badges = await _httpClient.GetFromJsonAsync<List<BadgeDto>>(url, _jsonSerializerOptions);
            return badges ?? [];
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Error fetching badges: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Sends a chat message for a specific vehicle.
    /// </summary>
    public async Task<bool> SendMessageAsync(string vehicleId, string text, string deviceId)
    {
        try
        {
            var url = $"{BaseUrl}/Message";
            var payload = new { vehicleId, text, deviceId };
            using var response = await _httpClient.PostAsJsonAsync(url, payload, _jsonSerializerOptions);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Error sending message: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Checks whether today is a Romanian public holiday using the Nager.Date API.
    /// Returns false if the request fails so callers can fall back to the device date.
    /// </summary>
    public async Task<bool> HolidayCheckAsync()
    {
        try
        {
            var today = DateTime.Now;
            var url = $"https://date.nager.at/api/v3/PublicHolidays/{today.Year}/RO";
            var holidays = await _httpClient.GetFromJsonAsync<List<PublicHoliday>>(url, _jsonSerializerOptions);

            var todayString = today.ToString("yyyy-MM-dd");
            return holidays?.Any(h => h.Date == todayString) ?? false;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ApiService] Error checking public holidays: {ex.Message}");
            return false;
        }
    }

    public record PublicHoliday(
        [property: JsonPropertyName("date")] string Date
    );

    public record DistanceApiResponse(
    [property: JsonPropertyName("rows")] List<Row> Rows,
    [property: JsonPropertyName("status")] string Status
);

    public record Row(
        [property: JsonPropertyName("elements")] List<Element> Elements
    );

    public record Element(
        [property: JsonPropertyName("duration")] DurationInfo Duration,
        [property: JsonPropertyName("status")] string Status
    );

    public record DurationInfo(
        [property: JsonPropertyName("value")] int Value
    );
}