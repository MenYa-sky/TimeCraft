using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace TimeCraft;

internal sealed record ProjectRevision(string Id, DateTimeOffset Created, string Label, int Bytes, string Sha256);

internal sealed class ProjectVault : IDisposable
{
    const string IdentityName = "timecraft.project";
    const string LockName = ".timecraft.lock";
    const string SessionName = "session.state";
    const string RevisionExtension = ".tcrev";
    const int MaxBytes = 512 * 1024 * 1024;
    const int MaxLabelLength = 256;
    const int MaxMetadataLength = 8192;
    const int SequenceDigits = 19;
    const int MagicLength = 8;
    const int DigestLength = 32;
    const int HeaderLength = MagicLength + sizeof(int) + sizeof(long) + DigestLength;
    static ReadOnlySpan<byte> IdentityMagic => "TCVAULT1"u8;
    static ReadOnlySpan<byte> RevisionMagic => "TCREV001"u8;
    static readonly JsonSerializerOptions Json = new() { RespectRequiredConstructorParameters = true };

    readonly object gate = new();
    readonly FileStream projectLock;
    readonly Guid identity;
    bool disposed;

    ProjectVault(string folder, Guid identity, FileStream projectLock, bool interrupted)
    {
        Folder = folder;
        this.identity = identity;
        this.projectLock = projectLock;
        Interrupted = interrupted;
    }

    internal uint InspectionCursor;
    internal readonly Dictionary<string,(string Hash, DateTime Modified)> VerifiedBackup = new(StringComparer.OrdinalIgnoreCase);
    public Guid Identity => identity;
    public string Folder { get; }
    public bool Interrupted { get; }
    public bool SkippedCorrupt { get; private set; }

    public static ProjectVault Create(string parent, string? folderName = null)
    {
        parent = Path.GetFullPath(parent);
        CheckFolder(parent);
        var identity = Guid.NewGuid();
        if (folderName != null && (folderName.Length == 0 || folderName != Path.GetFileName(folderName) ||
            folderName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || folderName.TrimEnd(' ', '.') != folderName))
            throw new InvalidDataException("无效的工程文件夹名称");
        string folder = Path.Combine(parent, folderName ?? $"TimeCraft-Project-{DateTime.Now:yyyyMMdd_HHmmss}-{identity:N}");
        if (TryGetAttributes(folder, out _))
            throw new IOException("新工程目录已存在");
        Directory.CreateDirectory(folder);
        CheckFolder(folder);

        var projectLock = CreateFile(Path.Combine(folder, LockName));
        try
        {
            using (var state = CreateFile(Path.Combine(folder, SessionName)))
            {
                state.Write("closed\n"u8);
                state.Flush(true);
            }

            // The identity is written last so an incomplete creation cannot be opened as a project.
            Span<byte> marker = stackalloc byte[MagicLength + 16];
            IdentityMagic.CopyTo(marker);
            identity.TryWriteBytes(marker[MagicLength..]);
            using (var file = CreateFile(Path.Combine(folder, IdentityName)))
            {
                file.Write(marker);
                file.Flush(true);
            }
            return new ProjectVault(folder, identity, projectLock, false);
        }
        catch
        {
            projectLock.Dispose();
            throw;
        }
    }

