using IvanConnections_Travel.ViewModels;

namespace IvanConnections_Travel
{
    public partial class App : Application
    {
        private readonly IServiceProvider _services;

        // AppShell must be resolved lazily: its XAML uses StaticResources (design tokens) that only
        // exist after this App's InitializeComponent() has merged Colors.xaml / Styles.xaml.
        public App(IServiceProvider services)
        {
            InitializeComponent();
            SettingsViewModel.ApplySavedTheme(this);
            _services = services;
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            var window = new Window(_services.GetRequiredService<AppShell>());

            // Let the vehicle service know about sleep / wake so failed requests caused by the app
            // being minimized are not reported as "no internet connection".
            var vehicleService = _services.GetRequiredService<IvanConnections_Travel.Services.IVehicleService>();
            window.Stopped += (_, _) => vehicleService.OnAppSleeping();
            window.Resumed += (_, _) => vehicleService.OnAppResumed();

            return window;
        }
    }
}
