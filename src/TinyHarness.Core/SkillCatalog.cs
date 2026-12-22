using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TinyHarness.Core;

/// <summary>只发现宿主指定的发布目录以及用户明确批准的本地版本。</summary>
public sealed class SkillCatalog(string builtInDirectory, string? userDirectory = null)
{
    private const string SkillFile = "SKILL.md";
    private const string StateFile = "current.json";
    private const int MaxDirectories = 128;
    private readonly string builtIn = Path.TrimEndingDirectorySeparator(Path.GetFullPath(builtInDirectory));
    private readonly string? users = userDirectory is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(userDirectory));

    public bool CanManageUserSkills => users is not null;

    public IReadOnlyList<SkillInfo> List() => Capture().Values.Select(entry => entry.Info).ToArray();

    public string ReadMarkdown(string id) => Find(id)?.Package.Markdown ?? throw new InvalidOperationException("找不到可读取的 Skill。");

    public SkillPreview PreviewImport(string path)
    {
        var source = Path.GetFullPath(path);
        if (Path.GetFileName(source) != SkillFile) throw new InvalidDataException("请选择 `<id>/SKILL.md`。");
        var id = Path.GetFileName(Path.GetDirectoryName(source));
        if (!SkillPackage.IsId(id)) throw new InvalidDataException("Skill 目录名无效。");
        var package = SkillPackage.Read(source, id!);
        if (package.Resident || package.Lifecycle != "published") throw new InvalidDataException("仅可批准已发布的任务 Skill。");
        return new(this, package, ReadEditable(id!)?.Info.Version);
    }

    public SkillInfo Approve(SkillPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!ReferenceEquals(preview.Owner, this)) throw new InvalidOperationException("Skill 预览不属于当前目录。");
        var package = preview.Package;
        return WithLock(package.Id, () =>
        {
            var existing = ReadEditable(package.Id);
            if (existing?.Info.Version != preview.ExpectedVersion) throw Stale();
            if (existing?.Package.ContentId == package.ContentId) return existing.Info;
            if (existing is null && Directories(UserRoot()).Length >= MaxDirectories)
                throw new InvalidOperationException("用户 Skill 数量已达上限。");

            var directory = UserPath(package.Id);
            var versionPath = VersionPath(directory, package.ContentId);
            SkillPackage.RequireOrdinaryPath(versionPath);
            Directory.CreateDirectory(Path.GetDirectoryName(versionPath)!);
            if (!File.Exists(versionPath)) WriteAtomically(versionPath, Encoding.UTF8.GetBytes(package.Markdown), overwrite: false);
            if (SkillPackage.Read(versionPath, package.Id).ContentId != package.ContentId)
                throw new InvalidDataException("Skill 已批准的历史出现内容冲突。");
            return WritePointer(package, new(package.ContentId, Guid.NewGuid(), existing?.Info.Enabled ?? true));
        });
    }

    public SkillInfo SetEnabled(string id, string expectedVersion, bool enabled)
    {
        CheckId(id);
        return WithLock(id, () =>
        {
            var current = ReadEditable(id);
            if (current is null || current.Info.Version != expectedVersion) throw Stale();
            return current.Info.Enabled == enabled ? current.Info :
                WritePointer(current.Package, new(current.Package.ContentId, Guid.NewGuid(), enabled));
        });
    }

    internal Dictionary<string, SkillEntry> Capture()
    {
        var entries = new Dictionary<string, SkillEntry>(StringComparer.Ordinal);
        var installed = Directories(builtIn);
        foreach (var group in installed.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            if (group.Count() == 1 && SkillPackage.IsId(group.Key) && TryRead(() => ReadBuiltIn(group.Key!)) is { } entry)
                entries.Add(entry.Info.Id, entry);

        if (users is not null)
        {
            var reserved = installed.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var group in Directories(UserRoot()).GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                if (group.Count() == 1 && SkillPackage.IsId(group.Key) && !reserved.Contains(group.Key) &&
                    TryRead(() => ReadUser(group.Key!)) is { } entry)
                    entries.Add(entry.Info.Id, entry);
        }
        return entries;
    }

    internal SkillEntry? Find(string id)
    {
        CheckId(id);
        return TryRead(() => HasBuiltInId(id) ? ReadBuiltIn(id) : users is null ? null : ReadUser(id));
    }

    private SkillEntry? ReadBuiltIn(string id)
    {
        var path = Path.Combine(builtIn, id, SkillFile);
        SkillPackage.RequireOrdinaryPath(path);
        if (!File.Exists(path)) return null;
        var package = SkillPackage.Read(path, id);
        return package.Lifecycle == "published" ? Entry(package, package.ContentId, true, true) : null;
    }

    private SkillEntry? ReadEditable(string id)
    {
        if (HasBuiltInId(id)) throw new InvalidOperationException("内置 Skill 的标识保留，不可覆盖。");
        return ReadUser(id);
    }

    private SkillEntry? ReadUser(string id)
    {
        var directory = UserPath(id);
        var current = Path.Combine(directory, StateFile);
        SkillPackage.RequireOrdinaryPath(current);
        if (!File.Exists(current)) return null;
        var pointer = JsonSerializer.Deserialize<Pointer>(SkillPackage.ReadBytes(current, 2048));
        if (pointer is null || pointer.ContentId is not { Length: 64 } content || !content.All(Uri.IsHexDigit) || pointer.Version == Guid.Empty)
            throw new InvalidDataException("Skill 当前版本损坏。");
        var package = SkillPackage.Read(VersionPath(directory, content), id);
        if (package.ContentId != content || package.Resident || package.Lifecycle != "published")
            throw new InvalidDataException("Skill 已批准的内容与版本不匹配。");
        return Entry(package, pointer.Version.ToString("N"), false, pointer.Enabled);
    }

    private SkillInfo WritePointer(SkillPackage package, Pointer pointer)
    {
        var current = Path.Combine(UserPath(package.Id), StateFile);
        WriteAtomically(current, JsonSerializer.SerializeToUtf8Bytes(pointer), overwrite: true);
        return Entry(package, pointer.Version.ToString("N"), false, pointer.Enabled).Info;
    }

    private static void WriteAtomically(string path, byte[] bytes, bool overwrite)
    {
        SkillPackage.RequireOrdinaryPath(path);
        var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(stage, path, overwrite);
        }
        finally
        {
            try { File.Delete(stage); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private T WithLock<T>(string id, Func<T> operation)
    {
        var key = UserRoot();
        if (OperatingSystem.IsWindows()) key = key.ToUpperInvariant();
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        using var mutex = new Mutex(false, "TinyHarnessSkills-" + name);
        var acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(3)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new InvalidOperationException("Skill 目录正在保存，请稍后重试。");
            CheckId(id);
            return operation();
        }
        finally { if (acquired) mutex.ReleaseMutex(); }
    }

    private string UserRoot()
    {
        if (users is null) throw new InvalidOperationException("宿主未启用用户 Skill 管理。");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(builtIn, users, comparison) ||
            builtIn.StartsWith(users + Path.DirectorySeparatorChar, comparison) || users.StartsWith(builtIn + Path.DirectorySeparatorChar, comparison))
            throw new InvalidOperationException("内置和用户 Skill 必须使用独立目录。");
        return users;
    }

    private bool HasBuiltInId(string id) => Directories(builtIn).Any(path => string.Equals(Path.GetFileName(path), id, StringComparison.OrdinalIgnoreCase));
    private string UserPath(string id) => Path.Combine(UserRoot(), id);
    private static string VersionPath(string directory, string content) => Path.Combine(directory, "versions", content, SkillFile);
    private static InvalidOperationException Stale() => new("Skill 版本已变化，请重新预览后确认。");
    private static void CheckId(string id) { if (!SkillPackage.IsId(id)) throw new InvalidDataException("Skill 标识无效。"); }

    private static string[] Directories(string root)
    {
        SkillPackage.RequireOrdinaryPath(root);
        var paths = Directory.Exists(root) ? Directory.EnumerateDirectories(root).Take(MaxDirectories + 1).Order(StringComparer.Ordinal).ToArray() : [];
        return paths.Length <= MaxDirectories ? paths : throw new InvalidDataException("Skill 目录数量超限。");
    }

    private static SkillEntry? TryRead(Func<SkillEntry?> read)
    {
        try { return read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { return null; }
    }

    private static SkillEntry Entry(SkillPackage package, string version, bool isBuiltIn, bool enabled)
        => new(new(package.Id, package.Title, package.Description, version, isBuiltIn, enabled), package);

    private sealed record Pointer(string ContentId, Guid Version, bool Enabled);
}
