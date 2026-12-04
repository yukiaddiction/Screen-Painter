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
using Screen_Painter.Services.Network;
using Screen_Painter.Services.Scheduling;
using Screen_Painter.Services.Security;
using Screen_Painter.Services.Storage;
using Screen_Painter.Services.Wallpaper;
using Screen_Painter.ViewModels;
using Screen_Painter.Views;

namespace Screen_Painter;

public static class MauiProgram
{
    /// <summary>
    /// Composition root. Settings must be bound and <see cref="AppConstants"/> initialised before any
    /// registration below reads them.
    /// </summary>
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

        // Embedded rather than AddJsonFile: on Android the working directory is not the app package,
        // so the file was never found and every setting silently fell back to the C# defaults.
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

        var appSettings = new AppSettings();
        builder.Configuration.Bind(appSettings);
        builder.Services.AddSingleton(appSettings);
        AppConstants.Initialize(appSettings);

        // Logged so a settings file that failed to load is visible, not discovered as an early wake-lock expiry.
        System.Diagnostics.Debug.WriteLine(
            $"[Config] WakeLock.TimeoutMs={appSettings.WakeLock.TimeoutMs}, " +
            $"RecentRotationThresholdSeconds={appSettings.WakeLock.RecentRotationThresholdSeconds}, " +
            $"PollingIntervalSeconds={appSettings.ForegroundService.PollingIntervalSeconds}");

        // Registered explicitly rather than via the optional constructor parameter, so a container
        // change cannot silently leave SecureStorageService without an implementation.
        builder.Services.AddSingleton<ISecureStorageFacade>(MauiSecureStorageFacade.Instance);
        builder.Services.AddSingleton<ISecureStorageService, SecureStorageService>();
        builder.Services.AddSingleton<ICloudAccountService, CloudAccountService>();
        builder.Services.AddSingleton<INetworkConnectivity, MauiNetworkConnectivity>();
        builder.Services.AddSingleton<ICloudFolderIndexCache>(sp => new CloudFolderIndexCache(
            System.IO.Path.Combine(Microsoft.Maui.Storage.FileSystem.CacheDirectory, "folder_indexes"),
            System.TimeSpan.FromMinutes(System.Math.Max(1, AppConstants.CloudFolderIndexTtlMinutes)),
            logger: sp.GetRequiredService<ILogger<CloudFolderIndexCache>>()));
        builder.Services.AddSingleton<IStorageProvider, LocalStorageProvider>();
        builder.Services.AddSingleton<IStorageProvider, WebDavStorageProvider>();
        builder.Services.AddSingleton<IStorageProvider, OAuthStorageProvider>();
        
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

        // Singletons on purpose: the permission walkthrough runs once per process and the launcher
        // keeps a process-wide start flag; per-view-model instances would repeat both.
        builder.Services.AddSingleton<IDialogService, ShellDialogService>();
        builder.Services.AddSingleton<IPermissionService, DefaultPermissionService>();
        builder.Services.AddSingleton<IBackgroundRotationLauncher, BackgroundRotationLauncher>();

#if ANDROID
        builder.Services.AddSingleton<ILocalFolderPicker, Platforms.Android.AndroidLocalFolderPicker>();
#endif

        builder.Services.AddSingleton(AppConstants.CreateAutoFramingOptions());
        builder.Services.AddSingleton(sp => new FaceDetectionCache(
            System.IO.Path.Combine(Microsoft.Maui.Storage.FileSystem.AppDataDirectory, "face_detections.json"),
            sp.GetRequiredService<ILogger<FaceDetectionCache>>(),
            System.TimeSpan.FromDays(Math.Max(1, AppConstants.AutoFramingCacheTtlDays)),
            AppConstants.AutoFramingMaxCacheEntries));
        builder.Services.AddSingleton<IAutoFramingService, AutoFramingService>();

        builder.Services.AddSingleton<LogService>();

        builder.Services.AddSingleton<IWallpaperService, Platforms.Android.WallpaperServiceAndroid>();
        builder.Services.AddSingleton<IFaceDetector, Platforms.Android.FaceDetectorAndroid>();

        builder.Services.AddTransient<CollectionsViewModel>();
        builder.Services.AddTransient<CollectionDetailViewModel>();
        builder.Services.AddTransient<CollectionGalleryViewModel>();
        builder.Services.AddTransient<ImageEditorViewModel>();
        builder.Services.AddTransient<SettingsViewModel>();
        builder.Services.AddTransient<CloudFolderPickerViewModel>();
        builder.Services.AddTransient<LogViewerViewModel>();
        builder.Services.AddTransient<ImageViewerViewModel>();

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
