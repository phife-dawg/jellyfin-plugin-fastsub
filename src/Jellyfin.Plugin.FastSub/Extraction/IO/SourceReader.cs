// ReadFully: the only caller of ISourceFile.Read.
//
// What it guarantees to the ISourceFile:
//   - the offset is never negative and never beyond the length the file had when it was opened;
//   - no read reaches past that length (the request is cut to what the file holds), so a read "at or past the end"
//     is not issued at all;
//   - every exception the ISourceFile throws, whatever its type, becomes SourceReadFailed on the calling thread.
// Thread-safe: reader threads and the coordinator share one instance; the counters are interlocked.

using System;
using System.Globalization;
using System.Threading;
using Jellyfin.Plugin.FastSub.Extraction.Ebml;

namespace Jellyfin.Plugin.FastSub.Extraction.IO;

internal sealed class SourceReader
{
    private readonly ISourceFile _file;
    private readonly ExtractionRunState? _run;
    private long _readCalls;
    private long _bytesRead;

    public SourceReader(ISourceFile file, long lengthAtOpen, ExtractionRunState? run)
    {
        _file = file;
        Length = lengthAtOpen;
        _run = run;
    }

    /// <summary>Length of the file when it was opened. Every offset is validated against it.</summary>
    public long Length { get; }

    public long ReadCalls => Interlocked.Read(ref _readCalls);

    public long BytesRead => Interlocked.Read(ref _bytesRead);

    /// <summary>For long loops over an element that was read whole: lets the run stop between two steps.</summary>
    public void ThrowIfStopping()
    {
        _run?.ThrowIfStopping();
    }

    /// <summary>
    /// Reads buffer.Length bytes at offset, or fewer if the file ends first. Returns the count.
    /// Throws ExtractionAbortException: FileTruncated for an offset below 0 or beyond the file, SourceReadFailed for
    /// anything the ISourceFile throws. Throws RunStoppedException if the run was stopped before the read was issued.
    /// </summary>
    public int ReadFully(Span<byte> buffer, long offset)
    {
        if (offset < 0 || offset > Length)
        {
            throw new ExtractionAbortException(
                FallbackReason.FileTruncated,
                "offset " + offset.ToString(CultureInfo.InvariantCulture) + " lies outside the file (" + Length.ToString(CultureInfo.InvariantCulture) + " bytes)");
        }

        int want = (int)Math.Min(buffer.Length, Length - offset);
        int total = 0;
        while (total < want)
        {
            _run?.ThrowIfStopping();
            int n;
            Interlocked.Increment(ref _readCalls);
            try
            {
                n = _file.Read(buffer.Slice(total, want - total), offset + total);
            }
            catch (Exception e)
            {
                throw new ExtractionAbortException(
                    FallbackReason.SourceReadFailed,
                    "read of " + (want - total).ToString(CultureInfo.InvariantCulture) + " bytes at " + (offset + total).ToString(CultureInfo.InvariantCulture) + " failed: " + ExceptionText.Describe(e),
                    e);
            }

            if (n <= 0)
            {
                break;   // the file has become shorter than it was at open: a short read, as at its end
            }

            if (n > want - total)
            {
                throw new ExtractionAbortException(FallbackReason.SourceReadFailed, "the source returned more bytes than were asked for");
            }

            total += n;
            Interlocked.Add(ref _bytesRead, n);
        }

        return total;
    }

    /// <summary>
    /// The ID, size and data offset of the element at an offset, from one 16-byte read.
    /// Returns false for malformed EBML (including a header cut short by the end of the file).
    /// The data offset is formed without overflow.
    /// </summary>
    public bool TryReadElementHeader(long offset, out uint id, out long size, out long dataOffset)
    {
        Span<byte> header = stackalloc byte[16];
        int n = ReadFully(header, offset);
        ReadOnlySpan<byte> h = header.Slice(0, n);
        id = 0;
        size = 0;
        dataOffset = 0;
        if (!EbmlReader.TryReadId(h, 0, out id, out int n1) || !EbmlReader.TryReadSize(h, n1, out size, out int n2))
        {
            return false;
        }

        dataOffset = offset + n1 + n2;   // offset <= Length and n1 + n2 <= 12: cannot overflow for any real file length
        return dataOffset >= offset;
    }
}

/// <summary>Turns an exception into a short text for IExtractionOutcome.Detail. Cannot throw.</summary>
internal static class ExceptionText
{
    public static string Describe(Exception? exception)
    {
        if (exception == null)
        {
            return string.Empty;
        }

        try
        {
            string message = exception.Message ?? string.Empty;
            if (message.Length > 160)
            {
                message = message.Substring(0, 160);
            }

            return exception.GetType().Name + ": " + message;
        }
        catch (Exception)
        {
            return "an exception whose text could not be read";
        }
    }
}
