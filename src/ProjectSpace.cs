using System.Buffers;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace TimeCraft;

internal sealed record DiskSpace(long Free, long Total, bool Low);

internal sealed record HistoryPlan(int Count, long Bytes, ProjectRevision[] Candidates, long Reclaimable)
{
    internal Guid SourceIdentity { get; init; }
    internal string SourceFolder { get; init; } = "";
    internal int Keep { get; init; }
    internal ProjectRevision? LatestReadable { get; init; }
}

internal static class ProjectSpace
{
    const string Automatic = "自动保存";
    const string RevisionExtension = ".tcrev";

    public static DiskSpace Inspect(string path, long warnBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(warnBytes);
        string directory = ExistingDirectory(path);
        if (!Path.EndsInDirectorySeparator(directory))
            directory += Path.DirectorySeparatorChar;

        if (!GetDiskFreeSpaceEx(directory, out ulong available, out ulong total, out _))
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            throw new IOException($"无法查询存储空间：{directory}\n{error.Message}", error);
        }

        long freeBytes = (long)Math.Min(available, (ulong)long.MaxValue);
        long totalBytes = (long)Math.Min(total, (ulong)long.MaxValue);
        return new DiskSpace(freeBytes, totalBytes, freeBytes < warnBytes);
    }

    public static void Require(string path, long writeBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(writeBytes);
        var space = Inspect(path, writeBytes);
        if (space.Low)
            throw new IOException($"存储空间不足，需 {writeBytes:N0} 字节，可用 {space.Free:N0} 字节。");
    }

    public static HistoryPlan Plan(ProjectVault source, int keep) => Plan(source, keep, CancellationToken.None);

    static HistoryPlan Plan(ProjectVault source, int keep, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        keep = Math.Max(1, keep);
        var history = source.History();
        var lengths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(source.Folder, "*" + RevisionExtension))
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            if ((file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                lengths.Add(file.Name, file.Length);
        }

        // History is ordered newest first by the vault. Only versions older than the latest readable
        // version are eligible, including when the most recent headers point to damaged payloads.
        var latest = LatestReadable(source.Folder, history, ct);
        var candidates = latest == null ? Array.Empty<ProjectRevision>() : history
            .Where(revision => revision.Label == Automatic)
            .Skip(keep)
            .Where(revision => string.CompareOrdinal(revision.Id, latest.Id) < 0)
            .Where(revision => lengths.ContainsKey(RevisionName(revision)))
            .ToArray();

        return new HistoryPlan(lengths.Count, lengths.Values.Sum(), candidates,
            candidates.Sum(revision => lengths[RevisionName(revision)]))
        {
            SourceIdentity = source.Identity,
            SourceFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Folder)),
            Keep = keep,
            LatestReadable = latest
        };
    }

    public static int Archive(ProjectVault source, string backupParent, HistoryPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(plan);
        ct.ThrowIfCancellationRequested();

        string sourceFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Folder));
        if (source.Identity != plan.SourceIdentity ||
            !string.Equals(sourceFolder, plan.SourceFolder, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("工程已切换，请重新生成归档计划。");

        var candidates = plan.Candidates.ToArray();
        var current = Plan(source, plan.Keep, ct);
        if (!candidates.SequenceEqual(current.Candidates) || plan.Reclaimable != current.Reclaimable)
            throw new InvalidDataException("工程历史已变更，请重新确认归档清单。");
        if (candidates.Length == 0)
            return 0;

        backupParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupParent));
        ProjectBackup.Validate(sourceFolder, backupParent);
        using var backup = ProjectVault.Open(ProjectBackup.Destination(source, backupParent));
        ProjectBackup.RequireBackupOf(backup, source);

        // Keep the verified independent copies open for the full batch. They cannot be changed
        // or removed while an archive move is in progress.
        var verified = new List<(ProjectRevision Revision, FileStream Copy, byte[] Digest)>(candidates.Length);
        try
        {
            foreach (var revision in candidates)
            {
                ct.ThrowIfCancellationRequested();
                string name = RevisionName(revision);
                string copyPath = Path.Combine(backup.Folder, name);
                var copy = OpenRevision(copyPath);
                try
                {
                    if (ProjectVault.VerifyRevisionFile(copyPath, revision.Id, ct) != revision)
                        throw new InvalidDataException($"备份中的版本信息不一致：{name}");
                    byte[] digest = Hash(copy, ct);
                    using var original = OpenRevision(Path.Combine(sourceFolder, name));
                    if (copy.Length != original.Length || !Hash(original, ct).AsSpan().SequenceEqual(digest))
                        throw new InvalidDataException($"备份中的版本文件与原件不一致：{name}");
                    verified.Add((revision, copy, digest));
                }
                catch
                {
                    copy.Dispose();
                    throw;
                }
            }

            ct.ThrowIfCancellationRequested();
            ProjectBackup.Validate(sourceFolder, backupParent);
            ProjectBackup.RequireBackupOf(backup, source);
            current = Plan(source, plan.Keep, ct);
            if (!candidates.SequenceEqual(current.Candidates) || plan.Reclaimable != current.Reclaimable)
                throw new InvalidDataException("预检期间工程历史已变更，请重新确认归档清单。");

            var retained = current.LatestReadable ??
                throw new InvalidDataException("工程没有可保留的可读版本。");
            string retainedPath = Path.Combine(sourceFolder, RevisionName(retained));
            using var retainedFile = OpenRevision(retainedPath);
            if (ProjectVault.VerifyRevisionFile(retainedPath, retained.Id, ct) != retained)
                throw new InvalidDataException("准备保留的工程版本已变更。");

            Require(backupParent, current.Reclaimable);
            string archiveRoot = EnsureDirectory(backupParent, "TimeCraft-Archive");
            string projectArchive = EnsureDirectory(archiveRoot, source.Identity.ToString("N"));
            string batch = Path.Combine(projectArchive, $"{DateTime.UtcNow:yyyyMMdd_HHmmss}-{Guid.NewGuid():N}");
            if (Exists(batch))
                throw new IOException("归档批次目录已存在。");
            Directory.CreateDirectory(batch);
            CheckDirectory(batch);

            int moved = 0;
            foreach (var (revision, copy, digest) in verified)
            {
                string name = RevisionName(revision);
                string originalPath = Path.Combine(sourceFolder, name);
                string archivePath = Path.Combine(batch, name);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    CheckDirectory(backupParent);
                    CheckDirectory(archiveRoot);
                    CheckDirectory(projectArchive);
                    CheckDirectory(batch);
                    using (var original = OpenRevision(originalPath, FileShare.Read | FileShare.Delete))
                    {
                        if (copy.Length != original.Length || !Hash(original, ct).AsSpan().SequenceEqual(digest))
                            throw new InvalidDataException($"归档前发现原件已变更：{name}");
                        File.Move(originalPath, archivePath, overwrite: false);
                    }

                    using var archived = OpenRevision(archivePath);
                    if (Exists(originalPath) || copy.Length != archived.Length ||
                        !Hash(archived, CancellationToken.None).AsSpan().SequenceEqual(digest))
                        throw new IOException($"移转结果校验失败：{name}");
                    moved++;
                }
                catch (OperationCanceledException)
                {
                    throw new OperationCanceledException($"归档已取消，已核实完成 {moved} 个版本。\n{batch}", ct);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    throw new IOException($"归档中止，已核实完成 {moved} 个版本，独立备份仍保留。\n{batch}\n{error.Message}", error);
                }
            }

            return moved;
        }
        finally
        {
            foreach (var (_, copy, _) in verified)
                copy.Dispose();
        }
    }

    static ProjectRevision? LatestReadable(string folder, ProjectRevision[] history, CancellationToken ct)
    {
        foreach (var revision in history)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (ProjectVault.VerifyRevisionFile(Path.Combine(folder, RevisionName(revision)), revision.Id, ct) == revision)
                    return revision;
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                // A damaged version cannot serve as the last readable version.
            }
        }
        return null;
    }

    static string RevisionName(ProjectRevision revision) => revision.Id + RevisionExtension;

    static FileStream OpenRevision(string path, FileShare share = FileShare.Read)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("工程版本不能是目录或链接。");
        return new FileStream(path, FileMode.Open, FileAccess.Read, share, bufferSize: 1, FileOptions.SequentialScan);
    }

    static byte[] Hash(FileStream file, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int count;
            do
            {
                ct.ThrowIfCancellationRequested();
                count = file.Read(buffer);
                hash.AppendData(buffer.AsSpan(0, count));
            } while (count != 0);
            return hash.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    static bool Exists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    static string EnsureDirectory(string parent, string name)
    {
        CheckDirectory(parent);
        string folder = Path.Combine(parent, name);
        if (!Exists(folder))
            Directory.CreateDirectory(folder);
        CheckDirectory(folder);
        return folder;
    }

    static void CheckDirectory(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException($"归档位置必须是普通目录：{path}");
    }

    static string ExistingDirectory(string path)
    {
        string current = Path.GetFullPath(path);
        string root = Path.GetPathRoot(current)!;
        while (true)
        {
            try
            {
                // GetFileAttributes cannot query the root of a UNC share.
                if (string.Equals(Path.TrimEndingDirectorySeparator(current), Path.TrimEndingDirectorySeparator(root),
                        StringComparison.OrdinalIgnoreCase) ||
                    (File.GetAttributes(current) & FileAttributes.Directory) != 0)
                    return current;
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }

            current = Path.GetDirectoryName(current) ??
                throw new DirectoryNotFoundException($"无法找到可查询存储空间的目录：{path}");
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
}
