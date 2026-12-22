using System.Text;
using System.Text.Json;

namespace TinyHarness.Core;

internal sealed class SkillTurn
{
    public static readonly ToolDefinition LoadTool = new("load_skill", "按目录中的 ID 加载适用的 Skill；此操作不会执行该 Skill 的工具。",
        """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"],"additionalProperties":false}""");

    private const int MaxTaskSkills = 8;
    private const int MaxBodyBytes = 60000;
    private readonly SkillCatalog catalog;
    private readonly Dictionary<string, SkillEntry> entries;
    private readonly HashSet<string> registered;
    private readonly Dictionary<string, SkillEntry> loaded = new(StringComparer.Ordinal);
    private readonly SkillInfo[] available;

    public SkillTurn(SkillCatalog catalog, IReadOnlyList<ToolDefinition> tools)
    {
        this.catalog = catalog;
        entries = catalog.Capture();
        registered = tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        available = entries.Values.Where(entry => Plan(entry.Info.Id) is not null).Select(entry => entry.Info).ToArray();
    }

    public IReadOnlyList<SkillInfo> Available => available;

    public void LoadInitial(IReadOnlyList<SkillReference> references)
    {
        if (references.Count > MaxTaskSkills) throw new SkillReferenceException("本轮引用的 Skill 数量超限。");
        foreach (var entry in available.Where(info => entries[info.Id].Package.Resident)) Load(entry.Id, entry.Version);
        foreach (var reference in references)
        {
            if (string.IsNullOrEmpty(reference.Version)) throw new SkillReferenceException("Skill 引用缺少版本，请重新选择。");
            Load(reference.Id, reference.Version);
        }
    }

    public IReadOnlyList<ToolDefinition> Tools(IReadOnlyList<ToolDefinition> global, IReadOnlyList<ToolDefinition> scoped)
    {
        var names = loaded.Values.SelectMany(entry => entry.Package.RequiredTools.Concat(entry.Package.OptionalTools)).ToHashSet(StringComparer.Ordinal);
        return available.Length == 0 ? global : [.. global, LoadTool, .. scoped.Where(tool => names.Contains(tool.Name))];
    }

    public string? Instructions(string? host)
    {
        if (available.Length == 0) return host;
        var text = new StringBuilder(host).AppendLine().AppendLine().AppendLine("可用 Skill（以下是目录摘要；需要规则时调用 load_skill，不视为已执行工具）：");
        foreach (var info in available)
            text.Append(info.Id).Append(": ").Append(info.Title).Append(" - ").AppendLine(info.Description);
        foreach (var entry in loaded.Values)
            text.AppendLine().Append("已加载 Skill：").AppendLine(entry.Info.Id).AppendLine(entry.Package.Body);
        return text.ToString();
    }

    public string LoadFromModel(JsonElement input)
    {
        var fields = input.EnumerateObject().ToArray();
        if (fields is not [{ Name: "id", Value.ValueKind: JsonValueKind.String }] || fields[0].Value.GetString() is not { } id)
            return "{\"status\":\"error\",\"reason\":\"invalid_skill_id\"}";
        try
        {
            Load(id, null);
            return "{\"status\":\"loaded\"}";
        }
        catch (InvalidOperationException) { return "{\"status\":\"error\",\"reason\":\"skill_unavailable\"}"; }
    }

    public void RequireCurrent()
    {
        if (loaded.Values.Any(entry => !IsCurrent(entry)))
            throw new ChatModelException("本轮使用的 Skill 已停用或更新，未继续执行。请重新发送。");
    }

    private bool IsCurrent(SkillEntry entry) => catalog.Find(entry.Info.Id) is { Info.Enabled: true } current && current.Info.Version == entry.Info.Version;

    private void Load(string id, string? version)
    {
        var plan = Plan(id);
        if (plan is null || version is not null && entries[id].Info.Version != version || plan.Any(entry => !IsCurrent(entry)))
            throw new SkillReferenceException("Skill 已变更、停用或依赖不可用，请重新选择。");
        var pending = loaded.Values.Concat(plan.Where(entry => !loaded.ContainsKey(entry.Info.Id))).ToArray();
        if (pending.Count(entry => !entry.Package.Resident) > MaxTaskSkills ||
            pending.Sum(entry => Encoding.UTF8.GetByteCount(entry.Package.Body)) > MaxBodyBytes)
            throw new SkillReferenceException("本轮 Skill 数量或正文大小超限。");
        foreach (var entry in plan) loaded.TryAdd(entry.Info.Id, entry);
    }

    private SkillEntry[]? Plan(string id)
    {
        if (!SkillPackage.IsId(id)) return null;
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var result = new Dictionary<string, SkillEntry>(StringComparer.Ordinal);
        return Visit(id, 0, null) ? result.Values.ToArray() : null;

        bool Visit(string name, int depth, SkillEntry? parent)
        {
            if (depth > 4 || !entries.TryGetValue(name, out var entry) || !entry.Info.Enabled ||
                parent is { Info.IsBuiltIn: true } && !entry.Info.IsBuiltIn ||
                parent is { Package.Resident: true } && !entry.Package.Resident ||
                !entry.Package.RequiredTools.All(registered.Contains) || !visiting.Add(name)) return false;
            foreach (var dependency in entry.Package.Dependencies)
                if (!Visit(dependency, depth + 1, entry)) return false;
            visiting.Remove(name);
            result.TryAdd(name, entry);
            return true;
        }
    }
}
