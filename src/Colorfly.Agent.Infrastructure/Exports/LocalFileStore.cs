using System.Security.Cryptography;
using Colorfly.Agent.Core.Exports;
using Microsoft.Extensions.Options;

namespace Colorfly.Agent.Infrastructure.Exports;

/// <summary>Files on the volume of this host, one folder per tenant (BR-EXP-E09-40, 43).</summary>
internal sealed class LocalFileStore(IOptions<FileOptions> options) : IFileStore
{
    private const string Unfinished = ".tmp";
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly FileOptions options = options.Value;
    private readonly string root = Path.GetFullPath(options.Value.Root);

    public async Task<StoredBytes> PutAsync(string reference, Func<Stream, CancellationToken, Task> write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);
        var target = PathOf(reference);
        var unfinished = Path.ChangeExtension(target, Unfinished);
        CreateFolder(Path.GetDirectoryName(target)!);
        try
        {
            long size;
            byte[] hash;
            await using (var file = new FileStream(unfinished, Settings()))
            {
                await using (var limited = new LimitedStream(file, options.MaxBytes, ct))
                {
                    await write(limited, ct);
                }

                await file.FlushAsync(ct);
                file.Flush(flushToDisk: true);
                (size, file.Position) = (file.Length, 0);
                hash = await SHA256.HashDataAsync(file, ct);
            }

            File.Move(unfinished, target);
            return new(size, hash);
        }
        catch
        {
            File.Delete(unfinished);
            throw;
        }
    }

    public Stream? Open(string reference)
    {
        try
        {
            return new FileStream(PathOf(reference), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65_536, useAsync: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public void Delete(string reference)
    {
        var path = PathOf(reference);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public bool HasRoom()
    {
        CreateFolder(root);
        return new DriveInfo(root).AvailableFreeSpace >= options.MinFreeBytes;
    }

    public int DeleteLeftovers(DateTimeOffset before)
    {
        if (!Directory.Exists(root))
        {
            return 0;
        }

        var old = Directory.EnumerateFiles(root, "*" + Unfinished, SearchOption.AllDirectories)
            .Where(path => File.GetLastWriteTimeUtc(path) < before.UtcDateTime).ToList();
        old.ForEach(File.Delete);
        return old.Count;
    }

    private static FileStreamOptions Settings()
    {
        var settings = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, Options = FileOptionsOf };
        if (!OperatingSystem.IsWindows())
        {
            settings.UnixCreateMode = Private;
        }

        return settings;
    }

    private const System.IO.FileOptions FileOptionsOf = System.IO.FileOptions.Asynchronous;

    private static void CreateFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            // The mode of Directory.CreateDirectory is for the last folder only: the ones above it would be open to all.
            var missing = new Stack<string>();
            for (var folder = path; !Directory.Exists(folder); folder = Path.GetDirectoryName(folder)!)
            {
                missing.Push(folder);
            }

            while (missing.TryPop(out var folder))
            {
                Directory.CreateDirectory(folder, Private | UnixFileMode.UserExecute);
            }
        }
    }

    /// <summary>References are written by this program; a path that leaves the folder is a defect.</summary>
    private string PathOf(string reference)
    {
        var path = Path.GetFullPath(Path.Combine(root, reference));
        return path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? path
            : throw new InvalidOperationException("The file is outside of Files:Root.");
    }

    /// <summary>Stops a library that writes on without asking for the token, and a file that grows too large.</summary>
    private sealed class LimitedStream(FileStream inner, long maxBytes, CancellationToken ct) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => inner.SetLength(value);

        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            inner.Write(buffer, offset, count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Check(buffer.Length);
            return inner.WriteAsync(buffer, ct);
        }

        private void Check(int count)
        {
            ct.ThrowIfCancellationRequested();
            if (inner.Position + count > maxBytes)
            {
                throw new FileTooLargeException();
            }
        }
    }
}
