// The only place where the extractor creates, renames or deletes output files.

using System;
using System.IO;

namespace Jellyfin.Plugin.FastSub.Extraction.IO;

internal sealed class PhysicalOutputFiles : IOutputFiles
{
    public static PhysicalOutputFiles Instance { get; } = new PhysicalOutputFiles();

    public Stream Create(string path, int bufferSize)
    {
        return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, FileOptions.None);
    }

    public void FlushToDisk(Stream stream)
    {
        if (stream is FileStream file)
        {
            file.Flush(flushToDisk: true);
        }
        else
        {
            stream.Flush();
        }
    }

    public void Move(string sourcePath, string destinationPath)
    {
        File.Move(sourcePath, destinationPath, overwrite: true);
    }

    public void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
            // File.Delete is silent for a missing file but not for a missing directory.
        }
    }
}
