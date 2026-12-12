using Roomy.Localization;
namespace Roomy.Core;

public sealed record CleanJob(CleanupCategory Category, IReadOnlyList<CleanupItem> Items);

/// <param name="Recycled">Bytes moved to the Recycle Bin. They are not counted in <paramref name="Freed"/>.</param>
public sealed record CleanResult(long Freed, long Skipped, int Files, long Recycled = 0);

public static class Cleaner
{
    /// <summary>
    /// True when every "your call" job on offer is a Downloads pick (installers, big downloads).
    /// The confirm dialog names "your Downloads" by default; once Leftovers (AppData, not
    /// Downloads) joins the mix, that wording would be wrong, so callers need a plainer message instead.
    /// </summary>
    public static bool ReviewIsDownloadsOnly(IEnumerable<CleanJob> reviewJobs) =>
        reviewJobs.All(j => j.Category.Id is "installers" or "downloads");

    /// <param name="recycleReview">Send "your call" files (Downloads) to the Recycle Bin instead of deleting them.</param>
    public static CleanResult Run(IReadOnlyList<CleanJob> jobs, IProgress<(double Fraction, string Step)>? progress,
        bool recycleReview = false, CancellationToken ct = default)
    {
        long total = Math.Max(1, jobs.Sum(j => j.Items.Sum(i => i.Size)));
        long done = 0, freed = 0, skipped = 0, recycled = 0;
        int files = 0;

        // Empty the bin before recycling anything, so this cleanup never wipes the files it just recycled.
        if (recycleReview) jobs = jobs.OrderBy(j => j.Category.Action == CleanAction.EmptyRecycleBin ? 0 : 1).ToList();

        foreach (var job in jobs)
        {
            var step = Loc.Format("CleaningCategory", job.Category.Title.ToLowerInvariant());
            progress?.Report(((double)done / total, step));

            if (job.Category.Action == CleanAction.EmptyRecycleBin)
            {
                // Every other step honors the token before starting; emptying the bin itself
                // (which can take a while) is one uninterruptible Windows call.
                ct.ThrowIfCancellationRequested();
                foreach (var item in job.Items)
                {
                    ct.ThrowIfCancellationRequested();
                    // One item per drive, so emptying the bin never reaches a drive the user didn't see.
                    var root = item.Paths.Count > 0 ? item.Paths[0] : null;
                    long before = BinSize(root);
                    Native.SHEmptyRecycleBin(IntPtr.Zero, root,
                        Native.SHERB_NOCONFIRMATION | Native.SHERB_NOPROGRESSUI | Native.SHERB_NOSOUND);
                    long after = BinSize(root);
                    long got = Math.Max(0, before - after);
                    freed += got;
                    skipped += Math.Max(0, item.Size - got);
                    done += item.Size;
                    progress?.Report(((double)done / total, step));
                }
                continue;
            }

            if (job.Category.Action != CleanAction.Delete) continue;
            // The preference is about Downloads; Windows leftovers are worthless once deleted and
            // recycling them only delays the space coming back until the bin is emptied again.
            bool recycle = recycleReview && job.Category.Safety == Safety.Review && job.Category.Id != "windows";

            foreach (var item in job.Items)
            {
                ct.ThrowIfCancellationRequested();
                long got = 0;
                foreach (var p in item.Paths)
                {
                    try
                    {
                        // Whole-folder deletions only come from the AppData leftover scan. Anything else
                        // means the scanner produced something it should not have, so leave it alone.
                        if (item.WholeFolder && !FileOps.IsAppData(p)) continue;
                        if (recycle && (item.IsFile || item.WholeFolder))
                        {
                            var r = FileOps.Recycle(p, item.MinAge);
                            recycled += r.Freed;
                            files += r.Files;
                            got += r.Freed;
                        }
                        else
                        {
                            var r = FileOps.Delete(p, item.MinAge, ct);
                            freed += r.Freed;
                            got += r.Freed;
                            files += r.Files;
                            if (item.WholeFolder) FileOps.RemoveIfEmpty(p);
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* protected or vanished: skip */ }
                }
                skipped += Math.Max(0, item.Size - got);
                done += item.Size;
                progress?.Report(((double)done / total, step));
            }
        }

        progress?.Report((1, S.AllDone));
        return new CleanResult(freed, skipped, files, recycled);
    }

    /// <summary>
    /// Bytes in a bin: from the shell when it answers, from the file system when it doesn't. A failed
    /// shell query must not read as "nothing freed" when the bin really was emptied.
    /// </summary>
    static long BinSize(string? root) =>
        Native.TryQueryRecycleBin(root, out var size, out _) ? size
        : root is null ? 0
        : FileOps.MeasureRecycleBin(root).Size;
}
