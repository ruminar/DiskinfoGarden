using System.Text;

namespace DiskinfoGarden.Core.Models;

public readonly record struct FileEntry(
    string Name,
    long Size,
    DateTime LastWriteTimeUtc,
    FileAttributes Attributes);

public sealed class DirectoryNode
{
    public string Name { get; }
    public DirectoryNode? Parent { get; }
    public List<DirectoryNode> Subdirectories { get; } = [];
    public List<FileEntry>? DirectFiles { get; set; }

    public long DirectSize { get; set; }
    public long TotalSize { get; set; }
    public long DirectFileCount { get; set; }
    public long TotalFileCount { get; set; }
    public long SubdirectoryCount { get; set; }
    public DateTime LastWriteTimeUtc { get; set; }
    public bool FilesEvicted { get; set; }

    public DirectoryNode(string name, DirectoryNode? parent, DateTime lastWriteTimeUtc = default)
    {
        Name = name;
        Parent = parent;
        LastWriteTimeUtc = lastWriteTimeUtc;
    }

    public double ParentRatio =>
        Parent is null
            ? 1.0
            : Parent.TotalSize > 0
                ? Math.Clamp((double)TotalSize / Parent.TotalSize, 0.0, 1.0)
                : 0.0;

    public double GetTotalRatio(long rootTotalSize) =>
        rootTotalSize > 0 ? Math.Clamp((double)TotalSize / rootTotalSize, 0.0, 1.0) : 0.0;

    public string GetFullPath()
    {
        if (Parent is null)
        {
            return Name;
        }

        var segments = new Stack<string>();
        var current = this;
        while (current is not null)
        {
            segments.Push(current.Name);
            current = current.Parent;
        }

        var sb = new StringBuilder(128);
        bool first = true;
        while (segments.Count > 0)
        {
            var seg = segments.Pop();
            if (first)
            {
                sb.Append(seg);
                first = false;
            }
            else
            {
                if (sb.Length > 0 && sb[^1] != Path.DirectorySeparatorChar)
                {
                    sb.Append(Path.DirectorySeparatorChar);
                }
                sb.Append(seg);
            }
        }

        return sb.ToString();
    }
}
