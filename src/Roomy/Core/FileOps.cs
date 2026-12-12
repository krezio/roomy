using System.IO.Enumeration;

namespace Roomy.Core;

/// <summary>Measuring and deleting, with guard rails.</summary>
public static class FileOps
{
    public readonly record struct DeleteResult(long Freed, int Files, int Failed);

    static EnumerationOptions Deep() => new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        // Never follow junctions/symlinks: they can point anywhere.
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// Folders that hold the files a single-file .NET app (Roomy itself included) unpacks and loads while
    /// it runs. Deleting them under a running app breaks it, so cleanup never goes inside.
    /// Matched by where they are as well as by name: the extraction folder can be moved by
    /// <c>DOTNET_BUNDLE_EXTRACT_BASE_DIR</c> or renamed per app, and a cache folder that merely happens
    /// to be called ".net" is still left alone rather than risk it.
    /// </summary>
    static bool IsRuntimeCache(ref FileSystemEntry x) =>
        x.IsDirectory && (x.FileName.Equals(".net", StringComparison.OrdinalIgnoreCase) || InsideRuntimeRoot(x.ToFullPath()));

    /// <summary>Every place a single-file .NET app may unpack itself at run time.</summary>
    static readonly string[] RuntimeRoots = BuildRuntimeRoots();

    static string[] BuildRuntimeRoots()
    {
        var roots = new List<string>();
        void Add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try { roots.Add(Path.GetFullPath(p).TrimEnd('\\')); } catch { }
        }
        Add(Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR"));
        Add(Path.Combine(Path.GetTempPath(), ".net"));
        // Never clean the folder Roomy itself is running from.
        Add(AppContext.BaseDirectory);
        return [.. roots];
    }

    static bool InsideRuntimeRoot(string fullPath)
    {
        foreach (var root in RuntimeRoots)
            if (SafeFs.IsInside(fullPath, root)) return true;
        return false;
    }

    /// <summary>
    /// True when <paramref name="path"/> really sits inside the per-user data folders. Whole-folder
    /// deletions only ever come from the AppData leftover scan, so anything else is a scanner bug and
    /// must not be acted on.
    /// </summary>
    public static bool IsAppData(string path)
    {
        string candidate;
        try { candidate = Path.GetFullPath(path); }
        catch { return false; }

        // When the entry exists, judge the path Windows says it really points to, so a junction in
        // the middle of it cannot smuggle a whole-folder delete outside AppData.
        if (File.Exists(candidate) || Directory.Exists(candidate))
        {
            if (SafeFs.TrustedPath(candidate) is not { } real) return false;
            candidate = real;
        }

        foreach (var root in new[] { Env.Local, Env.Roaming, Path.Combine(Path.GetDirectoryName(Env.Local) ?? Env.Local, "LocalLow") })
            if (SafeFs.IsInside(candidate, root.TrimEnd('\\'))) return true;
        return false;
    }

    static DateTime Cutoff(TimeSpan? minAge) => minAge is { } a ? DateTime.UtcNow - a : DateTime.MaxValue;

    /// <summary>
    /// What a volume's Recycle Bin holds, read straight from <c>$Recycle.Bin</c>. Used when the shell
    /// won't report it: <c>SHQueryRecycleBin</c> failing silently looks exactly like an empty bin, and
    /// telling the user "nothing to clean" when there is something is worse than a slow answer.
    /// Only the <c>$R</c> entries are payload; the <c>$I</c> files are metadata next to them.
    /// Whatever cannot be read (another user's bin without admin) is skipped, so the result is a floor.
    /// </summary>
    public static (long Size, int Items) MeasureRecycleBin(string volumeRoot)
    {
        long size = 0;
        int items = 0;
        try
        {
            var bin = Path.Combine(volumeRoot, "$Recycle.Bin");
            // Only this user's folder. Walking every SID folder makes the number depend on what the
            // token happens to be able to read that run, so the same bin can report differently twice
            // in a row, and it would count other people's trash as the user's own.
            if (System.Security.Principal.WindowsIdentity.GetCurrent().User is { } me)
                bin = Path.Combine(bin, me.Value);
            if (!Directory.Exists(bin)) return (0, 0);
            var e = new FileSystemEnumerable<(string Name, long Len)>(bin,
                (ref FileSystemEntry x) => (x.FileName.ToString(), x.Length), Deep())
            {
                ShouldIncludePredicate = (ref FileSystemEntry x) =>
                    !x.IsDirectory && x.FileName.StartsWith("$R", StringComparison.OrdinalIgnoreCase),
            };
            foreach (var (_, len) in e)
            {
                size += len;
                items++;
            }
        }
        catch { /* a bin we cannot read reports what we did read */ }
        return (size, items);
    }

