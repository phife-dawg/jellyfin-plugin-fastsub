// The temporary files of one run: create, write, flush, sync, close, rename, and the guarded clean-up.
//
// For every output the only paths touched are OutputPath + TempSuffix (create, write, delete, rename away) and, in
// Commit, OutputPath as a rename destination. No directory is created; no output path is ever read.
// During the run only the coordinator uses this object; after a successful outcome was handed out, only the caller
// that holds the outcome.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Jellyfin.Plugin.FastSub.Extraction.Writers;

internal sealed class OutputSet
{
    private sealed class Entry
    {
        public Entry(TrackOutput output, string tempPath)
        {
            Output = output;
            TempPath = tempPath;
        }

        public TrackOutput Output { get; }

        public string TempPath { get; }

        public Stream? Stream;
        public bool MayExist;     // Create was called for TempPath (whether or not it succeeded)
        public bool Renamed;
        public bool Deleted;
        public long Bytes;
        public long Blocks;
    }

    private readonly IOutputFiles _files;
    private readonly ExtractionRunState? _run;
    private readonly Entry[] _entries;
    private bool _committed;
    private bool _cleaned;

    public OutputSet(IOutputFiles files, IReadOnlyList<TrackOutput> outputs, string tempSuffix, ExtractionRunState? run)
    {
        _files = files;
        _run = run;
        _entries = new Entry[outputs.Count];
        for (int i = 0; i < _entries.Length; i++)
        {
            _entries[i] = new Entry(outputs[i], outputs[i].OutputPath + tempSuffix);
        }
    }

    public int Count => _entries.Length;

    public long TotalBytes { get; private set; }

    public long BytesOf(int index) => _entries[index].Bytes;

    /// <summary>
    /// Size of each file's write buffer: at most 128 KiB per output and 8 MiB in total for up to 1,024 outputs.
    /// </summary>
    public static int WriteBufferSize(int outputCount)
    {
        return Math.Clamp((8 << 20) / Math.Max(1, outputCount), 8 << 10, 128 << 10);
    }

    /// <summary>Creates (truncating) every temporary file, in request order. Throws OutputCreateFailed.</summary>
    public void CreateAll()
    {
        int bufferSize = WriteBufferSize(_entries.Length);
        for (int i = 0; i < _entries.Length; i++)
        {
            _run?.ThrowIfStopping();
            Entry e = _entries[i];
            e.MayExist = true;   // recorded before the call: a create that fails half-way may have left the file behind
            try
            {
                e.Stream = _files.Create(e.TempPath, bufferSize) ?? throw new IOException("the output seam returned no stream");
            }
            catch (Exception ex)
            {
                throw new ExtractionAbortException(
                    FallbackReason.OutputCreateFailed,
                    "cannot create the temporary file of output " + i.ToString(CultureInfo.InvariantCulture) + ": " + IO.ExceptionText.Describe(ex),
                    ex);
            }
        }
    }

    /// <summary>Appends to one temporary file. Throws OutputWriteFailed for anything the stream throws.</summary>
    public void Write(int index, ReadOnlySpan<byte> data)
    {
        _run?.ThrowIfStopping();
        Entry e = _entries[index];
        try
        {
            e.Stream!.Write(data);
        }
        catch (Exception ex)
        {
            throw WriteFailed(index, "write", ex);
        }

        e.Bytes += data.Length;
        TotalBytes += data.Length;
    }

    public void CountBlock(int index)
    {
        _entries[index].Blocks++;
    }

    /// <summary>
    /// Flushes, syncs to disk if asked to, and closes every temporary file. Every step is inside the try that maps to
    /// OutputWriteFailed, because a full disk often reports at close.
    /// </summary>
    public void FinishAll(bool syncToDisk)
    {
        for (int i = 0; i < _entries.Length; i++)
        {
            _run?.ThrowIfStopping();
            Entry e = _entries[i];
            Stream? stream = e.Stream;
            if (stream == null)
            {
                continue;
            }

            try
            {
                stream.Flush();
                if (syncToDisk)
                {
                    _files.FlushToDisk(stream);
                }

                stream.Dispose();
            }
            catch (Exception ex)
            {
                throw WriteFailed(i, "flush, sync or close", ex);
            }

            e.Stream = null;
        }
    }

    private static ExtractionAbortException WriteFailed(int index, string step, Exception ex)
    {
        return new ExtractionAbortException(
            FallbackReason.OutputWriteFailed,
            step + " failed for the temporary file of output " + index.ToString(CultureInfo.InvariantCulture) + ": " + IO.ExceptionText.Describe(ex),
            ex);
    }

    public ExtractedOutput[] Describe(Func<int, long> blocksOfOutput)
    {
        var result = new ExtractedOutput[_entries.Length];
        for (int i = 0; i < result.Length; i++)
        {
            Entry e = _entries[i];
            result[i] = new ExtractedOutput(e.Output.TrackIndex, e.Output.Kind, e.Output.OutputPath, e.TempPath, e.Bytes, blocksOfOutput(i));
        }

        return result;
    }

    /// <summary>
    /// Renames every temporary file onto its OutputPath, in request order (IExtractionOutcome.Commit). The first rename
    /// that fails throws; files renamed before it stay renamed, the others keep their temporary files until CleanUp.
    /// </summary>
    public void Commit()
    {
        if (_committed || _cleaned)
        {
            throw new InvalidOperationException("Commit was already called, or the outcome was disposed.");
        }

        _committed = true;
        for (int i = 0; i < _entries.Length; i++)
        {
            Entry e = _entries[i];
            try
            {
                _files.Move(e.TempPath, e.Output.OutputPath);
            }
            catch (Exception ex) when (ex is not IOException && ex is not UnauthorizedAccessException)
            {
                // IExtractionOutcome.Commit documents two exception types. Whatever else the move throws is reported as
                // one of them, so that the caller's handler for a failed rename sees it.
                throw new IOException("rename of output " + i.ToString(CultureInfo.InvariantCulture) + " failed: " + IO.ExceptionText.Describe(ex), ex);
            }

            e.Renamed = true;
        }
    }

    /// <summary>
    /// Closes every stream that is still open and deletes every temporary file that was not renamed. Cannot throw:
    /// each step has its own guard, because a stream whose Flush failed throws again from Dispose. A delete that
    /// fails is retried once and then ignored. Returns the number of files that could not be deleted. Idempotent.
    /// </summary>
    public int CleanUp()
    {
        int undeleted = 0;
        try
        {
            _cleaned = true;
            foreach (Entry e in _entries)
            {
                Stream? stream = e.Stream;
                e.Stream = null;
                if (stream != null)
                {
                    try
                    {
                        stream.Dispose();
                    }
                    catch (Exception)
                    {
                        // Expected after a failed write or flush; the file is deleted next.
                    }
                }

                if (!e.MayExist || e.Renamed || e.Deleted)
                {
                    continue;
                }

                bool deleted = false;
                for (int attempt = 0; attempt < 2 && !deleted; attempt++)
                {
                    try
                    {
                        _files.Delete(e.TempPath);
                        deleted = true;
                    }
                    catch (Exception)
                    {
                    }
                }

                if (deleted)
                {
                    e.Deleted = true;
                }
                else
                {
                    undeleted++;
                }
            }
        }
        catch (Exception)
        {
            // Nothing above can throw outside its own guard; this is the guarantee of last resort.
        }

        return undeleted;
    }
}
