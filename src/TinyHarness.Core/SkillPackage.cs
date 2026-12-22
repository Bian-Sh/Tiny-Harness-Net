using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TinyHarness.Core;

public readonly record struct SkillReference(string Id, string Version);

public sealed class SkillReferenceException(string message) : InvalidOperationException(message);

public sealed record SkillInfo(string Id, string Title, string Description, string Version, bool IsBuiltIn, bool Enabled)
{
    public SkillReference Reference => new(Id, Version);
}

public sealed class SkillPreview
{
    internal SkillPreview(SkillCatalog owner, SkillPackage package, string? expectedVersion)
        => (Owner, Package, ExpectedVersion) = (owner, package, expectedVersion);

    internal SkillCatalog Owner { get; }
    internal SkillPackage Package { get; }
    internal string? ExpectedVersion { get; }
    public string Id => Package.Id;
    public string Title => Package.Title;
    public string Markdown => Package.Markdown;
}

internal sealed record SkillPackage(string Id, string Title, string Description, string Markdown, string Body,
    string ContentId, string Lifecycle, bool Resident, string[] RequiredTools, string[] OptionalTools, string[] Dependencies)
{
    private const int MaxBytes = 65536;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HashSet<string> Keys = new(StringComparer.Ordinal)
    {
        "name", "title", "description", "lifecycle", "loading_scope", "required_tools", "optional_tools", "required_skills"
    };

    public static bool IsId(string? value) => value is { Length: > 0 and <= 64 } &&
        IsIdLetter(value[0]) && IsIdLetter(value[^1]) && value.All(c => IsIdLetter(c) || c == '-');

    private static bool IsIdLetter(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);

    public static SkillPackage Read(string path, string id)
    {
        RequireOrdinaryPath(path);
        try
        {
            var bytes = ReadBytes(path, MaxBytes);
            var markdown = Utf8.GetString(bytes);
            using var reader = new StringReader(markdown.TrimStart('\uFEFF'));
            if (!IsId(id) || reader.ReadLine() != "---") throw Invalid();
            var header = new StringBuilder();
            string? line;
            while ((line = reader.ReadLine()) is not null && line != "---") header.AppendLine(line);
            if (line is null) throw Invalid();

            using var json = JsonDocument.Parse(header.ToString(), new JsonDocumentOptions { MaxDepth = 8 });
            var data = json.RootElement;
            if (data.ValueKind != JsonValueKind.Object) throw Invalid();
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (data.EnumerateObject().Any(field => !Keys.Contains(field.Name) || !names.Add(field.Name))) throw Invalid();
            if (RequiredText(data, "name", 64) != id) throw Invalid();
            var lifecycle = data.TryGetProperty("lifecycle", out _) ? RequiredText(data, "lifecycle", 20) : "published";
            var scope = data.TryGetProperty("loading_scope", out _) ? RequiredText(data, "loading_scope", 20) : "task";
            if (lifecycle is not ("published" or "development" or "retired") || scope is not ("task" or "resident")) throw Invalid();
            var required = ReadNames(data, "required_tools", 32, IsTool);
            var optional = ReadNames(data, "optional_tools", 32, IsTool);
            if (required.Intersect(optional, StringComparer.Ordinal).Any()) throw Invalid();
            var body = reader.ReadToEnd();
            if (lifecycle != "retired" && string.IsNullOrWhiteSpace(body)) throw Invalid();
            return new(id, RequiredText(data, "title", 80), RequiredText(data, "description", 400), markdown, body,
                Convert.ToHexString(SHA256.HashData(bytes)), lifecycle, scope == "resident", required, optional,
                ReadNames(data, "required_skills", 8, IsId));
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        {
            throw Invalid();
        }
    }

    internal static byte[] ReadBytes(string path, int maximum)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is <= 0 || stream.Length > maximum) throw new InvalidDataException("Skill 文件大小超限或为空。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static string RequiredText(JsonElement data, string key, int max) =>
        data.TryGetProperty(key, out var node) && node.ValueKind == JsonValueKind.String && node.GetString() is { } value &&
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl) ? value : throw Invalid();

    private static string[] ReadNames(JsonElement data, string key, int max, Func<string?, bool> isValid)
    {
        if (!data.TryGetProperty(key, out var list)) return [];
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > max) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list.EnumerateArray())
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } name || !isValid(name) || !names.Add(name)) throw Invalid();
        return names.ToArray();
    }

    private static bool IsTool(string? value) => value is { Length: > 0 and <= 64 } &&
        value != SkillTurn.LoadTool.Name && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    internal static void RequireOrdinaryPath(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Skill 路径不能使用链接或重解析点。");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static InvalidDataException Invalid() => new("SKILL.md 声明无效或包含不支持的字段。");
}

internal sealed record SkillEntry(SkillInfo Info, SkillPackage Package);
