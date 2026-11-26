using System.Collections.Generic;
using System.ComponentModel;
using Screen_Painter.Models;

namespace ScreenPainter.Tests;

public class WallpaperCollectionStateTests
{
    [Fact]
    public void NewCollection_ShowsPlaceholder_NotLoading_NoPreview()
    {
        var collection = new WallpaperCollection();

        Assert.False(collection.HasPreview);
        Assert.False(collection.IsPreviewLoading);
        Assert.True(collection.ShowPlaceholder);
    }

    [Fact]
    public void WhileLoading_DoesNotShowPlaceholder()
    {
        var collection = new WallpaperCollection { IsPreviewLoading = true };

        Assert.False(collection.ShowPlaceholder);
        Assert.False(collection.HasPreview);
    }

    [Fact]
    public void WithPreviewImages_HasPreview_NoPlaceholder()
    {
        var collection = new WallpaperCollection
        {
            Preview1 = "/a.jpg",
            Preview2 = "/b.jpg"
        };

        Assert.True(collection.HasPreview);
        Assert.True(collection.HasPreview1);
        Assert.True(collection.HasPreview2);
        Assert.False(collection.HasPreview3);
        Assert.False(collection.HasPreview4);
        Assert.False(collection.ShowPlaceholder);
    }

    [Fact]
    public void ClearingThePreviewCells_ShowsPlaceholderAgain()
    {
        var collection = new WallpaperCollection { Preview1 = "/a.jpg" };

        collection.Preview1 = null;

        Assert.False(collection.HasPreview);
        Assert.False(collection.HasPreview1);
        Assert.True(collection.ShowPlaceholder);
    }

    [Fact]
    public void SettingPreviewCell_RaisesDependentPropertyChanges()
    {
        var collection = new WallpaperCollection();
        var changed = new List<string>();
        collection.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);

        collection.Preview1 = "/x.jpg";

        Assert.Contains(nameof(WallpaperCollection.Preview1), changed);
        Assert.Contains(nameof(WallpaperCollection.HasPreview1), changed);
        Assert.Contains(nameof(WallpaperCollection.HasPreview), changed);
        Assert.Contains(nameof(WallpaperCollection.ShowPlaceholder), changed);
    }

    [Fact]
    public void SettingIsPreviewLoading_RaisesShowPlaceholderChange()
    {
        var collection = new WallpaperCollection();
        var changed = new List<string>();
        collection.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);

        collection.IsPreviewLoading = true;

        Assert.Contains(nameof(WallpaperCollection.IsPreviewLoading), changed);
        Assert.Contains(nameof(WallpaperCollection.ShowPlaceholder), changed);
    }

    [Fact]
    public void SettingName_RaisesPropertyChanged()
    {
        var collection = new WallpaperCollection();
        string? changed = null;
        collection.PropertyChanged += (_, e) => changed = e.PropertyName;

        collection.Name = "Vacation";

        Assert.Equal(nameof(WallpaperCollection.Name), changed);
    }
}
