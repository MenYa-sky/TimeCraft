using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TimeCraft;

internal static class ProjectBackup
{
    const string SourceMarker = "timecraft.backup-source";
    const string RevisionExtension = ".tcrev";
    const int SequenceLength = 19;
    const int CopyBufferSize = 128 * 1024;
    const uint GetVolumeDiskExtents = 0x00560000;
    const uint QueryStorageProperty = 0x002d1400;

    public static void Validate(string sourceFolder, string parent)
    {
        sourceFolder = CheckLocalFolder(sourceFolder);
        parent = CheckLocalFolder(parent);
        string sourceVolume = VolumeName(sourceFolder);
        string targetVolume = VolumeName(parent);
        if (string.Equals(sourceVolume, targetVolume, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("备份目录必须位于另一块物理硬盘");
        if (PhysicalDisk(sourceVolume) == PhysicalDisk(targetVolume))
            throw new InvalidDataException("备份目录与原工程位于同一块物理硬盘的不同分区");
        using var writableParent = OpenWritableDirectory(parent);
    }

    internal static string LocalVolume(string folder) => VolumeName(CheckLocalFolder(folder));

    public static string Destination(ProjectVault source, string parent) =>
        Path.Combine(Path.GetFullPath(parent), $"TimeCraft-Backup-{source.Identity:N}");

    internal static bool IsBackup(ProjectVault project) => ReadSourceMarker(project).HasValue;

    internal static void RequireBackupOf(ProjectVault backup, ProjectVault source)
    {
        if (ReadSourceMarker(backup) != source.Identity)
            throw new InvalidDataException("备份目录的来源与当前工程不符");
    }

    public static int Sync(ProjectVault source, string parent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Validate(source.Folder, parent);
        if (IsBackup(source))
            throw new InvalidDataException("请从原工程运行备份");

        string destination = Destination(source, parent);
        Exception? problem = null;
        var revisions = ReadHistory(source, ref problem);
        if (revisions.Length == 0)
        {
            if (problem is not null)
                throw new InvalidDataException("原工程没有可备份的完整版本", problem);
            return 0;
        }

        var sourceSlots = revisions.ToLookup(x => x.Id[..SequenceLength], StringComparer.Ordinal);
        if (sourceSlots.Any(slot => slot.Skip(1).Any()))
            throw new InvalidDataException("原工程中已有同序号的多个版本，无法安全备份");

        ct.ThrowIfCancellationRequested();
        using var writableParent = OpenWritableDirectory(Path.GetDirectoryName(destination)!);
        using var backup = OpenOrCreate(source, destination);
        var backupHistory = ReadHistory(backup, ref problem);
        var versionsById = backupHistory.ToDictionary(x => x.Id, StringComparer.Ordinal);
        // An independent branch has different revision IDs even if its sequence overlaps.
        var versionSlots = backupHistory.ToLookup(x => x.Id[..SequenceLength], StringComparer.Ordinal);
        foreach (var revision in revisions)
            if (versionSlots[revision.Id[..SequenceLength]].Any(x => x.Id != revision.Id))
                throw new InvalidDataException($"备份中已有同序号的另一版本，已停止同步（{revision.Id}）");

        int added = 0;
        int position = 0;
        // Always verify the newest copy. Check one older copy on a rotating
        // basis even if its timestamps have been preserved after corruption.
        int inspection = revisions.Length > 1
            ? 1 + (int)(source.InspectionCursor++ % (uint)(revisions.Length - 1)) : 0;
        foreach (var revision in revisions)
        {
            ct.ThrowIfCancellationRequested();
            string from = RevisionPath(source, revision);
            string to = RevisionPath(backup, revision);
            try
            {
                CheckOrdinaryFile(from, File.GetAttributes(from));
                if (TryGetAttributes(to, out var attributes))
                {
                    CheckOrdinaryFile(to, attributes);
                    if (!versionsById.TryGetValue(revision.Id, out var existing) || existing != revision ||
                        new FileInfo(to).Length != new FileInfo(from).Length)
                        throw new InvalidDataException($"备份中已有内容不一致的版本（{revision.Id}）");
                    if (position == 0 || position == inspection ||
                        !source.VerifiedBackup.TryGetValue(to, out var verified) ||
                        verified != (revision.Sha256, File.GetLastWriteTimeUtc(to)))
                    {
                        var modified = File.GetLastWriteTimeUtc(to);
                        if (ProjectVault.VerifyRevisionFile(to, revision.Id, ct) != revision)
                            throw new InvalidDataException($"已存在的备份版本校验失败（{revision.Id}）");
                        source.VerifiedBackup[to] = (revision.Sha256, modified);
                    }
                    position++;
                    continue;
                }

                if (versionsById.ContainsKey(revision.Id))
                    throw new IOException($"备份版本在同步中被移走（{revision.Id}）");
                CopyRevision(from, to, revision, ct);
                source.VerifiedBackup[to] = (revision.Sha256, File.GetLastWriteTimeUtc(to));
                added++;
            }
            catch (Exception error) when (InvalidRevision(error))
            {
                problem ??= error;
            }
        }

        if (problem is not null)
            throw new InvalidDataException($"本次已备份 {added} 个版本，历史中有异常。{problem.Message}", problem);
        return added;
    }

    static ProjectRevision[] ReadHistory(ProjectVault project, ref Exception? problem)
    {
        try
        {
            return project.History(strict: true);
        }
        catch (Exception error) when (InvalidRevision(error))
        {
            problem ??= error;
            return project.History();
        }
    }

    static bool InvalidRevision(Exception error) =>
        error is InvalidDataException or EndOfStreamException or JsonException;

    static ProjectVault OpenOrCreate(ProjectVault source, string destination)
    {
        string parent = Path.GetDirectoryName(destination)!;
        CheckLocalFolder(parent);
        if (!TryGetAttributes(destination, out _))
        {
            ProjectSpace.Require(parent, 4096);
            string stagedName = $".timecraft-backup-{Guid.NewGuid():N}.pending";
            string staged;
            using (var backup = ProjectVault.Create(parent, stagedName))
            {
                staged = backup.Folder;
                string path = Path.Combine(staged, SourceMarker);
                using var marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                marker.Write(Encoding.ASCII.GetBytes(MarkerContents(source.Identity, backup.Identity)));
                marker.Flush(true);
            }
            Directory.Move(staged, destination);
        }

        CheckLocalFolder(destination);
        var opened = ProjectVault.Open(destination);
        try
        {
            RequireBackupOf(opened, source);
            return opened;
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    static string MarkerContents(Guid source, Guid backup) => $"TCBACKUP1\n{source:N}\n{backup:N}\n";

    static Guid? ReadSourceMarker(ProjectVault project)
    {
        string path = Path.Combine(project.Folder, SourceMarker);
        if (!TryGetAttributes(path, out var attributes))
            return null;
        CheckOrdinaryFile(path, attributes);
        using var marker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> contents = stackalloc byte[9 + 1 + 32 + 1 + 32 + 1];
        if (marker.Length != contents.Length)
            throw new InvalidDataException("工程备份来源标记无效");
        marker.ReadExactly(contents);
        if (!Guid.TryParseExact(Encoding.ASCII.GetString(contents.Slice(10, 32)), "N", out Guid source) ||
            source == Guid.Empty || source == project.Identity ||
            !contents.SequenceEqual(Encoding.ASCII.GetBytes(MarkerContents(source, project.Identity))))
            throw new InvalidDataException("工程备份来源标记无效");
        return source;
    }

    static string RevisionPath(ProjectVault project, ProjectRevision revision) =>
        Path.Combine(project.Folder, revision.Id + RevisionExtension);

    static void CopyRevision(string from, string to, ProjectRevision revision, CancellationToken ct)
    {
        using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read,
            CopyBufferSize, FileOptions.SequentialScan);
        // A damaged source must not create more pending files on each automatic retry.
        if (ProjectVault.VerifyRevisionFile(from, revision.Id, ct) != revision)
            throw new InvalidDataException($"原工程版本在备份期间发生变更（{revision.Id}）");
        string folder = Path.GetDirectoryName(to)!;
        ProjectSpace.Require(folder, input.Length);
        string staged = Path.Combine(folder, $".timecraft-backup-{Guid.NewGuid():N}.pending");
        ct.ThrowIfCancellationRequested();
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                int count;
                while ((count = input.Read(buffer, 0, CopyBufferSize)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, count);
                }
                output.Flush(true);
            }

            if (ProjectVault.VerifyRevisionFile(staged, revision.Id, ct) != revision)
                throw new InvalidDataException($"原工程版本在备份期间发生变更（{revision.Id}）");
            ct.ThrowIfCancellationRequested();
            File.Move(staged, to, overwrite: false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    static string CheckLocalFolder(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidDataException("备份要求完整的本地盘符路径");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string root = Path.GetPathRoot(full)!;
        if (root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\' ||
            full.AsSpan(root.Length).Contains(':'))
            throw new InvalidDataException("备份要求完整的本地盘符路径");

        string current = root;
        CheckOrdinaryFolder(current);
        foreach (string part in full[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part != part.TrimEnd(' ', '.'))
                throw new InvalidDataException("备份目录名称不能以空格或点结尾");
            current = Path.Combine(current, part);
            CheckOrdinaryFolder(current);
        }
        return full;
    }

    static void CheckOrdinaryFolder(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException($"备份相关目录不能是链接、装载点或普通文件（{path}）");
    }

    static void CheckOrdinaryFile(string path, FileAttributes attributes)
    {
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException($"备份相关文件不能是目录或链接（{path}）");
    }

    static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    static string VolumeName(string folder)
    {
        string root = Path.GetPathRoot(folder)!;
        if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException("备份需要可识别的本地磁盘，不能使用网络位置");
        var name = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPointW(root, name, name.Capacity))
            throw NativeDiskError(root);
        // Mount Manager resolves volume GUID names independently of drive letters. Check for volume aliases such as SUBST.
        string volume = name.ToString();
        if (!volume.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || !volume.EndsWith('\\') ||
            !string.Equals(DosTarget(root[..2]), DosTarget(volume[4..^1]), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("备份需要直接访问本地卷，不能经过替代盘符");
        return volume[..^1];
    }

    static string DosTarget(string device)
    {
        var names = new char[4096];
        uint count = QueryDosDeviceW(device, names, names.Length);
        if (count == 0)
            throw NativeDiskError(device);
        int end = Array.IndexOf(names, '\0', 0, (int)count);
        if (end <= 0)
            throw new IOException($"无法确定盘符的设备映射（{device}）");
        return new string(names, 0, end);
    }

    static uint PhysicalDisk(string volume)
    {
        using var volumeHandle = OpenDevice(volume);
        // VOLUME_DISK_EXTENTS with one extent: DWORD count, padding, DWORD disk number, padding, two LARGE_INTEGER fields.
        var extents = new byte[32];
        if (!DeviceIoControl(volumeHandle, GetVolumeDiskExtents, null, 0, extents, extents.Length, out int size, IntPtr.Zero))
        {
            if (Marshal.GetLastWin32Error() == 234) // ERROR_MORE_DATA
                throw new InvalidDataException("备份不支持跨多个底层区段的卷");
            throw NativeDiskError(volume);
        }
        if (size != extents.Length || BinaryPrimitives.ReadUInt32LittleEndian(extents) != 1)
            throw new InvalidDataException("无法确定卷对应的单个物理磁盘");

        uint number = BinaryPrimitives.ReadUInt32LittleEndian(extents.AsSpan(8));
        string disk = $@"\\.\PhysicalDrive{number}";
        using var diskHandle = OpenDevice(disk);
        // STORAGE_PROPERTY_QUERY with StorageDeviceProperty and PropertyStandardQuery.
        var query = new byte[12];
        var descriptorHeader = new byte[8];
        if (!DeviceIoControl(diskHandle, QueryStorageProperty, query, query.Length,
            descriptorHeader, descriptorHeader.Length, out size, IntPtr.Zero))
            throw NativeDiskError(disk);
        if (size != descriptorHeader.Length)
            throw new InvalidDataException("物理磁盘的设备描述不完整");
        uint descriptorSize = BinaryPrimitives.ReadUInt32LittleEndian(descriptorHeader.AsSpan(4));
        if (descriptorSize is < 36 or > 65536)
            throw new InvalidDataException("无法读取物理磁盘的设备类型");

        var descriptor = new byte[descriptorSize];
        if (!DeviceIoControl(diskHandle, QueryStorageProperty, query, query.Length,
            descriptor, descriptor.Length, out size, IntPtr.Zero))
            throw NativeDiskError(disk);
        if (size < 36)
            throw new InvalidDataException("物理磁盘的设备描述不完整");
        // STORAGE_DEVICE_DESCRIPTOR.BusType. Only direct USB, ATA, SAS, SATA, SD, MMC, NVMe and UFS devices.
        uint bus = BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(28));
        if (bus is not (3 or 7 or 10 or 11 or 12 or 13 or 17 or 19))
            throw new InvalidDataException($"无法确认卷位于可独立备份的物理磁盘（磁盘 {number}）");
        return number;
    }

    static SafeFileHandle OpenWritableDirectory(string path)
    {
        const uint addFileAndDirectory = 0x0006;
        const uint openExisting = 3;
        const uint openDirectoryWithoutFollowingLinks = 0x02200000;
        var handle = CreateFileW(path, addFileAndDirectory, FileShare.Read | FileShare.Write,
            IntPtr.Zero, openExisting, openDirectoryWithoutFollowingLinks, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            handle.Dispose();
            throw new IOException($"无法取得备份目录写入权限（{path}）：{error.Message}", error);
        }
        try
        {
            CheckOrdinaryFolder(path);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    static SafeFileHandle OpenDevice(string path)
    {
        const uint openExisting = 3;
        var handle = CreateFileW(path, 0, FileShare.Read | FileShare.Write, IntPtr.Zero, openExisting, 0, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;
        var error = NativeDiskError(path);
        handle.Dispose();
        throw error;
    }

    static IOException NativeDiskError(string device)
    {
        var error = new Win32Exception(Marshal.GetLastWin32Error());
        return new IOException($"无法确认本地磁盘的物理位置（{device}）：{error.Message}", error);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetVolumeNameForVolumeMountPointW(string root, StringBuilder name, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern uint QueryDosDeviceW(string device, [Out] char[] target, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr securityAttributes,
        uint creationDisposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, byte[]? input, int inputSize,
        [Out] byte[] output, int outputSize, out int returned, IntPtr overlapped);
}
