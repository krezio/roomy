using Roomy.Core;

namespace Roomy.Tests;

/// <summary>
/// Every step honors the cancellation token before it starts on an item, and before the one
/// uninterruptible Windows call (emptying the Recycle Bin). A run that is already cancelled
/// must throw before touching anything — checked here with plain temp files, never shell paths.
/// </summary>
public sealed class CleanerTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "RoomyTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void ACancelledRunThrowsBeforeTheFirstDelete()
    {
        var dir = Path.Combine(_root, "cache");
        Directory.CreateDirectory(dir);
        var one = Path.Combine(dir, "one.bin");
        var two = Path.Combine(dir, "two.bin");
        File.WriteAllBytes(one, new byte[1024]);
        File.WriteAllBytes(two, new byte[2048]);

        var category = new CleanupCategory { Id = "apps", Title = "Caches", Description = "", Glyph = "" };
        category.Items.Add(new CleanupItem { Name = "one", Paths = [one], Size = 1024 });
        category.Items.Add(new CleanupItem { Name = "two", Paths = [two], Size = 2048 });

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.Throws<OperationCanceledException>(() => Cleaner.Run([new CleanJob(category, category.Items)], null, ct: cts.Token));
        Assert.True(File.Exists(one), "the first item must not be deleted by a cancelled run");
        Assert.True(File.Exists(two), "the second item must not be deleted by a cancelled run");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}

/// <summary>
/// The confirm dialog says "from your Downloads" by default. That stays true only while every
/// "your call" pick really is a Downloads item (installers, big downloads) - Leftovers lives in
/// AppData, so once it joins the mix the wording must switch to something that doesn't name a place.
/// </summary>
public sealed class ReviewWordingTests
{
    static CleanJob Job(string categoryId) =>
        new(new CleanupCategory { Id = categoryId, Title = categoryId, Description = "", Glyph = "", Safety = Safety.Review }, []);

    [Fact]
    public void DownloadsAndInstallersAloneKeepTheDownloadsWording()
    {
        Assert.True(Cleaner.ReviewIsDownloadsOnly([Job("downloads")]));
        Assert.True(Cleaner.ReviewIsDownloadsOnly([Job("installers")]));
        Assert.True(Cleaner.ReviewIsDownloadsOnly([Job("downloads"), Job("installers")]));
    }

    [Fact]
    public void LeftoversInTheMixDropsTheDownloadsWording()
    {
        Assert.False(Cleaner.ReviewIsDownloadsOnly([Job("leftovers")]));
        Assert.False(Cleaner.ReviewIsDownloadsOnly([Job("downloads"), Job("leftovers")]));
    }

    [Fact]
    public void NoReviewJobsCountsAsDownloadsOnly()
    {
        // Vacuously true; MainVM only asks this question when review.Count > 0, so it never shows.
        Assert.True(Cleaner.ReviewIsDownloadsOnly([]));
    }
}
