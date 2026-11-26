using CommunityToolkit.Maui;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Controls.Hosting;
using Microsoft.Maui.Hosting;
using Screen_Painter.Services;
using Screen_Painter.Services.Cache;
using Screen_Painter.Services.Imaging;
using Screen_Painter.Services.Logging;
using Screen_Painter.Services.Scheduling;
using Screen_Painter.Services.Security;
using Screen_Painter.Services.Storage;
using Screen_Painter.Services.Wallpaper;
using Screen_Painter.ViewModels;
using Screen_Painter.Views;

namespace Screen_Painter;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseMauiCommunityToolkit()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

        // Load appsettings.json. AddJsonFile looks in the process working directory, which on
        // Android is not the app package, so the file was never found and every setting silently
        // fell back to the C# defaults. The file is embedded in the assembly instead.
        var assembly = typeof(MauiProgram).Assembly;
        var settingsResource = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith("appsettings.json", StringComparison.OrdinalIgnoreCase));

        if (settingsResource != null)
        {
            using var settingsStream = assembly.GetManifestResourceStream(settingsResource);
            if (settingsStream != null)
                builder.Configuration.AddJsonStream(settingsStream);
        }
        else
        {
            System.Diagnostics.Debug.WriteLine("[Config] appsettings.json is not embedded; compiled defaults apply");
        }

        // Register typed AppSettings
        var appSettings = new AppSettings();
        builder.Configuration.Bind(appSettings);
        builder.Services.AddSingleton(appSettings);
        AppConstants.Initialize(appSettings);

        // Effective tunables, so a shipped settings file that fails to load is visible in the log
        // instead of showing up later as a wake lock that expires early.
        System.Diagnostics.Debug.WriteLine(
            $"[Config] WakeLock.TimeoutMs={appSettings.WakeLock.TimeoutMs}, " +
            $"RecentRotationThresholdSeconds={appSettings.WakeLock.RecentRotationThresholdSeconds}, " +
            $"PollingIntervalSeconds={appSettings.ForegroundService.PollingIntervalSeconds}");

        // Register Core Security & Storage Services
        // Explicit rather than relying on the optional constructor parameter, so a container
        // change cannot silently leave the service without a secure-storage implementation.
        builder.Services.AddSingleton<ISecureStorageFacade>(MauiSecureStorageFacade.Instance);
        builder.Services.AddSingleton<ISecureStorageService, SecureStorageService>();
        builder.Services.AddSingleton<ICloudAccountService, CloudAccountService>();
        builder.Services.AddSingleton<IStorageProvider, LocalStorageProvider>();
        builder.Services.AddSingleton<IStorageProvider, WebDavStorageProvider>();
        builder.Services.AddSingleton<IStorageProvider, OAuthStorageProvider>();
        
        // Register Cache Manager & Collection Scheduler Engine
        builder.Services.AddSingleton<IRecentImageHistory>(sp => new RecentImageHistory(
            System.IO.Path.Combine(Microsoft.Maui.Storage.FileSystem.AppDataDirectory, "recent_images.json"),
            sp.GetRequiredService<ILogger<RecentImageHistory>>(),
            System.TimeSpan.FromHours(System.Math.Max(1, AppConstants.DeduplicationHistoryMaxAgeHours)),
            AppConstants.DeduplicationMaxEntriesPerCollection));
        builder.Services.AddSingleton<ICacheManager, CloudCacheManager>();
        builder.Services.AddSingleton<ICollectionScheduler, CollectionScheduler>();
        builder.Services.AddSingleton<IStorageProviderResolver, StorageProviderResolver>();
        builder.Services.AddSingleton<IWallpaperRotationService, WallpaperRotationService>();
        builder.Services.AddSingleton<IWallpaperActionService, WallpaperActionService>();
        builder.Services.AddSingleton<IFramingOverrideService, FramingOverrideService>();
        builder.Services.AddSingleton<IThumbnailService, ThumbnailService>();
        builder.Services.AddSingleton<IGalleryManifestStore, GalleryManifestStore>();
        builder.Services.AddSingleton<IUpdateCheckService, UpdateCheckService>();

        // View-model ports. Singletons on purpose: the permission walkthrough must run once per
        // process and the background-service launcher keeps one process-wide start flag, so a
        // fresh instance per view model would duplicate the prompt and the start attempt.
        builder.Services.AddSingleton<IDialogService, ShellDialogService>();
        builder.Services.AddSingleton<IPermissionService, DefaultPermissionService>();
        builder.Services.AddSingleton<IBackgroundRotationLauncher, BackgroundRotationLauncher>();

        // The local folder picker is platform code: it owns ACTION_OPEN_DOCUMENT_TREE and the
        // persistable URI grant the collection stores for a local folder.
#if ANDROID
        builder.Services.AddSingleton<ILocalFolderPicker, Platforms.Android.AndroidLocalFolderPicker>();
#endif

        // Smart auto-framing: face-aware placement resolved for the device's real screen.
        builder.Services.AddSingleton(AppConstants.CreateAutoFramingOptions());
        builder.Services.AddSingleton(sp => new FaceDetectionCache(
            System.IO.Path.Combine(Microsoft.Maui.Storage.FileSystem.AppDataDirectory, "face_detections.json"),
            sp.GetRequiredService<ILogger<FaceDetectionCache>>(),
            System.TimeSpan.FromDays(Math.Max(1, AppConstants.AutoFramingCacheTtlDays)),
            AppConstants.AutoFramingMaxCacheEntries));
        builder.Services.AddSingleton<IAutoFramingService, AutoFramingService>();

        // Register Logging Services
        builder.Services.AddSingleton<LogService>();

        // Platform Wallpaper Service DI
        builder.Services.AddSingleton<IWallpaperService, Platforms.Android.WallpaperServiceAndroid>();
        builder.Services.AddSingleton<IFaceDetector, Platforms.Android.FaceDetectorAndroid>();

        // Register ViewModels
        builder.Services.AddTransient<CollectionsViewModel>();
        builder.Services.AddTransient<CollectionDetailViewModel>();
        builder.Services.AddTransient<CollectionGalleryViewModel>();
        builder.Services.AddTransient<ImageEditorViewModel>();
        builder.Services.AddTransient<SettingsViewModel>();
        builder.Services.AddTransient<CloudFolderPickerViewModel>();
        builder.Services.AddTransient<LogViewerViewModel>();
        builder.Services.AddTransient<ImageViewerViewModel>();

        // Register Views
        builder.Services.AddTransient<CollectionsPage>();
        builder.Services.AddTransient<CollectionDetailPage>();
        builder.Services.AddTransient<CollectionGalleryPage>();
        builder.Services.AddTransient<ImageEditorPage>();
        builder.Services.AddTransient<SettingsPage>();
        builder.Services.AddTransient<CloudFolderPickerPage>();
        builder.Services.AddTransient<LogViewerPage>();
        builder.Services.AddTransient<RotationPage>();
        builder.Services.AddTransient<ImageViewerPage>();

        builder.Services.AddLogging(logging =>
        {
            logging.AddDebug();
            logging.AddProvider(new FileLoggerProvider());
        });

        var app = builder.Build();
        ServiceAccessor.Initialize(app.Services);
        return app;
    }
}
