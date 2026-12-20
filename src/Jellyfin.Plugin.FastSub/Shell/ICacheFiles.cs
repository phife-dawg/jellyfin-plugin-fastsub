using System.Collections.Generic;
using System.IO;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// Seam for the file operations the shell performs on the subtitle cache. File sizes and modification times come from
/// the server's <c>IFileSystem</c> instead, as in Jellyfin's own <c>SubtitleEncoder</c> ("the built-in").
/// </summary>
internal interface ICacheFiles
{
    /// <summary><c>File.Exists</c>.</summary>
    bool Exists(string path);

    /// <summary><c>File.ReadAllText(path)</c>.</summary>
    string ReadAllText(string path);

    /// <summary><c>File.WriteAllText(path, contents)</c>: UTF-8, no byte-order mark, no line ending added.</summary>
    void WriteAllText(string path, string contents);

    /// <summary>Renames, replacing an existing destination.</summary>
    void Move(string sourcePath, string destinationPath);

    /// <summary><c>File.Delete</c>.</summary>
    void Delete(string path);

    /// <summary><c>Directory.CreateDirectory</c>, as the built-in does before it starts ffmpeg.</summary>
    void CreateDirectory(string path);

    /// <summary>Files directly in <paramref name="directory"/> that match <paramref name="searchPattern"/>, materialised.</summary>
    IReadOnlyList<string> EnumerateFiles(string directory, string searchPattern);
}

/// <summary>
/// The production implementation: plain static <c>File</c> and <c>Directory</c> calls. Where the built-in does the same
/// thing, it uses the same calls.
/// </summary>
internal sealed class PhysicalCacheFiles : ICacheFiles
{
    public static readonly PhysicalCacheFiles Instance = new PhysicalCacheFiles();

    private PhysicalCacheFiles()
    {
    }

    public bool Exists(string path) => File.Exists(path);

    public string ReadAllText(string path) => File.ReadAllText(path);

    public void WriteAllText(string path, string contents) => File.WriteAllText(path, contents);

    public void Move(string sourcePath, string destinationPath) => File.Move(sourcePath, destinationPath, overwrite: true);

    public void Delete(string path) => File.Delete(path);

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public IReadOnlyList<string> EnumerateFiles(string directory, string searchPattern)
        => Directory.GetFiles(directory, searchPattern, SearchOption.TopDirectoryOnly);
}
