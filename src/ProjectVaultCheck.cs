using System.IO;

namespace TimeCraft;

internal static class ProjectVaultCheck
{
    public static void Run(string parent)
    {
        string unrelated = Path.Combine(parent, $"TimeCraft-Unrelated-{Guid.NewGuid():N}");
        Directory.CreateDirectory(unrelated);
        string sentinel = Path.Combine(unrelated, "user.txt");
        File.WriteAllText(sentinel, "用户文件");
        Expect<InvalidDataException>(() => { using var vault = ProjectVault.Open(unrelated); }, "普通文件夹被识别为工程");
        Require(Directory.GetFileSystemEntries(unrelated).SequenceEqual(new[] { sentinel }) &&
            File.ReadAllText(sentinel) == "用户文件", "打开普通文件夹导致了写入");

        byte[] initial = new byte[64 * 1024];
        byte[] updated = new byte[32 * 1024];
        Array.Fill(updated, (byte)47);
        string folder;
        ProjectRevision first, second;
        using (var vault = ProjectVault.Create(parent))
        {
            folder = vault.Folder;
            Require(!vault.Interrupted && vault.History().Length == 0, "新工程初始状态有误");
            Expect<IOException>(() => { using var duplicate = ProjectVault.Open(folder); }, "重复打开工程未被独占锁拒绝");
            vault.BeginSession();
            first = vault.Save(initial, "首次保存", force: true);
            var skipped = vault.Save(initial, "自动保存", force: false);
            Require(skipped == first && vault.History().Length == 1, "自动保存未跳过完全相同的数据");
            second = vault.Save(initial, "手动保存", force: true);
            Require(second != first && vault.History().SequenceEqual(new[] { second, first }), "手动版本或历史顺序有误");
            Require(new FileInfo(RevisionPath(folder, first)).Length < initial.Length, "重复数据未被压缩");
            var latest = vault.Latest();
            Require(!vault.SkippedCorrupt && latest.Version == second && latest.Data.SequenceEqual(initial),
                "最新版本读取有误");
            Expect<InvalidDataException>(() => vault.Read(first with { Id = "../user" }), "非法版本标识未被拒绝");
        }

        using (var vault = ProjectVault.Open(folder))
        {
            Require(vault.Interrupted, "释放锁后未识别上次异常会话");
            vault.BeginSession();
            var third = vault.Save(updated, "内容损坏模拟", force: false);
            string path = RevisionPath(folder, third);
            using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // Flip one bit in the uncompressed checksum at the end of the GZip member.
                file.Position = file.Length - 8;
                int value = file.ReadByte();
                file.Position--;
                file.WriteByte((byte)(value ^ 1));
                file.Flush(true);
            }
            Expect<InvalidDataException>(() => vault.Read(third), "内容损坏的版本仍可直接读取");
            var fourth = vault.Save(updated, "文件头截断模拟", force: false);
            Require(fourth != third, "重复内容跳过了实际损坏的版本");
            using (var file = new FileStream(RevisionPath(folder, fourth), FileMode.Open, FileAccess.Write, FileShare.None))
            {
                file.SetLength(2);
                file.Flush(true);
            }
            File.WriteAllText(Path.Combine(folder, ".timecraft-test.pending"), "未发布的数据");
            var recovered = vault.Latest();
            Require(vault.SkippedCorrupt && recovered.Version == second && recovered.Data.SequenceEqual(initial),
                "最新坏版本未回退到完整历史版本");
            Require(vault.History().SequenceEqual(new[] { third, second, first }), "坏版本文件头影响了其余历史");
            var repaired = vault.Save(updated, "正常恢复保存", force: false);
            Require(vault.Latest().Version == repaired && !vault.SkippedCorrupt, "旧版本损坏影响了正常保存");
            Require(vault.Read(first).SequenceEqual(initial), "旧版本在恢复保存时被覆盖");
            vault.Complete();
        }

        using (var vault = ProjectVault.Open(folder))
        {
            Require(!vault.Interrupted && vault.Latest().Data.SequenceEqual(updated), "正常关闭后恢复状态有误");
            var empty = vault.Save([], "空数据", force: true);
            Require(vault.Read(empty).Length == 0, "空数据无法往返");
            vault.Complete();
        }
    }

    static string RevisionPath(string folder, ProjectRevision revision) => Path.Combine(folder, revision.Id + ".tcrev");

    static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    static void Expect<T>(Action action, string message) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }
}
