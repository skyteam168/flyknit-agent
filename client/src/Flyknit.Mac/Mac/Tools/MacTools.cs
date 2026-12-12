using Flyknit.Core.Tools;

namespace Flyknit.Client.Tools;

/// <summary>Mac 版删除进废纸篓：用 Core 的 ShellRecycleBin（Mac 上走 NSFileManager trashItemAtURL）。</summary>
public sealed class RecycleBinDeleter : IFileDeleter
{
    private readonly ShellRecycleBin _trash = new();

    public void Delete(string path) => _trash.Delete(path);
}
