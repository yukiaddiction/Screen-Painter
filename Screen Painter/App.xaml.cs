using Microsoft.Extensions.Logging;

namespace Screen_Painter
{
    public partial class App : Application
    {
        public App()
        {
            InitializeComponent();

#if WINDOWS
            Resources.MergedDictionaries.Add(new Resources.Styles.LayoutsWindows());
#endif
            // To add platform-specific layouts, create Layouts.Android.xaml / Layouts.iOS.xaml
            // with x:Class="Screen_Painter.Resources.Styles.LayoutsAndroid" etc.,
            // then add corresponding #if blocks here following the same pattern.

            var themePref = Microsoft.Maui.Storage.Preferences.Default.Get(AppConstants.AppThemePreferenceKey, AppConstants.DefaultAppTheme);
            UserAppTheme = themePref == AppConstants.DarkThemeValue ? AppTheme.Dark : AppTheme.Light;

            // Purge old log files off the UI thread; directory enumeration + file I/O
            // during startup can stall the first frame on slow storage.
            _ = System.Threading.Tasks.Task.Run(Screen_Painter.Services.Logging.FileLogger.PurgeOldLogs);

            ServiceAccessor.GetService<Microsoft.Extensions.Logging.ILogger<App>>()
                ?.LogInformation("App started — theme: {Theme}", themePref);
        }

        protected override Window CreateWindow(IActivationState? activationState)
        {
            var window = new Window(new AppShell());

            // The face-detection cache coalesces its writes, so a detection learned in the last few
            // seconds before Android stops the process would otherwise be thrown away and paid for
            // again on the next rotation.
            window.Stopped += (_, _) => _ = FlushFaceDetectionCacheAsync();

#if WINDOWS
            // Screen Painter ships on phones only. The Windows target exists so the shared XAML
            // can be built and reviewed on a development machine, so its window is pinned to a
            // phone viewport and the layout is judged at the width Android sees.
            window.Width = 412;
            window.Height = 768;
#endif

            return window;
        }

        private static async System.Threading.Tasks.Task FlushFaceDetectionCacheAsync()
        {
            try
            {
                var cache = ServiceAccessor.GetService<Services.Imaging.FaceDetectionCache>();
                if (cache != null)
                    await cache.FlushAsync();
            }
            catch (System.Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Face detection cache flush failed]: {ex.Message}");
            }
        }
    }
}