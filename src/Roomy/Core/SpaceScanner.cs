using System.IO.Enumeration;

namespace Roomy.Core;

[Flags]
public enum ScanIssue { None = 0, AccessDenied = 1, ReadError = 2 }

public sealed class SpaceNode
{
    public required string Name { get; set; }
    public required string FullPath { get; init; }
    public SpaceNode? Parent { get; init; }
    public long FileBytes { get; set; }
    public int FileCount { get; set; }
    public ScanIssue Issues { get; internal set; }
    public long Size { get; set; }
    public List<SpaceNode> Children { get; set; } = [];
}

public sealed record BigFile(string FullPath, long Size);

/// <summary>Walks a whole drive and builds a folder-size tree. Read-only.</summary>
public sealed class SpaceScanner
{
    const int BigCount = 40;

    long _files, _bytes, _bigFloor = 50L * 1024 * 1024;
    readonly object _gate = new();
    readonly List<BigFile> _big = [];

    public long Files => Interlocked.Read(ref _files);
    public long Bytes => Interlocked.Read(ref _bytes);

    public IReadOnlyList<BigFile> BigFiles
    {
        get { lock (_gate) return _big.OrderByDescending(b => b.Size).Take(BigCount).ToList(); }
    }

    static readonly EnumerationOptions Flat = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    readonly Func<string, IEnumerable<(string Name, bool Dir, long Len)>> _entries;

    public SpaceScanner() : this(Enumerate) { }

    internal SpaceScanner(Func<string, IEnumerable<(string Name, bool Dir, long Len)>> entries) => _entries = entries;

    static IEnumerable<(string Name, bool Dir, long Len)> Enumerate(string path) =>
        new FileSystemEnumerable<(string, bool, long)>(path,
            (ref FileSystemEntry x) => (x.FileName.ToString(), x.IsDirectory, x.IsDirectory || (x.Attributes & FileOps.CloudOnly) != 0 ? 0 : x.Length), Flat);

    public SpaceNode Scan(string root, CancellationToken ct = default)
    {
        var node = new SpaceNode { Name = root, FullPath = root };
        ScanNode(node, 0, ct);
        return node;
    }

    void ScanNode(SpaceNode node, int depth, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dirs = new List<SpaceNode>();
        long fileBytes = 0;
        int fileCount = 0;
        try
        {
            foreach (var (name, dir, len) in _entries(node.FullPath))
            {
                if (dir)
                {
                    dirs.Add(new SpaceNode { Name = name, FullPath = Path.Combine(node.FullPath, name), Parent = node });
                }
                else
                {
                    fileBytes += len;
                    fileCount++;
                    if (len > Interlocked.Read(ref _bigFloor)) Track(Path.Combine(node.FullPath, name), len);
                }
            }
        }
        // A folder that can't be read is skipped. If it's the drive itself (unplugged, say), the scan has
        // failed, and the caller needs to know instead of showing an empty map.
        catch (Exception ex) when (depth > 0 && ex is (UnauthorizedAccessException or IOException or System.Security.SecurityException))
        {
            node.Issues = ex is IOException ? ScanIssue.ReadError : ScanIssue.AccessDenied;
        }

        node.FileBytes = fileBytes;
        node.FileCount = fileCount;
        Interlocked.Add(ref _files, fileCount);
        Interlocked.Add(ref _bytes, fileBytes);

        if (depth < 3 && dirs.Count > 1)
            Parallel.ForEach(dirs, new ParallelOptions { CancellationToken = ct }, d => ScanNode(d, depth + 1, ct));
        else
            foreach (var d in dirs) ScanNode(d, depth + 1, ct);

        dirs.Sort((a, b) => b.Size.CompareTo(a.Size));
        node.Children = dirs;
        node.Size = fileBytes;
        foreach (var child in dirs)
        {
            node.Size = checked(node.Size + child.Size);
            node.Issues |= child.Issues;
        }
    }

    void Track(string path, long len)
    {
        lock (_gate)
        {
            _big.Add(new BigFile(path, len));
            if (_big.Count > BigCount * 2)
            {
                _big.Sort((a, b) => b.Size.CompareTo(a.Size));
                _big.RemoveRange(BigCount, _big.Count - BigCount);
                Interlocked.Exchange(ref _bigFloor, _big[^1].Size);
            }
        }
    }
}
