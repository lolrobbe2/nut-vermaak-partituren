
using Google.Apis.Auth.OAuth2.Responses;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace nut_vermaak_partituren.FileSystem;

/// <summary>
/// A buffered stream backed by an IFileSystem implementation.
///
/// Changes are uploaded when FlushAsync or DisposeAsync is called.
/// The stream uses a MemoryStream internally, so the entire file
/// is kept in memory while it is open.
/// </summary>
public sealed class FileSystemStream : Stream
{
    private readonly MemoryStream _buffer;
    private readonly FileAccess _access;
    private readonly Func<Stream, CancellationToken, Task<FileSystemEntry>>? _save;
    private readonly bool _appendOnly;

    private bool _dirty;
    private bool _disposed;

    private FileSystemStream(
        MemoryStream buffer,
        FileAccess access,
        FileSystemEntry? entry,
        Func<Stream, CancellationToken, Task<FileSystemEntry>>? save,
        bool dirty,
        bool appendOnly)
    {
        _buffer = buffer;
        _access = access;
        Entry = entry;
        _save = save;
        _dirty = dirty;
        _appendOnly = appendOnly;
    }

    /// <summary>
    /// The latest metadata returned by the filesystem after uploading.
    /// Null until a newly created file has been uploaded.
    /// </summary>
    public FileSystemEntry? Entry { get; private set; }

    public override bool CanRead =>
        !_disposed &&
        (_access == FileAccess.Read || _access == FileAccess.ReadWrite);

    public override bool CanSeek => !_disposed;

    public override bool CanWrite =>
        !_disposed &&
        (_access == FileAccess.Write || _access == FileAccess.ReadWrite);

    public override long Length
    {
        get
        {
            ThrowIfDisposed();
            return _buffer.Length;
        }
    }

    public override long Position
    {
        get
        {
            ThrowIfDisposed();
            return _buffer.Position;
        }
        set
        {
            ThrowIfDisposed();
            EnsureCanSeekTo(value);
            _buffer.Position = value;
        }
    }

