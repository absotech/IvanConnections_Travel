using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using IvanConnections_Travel.Messages;
using IvanConnections_Travel.Models;

namespace IvanConnections_Travel.Services;

public partial class VehicleService : ObservableObject, IVehicleService, IDisposable
{
    public const string RefreshIntervalPreferenceKey = "RefreshIntervalSeconds";
    public const int DefaultRefreshIntervalSeconds = 5;

    // Number of consecutive failed refreshes (while the device reports network access)
    // before the app is considered offline. Avoids flagging transient errors as "no internet".
    private const int FailuresBeforeOffline = 2;

    // After waking from sleep the network stack / pooled sockets may need a moment to recover.
    private static readonly TimeSpan ResumeGracePeriod = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan[] ResumeRetryDelays =
        [TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    private readonly ApiService _apiService;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private PeriodicTimer? _timer;
    private volatile bool _isInBackground;
    private int _consecutiveFailures;
    private DateTime _resumeGraceUntilUtc = DateTime.MinValue;
    private CancellationTokenSource? _resumeCts;

    public string? DeviceId { get; set; }

    [ObservableProperty]
    private ObservableCollection<Vehicle> _vehicles = [];

    [ObservableProperty]
    private HashSet<string> _availableRoutes = new(StringComparer.OrdinalIgnoreCase);

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isOffline;

    [ObservableProperty]
    private DateTime? _lastUpdatedUtc;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private int _refreshIntervalSeconds;

    [ObservableProperty]
    private Vehicle? _trackedVehicle;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MatchedRoute))]
    private string? _searchText;

    [ObservableProperty]
    private string? _shapeFilter;

    [ObservableProperty]
    private Models.Enums.VehicleType? _vehicleTypeFilter;

    [ObservableProperty]
    private ObservableCollection<Shape> _shapes = [];

    private int? _previousRouteId;
    private string? _previousShapeFilter;
    private List<Vehicle> _allVehicles = [];

    /// <summary>Unfiltered snapshot of the last refresh (used for route suggestions).</summary>
    public IReadOnlyList<Vehicle> AllVehicles => _allVehicles;

    public VehicleService(ApiService apiService)
    {
        _apiService = apiService;
        _refreshIntervalSeconds = Math.Clamp(
            Microsoft.Maui.Storage.Preferences.Default.Get(RefreshIntervalPreferenceKey, DefaultRefreshIntervalSeconds), 2, 60);

        WeakReferenceMessenger.Default.Register<RefreshIntervalChangedMessage>(this,
            (_, m) => RefreshIntervalSeconds = m.Value);

        try
        {
            Connectivity.Current.ConnectivityChanged += OnConnectivityChanged;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VehicleService] Connectivity unavailable: {ex.Message}");
        }
    }

    private static bool HasNetworkAccess()
    {
        try
        {
            var access = Connectivity.Current.NetworkAccess;
            // Unknown is treated as "maybe connected" so only real failures decide.
            return access is NetworkAccess.Internet or NetworkAccess.ConstrainedInternet or NetworkAccess.Unknown;
        }
        catch
        {
            return true;
        }
    }

    private void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs e)
    {
        if (_isInBackground) return;

        if (!HasNetworkAccess())
        {
            SetOnMain(() => IsOffline = true);
            return;
        }

        // Network came back: try again right away instead of waiting for the next tick.
        Interlocked.Exchange(ref _consecutiveFailures, 0);
        if (_cts != null) _ = RefreshCoreAsync(forced: false, showBusy: false);
    }

    public void OnAppSleeping()
    {
        _isInBackground = true;
        _resumeCts?.Cancel();
    }

    public void OnAppResumed()
    {
        if (!_isInBackground) return;
        _isInBackground = false;

        Interlocked.Exchange(ref _consecutiveFailures, 0);
        _resumeGraceUntilUtc = DateTime.UtcNow + ResumeGracePeriod;

        if (!HasNetworkAccess())
        {
            SetOnMain(() => IsOffline = true);
            return;
        }

        if (_cts == null) return; // periodic refresh not active (main page not visible)

        _resumeCts?.Cancel();
        _resumeCts?.Dispose();
        _resumeCts = new CancellationTokenSource();
        _ = RefreshAfterResumeAsync(_resumeCts.Token);
    }

    private async Task RefreshAfterResumeAsync(CancellationToken token)
    {
        try
        {
            foreach (var delay in ResumeRetryDelays)
            {
                if (delay > TimeSpan.Zero) await Task.Delay(delay, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _isInBackground) return;
                if (await RefreshCoreAsync(forced: false, showBusy: false).ConfigureAwait(false)) return;
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Resolves the typed search to an existing route, ignoring case and surrounding whitespace.
    /// </summary>
    public string? MatchedRoute
    {
        get
        {
            var text = SearchText?.Trim();
            if (string.IsNullOrEmpty(text)) return null;
            if (AvailableRoutes.TryGetValue(text, out var actual)) return actual;

            // Lenient match: "cu" -> "C-U", "1 b" -> "1B".
            return AvailableRoutes.FirstOrDefault(r => Utils.RouteSearch.AreEquivalent(r, text));
        }
    }

    partial void OnAvailableRoutesChanged(HashSet<string> value) => OnPropertyChanged(nameof(MatchedRoute));

    partial void OnRefreshIntervalSecondsChanged(int value)
    {
        var seconds = Math.Clamp(value, 2, 60);
        if (_timer is not null) _timer.Period = TimeSpan.FromSeconds(seconds);
    }

    public void StartPeriodicRefresh()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        _timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(RefreshIntervalSeconds, 2, 60)));
        _ = RefreshCoreAsync(forced: false, showBusy: false);
        _ = PeriodicRefreshLoopAsync(_timer, _cts.Token);
    }

    public void StopPeriodicRefresh()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _timer?.Dispose();
        _timer = null;
    }

    private async Task PeriodicRefreshLoopAsync(PeriodicTimer timer, CancellationToken token)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (IsPaused || _isInBackground) continue;
                try
                {
                    await RefreshCoreAsync(forced: false, showBusy: false).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[VehicleService] Periodic Refresh Error: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    public Task RefreshAsync(bool forced = false) => RefreshCoreAsync(forced, showBusy: forced);

    /// <returns>True when the refresh succeeded (or was skipped), false when it failed.</returns>
    private async Task<bool> RefreshCoreAsync(bool forced, bool showBusy)
    {
        // Background polls are simply skipped if a refresh is already running.
        if (!await _refreshGate.WaitAsync(forced ? Timeout.Infinite : 0).ConfigureAwait(false)) return true;

        if (showBusy) SetOnMain(() => IsBusy = true);
        try
        {
            var (freshVehicles, isNotModified) = await _apiService.GetVehiclesAsync(null, forced).ConfigureAwait(false);

            if (isNotModified)
            {
                Interlocked.Exchange(ref _consecutiveFailures, 0);
                SetOnMain(() =>
                {
                    IsOffline = false;
                    LastUpdatedUtc = DateTime.UtcNow;
                });
                return true;
            }

            if (freshVehicles is null)
            {
                HandleRefreshFailure();
                return false;
            }

            Interlocked.Exchange(ref _consecutiveFailures, 0);

            _allVehicles = freshVehicles;

            await UpdateShapesInternalAsync().ConfigureAwait(false);

            SetOnMain(() =>
            {
                IsOffline = false;
                LastUpdatedUtc = DateTime.UtcNow;
                OnPropertyChanged(nameof(AllVehicles));
                PopulateRoutes(_allVehicles);
                UpdateVehiclesInternal(GetFilteredVehicles(_allVehicles));
            });
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[VehicleService] Refresh Error: {ex.Message}");
            HandleRefreshFailure();
            return false;
        }
        finally
        {
            if (showBusy) SetOnMain(() => IsBusy = false);
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Decides whether a failed refresh means "no internet" or just a transient error
    /// (e.g. requests interrupted by the app being minimized / waking from sleep).
    /// </summary>
    private void HandleRefreshFailure()
    {
        // Failures while in the background are expected (OS suspends networking); ignore them.
        if (_isInBackground) return;

        if (!HasNetworkAccess())
        {
            SetOnMain(() => IsOffline = true);
            return;
        }

        var failures = Interlocked.Increment(ref _consecutiveFailures);
        if (DateTime.UtcNow < _resumeGraceUntilUtc) return;
        if (failures >= FailuresBeforeOffline) SetOnMain(() => IsOffline = true);
    }

    private static void SetOnMain(Action action)
    {
        if (MainThread.IsMainThread) action();
        else MainThread.BeginInvokeOnMainThread(action);
    }

    private void UpdateVehiclesInternal(List<Vehicle> freshVehicles)
    {
        if (TrackedVehicle != null)
        {
            var updatedTrackedVehicle = _allVehicles.FirstOrDefault(v => v.Id == TrackedVehicle.Id);
            if (updatedTrackedVehicle != null)
            {
                updatedTrackedVehicle.IsTracked = true;
                TrackedVehicle = updatedTrackedVehicle;
                Vehicles = [TrackedVehicle];
            }
            else
            {
                TrackedVehicle = null;
                Vehicles = new ObservableCollection<Vehicle>(freshVehicles);
            }
        }
        else
        {
            Vehicles = new ObservableCollection<Vehicle>(freshVehicles);
        }
    }

    private void PopulateRoutes(List<Vehicle> freshVehicles)
    {
        if (freshVehicles.Count == 0) return;

        var routesSet = new HashSet<string>(
            freshVehicles
                .Select(v => v.RouteShortName)
                .OfType<string>()
                .Where(name => name.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        if (!routesSet.SetEquals(AvailableRoutes))
            AvailableRoutes = routesSet;
    }

    partial void OnSearchTextChanged(string? value)
    {
        SetOnMain(() => UpdateVehiclesInternal(GetFilteredVehicles(_allVehicles)));
        _ = UpdateShapesInternalAsync();
    }

    partial void OnShapeFilterChanged(string? value)
    {
        _ = UpdateShapesInternalAsync();
    }

    partial void OnVehicleTypeFilterChanged(Models.Enums.VehicleType? value)
    {
        SetOnMain(() => UpdateVehiclesInternal(GetFilteredVehicles(_allVehicles)));
    }

    private List<Vehicle> GetFilteredVehicles(List<Vehicle> allVehicles)
    {
        IEnumerable<Vehicle> filtered = allVehicles;

        if (MatchedRoute is { } route)
        {
            filtered = filtered.Where(v => string.Equals(v.RouteShortName, route, StringComparison.OrdinalIgnoreCase));
        }

        if (VehicleTypeFilter is { } type)
        {
            filtered = filtered.Where(v => v.VehicleType == type);
        }

        return [.. filtered];
    }

    private async Task UpdateShapesInternalAsync()
    {
        var route = MatchedRoute;
        var currentRouteId = route is not null
            ? _allVehicles.FirstOrDefault(v => string.Equals(v.RouteShortName, route, StringComparison.OrdinalIgnoreCase) && v.RouteId.HasValue)?.RouteId
            : null;

        if (currentRouteId == _previousRouteId && ShapeFilter == _previousShapeFilter) return;

        _previousRouteId = currentRouteId;
        _previousShapeFilter = ShapeFilter;

        if (currentRouteId != null)
        {
            var shapesList = await _apiService.GetShapesAsync(currentRouteId.Value, DeviceId).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(ShapeFilter))
            {
                shapesList = [.. shapesList.Where(s => s.ShapeId.EndsWith(ShapeFilter))];
            }

            SetOnMain(() => Shapes = new ObservableCollection<Shape>(shapesList));
        }
        else
        {
            SetOnMain(() => Shapes = []);
        }
    }

    public void Dispose()
    {
        StopPeriodicRefresh();
        _resumeCts?.Cancel();
        _resumeCts?.Dispose();
        _resumeCts = null;
        try { Connectivity.Current.ConnectivityChanged -= OnConnectivityChanged; } catch { }
        WeakReferenceMessenger.Default.UnregisterAll(this);
        _refreshGate.Dispose();
        GC.SuppressFinalize(this);
    }
}