    /// <summary>
    /// False when NTFS last-access updates are switched off, in which case a file's LastAccessTime is
    /// frozen and says nothing about whether the file is still being used. The registry value is
    /// <c>NtfsDisableLastAccessUpdate</c>: 0/1 = user managed (on/off), 2/3 = system managed (on/off),
    /// so the low bit is the "disabled" flag. Unknown or unreadable counts as enabled, which keeps the
    /// behaviour the scanner had before this check existed.
    /// </summary>
    public static bool LastAccessUpdatesEnabled { get; } = ReadLastAccessSetting();

    static bool ReadLastAccessSetting()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\FileSystem");
            return k?.GetValue("NtfsDisableLastAccessUpdate") is not int v || (v & 1) == 0;
        }
        catch { return true; }
    }

    public static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    public static (long Bytes, int Files) Measure(string path, TimeSpan? minAge, CancellationToken ct = default)
    {
        long bytes = 0;
        int files = 0;
        var cutoff = Cutoff(minAge);
        try
        {
            // Only count what really lives at this path: nothing reached through a junction or symlink.
            if (SafeFs.TrustedPath(path) is not { } root) return (0, 0);
            if (InsideRuntimeRoot(root)) return (0, 0);
            if (File.Exists(root))
            {
                var fi = new FileInfo(root);
                return fi.LastWriteTimeUtc <= cutoff ? (fi.Length, 1) : (0, 0);
            }
            if (!Directory.Exists(root)) return (0, 0);

            var e = new FileSystemEnumerable<(long Len, DateTime Mod)>(root,
                (ref FileSystemEntry x) => (x.Length, x.LastWriteTimeUtc.UtcDateTime), Deep())
            {
                ShouldIncludePredicate = (ref FileSystemEntry x) => !x.IsDirectory,
                ShouldRecursePredicate = (ref FileSystemEntry x) => !IsRuntimeCache(ref x),
            };
            foreach (var (len, mod) in e)
            {
                ct.ThrowIfCancellationRequested();
                if (mod <= cutoff) { bytes += len; files++; }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { /* keep whatever we counted */ }
        return (bytes, files);
    }

    /// <summary>
    /// Deletes a file, or the contents of a folder (the folder itself stays).
    /// Nothing is forced: a file Windows refuses to open for deletion (an exclusive lock, a permission
    /// problem) is skipped. A file another process merely has open is still removed from the directory,
    /// because the delete uses POSIX semantics - the space comes back once that process closes it.
    /// Nothing is reached through a junction or symlink, wherever it sits in the path, and every delete
    /// is checked against the file's real location.
    /// </summary>
    public static DeleteResult Delete(string path, TimeSpan? minAge, CancellationToken ct = default)
    {
        var cutoff = Cutoff(minAge);
        if (SafeFs.TrustedPath(path) is not { } root) return default;
        if (InsideRuntimeRoot(root)) return default;
        Guard(path);
        Guard(root);

        if (File.Exists(root))
        {
            var fi = new FileInfo(root);
            if (fi.LastWriteTimeUtc > cutoff) return default;
            long len = fi.Length;
            return SafeFs.Delete(root, root) ? new(len, 1, 0) : new(0, 0, 1);
        }

        if (!Directory.Exists(root)) return default;

        List<(string, long, DateTime)> files;
        try
        {
            files = new FileSystemEnumerable<(string, long, DateTime)>(root,
                (ref FileSystemEntry x) => (x.ToFullPath(), x.Length, x.LastWriteTimeUtc.UtcDateTime), Deep())
            {
                ShouldIncludePredicate = (ref FileSystemEntry x) => !x.IsDirectory,
                ShouldRecursePredicate = (ref FileSystemEntry x) => !IsRuntimeCache(ref x),
            }.ToList();
        }
        catch { return default; }

        long freed = 0;
        int ok = 0, failed = 0;
        foreach (var (p, len, mod) in files)
        {
            ct.ThrowIfCancellationRequested();
            if (mod > cutoff) continue;
            if (SafeFs.Delete(p, root)) { freed += len; ok++; }
            else failed++;
        }

        // Tidy up now-empty subfolders, deepest first. Never removes the root.
        try
        {
            var dirs = new FileSystemEnumerable<string>(root, (ref FileSystemEntry x) => x.ToFullPath(), Deep())
            {
                ShouldIncludePredicate = (ref FileSystemEntry x) => x.IsDirectory && !IsRuntimeCache(ref x),
                ShouldRecursePredicate = (ref FileSystemEntry x) => !IsRuntimeCache(ref x),
            }.ToList();
            foreach (var d in dirs.OrderByDescending(d => d.Count(ch => ch == '\\')))
            {
                SafeFs.Delete(d, root); // only succeeds if the folder is empty
            }
        }
        catch { }

        return new(freed, ok, failed);
    }

    /// <summary>Removes a folder once it's empty (after its contents were cleaned). Never removes protected folders.</summary>
    public static void RemoveIfEmpty(string path)
    {
        if (SafeFs.TrustedPath(path) is not { } real || !Directory.Exists(real)) return;
        try { Guard(real); } catch { return; }
        SafeFs.Delete(real, real); // only succeeds if the folder is empty
    }

    /// <summary>Sends a file, or a whole folder, to the Recycle Bin, with the same guards as <see cref="Delete"/>.</summary>
    public static DeleteResult Recycle(string path, TimeSpan? minAge)
    {
        if (SafeFs.TrustedPath(path) is not { } real) return default;
        if (Directory.Exists(real))
        {
            Guard(path);
            Guard(real);
            var (bytes, count) = Measure(real, null);
            return Native.SendToRecycleBin(real) && !Directory.Exists(real) ? new(bytes, count, 0) : new(0, 0, 1);
        }
        if (!File.Exists(real)) return default;
        Guard(path);
        Guard(real);
        var fi = new FileInfo(real);
        if (fi.LastWriteTimeUtc > Cutoff(minAge)) return default;
        long len = fi.Length;
        return Native.SendToRecycleBin(real) && !File.Exists(real) ? new(len, 1, 0) : new(0, 0, 1);
    }

    static readonly string[] Protected = new[]
    {
        Env.SystemRoot, Env.Windows, Path.Combine(Env.Windows, "System32"), Env.UserProfile,
        Path.GetDirectoryName(Env.UserProfile) ?? "", Env.ProgramFiles, Env.ProgramFilesX86,
        Env.ProgramData, Env.Local, Env.Roaming, Env.Downloads,
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
    }.Where(s => s.Length > 0).Select(Norm).ToArray();

    static string Norm(string p)
    {
        try { return Path.GetFullPath(p).TrimEnd('\\'); }
        catch { return p.TrimEnd('\\'); }
    }

    /// <summary>Last line of defence: never wipe a drive root or a top-level personal/system folder.</summary>
    static void Guard(string path)
    {
        var n = Norm(path);
        if (n.Length <= 3 || Protected.Any(p => string.Equals(p, n, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Refusing to clean a protected location: {path}");
    }
}