    public static ProjectVault Open(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        Guid identity = ReadIdentity(folder);
        string lockPath = Path.Combine(folder, LockName);
        CheckFile(lockPath);
        var projectLock = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None);
        try
        {
            if (ReadIdentity(folder) != identity)
                throw new InvalidDataException("工程目录已变更");
            return new ProjectVault(folder, identity, projectLock, WasInterrupted(folder));
        }
        catch
        {
            projectLock.Dispose();
            throw;
        }
    }

    public void BeginSession() => SetSessionState("open\n"u8);

    public void Complete() => SetSessionState("closed\n"u8);

    void SetSessionState(ReadOnlySpan<byte> state)
    {
        lock (gate)
        {
            CheckIdentity();
            string target = Path.Combine(Folder, SessionName);
            if (TryGetAttributes(target, out var attributes))
                CheckFile(attributes);
            string temporary = TemporaryPath();
            using (var file = CreateFile(temporary))
            {
                file.Write(state);
                file.Flush(true);
            }
            File.Move(temporary, target, true);
        }
    }

    public ProjectRevision[] History() => History(false);
    public ProjectRevision[] History(bool strict)
    {
        lock (gate)
        {
            CheckIdentity();
            var revisions = new List<ProjectRevision>();
            foreach (var path in VersionFiles())
            {
                try
                {
                    using var file = OpenFile(path);
                    revisions.Add(ReadHeader(file));
                }
                catch (Exception error) when (UnreadableVersion(error))
                {
                    if (strict) throw;
                    // A broken header cannot supply a version label or time.
                }
            }
            return revisions.ToArray();
        }
    }

    public ProjectRevision Save(byte[] data, string label, bool force)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(label);
        if (data.Length > MaxBytes)
            throw new InvalidDataException("工程数据超过 512 MiB");
        if (label.Length > MaxLabelLength)
            throw new ArgumentException("工程版本名称过长", nameof(label));

        lock (gate)
        {
            CheckIdentity();
            string[] files = VersionFiles();
            string digest = Convert.ToHexString(SHA256.HashData(data));
            if (!force && files.Length != 0)
            {
                try
                {
                    using var file = OpenFile(files[0]);
                    var latest = ReadHeader(file);
                    if (latest.Bytes == data.Length && latest.Sha256 == digest)
                    {
                        ReadPayload(file, latest, null);
                        return latest;
                    }
                }
                catch (Exception error) when (UnreadableVersion(error))
                {
                    // Save a fresh version when the most recent one cannot be verified.
                }
            }

            ProjectSpace.Require(Folder, data.LongLength + 1024 * 1024);
            long sequence = files.Length == 0 ? 0 : ParseSequence(Path.GetFileNameWithoutExtension(files[0]));
            string id = checked(sequence + 1).ToString("D19", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
            var revision = new ProjectRevision(id, DateTimeOffset.UtcNow, label, data.Length, digest);
            string temporary = TemporaryPath();
            using (var file = CreateFile(temporary))
            {
                byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(revision, Json);
                file.Position = HeaderLength;
                file.Write(metadata);
                using (var gzip = new GZipStream(file, CompressionLevel.Fastest, leaveOpen: true))
                    gzip.Write(data);

                long compressedLength = file.Position - HeaderLength - metadata.Length;
                Span<byte> header = stackalloc byte[HeaderLength];
                RevisionMagic.CopyTo(header);
                BinaryPrimitives.WriteInt32LittleEndian(header[MagicLength..], metadata.Length);
                BinaryPrimitives.WriteInt64LittleEndian(header[(MagicLength + sizeof(int))..], compressedLength);
                SHA256.HashData(metadata, header[^DigestLength..]);
                file.Position = 0;
                file.Write(header);
                file.Flush(true);
            }
            File.Move(temporary, Path.Combine(Folder, id + RevisionExtension), false);
            return revision;
        }
    }

    public byte[] Read(ProjectRevision version)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (!ValidId(version.Id))
            throw new InvalidDataException("工程版本标识无效");
        lock (gate)
        {
            CheckIdentity();
            using var file = OpenFile(Path.Combine(Folder, version.Id + RevisionExtension));
            var revision = ReadHeader(file);
            if (revision != version)
                throw new InvalidDataException("工程版本信息已变更");
            var data = new byte[revision.Bytes];
            ReadPayload(file, revision, data);
            return data;
        }
    }

    public (ProjectRevision Version, byte[] Data) Latest()
    {
        lock (gate)
        {
            CheckIdentity();
            SkippedCorrupt = false;
            Exception? lastError = null;
            foreach (var path in VersionFiles())
            {
                try
                {
                    using var file = OpenFile(path);
                    var revision = ReadHeader(file);
                    var data = new byte[revision.Bytes];
                    ReadPayload(file, revision, data);
                    return (revision, data);
                }
                catch (Exception error) when (UnreadableVersion(error))
                {
                    SkippedCorrupt = true;
                    lastError = error;
                }
            }
            throw new InvalidDataException("工程没有可读取的历史版本", lastError);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            projectLock.Dispose();
            disposed = true;
        }
    }

    void CheckIdentity()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (ReadIdentity(Folder) != identity)
            throw new InvalidDataException("工程目录已变更");
    }

    string TemporaryPath() => Path.Combine(Folder, $".timecraft-{Guid.NewGuid():N}.pending");

    string[] VersionFiles() => Directory.EnumerateFiles(Folder, "*" + RevisionExtension)
        .Where(path => ValidId(Path.GetFileNameWithoutExtension(path)))
        .OrderByDescending(path => Path.GetFileName(path), StringComparer.Ordinal)
        .ToArray();

    static long ParseSequence(string id) => long.Parse(id.AsSpan(0, SequenceDigits), NumberStyles.None, CultureInfo.InvariantCulture);

    static bool ValidId(string? id) =>
        id is { Length: SequenceDigits + 1 + 32 } &&
        id[SequenceDigits] == '-' &&
        long.TryParse(id.AsSpan(0, SequenceDigits), NumberStyles.None, CultureInfo.InvariantCulture, out long sequence) &&
        sequence > 0 &&
        Guid.TryParseExact(id.AsSpan(SequenceDigits + 1), "N", out _);

    internal static ProjectRevision VerifyRevisionFile(string path, string revisionId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidId(revisionId)) throw new InvalidDataException("版本标识无效");
        using var file = OpenFile(path);
        var version = ReadHeader(file, revisionId);
        ReadPayload(file, version, null, ct);
        return version;
    }

    static ProjectRevision ReadHeader(FileStream file, string? expectedId = null)
    {
        Span<byte> header = stackalloc byte[HeaderLength];
        file.ReadExactly(header);
        int metadataLength = BinaryPrimitives.ReadInt32LittleEndian(header[MagicLength..]);
        long compressedLength = BinaryPrimitives.ReadInt64LittleEndian(header[(MagicLength + sizeof(int))..]);
        if (!header[..MagicLength].SequenceEqual(RevisionMagic) ||
            metadataLength is < 1 or > MaxMetadataLength ||
            compressedLength < 0 ||
            compressedLength != file.Length - HeaderLength - metadataLength)
            throw new InvalidDataException("工程版本文件不完整");

        Span<byte> metadata = stackalloc byte[metadataLength];
        file.ReadExactly(metadata);
        Span<byte> digest = stackalloc byte[DigestLength];
        SHA256.HashData(metadata, digest);
        if (!header[^DigestLength..].SequenceEqual(digest))
            throw new InvalidDataException("工程版本信息校验失败");

        var revision = JsonSerializer.Deserialize<ProjectRevision>(metadata, Json);
        if (revision == null || revision.Id != (expectedId ?? Path.GetFileNameWithoutExtension(file.Name)) ||
            revision.Bytes is < 0 or > MaxBytes || revision.Label is null || revision.Label.Length > MaxLabelLength ||
            revision.Sha256 is not { Length: DigestLength * 2 } || !revision.Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("工程版本信息无效");
        return revision;
    }

    static void ReadPayload(FileStream file, ProjectRevision revision, byte[]? data, CancellationToken ct = default)
    {
        using var gzip = new GZipStream(file, CompressionMode.Decompress, leaveOpen: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> scratch = stackalloc byte[16 * 1024];
        int offset = 0;
        while (offset < revision.Bytes)
        {
            ct.ThrowIfCancellationRequested();
            int size = Math.Min(scratch.Length, revision.Bytes - offset);
            Span<byte> buffer = data == null ? scratch[..size] : data.AsSpan(offset, size);
            gzip.ReadExactly(buffer);
            hash.AppendData(buffer);
            offset += size;
        }
        if (gzip.ReadByte() != -1 || !hash.GetHashAndReset().AsSpan().SequenceEqual(Convert.FromHexString(revision.Sha256)))
            throw new InvalidDataException("工程版本内容校验失败");
    }

    static bool UnreadableVersion(Exception error) =>
        error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is JsonException;

    static bool WasInterrupted(string folder)
    {
        string path = Path.Combine(folder, SessionName);
        if (!TryGetAttributes(path, out _))
            return true;
        using var file = OpenFile(path);
        ReadOnlySpan<byte> closed = "closed\n"u8;
        if (file.Length != closed.Length)
            return true;
        Span<byte> state = stackalloc byte[closed.Length];
        file.ReadExactly(state);
        return !state.SequenceEqual(closed);
    }

    static Guid ReadIdentity(string folder)
    {
        CheckFolder(folder);
        string path = Path.Combine(folder, IdentityName);
        if (!TryGetAttributes(path, out _))
            throw new InvalidDataException("请选择已保存的 TimeCraft 工程目录");
        using var file = OpenFile(path);
        Span<byte> marker = stackalloc byte[MagicLength + 16];
        if (file.Length != marker.Length)
            throw new InvalidDataException("TimeCraft 工程标记无效");
        file.ReadExactly(marker);
        if (!marker[..MagicLength].SequenceEqual(IdentityMagic))
            throw new InvalidDataException("TimeCraft 工程格式无效或不受支持");
        return new Guid(marker[MagicLength..]);
    }

    static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            attributes = default;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    static void CheckFolder(string folder)
    {
        if ((File.GetAttributes(folder) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException("请使用普通文件夹作为工程位置");
    }

    static void CheckFile(string path) => CheckFile(File.GetAttributes(path));

    static void CheckFile(FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("工程文件不能是目录或链接");
    }

    static FileStream OpenFile(string path)
    {
        CheckFile(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    static FileStream CreateFile(string path) => new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
}