    /// <summary>
    /// Opens a file by name in the specified parent folder.
    ///
    /// Existing files are resolved using an exact name match.
    /// </summary>
    public static async Task<FileSystemStream> OpenAsync(
        IFileSystem fileSystem,
        string name,
        FileMode mode,
        string? contentType = null,
        string? parentFolderId = null,
        FileAccess access = FileAccess.ReadWrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        IReadOnlyList<FileSystemEntry> entries =
            await fileSystem.ListAsync(
                parentFolderId,
                cancellationToken).ConfigureAwait(false);

        FileSystemEntry? existingFile = null;

        foreach (FileSystemEntry entry in entries)
        {
            if (entry.IsFolder ||
                !string.Equals(
                    entry.Name,
                    name,
                    StringComparison.Ordinal))
            {
                continue;
            }

            if (existingFile != null)
            {
                throw new IOException(
                    $"Multiple files named '{name}' exist in this folder. " +
                    "Open a specific FileSystemEntry instead.");
            }

            existingFile = entry;
        }

        return await OpenCoreAsync(
            fileSystem,
            name,
            contentType,
            existingFile,
            mode,
            access,
            parentFolderId,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a specific existing file using its FileSystemEntry.
    /// Useful when multiple files have the same name.
    /// </summary>
    public static Task<FileSystemStream> OpenAsync(
        IFileSystem fileSystem,
        FileSystemEntry entry,
        FileAccess access = FileAccess.ReadWrite,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        ArgumentNullException.ThrowIfNull(entry);

        return OpenCoreAsync(
            fileSystem,
            entry.Name,
            entry.MimeType,
            entry,
            FileMode.Open,
            access,
            null,
            cancellationToken);
    }

    private static async Task<FileSystemStream> OpenCoreAsync(
        IFileSystem fileSystem,
        string name,
        string? contentType,
        FileSystemEntry? existingFile,
        FileMode mode,
        FileAccess access,
        string? parentFolderId,
        CancellationToken cancellationToken)
    {
        bool canRead =
            access == FileAccess.Read ||
            access == FileAccess.ReadWrite;

        bool canWrite =
            access == FileAccess.Write ||
            access == FileAccess.ReadWrite;

        if (!canRead && !canWrite)
        {
            throw new ArgumentOutOfRangeException(nameof(access));
        }

        if (existingFile?.IsFolder == true)
        {
            throw new IOException("Cannot open a folder as a file.");
        }

        switch (mode)
        {
            case FileMode.Create:
            case FileMode.CreateNew:
            case FileMode.Open:
            case FileMode.OpenOrCreate:
            case FileMode.Truncate:
            case FileMode.Append:
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(mode));
        }

        if (mode == FileMode.CreateNew && existingFile != null)
        {
            throw new IOException($"File '{name}' already exists.");
        }

        if ((mode == FileMode.Open || mode == FileMode.Truncate) &&
            existingFile == null)
        {
            throw new FileNotFoundException(
                $"File '{name}' was not found.");
        }

        if (mode == FileMode.Append && access != FileAccess.Write)
        {
            throw new ArgumentException(
                "Append mode requires FileAccess.Write.");
        }

        if (!canWrite &&
            mode != FileMode.Open &&
            !(mode == FileMode.OpenOrCreate && existingFile != null))
        {
            throw new ArgumentException(
                "This file mode requires write access.");
        }

        string resolvedContentType =
            contentType ?? existingFile?.MimeType ?? string.Empty;

        if (canWrite &&
            string.IsNullOrWhiteSpace(resolvedContentType))
        {
            throw new ArgumentException(
                "A content type is required when creating a file.",
                nameof(contentType));
        }

        MemoryStream buffer = new();

        try
        {
            bool shouldDownload =
                existingFile != null &&
                mode != FileMode.Create &&
                mode != FileMode.Truncate &&
                mode != FileMode.CreateNew;

            if (shouldDownload)
            {
                await fileSystem.DownloadAsync(
                    existingFile!.Id,
                    buffer,
                    cancellationToken).ConfigureAwait(false);
            }

            buffer.Position = mode == FileMode.Append
                ? buffer.Length
                : 0;

            bool dirty =
                canWrite &&
                (
                    mode == FileMode.Create ||
                    mode == FileMode.CreateNew ||
                    mode == FileMode.Truncate ||
                    existingFile == null
                );

            FileSystemEntry? currentEntry = existingFile;

            Func<Stream, CancellationToken, Task<FileSystemEntry>>? save =
                null;

            if (canWrite)
            {
                save = async (
                    Stream content,
                    CancellationToken token) =>
                {
                    FileSystemEntry savedEntry;

                    if (currentEntry == null)
                    {
                        savedEntry = await fileSystem.UploadAsync(
                            name,
                            resolvedContentType,
                            content,
                            parentFolderId,
                            token).ConfigureAwait(false);
                    }
                    else
                    {
                        savedEntry = await fileSystem.UpdateAsync(
                            currentEntry.Id,
                            resolvedContentType,
                            content,
                            token).ConfigureAwait(false);
                    }

                    currentEntry = savedEntry;

                    return savedEntry;
                };
            }

            return new FileSystemStream(
                buffer,
                access,
                currentEntry,
                save,
                dirty,
                mode == FileMode.Append);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Uploads pending changes to the underlying filesystem.
    /// Prefer FlushAsync to avoid blocking the calling thread.
    /// </summary>
    public override void Flush()
    {
        ThrowIfDisposed();

        FlushAsync(CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }

    public override async Task FlushAsync(
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        cancellationToken.ThrowIfCancellationRequested();

        if (!_dirty)
        {
            return;
        }

        if (_save == null)
        {
            throw new InvalidOperationException(
                "This stream cannot save changes.");
        }

        long originalPosition = _buffer.Position;

        try
        {
            // Google Drive uploads need to read from the beginning.
            _buffer.Position = 0;

            FileSystemEntry savedEntry =
                await _save(
                    _buffer,
                    cancellationToken).ConfigureAwait(false);

            Entry = savedEntry;
            _dirty = false;
        }
        finally
        {
            // Preserve the caller's current stream position.
            _buffer.Position = originalPosition;
        }
    }

    public override int Read(
        byte[] buffer,
        int offset,
        int count)
    {
        EnsureCanRead();
        return _buffer.Read(buffer, offset, count);
    }

    public override int Read(Span<byte> buffer)
    {
        EnsureCanRead();
        return _buffer.Read(buffer);
    }

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        EnsureCanRead();
        return _buffer.ReadAsync(buffer, cancellationToken);
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        EnsureCanRead();

        return _buffer.ReadAsync(
            buffer,
            offset,
            count,
            cancellationToken);
    }

    public override void Write(
        byte[] buffer,
        int offset,
        int count)
    {
        EnsureCanWrite();

        _buffer.Write(buffer, offset, count);
        _dirty = true;
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureCanWrite();

        _buffer.Write(buffer);
        _dirty = true;
    }

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        EnsureCanWrite();

        await _buffer.WriteAsync(
            buffer,
            cancellationToken).ConfigureAwait(false);

        _dirty = true;
    }

    public override async Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        EnsureCanWrite();

        await _buffer.WriteAsync(
            buffer,
            offset,
            count,
            cancellationToken).ConfigureAwait(false);

        _dirty = true;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();

        long originalPosition = _buffer.Position;
        long newPosition = _buffer.Seek(offset, origin);

        if (_appendOnly && newPosition < _buffer.Length)
        {
            _buffer.Position = originalPosition;

            throw new IOException(
                "Cannot seek before the end of a file opened in append mode.");
        }

        return newPosition;
    }

    public override void SetLength(long value)
    {
        EnsureCanWrite();

        if (_appendOnly && value != _buffer.Length)
        {
            throw new IOException(
                "Cannot change the length of a file opened in append mode.");
        }

        _buffer.SetLength(value);
        _dirty = true;
    }

    private void EnsureCanSeekTo(long position)
    {
        if (_appendOnly && position < _buffer.Length)
        {
            throw new IOException(
                "Cannot seek before the end of a file opened in append mode.");
        }
    }

    private void EnsureCanRead()
    {
        ThrowIfDisposed();

        if (!CanRead)
        {
            throw new NotSupportedException(
                "This stream does not support reading.");
        }
    }

    private void EnsureCanWrite()
    {
        ThrowIfDisposed();

        if (!CanWrite)
        {
            throw new NotSupportedException(
                "This stream does not support writing.");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing && !_disposed)
            {
                try
                {
                    Flush();
                }
                finally
                {
                    _buffer.Dispose();
                    _disposed = true;
                }
            }
        }
        finally
        {
            base.Dispose(disposing);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (!_disposed)
            {
                try
                {
                    await FlushAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch(TokenResponseException)
                {

                }
                finally
                {
                    _buffer.Dispose();
                    _disposed = true;
                }
            }
        }
        finally
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
