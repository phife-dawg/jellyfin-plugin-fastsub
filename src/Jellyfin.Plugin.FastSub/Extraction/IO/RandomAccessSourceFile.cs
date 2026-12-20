// The only place that opens the media file. Read-only, shared, synchronous, positional.

using System;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace Jellyfin.Plugin.FastSub.Extraction.IO;

internal sealed class RandomAccessSourceFileFactory : ISourceFileFactory
{
    public static RandomAccessSourceFileFactory Instance { get; } = new RandomAccessSourceFileFactory();

    public ISourceFile Open(string path)
    {
        // FileOptions.RandomAccess (POSIX_FADV_RANDOM on Linux) stops the kernel reading ahead after each scattered
        // read. No FileOptions.Asynchronous: reads are blocking preads on threads the extractor owns. Sharing is the
        // least exclusive there is; the file is never written.
        SafeFileHandle handle = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.RandomAccess);
        return new RandomAccessSourceFile(handle);
    }
}

internal sealed class RandomAccessSourceFile : ISourceFile
{
    private readonly SafeFileHandle _handle;

    public RandomAccessSourceFile(SafeFileHandle handle)
    {
        _handle = handle;
    }

    public SourceStamp GetStamp()
    {
        return new SourceStamp(RandomAccess.GetLength(_handle), File.GetLastWriteTimeUtc(_handle).Ticks);
    }

    public int Read(Span<byte> buffer, long fileOffset)
    {
        return RandomAccess.Read(_handle, buffer, fileOffset);
    }

    public void Dispose()
    {
        _handle.Dispose();
    }
}
