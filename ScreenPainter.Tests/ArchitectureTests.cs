using System;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
using Screen_Painter.Models;

namespace ScreenPainter.Tests;

/// <summary>Reflection checks on the compile-linked domain types that keep collections.json backward compatible.</summary>
public class ArchitectureTests
{
    private static readonly Assembly DomainAssembly = typeof(WallpaperCollection).Assembly;

    [Fact]
    public void TriggerType_HasExactExpectedMembers()
    {
        // Persisted as integers, so reordering or removing members silently corrupts saved data.
        Assert.Equal(new[] { "Timer", "ScreenAwake", "OnVisible" }, Enum.GetNames(typeof(TriggerType)));
        Assert.Equal(0, (int)TriggerType.Timer);
        Assert.Equal(1, (int)TriggerType.ScreenAwake);
        Assert.Equal(2, (int)TriggerType.OnVisible);
    }

    [Fact]
    public void TargetScreen_HasExactExpectedMembers()
    {
        Assert.Equal(new[] { "Home", "Lock", "Both" }, Enum.GetNames(typeof(TargetScreen)));
        Assert.Equal(0, (int)TargetScreen.Home);
        Assert.Equal(1, (int)TargetScreen.Lock);
        Assert.Equal(2, (int)TargetScreen.Both);
    }

    [Fact]
    public void StorageType_HasExactExpectedMembers()
    {
        Assert.Equal(new[] { "Local", "WebDav", "OAuthCloud" }, Enum.GetNames(typeof(StorageType)));
        Assert.Equal(0, (int)StorageType.Local);
        Assert.Equal(1, (int)StorageType.WebDav);
        Assert.Equal(2, (int)StorageType.OAuthCloud);
    }

    [Fact]
    public void ModelTypes_LiveInModelsNamespace()
    {
        var modelTypes = new[]
        {
            typeof(WallpaperCollection), typeof(FolderSource), typeof(CloudAccount),
            typeof(CredentialedEntity), typeof(TriggerType), typeof(TargetScreen), typeof(StorageType)
        };

        Assert.All(modelTypes, t => Assert.Equal("Screen_Painter.Models", t.Namespace));
    }

    [Fact]
    public void WallpaperCollection_PersistedProperties_HaveJsonPropertyName()
    {
        // An explicit name keeps the on-disk contract stable across C# renames.
        var persisted = typeof(WallpaperCollection)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite)
            .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() == null);

        Assert.All(persisted, p =>
            Assert.True(
                p.GetCustomAttribute<JsonPropertyNameAttribute>() != null,
                $"Persisted property '{p.Name}' is missing [JsonPropertyName]."));
    }

    [Fact]
    public void WallpaperCollection_ViewStateProperties_AreJsonIgnored()
    {
        var viewState = new[]
        {
            nameof(WallpaperCollection.PreviewImagePath),
            nameof(WallpaperCollection.PreviewImageSource),
            nameof(WallpaperCollection.Preview1),
            nameof(WallpaperCollection.Preview2),
            nameof(WallpaperCollection.Preview3),
            nameof(WallpaperCollection.Preview4),
            nameof(WallpaperCollection.HasPreview1),
            nameof(WallpaperCollection.HasPreview2),
            nameof(WallpaperCollection.HasPreview3),
            nameof(WallpaperCollection.HasPreview4),
            nameof(WallpaperCollection.IsPreviewLoading),
            nameof(WallpaperCollection.HasPreview),
            nameof(WallpaperCollection.ShowPlaceholder)
        };

        foreach (var name in viewState)
        {
            var prop = typeof(WallpaperCollection).GetProperty(name);
            Assert.NotNull(prop);
            Assert.NotNull(prop!.GetCustomAttribute<JsonIgnoreAttribute>());
            Assert.Null(prop.GetCustomAttribute<JsonPropertyNameAttribute>());
        }
    }

    [Fact]
    public void WallpaperCollection_AutoFramingIsPersistedWithAStableJsonName()
    {
        var prop = typeof(WallpaperCollection).GetProperty(nameof(WallpaperCollection.AutoFramingEnabled));

        Assert.NotNull(prop);
        Assert.Equal(typeof(bool), prop!.PropertyType);

        var jsonName = prop.GetCustomAttribute<JsonPropertyNameAttribute>();
        Assert.NotNull(jsonName);
        Assert.Equal("autoFramingEnabled", jsonName!.Name);

        // Older collections.json files predate the field, so it must default to off.
        Assert.False((bool)prop.GetValue(new WallpaperCollection())!);
    }

    [Fact]
    public void FaceDetectorModelVersion_IsPartOfTheCacheKey()
    {
        // Otherwise a model swap would silently reuse the previous model's face boxes.
        var version = Screen_Painter.Services.Imaging.FaceDetectorModel.Version;
        var v1 = Screen_Painter.Services.Imaging.FaceDetectionCache.BuildKey("img", 100, 200, version);
        var v2 = Screen_Painter.Services.Imaging.FaceDetectionCache.BuildKey("img", 100, 200, version + "-next");

        Assert.NotEqual(v1, v2);
        Assert.Contains(version, v1);
    }

    [Fact]
    public void WallpaperCollection_ImplementsINotifyPropertyChanged()
    {
        Assert.True(typeof(System.ComponentModel.INotifyPropertyChanged)
            .IsAssignableFrom(typeof(WallpaperCollection)));
    }
}
