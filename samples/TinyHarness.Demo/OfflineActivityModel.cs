using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using TinyHarness.Core;

namespace TinyHarness.Demo;

internal sealed class OfflineActivityModel(int delayMilliseconds) : IChatModel
{
    public const string Prompt = "帮我制定一份活动计划";
    public const string Instructions = "你是活动计划助手。优先提供简洁且可执行的清单；只有缺少关键选择时才使用 ask_user。";
    private const string PlanToolName = "make_activity_plan";
    private const string SkillPlanToolName = "make_skill_activity_plan";

    private const string Question = """
        {"title":"确认活动形式","question":"你想安排哪种活动？","fields":[
          {"id":"format","label":"活动形式","type":"single","required":true,"options":[
            {"id":"workshop","label":"工作坊"},{"id":"meeting","label":"会议"}]}]}
        """;

    public static ModelBinding Binding(int delayMilliseconds = 120) => new(new("offline", "activity-plan"),
        new OfflineActivityModel(delayMilliseconds), new(Images: true, Tools: true, TextFiles: true));

    public static ChatTool PlanTool { get; } = new(new(PlanToolName, "生成不会执行或发送任何操作的活动清单。",
        """
        {"type":"object","properties":{"format":{"type":"string","enum":["workshop","meeting"]}},"required":["format"]}
        """), (input, cancellationToken) =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var workshop = input.GetProperty("format").GetString() switch
        {
            "workshop" => true,
            "meeting" => false,
            _ => throw new ArgumentException("未知活动形式。")
        };
        var title = workshop ? "工作坊活动清单" : "会议活动清单";
        var activity = workshop ? "分组练习与交流" : "议题讨论与确认";
        return Task.FromResult($"""
            ## {title}

            | 环节 | 用时 |
            | --- | ---: |
            | 签到与目标确认 | 10 分钟 |
            | {activity} | 35 分钟 |
            | 总结与分工 | 15 分钟 |

            **提前准备**：确认人数、场地和材料。

            **结束后**：整理纪要，记录负责人和下一步。
            """);
    });

    public static ChatTool SkillPlanTool { get; } = PlanTool with
    {
        Definition = PlanTool.Definition with { Name = SkillPlanToolName },
        RequiresSkill = true
    };

    public async IAsyncEnumerable<ModelEvent> StreamAsync(ModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var latest = request.Messages.Last();
        if (latest.Role == ChatRole.Tool && latest.DisplayTitle == "ask_user")
        {
            using var answer = JsonDocument.Parse(latest.Text);
            var format = answer.RootElement.GetProperty("status").GetString() == "submitted" &&
                answer.RootElement.GetProperty("values").TryGetProperty("format", out var selected)
                ? selected.GetString() : null;
            if (format is "workshop" or "meeting")
            {
                var tool = request.Tools.Any(item => item.Name == SkillPlanToolName) ? SkillPlanToolName : PlanToolName;
                yield return new ToolRequested(new(Guid.NewGuid().ToString("N"), tool, JsonSerializer.Serialize(new { format })));
                yield break;
            }
            yield return new TextDelta("已关闭确认。可先确认活动目标、参与人数、场地和时间，再安排详细议程。");
            yield break;
        }

        if (latest.Role == ChatRole.User && latest.Text.Contains("活动", StringComparison.Ordinal) &&
            !request.Tools.Any(tool => tool.Name == SkillPlanToolName) && request.Tools.Any(tool => tool.Name == "load_skill") &&
            request.Instructions?.Contains("activity-plan:", StringComparison.Ordinal) == true)
        {
            yield return new ToolRequested(new(Guid.NewGuid().ToString("N"), "load_skill", """{"id":"activity-plan"}"""));
            yield break;
        }

        if ((latest.Role == ChatRole.User && (latest.Text.Contains("活动", StringComparison.Ordinal) ||
                request.Tools.Any(tool => tool.Name == SkillPlanToolName) && latest.Text.Contains("@activity-plan", StringComparison.Ordinal)) ||
                latest.Role == ChatRole.Tool && latest.DisplayTitle == "load_skill") && request.Tools.Any(tool => tool.Name == "ask_user"))
        {
            yield return new TextDelta("我先确认活动形式，再给你一份清单。");
            await Delay(cancellationToken);
            yield return new ToolRequested(new(Guid.NewGuid().ToString("N"), "ask_user", Question));
            yield break;
        }

        var text = latest.Role == ChatRole.Tool && latest.DisplayTitle is PlanToolName or SkillPlanToolName
            ? latest.Text
            : latest.Attachments is { Count: > 0 } media
                ? $"收到 {media.Count.ToString(CultureInfo.InvariantCulture)} 个附件。当前为离线样例，不分析附件内容。"
                : "你好。我们可以先确定活动目标、参与人数和场地。也可以直接让我制定一份活动计划。";
        foreach (var part in text.Split('\n'))
        {
            await Delay(cancellationToken);
            yield return new TextDelta(part + "\n");
        }
    }

    private Task Delay(CancellationToken token) => delayMilliseconds == 0 ? Task.CompletedTask : Task.Delay(delayMilliseconds, token);
}
